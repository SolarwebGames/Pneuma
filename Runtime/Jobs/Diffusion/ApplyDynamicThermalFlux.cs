using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyDynamicThermalFlux : IJob
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceThermalFlux;
    [ReadOnly] public NativeArray<float> FaceRadiativeFlux;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;

    public NativeArray<float> TemperatureK;

    public int FaceCount;
    public int SentinelRegionIndex;
    public int DynamicRegionPoolStart;

    float GetStructuralCap(int regionIdx)
    {
      if (regionIdx < 0 || regionIdx == SentinelRegionIndex || !EnclosingThermalCapacity.IsCreated || regionIdx >= EnclosingThermalCapacity.Length)
        return 0f;
      return EnclosingThermalCapacity[regionIdx] + InternalMassThermalCapacity[regionIdx];
    }
    public void Execute()
    {
      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          continue;

        float flux = FaceThermalFlux[fIdx] + FaceRadiativeFlux[fIdx];
        if (flux == 0f) continue;

        // Only the true sentinel is an infinite reservoir; virtual holder/pipe regions
        // (RegionToRoomIndex == -1) are finite and must still exchange with the sentinel.
        bool aIsSentinel = (iA == SentinelRegionIndex || iA < 0);
        bool bIsSentinel = (iB == SentinelRegionIndex || iB < 0);

        if (MixtureMolarCp.IsCreated && TotalUMoles.IsCreated && RegionVolumes.IsCreated)
        {
          // Read the sentinel's real outdoor temperature for a sentinel side so ΔT reflects
          // the actual region-vs-outdoor gap rather than collapsing to zero.
          float tA = aIsSentinel ? TemperatureK[SentinelRegionIndex] : TemperatureK[iA];
          float tB = bIsSentinel ? TemperatureK[SentinelRegionIndex] : TemperatureK[iB];

          float capA = 0f;
          float capB = 0f;

          if (!aIsSentinel && iA >= 0 && iA < MixtureMolarCp.Length)
          {
            capA = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], tA, GetStructuralCap(iA));
          }

          if (!bIsSentinel && iB >= 0 && iB < MixtureMolarCp.Length)
          {
            capB = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], tB, GetStructuralCap(iB));
          }

          float maxFlux = ThermalMath.CalculateMaxEquilibriumFlux(tA - tB, capA, capB, aIsSentinel, bIsSentinel);
          flux = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);
        }

        if (!aIsSentinel)
        {
          float temp = TemperatureK[iA];
          ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], -flux, GetStructuralCap(iA));
          TemperatureK[iA] = temp;
        }

        if (!bIsSentinel)
        {
          float temp = TemperatureK[iB];
          ThermalMath.ApplyHeat(ref temp, (float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], flux, GetStructuralCap(iB));
          TemperatureK[iB] = temp;
        }
      }
    }
  }
}