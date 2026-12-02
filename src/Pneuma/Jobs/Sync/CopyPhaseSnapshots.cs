using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Jobs.Sync
{
  /// <summary>
  /// Snapshots liquid + solid composition (Current → Previous) for condensable gases only.
  /// Non-condensable gas rows (AntoineA == 0) are always zero and need no copy.
  /// If no gases condense, executes instantly. Each condensable row is one MemCpy call.
  /// </summary>
  [BurstCompile]
  public unsafe struct CopyPhaseSnapshots : IJob
  {
    [ReadOnly] public NativeArray<long> LiquidSrc;
    [WriteOnly] public NativeArray<long> LiquidDst;
    [ReadOnly] public NativeArray<long> SolidSrc;
    [WriteOnly] public NativeArray<long> SolidDst;
    [ReadOnly] public NativeArray<int> CondensableGasIndices;
    public int CondensableGasCount;
    public int RegionStride;

    /// <summary>
    /// Exclusive end of the regions that can hold matter (AtmosphereGrid.LiveRegionEnd). Rows are
    /// copied only up to here, plus the sentinel slot: everything between is unused dynamic pool,
    /// which nothing reads, and is copied from Current on the tick it comes into use. Copying the
    /// whole stride was 2 x 29 x 3216 longs (1.5 MB) a tick on a map that used a third of it.
    /// Zero or less copies the whole stride.
    /// </summary>
    public int LiveEnd;
    public int SentinelIndex;

    public void Execute()
    {
      if (CondensableGasCount == 0) return;

      bool ranged = LiveEnd > 0 && LiveEnd <= RegionStride;
      long rowBytes = (long)(ranged ? LiveEnd : RegionStride) * UnsafeUtility.SizeOf<long>();
      bool copySentinel = ranged && SentinelIndex >= LiveEnd && SentinelIndex < RegionStride;
      long* liqSrc = (long*)LiquidSrc.GetUnsafeReadOnlyPtr();
      long* liqDst = (long*)LiquidDst.GetUnsafePtr();
      long* solSrc = (long*)SolidSrc.GetUnsafeReadOnlyPtr();
      long* solDst = (long*)SolidDst.GetUnsafePtr();

      for (int ci = 0; ci < CondensableGasCount; ci++)
      {
        long offset = (long)CondensableGasIndices[ci] * RegionStride;
        UnsafeUtility.MemCpy(liqDst + offset, liqSrc + offset, rowBytes);
        UnsafeUtility.MemCpy(solDst + offset, solSrc + offset, rowBytes);
        if (copySentinel)
        {
          long s = offset + SentinelIndex;
          liqDst[s] = liqSrc[s];
          solDst[s] = solSrc[s];
        }
      }
    }
  }
}
