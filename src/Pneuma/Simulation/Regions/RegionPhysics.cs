using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Diffusion.Jobs;
using SolarWeb.Pneuma.Scheduling;
using Unity.Jobs;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.Jobs.Sync;
using SolarWeb.Pneuma.Logging;

namespace SolarWeb.Pneuma.Simulation
{
  public class RegionPhysics : System.IDisposable
  {
    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    /// <summary>
    /// Bit g set when gas g has a non-zero molar fraction (bit pattern) in any synced region this
    /// step, written by <see cref="SyncAndPrecomputeRegions"/>. Kernels that read only fractions may
    /// skip a gas whose bit is clear: every fraction they would read for it is +0. All bits are set
    /// when there are more than 64 gases.
    /// </summary>
    public Unity.Collections.NativeArray<long> GasPresentMask;

    public void Dispose()
    {
      if (GasPresentMask.IsCreated) GasPresentMask.Dispose();
    }

    public RegionPhysics(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public JobHandle DoSync(JobHandle dependency = default)
    {
      // Sync + precompute in one fused pass â€” totals/pressure/activity and all derived
      // physics (SpeedOfSound, TFactor, MolarFractions, etc.) streamed together.
      if (!GasPresentMask.IsCreated)
        GasPresentMask = new Unity.Collections.NativeArray<long>(1, Unity.Collections.Allocator.Persistent);
      GasPresentMask[0] = 0;

      var syncJob = new SyncAndPrecomputeRegions
      {
        GasPresentMask = GasPresentMask,
        uMoles = State.RegionGasComposition.uMoles,
        GasMolarMassesScaled = manager.GasRegistry.GasData.MolarMassScaled,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        InternalMassTemperatureK = State.RegionPhysicsBuffer.InternalMassTemperatureK,
        MolarHeatCapacityAtConstantPressure = manager.GasRegistry.GasData.MolarHeatCapacityCp,
        MolarHeatCapacityAtConstantVolume = manager.GasRegistry.GasData.MolarHeatCapacityCv,
        GasThermalConductivity = manager.GasRegistry.GasData.ThermalConductivity_WmK,
        AmbientTemp = State.AmbientEnvironment.TemperatureK,
        IsBurning = State.RegionStates.IsBurning,
        LiquidUMoles = State.LiquidComposition.uMoles,
        SolidUMoles = State.SolidComposition.uMoles,
        CondensedMolarHeatCapacity = manager.GasRegistry.GasData.CondensedMolarHeatCapacity,
        LiquidMolarVolume = manager.GasRegistry.GasData.LiquidMolarVolume,
        SolidMolarVolume = manager.GasRegistry.GasData.SolidMolarVolume,
        CondensableGasIndices = manager.GasRegistry.GasData.CondensableGasIndices,
        CondensableGasCount = manager.GasRegistry.GasData.CondensableGasCount,
        LiquidVolumeM3 = State.RegionPhysicsBuffer.LiquidVolumeM3,
        SolidVolumeM3 = State.RegionPhysicsBuffer.SolidVolumeM3,
        SentinelIndex = State.SentinelRegionIndex,

        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        AverageMolarMass = State.RegionPhysicsBuffer.AverageMolarMass,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        PreviousPressureKpa = State.RegionGasComposition.PreviousPressureKpa,
        PreviousTemperatureK = State.RegionPhysicsBuffer.PreviousTemperatureK,
        PreviousEnclosingTemperatureK = State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK,
        PreviousInternalMassTemperatureK = State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK,
        ActiveTicks = State.RegionStates.ActiveTicks,
        RegionIsActive = State.RegionStates.IsActive,

        InvTotalUMoles = State.RegionGasComposition.InvTotalUMoles,
        RegionSpeedOfSound = State.RegionPhysicsBuffer.SpeedOfSound,
        RegionInvVolConst = State.RegionPhysicsBuffer.InvVolConst,
        RegionTFactor = State.RegionPhysicsBuffer.TFactor,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        MixtureThermalConductivity = State.RegionPhysicsBuffer.MixtureThermalConductivity,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        MolarFractions = State.RegionPhysicsBuffer.MolarFractions,

        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        PressureDirtyThreshold = 0.001f,
        TemperatureDirtyThreshold = 0.5f,
        HysteresisTicks = 5,
      };

      // Only regions that can hold gas: static + live dynamic slots. Slots above the high-water mark
      // are free and were reset when released, so re-syncing them every tick was pure waste.
      var liveHandle = syncJob.ScheduleOrRunBatch(State.LiveRegionEnd, SyncAndPrecomputeRegions.MaxBatch, dependency);

      // The sentinel sits past the unused pool tail and must still be synced every tick —
      // SyncSentinelPhysics relies on this job to derive its SpeedOfSound/TFactor/InvVolConst.
      // Chained rather than parallel so the two writers never overlap on the same arrays.
      var sentinelJob = syncJob;
      sentinelJob.IndexOffset = State.SentinelRegionIndex;
      var syncHandle = sentinelJob.ScheduleOrRunBatch(1, 1, liveHandle);

      // Snapshot liquid + solid condensable rows only (non-condensable rows are always zero).
      var snapshotHandle = new CopyPhaseSnapshots
      {
        LiquidSrc = State.LiquidComposition.uMoles,
        LiquidDst = State.LiquidComposition.PreviousuMoles,
        SolidSrc = State.SolidComposition.uMoles,
        SolidDst = State.SolidComposition.PreviousuMoles,
        CondensableGasIndices = manager.GasRegistry.GasData.CondensableGasIndices,
        CondensableGasCount = manager.GasRegistry.GasData.CondensableGasCount,
        RegionStride = State.RegionStride,
        LiveEnd = State.LiveRegionEnd,
        SentinelIndex = State.SentinelRegionIndex,
      }.ScheduleOrRun(dependency);

      var combined = JobHandle.CombineDependencies(syncHandle, snapshotHandle);
      return AtmosphereManager.CompleteIfNeeded(combined);
    }

    public JobHandle DoGatherActiveRegions(JobHandle dependency = default)
    {
      State.RegionStates.ActiveIndices.Clear();
      State.RegionStates.ActiveCellIndices.Clear();

      var handle = new GatherActiveIndices
      {
        IsActive = State.RegionStates.IsActive,
        ActiveTicks = State.RegionStates.ActiveTicks,
        LiveRegionEnd = State.LiveRegionEnd,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        SentinelIndex = State.SentinelRegionIndex,
        ActiveList = State.RegionStates.ActiveIndices,
      }.ScheduleOrRun(dependency);

      if (manager.Metabolism.Batches.Count == 0)
        return handle;

      var activeCellListParallel = State.RegionStates.ActiveCellIndices.AsParallelWriter();

      var cellHandle = new GatherActiveCellIndices
      {
        IsActive = State.RegionStates.IsActive,
        SimToWorldIndex = State.GridLookups.SimToWorldIndex,
        WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
        SentinelRegionIndex = State.SentinelRegionIndex,
        ActiveCellList = activeCellListParallel
      }.ScheduleOrRun(State.Stride, 64, dependency);

      return JobHandle.CombineDependencies(handle, cellHandle);
    }

    /// <summary>
    /// Refreshes <see cref="RegionFaceBuffer.RegionOpenFaceCounts"/>, which both face-precompute
    /// passes and the diffusion limiters read. Must complete before either precompute is scheduled.
    /// </summary>
    public JobHandle DoResolvePumpRates(float timeStep, JobHandle dependency = default)
    {
      var faces = State.RegionFaceBuffer;
      int faceCount = faces.TotalFaceCount;
      if (faceCount <= 0 || !faces.FaceEffectivePumpRate.IsCreated) return dependency;

      var handle = new ResolvePumpRates
      {
        FaceRegionA = faces.FaceRegionA,
        FaceRegionB = faces.FaceRegionB,
        FaceFlowDirection = faces.FaceFlowDirection,
        FaceActivePumpRate = faces.FaceActivePumpRate,
        FaceMaxPumpPressureKpa = faces.FaceMaxPumpPressureKpa,
        FaceMaxPumpPowerW = faces.FaceMaxPumpPowerW,
        FacePortDepthA = faces.FacePortDepthA,
        FacePortDepthB = faces.FacePortDepthB,
        FaceTotalGasFlux = faces.FaceTotalGasFlux,
        RegionFaceOffsets = faces.RegionFaceOffsets,
        RegionFaceCounts = faces.RegionFaceCounts,
        RegionFaceIndices = faces.RegionFaceIndices,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionInvVolConst = State.RegionPhysicsBuffer.InvVolConst,
        SentinelRegionIndex = State.SentinelRegionIndex,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        TimeStep = timeStep,
        FaceEffectivePumpRate = faces.FaceEffectivePumpRate
      }.ScheduleOrRun(faceCount, 64, dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoCountOpenFaces(JobHandle dependency = default)
    {
      int regions = State.SimRegionCount;
      if (regions <= 0 || !State.RegionFaceBuffer.RegionOpenFaceCounts.IsCreated) return dependency;

      var handle = new CountOpenRegionFaces
      {
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,
        FaceMaxPumpPowerW = State.RegionFaceBuffer.FaceMaxPumpPowerW,
        FaceEffectivePumpRate = State.RegionFaceBuffer.FaceEffectivePumpRate,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        FacePortDepthA = State.RegionFaceBuffer.FacePortDepthA,
        FacePortDepthB = State.RegionFaceBuffer.FacePortDepthB,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        FaceFanVelocityNormal = State.RegionFaceBuffer.FaceFanVelocityNormal,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        SentinelRegionIndex = State.SentinelRegionIndex,
        RegionOpenFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        RegionPumpedInflowPerOutflowFace = State.RegionFaceBuffer.RegionPumpedInflowPerOutflowFace,
        RegionPumpedOutflowPerInflowFace = State.RegionFaceBuffer.RegionPumpedOutflowPerInflowFace,
        RegionJetStirringUMolPerS = State.RegionFaceBuffer.RegionJetStirringUMolPerS
      }.ScheduleOrRun(regions, 64, dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoPrecomputeDynamicFacePhysics(float timeStep, JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      var handle = new PrecomputeFacePhysics
      {
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionSpeedOfSound = State.RegionPhysicsBuffer.SpeedOfSound,
        RegionInvVolConst = State.RegionPhysicsBuffer.InvVolConst,
        RegionTFactor = State.RegionPhysicsBuffer.TFactor,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
        FaceRegulatorKpa = State.DynamicFaces.RegulatorKpa.AsArray(),
        FaceRegulatorMode = State.DynamicFaces.RegulatorMode.AsArray(),
        FaceSurfaceArea = State.DynamicFaces.SurfaceArea.AsArray(),
        RegionFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        RegionPumpedInflowPerOutflowFace = State.RegionFaceBuffer.RegionPumpedInflowPerOutflowFace,
        RegionPumpedOutflowPerInflowFace = State.RegionFaceBuffer.RegionPumpedOutflowPerInflowFace,
        DynRegionFaceCount = State.DynamicRegions.FaceCount,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        FacePressureOffset = State.DynamicFaces.FacePressureOffsetKpa.AsArray(),
        FaceFanVelocityNormal = State.DynamicFaces.FanVelocityNormal.AsArray(),
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        AverageMolarMass = State.RegionPhysicsBuffer.AverageMolarMass,
        SentinelRegionIndex = State.SentinelRegionIndex,
        FaceLimitedVel = State.DynamicFaces.LimitedVel.AsArray(),
        FaceMaxSafeAdvection = State.DynamicFaces.MaxSafeAdvection.AsArray(),
        FaceCombinedTFactor = State.DynamicFaces.TFactor.AsArray(),
        TimeStep = timeStep,
        FaceActivePumpRate = State.DynamicFaces.ActivePumpRate.AsArray(),
        FaceFlowDirection = State.DynamicFaces.FlowDirection.AsArray(),
      }.ScheduleOrRun(dynFaceCount, 64, dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoPrecomputeFacePhysics(float timeStep, JobHandle dependency = default)
    {
      var handle = new PrecomputeFacePhysics
      {
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionSpeedOfSound = State.RegionPhysicsBuffer.SpeedOfSound,
        RegionInvVolConst = State.RegionPhysicsBuffer.InvVolConst,
        RegionTFactor = State.RegionPhysicsBuffer.TFactor,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,

        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,

        FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
        FaceRegulatorKpa = State.RegionFaceBuffer.FaceRegulatorKpa,
        FaceRegulatorMode = State.RegionFaceBuffer.FaceRegulatorMode,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        RegionFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        RegionPumpedInflowPerOutflowFace = State.RegionFaceBuffer.RegionPumpedInflowPerOutflowFace,
        RegionPumpedOutflowPerInflowFace = State.RegionFaceBuffer.RegionPumpedOutflowPerInflowFace,
        DynRegionFaceCount = State.DynamicRegions.FaceCount,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        FacePressureOffset = State.RegionFaceBuffer.FacePressureOffsetKpa,
        FaceFanVelocityNormal = State.RegionFaceBuffer.FaceFanVelocityNormal,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        AverageMolarMass = State.RegionPhysicsBuffer.AverageMolarMass,
        FaceCombinedTFactor = State.RegionFaceBuffer.FaceTFactor,
        FaceLimitedVel = State.RegionFaceBuffer.FaceLimitedVel,
        FaceMaxSafeAdvection = State.RegionFaceBuffer.FaceMaxSafeAdvection,
        SentinelRegionIndex = State.SentinelRegionIndex,
        TimeStep = timeStep,
        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceEffectivePumpRate = State.RegionFaceBuffer.FaceEffectivePumpRate,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        RegionFaceListOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceListCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceListIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceTotalGasFlux = State.RegionFaceBuffer.FaceTotalGasFlux,
        FacePumpSourceCreditUMol = State.RegionFaceBuffer.FacePumpSourceCreditUMol,
        FaceRegulatorOutflowCreditA = State.RegionFaceBuffer.FaceRegulatorOutflowCreditA,
        FaceRegulatorOutflowCreditB = State.RegionFaceBuffer.FaceRegulatorOutflowCreditB,
      }.ScheduleOrRun(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }
  }
}
