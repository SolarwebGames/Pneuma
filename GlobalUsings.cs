// Assembly-wide using directives for the shims that fill RimWorld 1.7's Unity compatibility gaps.
//
// Global usings apply only to the assembly being compiled, so this one file is linked into both
// Pneuma and its test project from Directory.Build.props rather than duplicated per project.

// Pneuma's complete math overload set. A using-alias outranks the `math` imported by
// `using Unity.Mathematics;`, so every existing `math.max(...)` call site resolves here unchanged.
// See SolarWeb.Pneuma.Mathematics.math for why the compat layer's own `math` is not enough.
global using math = SolarWeb.Pneuma.Mathematics.math;
global using uint4 = SolarWeb.Pneuma.Mathematics.uint4;

// Container members the compat layer lacks: ParallelWriter<T>, AsParallelWriter,
// AsDeferredJobArray, NativeArray.Sort, FixedString32Bytes.
global using SolarWeb.Pneuma.Native;

// IJobParallelForBatch, ScheduleBatch and the 3-argument JobHandle combine, none of which the
// compat layer or vanilla provides.
global using SolarWeb.Pneuma.Scheduling;
