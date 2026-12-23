using Unity.Collections;
using System;

namespace SolarWeb.Pneuma.Grid
{
  public class DynamicRegionBuffer : IDisposable
  {
    public NativeArray<int> Parent;
    public NativeArray<int> WorldIdx;
    public NativeArray<int> FaceStart;
    public NativeArray<int> FaceCount;

    // 1 for a region created by RegionGraphMutator.SplitDetached — a cell that belongs to no static
    // region at all (a doorway), rather than one carved out of its parent. The donor is still
    // recorded in Parent, because the gas has to come from and return to somewhere, but the cell's
    // volume and structural capacity were never the donor's, so the merge must not credit them
    // back and must return WorldToRegionIndex to the sentinel rather than to the donor.
    public NativeArray<byte> Detached;

    /// <summary>
    /// 1 for a cell of open air holding a plume (OutdoorGasSimulator). It has no faces and no donor:
    /// Parent is the sentinel, and the simulator alone moves its gas. Detached is set as well, so
    /// everything that skips regions without a room of their own skips these too.
    /// </summary>
    public NativeArray<byte> Outdoor;

    // Fixed-capacity lists rather than NativeQueue: written via ParallelWriter.AddNoResize from
    // Burst jobs, drained/Cleared once per tick on the main thread. See AtmosphereEvents.cs for why.
    public NativeList<int> MergeQueue;
    public NativeList<int> PendingSplitWorldIndices;

    // Per-region mass-balance scratch for ApplyDynamicAdvectiveThermal. Expansion cooling must be
    // charged once against a region's NET outflow across all its dynamic faces, not per outbound
    // face — a cell being flushed (gas in one side, out the other) is not decompressing. The job
    // accumulates here in a first pass, then walks AdvTouchedRegions and zeroes what it used, so
    // the cost stays proportional to the faces actually present rather than the region count.
    public NativeArray<float> AdvArrivingUMoles;
    /// <summary>Heat (J) a region's dynamic faces owe its gas this tick: mixing and pump work, applied once in pass 2.</summary>
    public NativeArray<float> AdvPendingJoules;
    public NativeArray<float> AdvDepartingUMoles;
    public NativeArray<byte> AdvTouchedFlag;
    public NativeList<int> AdvTouchedRegions;

    public void Initialize(int maxDynRegions, int maxWorldCells, int regionStride)
    {
      Parent = new NativeArray<int>(maxDynRegions, Allocator.Persistent);
      WorldIdx = new NativeArray<int>(maxDynRegions, Allocator.Persistent);
      FaceStart = new NativeArray<int>(maxDynRegions, Allocator.Persistent);
      FaceCount = new NativeArray<int>(maxDynRegions, Allocator.Persistent);
      Detached = new NativeArray<byte>(maxDynRegions, Allocator.Persistent);
      Outdoor = new NativeArray<byte>(maxDynRegions, Allocator.Persistent);

      // At most one merge request per dynamic region slot.
      MergeQueue = new NativeList<int>(maxDynRegions, Allocator.Persistent);
      // Split requests are keyed by world cell index (from breach/bloom detection), so the true
      // worst case is one entry per world cell.
      PendingSplitWorldIndices = new NativeList<int>(maxWorldCells, Allocator.Persistent);

      // Indexed by region index (static regions, the dynamic pool and the sentinel all share the
      // region stride), so a dynamic face touching a static parent accumulates into the same space.
      AdvArrivingUMoles = new NativeArray<float>(regionStride, Allocator.Persistent);
      AdvPendingJoules = new NativeArray<float>(regionStride, Allocator.Persistent);
      AdvDepartingUMoles = new NativeArray<float>(regionStride, Allocator.Persistent);
      AdvTouchedFlag = new NativeArray<byte>(regionStride, Allocator.Persistent);
      AdvTouchedRegions = new NativeList<int>(regionStride, Allocator.Persistent);

      for (int i = 0; i < maxDynRegions; i++)
      {
        Parent[i] = -1;
        WorldIdx[i] = -1;
      }
    }

    public void Dispose()
    {
      if (Parent.IsCreated) Parent.Dispose();
      if (WorldIdx.IsCreated) WorldIdx.Dispose();
      if (FaceStart.IsCreated) FaceStart.Dispose();
      if (FaceCount.IsCreated) FaceCount.Dispose();
      if (Detached.IsCreated) Detached.Dispose();
      if (Outdoor.IsCreated) Outdoor.Dispose();

      if (MergeQueue.IsCreated) MergeQueue.Dispose();
      if (PendingSplitWorldIndices.IsCreated) PendingSplitWorldIndices.Dispose();

      if (AdvArrivingUMoles.IsCreated) AdvArrivingUMoles.Dispose();
      if (AdvPendingJoules.IsCreated) AdvPendingJoules.Dispose();
      if (AdvDepartingUMoles.IsCreated) AdvDepartingUMoles.Dispose();
      if (AdvTouchedFlag.IsCreated) AdvTouchedFlag.Dispose();
      if (AdvTouchedRegions.IsCreated) AdvTouchedRegions.Dispose();
    }
  }
}
