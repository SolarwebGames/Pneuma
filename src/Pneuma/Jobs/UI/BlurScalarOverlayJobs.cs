using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.UI
{
  /// <summary>
  /// Horizontal pass of a wall- and room-aware separable Gaussian blur (radius 3).
  /// Marches outward along +X and -X independently and breaks immediately upon hitting
  /// a solid wall (WorldToRegionIndex &lt; 0) or a different RoomIndex, preventing bleed
  /// across 1-tile walls or closed doors while seamlessly erasing open region seams.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct BlurScalarHorizontalJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;
    [ReadOnly] public NativeArray<float> InValues;
    [ReadOnly] public NativeArray<byte> ValidMask;

    public NativeArray<float> OutValues;

    public int MapWidth;
    public int SentinelRegionIndex;

    public void Execute(int i)
    {
      if (ValidMask[i] == 0)
      {
        OutValues[i] = InValues[i];
        return;
      }

      int centerReg = WorldToRegionIndex[i];
      int centerRoom = ResolveRoom(centerReg);
      int x = i % MapWidth;
      int rowStart = i - x;

      float sum = InValues[i];
      float weight = 1.0f;

      // +X outward ray
      for (int d = 1; d <= 3; d++)
      {
        int nx = x + d;
        if (nx >= MapWidth) break;
        int nIdx = rowStart + nx;
        if (!CanBlend(nIdx, centerReg, centerRoom)) break;

        float w = WeightFor(d);
        sum += InValues[nIdx] * w;
        weight += w;
      }

      // -X outward ray
      for (int d = 1; d <= 3; d++)
      {
        int nx = x - d;
        if (nx < 0) break;
        int nIdx = rowStart + nx;
        if (!CanBlend(nIdx, centerReg, centerRoom)) break;

        float w = WeightFor(d);
        sum += InValues[nIdx] * w;
        weight += w;
      }

      OutValues[i] = sum / weight;
    }

    private int ResolveRoom(int reg)
    {
      if (reg < 0 || reg >= RegionToRoomIndex.Length) return -1;
      return (reg == SentinelRegionIndex) ? -2 : RegionToRoomIndex[reg];
    }

    private bool CanBlend(int nIdx, int centerReg, int centerRoom)
    {
      if (ValidMask[nIdx] == 0) return false;
      int nReg = WorldToRegionIndex[nIdx];
      if (nReg < 0) return false;
      if (nReg == centerReg) return true;
      return ResolveRoom(nReg) == centerRoom;
    }

    private static float WeightFor(int d) => d switch
    {
      1 => 0.80f,
      2 => 0.45f,
      _ => 0.18f
    };
  }

  /// <summary>
  /// Vertical pass of the wall- and room-aware separable Gaussian blur (radius 3).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct BlurScalarVerticalJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;
    [ReadOnly] public NativeArray<float> InValues;
    [ReadOnly] public NativeArray<byte> ValidMask;

    public NativeArray<float> OutValues;

    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;

    public void Execute(int i)
    {
      if (ValidMask[i] == 0)
      {
        OutValues[i] = InValues[i];
        return;
      }

      int centerReg = WorldToRegionIndex[i];
      int centerRoom = ResolveRoom(centerReg);
      int x = i % MapWidth;
      int z = i / MapWidth;

      float sum = InValues[i];
      float weight = 1.0f;

      // +Z outward ray
      for (int d = 1; d <= 3; d++)
      {
        int nz = z + d;
        if (nz >= MapHeight) break;
        int nIdx = nz * MapWidth + x;
        if (!CanBlend(nIdx, centerReg, centerRoom)) break;

        float w = WeightFor(d);
        sum += InValues[nIdx] * w;
        weight += w;
      }

      // -Z outward ray
      for (int d = 1; d <= 3; d++)
      {
        int nz = z - d;
        if (nz < 0) break;
        int nIdx = nz * MapWidth + x;
        if (!CanBlend(nIdx, centerReg, centerRoom)) break;

        float w = WeightFor(d);
        sum += InValues[nIdx] * w;
        weight += w;
      }

      OutValues[i] = sum / weight;
    }

    private int ResolveRoom(int reg)
    {
      if (reg < 0 || reg >= RegionToRoomIndex.Length) return -1;
      return (reg == SentinelRegionIndex) ? -2 : RegionToRoomIndex[reg];
    }

    private bool CanBlend(int nIdx, int centerReg, int centerRoom)
    {
      if (ValidMask[nIdx] == 0) return false;
      int nReg = WorldToRegionIndex[nIdx];
      if (nReg < 0) return false;
      if (nReg == centerReg) return true;
      return ResolveRoom(nReg) == centerRoom;
    }

    private static float WeightFor(int d) => d switch
    {
      1 => 0.80f,
      2 => 0.45f,
      _ => 0.18f
    };
  }
}
