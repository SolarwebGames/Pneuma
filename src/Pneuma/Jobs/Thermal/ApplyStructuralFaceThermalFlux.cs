using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Applies each static region's share of solid conduction (ComputeEnclosingFaceThermalFlux) and
  /// radiation (ComputeFaceRadiativeFlux) to the node that carries it — the shell, or the gas where the
  /// region has no shell or is the air side of a vessel wall. The choice is
  /// <see cref="ThermalMath.UsesShellNode"/>, the same one the compute jobs made, so what one side
  /// loses the other gains.
  ///
  /// Each region writes only its own slots, so regions apply in parallel. No clamp on a region's total:
  /// conservation rests on both sides reading the same per-face value, and truncating one side's sum
  /// would leave the other applying the full amount.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyEnclosingFaceThermalFlux : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> RegionFaceOffsets, RegionFaceCounts, RegionFaceIndices;
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<byte> FaceType;

    [ReadOnly] public NativeArray<float> EnclosingFaceThermalFlux;
    [ReadOnly] public NativeArray<float> FaceRadiativeFlux;

    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float> EnclosingTemperatureK;
    public NativeArray<float> TemperatureK;
    /// <summary>Optional per-region rounding carry (RegionPhysicsBuffer.GasHeatCarryJ).</summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> GasHeatCarryJ;

    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    public int SentinelIndex;

    public void Execute(int index)
    {
      int simIdx = ActiveRegionIndices[index];
      if (simIdx < 0 || simIdx >= SentinelIndex) return;

      int offset = RegionFaceOffsets[simIdx];
      int count = RegionFaceCounts[simIdx];

      float shellCapacity = EnclosingThermalCapacity[simIdx];
      bool radiatesFromShell = ThermalMath.UsesShellNode(shellCapacity, false);

      float shellJoules = 0f;
      float gasJoules = 0f;

      for (int i = 0; i < count; i++)
      {
        int fIdx = RegionFaceIndices[offset + i];
        bool isA = FaceRegionA[fIdx] == simIdx;
        float direction = isA ? -1f : 1f;

        float solid = EnclosingFaceThermalFlux[fIdx] * direction;
        float radiative = FaceRadiativeFlux[fIdx] * direction;

        bool airSide = !isA && ThermalMath.IsVesselFace(FaceType[fIdx]);
        if (ThermalMath.UsesShellNode(shellCapacity, airSide)) shellJoules += solid;
        else gasJoules += solid;

        if (radiatesFromShell) shellJoules += radiative;
        else gasJoules += radiative;
      }

      if (shellJoules != 0f)
      {
        float shellTemp = EnclosingTemperatureK[simIdx];
        ThermalMath.ApplyStructureHeat(ref shellTemp, shellCapacity, shellJoules);
        EnclosingTemperatureK[simIdx] = shellTemp;
      }

      if (gasJoules != 0f)
      {
        float gasTemp = TemperatureK[simIdx];
        if (GasHeatCarryJ.IsCreated)
        {
          float carry = GasHeatCarryJ[simIdx];
          ThermalMath.ApplyHeat(ref gasTemp, ref carry, (float)TotalUMoles[simIdx], RegionVolumes[simIdx], MixtureMolarCp[simIdx], gasJoules, condensedCapacity: CondensedJK(simIdx));
          GasHeatCarryJ[simIdx] = carry;
        }
        else
          ThermalMath.ApplyHeat(ref gasTemp, (float)TotalUMoles[simIdx], RegionVolumes[simIdx], MixtureMolarCp[simIdx], gasJoules, condensedCapacity: CondensedJK(simIdx));
        TemperatureK[simIdx] = gasTemp;
      }
    }
  }
}
