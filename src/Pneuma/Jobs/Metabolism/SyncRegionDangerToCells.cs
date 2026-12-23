using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Scheduling;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Jobs.Metabolism
{
  /// <summary>
  /// Publishes region danger and hazard levels to the per-cell buffers. Writes every cell it is given:
  /// the region's value where the region is active, zero elsewhere, so the buffers need no clear pass
  /// and no list of active cells. The sentinel's slot belongs to <see cref="SyncSentinelCellDanger"/>.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct SyncRegionDangerToCells : IJobParallelForBatch
  {
    public const int MaxBatch = 256;

    [ReadOnly] public NativeArray<bool> IsActive;
    [ReadOnly] public NativeArray<int> SimToWorldIndex;
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;

    [ReadOnly] public NativeArray<float> DangerLevels; // batchIdx * RegionStride + regIdx
    [ReadOnly] public NativeArray<float> PhysicalHazardLevels; // hazardIdx * RegionStride + regIdx

    [NativeDisableParallelForRestriction]
    public NativeArray<float> CellDangerLevels; // batchIdx * Stride + simIdx
    [NativeDisableParallelForRestriction]
    public NativeArray<float> CellPhysicalHazardLevels; // hazardIdx * Stride + simIdx

    public int BatchCount;
    public int Stride;
    public int RegionStride;
    public int SentinelRegionIndex;
    public int SentinelCellIndex;

    public void Execute(int startIndex, int count)
    {
      int* regions = stackalloc int[MaxBatch];
      for (int j = 0; j < count; j++) regions[j] = ActiveRegionOf(startIndex + j);

      float* hazards = (float*)PhysicalHazardLevels.GetUnsafeReadOnlyPtr();
      float* cellHazards = (float*)CellPhysicalHazardLevels.GetUnsafePtr();
      for (int h = 0; h < 4; h++)
        WriteRow(hazards + h * RegionStride, cellHazards + h * Stride + startIndex, regions, count);

      float* danger = (float*)DangerLevels.GetUnsafeReadOnlyPtr();
      float* cellDanger = (float*)CellDangerLevels.GetUnsafePtr();
      for (int b = 0; b < BatchCount; b++)
        WriteRow(danger + b * RegionStride, cellDanger + b * Stride + startIndex, regions, count);
    }

    /// <summary>The active, non-sentinel region a sim cell belongs to, or -1.</summary>
    internal int ActiveRegionOf(int simIdx)
    {
      int worldIdx = SimToWorldIndex[simIdx];
      if (worldIdx < 0) return -1;
      int regIdx = WorldToRegionIndex[worldIdx];
      return regIdx >= 0 && regIdx < RegionStride && regIdx != SentinelRegionIndex && IsActive[regIdx] ? regIdx : -1;
    }

    private static void WriteRow(float* regionRow, float* cellRow, int* regions, int count)
    {
      for (int j = 0; j < count; j++)
      {
        int r = regions[j];
        cellRow[j] = r >= 0 ? regionRow[r] : 0f;
      }
    }
  }

  /// <summary>
  /// Fills the sentinel cell's slot with the outdoor danger, so any lookup that lands on "no cell"
  /// reads ambient conditions. Runs after <see cref="SyncRegionDangerToCells"/>. A slot that maps to an
  /// active region keeps that region's value, and with no active cell on the map the slot stays zero.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct SyncSentinelCellDanger : IJob
  {
    public SyncRegionDangerToCells Cells;

    public void Execute()
    {
      int slot = Cells.SentinelCellIndex;
      if (Cells.ActiveRegionOf(slot) >= 0) return;

      bool anyActive = false;
      for (int i = 0; i < Cells.Stride && !anyActive; i++) anyActive = Cells.ActiveRegionOf(i) >= 0;
      if (!anyActive) return;

      for (int h = 0; h < 4; h++)
        Cells.CellPhysicalHazardLevels[h * Cells.Stride + slot] = Cells.PhysicalHazardLevels[h * Cells.RegionStride + Cells.SentinelRegionIndex];
      for (int b = 0; b < Cells.BatchCount; b++)
        Cells.CellDangerLevels[b * Cells.Stride + slot] = Cells.DangerLevels[b * Cells.RegionStride + Cells.SentinelRegionIndex];
    }
  }
}
