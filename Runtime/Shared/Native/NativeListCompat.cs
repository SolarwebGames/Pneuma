using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;

namespace SolarWeb.Pneuma.Native
{
  /// <summary>
  /// Container members Pneuma uses that RimWorld 1.7's Unity compatibility layer does not provide.
  /// </summary>
  public static unsafe class NativeListCompat
  {
    /// <summary>
    /// A view of the list for consumption by a job whose iteration count is the list's length at
    /// execution time, replacing <c>NativeList&lt;T&gt;.AsDeferredJobArray()</c>.
    ///
    /// Unity deferred both the pointer and the length until the job ran. Here the view is taken at
    /// schedule time, which is safe for Pneuma's usage because of two invariants:
    ///
    ///  1. <b>The iteration count is still deferred.</b> The compat layer's
    ///     <c>IJobParallelForDefer.Schedule(list, ...)</c> reads <c>list.Length</c> inside an outer
    ///     job, so the number of indices a consumer is invoked with is the live length — the
    ///     producer (GatherActiveIndices and friends) has already run by then.
    ///  2. <b>The buffer never moves mid-tick.</b> These lists are allocated once at grid build with
    ///     a fixed capacity and only ever appended to via <c>AddNoResize</c> — see the comments in
    ///     AtmosphereEvents and DynamicRegionBuffer, which size them up front precisely so a
    ///     parallel job never triggers a reallocation. So the pointer captured here stays valid.
    ///
    /// The view's length is widened to the list's <b>capacity</b> rather than left at the live
    /// length. AsArray() snapshots the length at schedule time, which is typically zero here — the
    /// list is cleared at the top of the tick and refilled by the producer job — and some consumers
    /// guard on it, e.g. <c>DetectIgnition</c> does
    /// <c>if (index >= ActiveRegionIndices.Length) return;</c>. Left stale, that guard rejects every
    /// index and the job silently does nothing. Capacity is the right width because the buffer is
    /// allocated to capacity up front and the real iteration count still comes from the scheduler.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static NativeArray<T> AsDeferredJobArray<T>(this NativeList<T> list) where T : unmanaged
        => list.IsCreated
            ? NativeListAccess.WithLength(list.AsArray(), list.Capacity)
            : list.AsArray();

    /// <summary>
    /// In-place sort with a comparer. The compat layer's <c>NativeSortExtension.Sort</c> only accepts
    /// a <c>NativeList&lt;T&gt;</c>, but ExchangerSimulator sorts a <c>GetSubArray</c> slice.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Sort<T, TComparer>(this NativeArray<T> array, TComparer comparer)
        where T : unmanaged
        where TComparer : IComparer<T>
    {
      if (!array.IsCreated || array.Length < 2) return;
      System.MemoryExtensions.Sort(new System.Span<T>(array.GetUnsafePtr(), array.Length), comparer);
    }
  }
}
