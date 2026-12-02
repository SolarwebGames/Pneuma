using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.UI
{
  /// <summary>
  /// Horizontal pass of a wall- and room-aware separable Gaussian blur (radius 3).
  /// Parallelized per row (arrayLength = MapHeight) to eliminate per-cell division/modulo
  /// and fast-path uniform region interiors where all +/-3 neighbors share the same value.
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

    [NativeDisableParallelForRestriction] public NativeArray<float> OutValues;

    public int MapWidth;
    public int SentinelRegionIndex;

    public void Execute(int z)
    {
      int width = MapWidth;
      int rowStart = z * width;
      int uniformStart = 0;
      int uniformEnd = 0;

      for (int x = 0; x < width; x++)
      {
        int i = rowStart + x;
        if (ValidMask[i] == 0)
        {
          OutValues[i] = InValues[i];
          continue;
        }

        // Fast path: interior of a uniform same-region run (at least 3 cells from both ends)
        if (x < uniformEnd)
        {
          if (x >= uniformStart + 3 && x <= uniformEnd - 4)
          {
            OutValues[i] = InValues[i];
            continue;
          }
        }
        else
        {
          int runReg = WorldToRegionIndex[i];
          float runVal = InValues[i];
          uniformStart = x;
          int k = x + 1;
          while (k < width)
          {
            int ki = rowStart + k;
            if (ValidMask[ki] == 0 || WorldToRegionIndex[ki] != runReg || InValues[ki] != runVal)
              break;
            k++;
          }
          uniformEnd = k;
        }

        int centerReg = WorldToRegionIndex[i];
        int centerRoom = ResolveRoom(centerReg);

        float sum = InValues[i];
        float weight = 1.0f;

        // +X outward ray
        for (int d = 1; d <= 3; d++)
        {
          int nx = x + d;
          if (nx >= width) break;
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
  /// Parallelized per row (arrayLength = MapHeight) so memory accesses stream row-major
  /// across adjacent cache lines without per-cell division/modulo.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct BlurScalarVerticalJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;
    [ReadOnly] public NativeArray<float> InValues;
    [ReadOnly] public NativeArray<byte> ValidMask;

    [NativeDisableParallelForRestriction] public NativeArray<float> OutValues;

    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;

    public void Execute(int z)
    {
      int width = MapWidth;
      int height = MapHeight;
      int rowStart = z * width;
      bool canFastPath = z >= 3 && z + 3 < height;
      int w1 = width;
      int w2 = width * 2;
      int w3 = width * 3;

      for (int x = 0; x < width; x++)
      {
        int i = rowStart + x;
        if (ValidMask[i] == 0)
        {
          OutValues[i] = InValues[i];
          continue;
        }

        float centerVal = InValues[i];
        int centerReg = WorldToRegionIndex[i];

        if (canFastPath
            && ValidMask[i - w1] != 0 && WorldToRegionIndex[i - w1] == centerReg && InValues[i - w1] == centerVal
            && ValidMask[i + w1] != 0 && WorldToRegionIndex[i + w1] == centerReg && InValues[i + w1] == centerVal
            && ValidMask[i - w2] != 0 && WorldToRegionIndex[i - w2] == centerReg && InValues[i - w2] == centerVal
            && ValidMask[i + w2] != 0 && WorldToRegionIndex[i + w2] == centerReg && InValues[i + w2] == centerVal
            && ValidMask[i - w3] != 0 && WorldToRegionIndex[i - w3] == centerReg && InValues[i - w3] == centerVal
            && ValidMask[i + w3] != 0 && WorldToRegionIndex[i + w3] == centerReg && InValues[i + w3] == centerVal)
        {
          OutValues[i] = centerVal;
          continue;
        }

        int centerRoom = ResolveRoom(centerReg);
        float sum = centerVal;
        float weight = 1.0f;

        // +Z outward ray
        for (int d = 1; d <= 3; d++)
        {
          int nz = z + d;
          if (nz >= height) break;
          int nIdx = i + d * width;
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
          int nIdx = i - d * width;
          if (!CanBlend(nIdx, centerReg, centerRoom)) break;

          float w = WeightFor(d);
          sum += InValues[nIdx] * w;
          weight += w;
        }

        OutValues[i] = sum / weight;
      }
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
