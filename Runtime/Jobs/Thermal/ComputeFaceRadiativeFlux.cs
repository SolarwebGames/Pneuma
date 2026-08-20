using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeFaceRadiativeFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceRadiativeConductivity;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;

    public float TimeStep;
    public int SentinelRegionIndex;

    [WriteOnly] public NativeArray<float> FaceRadiativeFlux;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
      {
        FaceRadiativeFlux[fIdx] = 0f;
        return;
      }

      float epsilon = FaceRadiativeConductivity[fIdx];
      if (epsilon <= 0f)
      {
        FaceRadiativeFlux[fIdx] = 0f;
        return;
      }

      float tA = TemperatureK[iA];
      float tB = TemperatureK[iB];

      // Stefan-Boltzmann law: P = epsilon * sigma * A * (T_A^4 - T_B^4)
      float tA4 = tA * tA * tA * tA;
      float tB4 = tB * tB * tB * tB;
      float flux = epsilon * 5.670374419e-8f * FaceSurfaceArea[fIdx] * (tA4 - tB4) * TimeStep;

      if (MixtureMolarCp.IsCreated && TotalUMoles.IsCreated && RegionVolumes.IsCreated)
      {
        // Only the true sentinel is an infinite reservoir. Virtual holder/pipe regions
        // have no RimWorld room (RegionToRoomIndex == -1) but are finite-capacity regions
        // that must still radiate to the outdoor sentinel — do not treat them as sentinels.
        bool aIsSentinel = (iA == SentinelRegionIndex || iA < 0);
        bool bIsSentinel = (iB == SentinelRegionIndex || iB < 0);

        float capA = 0f;
        float capB = 0f;

        if (!aIsSentinel && iA >= 0 && iA < MixtureMolarCp.Length)
        {
          float structCapA = (EnclosingThermalCapacity.IsCreated && iA < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[iA] + InternalMassThermalCapacity[iA]) : 0f;
          capA = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], tA, structCapA);
        }

        if (!bIsSentinel && iB >= 0 && iB < MixtureMolarCp.Length)
        {
          float structCapB = (EnclosingThermalCapacity.IsCreated && iB < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[iB] + InternalMassThermalCapacity[iB]) : 0f;
          capB = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], tB, structCapB);
        }

        float maxFlux = ThermalMath.CalculateMaxEquilibriumFlux(tA - tB, capA, capB, aIsSentinel, bIsSentinel);
        flux = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);
      }

      FaceRadiativeFlux[fIdx] = flux;
    }
  }
}
