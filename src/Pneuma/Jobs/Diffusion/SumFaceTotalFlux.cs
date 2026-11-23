using System.Numerics;
using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Scheduling;
using SolarWeb.Pneuma.Simd;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Batched job that sums gas flux and heat-capacity-weighted flux (flux * Cp) across all gases
  /// for each face, gas-outer / face-inner so FaceGasFlux streams sequentially with SIMD.
  /// Results are stored in FaceTotalGasFlux (used by liquid entrainment &amp; advective mass balance)
  /// and FaceTotalHeatCapFlux (used by ApplyRegionAdvectiveThermal / ApplyDynamicAdvectiveThermal).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct SumFaceTotalFlux : IJobParallelForBatch
  {
    public const int MaxBatch = 128;

    [ReadOnly] public NativeArray<float> FaceGasFlux; // layout: g * FaceStride + fIdx
    [ReadOnly] public NativeArray<float> GasMolarHeatCapacityCp;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceTotalGasFlux;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceTotalHeatCapFlux;

    public int GasCount;
    public int FaceStride;

    public void Execute(int startIndex, int count)
    {
      float* pFlux = (float*)FaceGasFlux.GetUnsafeReadOnlyPtr();
      float* pTotalGas = (float*)FaceTotalGasFlux.GetUnsafePtr() + startIndex;
      float* pTotalHeat = (float*)FaceTotalHeatCapFlux.GetUnsafePtr() + startIndex;

      for (int j = 0; j < count; j++)
      {
        pTotalGas[j] = 0f;
        pTotalHeat[j] = 0f;
      }

      bool useVec = FluxKernels.UseVector && Vector.IsHardwareAccelerated;
      int w = Vector<float>.Count;

      for (int g = 0; g < GasCount; g++)
      {
        float* row = pFlux + (g * FaceStride + startIndex);
        float cp = GasMolarHeatCapacityCp[g];

        int j = 0;
        if (useVec)
        {
          var vCp = new Vector<float>(cp);
          for (; j <= count - w; j += w)
          {
            Vector<float> vf = Vector.LoadUnsafe(ref *(row + j));
            (Vector.LoadUnsafe(ref *(pTotalGas + j)) + vf).StoreUnsafe(ref *(pTotalGas + j));
            (Vector.LoadUnsafe(ref *(pTotalHeat + j)) + vf * vCp).StoreUnsafe(ref *(pTotalHeat + j));
          }
        }
        for (; j < count; j++)
        {
          float f = row[j];
          pTotalGas[j] += f;
          pTotalHeat[j] += f * cp;
        }
      }
    }
  }
}
