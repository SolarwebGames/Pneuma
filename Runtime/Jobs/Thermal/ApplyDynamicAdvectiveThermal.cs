using Unity.Burst;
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
  /// Runs in two passes so that adiabatic expansion cooling is charged once per region
  /// against its NET outflow, matching <see cref="ApplyRegionAdvectiveThermal"/>. Charging it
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
    [ReadOnly] public NativeArray<float> FaceGasFlux;            // layout: g * FaceCount + fIdx
    [ReadOnly] public NativeArray<float> GasMolarHeatCapacityCp;
    [ReadOnly] public NativeArray<float> TemperatureKSnapshot;   // PreviousTemperatureK — pre-tick
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<long>  TotalUMoles;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;

    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;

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

    float GetStructuralCap(int regionIdx)
    {
      if (regionIdx < 0 || regionIdx == SentinelRegionIndex || !EnclosingThermalCapacity.IsCreated || regionIdx >= EnclosingThermalCapacity.Length)
        return 0f;
      return EnclosingThermalCapacity[regionIdx] + InternalMassThermalCapacity[regionIdx];
    }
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

        float totalHeatCapFlux = 0f;
        float totalUMolFlux = 0f;
        for (int g = 0; g < GasCount; g++)
        {
          float flux = FaceGasFlux[g * FaceCount + fIdx];
          totalHeatCapFlux += flux * GasMolarHeatCapacityCp[g];
          totalUMolFlux += flux;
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
        float maxPumpPressure = FaceMaxPumpPressureKpa[fIdx];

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
                ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[dest], RegionVolumes[dest], MixtureMolarCp[dest], pumpWorkJ, GetStructuralCap(dest), inflowUMoles);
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
          ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[receiving], RegionVolumes[receiving], MixtureMolarCp[receiving], advJoules, GetStructuralCap(receiving), movedUMoles);
          TemperatureK[receiving] = temp;
        }

      }

      // ── Pass 2: adiabatic expansion cooling, once per region against its NET outflow ──
      // A region with balanced in- and outflow is being flushed, not decompressed, so it earns
      // no cooling at all. Charging this per outbound face (as this job used to) multiplied the
      // term by the region's face count and left flushed cells colder than the room they sit in.
      for (int i = 0; i < TouchedRegions.Length; i++)
      {
        int reg = TouchedRegions[i];

        float netOutflow = DepartingUMoles[reg] - ArrivingUMoles[reg];
        if (netOutflow > 0f)
        {
          float expJoules = ThermalMath.CalculateExpansionCoolingJoules(
              netOutflow, (float)TotalUMoles[reg], TemperatureKSnapshot[reg], MixtureMolarCp[reg]);
          if (expJoules != 0f)
          {
            float tempSrc = TemperatureK[reg];
            ThermalMath.ApplyHeat(ref tempSrc, (float)TotalUMoles[reg], RegionVolumes[reg], MixtureMolarCp[reg], expJoules, GetStructuralCap(reg));
            TemperatureK[reg] = tempSrc;
          }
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
