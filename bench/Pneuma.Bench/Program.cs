using System;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using SolarWeb.Pneuma.Simd;

namespace SolarWeb.Pneuma.Bench
{
  /// <summary>
  /// Measures the hand-vectorised kernels against their scalar reference at the shapes the simulation
  /// actually runs: gases on the outside, a batch of regions on the inside.
  /// </summary>
  internal static unsafe class Program
  {
    // Realistic shape. RegionStride is (static regions + MaxDynRegions + 1) rounded up to 16, and
    // AtmosphereGrid.MaxDynRegions is 3000, so the rows are long and sparsely used. The jobs only
    // touch [0, liveRegions) of each row, which is what makes the working set modest despite that.
    private const int GasCount = 29;
    private const int RegionStride = 3216;
    private const int MaxBatch = 128;

    private static int Main(string[] args)
    {
      // Fidelity replay modes (no timing banner needed).
      if (args.Length >= 1 && args[0] == "--replay-dump")
      {
        if (args.Length < 3) { Console.WriteLine("Usage: PneumaBench --replay-dump <snapshot> <out> [--steps N]"); return 2; }
        int steps = 600;
        for (int i = 3; i + 1 < args.Length; i++) if (args[i] == "--steps") steps = int.Parse(args[i + 1]);
        ReplayFidelity.Dump(args[1], steps, args[2]);
        return 0;
      }
      if (args.Length >= 1 && args[0] == "--weather")
      {
        WeatherBench.Run(args.Length >= 2 ? int.Parse(args[1]) : 200);
        return 0;
      }
      if (args.Length >= 1 && args[0] == "--replay-diff")
      {
        if (args.Length < 3) { Console.WriteLine("Usage: PneumaBench --replay-diff <a> <b> [--verbose]"); return 2; }
        return ReplayFidelity.Diff(args[1], args[2], args.Contains("--verbose"));
      }

      Console.WriteLine($"Vector.IsHardwareAccelerated = {Vector.IsHardwareAccelerated}");
      Console.WriteLine($"Vector<long>.Count  = {Vector<long>.Count}");
      Console.WriteLine($"Vector<float>.Count = {Vector<float>.Count}");
      Console.WriteLine($"ProcessorCount      = {Environment.ProcessorCount}");
      Console.WriteLine();

      bool runKernels = false;
      bool runProfile = false;
      bool runModes = false;
      bool runScaling = false;
      var preset = ScenarioPreset.Medium;
      string? snapshotPath = null;

      if (args.Length == 0)
      {
        runKernels = runProfile = runModes = runScaling = true;
      }
      else
      {
        for (int i = 0; i < args.Length; i++)
        {
          switch (args[i])
          {
            case "--all":
              runKernels = runProfile = runModes = runScaling = true;
              break;
            case "--kernels":
              runKernels = true;
              break;
            case "--tick":
              runProfile = runModes = true;
              break;
            case "--profile":
              runProfile = true;
              break;
            case "--modes":
              runModes = true;
              break;
            case "--scaling":
              runScaling = true;
              break;
            case "--preset":
              if (i + 1 < args.Length && Enum.TryParse<ScenarioPreset>(args[++i], true, out var parsed))
                preset = parsed;
              break;
            case "--snapshot":
              if (i + 1 < args.Length)
                snapshotPath = args[++i];
              break;
            default:
              Console.WriteLine($"Unknown option '{args[i]}'. Usage: PneumaBench [--all|--kernels|--tick|--profile|--modes|--scaling] [--preset Small|Medium|Large|StressDyn] [--snapshot <path>] | --replay-dump <snap> <out> [--steps N] | --replay-diff <a> <b> [--verbose]");
              return 2;
          }
        }
      }

      if (!string.IsNullOrEmpty(snapshotPath))
      {
        TickBenchmarks.RunSnapshot(snapshotPath);
        return 0;
      }

      if (runProfile)
        TickBenchmarks.RunProfileBreakdown(preset);

      if (runModes)
        TickBenchmarks.RunModeComparisons();

      if (runScaling)
        TickBenchmarks.RunScalingMatrix();

      if (runKernels)
      {
        foreach (int liveRegions in new[] { 64, 200, 400, 1200 })
          BenchApplyGasRow(liveRegions);

        foreach (int liveRegions in new[] { 64, 400, 1200 })
          BenchSyncPasses(liveRegions);

        foreach (int side in new[] { 16, 32 })
          foreach (double quietShare in new[] { 0.0, 0.5, 0.9, 0.99 })
            BenchAccumulateGasFlux(side, quietShare);
      }
      return 0;
    }

    /// <summary>
    /// AccumulateRegionDiffusionFlux's gas path: every gas row of face flux rounded and scattered to
    /// the two endpoint regions. Faces are a side x side grid of regions plus a ring of sentinel faces,
    /// the shape the Large preset builds. <paramref name="quietShare"/> is the fraction of faces whose
    /// flux rounds to zero, as on a settled map.
    /// </summary>
    private static void BenchAccumulateGasFlux(int side, double quietShare)
    {
      int regions = side * side;
      int sentinel = RegionStride - 1;
      var faceA = new System.Collections.Generic.List<int>();
      var faceB = new System.Collections.Generic.List<int>();
      for (int y = 0; y < side; y++)
        for (int x = 0; x < side; x++)
        {
          int r = y * side + x;
          if (x + 1 < side) { faceA.Add(r); faceB.Add(r + 1); }
          if (y + 1 < side) { faceA.Add(r); faceB.Add(r + side); }
          if (x == 0 || y == 0) { faceA.Add(sentinel); faceB.Add(r); }
        }
      int faces = faceA.Count;
      int faceStride = (faces + 15) & ~15;

      var pA = (int*)NativeMemory.AlignedAlloc((nuint)(faces * sizeof(int)), 64);
      var pB = (int*)NativeMemory.AlignedAlloc((nuint)(faces * sizeof(int)), 64);
      var flux = (float*)NativeMemory.AlignedAlloc((nuint)(GasCount * faceStride * sizeof(float)), 64);
      long* delta = Alloc(GasCount * RegionStride);
      try
      {
        for (int f = 0; f < faces; f++) { pA[f] = faceA[f]; pB[f] = faceB[f]; }
        ulong seed = 0x51EDUL;
        for (int i = 0; i < GasCount * faceStride; i++)
        {
          seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17;
          double u = (seed % 1_000_000UL) / 1_000_000.0;
          flux[i] = u < quietShare ? (float)(u * 0.8 - 0.4) : (float)((u - 0.5) * 40_000.0);
        }

        void Pass()
        {
          for (int g = 0; g < GasCount; g++)
            FluxKernels.AccumulateGasFluxRow(flux + g * faceStride, pA, pB, delta + g * RegionStride, faces, sentinel);
        }

        // Exactness guard: deltas and boundary flux must agree between the two paths.
        var scalarDelta = new long[GasCount * RegionStride];
        bool prev = FluxKernels.UseVector;
        long bScalar = 0, bVector = 0;
        try
        {
          FluxKernels.UseVector = false;
          NativeMemory.Fill(delta, (nuint)(GasCount * RegionStride * sizeof(long)), 0);
          for (int g = 0; g < GasCount; g++)
            bScalar += FluxKernels.AccumulateGasFluxRow(flux + g * faceStride, pA, pB, delta + g * RegionStride, faces, sentinel);
          new Span<long>(delta, GasCount * RegionStride).CopyTo(scalarDelta);
          FluxKernels.UseVector = true;
          NativeMemory.Fill(delta, (nuint)(GasCount * RegionStride * sizeof(long)), 0);
          for (int g = 0; g < GasCount; g++)
            bVector += FluxKernels.AccumulateGasFluxRow(flux + g * faceStride, pA, pB, delta + g * RegionStride, faces, sentinel);
        }
        finally { FluxKernels.UseVector = prev; }
        if (bScalar != bVector || !new Span<long>(delta, GasCount * RegionStride).SequenceEqual(scalarDelta))
          throw new InvalidOperationException("AccumulateGasFluxRow: vector and scalar paths disagree");

        var results = Interleaved(new (string, Action, bool)[] { ("scalar", Pass, false), ("vector", Pass, true) }, () => { });
        long elements = (long)GasCount * faces;
        Console.WriteLine($"AccumGasFlux regions={regions,5}  faces={faces,5}  quiet={quietShare:P0}  elements/pass={elements,7}");
        double baseline = results[0].Min;
        foreach (var r in results)
          Console.WriteLine($"   {r.Name,-12} {r.Min * 1000,7:F1} us  {r.Min * 1e6 / elements,6:F2} ns/el  " +
                            $"{baseline / r.Min,5:F2}x  (median +{(r.Median - r.Min) / r.Min * 100:F0}%)");
        Console.WriteLine();
      }
      finally
      {
        NativeMemory.AlignedFree(pA); NativeMemory.AlignedFree(pB);
        NativeMemory.AlignedFree(flux); NativeMemory.AlignedFree(delta);
      }
    }

    /// <summary>
    /// The two SyncAndPrecomputeRegions loops Burst was vectorising. Compute-dense where ApplyGasRow
    /// is store-heavy: one long stream in, accumulators resident in L1, a multiply and an add per
    /// element - so this is where Vector&lt;float&gt;'s 8 lanes should show best.
    /// </summary>
    private static void BenchSyncPasses(int liveRegions)
    {
      int cells = GasCount * RegionStride;
      long* uMoles = Alloc(cells);
      var fractions = (float*)NativeMemory.AlignedAlloc((nuint)(cells * sizeof(float)), 64);
      var tU = Alloc(MaxBatch);
      var tMass = (float*)NativeMemory.AlignedAlloc((nuint)(MaxBatch * sizeof(float)), 64);
      var tCp = (float*)NativeMemory.AlignedAlloc((nuint)(MaxBatch * sizeof(float)), 64);
      var tCv = (float*)NativeMemory.AlignedAlloc((nuint)(MaxBatch * sizeof(float)), 64);
      var invTotal = (float*)NativeMemory.AlignedAlloc((nuint)(MaxBatch * sizeof(float)), 64);
      var mm = new float[GasCount];
      var cp = new float[GasCount];
      var cv = new float[GasCount];

      try
      {
        ulong seed = 0xDEADBEEFUL;
        for (int g = 0; g < GasCount; g++)
        {
          seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17;
          mm[g] = (float)((seed % 1000) * 1e-5);
          cp[g] = 20f + (seed % 20);
          cv[g] = 12f + (seed % 20);
        }
        for (int g = 0; g < GasCount; g++)
          for (int j = 0; j < liveRegions; j++)
          {
            seed ^= seed << 13; seed ^= seed >> 7; seed ^= seed << 17;
            uMoles[g * RegionStride + j] = (long)(seed % 2_000_000_000_000UL);
          }

        void OnePass()
        {
          for (int start = 0; start < liveRegions; start += MaxBatch)
          {
            int count = Math.Min(MaxBatch, liveRegions - start);
            for (int j = 0; j < count; j++) { tU[j] = 0; tMass[j] = 0f; tCp[j] = 0f; tCv[j] = 0f; }

            for (int g = 0; g < GasCount; g++)
              FluxKernels.AccumulateTotals(uMoles + g * RegionStride + start, tU, tMass, mm[g], count);

            for (int j = 0; j < count; j++)
              invTotal[j] = tU[j] > 0 ? 1f / (float)tU[j] : 0f;

            for (int g = 0; g < GasCount; g++)
            {
              int rowBase = g * RegionStride + start;
              FluxKernels.MolarFractionsAndHeat(uMoles + rowBase, fractions + rowBase, invTotal,
                                                tCp, tCv, cp[g], cv[g], count);
            }
          }
        }

        // Non-destructive: no reseed needed between runs.
        var variants = new (string Name, Action Run, bool Vector)[]
        {
          ("scalar", OnePass, false),
          ("vector", OnePass, true),
        };
        var results = Interleaved(variants, () => { });

        long elements = (long)GasCount * liveRegions * 2; // two passes
        Console.WriteLine($"SyncPasses   liveRegions={liveRegions,5}  elements/pass={elements,7}");
        double baseline = results[0].Min;
        foreach (var r in results)
          Console.WriteLine($"   {r.Name,-12} {r.Min * 1000,7:F1} us  {r.Min * 1e6 / elements,6:F2} ns/el  " +
                            $"{baseline / r.Min,5:F2}x  (median +{(r.Median - r.Min) / r.Min * 100:F0}%)");
        Console.WriteLine();
      }
      finally
      {
        NativeMemory.AlignedFree(uMoles); NativeMemory.AlignedFree(fractions);
        NativeMemory.AlignedFree(tU); NativeMemory.AlignedFree(tMass);
        NativeMemory.AlignedFree(tCp); NativeMemory.AlignedFree(tCv);
        NativeMemory.AlignedFree(invTotal);
      }
    }

    private static void BenchApplyGasRow(int liveRegions)
    {
      int cells = GasCount * RegionStride;
      long* delta = Alloc(cells);
      long* u = Alloc(cells);
      long* net = Alloc(cells);
      long* moved = Alloc(MaxBatch);
      long* total = Alloc(MaxBatch);

      try
      {
        // One pass over every live region, in MaxBatch-sized batches, gases on the outside - the
        // exact loop nest ApplyConservativeRegionFlux.Execute runs.
        void OnePass()
        {
          for (int start = 0; start < liveRegions; start += MaxBatch)
          {
            int count = Math.Min(MaxBatch, liveRegions - start);
            for (int j = 0; j < count; j++) { moved[j] = 0L; total[j] = 0L; }

            for (int g = 0; g < GasCount; g++)
            {
              int rowBase = g * RegionStride + start;
              FluxKernels.ApplyGasRow(delta + rowBase, u + rowBase, net + rowBase, moved, total, count);
            }
          }
        }

        Action reseed = () => Reseed(delta, u, net, liveRegions);

        VerifyPathsAgree(delta, u, net, moved, total, liveRegions, reseed, OnePass);

        void OnePassBranchFree() => Sweep(ApplyGasRowBranchFree, delta, u, net, moved, total, liveRegions);
        void OnePassFastAbs() => Sweep(ApplyGasRowFastAbs, delta, u, net, moved, total, liveRegions);

        var variants = new (string Name, Action Run, bool Vector)[]
        {
          ("scalar",      OnePass,            false),
          ("fast-abs",    OnePassFastAbs,     false),
          ("branch-free", OnePassBranchFree,  false),
          ("vector",      OnePass,            true),
        };

        var results = Interleaved(variants, reseed);

        long elements = (long)GasCount * liveRegions;
        Console.WriteLine($"ApplyGasRow  liveRegions={liveRegions,5}  elements/pass={elements,7}");
        double baseline = results[0].Min;
        foreach (var r in results)
        {
          double nsPerEl = r.Min * 1e6 / elements;
          double spread = (r.Median - r.Min) / r.Min * 100.0;
          Console.WriteLine($"   {r.Name,-12} {r.Min * 1000,7:F1} us  {nsPerEl,6:F2} ns/el  " +
                            $"{baseline / r.Min,5:F2}x  (median +{spread:F0}%)");
        }
        Console.WriteLine();
      }
      finally
      {
        NativeMemory.AlignedFree(delta); NativeMemory.AlignedFree(u); NativeMemory.AlignedFree(net);
        NativeMemory.AlignedFree(moved); NativeMemory.AlignedFree(total);
      }
    }

    private delegate void RowKernel(long* d, long* u, long* net, long* moved, long* total, int count);

    /// <summary>
    /// The loop nest ApplyConservativeRegionFlux.Execute runs, parameterised by which row kernel to
    /// call, so every variant is measured through identical surrounding code.
    /// </summary>
    private static void Sweep(RowKernel kernel, long* delta, long* u, long* net,
                              long* moved, long* total, int liveRegions)
    {
      for (int start = 0; start < liveRegions; start += MaxBatch)
      {
        int count = Math.Min(MaxBatch, liveRegions - start);
        for (int j = 0; j < count; j++) { moved[j] = 0L; total[j] = 0L; }
        for (int g = 0; g < GasCount; g++)
        {
          int rowBase = g * RegionStride + start;
          kernel(delta + rowBase, u + rowBase, net + rowBase, moved, total, count);
        }
      }
    }

    /// <summary>
    /// Times every variant round-robin rather than all of one then all of the next.
    ///
    /// Measuring them in blocks let turbo-clock drift and background load masquerade as signal: a
    /// first attempt had absolute figures swinging 2x between runs and reported one variant as
    /// *faster* than a strictly cheaper one. Interleaving spreads any drift across all variants
    /// equally, so the ratios survive it.
    ///
    /// Reports the minimum as the headline. Benchmark noise here is strictly additive - interrupts,
    /// contention, migration - so the fastest observed pass is the best estimate of the real cost,
    /// and the gap to the median says how much to trust it.
    /// </summary>
    private static (string Name, double Min, double Median)[] Interleaved(
        (string Name, Action Run, bool Vector)[] variants, Action reseed)
    {
      const int Warmup = 30;
      const int WarmupMs = 1500;
      const int Rounds = 40;

      var samples = new double[variants.Length][];
      for (int v = 0; v < variants.Length; v++) samples[v] = new double[Rounds];

      bool prev = FluxKernels.UseVector;
      try
      {
        // Warm every variant to tier 1 before any of them is timed. A fixed count was not enough:
        // tier-1 recompilation happens on a background thread after a delay, so 30 quick passes
        // finished on tier-0 code, and the timed rounds caught the switch partway. Measured
        // AccumulateGasFluxRow swung 2.4x between identical runs and read 2-4x slower than with
        // DOTNET_TieredCompilation=0. Warming for wall time as well as count gets past the delay.
        var warmClock = Stopwatch.StartNew();
        for (int i = 0; i < Warmup || warmClock.ElapsedMilliseconds < WarmupMs; i++)
          for (int v = 0; v < variants.Length; v++)
          {
            FluxKernels.UseVector = variants[v].Vector;
            reseed();
            variants[v].Run();
          }

        for (int r = 0; r < Rounds; r++)
          for (int v = 0; v < variants.Length; v++)
          {
            FluxKernels.UseVector = variants[v].Vector;
            reseed();
            var sw = Stopwatch.StartNew();
            variants[v].Run();
            sw.Stop();
            samples[v][r] = sw.Elapsed.TotalMilliseconds;
          }
      }
      finally { FluxKernels.UseVector = prev; }

      var outp = new (string, double, double)[variants.Length];
      for (int v = 0; v < variants.Length; v++)
      {
        Array.Sort(samples[v]);
        outp[v] = (variants[v].Name, samples[v][0], samples[v][Rounds / 2]);
      }
      return outp;
    }

    /// <summary>
    /// Mostly-zero deltas with a realistic sprinkle of movement, matching what a settled map looks
    /// like: most regions quiescent, a minority actually exchanging gas. Deterministic so the two
    /// paths see identical input.
    ///
    /// Touches only [0, liveRegions) of each gas row - exactly what the kernel reads. Reseeding the
    /// whole 2.2 MB of backing store instead made the reseed, not the kernel, decide what was in
    /// cache when the timer started, which inflated ns/element at small sizes by 4x and compressed
    /// the speedup ratio.
    /// </summary>
    private static void Reseed(long* delta, long* u, long* net, int liveRegions)
    {
      ulong s = 0x9E3779B97F4A7C15UL;
      for (int g = 0; g < GasCount; g++)
      {
        int rowBase = g * RegionStride;
        for (int j = 0; j < liveRegions; j++)
        {
          int i = rowBase + j;
          s ^= s << 13; s ^= s >> 7; s ^= s << 17;
          u[i] = (long)(s % 5_000_000_000UL);
          // ~1 in 3 carries a delta, and some of those drive the clamp.
          delta[i] = (s % 3UL) switch
          {
            0UL => 0L,
            1UL => (long)(s % 1_000_000UL),
            _ => -(long)(s % 1_000_000UL),
          };
          net[i] = 0L;
        }
      }
    }

    /// <summary>
    /// A speedup is only meaningful if both paths computed the same thing. The unit tests prove
    /// bit-identity properly; this is a cheap guard against the bench itself measuring a vector path
    /// that quietly did less work.
    /// </summary>
    private static void VerifyPathsAgree(long* delta, long* u, long* net, long* moved, long* total,
                                         int liveRegions, Action reseed, Action onePass)
    {
      int cells = GasCount * RegionStride;
      var scalarU = new long[cells];
      var scalarNet = new long[cells];

      bool prev = FluxKernels.UseVector;
      try
      {
        FluxKernels.UseVector = false;
        reseed(); onePass();
        new Span<long>(u, cells).CopyTo(scalarU);
        new Span<long>(net, cells).CopyTo(scalarNet);

        FluxKernels.UseVector = true;
        reseed(); onePass();

        for (int i = 0; i < cells; i++)
        {
          if (u[i] != scalarU[i] || net[i] != scalarNet[i])
            throw new InvalidOperationException(
                $"vector and scalar paths disagree at {i} (liveRegions={liveRegions}): " +
                $"u {u[i]} vs {scalarU[i]}, net {net[i]} vs {scalarNet[i]}");
        }
      }
      finally { FluxKernels.UseVector = prev; }
    }

    /// <summary>
    /// The scalar kernel with every per-element branch removed arithmetically, and nothing else
    /// changed. Diagnostic only - it never ships, so transcription drift from FluxKernels does not
    /// matter. Its whole purpose is to answer "is the win lane width, or branch elimination?".
    ///
    /// Note this drops Math.Abs's overflow check, so it would wrap rather than throw at
    /// long.MinValue - the same divergence the vector path has.
    /// </summary>
    private static void ApplyGasRowBranchFree(long* d, long* u, long* net,
                                              long* moved, long* total, int count)
    {
      for (int j = 0; j < count; j++)
      {
        long delta = d[j];
        long nz = (delta | -delta) >> 63;        // -1 when delta != 0, else 0
        long sum = u[j] + delta;
        long clamped = sum & ~(sum >> 63);       // max(0, sum)
        long newU = (clamped & nz) | (u[j] & ~nz);
        u[j] = newU;
        net[j] = (delta & nz) | (net[j] & ~nz);
        long sign = delta >> 63;
        moved[j] += (delta ^ sign) - sign;       // abs(delta), no overflow check
        total[j] += newU;
        d[j] = 0;
      }
    }

    /// <summary>
    /// The production scalar kernel with exactly one change: a branch-free abs in place of
    /// math.abs's Math.Abs. Everything else, including math.select and math.max, is untouched.
    /// Diagnostic only.
    /// </summary>
    private static void ApplyGasRowFastAbs(long* d, long* u, long* net,
                                           long* moved, long* total, int count)
    {
      for (int j = 0; j < count; j++)
      {
        long delta = d[j];
        bool hasDelta = delta != 0;
        u[j] = math.select(u[j], math.max(0L, u[j] + delta), hasDelta);
        net[j] = math.select(net[j], delta, hasDelta);
        long sign = delta >> 63;
        moved[j] += (delta ^ sign) - sign;
        total[j] += u[j];
        d[j] = 0;
      }
    }

    private static long* Alloc(int count)
    {
      // 64-byte aligned so neither path is penalised by a split cache line.
      var p = (long*)NativeMemory.AlignedAlloc((nuint)(count * sizeof(long)), 64);
      NativeMemory.Fill(p, (nuint)(count * sizeof(long)), 0);
      return p;
    }
  }
}
