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
  /// Prices every stream at the LIVE temperature, as left by everything earlier in the tick (the
  /// static advective job, convection, films). Pass 1 only reads temperatures and pass 2 writes each
  /// region once, after reading it, so face order still cannot matter. Pricing at the pre-tick
  /// snapshot instead double-booked gas that convection had already cooled: a heater cell flashed to
  /// ~15 000 K shed its heat to the room through its faces, then also vented gas booked at 15 000 K,
  /// and the re-pricing term asked the cell for energy it no longer had (~50% created in that tick).
  /// <see cref="TemperatureKSnapshot"/> is kept for callers but no longer read.
  ///
  /// Runs in two passes so that each region's heat, flow work included, is applied once against its
  /// NET flow, matching <see cref="ApplyRegionAdvectiveThermal"/>. Charging flow work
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
    [ReadOnly] public NativeArray<long>  TotalUMoles;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;

    public NativeArray<float> TemperatureK;
    public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    /// <summary>Optional per-region rounding carry (RegionPhysicsBuffer.GasHeatCarryJ).</summary>
    public NativeArray<float> GasHeatCarryJ;

    /// <summary>
    /// The net inflow ApplyRegionAdvectiveThermal already priced each region's gas at this tick
    /// (valid where <see cref="AdvectedNetStamp"/> equals <see cref="Stamp"/>). A static region with
    /// dynamic faces too continues from that count rather than from TotalUMoles.
    /// </summary>
    public NativeArray<float> AdvectedNetUMoles;
    public NativeArray<int> AdvectedNetStamp;
    public int Stamp;

    // Per-region mass-balance scratch, owned by DynamicRegionBuffer. Entered zeroed and left
    // zeroed: pass 2 clears every slot it recorded in TouchedRegions.
    public NativeArray<float> ArrivingUMoles;
    public NativeArray<float> DepartingUMoles;
    public NativeArray<float> PendingJoules;
    public NativeArray<byte> TouchedFlag;
    public NativeList<int> TouchedRegions;

    public int GasCount;
    public int FaceCount;
    public int SentinelRegionIndex;
    public int DynamicRegionPoolStart;
    public float TimeStep;

    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;

    /// <summary>
    /// Records a region as participating in this tick's dynamic-face balance, so pass 2 visits it
    /// exactly once. The sentinel is excluded: it is an infinite reservoir pinned to ambient.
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

      // ── Pass 1: per face, accumulate each region's mass balance and the heat it is owed ──
      // Nothing is applied here. Applying per face divided each face's heat by a different
      // capacity (the snapshot plus that one face's flow), none of them the gas the region ends the
      // tick with, so a cell with gas in on one face and out on another created or destroyed energy
      // on every tick it was flushed.
      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        if (iA == SentinelRegionIndex && iB == SentinelRegionIndex) continue;

        float totalHeatCapFlux = FaceTotalHeatCapFlux[fIdx];
        float totalUMolFlux = FaceTotalGasFlux[fIdx];

        // Faces venting to the sentinel count here even though no heat is applied to it — gas
        // escaping to space is precisely the outflow that must chill the room it left.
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
            float tSrc  = (src != SentinelRegionIndex) ? TemperatureK[src] : TemperatureK[dest];

            float pumpWorkJ = ThermalMath.CalculatePumpWorkJ(
                pDest, pSrc, tSrc, inflowUMoles, pumpRate, TimeStep, FaceMaxPumpPressureKpa[fIdx]);

            if (pumpWorkJ != 0f && EnclosingTemperatureK.IsCreated && EnclosingThermalCapacity.IsCreated
                && ThermalMath.UsesShellNode(EnclosingThermalCapacity[dest], false))
            {
              EnclosingTemperatureK[dest] = ThermalMath.AddEnergy(EnclosingTemperatureK[dest], EnclosingThermalCapacity[dest], pumpWorkJ);
            }
            else if (pumpWorkJ != 0f)
            {
              PendingJoules[dest] += pumpWorkJ;
              Touch(dest);
            }
          }
        }

        if (totalHeatCapFlux == 0f) continue;

        // Positive flux = A→B; receiving region gets the advective heat.
        int receiving = (totalHeatCapFlux > 0f) ? iB : iA;
        int sending   = (totalHeatCapFlux > 0f) ? iA : iB;

        if (receiving == SentinelRegionIndex) continue;

        // Cold gas arriving chills as warm gas warms: signed, as the static job.
        float advJoules = ThermalMath.CalculateAdvectiveJoules(
            math.abs(totalHeatCapFlux), math.abs(totalUMolFlux), TemperatureK[sending], TemperatureK[receiving]);
        if (advJoules != 0f)
        {
          PendingJoules[receiving] += advJoules;
          Touch(receiving);
        }
      }

      // ── Pass 2: apply each region's heat once, on one consistent capacity ──
      // Flow work is charged against the NET flow (a flushed region is not decompressing; charging
      // it per outbound face left flushed cells colder than their room). The heat goes onto the gas
      // the region holds after BOTH kinds of face moved theirs: the static job priced its gas at
      // TotalUMoles + its static net, and this pass continues from that count. Heat applied earlier
      // this tick (convection, films) is re-priced over the moles this pass adds or removes at the
      // snapshot temperature the mixing and flow-work terms book them at, as in the static job, so
      // the region's energy closes exactly.
      for (int i = 0; i < TouchedRegions.Length; i++)
      {
        int reg = TouchedRegions[i];

        float nBase = (float)TotalUMoles[reg];
        bool pricedByStatic = AdvectedNetStamp.IsCreated && reg < AdvectedNetStamp.Length && AdvectedNetStamp[reg] == Stamp;
        if (pricedByStatic) nBase = math.max(0f, nBase + AdvectedNetUMoles[reg]);

        float netInflow = ArrivingUMoles[reg] - DepartingUMoles[reg];
        // Live, as pass 1 read it: pass 2 writes each region once, after this read.
        float tSelf = TemperatureK[reg];
        float joules = PendingJoules[reg]
                     + ThermalMath.CalculateFlowWorkJoules(netInflow, nBase, tSelf, MixtureMolarCp[reg]);

        float temp = TemperatureK[reg];
        if (netInflow != 0f && temp != tSelf)
        {
          float capBefore = ThermalMath.GetRegionBaseThermalCapacity(nBase, RegionVolumes[reg], MixtureMolarCp[reg], CondensedJK(reg));
          float capAfter = ThermalMath.GetRegionBaseThermalCapacity(math.max(0f, nBase + netInflow), RegionVolumes[reg], MixtureMolarCp[reg], CondensedJK(reg));
          joules += (capAfter - capBefore) * (AtmosphereCalc.SpecificEnergyK(tSelf) - AtmosphereCalc.SpecificEnergyK(temp));
        }

        if (joules != 0f || netInflow != 0f)
        {
          if (GasHeatCarryJ.IsCreated && reg < GasHeatCarryJ.Length)
          {
            float carry = GasHeatCarryJ[reg];
            ThermalMath.ApplyHeat(ref temp, ref carry, nBase, RegionVolumes[reg], MixtureMolarCp[reg], joules,
                netInflow, condensedCapacity: CondensedJK(reg));
            GasHeatCarryJ[reg] = carry;
          }
          else
            ThermalMath.ApplyHeat(ref temp, nBase, RegionVolumes[reg], MixtureMolarCp[reg], joules,
                netInflow, condensedCapacity: CondensedJK(reg));
          TemperatureK[reg] = temp;
        }

        // Leave the scratch zeroed for the next tick.
        ArrivingUMoles[reg] = 0f;
        DepartingUMoles[reg] = 0f;
        PendingJoules[reg] = 0f;
        TouchedFlag[reg] = 0;
      }

      TouchedRegions.Clear();
    }
  }
}
