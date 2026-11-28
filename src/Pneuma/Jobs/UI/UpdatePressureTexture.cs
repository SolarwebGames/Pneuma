using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace SolarWeb.Pneuma.Jobs.UI
{
  /// <summary>
  /// Extracts per-cell scalar pressure (kPa) and validity mask prior to wall-aware smoothing.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ExtractPressureFieldJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;

    public NativeArray<float> OutPressure;
    public NativeArray<byte> OutValidMask;

    public int SentinelRegionIndex;
    public float AtmosphereLow;

    public void Execute(int i)
    {
      if (i >= WorldToRegionIndex.Length)
      {
        OutPressure[i] = AtmosphereLow;
        OutValidMask[i] = 0;
        return;
      }

      int regIdx = WorldToRegionIndex[i];
      bool invalid = regIdx < 0 || regIdx >= RegionPressureKpa.Length;
      if (invalid)
      {
        OutPressure[i] = AtmosphereLow;
        OutValidMask[i] = 0;
        return;
      }

      float pressure = RegionPressureKpa[regIdx];
      if (!math.isfinite(pressure))
      {
        OutPressure[i] = AtmosphereLow;
        OutValidMask[i] = 0;
        return;
      }

      OutPressure[i] = pressure;
      OutValidMask[i] = 1;
    }
  }

  /// <summary>
  /// Maps smoothed per-cell pressure through the LUT with a unified alpha across static and
  /// dynamic regions so dynamic region subdivisions never pop visually.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyPressureLUTJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> SmoothedPressure;
    [ReadOnly] public NativeArray<byte> ValidMask;
    [ReadOnly] public NativeArray<Color32> ColorLookupTable;

    public NativeArray<Color32> OutPixels;

    public float AtmosphereLow;
    public float MaxPressureRange;
    public byte UnifiedAlpha;

    public void Execute(int i)
    {
      if (ValidMask[i] == 0)
      {
        OutPixels[i] = new Color32(0, 0, 0, 0);
        return;
      }

      float pressure = SmoothedPressure[i];
      float normalized = math.saturate((pressure - AtmosphereLow) / math.max(1f, MaxPressureRange));

      int lutMax = math.max(0, ColorLookupTable.Length - 1);
      int lutIndex = math.clamp((int)math.round(normalized * lutMax), 0, lutMax);

      Color32 color = ColorLookupTable[lutIndex];
      color.a = UnifiedAlpha;
      OutPixels[i] = color;
    }
  }
}
