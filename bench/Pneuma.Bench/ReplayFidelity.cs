using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using SolarWeb.Pneuma.Simulation;
using SolarWeb.Pneuma.Simulation.Data;

namespace SolarWeb.Pneuma.Bench
{
  /// <summary>
  /// Fidelity harness for performance work. <c>--replay-dump</c> imports a live snapshot (exported in
  /// game with <c>kalyphos.perf.exportSnapshot</c>), steps it N times in sequential mode and exports the
  /// end state. <c>--replay-diff</c> compares two such end states array by array, so a rewrite meant to
  /// be exact can be shown bit-identical, and any other change gets a per-array deviation figure.
  /// </summary>
  internal static class ReplayFidelity
  {
    private const float GameTickSeconds = 4f / 60f;

    public static void Dump(string snapshotPath, int steps, string outPath)
    {
      bool prevSeq = AtmosphereManager.SequentialMode;
      try
      {
        AtmosphereManager.SequentialMode = true;
        using var manager = BenchmarkSnapshotIO.Import(snapshotPath);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < steps; i++) manager.Tick(GameTickSeconds);
        sw.Stop();
        BenchmarkSnapshotIO.Export(manager, outPath);
        Console.WriteLine($"Replayed {steps} steps of '{snapshotPath}' in {sw.Elapsed.TotalMilliseconds:F1} ms " +
                          $"({sw.Elapsed.TotalMilliseconds * 1000.0 / steps:F1} us/step) -> '{outPath}'");
      }
      finally
      {
        AtmosphereManager.SequentialMode = prevSeq;
      }
    }

    /// <returns>Process exit code: 0 when every array is bit-identical, 1 otherwise.</returns>
    public static int Diff(string pathA, string pathB, bool verbose)
    {
      using var a = BenchmarkSnapshotIO.Import(pathA);
      using var b = BenchmarkSnapshotIO.Import(pathB);
      var fa = BenchmarkSnapshotIO.EnumerateFieldBytes(a.State);
      var fb = BenchmarkSnapshotIO.EnumerateFieldBytes(b.State).ToDictionary(x => x.Name);

      int identical = 0, differing = 0;
      double worstRel = 0;
      string worstName = "";
      var lines = new List<string>();
      foreach (var (name, type, bytesA) in fa)
      {
        if (!fb.TryGetValue(name, out var other))
        {
          lines.Add($"  {name}: missing in B");
          differing++;
          continue;
        }
        var bytesB = other.Bytes;
        if (bytesA.AsSpan().SequenceEqual(bytesB))
        {
          identical++;
          if (verbose) lines.Add($"  {name}: identical ({bytesA.Length} B)");
          continue;
        }
        differing++;
        if (bytesA.Length != bytesB.Length)
        {
          lines.Add($"  {name}: LENGTH {bytesA.Length} vs {bytesB.Length} B");
          continue;
        }
        var (count, maxAbs, maxRel, firstIdx) = Compare(type, bytesA, bytesB);
        lines.Add($"  {name} <{type.Name}>: {count} elements differ, first at [{firstIdx}], maxAbs={maxAbs:G6}, maxRel={maxRel:G6}");
        if (maxRel > worstRel) { worstRel = maxRel; worstName = name; }
      }

      Console.WriteLine($"Replay diff '{pathA}' vs '{pathB}': {identical} arrays identical, {differing} differ.");
      foreach (var l in lines) Console.WriteLine(l);
      if (differing > 0) Console.WriteLine($"Worst relative deviation: {worstRel:G6} in {worstName}");
      else Console.WriteLine("BIT-IDENTICAL");
      return differing == 0 ? 0 : 1;
    }

    private static (int count, double maxAbs, double maxRel, int firstIdx) Compare(Type type, byte[] a, byte[] b)
    {
      int count = 0, first = -1;
      double maxAbs = 0, maxRel = 0;
      void Note(int i, double x, double y)
      {
        if (x.Equals(y)) return;
        count++;
        if (first < 0) first = i;
        double abs = Math.Abs(x - y);
        double rel = abs / Math.Max(Math.Max(Math.Abs(x), Math.Abs(y)), 1e-30);
        if (!double.IsNaN(abs)) { maxAbs = Math.Max(maxAbs, abs); maxRel = Math.Max(maxRel, rel); }
      }

      if (type == typeof(float)) { var x = MemoryMarshal.Cast<byte, float>(a); var y = MemoryMarshal.Cast<byte, float>(b); for (int i = 0; i < x.Length; i++) Note(i, x[i], y[i]); }
      else if (type == typeof(double)) { var x = MemoryMarshal.Cast<byte, double>(a); var y = MemoryMarshal.Cast<byte, double>(b); for (int i = 0; i < x.Length; i++) Note(i, x[i], y[i]); }
      else if (type == typeof(long)) { var x = MemoryMarshal.Cast<byte, long>(a); var y = MemoryMarshal.Cast<byte, long>(b); for (int i = 0; i < x.Length; i++) Note(i, x[i], y[i]); }
      else if (type == typeof(int)) { var x = MemoryMarshal.Cast<byte, int>(a); var y = MemoryMarshal.Cast<byte, int>(b); for (int i = 0; i < x.Length; i++) Note(i, x[i], y[i]); }
      else
      {
        int size = Math.Max(1, type == typeof(bool) ? 1 : Marshal.SizeOf(type));
        for (int i = 0; i < a.Length; i += size)
          if (!a.AsSpan(i, size).SequenceEqual(b.AsSpan(i, size))) { count++; if (first < 0) first = i / size; }
        maxAbs = maxRel = double.NaN;
      }
      return (count, maxAbs, maxRel, first);
    }
  }
}
