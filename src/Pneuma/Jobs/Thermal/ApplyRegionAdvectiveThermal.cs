using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Applies advective (mass-transport) heat to each static region.
  ///
  /// Advective heat is asymmetric: only the receiving region's temperature changes.
  /// The source region loses mass but its remaining gas stays at the same temperature
  /// (homogeneous loss). The convective term (already applied by ApplyRegionThermalFlux)
  /// is symmetric and correct with the ±1 sign convention.
  ///
  /// Reads <see cref="TemperatureKSnapshot"/> (= PreviousTemperatureK, the pre-tick snapshot
  /// set by SyncRegionTotalMoles) for all temperature look-ups so that concurrent threads
  /// processing neighbouring regions don't observe each other's in-progress writes.
  /// Each thread writes only to its own TemperatureK[simIdx] slot — no races.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyRegionAdvectiveThermal : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> RegionFaceOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<int> RegionFaceIndices;
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;
    [ReadOnly] public NativeArray<float> FaceTotalHeatCapFlux;

    [ReadOnly] public NativeArray<float> TemperatureKSnapshot;   // PreviousTemperatureK — pre-tick
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;

    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;

    public NativeArray<float> TemperatureK;

    /// <summary>
    /// The region's shell (vessel wall, pipe metal, room structure): a pump's compression work goes in
    /// here rather than into the delivered gas, because a compressor's heat ends up in the machine and
    /// the vessel it is bolted to, and leaves through their outer surface. Credited to the gas, a tank
    /// fed ~1 mol/s at 100:1 (~12 kW) had to push all of it through its ~100 W/K interior film and ran
    /// hundreds of degrees hot; through the shell it meets the outer film directly. Left unbound (or for
    /// a region with no shell node) the work heats the gas as before.
    /// </summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;

    /// <summary>
    /// Per-region breakdown of what advection did this tick, for the heat budget. Write-only here and
    /// read by nothing in the simulation — they exist so a capture can say which advective term moved
    /// a room rather than reporting one opaque residual.
    /// </summary>
    [WriteOnly] public NativeArray<float> AdvectiveEnthalpyJoules;
    [WriteOnly] public NativeArray<float> FlowWorkJoules;
    [WriteOnly] public NativeArray<float> PumpWorkJoules;

    public int GasCount;
    public int FaceStride;
    public int SentinelIndex;
    public float TimeStep;

    public void Execute(int index)
    {
      int simIdx = ActiveRegionIndices[index];
      if (simIdx == SentinelIndex) return;

      int offset = RegionFaceOffsets[simIdx];
      int count = RegionFaceCounts[simIdx];
      if (count == 0)
      {
        // Zero the budget terms rather than leaving last tick's values to be read as this tick's,
        // the same way ComputeStructureAndMassGasThermalExchange clears its flux for a skipped region.
        if (AdvectiveEnthalpyJoules.IsCreated) AdvectiveEnthalpyJoules[simIdx] = 0f;
        if (FlowWorkJoules.IsCreated) FlowWorkJoules[simIdx] = 0f;
        if (PumpWorkJoules.IsCreated) PumpWorkJoules[simIdx] = 0f;
        return;
      }

      float tSelf = TemperatureKSnapshot[simIdx];
      float pSelf = PressureKpa[simIdx];
      float advJoules = 0f;
      float pumpJoules = 0f;
      float enthalpyJoules = 0f;

      // Tracked so the temperature update divides by the capacity of the gas that ends up here,
      // not the pre-tick snapshot. Net outflow feeds adiabatic expansion cooling instead.
      float arrivingUMoles = 0f;
      float departingUMoles = 0f;

      for (int i = 0; i < count; i++)
      {
        int fIdx = RegionFaceIndices[offset + i];

        float totalHeatCapFlux = FaceTotalHeatCapFlux[fIdx];
        float totalUMolFlux = FaceTotalGasFlux[fIdx];

        {



        }

        // inflowFlux > 0 means gas is flowing INTO simIdx.
        bool isRegionA = (FaceRegionA[fIdx] == simIdx);
        float direction = isRegionA ? -1.0f : 1.0f;
        float inflowHeatCapFlux = totalHeatCapFlux * direction;
        float inflowUMoles = totalUMolFlux * direction;

        int nbr = isRegionA ? FaceRegionB[fIdx] : FaceRegionA[fIdx];

        if (inflowUMoles > 0f) arrivingUMoles += inflowUMoles;
        else departingUMoles -= inflowUMoles;

        // Handle pump work heating
        if (FaceActivePumpRate[fIdx] > 0f)
        {
          sbyte flowDir = FaceFlowDirection[fIdx];
          bool pumpPushingIntoMe = (isRegionA && flowDir < 0) || (!isRegionA && flowDir > 0);
          if (pumpPushingIntoMe)
          {
            pumpJoules += ThermalMath.CalculatePumpWorkJ(
                pSelf, PressureKpa[nbr], TemperatureKSnapshot[nbr],
                inflowUMoles, FaceActivePumpRate[fIdx], TimeStep, FaceMaxPumpPressureKpa[fIdx]);
          }
        }

        enthalpyJoules += ThermalMath.CalculateAdvectiveJoules(inflowHeatCapFlux, TemperatureKSnapshot[nbr], tSelf);
      }

      // Net mass loss expands the gas that stays behind and net gain compresses it. Only the net
      // matters — a region with balanced in- and outflow is being flushed, not decompressed. Signed
      // and unguarded: this is the R*T*dn term of the rigid-volume balance, complementary to the
      // inflow-only mixing term above rather than a duplicate of it. See CalculateFlowWorkJoules.
      float netInflow = arrivingUMoles - departingUMoles;
      float flowWorkJoules = ThermalMath.CalculateFlowWorkJoules(
          netInflow, (float)TotalUMoles[simIdx], tSelf, MixtureMolarCp[simIdx]);

      if (pumpJoules != 0f && EnclosingTemperatureK.IsCreated && EnclosingThermalCapacity.IsCreated
          && ThermalMath.UsesShellNode(EnclosingThermalCapacity[simIdx], false))
      {
        EnclosingTemperatureK[simIdx] = math.max(1f, EnclosingTemperatureK[simIdx] + pumpJoules / EnclosingThermalCapacity[simIdx]);
      }
      else
      {
        advJoules += pumpJoules;
      }
      advJoules += enthalpyJoules + flowWorkJoules;

      if (AdvectiveEnthalpyJoules.IsCreated) AdvectiveEnthalpyJoules[simIdx] = enthalpyJoules;
      if (FlowWorkJoules.IsCreated) FlowWorkJoules[simIdx] = flowWorkJoules;
      if (PumpWorkJoules.IsCreated) PumpWorkJoules[simIdx] = pumpJoules;

      float temp = TemperatureK[simIdx];
      // Divided by the capacity of the gas left after the step, which is what makes the balance
      // exact. See CalculateFlowWorkJoules.
      ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[simIdx], RegionVolumes[simIdx], MixtureMolarCp[simIdx], advJoules,
          arrivingUMoles - departingUMoles, condensedCapacity: CondensedJK(simIdx));
      TemperatureK[simIdx] = temp;
    }
  }
}
