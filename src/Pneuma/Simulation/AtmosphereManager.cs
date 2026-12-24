using SolarWeb.Pneuma.Simulation.Data;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.GasExchange;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Metabolism;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Logging;
using System;
using System.Collections.Generic;
using Unity.Jobs;
using Unity.Collections;

namespace SolarWeb.Pneuma.Simulation
{
	public class AtmosphereManager : IDisposable
	{
		public readonly ExchangerBuffer ExchangerBuffer = new();
		public AtmosphereGrid State;
		public MetabolismState Metabolism = null!;
		public readonly AtomicRegistry AtomicRegistry = new();
		public readonly GasRegistry GasRegistry = new();
		public AtmosphereJobLogger Logger { get; private set; }
		public bool IsLoggingSessionActive => Logger.IsSessionActive;
		public int SimulationTick { get; private set; }

		/// <summary>
		/// Number of Tick calls so far: simulation ticks, whatever <c>elapsedTicks</c> each one covered.
		/// <see cref="SimulationTick"/> advances by elapsedTicks (game ticks), so a lifetime stated in
		/// simulation ticks must be counted here.
		/// </summary>
		public int SimulationStep { get; private set; }
		public int LoggingRemainingTicks { get; private set; }
		private int ticksSinceBiologicalDangerUpdate = 0;

		public Unity.Mathematics.float2 WindVelocity;
		public NativeList<int> DirtyFaceIndices;

		/// <summary>
		/// Starts a logging session that will automatically stop after duration ticks.
		/// </summary>
		public void StartLoggingSession(int targetIdx, string targetName, int duration, int sampleInterval, params JobLogId[] jobs)
		{
			Logger.StartLogging(targetIdx, targetName, sampleInterval, jobs);
			LoggingRemainingTicks = duration;
		}

		/// <summary>
		/// When true, every simulation step completes its job immediately before the next is scheduled.
		/// Useful for per-job performance profiling and required for TickCrashTracer to name the
		/// crashing job. Heavy; hosts should turn it off for production (Kalyphos ties it to its
		/// crash logging setting).
		/// </summary>
		public static bool SequentialMode = true;

		/// <summary>
		/// Below this many face x gas pairs a tick runs sequentially even when <see cref="SequentialMode"/>
		/// is off. Small grids finish faster on the calling thread than the scheduler takes to wake
		/// workers. PneumaBench --modes, median tick: 16 regions x 10 gases (280 pairs) 0.18 ms parallel
		/// against 0.04 ms sequential; 256 x 29 (14k pairs) 0.62 against 0.49; 1024 x 29 (58k pairs)
		/// parallel ahead, 1.33 against 1.78. The jobs are the same; only how they are dispatched changes. Set to 0 to always honour SequentialMode as given.
		/// </summary>
		public static int ParallelMinFaceGasWork = 16384;

		/// <summary>The mode this tick actually runs in: SequentialMode, or forced on for small grids.</summary>
		private static bool runSequential = true;

		/// <summary>
		/// When true, the transport mass ledger checks every tick that the diffusion pipeline conserves
		/// gas. Costs two full region sums and a mid-tick sync point, so hosts should leave it off
		/// outside leak debugging (Kalyphos ties it to a mod setting).
		/// </summary>
		public static bool TransportMassLedgerEnabled = false;

		/// <summary>
		/// EXPERIMENTAL, off by default: static faces between two quiescent regions get zero gas flux
		/// instead of a computed one. See ComputeRegionGasDiffusion.SkipQuiescentFaces and
		/// QuiescentFaceSkipTests, which gate whether this is safe to turn on. Per manager so an A/B
		/// comparison can run both settings side by side.
		/// </summary>
		public bool SkipQuiescentFaces;

		// Specialized Simulators
		public AtmosphereMaintenance Maintenance { get; private set; } = null!;
		public RegionPhysics RegionPhysics { get; private set; } = null!;
		public RegionDiffusion RegionDiffusion { get; private set; } = null!;
		public DynamicDiffusion DynamicDiffusion { get; private set; } = null!;
		public RegionReactions RegionReactions { get; private set; } = null!;
		public RegionBreach RegionBreach { get; private set; } = null!;
		public RegionOverpressure Overpressure { get; private set; } = null!;
		public RegionGraphMutator RegionGraphMutator { get; private set; } = null!;
		public OutdoorGasSimulator OutdoorGas { get; private set; } = null!;
		public DangerScanner DangerScanner { get; private set; } = null!;
		public RespiratorySimulator RespiratorySimulator { get; private set; } = null!;
		public PlasmaSimulator PlasmaSimulator { get; private set; } = null!;
		public MetabolismLifecycle MetabolismLifecycle { get; private set; } = null!;
		public ExchangerSimulator ExchangerSimulator { get; private set; } = null!;
		public SimplifiedMetabolismSimulator SimplifiedMetabolism { get; private set; } = null!;
		public PlantAtmosphereSimulator PlantSimulator { get; private set; } = null!;
		public AtmosphereStateExporter StateExporter { get; private set; } = null!;
		public SolarWeb.Pneuma.Simulation.Environment.WindMapManager WindMap { get; private set; } = null!;
		public SolarWeb.Pneuma.Simulation.Environment.FanJetFieldManager FanJetField { get; private set; } = null!;
		public SolarWeb.Pneuma.Simulation.UI.AtmosphereVisualsHandler Visuals { get; private set; } = null!;

		public AtmosphereManager(AtmosphereGrid state)
		{
			// ParallelWriter<T> reaches into NativeList's internal header to append atomically, because
			// RimWorld's Unity compatibility layer ships no NativeList.ParallelWriter. Verify that
			// mirrored layout once, here, so a compat-layer change fails loudly at startup instead of
			// corrupting the heap from a worker thread.
			Native.NativeListAccess.AssertLayout();

			State = state;
			Logger = new AtmosphereJobLogger();
			DirtyFaceIndices = new Unity.Collections.NativeList<int>(64, Unity.Collections.Allocator.Persistent);
			InitializeSimulators();
			Visuals = new SolarWeb.Pneuma.Simulation.UI.AtmosphereVisualsHandler(this);
		}

		private void InitializeSimulators()
		{
			Maintenance = new AtmosphereMaintenance(this);
			RegionPhysics = new RegionPhysics(this);
			RegionDiffusion = new RegionDiffusion(this);
			DynamicDiffusion = new DynamicDiffusion(this);
			RegionReactions = new RegionReactions(this);
			RegionBreach = new RegionBreach(this);
			Overpressure = new RegionOverpressure(this);
			RegionGraphMutator = new RegionGraphMutator(this);
			OutdoorGas = new OutdoorGasSimulator(this);
			DangerScanner = new DangerScanner(this);
			RespiratorySimulator = new RespiratorySimulator(this);
			PlasmaSimulator = new PlasmaSimulator(this);
			MetabolismLifecycle = new MetabolismLifecycle(this);
			ExchangerSimulator = new ExchangerSimulator(this);
			SimplifiedMetabolism = new SimplifiedMetabolismSimulator(this);
			PlantSimulator = new PlantAtmosphereSimulator(this);
			StateExporter = new AtmosphereStateExporter(this);
			WindMap = new SolarWeb.Pneuma.Simulation.Environment.WindMapManager(this);
			WindMap.Initialize();
			FanJetField = new SolarWeb.Pneuma.Simulation.Environment.FanJetFieldManager(this);
			FanJetField.Initialize();
		}

		public void Initialize(List<AtomDefinition> atoms, List<GasDefinition> gases)
		{
			AtomicRegistry.Initialize(atoms);
			var stoichiometry = new GasStoichiometry();
			stoichiometry.Initialize(gases.Count, AtomicRegistry.TotalAtomCount);
			GasRegistry.Initialize(gases, AtomicRegistry, stoichiometry);
			Metabolism = new(ExchangerBuffer, GasRegistry, AtomicRegistry);
			Metabolism.InitializeDangerBuffers(State.RegionStride, State.Stride);
		}

		/// <summary>
		/// DEBUG-only invariant check: every dynamic-face per-face row list must share one length
		/// (see <see cref="Grid.DynamicFaceBuffer.HealRowLengths"/>). Any mismatch means a per-face
		/// list is not being maintained in lockstep — a native out-of-bounds read waiting to happen.
		/// Compiled out of release builds, which trust the source-level lockstep in RegionGraphMutator.
		/// </summary>
		[System.Diagnostics.Conditional("DEBUG")]
		private void DebugValidateDynamicFaceLockstep()
		{
			int orphans = State.DynamicFaces.HealRowLengths(out int minLen, out int maxLen);
			if (orphans > 0)
				Logging.PneumaLog.Error(
					$"[Pneuma] DynamicFaces row lists were desynced (min={minLen}, max={maxLen}); trimmed {orphans} " +
					$"orphaned face(s). A per-face row list is not being maintained in lockstep with RegionA — " +
					$"a dynamic-face job would have read out of bounds. SimTick={SimulationTick}.");
		}

		/// <summary>
		/// Running total of gas micromoles held by real regions, captured before the transport
		/// pipeline runs. Only meaningful inside a tick, and only when <see cref="TransportMassLedgerEnabled"/>.
		/// </summary>
		private long debugTransportMolesBefore;

		/// <summary>
		/// Sums gas micromoles across every real region. The sentinel is excluded deliberately: it
		/// is an open boundary re-pinned to ambient every tick by <see cref="SyncSentinelPhysics"/>,
		/// so its slot is a boundary condition, not inventory.
		/// </summary>
		private long DebugSumRealRegionMoles()
		{
			var uMoles = State.RegionGasComposition.uMoles;
			int stride = State.RegionStride;
			int sentinel = State.SentinelRegionIndex;

			long total = 0;
			for (int g = 0; g < State.GasCount; g++)
			{
				int row = g * stride;
				for (int r = 0; r < sentinel; r++) total += uMoles[row + r];
			}
			return total;
		}

		private long[] cumulativeOutdoorEmissionUMol = Array.Empty<long>();

		/// <summary>Books outdoor traffic that crossed no face: plume chemistry, breathing, direct releases.</summary>
		internal void AddOutdoorEmission(int gas, long uMol)
		{
			if (cumulativeOutdoorEmissionUMol.Length != State.GasCount)
				Array.Resize(ref cumulativeOutdoorEmissionUMol, State.GasCount);
			cumulativeOutdoorEmissionUMol[gas] += uMol;
		}

		/// <summary>
		/// Net gas this map has released to the outdoors since the last <see cref="DrainOutdoorFlux"/>,
		/// per gas id (µmol; positive = gas left the map, negative = gas drawn in). Sums diffusion across
		/// the sentinel boundary and exchanger traffic (vents, intakes, generators) on outdoor cells.
		/// The sentinel itself is an unbounded reservoir, so this is the only record of that traffic.
		/// Gas counts as released when it leaves the map, whether or not a plume then holds it.
		/// </summary>
		public IReadOnlyList<long> CumulativeOutdoorEmissionUMol => cumulativeOutdoorEmissionUMol;

		/// <summary>Copies the cumulative outdoor emission into <paramref name="dest"/> and zeroes it.</summary>
		public void DrainOutdoorFlux(long[] dest)
		{
			int n = Math.Min(dest.Length, cumulativeOutdoorEmissionUMol.Length);
			for (int g = 0; g < n; g++)
			{
				dest[g] = cumulativeOutdoorEmissionUMol[g];
				cumulativeOutdoorEmissionUMol[g] = 0;
			}
			for (int g = n; g < dest.Length; g++) dest[g] = 0;
		}

		/// <summary>
		/// Main-thread fold of this tick's outdoor traffic into <see cref="CumulativeOutdoorEmissionUMol"/>.
		/// Runs after the final job combine, so the boundary flux (reset at the start of the next tick)
		/// and exchanger results (cleared at the start of the next exchange pass) are complete and each
		/// is counted exactly once.
		/// </summary>
		private void AccumulateOutdoorFlux()
		{
			if (State == null) return;
			int gasCount = State.GasCount;
			if (cumulativeOutdoorEmissionUMol.Length != gasCount)
				Array.Resize(ref cumulativeOutdoorEmissionUMol, gasCount);

			// Diffusion: BoundaryFluxUMoles is positive when gas enters the map from outdoors.
			var boundary = State.RegionGasComposition.BoundaryFluxUMoles;
			if (boundary.IsCreated)
				for (int g = 0; g < gasCount && g < boundary.Length; g++)
					cumulativeOutdoorEmissionUMol[g] -= boundary[g];

			// Exchangers on outdoor cells: ActualFluxResultsUMol is positive when the exchanger exhales.
			var buf = ExchangerBuffer;
			if (buf == null || buf.Count == 0 || !buf.BatchRegionIndices.IsCreated) return;
			int sentinel = State.SentinelRegionIndex;
			for (int b = 0; b < buf.BatchRegionIndices.Length; b++)
			{
				if (buf.BatchRegionIndices[b] != sentinel) continue;
				int start = buf.BatchStartIndices[b];
				int end = start + buf.BatchCounts[b];
				for (int ex = start; ex < end; ex++)
				{
					int gas = buf.GasIds[ex];
					if (gas >= 0 && gas < gasCount)
						cumulativeOutdoorEmissionUMol[gas] += buf.ActualFluxResultsUMol[ex];
				}
			}
		}

		/// <summary>
		/// Zeroes the per-tick boundary flux accumulator. Always runs: the gas readout and tests read
		/// <c>BoundaryFluxUMoles</c> as this tick's value whether or not the ledger is enabled.
		/// </summary>
		private static unsafe void ClearLiveRegionRows(
			Unity.Collections.NativeArray<long> buffer,
			int gasCount,
			int stride,
			int liveEnd,
			int sentinel)
		{
			if (!buffer.IsCreated) return;
			long* ptr = (long*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(buffer);
			long liveBytes = (long)liveEnd * sizeof(long);
			bool hasSentinel = sentinel >= 0 && sentinel < stride;
			for (int g = 0; g < gasCount; g++)
			{
				long* row = ptr + (g * stride);
				if (liveBytes > 0)
					Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemClear(row, liveBytes);
				if (hasSentinel)
					row[sentinel] = 0L;
			}
		}

		private void ResetBoundaryFlux()
		{
			var boundary = State.RegionGasComposition.BoundaryFluxUMoles;
			if (boundary.IsCreated)
				for (int g = 0; g < boundary.Length; g++) boundary[g] = 0;
		}

		/// <summary>
		/// Opt-in check (<see cref="TransportMassLedgerEnabled"/>) of the invariant that replaced the
		/// per-tick clear pass: ApplyConservativeRegionFlux zeroes every pending delta it consumes, so
		/// all three pending buffers must be zero before accumulation starts. A nonzero slot means some
		/// writer booked a delta on a region outside the applied range (at or above LiveRegionEnd) —
		/// it is logged and cleared so it cannot be applied late.
		/// </summary>
		private void DebugValidatePendingDeltasClear()
		{
			if (!TransportMassLedgerEnabled) return;

			int stale = CountAndClearNonZero(State.RegionGasComposition.PendinguMolesDelta)
			          + CountAndClearNonZero(State.LiquidComposition.PendinguMolesDelta)
			          + CountAndClearNonZero(State.SolidComposition.PendinguMolesDelta);

			if (stale > 0)
			{
				Logging.PneumaLog.Error(
					$"[Pneuma] {stale} pending flux delta slot(s) were nonzero before accumulation. A delta " +
					$"was booked on a region outside the ApplyConservativeRegionFlux range " +
					$"(LiveRegionEnd={State.LiveRegionEnd}). SimTick={SimulationTick}.");
			}
		}

		private static int CountAndClearNonZero(NativeArray<long> buffer)
		{
			if (!buffer.IsCreated) return 0;
			int count = 0;
			for (int i = 0; i < buffer.Length; i++)
			{
				if (buffer[i] == 0) continue;
				buffer[i] = 0;
				count++;
			}
			return count;
		}

		/// <summary>
		/// Opens the transport mass-conservation window. Pairs with
		/// <see cref="DebugEndTransportMassLedger"/>.
		/// </summary>
		private void DebugBeginTransportMassLedger()
		{
			if (!TransportMassLedgerEnabled) return;
			debugTransportMolesBefore = DebugSumRealRegionMoles();
		}

		/// <summary>
		/// Opt-in invariant (<see cref="TransportMassLedgerEnabled"/>): across the transport pipeline (diffusion → sum → accumulate →
		/// apply) the only legitimate change to total gas is what crossed an open boundary. No
		/// chemistry runs in that window — combustion, phase transitions and metabolism all come
		/// later in the tick — so the balance closes exactly and needs no reaction model.
		///
		/// Exact equality is deliberate. The deltas are integer micromoles accumulated by integer
		/// addition, so any tolerance would just be somewhere for a leak to hide. A per-species
		/// asymmetry at a sentinel face — the failure mode that silently drained rooms once already
		/// — shows up here the tick it happens.
		/// </summary>
		/// <param name="transportDone">
		/// Handle for the last transport job. Completed here rather than at the call site so the
		/// sync point disappears along with the rest of this method when the ledger is disabled.
		/// </param>
		private void DebugEndTransportMassLedger(JobHandle transportDone)
		{
			if (!TransportMassLedgerEnabled) return;
			transportDone.Complete();

			var boundary = State.RegionGasComposition.BoundaryFluxUMoles;
			if (!boundary.IsCreated) return;

			long crossed = 0;
			for (int g = 0; g < boundary.Length; g++) crossed += boundary[g];

			long after = DebugSumRealRegionMoles();
			long expected = debugTransportMolesBefore + crossed;

			if (after != expected)
			{
				Logging.PneumaLog.Error(
					$"[Pneuma] Transport mass ledger did not balance. " +
					$"before={debugTransportMolesBefore} crossedBoundary={crossed} " +
					$"expected={expected} actual={after} drift={after - expected} uMol. " +
					$"Gas was created or destroyed by the transport pipeline outside the open " +
					$"boundary — check for a per-species condition in ComputeRegionGasDiffusion's " +
					$"per-gas loop, where any per-gas branch breaks the " +
					$"sum_g(fracA-fracB)=0 cancellation that makes counterflow mass-neutral. " +
					$"SimTick={SimulationTick}.");
			}
		}

		/// <summary>
		/// Writes ambient-environment values into the sentinel region slot so compute jobs
		/// can read it like any other region — no per-job branching for sentinel endpoints.
		/// Must be called on the main thread before scheduling diffusion jobs each tick.
		/// </summary>
		private void SyncSentinelPhysics()
		{
			var st = State;
			int sent = st.SentinelRegionIndex;
			var amb = st.AmbientEnvironment;

			// Under a liquid body this is the pressure at ceiling height, not at the surface.
			st.RegionGasComposition.PressureKpa[sent] = amb.SentinelGasPressureKpa;
			st.RegionPhysicsBuffer.TemperatureK[sent] = amb.TemperatureK;
			long ambTotal = amb.TotalUMolesInOneCell;
			st.RegionGasComposition.TotalUMoles[sent] = ambTotal;

			// Derived physics (SpeedOfSound, TFactor, InvVolConst) is deliberately NOT written here.
			// SyncAndPrecomputeRegions always syncs the sentinel (as its own batch after the live
			// region range) and force-marks it dirty, so it recomputes all three from the values above
			// before the only consumer (PrecomputeFacePhysics) runs. Writing them here was dead, and
			// worse, silently disagreed: TFactor was set to T/P (~27000 in vacuum) where the job
			// computes the dimensionless (T/T_ambient)^0.75, which for the sentinel is exactly 1.0
			// because it sits at ambient by definition; InvVolConst used 1/(nMol*R) where the job
			// uses R/volume. Re-adding any of them would reintroduce a latent ordering trap.

			for (int g = 0; g < st.GasCount; g++)
			{
				long ambUMol = amb.uMolesInOneCell.IsCreated ? amb.uMolesInOneCell[g] : 0L;
				st.RegionGasComposition.uMoles[st.GetRegionUMoleIndex(g, sent)] = ambUMol;
				st.RegionPhysicsBuffer.MolarFractions[g * st.RegionStride + sent] =
					ambTotal > 0 ? (float)ambUMol / ambTotal : 0f;
			}
		}

		public void Tick(float timeStep, int elapsedTicks = 1)
		{
			runSequential = SequentialMode || State.RegionFaceBuffer.TotalFaceCount * State.GasCount < ParallelMinFaceGasWork;
			Scheduling.JobScheduling.SequentialMode = runSequential;
			long totalStart = Logging.TickProfiler.Begin();
			try
			{
			long stageStart = Logging.TickProfiler.Begin();
			if (DirtyFaceIndices.Length > 0)
			{
				// A topology rebuild assigns a new grid to State, but this list persists on the manager,
				// so indices queued against the old grid can point past the new one's face arrays.
				// RecomputeDirtyFaceMetrics is Burst-compiled without bounds checking, where that is a
				// silent memory stomp rather than an exception — drop anything out of range first. An
				// in-range index that now names a different face is harmless: the recompute is idempotent.
				int faceStride = State.RegionFaceBuffer.FaceStride;
				int kept = 0;
				for (int i = 0; i < DirtyFaceIndices.Length; i++)
				{
					int f = DirtyFaceIndices[i];
					if (f >= 0 && f < faceStride) DirtyFaceIndices[kept++] = f;
				}
				if (kept < DirtyFaceIndices.Length)
					DirtyFaceIndices.Resize(kept, Unity.Collections.NativeArrayOptions.UninitializedMemory);
			}

			if (DirtyFaceIndices.Length > 0)
			{
				Logging.TickCrashTracer.Mark(SimulationTick, "RecomputeDirtyFaceMetrics");
				new Jobs.Diffusion.RecomputeDirtyFaceMetrics
				{
					DirtyFaceIndices = DirtyFaceIndices.AsArray(),
					CellThermalConductivity = State.TopologyBuffer.CellThermalConductivity,
					CellGasPermeability = State.TopologyBuffer.CellGasPermeability,
					CellMaxPressureDeltaKpa = State.TopologyBuffer.CellMaxPressureDeltaKpa,
					CellMinColDia = State.TopologyBuffer.CellMinColDia,
					CellMaxColDia = State.TopologyBuffer.CellMaxColDia,
					CellPumpRate = State.TopologyBuffer.CellPumpRate,
					CellPumpPowerW = State.TopologyBuffer.CellPumpPowerW,
					CellPumpMaxHeadKpa = State.TopologyBuffer.CellPumpMaxHeadKpa,
					FaceMaxPumpPowerW = State.RegionFaceBuffer.FaceMaxPumpPowerW,
					FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,
					CellFlowDirX = State.TopologyBuffer.CellFlowDirX,
					CellFlowDirZ = State.TopologyBuffer.CellFlowDirZ,
					CellFlags = State.TopologyBuffer.CellFlags,
					CellRadiativeConductivity = State.TopologyBuffer.CellRadiativeConductivity,

					CellTopPermeability = State.TopologyBuffer.CellTopPermeability,
					CellTopConductivity = State.TopologyBuffer.CellTopConductivity,
					CellBottomPermeability = State.TopologyBuffer.CellBottomPermeability,
					CellBottomConductivity = State.TopologyBuffer.CellBottomConductivity,
					CellTopRadiativeConductivity = State.TopologyBuffer.CellTopRadiativeConductivity,
					CellBottomRadiativeConductivity = State.TopologyBuffer.CellBottomRadiativeConductivity,
					CellTopMaxPressureDeltaKpa = State.TopologyBuffer.CellTopMaxPressureDeltaKpa,
					CellBottomMaxPressureDeltaKpa = State.TopologyBuffer.CellBottomMaxPressureDeltaKpa,

					WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
					SimToWorldIndex = State.GridLookups.SimToWorldIndex,
					FaceLinkOffsets = State.TopologyBuffer.FaceLinkOffsets,
					FaceLinkCounts = State.TopologyBuffer.FaceLinkCounts,
					FaceLinkWorldStart = State.TopologyBuffer.FaceLinkWorldStart,
					FaceLinkDirection = State.TopologyBuffer.FaceLinkDirection,

					FaceType = State.RegionFaceBuffer.FaceType,
					RegionFaceToCellOffsets = State.RegionFaceBuffer.RegionFaceToCellOffsets,
					RegionFaceToCellCounts = State.RegionFaceBuffer.RegionFaceToCellCounts,
					RegionFaceToCellSimA = State.RegionFaceBuffer.RegionFaceToCellSimA,

					MapWidth = State.MapWidth,
					MapHeight = State.MapHeight,
					SentinelRegionIndex = State.SentinelRegionIndex,
					DynamicRegionPoolStart = State.DynamicRegionPoolStart,
					FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
					FaceThermalConductivity = State.RegionFaceBuffer.FaceThermalConductivity,
					FaceRadiativeConductivity = State.RegionFaceBuffer.FaceRadiativeConductivity,
					FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
					FaceMaxPressureDeltaKpa = State.RegionFaceBuffer.FaceMaxPressureDeltaKpa,
					MinCollisionDiameter = State.RegionFaceBuffer.MinCollisionDiameter,
					MaxCollisionDiameter = State.RegionFaceBuffer.MaxCollisionDiameter,
					FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
					FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection
				}.ScheduleOrRun(DirtyFaceIndices.Length, 8, default).Complete();
				DirtyFaceIndices.Clear();
			}
			Logging.TickProfiler.End(Logging.TickStage.RecomputeDirtyFaceMetrics, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			SimulationTick += elapsedTicks;
			SimulationStep++;
			if (LoggingRemainingTicks > 0)
			{
				LoggingRemainingTicks -= elapsedTicks;
				if (LoggingRemainingTicks <= 0)
				{
					LoggingRemainingTicks = 0;
					Logger.EndSession();
				}
			}

			// Zero out only live region slots (+ sentinel) per gas row instead of clearing the full
			// RegionStride (~1.46 MB) every tick.
			ClearLiveRegionRows(State.RegionGasComposition.RegionNetFlux, State.GasCount, State.RegionStride, State.LiveRegionEnd, State.SentinelRegionIndex);
			ClearLiveRegionRows(State.RegionGasComposition.PlantNetFlux, State.GasCount, State.RegionStride, State.LiveRegionEnd, State.SentinelRegionIndex);

			// Populate sentinel physics slot so diffusion jobs can treat it as a boundary condition.
			SyncSentinelPhysics();

			// Plumes captured from a replaced grid or a save go back before anything reads this one.
			OutdoorGas.RestorePending();

			// Main-thread: materialise any pending cell splits before jobs begin.
			// Must run before any jobs that read WorldToRegionIndex or DynFace lists.
			RegionGraphMutator.ProcessQueue();

			// Main-thread: apply heat staged by external callers now that WorldToRegionIndex
			// reflects this tick's splits, so injections land on the cell's final region.
			DrainPendingHeat();
			ApplyHeatSources(elapsedTicks);
			ApplyHeatSourceAdvection();

			// DEBUG-only safety net: validate (and repair) the dynamic-face row-list lockstep before
			// any job consumes the lists. Release builds trust that every per-face list is appended /
			// sized in lockstep at the source (see RegionGraphMutator); the check is compiled out.
			DebugValidateDynamicFaceLockstep();
			Logging.TickProfiler.End(Logging.TickStage.PreJobSetup, stageStart);

			JobHandle handle = default;

			// Per-job crash breadcrumb. In SequentialMode each Complete_X below runs its job
			// synchronously, so recording the name immediately BEFORE the schedule/complete pair
			// means the last name on disk is whatever job hard-crashed. See TickCrashTracer.
			void Trace(string job) => Logging.TickCrashTracer.Mark(SimulationTick, job);

			// Update wind exposure map if needed (skip in vacuum where there is no outdoor wind).
			stageStart = Logging.TickProfiler.Begin();
			if (State.AmbientEnvironment.TotalPressureKpa >= 0.01f)
			{
				Trace("WindExposure");
				handle = WindMap.UpdateWindExposure(handle);
				handle = Complete_WindExposure(handle);
			}
			Logging.TickProfiler.End(Logging.TickStage.WindExposure, stageStart);

			// === Phase 1: Region Physics Sync ===
			stageStart = Logging.TickProfiler.Begin();
			Trace("RegionSync");
			handle = RegionPhysics.DoSync(handle);
			handle = Complete_RegionSync(handle);
			Logging.TickProfiler.End(Logging.TickStage.RegionSync, stageStart);

			// Fan jet field reads fresh PressureKpa from RegionSync (for vacuum attenuation) and
			// populates FaceFanVelocityNormal / FaceFanSpeed / MeanAirSpeedMS before face precompute.
			stageStart = Logging.TickProfiler.Begin();
			Trace("FanJetField");
			handle = FanJetField.UpdateFanField(handle);
			handle = CompleteIfNeeded(handle);
			Logging.TickProfiler.End(Logging.TickStage.FanJetField, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("GatherActiveRegions");
			handle = RegionPhysics.DoGatherActiveRegions(handle);
			handle = Complete_GatherActiveRegions(handle);
			Logging.TickProfiler.End(Logging.TickStage.GatherActiveRegions, stageStart);

			// Precompute static and dynamic faces. In sequential mode these run one after the other;
			// in parallel mode they overlap (both depend on handle, which is not yet completed).
			// The limiters in both precompute passes read the open-face counts, so refresh them first.
			// Pump flows depend on the pressures they create; resolve them once, implicitly, so every
			// kernel below moves the same, non-overshooting amount.
			stageStart = Logging.TickProfiler.Begin();
			Trace("ResolvePumpRates");
			handle = RegionPhysics.DoResolvePumpRates(timeStep, handle);
			handle = CompleteIfNeeded(handle);
			Logging.TickProfiler.End(Logging.TickStage.ResolvePumpRates, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("CountOpenFaces");
			handle = RegionPhysics.DoCountOpenFaces(handle);
			handle = CompleteIfNeeded(handle);
			Logging.TickProfiler.End(Logging.TickStage.CountOpenFaces, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("PrecomputeStaticFaces");
			var staticFaceHandle = RegionPhysics.DoPrecomputeFacePhysics(timeStep, handle);
			staticFaceHandle = Complete_PrecomputeStaticFaces(staticFaceHandle);
			Logging.TickProfiler.End(Logging.TickStage.PrecomputeStaticFaces, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("PrecomputeDynamicFaces");
			var dynamicFaceHandle = RegionPhysics.DoPrecomputeDynamicFacePhysics(timeStep, handle);
			dynamicFaceHandle = Complete_PrecomputeDynamicFaces(dynamicFaceHandle);
			Logging.TickProfiler.End(Logging.TickStage.PrecomputeDynamicFaces, stageStart);

			// === Phase 2: Parallel Simulation Pipelines ===

			// Branch A: Danger Scanning
			ticksSinceBiologicalDangerUpdate++;
			bool updateBiological = ticksSinceBiologicalDangerUpdate >= 4 || Metabolism.DangerBuffersDirty;
			if (updateBiological)
			{
				ticksSinceBiologicalDangerUpdate = 0;
				Metabolism.DangerBuffersDirty = false;
			}

			stageStart = Logging.TickProfiler.Begin();
			Trace("DangerScan");
			var dangerHandle = DangerScanner.DoComputeDanger(handle, updateBiological);
			dangerHandle = Complete_DangerScan(dangerHandle);
			Logging.TickProfiler.End(Logging.TickStage.DangerScan, stageStart);

			// Branch B: Region + Dynamic Diffusion (after both precompute jobs)
			var precomputeDone = JobHandle.CombineDependencies(staticFaceHandle, dynamicFaceHandle);

			// Boundary flux is a per-tick value read by the gas readout, so it resets every tick.
			ResetBoundaryFlux();

			// Opens the transport mass-conservation window; closed after the conservative flux
			// pipeline below. No-op unless TransportMassLedgerEnabled.
			DebugBeginTransportMassLedger();

			stageStart = Logging.TickProfiler.Begin();
			Trace("RegionGasDiffusion");
			var regionGasHandle = RegionDiffusion.DoGasDiffusion(timeStep, precomputeDone);
			regionGasHandle = Complete_RegionGasDiffusion(regionGasHandle);
			Logging.TickProfiler.End(Logging.TickStage.RegionGasDiffusion, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DynamicGasDiffusion");
			var dynamicGasHandle = DynamicDiffusion.DoGasDiffusion(timeStep, precomputeDone);
			dynamicGasHandle = Complete_DynamicGasDiffusion(dynamicGasHandle);
			Logging.TickProfiler.End(Logging.TickStage.DynamicGasDiffusion, stageStart);

			// Sum total flux for liquid entrainment
			stageStart = Logging.TickProfiler.Begin();
			Trace("SumRegionFlux");
			var sumRegionHandle = RegionDiffusion.DoSumTotalFlux(regionGasHandle);
			sumRegionHandle = Complete_SumRegionFlux(sumRegionHandle);
			Logging.TickProfiler.End(Logging.TickStage.SumRegionFlux, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("SumDynamicFlux");
			var sumDynamicHandle = DynamicDiffusion.DoSumTotalFlux(dynamicGasHandle);
			sumDynamicHandle = Complete_SumDynamicFlux(sumDynamicHandle);
			Logging.TickProfiler.End(Logging.TickStage.SumDynamicFlux, stageStart);

			// --- CONSERVATIVE GAS FLUX PIPELINE ---
			// 1. No clear pass: ApplyConservativeRegionFlux zeroes each pending delta as it consumes
			//    it, so the buffers are already clean here. Verified when the mass ledger is enabled.
			DebugValidatePendingDeltasClear();
			var clearHandle = JobHandle.CombineDependencies(sumRegionHandle, sumDynamicHandle);

			// 2. Accumulate static faces
			stageStart = Logging.TickProfiler.Begin();
			Trace("AccumulateStaticFlux");
			var accumulateStaticHandle = RegionDiffusion.DoAccumulateFlux(timeStep, clearHandle);
			accumulateStaticHandle = Complete_ApplyRegionGasFlux(accumulateStaticHandle);
			Logging.TickProfiler.End(Logging.TickStage.AccumulateStaticFlux, stageStart);

			// 3. Accumulate dynamic faces
			stageStart = Logging.TickProfiler.Begin();
			Trace("AccumulateDynamicFlux");
			var accumulateDynamicHandle = DynamicDiffusion.DoAccumulateFlux(timeStep, accumulateStaticHandle);
			accumulateDynamicHandle = Complete_ApplyDynamicGasFlux(accumulateDynamicHandle);
			Logging.TickProfiler.End(Logging.TickStage.AccumulateDynamicFlux, stageStart);

			// 4. Apply all accumulated deltas to regions
			stageStart = Logging.TickProfiler.Begin();
			Trace("ApplyConservativeFlux");
			var finalApplyHandle = RegionDiffusion.DoApplyConservativeFlux(accumulateDynamicHandle);
			finalApplyHandle = Complete_ApplyDynamicGasFlux(finalApplyHandle);
			Logging.TickProfiler.End(Logging.TickStage.ApplyConservativeFlux, stageStart);

			// Closes the transport window. Everything after this point (combustion, phase change,
			// metabolism) legitimately changes mole counts, so the invariant must end here.
			// No-op (and no sync point) unless TransportMassLedgerEnabled.
			DebugEndTransportMassLedger(finalApplyHandle);

			// Conductive thermal flux — dynamic must run after static (same TemperatureK array).
			stageStart = Logging.TickProfiler.Begin();
			Trace("RegionConductiveThermal");
			var regionThermalHandle = RegionDiffusion.DoThermalFlux(timeStep, finalApplyHandle);
			regionThermalHandle = Complete_RegionConductiveThermal(regionThermalHandle);
			Logging.TickProfiler.End(Logging.TickStage.RegionConductiveThermal, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DynamicConductiveThermal");
			var dynamicThermalHandle = DynamicDiffusion.DoThermalFlux(timeStep, regionThermalHandle);
			dynamicThermalHandle = Complete_DynamicConductiveThermal(dynamicThermalHandle);
			Logging.TickProfiler.End(Logging.TickStage.DynamicConductiveThermal, stageStart);

			// Advective thermal: applied only to the receiving region using the pre-tick
			// PreviousTemperatureK snapshot (set by SyncRegionTotalMoles in Phase 1).
			// Static advective first; dynamic advective second because it can write to static slots.
			var conductionDone = JobHandle.CombineDependencies(regionThermalHandle, dynamicThermalHandle);
			stageStart = Logging.TickProfiler.Begin();
			Trace("RegionAdvectiveThermal");
			var regionAdvectiveHandle = RegionDiffusion.DoAdvectiveThermal(timeStep, conductionDone);
			regionAdvectiveHandle = Complete_RegionAdvectiveThermal(regionAdvectiveHandle);
			Logging.TickProfiler.End(Logging.TickStage.RegionAdvectiveThermal, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DynamicAdvectiveThermal");
			var dynamicAdvectiveHandle = DynamicDiffusion.DoAdvectiveThermal(timeStep, regionAdvectiveHandle);
			dynamicAdvectiveHandle = Complete_DynamicAdvectiveThermal(dynamicAdvectiveHandle);
			Logging.TickProfiler.End(Logging.TickStage.DynamicAdvectiveThermal, stageStart);

			// Solid conduction and radiation through structure — dynamic after static, same array rule.
			stageStart = Logging.TickProfiler.Begin();
			Trace("RegionSolidThermal");
			var regionSolidHandle = RegionDiffusion.DoSolidThermalFlux(timeStep, dynamicAdvectiveHandle);
			regionSolidHandle = Complete_RegionSolidThermal(regionSolidHandle);
			Logging.TickProfiler.End(Logging.TickStage.RegionSolidThermal, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DynamicSolidThermal");
			var dynamicSolidHandle = DynamicDiffusion.DoSolidThermalFlux(timeStep, regionSolidHandle);
			dynamicSolidHandle = Complete_DynamicSolidThermal(dynamicSolidHandle);
			Logging.TickProfiler.End(Logging.TickStage.DynamicSolidThermal, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("StructuralThermalPasses");
			var thermalDone = RegionDiffusion.DoStructuralThermalPasses(timeStep, dynamicSolidHandle);
			thermalDone = Complete_StructureAndMassThermal(thermalDone);
			Logging.TickProfiler.End(Logging.TickStage.StructuralThermalPasses, stageStart);

			// Reactions depend on fully updated region state
			stageStart = Logging.TickProfiler.Begin();
			Trace("Combustion");
			var regionHandle = RegionReactions.DoProcessCombustion(timeStep, thermalDone);
			regionHandle = Complete_Combustion(regionHandle);
			Logging.TickProfiler.End(Logging.TickStage.Combustion, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("PhaseTransitions");
			regionHandle = RegionReactions.DoPhaseTransitions(timeStep, regionHandle);
			regionHandle = Complete_PhaseTransitions(regionHandle);
			Logging.TickProfiler.End(Logging.TickStage.PhaseTransitions, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("SolidPhaseTransitions");
			regionHandle = RegionReactions.DoSolidPhaseTransitions(timeStep, regionHandle);
			regionHandle = Complete_SolidPhaseTransitions(regionHandle);
			Logging.TickProfiler.End(Logging.TickStage.SolidPhaseTransitions, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DetectIgnition");
			regionHandle = RegionReactions.DoDetectIgnition(regionHandle);
			regionHandle = Complete_DetectIgnition(regionHandle);
			Logging.TickProfiler.End(Logging.TickStage.DetectIgnition, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DetectOverpressure");
			regionHandle = Overpressure.DoDetectOverpressure(regionHandle);
			regionHandle = Complete_DetectOverpressure(regionHandle);
			Logging.TickProfiler.End(Logging.TickStage.DetectOverpressure, stageStart);

			// Detect expanding pressure fronts, then equilibrated dynamic regions
			stageStart = Logging.TickProfiler.Begin();
			Trace("DetectBloom");
			var bloomHandle = DynamicDiffusion.DoDetectBloom(thermalDone);
			bloomHandle = Complete_DetectBloom(bloomHandle);
			Logging.TickProfiler.End(Logging.TickStage.DetectBloom, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("DetectEquilibrium");
			var equilibriumHandle = DynamicDiffusion.DoDetectEquilibrium(bloomHandle);
			equilibriumHandle = Complete_DetectEquilibrium(equilibriumHandle);
			Logging.TickProfiler.End(Logging.TickStage.DetectEquilibrium, stageStart);

			// Combine all simulation branches before final systems
			var combinedHandle = JobHandles.Combine(regionHandle, dangerHandle, equilibriumHandle);

			// === Phase 3: Final Systems ===
			// Simplified metabolism and plants run first so they stage gas exchange requests
			// before the exchanger processes them this tick.
			stageStart = Logging.TickProfiler.Begin();
			Trace("SimplifiedMetabolism");
			var simplifiedHandle = SimplifiedMetabolism.DoUpdate(timeStep, combinedHandle);
			simplifiedHandle = Complete_SimplifiedMetabolism(simplifiedHandle);
			Logging.TickProfiler.End(Logging.TickStage.SimplifiedMetabolism, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("PlantSimulator");
			var plantHandle = PlantSimulator.DoUpdate(timeStep, combinedHandle);
			plantHandle = Complete_PlantSimulator(plantHandle);
			Logging.TickProfiler.End(Logging.TickStage.PlantSimulator, stageStart);
			var preExchangerHandle = JobHandle.CombineDependencies(simplifiedHandle, plantHandle);

			stageStart = Logging.TickProfiler.Begin();
			Trace("GasExchanges");
			var simplifiedExchangerHandle = ExchangerSimulator.DoGasExchanges(timeStep, preExchangerHandle);
			simplifiedExchangerHandle = Complete_GasExchanges(simplifiedExchangerHandle);
			Logging.TickProfiler.End(Logging.TickStage.GasExchanges, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("RoomTemperatureDeltas");
			var roomTempDeltaHandle = Maintenance.DoCalculateRoomTemperatureDeltas(simplifiedExchangerHandle);
			roomTempDeltaHandle = Complete_RoomTemperatureDeltas(roomTempDeltaHandle);
			Logging.TickProfiler.End(Logging.TickStage.RoomTemperatureDeltas, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("AggregateRoomData");
			var roomAggregateHandle = Maintenance.DoAggregateRoomData(roomTempDeltaHandle);
			roomAggregateHandle = Complete_AggregateRoomData(roomAggregateHandle);
			Logging.TickProfiler.End(Logging.TickStage.AggregateRoomData, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("Visuals");
			var visualsHandle = Visuals.ScheduleVisualsJobs(roomAggregateHandle);
			visualsHandle = Complete_Visuals(visualsHandle);
			Logging.TickProfiler.End(Logging.TickStage.VisualsSchedule, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Trace("Breathe");
			var metabolismHandle = RespiratorySimulator.DoBreathe(timeStep, simplifiedExchangerHandle);
			metabolismHandle = Complete_Breathe(metabolismHandle);
			Logging.TickProfiler.End(Logging.TickStage.Breathe, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("MetabolismPrecompute");
			metabolismHandle = RespiratorySimulator.DoPrecompute(metabolismHandle);
			metabolismHandle = Complete_MetabolismPrecompute(metabolismHandle);
			Logging.TickProfiler.End(Logging.TickStage.MetabolismPrecompute, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("PlasmaDiffusion");
			metabolismHandle = PlasmaSimulator.DoPlasmaDiffusion(timeStep, metabolismHandle);
			metabolismHandle = Complete_PlasmaDiffusion(metabolismHandle);
			Logging.TickProfiler.End(Logging.TickStage.PlasmaDiffusion, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("MetabolicReactions");
			metabolismHandle = PlasmaSimulator.DoMetabolicReactions(timeStep, metabolismHandle);
			metabolismHandle = Complete_MetabolicReactions(metabolismHandle);
			Logging.TickProfiler.End(Logging.TickStage.MetabolicReactions, stageStart);
			stageStart = Logging.TickProfiler.Begin();
			Trace("PlasmaFiltration");
			metabolismHandle = PlasmaSimulator.DoPlasmaFiltration(timeStep, metabolismHandle);
			metabolismHandle = Complete_PlasmaFiltration(metabolismHandle);
			Logging.TickProfiler.End(Logging.TickStage.PlasmaFiltration, stageStart);

			// Final synchronization — explicitly combine all branches so that every job
			// (including deferred ActiveIndices consumers) is guaranteed complete before
			// the next frame's main-thread ActiveIndices.Clear() runs.
			stageStart = Logging.TickProfiler.Begin();
			Trace("FinalCombine");
			var allSimHandles = JobHandle.CombineDependencies(thermalDone, equilibriumHandle);
			allSimHandles = JobHandles.Combine(allSimHandles, dangerHandle, visualsHandle);
			var combinedFinalHandle = JobHandles.Combine(metabolismHandle, roomAggregateHandle, allSimHandles);
			combinedFinalHandle.Complete();
			Logging.TickProfiler.End(Logging.TickStage.FinalCombine, stageStart);

			AccumulateOutdoorFlux();

			// Main-thread: gas that left the map this step joins the plumes outside, and the plumes move.
			// Reads this step's face fluxes, so it runs before AbsorbEquilibrated drops any faces.
			stageStart = Logging.TickProfiler.Begin();
			Trace("OutdoorGas");
			OutdoorGas.Step(timeStep);
			Logging.TickProfiler.End(Logging.TickStage.OutdoorGas, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			Visuals.FinalizeVisuals();
			Logging.TickProfiler.End(Logging.TickStage.VisualsFinalize, stageStart);

			// Main-thread: merge equilibrated dynamic regions back into their parents.
			stageStart = Logging.TickProfiler.Begin();
			Trace("AbsorbEquilibrated");
			RegionGraphMutator.AbsorbEquilibrated();
			Logging.TickProfiler.End(Logging.TickStage.AbsorbEquilibrated, stageStart);

			stageStart = Logging.TickProfiler.Begin();
			RespiratorySimulator.DoExternalProviderPostStep();

			MetabolismLifecycle.DoCheckMetabolismThresholds();
			MetabolismLifecycle.DoMetabolismCallbacks();
			Logging.TickProfiler.End(Logging.TickStage.PostStepCallbacks, stageStart);

			// Reached the end of the tick without crashing.
			Logging.TickCrashTracer.MarkTickComplete(SimulationTick);
			}
			finally
			{
				Logging.TickProfiler.End(Logging.TickStage.TotalTick, totalStart);
			}
		}

		public static JobHandle CompleteIfNeeded(JobHandle handle)
		{
			if (runSequential) handle.Complete();
			return handle;
		}

		// --- Per-job completion methods ---
		// Each has a unique name so sequential-mode profiling shows a distinct stack frame per job.
		private static JobHandle Complete_WindExposure(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_RegionSync(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_GatherActiveRegions(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_PrecomputeStaticFaces(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_PrecomputeDynamicFaces(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DangerScan(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_RegionGasDiffusion(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DynamicGasDiffusion(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_SumRegionFlux(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_SumDynamicFlux(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_ApplyRegionGasFlux(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_ApplyDynamicGasFlux(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_RegionConductiveThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DynamicConductiveThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_RegionAdvectiveThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DynamicAdvectiveThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_RegionSolidThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DynamicSolidThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_StructureAndMassThermal(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_Combustion(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_PhaseTransitions(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_SolidPhaseTransitions(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DetectIgnition(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DetectOverpressure(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DetectBloom(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_DetectEquilibrium(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_SimplifiedMetabolism(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_PlantSimulator(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_GasExchanges(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_RoomTemperatureDeltas(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_AggregateRoomData(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_Visuals(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_Breathe(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_MetabolismPrecompute(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_PlasmaDiffusion(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_MetabolicReactions(JobHandle h) { if (runSequential) h.Complete(); return h; }
		private static JobHandle Complete_PlasmaFiltration(JobHandle h) { if (runSequential) h.Complete(); return h; }

		/// <summary>Queue a cell split into a dynamic region (called by TopologyMapper / breach handlers).</summary>
		public void EnqueueSplit(int worldIdx) => RegionGraphMutator.EnqueueSplit(worldIdx);

		/// <summary>
		/// Give a cell that belongs to no static region its own dynamic region, with an explicit
		/// volume and explicit faces. Applied immediately; returns the new region index or -1.
		/// See <see cref="RegionGraphMutator.SplitDetached"/>.
		/// </summary>
		public int SplitDetachedRegion(int worldIdx, int donorRegIdx, float volume,
			NativeArray<DynamicFaceRequest> faces)
			=> RegionGraphMutator.SplitDetached(worldIdx, donorRegIdx, volume, faces);

		/// <summary>
		/// Request that a live dynamic region be merged back into its donor at the end of this tick.
		/// Needed for regions held open deliberately, which never reach equilibrium on their own.
		/// </summary>
		public void EnqueueMergeRegion(int dynRegIdx) => RegionGraphMutator.EnqueueMerge(dynRegIdx);

		/// <summary>
		/// Merge every live dynamic region back into its parent. Must be called before the grid is
		/// rebuilt or snapshotted for saving, since neither carries the dynamic pool — see
		/// <see cref="RegionGraphMutator.AbsorbAll"/>.
		/// </summary>
		public void AbsorbAllDynamicRegions(bool discardPendingSplits = false)
		{
			// The grid is about to be replaced: carry the plumes over it. They return on the next Tick.
			if (discardPendingSplits) OutdoorGas.CaptureForRebuild();
			RegionGraphMutator.AbsorbAll(discardPendingSplits);
		}

		// ── Deferred heat injection ─────────────────────────────────────────────────────────
		// Callers such as heaters and coolers run on the host's tick, outside the simulation
		// tick, and typically pair EnqueueSplit with a heat push into the same cell. Resolving
		// WorldToRegionIndex at call time returns the *parent room*, because the split is only
		// materialised by ProcessQueue at the top of the next simulation tick — so the first
		// pulse into a fresh cell was diluted across the whole room while every later pulse hit
		// a single cell. Staging the injection and resolving the region inside the tick fixes
		// that without letting external callers mutate the region graph mid-flight.

		private readonly List<(int worldIdx, float energy, string source)> pendingHeat = new();

		/// <summary>
		/// Registered by the host layer to apply energy to a resolved region index. Kept as a
		/// callback so Pneuma does not take a dependency on the host's temperature handler.
		///
		/// Arguments: world cell the energy was released at, the region that cell resolved to, energy
		/// (host units), source label. The cell matters when the region is the sentinel: heat released
		/// outdoors in vacuum has to stay in the structure next to that cell (see OutdoorHeatRouter)
		/// instead of vanishing into the outdoor reservoir.
		/// </summary>
		public Action<int, int, float, string>? HeatInjector;

		/// <summary>
		/// Injector for continuous thermostatted heat sources (AddHeatSource), same arguments as
		/// <see cref="HeatInjector"/>. Separate because those sources are appliances blowing heat into the
		/// air each tick (a fan heater, a cooler, ground heating its air), whereas HeatInjector receives
		/// released lumps that a host may share between air and surfaces. Falls back to HeatInjector when unset.
		/// </summary>
		public Action<int, int, float, string>? HeatSourceInjector;

		/// <summary>
		/// Optional temperature-bounded injector for continuous thermostatted heat sources:
		/// (worldIdx, regIdx, energy, source, limitTempK). When set, the host caps single-step energy
		/// so a small or residual region cannot overshoot the thermostat setpoint or element cutoff
		/// in one pulse. Falls back to <see cref="HeatSourceInjector"/> / <see cref="HeatInjector"/>.
		/// </summary>
		public Action<int, int, float, string, float>? BoundedHeatSourceInjector;

		/// <summary>
		/// Queue energy (host units) for a world cell. Applied early in the next simulation tick,
		/// after pending splits are materialised, so it lands on the cell's final region.
		/// </summary>
		public void EnqueueHeat(int worldIdx, float energy, string source = "PushHeat")
		{
			if (worldIdx < 0 || worldIdx >= State.WorldCellCount) return;
			pendingHeat.Add((worldIdx, energy, source));
		}

		/// <summary>
		/// Drains the pending heat queue. Must run after RegionGraphMutator.ProcessQueue() and
		/// before any job is scheduled.
		/// </summary>
		private void DrainPendingHeat()
		{
			if (pendingHeat.Count == 0) return;

			var injector = HeatInjector;
			if (injector != null)
			{
				for (int i = 0; i < pendingHeat.Count; i++)
				{
					var (worldIdx, energy, source) = pendingHeat[i];
					int regIdx = State.GridLookups.WorldToRegionIndex[worldIdx];
					injector(worldIdx, regIdx, energy, source);
				}
			}

			pendingHeat.Clear();
		}

		// ── Thermostatted continuous heat sources ───────────────────────────────────────────
		// Temperature controllers are appliances, not impulses: they run at a rated power for as
		// long as a sensor reads on the calling side of a setpoint. Registering a rate here rather
		// than pushing a lump per host rare-tick lets the thermostat be re-evaluated every
		// simulation tick, so the appliance supplies only what the space actually needs instead of
		// overshooting by tens of degrees in a single step and then coasting.
		//
		// The thermostat deliberately senses the *enclosing* region, not the injection cell. A real
		// heater regulates the room while its element runs far hotter than the setpoint; sensing the
		// element instead caps throughput at whatever conducts out of one tile, which is nowhere
		// near enough to warm a room. InjectCutoffTempK is what bounds the element, standing in for
		// an over-temperature trip.

		private readonly struct HeatSource
		{
			public readonly int ThermostatWorldIdx;
			public readonly float EnergyPerGameTick;
			public readonly float TargetTempK;
			public readonly bool RunWhileBelowTarget;
			public readonly float InjectCutoffTempK; // NaN = no limit
			public readonly string Source;
			public readonly int ExpirySimTick;
			public readonly float AdvectionRate; // µmol/s TOTAL forced airflow, split across the cell's permeable faces; 0 = diffusion only
			public readonly bool InjectIntoEnclosingRegion; // heat the space around the cell, not the cell itself

			public HeatSource(int thermostatWorldIdx, float energyPerGameTick, float targetTempK,
												bool runWhileBelowTarget, float injectCutoffTempK, string source, int expirySimTick,
												float advectionRate = 0f, bool injectIntoEnclosingRegion = false)
			{
				InjectIntoEnclosingRegion = injectIntoEnclosingRegion;
				ThermostatWorldIdx = thermostatWorldIdx;
				EnergyPerGameTick = energyPerGameTick;
				TargetTempK = targetTempK;
				RunWhileBelowTarget = runWhileBelowTarget;
				InjectCutoffTempK = injectCutoffTempK;
				Source = source;
				ExpirySimTick = expirySimTick;
				AdvectionRate = advectionRate;
			}
		}

		private readonly Dictionary<int, HeatSource> heatSources = new();
		private readonly List<int> expiredHeatSources = new();
		private readonly Dictionary<int, float> parentAdvectionRates = new();

		/// <summary>
		/// Register (or refresh) a continuous heat source injecting into <paramref name="injectWorldIdx"/>
		/// while the region enclosing <paramref name="thermostatWorldIdx"/> is on the calling side of
		/// <paramref name="targetTempK"/>. Keyed by injection cell, so re-registering replaces rather
		/// than stacking. Lapses <paramref name="ttlSimTicks"/> after the last refresh, which stops a
		/// despawned appliance without needing a teardown hook.
		///
		/// <paramref name="injectIntoEnclosingRegion"/> injects into the region enclosing the cell (a split
		/// cell's parent) rather than the cell's own region.
		///
		/// <paramref name="injectCutoffTempK"/> trips the source off when the injection region itself
		/// runs away — above the cutoff for a heat-adding source, below it for a heat-removing one.
		/// Pass NaN for no limit.
		/// </summary>
		public void SetHeatSource(int injectWorldIdx, int thermostatWorldIdx, float energyPerGameTick,
															float targetTempK, bool runWhileBelowTarget, string source, int ttlSimTicks,
															float injectCutoffTempK = float.NaN, float advectionRate = 0f,
															bool injectIntoEnclosingRegion = false)
		{
			if (injectWorldIdx < 0 || injectWorldIdx >= State.WorldCellCount) return;
			if (thermostatWorldIdx < 0 || thermostatWorldIdx >= State.WorldCellCount) return;

			heatSources[injectWorldIdx] = new HeatSource(
					thermostatWorldIdx, energyPerGameTick, targetTempK, runWhileBelowTarget,
					injectCutoffTempK, source, SimulationStep + ttlSimTicks, advectionRate, injectIntoEnclosingRegion);
		}

		/// <summary>
		/// Resolves a world cell to the region that encloses it. A cell split into its own dynamic
		/// region reports that region's parent, so a thermostat sitting on an appliance's own tile
		/// senses the surrounding space rather than the appliance's output.
		/// </summary>
		private int ResolveEnclosingRegion(int worldIdx)
		{
			int regIdx = State.GridLookups.WorldToRegionIndex[worldIdx];
			if (regIdx < State.DynamicRegionPoolStart || regIdx >= State.SentinelRegionIndex)
				return regIdx;

			int parent = State.DynamicRegions.Parent[regIdx - State.DynamicRegionPoolStart];
			return parent >= 0 ? parent : regIdx;
		}

		/// <summary>Stop a continuous heat source immediately rather than waiting for it to lapse.</summary>
		public void ClearHeatSource(int injectWorldIdx) => heatSources.Remove(injectWorldIdx);

		/// <summary>Stops every continuous heat source at once (test-map resets).</summary>
		public void ClearAllHeatSources()
		{
			heatSources.Clear();
			parentAdvectionRates.Clear();
		}

		/// <summary>
		/// Evaluates every registered thermostat and injects this tick's share of rated energy.
		/// Must run after RegionGraphMutator.ProcessQueue() and before any job is scheduled.
		/// </summary>
		private void ApplyHeatSources(int elapsedTicks)
		{
			if (heatSources.Count == 0) return;

			var injector = HeatSourceInjector ?? HeatInjector;
			var worldToRegion = State.GridLookups.WorldToRegionIndex;
			int tempLen = State.RegionPhysicsBuffer.TemperatureK.Length;

			foreach (var kvp in heatSources)
			{
				HeatSource src = kvp.Value;

				// Counted in simulation ticks, as ttlSimTicks says. Measured against SimulationTick (game
				// ticks, 4 per sim tick in Kalyphos) the default 80 lapsed after 80 game ticks, while heaters
				// refresh every 250 (TickRare): every thermostatted source ran under a third of the time.
				if (SimulationStep >= src.ExpirySimTick)
				{
					expiredHeatSources.Add(kvp.Key);
					continue;
				}

				if (injector == null) continue;

				int senseReg = ResolveEnclosingRegion(src.ThermostatWorldIdx);
				if (senseReg < 0 || senseReg >= tempLen || senseReg == State.SentinelRegionIndex) continue;

				float senseTempK = State.RegionPhysicsBuffer.TemperatureK[senseReg];
				bool calling = src.RunWhileBelowTarget
						? senseTempK < src.TargetTempK
						: senseTempK > src.TargetTempK;
				if (!calling) continue;

				// An appliance that blows into the space around it (a fan heater filling its own tile)
				// heats the region enclosing its cell: the cell's own few moles of air cannot carry rated
				// power except by flashing to ~15 000 K.
				int injectReg = src.InjectIntoEnclosingRegion ? ResolveEnclosingRegion(kvp.Key) : worldToRegion[kvp.Key];
				if (injectReg < 0 || injectReg >= tempLen) continue;

				// Over-temperature trip on the element itself, in whichever direction it is driving.
				if (!float.IsNaN(src.InjectCutoffTempK))
				{
					float injectTempK = State.RegionPhysicsBuffer.TemperatureK[injectReg];
					bool tripped = src.EnergyPerGameTick > 0f
							? injectTempK >= src.InjectCutoffTempK
							: injectTempK <= src.InjectCutoffTempK;
					if (tripped) continue;
				}

				float limitTempK = (senseReg == injectReg) ? src.TargetTempK : src.InjectCutoffTempK;
				if (BoundedHeatSourceInjector != null)
					BoundedHeatSourceInjector(kvp.Key, injectReg, src.EnergyPerGameTick * elapsedTicks, src.Source, limitTempK);
				else
					injector(kvp.Key, injectReg, src.EnergyPerGameTick * elapsedTicks, src.Source);
			}

			for (int i = 0; i < expiredHeatSources.Count; i++)
				heatSources.Remove(expiredHeatSources[i]);
			expiredHeatSources.Clear();
		}

		/// <summary>
		/// Writes per-face pump rates for heat sources that request advection. Propagates the rate
		/// to every dynamic region that shares the same parent (room) as the heat source, so the
		/// entire bloom chain — not just the appliance's own cell — carries the forced airflow.
		///
		/// HeatSource.AdvectionRate is a TOTAL airflow for the appliance; it is divided between a
		/// region's gas-permeable faces here, so the caller's figure means what it says regardless
		/// of how many faces a given cell happens to have.
		///
		/// Must run on the main thread after ProcessQueue() (so dynamic regions and faces exist)
		/// and before PrecomputeFacePhysics (so the pump rate feeds into LimitedVel and
		/// MaxSafeAdvection).
		/// </summary>
		private void ApplyHeatSourceAdvection()
		{
			// Clear all dynamic face pump rates — they persist across ticks and must be
			// zeroed before re-applying, so faces revert when a source turns off.
			int totalDynFaces = State.DynamicFaces.ActivePumpRate.Length;
			for (int i = 0; i < totalDynFaces; i++)
				State.DynamicFaces.ActivePumpRate[i] = 0f;

			if (heatSources.Count == 0) return;

			var worldToRegion = State.GridLookups.WorldToRegionIndex;
			int poolStart = State.DynamicRegionPoolStart;
			int sentinelIdx = State.SentinelRegionIndex;

			// Pass 1: Build a map of parent region → advection rate from active heat sources.
			parentAdvectionRates.Clear();

			foreach (var kvp in heatSources)
			{
				HeatSource src = kvp.Value;
				if (src.AdvectionRate <= 0f) continue;

				int regIdx = worldToRegion[kvp.Key];
				if (regIdx < poolStart || regIdx >= sentinelIdx) continue;

				int slot = regIdx - poolStart;
				int parentReg = State.DynamicRegions.Parent[slot];
				if (parentReg < 0) continue;

				// If multiple heat sources share a room, take the highest rate.
				if (!parentAdvectionRates.TryGetValue(parentReg, out float existing)
					|| src.AdvectionRate > existing)
				{
					parentAdvectionRates[parentReg] = src.AdvectionRate;
				}
			}

			// Pass 2: Walk all active dynamic regions and write the rate every tick, zero included.
			// Skipping regions with no active source would leave the previous tick's rate in place,
			// so a heater that switched off would keep stirring its cell for as long as the split
			// lived. Cannot early-out on an empty map for the same reason.
			// Live slots all sit below DynRegionHighWater (allocation raises it, freeing trims it), so
			// the rest of the 3000-slot pool has Parent < 0 and is skipped either way.
			for (int slot = 0; slot < State.DynRegionHighWater; slot++)
			{
				int parentReg = State.DynamicRegions.Parent[slot];
				if (parentReg < 0) continue;

				parentAdvectionRates.TryGetValue(parentReg, out float advectionRate);

				int faceStart = State.DynamicRegions.FaceStart[slot];
				int faceCount = State.DynamicRegions.FaceCount[slot];

				// Only gas-permeable faces circulate anything — nothing moves through a wall face
				// with perm=0, and the diffusion job would produce zero flux anyway. Count them
				// first so the rate can be split between them: an appliance moves a fixed total
				// volume of air, not that volume once per face. Writing the full rate to each face
				// (as this used to) silently multiplied the requested airflow by the face count,
				// which for an open interior cell is four.
				int permeableFaces = 0;
				for (int i = faceStart; i < faceStart + faceCount; i++)
				{
					if (State.DynamicFaces.GasPermeability[i] > 0f) permeableFaces++;
				}

				if (permeableFaces == 0) continue;
				float perFaceRate = advectionRate / permeableFaces;

				for (int i = faceStart; i < faceStart + faceCount; i++)
				{
					if (State.DynamicFaces.GasPermeability[i] > 0f)
					{
						State.DynamicFaces.ActivePumpRate[i] = perFaceRate;
					}
				}
			}
		}

		public JobHandle DoSyncAmbientToGrid(JobHandle dependency = default) => Maintenance.DoSyncAmbientToGrid(dependency);
		public JobHandle DoAggregateRoomData(JobHandle dependency = default) => Maintenance.DoAggregateRoomData(dependency);

		public void Dispose()
		{
			Logger.Dispose();
			Metabolism.Dispose();
			ExchangerBuffer.Dispose();
			State.Dispose();
			GasRegistry.Dispose();
			WindMap.Dispose();
			FanJetField.Dispose();
			PlantSimulator.Dispose();
			RegionDiffusion?.Dispose();
			RegionPhysics?.Dispose();
			if (DirtyFaceIndices.IsCreated) DirtyFaceIndices.Dispose();
		}
	}
}
