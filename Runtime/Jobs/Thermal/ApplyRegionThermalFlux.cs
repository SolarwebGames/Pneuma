using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyRegionThermalFlux : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> RegionFaceOffsets, RegionFaceCounts, RegionFaceIndices;
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;

    [ReadOnly] public NativeArray<float> FaceThermalFlux;
    [ReadOnly] public NativeArray<float> FaceRadiativeFlux;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;

    public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    public int SentinelIndex;

    public void Execute(int index)
    {
      int simIdx = ActiveRegionIndices[index];
      if (simIdx == SentinelIndex) return;

      int offset = RegionFaceOffsets[simIdx];
      int count = RegionFaceCounts[simIdx];

      float totalJoulesNet = 0;

      for (int i = 0; i < count; i++)
      {
        int fIdx = RegionFaceIndices[offset + i];
        int iA = FaceRegionA[fIdx];
        int iB = (FaceRegionB.IsCreated && fIdx < FaceRegionB.Length) ? FaceRegionB[fIdx] : SentinelIndex;

        float jointFlux = FaceThermalFlux[fIdx] + FaceRadiativeFlux[fIdx];

        if (jointFlux != 0f && MixtureMolarCp.IsCreated && TotalUMoles.IsCreated && RegionVolumes.IsCreated)
        {
          // Use the real region temperatures (and the sentinel's real outdoor temperature)
          // for the clamp so a face against the sentinel reflects the actual region-vs-
          // outdoor difference, matching the compute jobs. A sentinel/out-of-range neighbor
          // reads the sentinel's own temperature rather than collapsing ΔT to zero.
          float tA = (iA == SentinelIndex || iA < 0) ? TemperatureK[SentinelIndex] : TemperatureK[iA];
          float tB = (iB == SentinelIndex || iB < 0) ? TemperatureK[SentinelIndex] : TemperatureK[iB];
          // Only the true sentinel is an infinite reservoir; virtual holder/pipe regions
          // (RegionToRoomIndex == -1) are finite and must still exchange with the sentinel.
          bool aIsSentinel = (iA == SentinelIndex || iA < 0);
          bool bIsSentinel = (iB == SentinelIndex || iB < 0);

          float capA = 0f;
          float capB = 0f;

          if (!aIsSentinel && iA >= 0 && iA < MixtureMolarCp.Length)
          {
            float sCapA = (EnclosingThermalCapacity.IsCreated && iA < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[iA] + InternalMassThermalCapacity[iA]) : 0f;
            capA = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], tA, sCapA);
          }

          if (!bIsSentinel && iB >= 0 && iB < MixtureMolarCp.Length)
          {
            float sCapB = (EnclosingThermalCapacity.IsCreated && iB < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[iB] + InternalMassThermalCapacity[iB]) : 0f;
            capB = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], tB, sCapB);
          }

          float maxFlux = ThermalMath.CalculateMaxEquilibriumFlux(tA - tB, capA, capB, aIsSentinel, bIsSentinel);
          jointFlux = ThermalMath.ClampToEquilibriumFlux(jointFlux, maxFlux);
        }

        float direction = (iA == simIdx) ? -1.0f : 1.0f;
        totalJoulesNet += jointFlux * direction;
      }

      float temp = TemperatureK[simIdx];
      float structuralCap = (EnclosingThermalCapacity.IsCreated && simIdx >= 0 && simIdx < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[simIdx] + InternalMassThermalCapacity[simIdx]) : 0f;
      ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[simIdx], RegionVolumes[simIdx], MixtureMolarCp[simIdx], totalJoulesNet, structuralCap);
      TemperatureK[simIdx] = temp;
    }
  }
}