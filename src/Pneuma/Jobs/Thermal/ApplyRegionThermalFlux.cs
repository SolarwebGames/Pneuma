using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Applies the convective counterflow computed by ComputeFaceThermalFlux to each static region's
  /// gas. Solid conduction and radiation reach structure through ApplyEnclosingFaceThermalFlux instead.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyRegionThermalFlux : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> RegionFaceOffsets, RegionFaceCounts, RegionFaceIndices;
    [ReadOnly] public NativeArray<int> FaceRegionA;

    [ReadOnly] public NativeArray<float> FaceThermalFlux;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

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

      float totalJoulesNet = 0;

      for (int i = 0; i < count; i++)
      {
        int fIdx = RegionFaceIndices[offset + i];
        float direction = (FaceRegionA[fIdx] == simIdx) ? -1.0f : 1.0f;
        totalJoulesNet += FaceThermalFlux[fIdx] * direction;
      }

      if (totalJoulesNet == 0f) return;

      // Deliberately no clamp on the total here. This job is Jacobi — every region sums its own
      // faces independently — and conservation rests on the pairing, A losing exactly what B gains
      // because both read the same FaceThermalFlux entry. Truncating one region's total after the
      // fact breaks that: the neighbour never learns the clamp bit and still applies the full amount,
      // so energy is created or destroyed on every tick a clamp engages. The leak was rectified, not
      // random — the sentinel is an infinite reservoir, never clamped and re-pinned to ambient each
      // tick, so rooms had their gains truncated while their losses to space went through in full and
      // drifted below ambient. Any limit belongs on the shared value in the compute job.
      float temp = TemperatureK[simIdx];
      if (GasHeatCarryJ.IsCreated)
      {
        float carry = GasHeatCarryJ[simIdx];
        ThermalMath.ApplyHeat(ref temp, ref carry, (float)TotalUMoles[simIdx], RegionVolumes[simIdx], MixtureMolarCp[simIdx], totalJoulesNet, condensedCapacity: CondensedJK(simIdx));
        GasHeatCarryJ[simIdx] = carry;
      }
      else
        ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[simIdx], RegionVolumes[simIdx], MixtureMolarCp[simIdx], totalJoulesNet, condensedCapacity: CondensedJK(simIdx));
      TemperatureK[simIdx] = temp;
    }
  }
}
