using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Applies the surface-film exchange from ComputeStructureAndMassGasThermalExchange: each structural
  /// node gives up exactly what the gas receives. Every node is divided by its own capacity — the gas by
  /// the gas alone — and each exchange is clamped to the equilibrium of the pair so a small gas volume
  /// against massive walls cannot overshoot.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyStructureAndMassGasThermalExchange : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<float> EnclosingGasHeatFlux;
    [ReadOnly] public NativeArray<float> InternalMassGasHeatFlux;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float> TemperatureK;
    public NativeArray<float> EnclosingTemperatureK;
    public NativeArray<float> InternalMassTemperatureK;

    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    public int SentinelIndex;

    public void Execute(int index)
    {
      int rIdx = ActiveRegionIndices[index];
      if (rIdx < 0 || rIdx == SentinelIndex) return;

      float eFlux = EnclosingGasHeatFlux[rIdx];
      float iFlux = InternalMassGasHeatFlux[rIdx];
      ApplyPair(rIdx, eFlux, iFlux, CondensedJK(rIdx),
          ref TemperatureK, ref EnclosingTemperatureK, ref InternalMassTemperatureK,
          TotalUMoles, RegionVolumes, MixtureMolarCp, EnclosingThermalCapacity, InternalMassThermalCapacity);
    }

    internal static void ApplyPair(
        int rIdx, float eFlux, float iFlux, float condensedJK,
        ref NativeArray<float> TemperatureK,
        ref NativeArray<float> EnclosingTemperatureK,
        ref NativeArray<float> InternalMassTemperatureK,
        NativeArray<long> TotalUMoles,
        NativeArray<float> RegionVolumes,
        NativeArray<float> MixtureMolarCp,
        NativeArray<float> EnclosingThermalCapacity,
        NativeArray<float> InternalMassThermalCapacity)
    {
      if (math.abs(eFlux) < 1e-10f && math.abs(iFlux) < 1e-10f) return;

      // Every node moves along the integrated capacity curve (ThermalMath.AddEnergy), and each
      // exchange is clamped to the pair's equilibrium on that curve. Dividing by capacity * factor(T)
      // at each node's own temperature instead let a few moles flashed to ~1e5 K by a heater hand
      // their walls ~100x the energy they gave up, because the gas was priced at ~100x the capacity
      // it had been heated at.
      float gasT = TemperatureK[rIdx];
      float gasBase = ThermalMath.GetRegionBaseThermalCapacity(
          (float)TotalUMoles[rIdx], RegionVolumes[rIdx], MixtureMolarCp[rIdx], condensedCapacity: condensedJK);

      if (gasBase <= 1e-6f) return;

      // 1. Enclosing structure. Flux is positive into the gas.
      float eBase = math.max(0f, EnclosingThermalCapacity[rIdx]);
      if (eBase > 1e-6f && math.abs(eFlux) > 1e-10f)
      {
        float oldTemp = EnclosingTemperatureK[rIdx];
        float maxFlux = ThermalMath.EquilibriumJoules(eBase, oldTemp, gasBase, gasT);
        if (math.abs(eFlux) > math.abs(maxFlux)) eFlux = maxFlux;

        float newTemp = ThermalMath.AddEnergy(oldTemp, eBase, -eFlux);
        EnclosingTemperatureK[rIdx] = newTemp;

        // Gas receives exactly what the structure gave up (the 1 K floor aside).
        gasT = ThermalMath.AddEnergy(gasT, gasBase, -ThermalMath.EnergyBetween(eBase, oldTemp, newTemp));
      }

      // 2. Internal mass, against the gas temperature the shell exchange just left.
      float iBase = math.max(0f, InternalMassThermalCapacity[rIdx]);
      if (iBase > 1e-6f && math.abs(iFlux) > 1e-10f)
      {
        float oldTemp = InternalMassTemperatureK[rIdx];
        float maxFlux = ThermalMath.EquilibriumJoules(iBase, oldTemp, gasBase, gasT);
        if (math.abs(iFlux) > math.abs(maxFlux)) iFlux = maxFlux;

        float newTemp = ThermalMath.AddEnergy(oldTemp, iBase, -iFlux);
        InternalMassTemperatureK[rIdx] = newTemp;

        gasT = ThermalMath.AddEnergy(gasT, gasBase, -ThermalMath.EnergyBetween(iBase, oldTemp, newTemp));
      }

      TemperatureK[rIdx] = gasT;
    }
  }

  /// <summary>
  /// Fused compute + apply surface-film exchange between each active region's gas and its shell and
  /// internal mass, eliminating a job dispatch and intermediate buffer round-trip.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ProcessStructureAndMassGasThermalExchange : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> EnclosingThermalConductance;
    [ReadOnly] public NativeArray<float> InternalMassThermalConductance;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<float> MixtureThermalConductivity;
    [ReadOnly] public NativeArray<float> MeanAirSpeedMS;
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float> TemperatureK;
    public NativeArray<float> EnclosingTemperatureK;
    public NativeArray<float> InternalMassTemperatureK;

    [WriteOnly] public NativeArray<float> EnclosingGasHeatFlux;
    [WriteOnly] public NativeArray<float> InternalMassGasHeatFlux;

    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    public float TimeStep;
    public int SentinelIndex;

    public void Execute(int index)
    {
      int rIdx = ActiveRegionIndices[index];
      if (rIdx < 0 || rIdx == SentinelIndex)
      {
        if (rIdx >= 0)
        {
          EnclosingGasHeatFlux[rIdx] = 0f;
          InternalMassGasHeatFlux[rIdx] = 0f;
        }
        return;
      }

      float gasTemp = TemperatureK[rIdx];
      float thermalK = MixtureThermalConductivity.IsCreated ? MixtureThermalConductivity[rIdx] : 0f;
      float airSpeed = MeanAirSpeedMS.IsCreated ? MeanAirSpeedMS[rIdx] : 0f;
      float film = ThermalMath.FilmGasFactor(PressureKpa[rIdx], MixtureMolarCp[rIdx], thermalK)
                 * ThermalMath.ForcedConvectionFilmMultiplier(airSpeed);
      // Wall films run on the game-day clock (PhysicalSecondsPerSimSecond), like the pumps that move
      // the gas: a slow pumpdown chilled room air ~90 K below its walls because gas left 86x faster
      // than the walls could warm what stayed, freezing Ketha ammonia out of the air. ApplyPair clamps
      // each exchange to the pair's equilibrium, so the stiffer film cannot overshoot.
      float filmSeconds = TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
      float eFlux = EnclosingThermalConductance[rIdx] * film * (EnclosingTemperatureK[rIdx] - gasTemp) * filmSeconds;
      float iFlux = InternalMassThermalConductance[rIdx] * film * (InternalMassTemperatureK[rIdx] - gasTemp) * filmSeconds;

      EnclosingGasHeatFlux[rIdx] = eFlux;
      InternalMassGasHeatFlux[rIdx] = iFlux;

      float condensedJK = CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[rIdx] : 0f;
      ApplyStructureAndMassGasThermalExchange.ApplyPair(
          rIdx, eFlux, iFlux, condensedJK,
          ref TemperatureK, ref EnclosingTemperatureK, ref InternalMassTemperatureK,
          TotalUMoles, RegionVolumes, MixtureMolarCp, EnclosingThermalCapacity, InternalMassThermalCapacity);
    }
  }
}
