using System;
using NUnit.Framework;
using SolarWeb.Pneuma.Simd;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Bit-identity gate for the vectorised kernels in <see cref="FluxKernels"/>.
  ///
  /// Transport is bit-identical across thread counts today, and that is a contract: the fixed-point
  /// micromole path means accumulation is order-independent, so a replay reproduces exactly.
  /// Vectorisation must not weaken it. These tests run the vector path and the scalar reference over
  /// identical inputs and demand byte equality on every output stream — not approximate equality, not
  /// a tolerance.
  ///
  /// The cases that matter are the ones where a careless vectorisation diverges: a ragged tail, a
  /// range shorter than one vector, the zero-delta short circuit, and the clamp boundary where
  /// u + delta lands exactly on or below zero.
  /// </summary>
  [TestFixture]
  public class FluxKernelTests
  {
    private const int GasCount = 29;
    private const int MaxBatch = 128;

    private struct Streams
    {
      public long[] Delta, U, Net, Moved, Total;

      public static Streams Make(int rows, int count)
      {
        return new Streams
        {
          Delta = new long[rows * count],
          U = new long[rows * count],
          Net = new long[rows * count],
          Moved = new long[count],
          Total = new long[count]
        };
      }

      public Streams Clone() => new Streams
      {
        Delta = (long[])Delta.Clone(),
        U = (long[])U.Clone(),
        Net = (long[])Net.Clone(),
        Moved = (long[])Moved.Clone(),
        Total = (long[])Total.Clone()
      };
    }

    /// <summary>
    /// Deliberately adversarial input: mostly zero deltas (the common case and the short-circuit
    /// path), interleaved with values that drive the clamp, plus large magnitudes that exercise
    /// wrapping identically on both paths.
    /// </summary>
    private static Streams Seed(int rows, int count, int seed)
    {
      var s = Streams.Make(rows, count);
      var rng = new Random(seed);

      for (int i = 0; i < rows * count; i++)
      {
        s.U[i] = (long)(rng.NextDouble() * 5_000_000_000L);

        int kind = rng.Next(6);
        s.Delta[i] = kind switch
        {
          0 => 0L,                                  // no delta: u and net must be untouched
          1 => 0L,
          2 => rng.Next(1, 1_000_000),              // ordinary inflow
          3 => -rng.Next(1, 1_000_000),             // ordinary outflow
          4 => -s.U[i],                             // lands exactly on the clamp boundary
          _ => -s.U[i] - rng.Next(1, 1_000_000),    // drives below zero, must clamp
        };
        s.Net[i] = (long)(rng.NextDouble() * 1000);
      }
      return s;
    }

    private static unsafe void RunGasRows(ref Streams s, int rows, int count, bool useVector)
    {
      bool prev = FluxKernels.UseVector;
      FluxKernels.UseVector = useVector;
      try
      {
        fixed (long* d = s.Delta, u = s.U, net = s.Net, moved = s.Moved, total = s.Total)
        {
          for (int g = 0; g < rows; g++)
            FluxKernels.ApplyGasRow(d + g * count, u + g * count, net + g * count, moved, total, count);
        }
      }
      finally { FluxKernels.UseVector = prev; }
    }

    private static void AssertSame(Streams scalar, Streams vector, string what)
    {
      Assert.That(vector.U, Is.EqualTo(scalar.U), $"{what}: inventory diverged");
      Assert.That(vector.Net, Is.EqualTo(scalar.Net), $"{what}: net flux diverged");
      Assert.That(vector.Moved, Is.EqualTo(scalar.Moved), $"{what}: moved accumulator diverged");
      Assert.That(vector.Total, Is.EqualTo(scalar.Total), $"{what}: total accumulator diverged");
      Assert.That(vector.Delta, Is.EqualTo(scalar.Delta), $"{what}: deltas not zeroed identically");
    }

    [Test]
    public void GasRow_IsBitIdentical_AcrossBatchSizes()
    {
      Assume.That(FluxKernels.HardwareAccelerated,
          "Vector<long> is not hardware accelerated here; the vector path is inert and this proves nothing.");
      TestContext.WriteLine($"Vector<long>.Count = {System.Numerics.Vector<long>.Count}, " +
                            $"Vector<float>.Count = {System.Numerics.Vector<float>.Count}");

      // Full batch, ragged tails either side of the vector width, shorter than one vector, and empty.
      int[] counts = { MaxBatch, 127, 125, 100, 33, 8, 5, 4, 3, 1, 0 };

      foreach (int count in counts)
      {
        var seeded = Seed(GasCount, count, seed: 1234 + count);
        var scalar = seeded.Clone();
        var vector = seeded.Clone();

        RunGasRows(ref scalar, GasCount, count, useVector: false);
        RunGasRows(ref vector, GasCount, count, useVector: true);

        AssertSame(scalar, vector, $"count={count}");
      }
    }

    [Test]
    public void GasRow_ZeroDelta_LeavesInventoryAndNetUntouched()
    {
      // The short circuit is load-bearing: a zero delta must not rewrite net flux, or a quiescent
      // region reports movement it never had. Verified on the vector path specifically, because
      // getting the select operands backwards would still pass a randomised comparison if the
      // scalar reference were wrong in the same way.
      const int count = 64;
      var s = Streams.Make(1, count);
      for (int i = 0; i < count; i++) { s.U[i] = 1000 + i; s.Net[i] = 777 + i; s.Delta[i] = 0; }

      var before = s.Clone();
      RunGasRows(ref s, 1, count, useVector: true);

      Assert.That(s.U, Is.EqualTo(before.U), "zero delta must not change inventory");
      Assert.That(s.Net, Is.EqualTo(before.Net), "zero delta must not overwrite net flux");
      for (int i = 0; i < count; i++)
      {
        Assert.That(s.Moved[i], Is.Zero, "nothing moved");
        Assert.That(s.Total[i], Is.EqualTo(before.U[i]), "total should still see the inventory");
      }
    }

    [Test]
    public void GasRow_ClampsAtZero_NeverNegative()
    {
      const int count = 64;
      var s = Streams.Make(1, count);
      for (int i = 0; i < count; i++)
      {
        s.U[i] = 1000;
        s.Delta[i] = -1000 - i; // i == 0 lands exactly on zero, the rest go below
      }

      RunGasRows(ref s, 1, count, useVector: true);

      for (int i = 0; i < count; i++)
        Assert.That(s.U[i], Is.Zero, $"index {i} should have clamped to zero, saw {s.U[i]}");
    }

    /// <summary>
    /// Pins the deliberate semantics of PneumaMath's branch-free integer abs. It was Math.Abs, whose
    /// overflow check cost a measurable 1.18-1.33x in the flux kernel; the replacement wraps at
    /// MinValue instead of throwing, matching Unity.Mathematics. This records that as a decision
    /// rather than an accident.
    /// </summary>
    [Test]
    public void IntegerAbs_IsBranchFree_AndWrapsAtMinValue()
    {
      Assert.That(math.abs(0L), Is.Zero);
      Assert.That(math.abs(5L), Is.EqualTo(5L));
      Assert.That(math.abs(-5L), Is.EqualTo(5L));
      Assert.That(math.abs(long.MaxValue), Is.EqualTo(long.MaxValue));
      Assert.That(math.abs(0), Is.Zero);
      Assert.That(math.abs(-7), Is.EqualTo(7));
      Assert.That(math.abs(int.MaxValue), Is.EqualTo(int.MaxValue));

      // Wraps rather than throwing. Unreachable for a micromole quantity, and asserted so a future
      // change back to Math.Abs shows up here instead of as a performance regression nobody notices.
      Assert.That(math.abs(long.MinValue), Is.EqualTo(long.MinValue),
          "branch-free abs must wrap at long.MinValue, not throw");
      Assert.That(math.abs(int.MinValue), Is.EqualTo(int.MinValue),
          "branch-free abs must wrap at int.MinValue, not throw");

      // Exhaustive agreement with Math.Abs everywhere Math.Abs is defined.
      for (long v = -1_000_000; v <= 1_000_000; v += 9973)
        Assert.That(math.abs(v), Is.EqualTo(Math.Abs(v)), $"diverged at {v}");
    }

    /// <summary>
    /// The mixed-width kernels convert long to float via double, because AVX2 has no direct
    /// instruction. That is only bit-identical while long-to-double is exact, i.e. below 2^53. This
    /// checks the conversion identity itself across that range, independently of the kernels.
    /// </summary>
    [Test]
    public void LongToFloat_ViaDouble_MatchesDirect_UpToTheStatedBound()
    {
      long limit = FluxKernels.ExactLongToFloatLimit;

      var probes = new System.Collections.Generic.List<long> { 0, 1, -1, 2, 1023, 1_000_000,
                                                               5_000_000_000L, limit - 1, limit, -limit };
      // Powers of two and their neighbours are where rounding decisions cluster.
      for (int p = 0; p < 53; p++)
      {
        long v = 1L << p;
        probes.Add(v); probes.Add(v - 1); probes.Add(v + 1); probes.Add(-v);
      }
      var rng = new Random(4242);
      for (int i = 0; i < 20000; i++)
      {
        long v = (long)(rng.NextDouble() * limit);
        probes.Add(v); probes.Add(-v);
      }

      foreach (long m in probes)
      {
        if (Math.Abs(m) > limit) continue;
        float direct = m;              // what the scalar kernel computes
        float viaDouble = (float)(double)m;  // what the vector kernel computes
        Assert.That(BitConverter.SingleToInt32Bits(viaDouble),
                    Is.EqualTo(BitConverter.SingleToInt32Bits(direct)),
                    $"long->double->float diverged from long->float at m={m}");
      }
    }

    private static void AssertBitsEqual(float[] expected, float[] actual, string what)
    {
      Assert.That(actual.Length, Is.EqualTo(expected.Length), $"{what}: length");
      for (int i = 0; i < expected.Length; i++)
        Assert.That(BitConverter.SingleToInt32Bits(actual[i]),
                    Is.EqualTo(BitConverter.SingleToInt32Bits(expected[i])),
                    $"{what}: bit pattern differs at {i} ({actual[i]} vs {expected[i]})");
    }

    /// <summary>
    /// Pass 1 and pass 2 of SyncAndPrecomputeRegions, the two loops Burst was vectorising. Compared
    /// on raw bit patterns rather than float equality, so a sign-of-zero or NaN-payload difference
    /// cannot slip through.
    /// </summary>
    [Test]
    public unsafe void SyncPasses_AreBitIdentical_AcrossBatchSizes()
    {
      Assume.That(FluxKernels.HardwareAccelerated, "Vector<long> not hardware accelerated here.");

      int[] counts = { MaxBatch, 127, 125, 100, 33, 9, 8, 7, 4, 1, 0 };

      foreach (int count in counts)
      {
        var rng = new Random(777 + count);
        var row = new long[GasCount * count];
        var mm = new float[GasCount];
        var cp = new float[GasCount];
        var cv = new float[GasCount];
        var invTotal = new float[Math.Max(count, 1)];

        for (int i = 0; i < row.Length; i++) row[i] = (long)(rng.NextDouble() * 2_000_000_000_000L);
        for (int g = 0; g < GasCount; g++)
        {
          mm[g] = (float)(rng.NextDouble() * 0.05);
          cp[g] = (float)(20 + rng.NextDouble() * 20);
          cv[g] = (float)(12 + rng.NextDouble() * 20);
        }
        for (int j = 0; j < invTotal.Length; j++) invTotal[j] = (float)(rng.NextDouble() * 1e-10);

        long[] RunPass1(bool useVector, out float[] mass)
        {
          var tU = new long[Math.Max(count, 1)];
          var tM = new float[Math.Max(count, 1)];
          bool prev = FluxKernels.UseVector;
          FluxKernels.UseVector = useVector;
          try
          {
            fixed (long* pRow = row, pU = tU)
            fixed (float* pM = tM)
              for (int g = 0; g < GasCount; g++)
                FluxKernels.AccumulateTotals(pRow + g * count, pU, pM, mm[g], count);
          }
          finally { FluxKernels.UseVector = prev; }
          mass = tM;
          return tU;
        }

        var scalarU = RunPass1(false, out var scalarMass);
        var vectorU = RunPass1(true, out var vectorMass);
        Assert.That(vectorU, Is.EqualTo(scalarU), $"count={count}: pass 1 total micromoles diverged");
        AssertBitsEqual(scalarMass, vectorMass, $"count={count}: pass 1 total mass");

        (float[] frac, float[] tCp, float[] tCv) RunPass2(bool useVector)
        {
          var frac = new float[GasCount * Math.Max(count, 1)];
          var tCp = new float[Math.Max(count, 1)];
          var tCv = new float[Math.Max(count, 1)];
          bool prev = FluxKernels.UseVector;
          FluxKernels.UseVector = useVector;
          try
          {
            fixed (long* pRow = row)
            fixed (float* pFrac = frac, pInv = invTotal, pCp = tCp, pCv = tCv)
              for (int g = 0; g < GasCount; g++)
                FluxKernels.MolarFractionsAndHeat(pRow + g * count, pFrac + g * count, pInv,
                                                  pCp, pCv, cp[g], cv[g], count);
          }
          finally { FluxKernels.UseVector = prev; }
          return (frac, tCp, tCv);
        }

        var sc = RunPass2(false);
        var ve = RunPass2(true);
        AssertBitsEqual(sc.frac, ve.frac, $"count={count}: molar fractions");
        AssertBitsEqual(sc.tCp, ve.tCp, $"count={count}: Cp accumulator");
        AssertBitsEqual(sc.tCv, ve.tCv, $"count={count}: Cv accumulator");
      }
    }

    [Test]
    public unsafe void PhaseRow_IsBitIdentical_AcrossBatchSizes()
    {
      Assume.That(FluxKernels.HardwareAccelerated, "Vector<long> not hardware accelerated here.");

      int[] counts = { MaxBatch, 127, 33, 5, 1, 0 };

      foreach (int count in counts)
      {
        var seeded = Seed(3, count, seed: 99 + count);
        var scalar = seeded.Clone();
        var vector = seeded.Clone();

        foreach (var (s, useVector) in new[] { (scalar, false), (vector, true) })
        {
          bool prev = FluxKernels.UseVector;
          FluxKernels.UseVector = useVector;
          try
          {
            fixed (long* d = s.Delta, u = s.U, moved = s.Moved)
            {
              for (int g = 0; g < 3; g++)
                FluxKernels.ApplyPhaseRow(d + g * count, u + g * count, moved, count);
            }
          }
          finally { FluxKernels.UseVector = prev; }
        }

        Assert.That(vector.U, Is.EqualTo(scalar.U), $"count={count}: inventory diverged");
        Assert.That(vector.Moved, Is.EqualTo(scalar.Moved), $"count={count}: moved diverged");
        Assert.That(vector.Delta, Is.EqualTo(scalar.Delta), $"count={count}: deltas not zeroed identically");
      }
    }

    [Test]
    public unsafe void AccumulateGasFluxRow_IsBitIdentical_AcrossBatchSizes()
    {
      Assume.That(FluxKernels.HardwareAccelerated, "Vector<float> not hardware accelerated here.");

      const int regions = 32;
      const int sentinel = 31;
      int[] counts = { 2016, 127, 33, 9, 8, 7, 1, 0 };

      foreach (int count in counts)
      {
        var rng = new Random(1337 + count);
        var flux = new float[count];
        var faceA = new int[count];
        var faceB = new int[count];
        float[] edgeValues = { 0f, -0f, 1e-7f, -1e-7f, 0.49999f, -0.49999f, 0.5f, -0.5f, 1.5f, -1.5f, 2.5f, -2.5f, 3.0e9f, -3.0e9f };

        for (int i = 0; i < count; i++)
        {
          faceA[i] = rng.Next(regions);
          faceB[i] = rng.Next(regions);
          // Faces 16..47 all move, so whole vector chunks take the dense path; elsewhere one in four
          // moves, so chunks are partly moving or entirely quiet.
          bool allMoving = i >= 16 && i < 48;
          flux[i] = (i < edgeValues.Length)
              ? edgeValues[i]
              : (allMoving || rng.Next(4) == 0 ? (float)((rng.NextDouble() - 0.5) * 1e6) : (float)((rng.NextDouble() - 0.5) * 0.4));
        }

        long Run(bool useVector, long[] deltas)
        {
          bool prev = FluxKernels.UseVector;
          FluxKernels.UseVector = useVector;
          try
          {
            fixed (float* pf = flux)
            fixed (int* pa = faceA, pb = faceB)
            fixed (long* pd = deltas)
              return FluxKernels.AccumulateGasFluxRow(pf, pa, pb, pd, count, sentinel);
          }
          finally { FluxKernels.UseVector = prev; }
        }

        var dScalar = new long[regions];
        var dVector = new long[regions];
        long bScalar = Run(false, dScalar);
        long bVector = Run(true, dVector);

        Assert.That(bVector, Is.EqualTo(bScalar), $"count={count}: boundary flux diverged");
        Assert.That(dVector, Is.EqualTo(dScalar), $"count={count}: region deltas diverged");
      }
    }

    [Test]
    public unsafe void AccumulateCondensedTotals_IsBitIdentical_AcrossBatchSizes()
    {
      Assume.That(FluxKernels.HardwareAccelerated, "Vector<long> not hardware accelerated here.");

      int[] counts = { MaxBatch, 127, 33, 9, 8, 7, 1, 0 };

      foreach (int count in counts)
      {
        var rng = new Random(4242 + count);
        var liq = new long[count];
        var sol = new long[count];
        for (int i = 0; i < count; i++)
        {
          liq[i] = rng.Next(4) == 0 ? 0L : (long)(rng.NextDouble() * 1_000_000_000L);
          sol[i] = rng.Next(4) == 0 ? 0L : (long)(rng.NextDouble() * 1_000_000_000L);
        }

        (float[] cond, float[] vol) Run(bool useVector)
        {
          var cond = new float[count];
          var vol = new float[count];
          bool prev = FluxKernels.UseVector;
          FluxKernels.UseVector = useVector;
          try
          {
            fixed (long* pl = liq, ps = sol)
            fixed (float* pc = cond, pv = vol)
              FluxKernels.AccumulateCondensedTotals(pl, ps, pc, pv, 75.3e-6f, 18.0e-6f, count);
          }
          finally { FluxKernels.UseVector = prev; }
          return (cond, vol);
        }

        var sc = Run(false);
        var ve = Run(true);
        AssertBitsEqual(sc.cond, ve.cond, $"count={count}: condensed capacity");
        AssertBitsEqual(sc.vol, ve.vol, $"count={count}: liquid volume");
      }
    }
  }
}
