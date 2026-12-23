using System;
using System.Diagnostics;

namespace SolarWeb.Pneuma.Logging
{
  /// <summary>
  /// Named stages of <see cref="Simulation.AtmosphereManager.Tick"/> for per-stage timing.
  /// </summary>
  public enum TickStage
  {
    TotalTick = 0,
    RecomputeDirtyFaceMetrics,
    PreJobSetup,
    WindExposure,
    RegionSync,
    GatherActiveRegions,
    PrecomputeStaticFaces,
    PrecomputeDynamicFaces,
    DangerScan,
    RegionGasDiffusion,
    DynamicGasDiffusion,
    SumRegionFlux,
    SumDynamicFlux,
    AccumulateStaticFlux,
    AccumulateDynamicFlux,
    ApplyConservativeFlux,
    RegionConductiveThermal,
    DynamicConductiveThermal,
    RegionAdvectiveThermal,
    DynamicAdvectiveThermal,
    RegionSolidThermal,
    DynamicSolidThermal,
    StructuralThermalPasses,
    Combustion,
    PhaseTransitions,
    SolidPhaseTransitions,
    DetectIgnition,
    DetectOverpressure,
    DetectBloom,
    DetectEquilibrium,
    SimplifiedMetabolism,
    PlantSimulator,
    GasExchanges,
    RoomTemperatureDeltas,
    AggregateRoomData,
    VisualsSchedule,
    Breathe,
    MetabolismPrecompute,
    PlasmaDiffusion,
    MetabolicReactions,
    PlasmaFiltration,
    FinalCombine,
    VisualsFinalize,
    AbsorbEquilibrated,
    PostStepCallbacks,
    FanJetField,
    ResolvePumpRates,
    CountOpenFaces,
    OutdoorGas,
    Count
  }

  /// <summary>
  /// Aggregated timing statistics for a single <see cref="TickStage"/>.
  /// </summary>
  public readonly struct TickStageReport
  {
    public readonly TickStage Stage;
    public readonly int Count;
    public readonly double TotalMs;
    public readonly double MeanUs;
    public readonly double MinUs;
    public readonly double MaxUs;
    public readonly double PercentOfTick;

    public TickStageReport(TickStage stage, int count, double totalMs, double meanUs, double minUs, double maxUs, double percentOfTick)
    {
      Stage = stage;
      Count = count;
      TotalMs = totalMs;
      MeanUs = meanUs;
      MinUs = minUs;
      MaxUs = maxUs;
      PercentOfTick = percentOfTick;
    }
  }

  /// <summary>
  /// Zero-allocation per-stage timer for <see cref="Simulation.AtmosphereManager.Tick"/>.
  /// Disabled by default; when disabled, <see cref="Begin"/> and <see cref="End"/> perform a single
  /// static bool check and return immediately.
  ///
  /// For accurate per-job CPU attribution, enable <c>AtmosphereManager.SequentialMode = true</c> so
  /// each job completes inside its own stage window; in parallel mode, individual job stages
  /// measure scheduling overhead while <see cref="TickStage.FinalCombine"/> captures worker wait.
  /// </summary>
  public static class TickProfiler
  {
    public const int StageCount = (int)TickStage.Count;

    public static bool Enabled;

    private static readonly long[] TotalTicks = new long[StageCount];
    private static readonly long[] MinTicks = new long[StageCount];
    private static readonly long[] MaxTicks = new long[StageCount];
    private static readonly int[] Counts = new int[StageCount];

    static TickProfiler()
    {
      Reset();
    }

    public static long Begin()
    {
      return Enabled ? Stopwatch.GetTimestamp() : 0L;
    }

    public static void End(TickStage stage, long startTimestamp)
    {
      if (!Enabled) return;
      long elapsed = Stopwatch.GetTimestamp() - startTimestamp;
      if (elapsed < 0) elapsed = 0;

      int idx = (int)stage;
      TotalTicks[idx] += elapsed;
      Counts[idx]++;
      if (elapsed < MinTicks[idx]) MinTicks[idx] = elapsed;
      if (elapsed > MaxTicks[idx]) MaxTicks[idx] = elapsed;
    }

    public static void Reset()
    {
      for (int i = 0; i < StageCount; i++)
      {
        TotalTicks[i] = 0;
        MinTicks[i] = long.MaxValue;
        MaxTicks[i] = 0;
        Counts[i] = 0;
      }
    }

    /// <summary>
    /// Returns per-stage timing reports sorted by descending total time (excluding <see cref="TickStage.TotalTick"/>
    /// from the stage list, though <see cref="TickStageReport.PercentOfTick"/> is relative to it).
    /// </summary>
    public static TickStageReport[] GetReport(out TickStageReport totalTickReport)
    {
      double tickToUs = 1_000_000.0 / Stopwatch.Frequency;
      double tickToMs = 1_000.0 / Stopwatch.Frequency;

      long totalTickRaw = TotalTicks[(int)TickStage.TotalTick];
      totalTickReport = BuildReport(TickStage.TotalTick, totalTickRaw, tickToUs, tickToMs);

      var list = new System.Collections.Generic.List<TickStageReport>(StageCount - 1);
      for (int i = 1; i < StageCount; i++)
      {
        if (Counts[i] == 0) continue;
        list.Add(BuildReport((TickStage)i, totalTickRaw, tickToUs, tickToMs));
      }

      list.Sort((a, b) => b.TotalMs.CompareTo(a.TotalMs));
      return list.ToArray();
    }

    private static TickStageReport BuildReport(TickStage stage, long totalTickRaw, double tickToUs, double tickToMs)
    {
      int idx = (int)stage;
      int count = Counts[idx];
      if (count == 0)
        return new TickStageReport(stage, 0, 0, 0, 0, 0, 0);

      long sum = TotalTicks[idx];
      double totalMs = sum * tickToMs;
      double meanUs = (sum * tickToUs) / count;
      double minUs = MinTicks[idx] == long.MaxValue ? 0 : MinTicks[idx] * tickToUs;
      double maxUs = MaxTicks[idx] * tickToUs;
      double pct = totalTickRaw > 0 ? (sum * 100.0) / totalTickRaw : 0.0;
      return new TickStageReport(stage, count, totalMs, meanUs, minUs, maxUs, pct);
    }
  }
}
