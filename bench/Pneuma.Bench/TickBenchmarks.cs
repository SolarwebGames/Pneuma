using System;
using System.Diagnostics;
using SolarWeb.Pneuma.Logging;
using SolarWeb.Pneuma.Simulation;
using SolarWeb.Pneuma.Simulation.Data;

namespace SolarWeb.Pneuma.Bench
{
  internal static class TickBenchmarks
  {
    private const float GameTickSeconds = 4f / 60f;

    private static bool jitWarm;

    private static readonly bool ColdCache = Environment.GetEnvironmentVariable("PNEUMA_BENCH_COLD") == "1";
    private static byte[]? evictBuffer;

    /// <summary>Streams through 64 MB so the sim's working set is evicted from L1-L3 and the TLB.</summary>
    private static void EvictCaches()
    {
      evictBuffer ??= new byte[64 << 20];
      long sum = 0;
      for (int i = 0; i < evictBuffer.Length; i += 64) { evictBuffer[i]++; sum += evictBuffer[i]; }
      if (sum == 42) Console.Write("");
    }

    /// <summary>
    /// Brings the tick's methods to tier-1 JIT code before anything is timed, on a throwaway
    /// manager so the measured scenario's own state is untouched.
    ///
    /// Each measurement used to warm with 40 ticks of its own manager, around 100 ms. Tier-1
    /// recompilation runs on a background thread after a delay, so much of the profile was timing
    /// tier-0 code: stage figures were inflated and moved between identical runs. Running more ticks
    /// on the measured manager instead would let its gas settle toward equilibrium, which changes
    /// what is being measured.
    /// </summary>
    public static void EnsureJitWarm(int warmupMs = 3000)
    {
      if (jitWarm) return;
      jitWarm = true;
      bool prevSeq = AtmosphereManager.SequentialMode;
      bool prevProf = TickProfiler.Enabled;
      int prevThreshold = AtmosphereManager.ParallelMinFaceGasWork;
      try
      {
        TickProfiler.Enabled = true; // the profiler's own code path is timed too
        AtmosphereManager.ParallelMinFaceGasWork = 0;
        using var manager = BenchmarkScenarioBuilder.Create(ScenarioSpec.FromPreset(ScenarioPreset.Medium));
        var clock = Stopwatch.StartNew();
        for (int i = 0; clock.ElapsedMilliseconds < warmupMs; i++)
        {
          AtmosphereManager.SequentialMode = (i & 1) == 0;
          manager.Tick(GameTickSeconds);
        }
      }
      finally
      {
        AtmosphereManager.SequentialMode = prevSeq;
        TickProfiler.Enabled = prevProf;
        AtmosphereManager.ParallelMinFaceGasWork = prevThreshold;
      }
    }

    public static void RunProfileBreakdown(ScenarioPreset preset, int warmup = 40, int measure = 150)
    {
      var spec = ScenarioSpec.FromPreset(preset);
      using var manager = BenchmarkScenarioBuilder.Create(spec);
      string label = $"{spec.Name} (cells={manager.State.SimCellCount}, regions={manager.State.SimRegionCount}, " +
                     $"dyn={manager.State.DynRegionCount}, faces={manager.State.RegionFaceBuffer.TotalFaceCount}, gases={manager.State.GasCount})";
      RunProfileBreakdown(manager, label, warmup, measure);
    }

    public static void RunSnapshot(string snapshotPath, int warmup = 40, int measure = 150)
    {
      using var manager = BenchmarkSnapshotIO.Import(snapshotPath);
      string label = $"Snapshot '{snapshotPath}' (cells={manager.State.SimCellCount}, regions={manager.State.SimRegionCount}, " +
                     $"dyn={manager.State.DynRegionCount}, faces={manager.State.RegionFaceBuffer.TotalFaceCount}, gases={manager.State.GasCount})";
      RunModeComparison(manager, label, warmup, measure);
      RunProfileBreakdown(manager, label, warmup, measure);
    }

    public static void RunProfileBreakdown(AtmosphereManager manager, string label, int warmup = 40, int measure = 150)
    {
      EnsureJitWarm();
      bool prevSeq = AtmosphereManager.SequentialMode;
      bool prevProf = TickProfiler.Enabled;
      try
      {
        AtmosphereManager.SequentialMode = true;
        TickProfiler.Enabled = false;
        for (int i = 0; i < warmup; i++) manager.Tick(GameTickSeconds);

        TickProfiler.Reset();
        TickProfiler.Enabled = true;
        for (int i = 0; i < measure; i++)
        {
          // PNEUMA_BENCH_COLD=1 evicts the caches between steps, as the three game ticks between
          // sim steps do in RimWorld; the in-game stage costs match this, not the hot loop.
          if (ColdCache) { TickProfiler.Enabled = false; EvictCaches(); TickProfiler.Enabled = true; }
          manager.Tick(GameTickSeconds);
        }

        var stages = TickProfiler.GetReport(out var total);
        Console.WriteLine($"=== Per-Stage Tick Breakdown (SequentialMode=true, {measure} ticks{(ColdCache ? ", cold cache" : "")}) ===");
        Console.WriteLine($"Scenario: {label}");
        Console.WriteLine($"Total Tick: mean={total.MeanUs / 1000.0:F3} ms  min={total.MinUs / 1000.0:F3} ms  max={total.MaxUs / 1000.0:F3} ms");
        Console.WriteLine($"{"Stage",-28} {"Mean(us)",10} {"Min(us)",10} {"Max(us)",10} {"%Tick",8}");
        Console.WriteLine(new string('-', 70));

        foreach (var s in stages)
        {
          if (s.MeanUs < 0.05 && s.PercentOfTick < 0.1) continue;
          Console.WriteLine($"{s.Stage,-28} {s.MeanUs,10:F1} {s.MinUs,10:F1} {s.MaxUs,10:F1} {s.PercentOfTick,7:F1}%");
        }
        Console.WriteLine();
      }
      finally
      {
        TickProfiler.Enabled = prevProf;
        AtmosphereManager.SequentialMode = prevSeq;
      }
    }

    public static void RunModeComparisons(int warmup = 40, int measure = 150)
    {
      Console.WriteLine("=== End-to-End Tick: Parallel (SequentialMode=false) vs Sequential (SequentialMode=true) ===");
      foreach (var preset in new[] { ScenarioPreset.Small, ScenarioPreset.Medium, ScenarioPreset.Large, ScenarioPreset.StressDyn })
      {
        var spec = ScenarioSpec.FromPreset(preset);
        using var manager = BenchmarkScenarioBuilder.Create(spec);
        string label = $"{spec.Name,-9} (reg={manager.State.SimRegionCount,4}, dyn={manager.State.DynRegionCount,3}, faces={manager.State.RegionFaceBuffer.TotalFaceCount,4}, gas={manager.State.GasCount,2})";
        RunModeComparison(manager, label, warmup, measure);
      }
      Console.WriteLine();
    }

    public static void RunModeComparison(AtmosphereManager manager, string label, int warmup = 40, int measure = 150)
    {
      bool prevSeq = AtmosphereManager.SequentialMode;
      bool prevProf = TickProfiler.Enabled;
      try
      {
        TickProfiler.Enabled = false;

        var par = MeasureTickLoop(manager, sequential: false, warmup, measure, out long parAllocBytes);
        var seq = MeasureTickLoop(manager, sequential: true, warmup, measure, out long seqAllocBytes);

        double speedup = seq.MedianMs > 0 && par.MedianMs > 0 ? seq.MedianMs / par.MedianMs : 0.0;
        bool forced = manager.State.RegionFaceBuffer.TotalFaceCount * manager.State.GasCount < AtmosphereManager.ParallelMinFaceGasWork;
        Console.WriteLine(forced ? $"{label}  [below ParallelMinFaceGasWork: 'parallel' runs sequentially]" : label);
        Console.WriteLine($"   parallel   min={par.MinMs,6:F3} ms  median={par.MedianMs,6:F3} ms  p95={par.P95Ms,6:F3} ms  alloc={parAllocBytes,6} B/tick");
        Console.WriteLine($"   sequential min={seq.MinMs,6:F3} ms  median={seq.MedianMs,6:F3} ms  p95={seq.P95Ms,6:F3} ms  alloc={seqAllocBytes,6} B/tick  (par speedup {speedup:F2}x)");
      }
      finally
      {
        TickProfiler.Enabled = prevProf;
        AtmosphereManager.SequentialMode = prevSeq;
      }
    }

    public static void RunScalingMatrix(int warmup = 30, int measure = 100)
    {
      Console.WriteLine("=== Scaling Matrix (Parallel Mode) ===");

      Console.WriteLine("Sweep 1: RegionCount (50x50 cells, 29 gases)");
      foreach (var (cols, rows) in new[] { (8, 8), (16, 16), (32, 32) })
      {
        var spec = new ScenarioSpec($"R{cols * rows}", 50, 50, cols, rows, 29, 20, 0);
        using var m = BenchmarkScenarioBuilder.Create(spec);
        var res = MeasureTickLoop(m, sequential: false, warmup, measure, out long alloc);
        Console.WriteLine($"   regions={cols * rows,4}  faces={m.State.RegionFaceBuffer.TotalFaceCount,4}  min={res.MinMs,6:F3} ms  median={res.MedianMs,6:F3} ms  alloc={alloc} B");
      }

      Console.WriteLine("Sweep 2: GasCount (256 regions, 50x50 cells)");
      foreach (int g in new[] { 4, 15, 29 })
      {
        var spec = new ScenarioSpec($"G{g}", 50, 50, 16, 16, g, 20, 0);
        using var m = BenchmarkScenarioBuilder.Create(spec);
        var res = MeasureTickLoop(m, sequential: false, warmup, measure, out long alloc);
        Console.WriteLine($"   gases={g,2}  min={res.MinMs,6:F3} ms  median={res.MedianMs,6:F3} ms  alloc={alloc} B");
      }

      Console.WriteLine("Sweep 3: DynRegions (256 static regions, 50x50 cells, 29 gases)");
      foreach (int dyn in new[] { 0, 100, 400 })
      {
        var spec = new ScenarioSpec($"D{dyn}", 50, 50, 16, 16, 29, 20, dyn);
        using var m = BenchmarkScenarioBuilder.Create(spec);
        var res = MeasureTickLoop(m, sequential: false, warmup, measure, out long alloc);
        Console.WriteLine($"   dyn={m.State.DynRegionCount,3}  min={res.MinMs,6:F3} ms  median={res.MedianMs,6:F3} ms  alloc={alloc} B");
      }
      Console.WriteLine();
    }

    private static (double MinMs, double MedianMs, double P95Ms) MeasureTickLoop(
        AtmosphereManager manager, bool sequential, int warmup, int measure, out long allocBytesPerTick)
    {
      EnsureJitWarm();
      AtmosphereManager.SequentialMode = sequential;
      for (int i = 0; i < warmup; i++) manager.Tick(GameTickSeconds);

      var samples = new double[measure];
      long allocBefore = GC.GetAllocatedBytesForCurrentThread();
      for (int i = 0; i < measure; i++)
      {
        var sw = Stopwatch.StartNew();
        manager.Tick(GameTickSeconds);
        sw.Stop();
        samples[i] = sw.Elapsed.TotalMilliseconds;
      }
      long allocAfter = GC.GetAllocatedBytesForCurrentThread();
      allocBytesPerTick = Math.Max(0L, (allocAfter - allocBefore) / measure);

      Array.Sort(samples);
      int p95Idx = Math.Min(measure - 1, (int)(measure * 0.95));
      return (samples[0], samples[measure / 2], samples[p95Idx]);
    }
  }
}
