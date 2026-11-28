using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.Data;

namespace SolarWeb.Pneuma.Jobs.UI
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct PrepareAmbientGasVFXJob : IJob
  {
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    [ReadOnly] public NativeArray<float> MolarFractions; // Stride * GasCount
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float4> GasInGameColor;
    [ReadOnly] public NativeArray<float> GasMolarMass;
    [ReadOnly] public NativeArray<int> RegionMinX;
    [ReadOnly] public NativeArray<int> RegionMaxX;
    [ReadOnly] public NativeArray<int> RegionMinZ;
    [ReadOnly] public NativeArray<int> RegionMaxZ;

    public NativeList<AmbientGasPointData> OutAmbientPoints;

    public int ActiveRegionCount;
    public int GasCount;
    public int RegionStride;
    public float VisibilityThresholdMoles;

    public void Execute()
    {
      for (int i = 0; i < ActiveRegionCount; i++)
      {
        int rIdx = ActiveRegionIndices[i];
        float totalMoles = TotalUMoles[rIdx] / 1e6f;
        if (totalMoles < VisibilityThresholdMoles) continue; // Vacuum or near-vacuum

        float bestWeight = 0f;
        int bestGasIdx = -1;
        float bestFrac = 0f;

        for (int g = 0; g < GasCount; g++)
        {
          float alpha = GasInGameColor[g].w;
          if (alpha <= 0.01f) continue; // Invisible in-world gas (e.g. N2, O2, H2, He)

          float frac = MolarFractions[g * RegionStride + rIdx];
          float weight = frac * alpha;
          if (weight > bestWeight)
          {
            bestWeight = weight;
            bestGasIdx = g;
            bestFrac = frac;
          }
        }

        // Skip regions containing only invisible air or trace amounts of tinted gases
        if (bestGasIdx == -1 || bestWeight < 0.005f) continue;

        float4 color = GasInGameColor[bestGasIdx];
        float molarMass = GasMolarMass[bestGasIdx];

        int minX = RegionMinX[rIdx];
        int maxX = RegionMaxX[rIdx];
        int minZ = RegionMinZ[rIdx];
        int maxZ = RegionMaxZ[rIdx];

        float centerX = (minX + maxX + 1) * 0.5f;
        float centerZ = (minZ + maxZ + 1) * 0.5f;
        float halfX = math.max(0.5f, (maxX - minX + 1) * 0.5f);
        float halfZ = math.max(0.5f, (maxZ - minZ + 1) * 0.5f);

        float pressureFactor = math.saturate(totalMoles / 100f);
        float concentrationFactor = math.saturate(bestFrac * 3.5f);
        float intensity = pressureFactor * concentrationFactor;

        OutAmbientPoints.Add(new AmbientGasPointData
        {
          Position = new float3(centerX, 0, centerZ),
          Color = color,
          HalfExtents = new float2(halfX, halfZ),
          Intensity = intensity,
          MolarMass = molarMass
        });
      }
    }
  }
}
