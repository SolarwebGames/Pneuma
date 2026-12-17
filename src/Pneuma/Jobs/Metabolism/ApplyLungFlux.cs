using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Jobs.Metabolism
{
  /// <summary>
  /// Single-threaded job that drains EntityLungNetFlux (written by Breathe) into RegionUMoles.
  /// net > 0 (exhale): gas leaves lung → enters region.
  /// net &lt; 0 (inhale): gas enters lung ← leaves region.
  /// Both handled by: RegionUMoles += EntityLungNetFlux (positive adds, negative subtracts).
  /// Sentinel entities are skipped (their EntityLungNetFlux is 0, but skip for safety).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyLungFlux : IJob
  {
    public int Count;
    public int GasCount;
    public int BlockSize;
    public int RegionStride;
    public int SentinelRegionIndex;

    [ReadOnly] public NativeArray<int>  WorldIndices;
    [ReadOnly] public NativeArray<int>  WorldToRegionIndex;
    [ReadOnly] public NativeArray<long> EntityLungNetFlux;

    public NativeArray<long> RegionUMoles;

    /// <summary>[entityIdx] BreathingModes. Optional: Water routes the entity's flux to the region's liquid.</summary>
    [ReadOnly] public NativeArray<byte> BreathingMode;
    /// <summary>Region liquid (gas-major). Required when any entity breathes water.</summary>
    public NativeArray<long> RegionLiquidUMoles;

    public void Execute()
    {
      for (int e = 0; e < Count; e++)
      {
        int worldIdx = WorldIndices[e];
        int regIdx = (worldIdx >= 0 && worldIdx < WorldToRegionIndex.Length)
            ? WorldToRegionIndex[worldIdx] : -1;
        if (regIdx < 0 || regIdx == SentinelRegionIndex) continue;

        int blockIdx = e / BlockSize;
        int laneIdx  = e % BlockSize;
        int blockBase = blockIdx * GasCount * BlockSize;

        bool gills = BreathingMode.IsCreated && RegionLiquidUMoles.IsCreated
                     && BreathingMode[e] == SolarWeb.Pneuma.Metabolism.BreathingModes.Water;
        for (int g = 0; g < GasCount; g++)
        {
          int idx = blockBase + g * BlockSize + laneIdx;
          int slot = g * RegionStride + regIdx;
          if (gills)
          {
            // Gills exchange with the dissolved gases; Breathe capped the draw at what is there.
            long v = RegionLiquidUMoles[slot] + EntityLungNetFlux[idx];
            RegionLiquidUMoles[slot] = v > 0 ? v : 0;
          }
          else RegionUMoles[slot] += EntityLungNetFlux[idx];
        }
      }
    }
  }
}
