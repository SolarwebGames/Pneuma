using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace SolarWeb.Pneuma.Jobs.UI
{
  /// <summary>
  /// Extracts per-cell gas molar fraction prior to wall-aware smoothing.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ExtractSpectrographFieldJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float> MolarFractions; // gasId * Stride + regIdx

    public NativeArray<float> OutFraction;
    public NativeArray<byte> OutValidMask;

    public int SelectedGasId;
    public int Stride;
    public int SentinelRegionIndex;

    public void Execute(int i)
    {
      int regIdx = WorldToRegionIndex[i];
      if (regIdx < 0 || regIdx == SentinelRegionIndex || SelectedGasId < 0)
      {
        OutFraction[i] = 0f;
        OutValidMask[i] = 0;
        return;
      }

      float frac = MolarFractions[SelectedGasId * Stride + regIdx];
      OutFraction[i] = math.isfinite(frac) ? math.saturate(frac) : 0f;
      OutValidMask[i] = 1;
    }
  }

  /// <summary>
  /// Maps smoothed per-cell molar fraction through the spectrograph LUT with a continuous
  /// alpha ramp instead of a binary visibility cutoff.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplySpectrographLUTJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> SmoothedFraction;
    [ReadOnly] public NativeArray<byte> ValidMask;
    [ReadOnly] public NativeArray<Color32> ColorLookupTable;

    public NativeArray<Color32> OutPixels;

    public void Execute(int i)
    {
      if (ValidMask[i] == 0)
      {
        OutPixels[i] = new Color32(0, 0, 0, 0);
        return;
      }

      float fraction = math.saturate(SmoothedFraction[i]);
      if (fraction <= 0.0005f)
      {
        OutPixels[i] = new Color32(0, 0, 0, 0);
        return;
      }

      int lutMax = math.max(0, ColorLookupTable.Length - 1);
      int lutIndex = math.clamp((int)math.round(fraction * lutMax), 0, lutMax);
      Color32 color = ColorLookupTable[lutIndex];

      // Smooth alpha ramp up to ~0.55 opacity so low-concentration edges fade naturally
      color.a = (byte)math.clamp((int)math.round(math.saturate(fraction * 4.5f) * 140f), 0, 140);
      OutPixels[i] = color;
    }
  }
}
