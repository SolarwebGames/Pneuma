using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Unity.Collections;

namespace SolarWeb.Pneuma.Native
{
  /// <summary>
  /// Header layout of <see cref="NativeList{T}"/> in RimWorld 1.7's compatibility layer
  /// (<c>Unity.Collections.NativeListHeader</c>, which is <c>internal</c> there).
  ///
  /// Mirrored rather than referenced because <see cref="ParallelWriter{T}"/> has to bump the list's
  /// length atomically, and the compat layer exposes no way to do that:
  /// <c>NativeListUnsafeUtility</c> hands out only the data pointer, and <c>NativeQueue</c> is the
  /// only container that ships a ParallelWriter. <see cref="NativeListAccess.AssertLayout"/> guards
  /// the assumption.
  /// </summary>
  [StructLayout(LayoutKind.Sequential)]
  public unsafe struct NativeListHeaderLayout
  {
    public void* Buffer;
    public int Length;
    public int Capacity;
    public Allocator Allocator;
  }

  /// <summary>
  /// Header layout of <see cref="NativeArray{T}"/> in RimWorld 1.7's compatibility layer. Mirrored
  /// so <see cref="NativeListCompat.AsDeferredJobArray"/> can widen a view's length to the backing
  /// list's capacity; the compat layer's pointer+length constructor is <c>internal</c>.
  /// </summary>
  [StructLayout(LayoutKind.Sequential)]
  public unsafe struct NativeArrayHeaderLayout
  {
    public void* Buffer;
    public int Length;
    public Allocator Allocator;
    public byte OwnsBuffer;
  }

  public static unsafe class NativeListAccess
  {
    /// <summary>
    /// Reinterprets a NativeList handle as its header pointer.
    ///
    /// Safe in the sense that matters: <c>NativeList&lt;T&gt;</c> in the compat layer is a struct whose
    /// only field is <c>NativeListHeader*</c>, so the handle is pointer-sized and its bit pattern
    /// *is* that pointer. <see cref="AssertLayout"/> verifies the size at startup, so a future
    /// change to the compat layer fails loudly instead of corrupting memory.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static NativeListHeaderLayout* HeaderOf<T>(NativeList<T> list) where T : unmanaged
        => *(NativeListHeaderLayout**)&list;

    /// <summary>
    /// Returns <paramref name="array"/> with its length overwritten. Used to widen a deferred view
    /// to the backing buffer's capacity so bounds-style guards inside jobs see a usable length.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static NativeArray<T> WithLength<T>(NativeArray<T> array, int length) where T : unmanaged
    {
      ((NativeArrayHeaderLayout*)&array)->Length = length;
      return array;
    }

    private static int layoutChecked;

    /// <summary>
    /// Verifies the mirrored layout still matches. Call once during simulation startup; cheap after
    /// the first call. Throws rather than returning a flag because every caller of
    /// <see cref="ParallelWriter{T}"/> would corrupt the heap if the assumption broke.
    /// </summary>
    public static void AssertLayout()
    {
      if (Interlocked.CompareExchange(ref layoutChecked, 1, 0) != 0) return;

      if (sizeof(NativeList<int>) != sizeof(void*))
        throw new InvalidOperationException(
            $"NativeList<T> is {sizeof(NativeList<int>)} bytes, expected {sizeof(void*)} " +
            "(a single header pointer). RimWorld's Unity compatibility layer has changed its " +
            "NativeList layout; SolarWeb.Pneuma.Native.ParallelWriter must be updated.");

      // Round-trip a real list through the mirrored header to confirm the field offsets.
      var probe = new NativeList<int>(4, Allocator.Persistent);
      try
      {
        probe.Add(11);
        probe.Add(22);
        var h = HeaderOf(probe);
        if (h == null || h->Length != 2 || h->Capacity < 4 || ((int*)h->Buffer)[1] != 22)
          throw new InvalidOperationException(
              "NativeListHeaderLayout does not match RimWorld's NativeListHeader " +
              $"(saw Length={h->Length}, Capacity={h->Capacity}). " +
              "SolarWeb.Pneuma.Native.ParallelWriter must be updated.");

        // And that a NativeArray's length can be rewritten through the mirrored layout.
        var widened = WithLength(probe.AsArray(), probe.Capacity);
        if (widened.Length != probe.Capacity || widened[1] != 22)
          throw new InvalidOperationException(
              "NativeArrayHeaderLayout does not match RimWorld's NativeArray " +
              $"(saw Length={widened.Length}, expected {probe.Capacity}). " +
              "SolarWeb.Pneuma.Native.NativeListCompat.AsDeferredJobArray must be updated.");
      }
      finally
      {
        probe.Dispose();
      }
    }
  }

  /// <summary>
  /// Concurrent append-only writer over a <see cref="NativeList{T}"/>, replacing
  /// <c>NativeList&lt;T&gt;.ParallelWriter</c>, which RimWorld 1.7's compatibility layer does not
  /// provide.
  ///
  /// Reserves a slot with a single atomic increment, so appends from many worker threads are
  /// lock-free and the list's contents are correct — but the *order* in which entries land depends
  /// on thread interleaving. That matches Unity's behaviour and the existing callers already rely on
  /// it being unordered (they feed index sets that are subsequently iterated, not sequences).
  /// </summary>
  public unsafe struct ParallelWriter<T> where T : unmanaged
  {
    [NativeDisableParallelForRestriction]
    private NativeListHeaderLayout* header;

    internal ParallelWriter(NativeListHeaderLayout* header) => this.header = header;

    public bool IsCreated => header != null;

    public int Capacity => header != null ? header->Capacity : 0;

    /// <summary>
    /// Appends without growing the backing buffer. Entries beyond capacity are dropped, matching the
    /// fixed-capacity discipline the callers were written against — see the comments in
    /// <c>AtmosphereEvents</c> and <c>DynamicRegionBuffer</c>, which size these lists up front
    /// precisely so a parallel job never has to reallocate.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddNoResize(T value)
    {
      int index = Interlocked.Increment(ref header->Length) - 1;
      if (index >= header->Capacity)
      {
        // Give the slot back so Length does not drift past Capacity across many dropped adds.
        Interlocked.Decrement(ref header->Length);
        return;
      }
      ((T*)header->Buffer)[index] = value;
    }
  }

  public static unsafe class ParallelWriterExtensions
  {
    /// <summary>
    /// Mirrors <c>NativeList&lt;T&gt;.AsParallelWriter()</c>. Declared as an extension so the existing
    /// call sites read exactly as they did before the 1.7 port.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ParallelWriter<T> AsParallelWriter<T>(this NativeList<T> list) where T : unmanaged
        => new(NativeListAccess.HeaderOf(list));
  }
}
