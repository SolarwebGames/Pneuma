using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Applies the accumulated per-region flux deltas to the composition arrays, and zeroes each
  /// delta as it is consumed so the pending buffers start the next tick clean.
  ///
  /// Runs over every region that can hold gas (static + live dynamic slots), not the active list:
  /// the diffusion jobs compute flux for every face regardless of endpoint activity. If application
  /// were gated on activity, flux across an active↔inactive face would be applied on one side and
  /// left pending on the other, creating or destroying gas. Regions that receive a nonzero delta are
  /// woken via ActiveTicks.
  ///
  /// Zero-on-consume replaces the old per-tick clear pass. It holds because accumulation only writes
  /// regions referenced by a face, faces only reference live regions or the sentinel (which is never
  /// written), and every live region lies below the scheduled range end.
  ///
  /// Gas-outer / region-inner over each batch so the rows stream sequentially and vectorize. Liquid
  /// and solid rows are only visited for condensable gases; the others are always zero.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct ApplyConservativeRegionFlux : IJobParallelForBatch
  {
    public const int MaxBatch = 128;

    [NativeDisableParallelForRestriction] public NativeArray<long> PendingGasDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingLiquidDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingSolidDelta;

    [NativeDisableParallelForRestriction] public NativeArray<long> uMoles;
    [NativeDisableParallelForRestriction] public NativeArray<long> LiquidUMoles;
    [NativeDisableParallelForRestriction] public NativeArray<long> SolidUMoles;
    [NativeDisableParallelForRestriction] public NativeArray<long> RegionNetFlux;
    public NativeArray<int> ActiveTicks;
    public int HysteresisTicks;

    [ReadOnly] public NativeArray<int> CondensableGasIndices;
    public int CondensableGasCount;

    public int GasCount;
    public int RegionStride;

    public void Execute(int startIndex, int count)
    {
      byte* touched = stackalloc byte[MaxBatch];
      for (int j = 0; j < count; j++) touched[j] = 0;

      long* pGasDelta = (long*)PendingGasDelta.GetUnsafePtr();
      long* pGas = (long*)uMoles.GetUnsafePtr();
      long* pNet = (long*)RegionNetFlux.GetUnsafePtr();

      for (int g = 0; g < GasCount; g++)
      {
        long* d = pGasDelta + (g * RegionStride + startIndex);
        long* u = pGas + (g * RegionStride + startIndex);
        long* net = pNet + (g * RegionStride + startIndex);

        for (int j = 0; j < count; j++)
        {
          long delta = d[j];
          bool hasDelta = delta != 0;
          u[j] = math.select(u[j], math.max(0L, u[j] + delta), hasDelta);
          net[j] = math.select(net[j], delta, hasDelta);
          touched[j] |= (byte)(hasDelta ? 1 : 0);
          d[j] = 0;
        }
      }

      if (CondensableGasCount > 0)
      {
        long* pLiqDelta = (long*)PendingLiquidDelta.GetUnsafePtr();
        long* pSolDelta = (long*)PendingSolidDelta.GetUnsafePtr();
        long* pLiq = (long*)LiquidUMoles.GetUnsafePtr();
        long* pSol = (long*)SolidUMoles.GetUnsafePtr();

        for (int ci = 0; ci < CondensableGasCount; ci++)
        {
          int rowStart = CondensableGasIndices[ci] * RegionStride + startIndex;
          ApplyPhaseRow(pLiqDelta + rowStart, pLiq + rowStart, touched, count);
          ApplyPhaseRow(pSolDelta + rowStart, pSol + rowStart, touched, count);
        }
      }

      for (int j = 0; j < count; j++)
      {
        if (touched[j] != 0) ActiveTicks[startIndex + j] = HysteresisTicks;
      }
    }

    private static void ApplyPhaseRow(long* d, long* u, byte* touched, int count)
    {
      for (int j = 0; j < count; j++)
      {
        long delta = d[j];
        bool hasDelta = delta != 0;
        u[j] = math.select(u[j], math.max(0L, u[j] + delta), hasDelta);
        touched[j] |= (byte)(hasDelta ? 1 : 0);
        d[j] = 0;
      }
    }
  }
}
