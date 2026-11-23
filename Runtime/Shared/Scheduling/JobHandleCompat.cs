using System.Runtime.CompilerServices;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Scheduling
{
  /// <summary>
  /// Job handle helpers missing from RimWorld 1.7's Unity compatibility layer, whose
  /// <c>JobHandle.CombineDependencies</c> only has the two-argument form.
  /// </summary>
  public static class JobHandles
  {
    /// <summary>
    /// Combines three dependencies. Folding two pairwise combines is equivalent: the result is a
    /// handle that completes once all three have, and the underlying runtime flattens the
    /// dependency graph anyway.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle Combine(JobHandle a, JobHandle b, JobHandle c)
        => JobHandle.CombineDependencies(JobHandle.CombineDependencies(a, b), c);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static JobHandle Combine(JobHandle a, JobHandle b, JobHandle c, JobHandle d)
        => JobHandle.CombineDependencies(Combine(a, b, c), d);
  }
}
