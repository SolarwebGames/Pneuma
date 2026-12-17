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

      float currentGasTemp = TemperatureK[rIdx];
      float gasCap = ThermalMath.GetRegionThermalCapacity(
          (float)TotalUMoles[rIdx], RegionVolumes[rIdx], MixtureMolarCp[rIdx], currentGasTemp, condensedCapacity: condensedJK);

      if (gasCap <= 1e-6f) return;

      float totalActualFlux = 0f;

      // 1. Enclosing structure. Flux is positive into the gas.
      float eCap = ThermalMath.GetStructureThermalCapacity(EnclosingThermalCapacity[rIdx], EnclosingTemperatureK[rIdx]);
      if (eCap > 1e-6f && math.abs(eFlux) > 1e-10f)
      {
        float dT = EnclosingTemperatureK[rIdx] - currentGasTemp;
        float maxFlux = dT * (gasCap * eCap) / (gasCap + eCap);
        if (math.abs(eFlux) > math.abs(maxFlux)) eFlux = maxFlux;

        float oldTemp = EnclosingTemperatureK[rIdx];
        float newTemp = math.max(1f, oldTemp - eFlux / eCap);
        EnclosingTemperatureK[rIdx] = newTemp;

        float actualFlux = -(newTemp - oldTemp) * eCap;
        totalActualFlux += actualFlux;
        currentGasTemp += actualFlux / gasCap;
      }

      // 2. Internal mass, against the gas temperature the shell exchange just left.
      float iCap = ThermalMath.GetStructureThermalCapacity(InternalMassThermalCapacity[rIdx], InternalMassTemperatureK[rIdx]);
      if (iCap > 1e-6f && math.abs(iFlux) > 1e-10f)
      {
        float dT = InternalMassTemperatureK[rIdx] - currentGasTemp;
        float maxFlux = dT * (gasCap * iCap) / (gasCap + iCap);
        if (math.abs(iFlux) > math.abs(maxFlux)) iFlux = maxFlux;

        float oldTemp = InternalMassTemperatureK[rIdx];
        float newTemp = math.max(1f, oldTemp - iFlux / iCap);
        InternalMassTemperatureK[rIdx] = newTemp;

        float actualFlux = -(newTemp - oldTemp) * iCap;
        totalActualFlux += actualFlux;
      }

      // 3. Gas receives exactly what the structure gave up.
      TemperatureK[rIdx] = math.max(1f, TemperatureK[rIdx] + totalActualFlux / gasCap);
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
      float film = ThermalMath.FilmGasFactor(PressureKpa[rIdx], MixtureMolarCp[rIdx]);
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
