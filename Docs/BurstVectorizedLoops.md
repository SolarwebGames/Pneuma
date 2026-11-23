# Loops Burst was vectorising

RimWorld 1.7 has no Burst AOT step, so every Pneuma job now runs as managed IL.
Before the port these loops carried `Loop.ExpectVectorized()` assertions inside a
`#if DEBUG && UNITY_BURST_EXPERIMENTAL_LOOP_INTRINSICS` block - i.e. they are the loops whose
auto-vectorisation was considered load-bearing enough to assert on.

The blocks themselves were dead code (the symbol is never defined in the dotnet build) and
have been removed, but the list is kept: it is the shortlist for hand-unrolling or
`System.Numerics.Vector<T>` work if profiling shows the Burst loss matters.

- `Runtime/Jobs/Diffusion/SyncRegionTotalMoles.cs` - pre-removal lines 89, 113
- `Runtime/Jobs/Metabolism/Breathe.cs` - pre-removal lines 101, 121
- `Runtime/Jobs/Metabolism/MetabolicReactions.cs` - pre-removal lines 44, 58, 86
- `Runtime/Jobs/Metabolism/PlasmaDiffusion.cs` - pre-removal lines 65, 109, 176
