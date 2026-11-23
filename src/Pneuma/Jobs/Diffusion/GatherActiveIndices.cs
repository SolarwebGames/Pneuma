using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Single-threaded scan over live regions ([0, LiveRegionEnd) plus SentinelIndex) to populate
  /// ActiveIndices without atomic contention or scanning the unused dynamic-region pool tail.
  /// Keeps ActiveIndices sorted for downstream cache locality.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct GatherActiveIndices : IJob
  {
    [ReadOnly] public NativeArray<bool> IsActive;
    [ReadOnly] public NativeArray<int> ActiveTicks;
    public int LiveRegionEnd;
    public int DynamicRegionPoolStart;
    public int SentinelIndex;
    public NativeList<int> ActiveList;

    public void Execute()
    {
      int end = LiveRegionEnd;
      if (end > IsActive.Length) end = IsActive.Length;

      int staticEnd = DynamicRegionPoolStart < end ? DynamicRegionPoolStart : end;
      for (int i = 0; i < staticEnd; i++)
      {
        if (IsActive[i]) ActiveList.AddNoResize(i);
      }

      for (int i = DynamicRegionPoolStart; i < end; i++)
      {
        if (IsActive[i] && ActiveTicks[i] > 0) ActiveList.AddNoResize(i);
      }

      if (SentinelIndex >= end && SentinelIndex < IsActive.Length)
      {
        ActiveList.AddNoResize(SentinelIndex);
      }
    }
  }
}
