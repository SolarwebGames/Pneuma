using System;
using System.Collections.Generic;
using SolarWeb.Pneuma.Simulation;

namespace SolarWeb.Pneuma.Metabolism
{
  public enum DangerFactorKind
  {
    GasExcess,
    GasDeficit,
    LowPressure,
    HighPressure,
    Radiation,
    Caustic
  }

  /// <summary>One contributor to a region's metabolism danger, as listed in the danger overlay's hover.</summary>
  public struct DangerFactor
  {
    public DangerFactorKind Kind;

    /// <summary>The gas responsible, or -1 for pressure.</summary>
    public int GasId;

    /// <summary>Molar fraction of the gas, or pressure in kPa.</summary>
    public float Value;

    /// <summary>The safe limit that was crossed (fraction or kPa). Unused for radiation and caustic.</summary>
    public float Limit;

    /// <summary>This factor's own danger (0..1). The region's danger is the max over all factors.</summary>
    public float Danger;
  }

  /// <summary>
  /// Main-thread breakdown of what makes one region dangerous to one metabolism batch.
  /// ComputeMetabolismDanger writes only the max, so this repeats its walk (same fractions, noise floor
  /// and gas masks, and the same shared Evaluate* formulas) for the single region under the mouse.
  /// </summary>
  public static class MetabolismDangerBreakdown
  {
    /// <summary>Gases below this fraction don't count as present (matches the job's noise floor).</summary>
    private const float PresentFloor = 0.0001f;

    public static void Collect(AtmosphereManager manager, int batchIdx, int regIdx, List<DangerFactor> results)
    {
      results.Clear();
      var state = manager.State;
      var metabolism = manager.Metabolism;
      if (state == null || metabolism == null) return;
      if (batchIdx < 0 || batchIdx >= metabolism.PawnBatchCount) return;
      if (regIdx < 0 || regIdx >= state.RegionStride) return;

      int gasCount = state.GasCount;
      int stride = state.RegionStride;
      var comp = state.RegionGasComposition;
      var gasData = manager.GasRegistry.GasData;

      float invTotal = 1.0f / Math.Max(1.0f, (float)comp.TotalUMoles[regIdx]);
      ulong presentMask = 0;
      float totalRadioactivity = 0f, totalCorrosiveness = 0f;
      for (int g = 0; g < gasCount; g++)
      {
        float frac = comp.uMoles[g * stride + regIdx] * invTotal;
        if (frac <= PresentFloor) continue;
        presentMask |= 1UL << g;
        totalRadioactivity += frac * gasData.Radioactivity[g];
        totalCorrosiveness += frac * gasData.Corrosiveness[g];
      }

      var criteria = metabolism.BatchDangerSpecs[batchIdx];

      float pressure = comp.PressureKpa[regIdx];
      float pressureDanger = criteria.EvaluatePressure(pressure);
      if (pressureDanger > 0f)
      {
        bool low = pressure < criteria.MinPressure;
        results.Add(new DangerFactor
        {
          Kind = low ? DangerFactorKind.LowPressure : DangerFactorKind.HighPressure,
          GasId = -1,
          Value = pressure,
          Limit = low ? criteria.MinPressure : criteria.MaxPressure,
          Danger = pressureDanger
        });
      }

      ulong checkMask = metabolism.BatchRelevantGasMasks[batchIdx] & (presentMask | metabolism.BatchRequiredGasMasks[batchIdx]);
      int matrixBase = batchIdx * gasCount;
      while (checkMask != 0)
      {
        int g = TrailingZeroCount(checkMask);
        checkMask &= ~(1UL << g);

        var threshold = metabolism.BatchGasDangerMatrix[matrixBase + g];
        float frac = comp.uMoles[g * stride + regIdx] * invTotal;
        float danger = threshold.Evaluate(frac);
        if (danger <= 0f) continue;

        bool deficit = threshold.IsDeficit(frac);
        results.Add(new DangerFactor
        {
          Kind = deficit ? DangerFactorKind.GasDeficit : DangerFactorKind.GasExcess,
          GasId = g,
          Value = frac,
          Limit = deficit ? threshold.MinFraction : threshold.MaxFraction,
          Danger = danger
        });
      }

      // Radiation and caustic act on the mixture as a whole: credit each present gas with its share.
      float radiationDanger = criteria.EvaluateRadiation(totalRadioactivity);
      float causticHazard = Math.Clamp(totalCorrosiveness / 1.0f, 0f, 1f); // as in ComputeMetabolismDanger
      float causticDanger = criteria.EvaluateCaustic(causticHazard);
      if (radiationDanger > 0f || causticDanger > 0f)
      {
        ulong scan = presentMask;
        while (scan != 0)
        {
          int g = TrailingZeroCount(scan);
          scan &= ~(1UL << g);
          float frac = comp.uMoles[g * stride + regIdx] * invTotal;

          float rad = frac * gasData.Radioactivity[g];
          if (radiationDanger > 0f && rad > 0f)
            results.Add(new DangerFactor { Kind = DangerFactorKind.Radiation, GasId = g, Value = frac, Danger = radiationDanger * rad / totalRadioactivity });

          float cor = frac * gasData.Corrosiveness[g];
          if (causticDanger > 0f && cor > 0f)
            results.Add(new DangerFactor { Kind = DangerFactorKind.Caustic, GasId = g, Value = frac, Danger = causticDanger * cor / totalCorrosiveness });
        }
      }
    }

    private static int TrailingZeroCount(ulong v) => System.Numerics.BitOperations.TrailingZeroCount(v);
  }
}
