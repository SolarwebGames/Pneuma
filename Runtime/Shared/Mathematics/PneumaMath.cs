using System;
using System.Runtime.CompilerServices;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Mathematics
{
  /// <summary>
  /// The subset of <c>Unity.Mathematics.math</c> that Pneuma uses, completed.
  ///
  /// RimWorld 1.7's compatibility layer ships a partial <c>math</c>: it has no <c>select</c> at all,
  /// no <c>log</c>/<c>log10</c>/<c>ceil</c>/<c>isfinite</c>, no <c>lengthsq(float2)</c>, and none of
  /// the <c>long</c> or <c>double</c> overloads of <c>min</c>/<c>max</c>/<c>abs</c>/<c>clamp</c>.
  /// Pneuma needs all of those — the <c>long</c> overloads in particular, because every mole count
  /// is fixed-point <c>long</c>.
  ///
  /// This type is bound to the simple name <c>math</c> by a <c>global using</c> alias per assembly
  /// (see <c>MathAlias.cs</c> in each project), which takes precedence over the <c>math</c> imported
  /// by <c>using Unity.Mathematics;</c>. That keeps all 311 existing call sites unchanged while
  /// giving them one complete, predictable overload set rather than a mix of two implementations.
  ///
  /// Overloads are deliberately exhaustive over the numeric types at each call site. The missing
  /// <c>long</c> overloads were not a compile error in every case — <c>math.max(0L, x)</c> would
  /// happily bind to the <c>float</c> overload and silently round a 64-bit mole count through 24
  /// bits of mantissa.
  /// </summary>
  public static class math
  {
    // ---- max ----------------------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float max(float x, float y) => x > y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int max(int x, int y) => x > y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long max(long x, long y) => x > y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double max(double x, double y) => x > y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float3 max(float3 x, float3 y) => new(max(x.x, y.x), max(x.y, y.y), max(x.z, y.z));

    // ---- min ----------------------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float min(float x, float y) => x < y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int min(int x, int y) => x < y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long min(long x, long y) => x < y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double min(double x, double y) => x < y ? x : y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float3 min(float3 x, float3 y) => new(min(x.x, y.x), min(x.y, y.y), min(x.z, y.z));

    // ---- abs ----------------------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float abs(float x) => Math.Abs(x);
    /// <summary>
    /// Branch-free integer abs, wrapping at <see cref="int.MinValue"/> / <see cref="long.MinValue"/>
    /// rather than throwing.
    ///
    /// <c>Math.Abs</c> on the integer types carries an overflow check, which is a conditional branch
    /// and a throw path on every call. Measured on ApplyConservativeRegionFlux's inner loop — where
    /// abs runs once per region per gas — removing just that check was worth 1.18-1.33x, before any
    /// vectorisation. See Bench/Program.cs.
    ///
    /// This matches Unity.Mathematics, whose <c>abs</c> is <c>max(-x, x)</c> and so also wraps.
    /// (RimWorld's UnityStubs reimplementation happens to call Math.Abs instead, and has no long
    /// overload at all, which is why Pneuma declares its own.)
    ///
    /// The divergence is only at exactly MinValue, which no quantity in the simulation can reach:
    /// these carry fixed-point micromole amounts, and long.MinValue micromoles is ~9.2e12 mol. The
    /// old behaviour there was an OverflowException thrown from inside a worker thread, which is not
    /// a better outcome than wrapping.
    ///
    /// The xor/subtract form is used rather than <c>max(-x, x)</c> because it is unconditionally
    /// branch-free, instead of depending on the JIT choosing a conditional move.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int abs(int x) { int s = x >> 31; return (x ^ s) - s; }

    /// <inheritdoc cref="abs(int)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long abs(long x) { long s = x >> 63; return (x ^ s) - s; }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double abs(double x) => Math.Abs(x);

    // ---- clamp --------------------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float clamp(float v, float lo, float hi) => max(lo, min(hi, v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int clamp(int v, int lo, int hi) => max(lo, min(hi, v));
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long clamp(long v, long lo, long hi) => max(lo, min(hi, v));

    /// <summary>
    /// Clamps to [0, 1]. Written as max(min(..)) rather than via Math.Clamp so NaN propagates the
    /// same way Unity's does: both comparisons fail and the result is the lower bound.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float saturate(float x) => max(0f, min(1f, x));

    // ---- select -------------------------------------------------------------------------------
    // Argument order is Unity's: the FALSE value comes first. Inverting these would silently flip
    // 17 call sites, several of which gate mole transfers.
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float select(float falseValue, float trueValue, bool test) => test ? trueValue : falseValue;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static int select(int falseValue, int trueValue, bool test) => test ? trueValue : falseValue;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static long select(long falseValue, long trueValue, bool test) => test ? trueValue : falseValue;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double select(double falseValue, double trueValue, bool test) => test ? trueValue : falseValue;

    // ---- rounding -----------------------------------------------------------------------------
    /// <summary>
    /// Rounds to nearest, **halfway cases to even** — matching Unity.Mathematics and the rounding
    /// mode Burst emitted.
    ///
    /// This is load-bearing, not cosmetic. <c>(long)math.round(flux)</c> in
    /// AccumulateRegionDiffusionFlux, AccumulatePlantFlux and UnifiedExchangerProcessor converts
    /// float flux into the fixed-point <c>long</c> mole arrays, so a half-away-from-zero
    /// implementation would change gas transport everywhere, by one micromole at a time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float round(float x) => MathF.Round(x, MidpointRounding.ToEven);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static double round(double x) => Math.Round(x, MidpointRounding.ToEven);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float ceil(float x) => MathF.Ceiling(x);

    // ---- scalar functions ---------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float sqrt(float x) => MathF.Sqrt(x);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float pow(float x, float y) => MathF.Pow(x, y);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float log(float x) => MathF.Log(x);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float log10(float x) => MathF.Log10(x);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float lerp(float start, float end, float t) => start + t * (end - start);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float sign(float x) => x > 0f ? 1f : (x < 0f ? -1f : 0f);

    /// <summary>True for finite values; false for both infinities and NaN (NaN fails the compare).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static bool isfinite(float x) => abs(x) < float.PositiveInfinity;

    // ---- bit twiddling ------------------------------------------------------------------------
    /// <summary>
    /// Trailing zero count. Returns 64 for zero, as Unity does — the gas-mask loops
    /// (<c>while (mask != 0) { g = tzcnt(mask); mask &amp;= mask - 1; }</c>) never pass zero, but the
    /// boundary is part of the contract.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int tzcnt(ulong x) => x == 0 ? 64 : System.Numerics.BitOperations.TrailingZeroCount(x);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int tzcnt(uint x) => x == 0 ? 32 : System.Numerics.BitOperations.TrailingZeroCount(x);

    // ---- vectors ------------------------------------------------------------------------------
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float3 normalize(float3 x)
    {
      float len = MathF.Sqrt(x.x * x.x + x.y * x.y + x.z * x.z);
      return len > 0f ? new float3(x.x / len, x.y / len, x.z / len) : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float lengthsq(float2 x) => x.x * x.x + x.y * x.y;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static float lengthsq(float3 x) => x.x * x.x + x.y * x.y + x.z * x.z;
  }
}
