using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Thermal radiation across a face, P = ε·σ·A·(T_A⁴ − T_B⁴).
  ///
  /// Radiation leaves from surfaces, so each side radiates at its structural shell temperature — the
  /// roof, floor or wall skin — not at its air temperature. A region with no shell (a doorway, a bare
  /// test region) falls back to its gas; see <see cref="ThermalMath.UsesShellNode"/>. The sentinel is
  /// the outdoor radiative sink at ambient temperature: 198 K for the space biome, which stands in for
  /// a low-orbit environment with the planet's infrared in view rather than 3 K deep space.
  ///
  /// ε is the true emissivity of the exposed surface. Insulation is not folded into it: its resistance
  /// appears as low conductance between the shell and the rooms it bounds. Against vacuum this is the
  /// only path out, because solid conduction to the sentinel has no gas on the far side to leave on.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeFaceRadiativeFlux : IJobParallelFor
  {
    private const float StefanBoltzmann = 5.670374419e-8f;

    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceRadiativeConductivity;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;

    public float TimeStep;
    public int SentinelRegionIndex;

    [WriteOnly] public NativeArray<float> FaceRadiativeFlux;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      float epsilon = FaceRadiativeConductivity[fIdx];
      float area = FaceSurfaceArea[fIdx];

      if (iA < 0 || iB < 0 || iA > SentinelRegionIndex || iB > SentinelRegionIndex
          || (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          || epsilon <= 0f || area <= 0f)
      {
        FaceRadiativeFlux[fIdx] = 0f;
        return;
      }

      ResolveNode(iA, out float tA, out float capA);
      ResolveNode(iB, out float tB, out float capB);

      float tA4 = tA * tA * tA * tA;
      float tB4 = tB * tB * tB * tB;
      // Heat transfer runs on the game-day clock (ThermalMath.PhysicalSecondsPerSimSecond).
      float flux = epsilon * StefanBoltzmann * area * (tA4 - tB4) * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;

      bool aIsSentinel = iA == SentinelRegionIndex;
      bool bIsSentinel = iB == SentinelRegionIndex;
      float maxFlux = ThermalMath.CalculateMaxEquilibriumJoules(tA, tB, capA, capB, aIsSentinel, bIsSentinel);

      FaceRadiativeFlux[fIdx] = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);
    }

    /// <summary>Temperature and capacity of the surface a region radiates from.</summary>
    private void ResolveNode(int region, out float temperatureK, out float capacity)
    {
      if (region == SentinelRegionIndex)
      {
        temperatureK = TemperatureK[region];
        capacity = 0f; // Unused: CalculateMaxEquilibriumFlux treats the sentinel as unbounded.
        return;
      }

      if (ThermalMath.UsesShellNode(EnclosingThermalCapacity[region], false))
      {
        temperatureK = EnclosingTemperatureK[region];
        capacity = ThermalMath.GetStructureThermalCapacity(EnclosingThermalCapacity[region], temperatureK);
        return;
      }

      temperatureK = TemperatureK[region];
      capacity = ThermalMath.GetRegionThermalCapacity(
          (float)TotalUMoles[region], RegionVolumes[region], MixtureMolarCp[region], temperatureK, condensedCapacity: CondensedJK(region));
    }
  }
}
