using System;

namespace SolarWeb.Pneuma.Compiler
{
  /// <summary>
  /// How aggressively a job should be optimised. RimWorld 1.7's compatibility layer provides a
  /// <c>Unity.Burst.BurstCompileAttribute</c>, but it only carries <c>CompileSynchronously</c> —
  /// there is no <c>OptimizeFor</c>, which 57 of Pneuma's jobs set.
  /// </summary>
  public enum OptimizeFor
  {
    Default,
    Performance,
    Size,
    FastCompilation,
    Balanced
  }

  /// <summary>
  /// Marks a job as a hot path.
  ///
  /// Burst itself is gone: RimWorld 1.7 runs on CoreCLR with no Burst AOT step, so every job now
  /// executes as managed IL and this attribute has no effect on codegen. It is deliberately kept
  /// rather than stripped, for two reasons:
  ///
  ///  - it records which 71 jobs were considered hot enough to warrant native compilation, which is
  ///    the shortlist for hand-vectorisation (System.Numerics.Vector&lt;T&gt;) or, if it ever comes to
  ///    it, dispatch to a natively compiled library through Pneuma's own Schedule layer;
  ///  - keeping it means the job structs are otherwise untouched by the 1.7 port, so the diff stays
  ///    reviewable.
  ///
  /// Pneuma declares its own rather than using the compat layer's so the <see cref="OptimizeFor"/>
  /// arguments at the existing call sites continue to compile unchanged.
  /// </summary>
  [AttributeUsage(AttributeTargets.Struct | AttributeTargets.Class | AttributeTargets.Method,
                  AllowMultiple = false)]
  public sealed class BurstCompileAttribute : Attribute
  {
    public OptimizeFor OptimizeFor { get; set; } = OptimizeFor.Default;
    public bool CompileSynchronously { get; set; }
  }

  /// <summary>
  /// Documents that a pointer field does not alias any other. Burst consumed this; nothing does
  /// now, but it is retained as documentation on the two fields that carried it.
  /// </summary>
  [AttributeUsage(AttributeTargets.Field | AttributeTargets.Parameter | AttributeTargets.Struct)]
  public sealed class NoAliasAttribute : Attribute { }
}
