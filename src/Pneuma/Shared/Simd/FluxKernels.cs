using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace SolarWeb.Pneuma.Simd
{
  /// <summary>
  /// Hand-vectorised inner loops, extracted from the jobs that own them so that one implementation is
  /// both what ships and what the benchmark measures.
  ///
  /// Burst is gone on RimWorld 1.7 and RyuJIT does not auto-vectorise loops, so every hot loop now
  /// runs one lane wide. On an AVX2 machine <c>Vector&lt;long&gt;.Count</c> is 4 and
  /// <c>Vector&lt;float&gt;.Count</c> is 8, which is the headroom these kernels exist to recover.
  ///
  /// <b>Every kernel here is bit-identical to its scalar reference, by construction.</b> Elementwise
  /// SIMD performs the same IEEE/integer operation per lane as the scalar code; only reassociation
  /// changes results. So the rules, which the implementations below follow and
  /// <c>FluxKernelTests</c> enforces:
  ///
  /// <list type="bullet">
  /// <item>Vectorise the dimension the scalar loop already iterates. Never reduce horizontally.</item>
  /// <item>Mirror <see cref="Mathematics.math"/>'s ternaries exactly. It defines
  ///       <c>max(x,y) =&gt; x &gt; y ? x : y</c>, so use
  ///       <c>ConditionalSelect(GreaterThan(x, y), x, y)</c> rather than <c>Vector.Max</c> — which
  ///       sidesteps any question about the hardware instruction's NaN or signed-zero behaviour.</item>
  /// <item>No FMA, no approximate reciprocals.</item>
  /// </list>
  ///
  /// A consequence worth keeping: because nothing reduces across lanes, results are independent of
  /// vector width as well as of thread count. These kernels produce identical output on an AVX-512
  /// machine, which is what keeps saves portable.
  /// </summary>
  public static unsafe class FluxKernels
  {
    /// <summary>
    /// A/B switch for benchmarking and for the bit-identity tests. Read once per row, not per
    /// element, so it costs nothing measurable. Never changed mid-tick.
    /// </summary>
    public static bool UseVector = true;

    /// <summary>
    /// True when <see cref="Vector{T}"/> maps to real SIMD registers for the types these kernels use.
    /// </summary>
    public static bool HardwareAccelerated => Vector.IsHardwareAccelerated && Vector<long>.Count > 1;

    /// <summary>
    /// One gas row of <see cref="Jobs.Diffusion.ApplyConservativeRegionFlux"/>: apply the pending
    /// delta to the live inventory, clamp at zero, record the net flux, accumulate how much moved and
    /// what the region now holds, and zero the delta as it is consumed.
    ///
    /// All six streams are indexed by the same <paramref name="count"/>-long region range. The caller
    /// loops gases on the outside, so <paramref name="moved"/> and <paramref name="total"/> accumulate
    /// across gases per region — vectorising over regions leaves that accumulation order untouched.
    ///
    /// Integer throughout, so exactness is not merely preserved but unconditional. The one divergence
    /// from the scalar reference is at <see cref="long.MinValue"/>, where <c>Math.Abs</c> throws and
    /// <c>Vector.Abs</c> wraps; a micromole delta cannot reach it, and the test pins the boundary that
    /// is actually reachable.
    /// </summary>
    public static void ApplyGasRow(long* d, long* u, long* net, long* moved, long* total, int count)
    {
      int j = 0;

      if (UseVector && HardwareAccelerated)
      {
        int w = Vector<long>.Count;
        Vector<long> zero = Vector<long>.Zero;

        for (; j <= count - w; j += w)
        {
          Vector<long> vd = Vector.LoadUnsafe(ref *(d + j));
          Vector<long> vu = Vector.LoadUnsafe(ref *(u + j));

          // hasDelta == !(delta == 0). Keeping the "is zero" mask and swapping the select operands
          // avoids a complement and reads the same way as the scalar `math.select(old, new, hasDelta)`.
          Vector<long> isZero = Vector.Equals(vd, zero);

          Vector<long> sum = vu + vd;
          Vector<long> clamped = Vector.ConditionalSelect(Vector.GreaterThan(sum, zero), sum, zero);
          Vector<long> newU = Vector.ConditionalSelect(isZero, vu, clamped);
          newU.StoreUnsafe(ref *(u + j));

          Vector<long> vnet = Vector.LoadUnsafe(ref *(net + j));
          Vector.ConditionalSelect(isZero, vnet, vd).StoreUnsafe(ref *(net + j));

          (Vector.LoadUnsafe(ref *(moved + j)) + Vector.Abs(vd)).StoreUnsafe(ref *(moved + j));
          (Vector.LoadUnsafe(ref *(total + j)) + newU).StoreUnsafe(ref *(total + j));

          zero.StoreUnsafe(ref *(d + j));
        }
      }

      // Scalar tail. Also the whole loop when vectorisation is off or unavailable, which makes this
      // the reference implementation the tests compare against.
      for (; j < count; j++)
      {
        long delta = d[j];
        bool hasDelta = delta != 0;
        u[j] = math.select(u[j], math.max(0L, u[j] + delta), hasDelta);
        net[j] = math.select(net[j], delta, hasDelta);
        moved[j] += math.abs(delta);
        total[j] += u[j];
        d[j] = 0;
      }
    }

    /// <summary>
    /// One phase row of <see cref="Jobs.Diffusion.ApplyConservativeRegionFlux"/>: the liquid and solid
    /// variant, which has no net-flux stream and no inventory accumulation.
    /// </summary>
    public static void ApplyPhaseRow(long* d, long* u, long* moved, int count)
    {
      int j = 0;

      if (UseVector && HardwareAccelerated)
      {
        int w = Vector<long>.Count;
        Vector<long> zero = Vector<long>.Zero;

        for (; j <= count - w; j += w)
        {
          Vector<long> vd = Vector.LoadUnsafe(ref *(d + j));
          Vector<long> vu = Vector.LoadUnsafe(ref *(u + j));
          Vector<long> isZero = Vector.Equals(vd, zero);

          Vector<long> sum = vu + vd;
          Vector<long> clamped = Vector.ConditionalSelect(Vector.GreaterThan(sum, zero), sum, zero);
          Vector.ConditionalSelect(isZero, vu, clamped).StoreUnsafe(ref *(u + j));

          (Vector.LoadUnsafe(ref *(moved + j)) + Vector.Abs(vd)).StoreUnsafe(ref *(moved + j));

          zero.StoreUnsafe(ref *(d + j));
        }
      }

      for (; j < count; j++)
      {
        long delta = d[j];
        bool hasDelta = delta != 0;
        u[j] = math.select(u[j], math.max(0L, u[j] + delta), hasDelta);
        moved[j] += math.abs(delta);
        d[j] = 0;
      }
    }
    /// <summary>
    /// True when the long/float lane ratio is the 2:1 the mixed-width kernels below assume. Every
    /// current <see cref="Vector{T}"/> target satisfies it (both counts are register width divided by
    /// element size), but the kernels fall back to scalar rather than assume it.
    /// </summary>
    private static bool MixedWidthOk => Vector<float>.Count == 2 * Vector<long>.Count;

    /// <summary>
    /// The largest magnitude for which <c>(float)(double)m == (float)m</c>, i.e. where routing a
    /// <c>long</c> to <c>float</c> through <c>double</c> rounds exactly once and so matches the
    /// scalar conversion bit-for-bit.
    ///
    /// AVX2 has no long-to-float instruction (that is AVX-512's <c>vcvtqq2ps</c>), so the mixed-width
    /// kernels convert via <c>double</c>. long-to-double is exact below 2^53, leaving the
    /// double-to-float narrowing as the only rounding — identical to converting straight to float.
    /// Above 2^53 the two roundings can disagree in the last bit.
    ///
    /// Micromole quantities do not come close. A 25,000 m^3 room at one atmosphere holds about
    /// 1.0e12 micromoles of a gas, four orders of magnitude below this, and the overpressure system
    /// breaches long before pressure could close that gap. <c>FluxKernelTests</c> asserts the
    /// conversion identity holds across magnitudes up to this bound, so the assumption is checked
    /// rather than hoped for. Beyond it the double rounding is simply not guaranteed to agree.
    /// </summary>
    public const long ExactLongToFloatLimit = 1L << 53;

    /// <summary>
    /// Pass 1 of <see cref="Jobs.Diffusion.SyncAndPrecomputeRegions"/>, for one gas row: accumulate
    /// the region's total micromoles and its total mass.
    ///
    /// The caller loops gases on the outside, so both accumulators sum across gases per region.
    /// Vectorising over regions leaves that order untouched, which is what keeps the result
    /// bit-identical. Eight regions per iteration: the float lane count, with two long vectors
    /// feeding it.
    /// </summary>
    public static void AccumulateTotals(long* row, long* tUMoles, float* tMass, float mmScaled, int count)
    {
      int j = 0;

      if (UseVector && HardwareAccelerated && MixedWidthOk)
      {
        int wL = Vector<long>.Count;
        int wF = Vector<float>.Count;
        var mm = new Vector<float>(mmScaled);

        for (; j <= count - wF; j += wF)
        {
          Vector<long> m0 = Vector.LoadUnsafe(ref *(row + j));
          Vector<long> m1 = Vector.LoadUnsafe(ref *(row + j + wL));

          (Vector.LoadUnsafe(ref *(tUMoles + j)) + m0).StoreUnsafe(ref *(tUMoles + j));
          (Vector.LoadUnsafe(ref *(tUMoles + j + wL)) + m1).StoreUnsafe(ref *(tUMoles + j + wL));

          // long -> double (exact below 2^53) -> float: one rounding, same as the scalar (float)m.
          Vector<float> mf = Vector.Narrow(Vector.ConvertToDouble(m0), Vector.ConvertToDouble(m1));

          // Separate multiply and add. Never Fma.MultiplyAdd: fusing changes the rounding.
          (Vector.LoadUnsafe(ref *(tMass + j)) + mf * mm).StoreUnsafe(ref *(tMass + j));
        }
      }

      for (; j < count; j++)
      {
        long m = row[j];
        tUMoles[j] += m;
        tMass[j] += m * mmScaled;
      }
    }

    /// <summary>
    /// Pass 2 of <see cref="Jobs.Diffusion.SyncAndPrecomputeRegions"/>, for one gas row: write the
    /// molar fraction and accumulate the mixture's heat capacities.
    ///
    /// Same shape and the same guarantees as <see cref="AccumulateTotals"/>.
    /// </summary>
    public static void MolarFractionsAndHeat(long* row, float* fracRow, float* invTotal,
                                             float* tCp, float* tCv, float cp, float cv, int count)
    {
      int j = 0;

      if (UseVector && HardwareAccelerated && MixedWidthOk)
      {
        int wL = Vector<long>.Count;
        int wF = Vector<float>.Count;
        var vcp = new Vector<float>(cp);
        var vcv = new Vector<float>(cv);

        for (; j <= count - wF; j += wF)
        {
          Vector<long> m0 = Vector.LoadUnsafe(ref *(row + j));
          Vector<long> m1 = Vector.LoadUnsafe(ref *(row + j + wL));
          Vector<float> mf = Vector.Narrow(Vector.ConvertToDouble(m0), Vector.ConvertToDouble(m1));

          Vector<float> frac = mf * Vector.LoadUnsafe(ref *(invTotal + j));
          frac.StoreUnsafe(ref *(fracRow + j));

          (Vector.LoadUnsafe(ref *(tCp + j)) + frac * vcp).StoreUnsafe(ref *(tCp + j));
          (Vector.LoadUnsafe(ref *(tCv + j)) + frac * vcv).StoreUnsafe(ref *(tCv + j));
        }
      }

      for (; j < count; j++)
      {
        float frac = row[j] * invTotal[j];
        fracRow[j] = frac;
        tCp[j] += frac * cp;
        tCv[j] += frac * cv;
      }
    }
  }
}
