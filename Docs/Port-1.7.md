# Porting Pneuma to RimWorld 1.7 (post-Unity)

**Status.** Pneuma: ported and collapsed to a single assembly, test suite 58 of 58. Kalyphos: ported,
clean Debug and Release builds, 1.7-only. Stratum: now builds 1.6 and 1.7 side by side, so the
dependency chain is unblocked — see `Stratum/Docs/DualVersion-1.6-1.7.md`. Nothing has been run in
game yet.

## What changed in the game

RimWorld 1.7 dropped Unity. The install is now:

- **Engine**: `Brutal.*` — Vulkan, GLFW, ImGui, Slang, FreeType.
- **Runtime**: CoreCLR (`coreclr.dll`, `hostfxr.dll`), `"tfm": "net10.0"`, on a custom CLR build
  identifying itself as `10.0.13-waylithclr.dev` ("WaylithClr").
- **Unity compatibility**: `RimWorld.runtimeconfig.json` sets
  `WaylithClr.AssemblyNameRedirects: "UnityEngine*=UnityStubs;Unity.*=UnityStubs;…"`, so every
  `Unity.*` assembly reference is bound to `UnityStubs.dll` at load time.

`UnityStubs.dll` is a real implementation, not a set of throwing stubs: `NativeArray<T>` (43
methods), `NativeList<T>` (36), `NativeQueue<T>` (20), `JobHandle` (14), `math` (78),
`UnsafeUtility` (13), plus `float2`/`float3`/`int3`, `UnsafeList<T>`, `NativeHashMap`,
`NativeSlice`, the `[ReadOnly]`/`[WriteOnly]`/`[NativeDisableParallelForRestriction]` attributes,
and `IJob`/`IJobFor`/`IJobParallelFor`/`IJobParallelForDefer` with their scheduling extensions.

So Pneuma keeps its `using Unity.Collections;` and `using Unity.Mathematics;` source unchanged and
simply compiles against `UnityStubs` instead of the old Unity assemblies.

**Burst is gone.** `BurstRuntime` has one method and there is no native library loading, so every
job now runs as managed IL — but on RyuJIT rather than Mono's JIT. `Docs/BurstVectorizedLoops.md`
lists the five loops that previously carried `Loop.ExpectVectorized()` assertions; those are the
shortlist if the lost auto-vectorisation turns out to matter.

## The job runtime underneath

`Waylith.Jobs.WaylithJobRuntime` (public, in `Waylith.dll`) is a proper dependency-aware job system:
`ProcessorCount - 1` dedicated threads at `AboveNormal`, integer handle ids with continuations,
work stealing (`WaitForCompletion(allowStealing: true)`), `ConcurrentBag`-pooled single-job runners,
and `ParallelForJobRunner<TJob>` — one allocation per schedule with dynamic chunk claiming via
`Interlocked.Add`. It is better than anything worth hand-writing.

**But the Unity compat shim in front of it does not use that path.**
`Unity.Jobs.UnityJobScheduling.ScheduleParallel` pre-splits the range into an `Action[]`, and
`IJobParallelForExtensions.Schedule` makes each closure capture a *copy of the job struct*:

```csharp
(int start, int end) => {
    T0 chunkJob = jobData;                    // one struct copy PER BATCH
    return () => { for (int i = start; i < end; i++) val.Execute(i); };
}
```

Pneuma's job structs are large — `ComputeRegionGasDiffusion` has 34 fields, 26 of them
`NativeArray<T>` (16 B each) ≈ 450 B per copy. At `MaxBatch = 64` over a few thousand faces that is
tens of KB per dispatch, across ~40 dispatches per tick at 15 Hz, against a simulation that
currently allocates **nothing** per tick. It also loses the dynamic load balancing, which matters
because per-element cost is deliberately non-uniform (sentinel faces are skipped).

Notably `IJobParallelForDeferExtensions.Schedule` *does* take the good path
(`WaylithJobRuntime.ScheduleFor<DeferredJob<T>>`, a struct adapter), and it resolves `list.Length`
inside an outer job, so deferred iteration counts are correct and cheap.

**Open work**: route Pneuma's `Schedule`/`ScheduleBatch` to `WaylithJobRuntime.ScheduleFor<TJob>`
directly via struct adapters, which removes the per-batch closure entirely. Measure first — the
allocation figure above is derived from field counts, not observed.

## Shims Pneuma now owns

All under `Runtime/Shared/`, bound to their original simple names by `GlobalUsings.cs` (linked into
every project from `Directory.Build.props`), so call sites are unchanged.

| Shim | Why |
|---|---|
| `Mathematics/PneumaMath.cs` (`math`) | The compat layer's `math` is partial: no `select` at all, no `log`/`log10`/`ceil`/`isfinite`, no `lengthsq(float2)`, and none of the `long`/`double` overloads of `min`/`max`/`abs`/`clamp`. The `long` ones matter most — every mole count is fixed-point `long`, and `math.max(0L, x)` would otherwise bind to the `float` overload and round a 64-bit count through 24 bits of mantissa |
| `Mathematics/UInt4.cs` (`uint4`) | Compat layer has int4/float4/bool4/half4 but no uint4 |
| `Native/FixedString32Bytes.cs` | Absent from the compat layer; needed unmanaged for `JobLogEvent` in a NativeQueue |
| `Native/ParallelWriter.cs` | `NativeList<T>` has **no `ParallelWriter`** (only `NativeQueue` does), and `NativeListUnsafeUtility` exposes only the data pointer. Appends atomically through a mirrored copy of the internal `NativeListHeader` |
| `Native/NativeListCompat.cs` | `AsDeferredJobArray` and `NativeArray.Sort(comparer)` |
| `Scheduling/JobParallelForBatch.cs` | `IJobParallelForBatch` + `ScheduleBatch`; neither the compat layer nor vanilla has it |
| `Scheduling/JobHandleCompat.cs` | 3- and 4-argument `CombineDependencies` |
| `Compiler/BurstCompat.cs` | The compat layer's `BurstCompileAttribute` carries only `CompileSynchronously`; 57 Pneuma jobs set `OptimizeFor` |

Two of these reach into compat-layer internals by mirroring struct layouts
(`NativeListHeaderLayout`, `NativeArrayHeaderLayout`). `NativeListAccess.AssertLayout()` runs once
from the `AtmosphereManager` constructor and round-trips a real list and array through both mirrors,
so a compat-layer change fails loudly at startup instead of corrupting the heap from a worker thread.

`ScheduleBatch` preserves the batch-size contract **by construction**: each batch index derives its
own `start`, so `count <= MaxBatch` is guaranteed rather than trusted. That matters because all
three batch jobs `stackalloc` sized by their own `MaxBatch` and index it with `i - startIndex`.

## Test suite status

`Tests/PneumaTests.dotnet.csproj` runs the 58 NUnit tests outside the Unity Editor for the first
time (`dotnet test`). It sets `PneumaCopyUnityCompat=true` to get `UnityStubs`/`Waylith` copied next
to the test assembly; the library projects deliberately do not copy them, since the game already has
them loaded.

**Current: 46 of 58 pass, whole suite runs end to end.** It was previously not runnable at all.

### Fixture defects fixed (all pre-existing, independent of the port)

1. **Missing required config fields.** Fixtures never set the nine `CellTop*`/`CellBottom*`/
   `CellRadiative*` roof-and-floor fields added to `SimulationConfig` after they were written, and
   `AtmosphereGridBuilder` dereferences them unconditionally — so every affected test threw
   `NullReferenceException` before ticking once. Now zero-filled, the correct neutral value for
   fixtures that model a sealed roof and floor.

2. **Interior faces mis-typed as roofs.** `TestSimulationHelper` and `FlowIntegrityTests` declared
   `RegionFaceLink.FaceType = 1`. `RecomputeDirtyFaceMetrics` only recomputes faces of type 1 (roof)
   or 2 (floor), re-deriving permeability and conductance from the per-cell `CellTop*`/`CellBottom*`
   arrays and **discarding** the `TotalPermeability`/`TotalConductance` the fixture set. With those
   per-cell arrays zero, every such face came out perfectly sealed and no gas ever moved — which is
   what the "no gas moved" failures were. Roof and floor faces couple a region to the sentinel
   (`FaceScanner` gives each simulated cell one of each, straight to the sentinel), so a face joining
   two interior regions is a wall: `FaceType = 0`. `ConvectiveMixingTests` and `StructuralHeatTests`
   already used 0, which is why they largely passed.

3. **`InteriorFaceMassTests` read out of bounds.** `GiveRegionsDifferentFaceCounts` wrote
   `RegionFaceCounts[RegionB] = 4` directly onto a built grid holding one face, while
   `RegionFaceIndices` is sized from the real face count (`faceCount * 2`). Jobs walking region B's
   face list then read past the allocation. Burst with safety off tolerated the over-read; managed
   execution hard-crashed the test host, taking the rest of the run with it.

   Replaced with real faces: `TestSimulationHelper.CreateTwoRegionSim` takes
   `extraSealedFacesOnRegion1`, adding that many genuine sentinel-facing faces with zero
   permeability, conductance and radiative conductance. The builder then produces consistent
   offsets, counts and indices, the face-count asymmetry the test targets is reproduced, and nothing
   moves mass or heat. That fixture now passes 4/4.

### Test defects fixed (second pass)

Five more were genuinely faulty tests, not simulation faults:

| Test | Defect |
|---|---|
| `Radiation_LeavesFromShellTemperature_NotGas` | Called `DoSolidThermalFlux` without the Phase 1 preamble. `SyncAndPrecomputeRegions` is what sets `RegionStates.IsActive` (from region volume), and the *apply* half of every thermal pass iterates `ActiveIndices` — so the list held only the sentinel and no region was ever written. Its flux assertion passed while its temperature assertion failed, which is the signature of this bug |
| `Radiation_WithoutShell_FallsBackToGas` | Same preamble gap, plus it built the sim at `tempK: 400f`, which puts the **sentinel** at 400 K too. Radiating against a sink at your own temperature is correctly zero. Now sets the sentinel to 2.7 K, as its sibling test already did |
| `Film_AtOneAtmosphere_MatchesItsConductance` | Same preamble gap: `DoStructuralThermalPasses` computed for nobody, so the film flux read 0 |
| `SealedRoom_CoolsWithoutLosingMoles` | Setup ordering. `PressurizeRegion` derives pressure at the temperature in force when it runs (the 2.7 K build temperature), and the test then warmed the room to 293 K without recomputing — so `pressureBefore` was a stale 36 kPa while the first tick resynced it to ~3900 kPa. The "pressure falls" assertion saw a 100x rise |
| `PumpWork_LevelOrDownhill_GeneratesNoHeat` | Passed `maxPumpPressure: 0f`, and `CalculatePumpWorkJ` returns 0 outright when that is <= 0 (how "no pump on this face" is expressed). The two zero-work assertions passed for the wrong reason and the uphill one was unsatisfiable |

`TestSimulationHelper.PrimeRegionActivity(manager)` now encapsulates the Phase 1 preamble for any test
driving a single sub-step rather than `Tick`.

**Current: 58 of 58 pass.**

### One real simulation bug found and fixed

**A hard-vacuum region could never be refilled.** `SyncRegionTotalMoles` guarded its derived-physics
writes with:

```csharp
// Derived-physics outputs only need updating when the region is active.
if (!isDirty && priorActiveTicks == 0) continue;
```

The premise is wrong, because an inactive region's derived physics is still **read from outside it**:
`RegionInvVolConst` and `RegionTFactor` feed `PrecomputeFacePhysics` and the destination-headroom
limit in `ComputeRegionGasDiffusion` for every face touching that region, whichever side is active.

A region that is empty *and* thermally static is never dirty — its pressure is 0 and stays 0, its
temperature does not move — so it kept the zeros it was allocated with forever. A zero
`InvVolConst` makes `denom` zero in the headroom calculation, which reads as "this region can absorb
nothing", and the flux is clamped to zero. Measured before the fix, against a 101.325 kPa sentinel
across an open face for 600 ticks:

| Region seeded with | Before | After |
|---|---|---|
| 0 µmol | never gains a micromole | fills to ambient |
| 1 000 µmol | never gains a micromole | fills to ambient |
| 1 000 000 µmol | fills normally | fills normally |

Fix: the skip now also runs when the derived outputs have never been written
(`volume > 0.001f && RegionInvVolConst[simIdx] <= 0f`). That keeps the optimisation for genuinely
settled regions, is self-healing, and closes the same cold-start hole for `RegionSpeedOfSound`,
`RegionTFactor` and `MixtureMolarCp`. Gameplay significance: a fully decompressed room could not
recover.

Still open, noted while there: an empty region reports `SpeedOfSound = 0`, because gamma is
`tCp/tCv = 0/0` with no gas. That halves `avgSpeedOfSound` on vacuum-facing faces, which only makes
the velocity clamp more conservative, so it is not urgent.

### `Heat_DoesNotCrossClosedDoor` was NOT a simulation bug — correction

An earlier revision of this document claimed gas transport was insensitive to face permeability. The
rate insensitivity is real (cumulative flow 24.7 / 25.7 / 32.5 mol across a 200x permeability range,
because an open face is throttled to the destination-equilibration budget while a door is throttled
by permeability, and over 60 s both simply track pressure equilibrium) — but it is **not** what was
closing the temperature gap, and openness gating works correctly.

The 6.13 K the "closed door" leaked is almost entirely adiabatic flow work.
`ThermalMath.CalculateFlowWorkJoules` applies expansion cooling to the side losing net moles and
compression heating to the side gaining them. Seeding both rooms with equal MOLES at different
temperatures leaves a 6.92 kPa pressure gradient, and equalising it moves ~25 mol: that gives
-2.92 K on the hot side and +2.70 K on the cold side, 5.62 K of the gap, plus ~0.66 K of inflow
mixing — 6.3 K predicted against 6.13 K observed. It happens through any face that is not perfectly
sealed, however small its permeability, and it is correct physics for a rigid control volume.

Seeding from pressure equilibrium instead isolates the convective path the test actually guards:

| Face | Heat moved, equal moles | Heat moved, equal pressure |
|---|---|---|
| open (permeability 3.0) | 10.68 K | 7.23 K |
| door (permeability 0.015) | 6.13 K | 0.08 K |
| ratio | 1.7x | **91x** |

So the test was measuring bulk flow work and calling it convection. It now seeds via
`SeedAirAtTemperature`, which scales moles by `StartTempK / tempK` to hold `n*T` — and hence
pressure — constant, and asserts the door moves less than a quarter of the open face's heat. That is
the 4x the original assertion intended, and it passes with a 91x margin.

Its original form was separately malformed: it compared *remaining* gaps (`doorGap > openGap * 4`),
which demands 37 K from a 20 K spread and is unsatisfiable for any `openGap` above 5 K. It now
compares heat moved.

### Second real simulation bug found and fixed

**A species with a condensed phase but no Antoine coefficients could never be transported.**
`GasRegistry` built `CondensableGasIndices` from `AntoineA[i] != 0f`. That list is used only by
`CopyPhaseSnapshots` (which liquid/solid rows to snapshot) and `ApplyConservativeRegionFlux` (which
rows to apply deltas to) — both **transport**, not phase change. The phase-transition jobs do not use
it: they iterate every gas and guard internally on `AntoineA`, so a narrow list saved them nothing.

Antoine data is the wrong test. A row gets filled by a phase transition only if the species has
Antoine coefficients, but it can equally be filled by **direct injection** — which is how a nutrient
tank dispenses KCl. Potassium chloride melts at 1043 K, so it is solid at station temperature, and
the shipped `PotassiumChloride` def carries melting and boiling points, a `SolidColor` and a
`FreezeFilth`, but no Antoine coefficients — as do 26 of the 29 shipped gases. Keyed on `AntoineA` it
was classified non-condensable, so its solid row was never snapshotted, and
`AccumulateRegionDiffusionFlux` — which reads `PreviousSolidUMoles` to decide what to entrain —
always saw zero. The entrainment code whose own comment describes this exact case ("a nutrient tank
dispensing KCl ... could never deliver it to the pipe network at all") could never fire.

Fix: a species is included when it can transition (`AntoineA != 0`) **or** has a condensed phase that
something could inject (`MeltingPoint_K > 0`). In practice that is every shipped gas; the index list
is kept rather than replaced with a plain `GasCount` loop so a species defined with no phase points
still costs nothing. `TankToPipeTransportTests` now passes 4/4, including its mass-conservation
assertion and the sealed-valve test that checks solids do *not* move through a closed valve.

### `SupersaturatedVaporInSealedTank` had self-contradicting assertions

It asserted both `tempK > 350` and `pressure > initialPressure * 1.1`. Those cannot both hold: 28% of
the gas moles leave the gas phase, so `P = nRT/V` only regains its starting value if T rises by more
than 35000/25104, i.e. above **409 K** — while the test itself only asked for 350 K.

Measured end state is self-consistent and correct: of 10,000 mol H2O seeded as vapour, 9,895 condense
and 104 remain (mass exact), N2 is untouched at 25,000 mol, T rises 293.15 -> 354.3 K, and 12,122 kPa
is exactly what 25,104 mol at 354.3 K predicts. The 104 mol left is ~50 kPa against pSat(354 K) ~=
48 kPa — the vapour has collapsed to saturation, which is the real signature of the phase change.

The pressure assertion is replaced by two that are true and sharper: vapour collapses to under 2% of
the seeded charge, and total pressure still tracks `nRT/V` on the gas that remains (which is what
catches a mole-accounting error in the phase change).

### The calibration gate now gates what it claims

`Heat_EqualizesBetweenRooms_WithinTargetTime` called itself "the calibration gate for
EddyExchangeVelocityMS" but did not gate it. It seeded two rooms 20 K apart at equal MOLES and
asserted the gap had halved after 120 s — and most of that progress is the one-shot
pressure-equalisation flow work, not the eddy term, so it passed across a wide range of eddy
velocities and never noticed a 1.8x drift in the real tail rate.

Rewritten, it now:

- seeds from **pressure equilibrium** via `SeedAirAtTemperature`, so adiabatic flow work cannot
  supply the equalisation;
- measures the **e-folding time** of the gap as a ratio across a 200 s window, rather than checking
  one gap at one moment, so the result does not depend on where sampling starts;
- keeps the stall and cross-over guards;
- asserts tau against the documented target of 119 s (= `V / (2*v*A*openness)` for this geometry)
  with a 0.6x-1.6x band — wide enough that ordinary retuning does not break it, tight enough that a
  1.8x drift does;
- and names the measured tau in its failure text.

It currently **fails**, reporting `tau = 211 s against a documented target of 119 s`. That is the
point: it converts a misleading pass into an actionable number.

The decay is a clean exponential and tau is a stable property of the configuration, not an artifact
of either setup: 211 s measured here from a 4 K spread at equal pressure, against 212 s measured
independently from a 5 K perturbation at equal moles, with per-50 s ratios of 0.787, 0.790, 0.792
over a 10x range of gap sizes. That constancy also shows the buoyancy term is not what drives the
decay in this range — `vBuoy` grows with dT, so a buoyancy-dominated decay would visibly slow as the
gap closed — so the window genuinely gates the eddy floor.

### Third real simulation bug found and fixed: dormancy never engaged

`ApplyConservativeRegionFlux` re-armed a region's full hysteresis on **any** nonzero delta:

```csharp
touched[j] |= (byte)(hasDelta ? 1 : 0);
...
if (touched[j] != 0) ActiveTicks[startIndex + j] = HysteresisTicks;
```

So dormancy required the net mass change to be exactly zero in integer micromoles. From an arbitrary
starting state that essentially never happens: the temperature gap decays exponentially and pressure
chases it through `P = nRT/V`, so a settled pair of rooms trickles a micromole back and forth
indefinitely and both ends stay permanently awake. Measured: both regions still at
`ActiveTicks == 10` after 600 s of settling from a 5 K perturbation, with the gap down to 0.25 K.

That made dormancy require reaching the 0.01 K thermal deadband — which from a 5 K start takes
~1300 s at the current rate — rather than being a judgement about whether anything is still
meaningfully moving. The optimisation was therefore inert for any region pair that had ever been
perturbed.

Fix: wake on a delta large enough to matter, `WakeMassFraction` (1e-5) of the region's own gas
inventory.

- **Relative, not absolute.** Regions span orders of magnitude in volume. A flat micromole figure
  that is negligible in a 250 m^3 tank is a 0.024 kPa-per-tick swing in a 0.1 m^3 pipe segment, which
  would let pipes sleep while still moving. Since `dP/P = dn/n` at fixed volume and temperature, a
  relative mole threshold *is* a relative pressure threshold, so one number is correct at every
  scale. 1e-5 is `PressureDirtyThreshold` (0.001 kPa) as a fraction of atmospheric — the same
  convention `SyncAndPrecomputeRegions` already uses for its pressure-change test.
- **It gates only the wake decision.** Every delta is still applied in full. The gas path is
  mass-neutral only as a sum over species, so discarding small per-species deltas would invent a net
  mass flux — the hazard `ThermalMath.ThermalDeadbandK`'s comment warns about for exactly this
  reason.
- An empty region gets a zero threshold, so gas arriving in a vacuum still wakes it.

`Regions_ReachAndHoldSleep_AfterSettling` now passes at the **current** eddy velocity, without any
retune. All conservation fixtures stay green, including
`Diffusion_SourceRegionAsleep_ConservesTotalMass`, which is the test specifically about mass crossing
an active/asleep boundary.

### The eddy velocity has been corrected: 58/58

`EddyExchangeVelocityMS` was 0.014 m/s and did not deliver the target its own summary documents. Its
formula `tau = V / (2*v*A*openness)` gives 119 s for the calibration geometry (25 m^3 rooms, 7.5 m^2
open face), but the measured thermal e-folding time was **211 s** — 1.8x slow.

Corrected to **0.025 m/s**, which is `0.014 * (211/119) = 0.0248` by the constant's own scaling rule
("tau scales inversely and linearly with it"), rounded. Measured tau at 0.025 is **130 s** against
the 119 s target, comfortably inside the gate's 0.6x-1.6x band. The response is close to linear but
not exactly so, which is why the gate asserts a band rather than a point.

That closes the last three failures together, since all three were the same calibration:

| Test | Before | After |
|---|---|---|
| `Heat_EqualizesBetweenRooms_WithinTargetTime` | tau 211 s | tau 130 s |
| `Deadband_DoesNotMaskARealGradient` | 0.0716 vs < 0.05 | passes |
| `Heat_ClosesTheFinalGap_RatherThanStallingAsymptotically` | 0.2056 vs < 0.2 | passes |

**The suite is 58/58, verified twice (deterministic).** This is a real behaviour change — heat now
spreads between rooms about 1.8x faster — but it is a correction toward the documented design rather
than a new behaviour, and the rewritten gate will now catch the constant drifting again.

Composition mixing is unaffected in practice: it is already dominated by molecular diffusion and the
`gradEquilLimit` clamp, and equalises well inside a 50 s window at either value. At 0.025 the eddy
term sits at roughly 1.2% of that clamp (scaled linearly from the ~0.7% the comment recorded at
0.014), so it still converges geometrically with no risk of gradient reversal — and the `Mixing_*`
conservation and no-overshoot tests confirm it.

Because the old Unity assemblies are gone from the machine carrying the 1.7 install, none of this can
be A/B'd against a pre-port baseline here.

## Build

`dotnet build Pneuma.dotnet.sln` — no Unity Editor, no Burst AOT step, no `Krafs.Rimworld.Ref`.
`RimWorldDir` in `Directory.Build.props` points at the game install and is overridable with
`-p:RimWorldDir=<path with trailing slash>`; `UnityCompat.targets` errors out early if
`UnityStubs.dll` is not found there.

Each project gets its own `obj/` and `bin/` subdirectory. Pneuma used to be four csprojs in one
directory sharing a single `obj/`, so `project.assets.json` clobbered between them — latent while
their `PackageReference` sets were identical, and immediately broken by adding a project with
different packages. The three library projects have since been collapsed into one (see below), but
the explicit paths stay so that dropping another csproj in beside it cannot resurrect the problem.

### Deploying to Kalyphos

`DeployToKalyphos.targets` copies the built assembly into Kalyphos's mod `Assemblies` folder after
every Pneuma build. Kalyphos already `ProjectReference`s Pneuma, so building *Kalyphos* has always
produced a current `SolarWeb.Pneuma.dll`; this adds the other direction, so building Pneuma alone no
longer leaves a stale copy for the game to load.

The destination mirrors `Kalyphos.csproj`'s own rule, so a given configuration puts both assemblies in
the same place:

| Configuration | Destination |
|---|---|
| `Debug` | `$(RimWorldDir)Mods/Kalyphos/1.7/Assemblies/` — straight into the game |
| `Release` | `Kalyphos/Mod/1.7/Assemblies/` — the repo's mod staging tree |

Only the assembly and its symbols are copied, never `deps.json`: RimWorld treats every DLL in that
folder as a mod assembly, and a mod has no use for a dependency manifest. `KalyphosModVersion` (1.7)
has to track `Kalyphos.csproj`'s `RimWorldVersion`; it is duplicated rather than read out of that
project because Pneuma is a submodule that has to build with no Kalyphos present — hence the
`Exists(Kalyphos.csproj)` guard, which makes a standalone Pneuma checkout skip the copy silently
instead of inventing a `../Kalyphos/` tree.

Opt out with `-p:PneumaDeployToKalyphos=false`, or redirect with `-p:KalyphosAssembliesDir=<path>`.
The test project sets that flag off through `AdditionalProperties` on its `ProjectReference` (a plain
property would not reach the referenced project's build) so a test run does not deploy as a side
effect — and so `dotnet test` cannot fail on a file lock just because RimWorld happens to be open.

## Kalyphos

The mod side came across far more cheaply than planned: **two compile errors in the whole project**,
both `math.log10`.

Everything the plan flagged as risky turned out to need no change at all:

| Flagged risk | Actual |
|---|---|
| `Texture2D.LoadRawTextureData<T>` may be gone from the new renderer | present: `void LoadRawTextureData<T>(NativeArray<T>)`, alongside the `byte[]` and `(nint, int)` overloads. All three overlays compile and run unchanged. |
| `IPathGridCustomizer.GetOffsetGrid()` signature may have changed | unchanged — still `NativeArray<ushort>`, and vanilla's own `UsedRectPathGridCustomizer` still allocates one with `Allocator.Persistent`. Both nav files keep `using Unity.Collections;`. |
| The ~14 `Unity.*` usings need rewriting | none of them do. `using Unity.Mathematics;` / `using Unity.Collections;` / `using UnityEngine;` all resolve against `UnityStubs.dll` directly. |

`math.log10` is the one real gap: UnityStubs' `math` is a subset of Unity.Mathematics', and the flow
VFX uses `log10` to scale mote speed. Fixed with a `Source/GlobalUsings.cs` carrying the same
`global using math = SolarWeb.Pneuma.Mathematics.math;` alias Pneuma already uses — global usings are
per-assembly, so Pneuma's copy does not cover Kalyphos. No second partial math shim.

Deleted: `Source/BurstAssemblyLoader.cs` (a self-contained `[StaticConstructorOnStartup]` type with
no callers) and `Mod/1.6/Burst/` with its Windows and Linux native payloads.

### The mod is now 1.7-only

`net10.0` assemblies cannot load on 1.6 under any circumstances, so `Mod/1.6/` is renamed to
`Mod/1.7/` and `supportedVersions` is just `1.7`. There is no dual-version story available here.

### Project file

- `net48` -> `net10.0`; `Krafs.Rimworld.Ref`, `Lib.Harmony.Ref` and `System.Reflection.Emit` dropped.
- The dead `RimWorldWin64_Data\Managed` hint paths are replaced by `$(RimWorldDir)` references to
  `Assembly-CSharp.dll`, `UnityStubs.dll` and `Waylith.dll`, all `Private=False` — the game has
  already loaded them and shipping a second copy risks binding a stale one after an update.
- Harmony is referenced from the Workshop mod's own **1.7** build
  (`$(HarmonyDir)`, Harmony 3.0.1.0, which lists 1.7 in `supportedVersions`) rather than from
  `Lib.Harmony.Ref`, which only ships .NET Framework reference assemblies.
- The three Pneuma `HintPath` references became `ProjectReference`s. Both halves now have to
  retarget together, so a prebuilt DLL in `Mod/Assemblies` would bind against the wrong framework and
  fail at load rather than at build. The stale net472 Pneuma DLLs sitting in that folder were
  deleted — the project reference supplies them now.
- `GenerateDependencyFile=false`, `ProduceReferenceAssembly=false`: a mod is a bare directory of
  managed DLLs with no `deps.json`, so none of that machinery has anything to contribute.
- The post-build `xcopy` is now Debug-only. Release builds into `Mod/$(RimWorldVersion)/Assemblies`,
  which already *is* the mod tree, and the old unconditional copy would have been `Mod -> Mod` —
  which xcopy refuses. It also excludes `\Assemblies\` so a previous Release build's output can
  never be copied over the DLLs the current build just produced.

Verified: clean Debug and Release builds, 0 errors (23 pre-existing nullable warnings). All four
deployed assemblies report `System.Runtime 10.0.0.0` and reference `UnityStubs` directly — the
compiler bakes in the redirect target, so no runtime redirect is even needed for our own code.

### Harmony patch targets all survive 1.7

Kalyphos has **no transpilers and no reverse patches**, which removes the most fragile category
outright. The `typeof`/`nameof` targets are compile-checked and resolved. The 14 string-named private
targets, which Harmony only resolves at runtime, were each checked against the decompiled 1.7 source
and all 14 still exist on the expected declaring type:

`RoomTempTracker` (`WallEqualizationTempChangePerInterval`, `ThinRoof…`, `NoRoof…`, `Deep…`),
`GlobalControls.TemperatureString`, `SteadyEnvironmentEffects.DoCellSteadyEffects`,
`Building_Vent.ReceiveCompSignal`, `FertilityGrid.CalculateFertilityAt`,
`FireBurstUtility.ThrowFuelTick`, `TemperatureVacuumSaveLoad.TempFloatToShort` / `TempShortToFloat`,
`VacuumComponent.ExchangeRoomVacuum` / `RoomVacuumVisible`, `Fire.TickInterval`.

### Native collections now enforce blittability

1.7 throws `NotSupportedException: Native collections only support blittable value types` from
`NativeCollectionStorage.EnsureSupportedElementType<T>`, whose rule is exactly
`RuntimeHelpers.IsReferenceOrContainsReferences<T>()`. Note what that does and does not catch: `bool`
and `char` are fine; anything holding a managed reference is not.

`StorageGlobinCriteria` held `string Name` and `string MetalSymbol` and was allocated as
`NativeArray<StorageGlobinCriteria>`, so registering a metabolism threw. **This was never legal** -
old Unity only checked it when collections checks were compiled in, so release builds silently stored
object references in unmanaged memory. The 1.7 exception is the bug finally being reported, not a
regression. (`MetalSymbol.ToString()` at its one call site is a leftover from when the field was a
`FixedString`, which is the tell.)

The fix was not to shrink the strings into `FixedString32Bytes`: the type is deserialized straight out
of XML (`GlobinLevels` in `Human.xml`), so it has to keep real `string`s, and the serializer reads
`spec.Name`. The array simply never needed to be native - **no job touches it**, and every numeric
field jobs do need is already flattened into dedicated native arrays alongside it. So `GlobinSpecs`
became a plain managed array, which also removes an `Allocator.Persistent` allocation and its disposal.

A sweep of every native-collection element type across Pneuma, Kalyphos and Stratum (checking each
type's fields against the same reference rule, from assembly metadata rather than source) found this
was the **only** offender. Worth re-running after adding any type to a native collection:

```
# for each T in Native*<T>, confirm T's fields are all value types
```

### Finding the APIs the new engine never exercises

`UnityStubs.dll` is a real implementation, but it is only as good as the parts RimWorld itself uses.
The first runtime failure on 1.7 was `AtmosphereAmbientVFX.FinalizeInit` null-reffing on
`vfxRoot.transform.Find("Ambient").GetComponent<ParticleSystem>()` - `Transform.Find` returned null.
Vanilla 1.7 calls `Transform.Find` in **zero** places, so nothing else had ever exercised it.

That generalises into a cheap predictor. Both the mods and `Assembly-CSharp.dll` reference members out
of `UnityStubs` by metadata `MemberReference`; set-differencing the two lists gives every Unity API we
use that vanilla never touches - i.e. the untested surface. Run against the pre-fix build it flags
`UnityEngine.Transform::Find` while showing vanilla using `SetParent` and ten other `Transform`
members, which is exactly the failure.

Across Kalyphos, Stratum (1.7) and Pneuma that list is **54 members**, and **31 of them are
`ParticleSystem`** - so the atmosphere VFX is by far the most exposed subsystem and should be the first
suspect for any further graphical misbehaviour. The rest worth knowing about:

| API | Used by | Why it matters |
|---|---|---|
| `AssetBundle::LoadAllAssets`, `Sprite::get_rect`/`get_texture` | Stratum roof atlas | the asset-bundle risk already flagged in Stratum's own doc |
| `Mesh::set_colors` | Stratum lighting overlay | vertex-colour write into vanilla's mesh |
| `JobHandle::CombineDependencies`, `IJobParallelForDeferExtensions::Schedule`, `NativeArrayUnsafeUtility::GetUnsafeReadOnlyPtr` | Pneuma scheduling | vanilla uses jobs but not these members, and this is the hot simulation path |
| `Mathf::Log10`/`LerpAngle`, `ColorUtility`, `Vector3::get_down`, `float2`/`float3` operators | misc | trivial, low risk, listed for completeness |

A caution learned the hard way here: `UnityStubs.Internal.StubWarner` exists and ~233 members call it,
but "calls StubWarner" means "contains at least one unsupported path", **not** "is a no-op". It flags
`ParticleSystem.UpdateParticles`, which is in fact a full simulation (`MinMaxCurve.Evaluate`,
`Parallel.For`, a registered `ParticleSystemDriver` tick). Reading that census as a stub list led to a
wrong conclusion that the particle VFX could not work at all.

### Blocker: Stratum is still a 1.6 / net48 mod

Kalyphos declares `SolarWeb.Stratum` as a hard `modDependency` and holds typed references to
`RoofIntegrityGrid` and `BuildableRoofExtension`. The shipped `SolarWeb.Stratum.dll` is built
`net48` against `mscorlib 4.0.0.0`, `Assembly-CSharp 1.6.9438.37837`, `UnityEngine.CoreModule` and
`0Harmony 2.4.2.0`, and its `About.xml` lists only `1.6`.

So **Kalyphos cannot be loaded on 1.7 yet** — RimWorld will not offer a 1.6-only dependency, and
Kalyphos compiles against that assembly. Stratum needs the same retarget before a save can be
loaded and the tick profiled. Nothing in Kalyphos is waiting on it; this is purely Stratum-side work
and has not been started.

## Collapsing the three projects into one

Pneuma shipped as three assemblies - `SolarWeb.Pneuma.Shared`, `.Jobs` and `.Simulation` - with a
Unity `asmdef` per folder mirroring the same split. That existed for Burst: AOT needed the job
structs in their own compilation unit to emit native code for. With Burst gone the split bought
nothing. The three always shipped together, were always version-locked, and the boundary only
surfaced as friction.

Now one project, `Pneuma.dotnet.csproj` -> `SolarWeb.Pneuma.dll`, compiling `Runtime/**/*.cs`.

**No source changes.** Namespaces are independent of assembly names, so `SolarWeb.Pneuma.Jobs.Diffusion`
and the rest stay exactly as they were; the folder layering `Runtime/Shared` -> `Runtime/Jobs` ->
`Runtime/Simulation` is still real and still worth keeping, it just no longer needs an assembly
boundary to enforce it. The merge was checked to be safe first: no `InternalsVisibleTo`, no runtime
reflection over assembly names, and only two `internal` declarations in 193 files - merging only ever
widens access, so nothing could break.

The one place the old boundary had leaked into the design is `ComputeRegionGasDiffusion.SentinelCellVolume`,
a field that exists so a job would not have to name `AtmosphereGrid` in the Simulation assembly. The
field stays (passing it in is still the right shape for a job struct) but its comment no longer
claims an assembly boundary that is gone.

Also deleted, all of it dead with Burst and the Unity Editor:

- `Editor/` entirely - `CopyBuiltSimulation.cs` was a `[PostProcessBuild]` hook that copied the three
  named assemblies plus the Burst native folder into the mod, and `PneumaSettings.cs` was the
  `ScriptableObject` holding its `BurstFolder` path.
- The four `.asmdef` files (three runtime, one test) and their `.meta` siblings.

Consumers updated: Kalyphos and the test project each went from three `ProjectReference`s to one, and
both `Pneuma.dotnet.sln` and `DeadOrbit.sln` were rebuilt around the single project. `Pneuma.dotnet.sln`
now also carries the test project, which it never did.

The stale `SolarWeb.Pneuma.{Shared,Jobs,Simulation}.dll` files were deleted from both
`Kalyphos/Mod/1.7/Assemblies/` and the deployed game folder. This matters more than it looks: RimWorld
loads *every* DLL in a mod's `Assemblies/`, so leaving the old trio beside the new unified assembly
would have loaded every type twice.

Verified: clean Debug and Release builds, 58 of 58 tests, and the deployed folder is exactly
`Kalyphos.dll` + `SolarWeb.Pneuma.dll` with Kalyphos referencing `SolarWeb.Pneuma 0.0.0.0` and nothing
else of ours.

### Still Unity-shaped

The Unity *project wrapper* is untouched and still on the list: `Assets/`, `Library/`, `Packages/`,
`ProjectSettings/`, `Temp/`, `UserSettings/`, `Samples~/`, `package.json` and roughly 390 remaining
`.meta` files. Nothing builds from it any more, and with the asmdefs gone `package.json` no longer
describes a usable Unity package. Deleting it is a separate, larger decision.
