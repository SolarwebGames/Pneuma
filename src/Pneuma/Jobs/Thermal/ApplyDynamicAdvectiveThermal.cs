using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Applies advective heat for dynamic faces to the receiving region only.
  /// Sequential IJob — dynamic faces are few and the receiving region could be
  /// a static region already touched by ApplyRegionAdvectiveThermal, so this must
  /// run after that job completes.
  ///
  /// Uses <see cref="TemperatureKSnapshot"/> (PreviousTemperatureK) for all
  /// temperature reads so every face sees the same pre-tick state regardless of
  /// the order faces are processed.
  ///
  /// Runs in two passes so that flow work is charged once per region against its NET flow,
  /// matching <see cref="ApplyRegionAdvectiveThermal"/>. Charging it
  /// per outbound face instead over-cools any region that is merely being flushed — gas in on
  /// one face, out on the others, net mass change ~0 — because the term scales with absolute
  /// temperature (~293 K) while the advective warming it competes with scales only with the
  /// temperature difference. A cell next to a heater is exactly that case, and used to chill
  /// instead of conducting the heat onward into the enclosing room.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyDynamicAdvectiveThermal : IJob
  {
    [ReadOnly] public NativeArray<int>   FaceRegionA;
    [ReadOnly] public NativeArray<int>   FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;
    [ReadOnly] public NativeArray<float> FaceTotalHeatCapFlux;

    [ReadOnly] public NativeArray<float> TemperatureKSnapshot;   // PreviousTemperatureK — pre-tick
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long>  TotalUMoles;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;

    public NativeArray<float> TemperatureK;

    // Per-region mass-balance scratch, owned by DynamicRegionBuffer. Entered zeroed and left
    // zeroed: pass 3 clears every slot it recorded in TouchedRegions.
    public NativeArray<float> ArrivingUMoles;
    public NativeArray<float> DepartingUMoles;
    public NativeArray<byte> TouchedFlag;
    public NativeList<int> TouchedRegions;

    public int GasCount;
    public int FaceCount;
    public int SentinelRegionIndex;
    public int DynamicRegionPoolStart;
    public float TimeStep;

    /// <summary>
    /// Records a region as participating in this tick's dynamic-face mass balance, so pass 2
    /// visits it exactly once. The sentinel is excluded: it is an infinite reservoir pinned to
    /// ambient, so decompressing it is meaningless.
    /// </summary>
    void Touch(int regionIdx)
    {
      if (regionIdx < 0 || regionIdx == SentinelRegionIndex || regionIdx >= TouchedFlag.Length) return;
      if (TouchedFlag[regionIdx] != 0) return;
      TouchedFlag[regionIdx] = 1;
      TouchedRegions.AddNoResize(regionIdx);
    }

    public void Execute()
    {
      TouchedRegions.Clear();

      // ── Pass 1: per-face heat transfer, plus per-region mass balance ────────────────
      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        if (iA == SentinelRegionIndex && iB == SentinelRegionIndex) continue;

        float totalHeatCapFlux = FaceTotalHeatCapFlux[fIdx];
        float totalUMolFlux = FaceTotalGasFlux[fIdx];

        {



        }

        // Accumulate the mass balance before any early-out below. Faces venting to the sentinel
        // count here even though no heat is applied to it — gas escaping to space is precisely
        // the outflow that must chill the room it left.
        if (totalUMolFlux != 0f)
        {
          // Positive flux = A→B.
          float moved = math.abs(totalUMolFlux);
          int from = (totalUMolFlux > 0f) ? iA : iB;
          int to = (totalUMolFlux > 0f) ? iB : iA;

          if (from >= 0 && from < DepartingUMoles.Length) DepartingUMoles[from] += moved;
          if (to >= 0 && to < ArrivingUMoles.Length) ArrivingUMoles[to] += moved;
          Touch(from);
          Touch(to);
        }

        float pumpRate = FaceActivePumpRate[fIdx];
        sbyte flowDir = FaceFlowDirection[fIdx];

        // Add pump work heating
        if (pumpRate > 0f && flowDir != 0)
        {
            int dest = (flowDir > 0) ? iB : iA;
            int src  = (flowDir > 0) ? iA : iB;
            float direction = (flowDir > 0) ? 1.0f : -1.0f;
            float inflowUMoles = totalUMolFlux * direction;

            if (dest != SentinelRegionIndex && inflowUMoles > 1e-9f)
            {
                float pDest = PressureKpa[dest];
                float pSrc  = (src != SentinelRegionIndex) ? PressureKpa[src] : pDest;
                float tSrc  = (src != SentinelRegionIndex) ? TemperatureKSnapshot[src] : TemperatureKSnapshot[dest];

                float pumpWorkJ = ThermalMath.CalculatePumpWorkJ(
                    pDest, pSrc, tSrc, inflowUMoles, pumpRate, TimeStep, FaceMaxPumpPressureKpa[fIdx]);

                float temp = TemperatureK[dest];
                ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[dest], RegionVolumes[dest], MixtureMolarCp[dest], pumpWorkJ, inflowUMoles, condensedCapacity: CondensedJK(dest));
                TemperatureK[dest] = temp;
            }
        }

        if (totalHeatCapFlux == 0f) continue;

        // Positive flux = A→B; receiving region gets the advective heat.
        int receiving = (totalHeatCapFlux > 0f) ? iB : iA;
        int sending   = (totalHeatCapFlux > 0f) ? iA : iB;

        if (receiving == SentinelRegionIndex) continue;

        float inflowFlux = math.abs(totalHeatCapFlux);
        float movedUMoles = math.abs(totalUMolFlux);
        float tNeighbor  = TemperatureKSnapshot[sending];
        float tSelf      = TemperatureKSnapshot[receiving];
        float advJoules  = ThermalMath.CalculateAdvectiveJoules(inflowFlux, tNeighbor, tSelf);

        // Previously gated on advJoules > 0f. CalculateAdvectiveJoules already returns 0 for
        // outflow, so that guard only stripped the negative case — cold gas arriving through a
        // vent warmed nothing and cooled nothing, and dynamic faces disagreed with static ones
        // about whether inflow can chill a region.
        if (advJoules != 0f)
        {
          float temp = TemperatureK[receiving];
          ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[receiving], RegionVolumes[receiving], MixtureMolarCp[receiving], advJoules, movedUMoles, condensedCapacity: CondensedJK(receiving));
          TemperatureK[receiving] = temp;
        }

      }

      // ── Pass 2: flow work, once per region against its NET flow ──
      // A region with balanced in- and outflow is being flushed, not decompressed, so it earns
      // nothing at all. Charging this per outbound face (as this job used to) multiplied the
      // term by the region's face count and left flushed cells colder than the room they sit in.
      //
      // Signed and unguarded, matching ApplyRegionAdvectiveThermal: this is the R*T*dn term of the
      // rigid-volume balance, complementary to the per-face enthalpy term rather than a duplicate of
      // it. See CalculateFlowWorkJoules.
      for (int i = 0; i < TouchedRegions.Length; i++)
      {
        int reg = TouchedRegions[i];

        float arriving = ArrivingUMoles[reg];
        float netInflow = arriving - DepartingUMoles[reg];
        float workJoules = ThermalMath.CalculateFlowWorkJoules(
            netInflow, (float)TotalUMoles[reg], TemperatureKSnapshot[reg], MixtureMolarCp[reg]);
        if (workJoules != 0f)
        {
          float tempSrc = TemperatureK[reg];
          // As in the static job: divide by the capacity of the gas left after the step.
          ThermalMath.ApplyHeat(ref tempSrc, (float)TotalUMoles[reg], RegionVolumes[reg], MixtureMolarCp[reg], workJoules,
              netInflow, condensedCapacity: CondensedJK(reg));
          TemperatureK[reg] = tempSrc;
        }

        // Leave the scratch zeroed for the next tick.
        ArrivingUMoles[reg] = 0f;
        DepartingUMoles[reg] = 0f;
        TouchedFlag[reg] = 0;
      }

      TouchedRegions.Clear();
    }
  }
}
