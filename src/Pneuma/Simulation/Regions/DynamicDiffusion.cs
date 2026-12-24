using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Scheduling;
using Unity.Jobs;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.Jobs.Thermal;
using SolarWeb.Pneuma.Logging;

namespace SolarWeb.Pneuma.Simulation
{
  /// <summary>
  /// Orchestrates the dynamic face diffusion pipeline each tick.
  /// Dynamic faces live in NativeLists on AtmosphereGrid; this class schedules
  /// and applies gas and thermal flux for all live dynamic faces.
  /// </summary>
  public class DynamicDiffusion
  {
    private const int HysteresisTicks = 10;

    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    public DynamicDiffusion(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public JobHandle DoGasDiffusion(float timeStep, JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      var job = new ComputeRegionGasDiffusion
      {
        MolarFractions = State.RegionPhysicsBuffer.MolarFractions,
        FaceGasFlux = State.DynamicFaces.GasFlux.AsArray(),
        GasMolarHeatCapacityCp = manager.GasRegistry.GasData.MolarHeatCapacityCp,
        FaceTotalGasFlux = State.DynamicFaces.TotalGasFlux.AsArray(),
        FaceTotalHeatCapFlux = State.DynamicFaces.TotalHeatCapFlux.AsArray(),
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceLimitedVel = State.DynamicFaces.LimitedVel.AsArray(),
        FaceMaxSafeAdvection = State.DynamicFaces.MaxSafeAdvection.AsArray(),
        FaceTFactor = State.DynamicFaces.TFactor.AsArray(),
        FaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
        FaceSurfaceArea = State.DynamicFaces.SurfaceArea.AsArray(),
        S_Constants = manager.GasRegistry.GasData.S_Constants,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        // Required by the convective-mixing term, and by the sentinel-source refill limit, which
        // reads the destination's InvVolConst. A dynamic region can absolutely border the
        // outdoors Ã¢â‚¬â€ a hull breach is exactly how they get created Ã¢â‚¬â€ so unlike the regulator
        // branch (never active here, RegulatorKpa is -1) this one must be bound.
        RegionInvVolConst = State.RegionPhysicsBuffer.InvVolConst,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        GasCollisionDiameters = manager.GasRegistry.GasData.CollisionDiameter,
        MinCollisionDiameter = State.DynamicFaces.MinCollisionDiameter.AsArray(),
        MaxCollisionDiameter = State.DynamicFaces.MaxCollisionDiameter.AsArray(),
        FaceFlowDirection = State.DynamicFaces.FlowDirection.AsArray(),
        FaceActivePumpRate = State.DynamicFaces.ActivePumpRate.AsArray(),
        FaceMaxPumpPressureKpa = State.DynamicFaces.MaxPumpPressureKpa.AsArray(),
        FaceRegulatorKpa = State.DynamicFaces.RegulatorKpa.AsArray(),
        FaceRegulatorMode = State.DynamicFaces.RegulatorMode.AsArray(),

        FaceWindExposureX = State.DynamicFaces.WindExposureX.AsArray(),
        FaceWindExposureZ = State.DynamicFaces.WindExposureZ.AsArray(),
        FaceFanVelocityNormal = State.DynamicFaces.FanVelocityNormal.AsArray(),
        FaceFanSpeed = State.DynamicFaces.FanSpeed.AsArray(),
        AverageMolarMass = State.RegionPhysicsBuffer.AverageMolarMass,
        WindVelocity = manager.WindVelocity,

        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        DynRegionFaceCount = State.DynamicRegions.FaceCount,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        SentinelRegionIndex = State.SentinelRegionIndex,

        RegionStride = State.RegionStride,

        FaceStride = dynFaceCount,
        GasCount = State.GasCount,
        TimeStep = timeStep,
        SentinelCellVolume = AtmosphereGrid.DefaultCellVolume,
        // Dynamic faces have no port depths, so only the sentinel's submergence applies here.
        SentinelSubmerged = State.SentinelSubmerged,
        GasPresentMask = manager.RegionPhysics.GasPresentMaskForJobs,
      };

      var handle = job.ScheduleOrRunBatch(dynFaceCount, ComputeRegionGasDiffusion.MaxBatch, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }
    public JobHandle DoSumTotalFlux(JobHandle dependency = default)
    {
      // Fused into ComputeRegionGasDiffusion.
      return dependency;
    }

    public JobHandle DoAccumulateFlux(float timeStep, JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      var accumulateJob = new AccumulateRegionDiffusionFlux
      {
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceGasFlux = State.DynamicFaces.GasFlux.AsArray(),
        FaceTotalGasFlux = State.DynamicFaces.TotalGasFlux.AsArray(),
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        PreviousLiquidUMoles = State.LiquidComposition.PreviousuMoles,
        PreviousSolidUMoles = State.SolidComposition.PreviousuMoles,
        RetainsLiquidPool = State.RegionPhysicsBuffer.RetainsLiquidPool,
        SettledCondensate = State.RegionPhysicsBuffer.SettledCondensate,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        LiquidVolumeM3 = State.RegionPhysicsBuffer.LiquidVolumeM3,
        SolidVolumeM3 = State.RegionPhysicsBuffer.SolidVolumeM3,
        RegionFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        CondensedMolarHeatCapacity = manager.GasRegistry.GasData.CondensedMolarHeatCapacity,
        LiquidMolarVolume = manager.GasRegistry.GasData.LiquidMolarVolume,
        PendingCondensedHeatJ = State.RegionPhysicsBuffer.PendingCondensedHeatJ,
        PendingCondensedArrivingJK = State.RegionPhysicsBuffer.PendingCondensedArrivingJK,
        PendingCondensedCapacityDeltaJK = State.RegionPhysicsBuffer.PendingCondensedCapacityDeltaJK,
        LiquidPumpWorkJ = State.RegionPhysicsBuffer.LiquidPumpWorkJ,
        TimeStep = timeStep,
        PendingGasDelta = State.RegionGasComposition.PendinguMolesDelta,
        PendingLiquidDelta = State.LiquidComposition.PendinguMolesDelta,
        PendingSolidDelta = State.SolidComposition.PendinguMolesDelta,
        BoundaryFluxUMoles = State.RegionGasComposition.BoundaryFluxUMoles,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,

        FaceStride = dynFaceCount,
        FaceCount = dynFaceCount,
        SkipCondensed = true,
        GasPresentMask = manager.RegionPhysics.GasPresentMaskForJobs,
        SentinelIndex = State.SentinelRegionIndex
      };
      var gasHandle = accumulateJob.ScheduleOrRun(State.GasCount, 4, dependency);

      var condensedJob = new AccumulateCondensedFlux
      {
        // Doorways and breaches flood: the flood path reads each face's opening.
        FaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
        Floodable = State.RegionPhysicsBuffer.Floodable,
        MolarMass = manager.GasRegistry.GasData.MolarMass,
        SentinelSubmerged = State.SentinelSubmerged,
        SentinelLiquidUMoles = State.AmbientEnvironment.LiquidUMolesInOneCell,
        SentinelLiquidDensityKgM3 = State.AmbientEnvironment.LiquidDensityKgM3,
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceTotalGasFlux = State.DynamicFaces.TotalGasFlux.AsArray(),
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        PreviousLiquidUMoles = State.LiquidComposition.PreviousuMoles,
        PreviousSolidUMoles = State.SolidComposition.PreviousuMoles,
        RetainsLiquidPool = State.RegionPhysicsBuffer.RetainsLiquidPool,
        SettledCondensate = State.RegionPhysicsBuffer.SettledCondensate,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        LiquidVolumeM3 = State.RegionPhysicsBuffer.LiquidVolumeM3,
        SolidVolumeM3 = State.RegionPhysicsBuffer.SolidVolumeM3,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        RegionFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        CondensedMolarHeatCapacity = manager.GasRegistry.GasData.CondensedMolarHeatCapacity,
        LiquidMolarVolume = manager.GasRegistry.GasData.LiquidMolarVolume,
        PendingCondensedHeatJ = State.RegionPhysicsBuffer.PendingCondensedHeatJ,
        PendingCondensedArrivingJK = State.RegionPhysicsBuffer.PendingCondensedArrivingJK,
        PendingCondensedCapacityDeltaJK = State.RegionPhysicsBuffer.PendingCondensedCapacityDeltaJK,
        LiquidPumpWorkJ = State.RegionPhysicsBuffer.LiquidPumpWorkJ,
        TimeStep = timeStep,
        PendingLiquidDelta = State.LiquidComposition.PendinguMolesDelta,
        PendingSolidDelta = State.SolidComposition.PendinguMolesDelta,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        FaceCount = dynFaceCount,
        SentinelIndex = State.SentinelRegionIndex
      };
      var condensedHandle = condensedJob.ScheduleOrRun(dependency);
      var handle = JobHandle.CombineDependencies(gasHandle, condensedHandle);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoThermalFlux(float timeStep, JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      var computeJob = new ComputeFaceThermalFlux
      {
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
        FaceSurfaceArea = State.DynamicFaces.SurfaceArea.AsArray(),
        FaceActivePumpRate = State.DynamicFaces.ActivePumpRate.AsArray(),
        FaceFlowDirection = State.DynamicFaces.FlowDirection.AsArray(),
        FaceFanSpeed = State.DynamicFaces.FanSpeed.AsArray(),
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        SentinelCellVolume = AtmosphereGrid.DefaultCellVolume,
        FaceThermalFlux = State.DynamicFaces.ThermalFlux.AsArray(),
      };

      var computeHandle = computeJob.ScheduleOrRun(dynFaceCount, 64, dependency);

      var applyJob = new ApplyDynamicThermalFlux
      {
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceThermalFlux = State.DynamicFaces.ThermalFlux.AsArray(),
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        FaceCount = dynFaceCount,
        SentinelRegionIndex = State.SentinelRegionIndex,
      };

      var applyHandle = applyJob.ScheduleOrRun(computeHandle);
      return AtmosphereManager.CompleteIfNeeded(applyHandle);
    }

    /// <summary>
    /// Solid conduction and radiation across dynamic faces. Must run after
    /// RegionDiffusion.DoSolidThermalFlux: the apply is sequential and writes static regions too.
    /// </summary>
    public JobHandle DoSolidThermalFlux(float timeStep, JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      var solidJob = new ComputeEnclosingFaceThermalFlux
      {
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        MixtureThermalConductivity = State.RegionPhysicsBuffer.MixtureThermalConductivity,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        RegionPressureKpa = State.RegionGasComposition.PressureKpa,
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceThermalConductivity = State.DynamicFaces.ThermalConductivity.AsArray(),
        FaceRadiativeConductivity = State.DynamicFaces.RadiativeConductivity.AsArray(),
        FaceSurfaceArea = State.DynamicFaces.SurfaceArea.AsArray(),
        FaceType = State.DynamicFaces.Type.AsArray(),
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        RadiatorSkyTemperatureK = State.RadiatorSkyTemperatureK,
        EnclosingFaceThermalFlux = State.DynamicFaces.SolidThermalFlux.AsArray(),
        FaceRadiativeFlux = State.DynamicFaces.RadiativeFlux.AsArray(),
      };
      var solidHandle = solidJob.ScheduleOrRun(dynFaceCount, 64, dependency);


      var applyJob = new ApplyDynamicSolidThermalFlux
      {
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceType = State.DynamicFaces.Type.AsArray(),
        FaceSolidThermalFlux = State.DynamicFaces.SolidThermalFlux.AsArray(),
        FaceRadiativeFlux = State.DynamicFaces.RadiativeFlux.AsArray(),
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        FaceCount = dynFaceCount,
        SentinelRegionIndex = State.SentinelRegionIndex,
      };

      var applyHandle = applyJob.ScheduleOrRun(solidHandle);
      return AtmosphereManager.CompleteIfNeeded(applyHandle);
    }

    public JobHandle DoAdvectiveThermal(float timeStep, JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      var job = new ApplyDynamicAdvectiveThermal
      {
        AdvectedNetUMoles = State.RegionPhysicsBuffer.AdvectedNetUMoles,
        AdvectedNetStamp = State.RegionPhysicsBuffer.AdvectedNetStamp,
        Stamp = State.AdvectionStamp,
        GasHeatCarryJ = State.RegionPhysicsBuffer.GasHeatCarryJ,
        PendingJoules = State.DynamicRegions.AdvPendingJoules,
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceTotalGasFlux = State.DynamicFaces.TotalGasFlux.AsArray(),
        FaceTotalHeatCapFlux = State.DynamicFaces.TotalHeatCapFlux.AsArray(),
        TemperatureKSnapshot = State.RegionPhysicsBuffer.PreviousTemperatureK,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,

        FaceActivePumpRate = State.DynamicFaces.ActivePumpRate.AsArray(),
        FaceFlowDirection = State.DynamicFaces.FlowDirection.AsArray(),
        FaceMaxPumpPressureKpa = State.DynamicFaces.MaxPumpPressureKpa.AsArray(),

        ArrivingUMoles = State.DynamicRegions.AdvArrivingUMoles,
        DepartingUMoles = State.DynamicRegions.AdvDepartingUMoles,
        TouchedFlag = State.DynamicRegions.AdvTouchedFlag,
        TouchedRegions = State.DynamicRegions.AdvTouchedRegions,

        GasCount = State.GasCount,
        FaceCount = dynFaceCount,
        SentinelRegionIndex = State.SentinelRegionIndex,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        TimeStep = timeStep
      };

      var handle = job.ScheduleOrRun(dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoDetectEquilibrium(JobHandle dependency = default)
    {
      var job = new DetectDynamicRegionEquilibrium
      {
        DynRegionParent = State.DynamicRegions.Parent,
        DynRegionOutdoor = State.DynamicRegions.Outdoor,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        MolarFractions = State.RegionPhysicsBuffer.MolarFractions,
        ActiveTicks = State.RegionStates.ActiveTicks,
        EquilibriumTicks = State.RegionStates.EquilibriumTicks,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        // Only slots below the high-water mark can be live; the rest of the pool has Parent < 0.
        MaxDynRegions = System.Math.Min(AtmosphereGrid.MaxDynRegions, State.DynRegionHighWater),
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        SentinelRegionIndex = State.SentinelRegionIndex,
        RequiredEquilibriumTicks = 3,
        PressureTolerance = 0.01f,
        TemperatureTolerance = 0.5f,
        CompositionTolerance = 0.005f,
        MergeQueue = State.DynamicRegions.MergeQueue.AsParallelWriter(),
      };

      var handle = job.ScheduleOrRun(dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoDetectBloom(JobHandle dependency = default)
    {
      int dynFaceCount = State.DynamicFaces.RegionA.Length;
      if (dynFaceCount == 0) return dependency;

      // The bloom job (DetectDynamicRegionBloom) is Burst-compiled with no bounds checking
      // in release. Several of its array reads are only lower-bound-checked, so a single
      // malformed dynamic face (a stale edge or world index after topology churn) reads past
      // a NativeArray and hard-crashes the process with no managed stack. Validate every
      // index the job will compute here on the main thread first; any face that would read
      // out of bounds is logged (naming the exact array + index) and tombstoned so it can't
      // bloom Ã¢â‚¬â€ turning a silent native crash into an actionable log line and a live sim.
      SanitizeBloomFaces(dynFaceCount);

      var job = new DetectDynamicRegionBloom
      {
        FaceRegionA = State.DynamicFaces.RegionA.AsArray(),
        FaceRegionB = State.DynamicFaces.RegionB.AsArray(),
        FaceSourceEdge = State.DynamicFaces.SourceEdge.AsArray(),
        FaceGasPermeability = State.DynamicFaces.GasPermeability.AsArray(),
        PressureKpa = State.RegionGasComposition.PressureKpa,
        CellFaceCellA = State.GridLookups.CellFaceCellA,
        CellFaceCellB = State.GridLookups.CellFaceCellB,
        SimToWorldIndex = State.GridLookups.SimToWorldIndex,
        WorldToSimIndex = State.GridLookups.WorldToSimIndex,
        DynRegionWorldIdx = State.DynamicRegions.WorldIdx,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        SentinelRegionIndex = State.SentinelRegionIndex,
        SentinelCellIndex = State.SentinelCellIndex,
        BloomPressureRatio = 1.1f, // 10% pressure difference
        BloomAbsoluteKpa = 5.0f, // At least 5 kPa difference
        SplitQueue = State.DynamicRegions.PendingSplitWorldIndices.AsParallelWriter()
      };

      var handle = job.ScheduleOrRun(dynFaceCount, 64, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    /// <summary>
    /// Mirrors every NativeArray index <see cref="DetectDynamicRegionBloom"/> can compute for
    /// a face and tombstones (sets both regions to the sentinel, source edge to -1) any face
    /// whose reads would go out of bounds, logging the exact array and index that failed so
    /// the origin of the malformed face can be traced. Only structurally-invalid indices are
    /// touched, so well-formed faces are unaffected.
    /// </summary>
    private void SanitizeBloomFaces(int dynFaceCount)
    {
      var regionA = State.DynamicFaces.RegionA;
      var regionB = State.DynamicFaces.RegionB;
      var sourceEdge = State.DynamicFaces.SourceEdge;

      int pressureLen = State.RegionGasComposition.PressureKpa.Length;
      int cellFaceLen = State.GridLookups.CellFaceCellA.Length;
      int worldToSimLen = State.GridLookups.WorldToSimIndex.Length;
      int simToWorldLen = State.GridLookups.SimToWorldIndex.Length;
      int dynWorldIdxLen = State.DynamicRegions.WorldIdx.Length;
      int poolStart = State.DynamicRegionPoolStart;
      int sentinelReg = State.SentinelRegionIndex;
      int sentinelCell = State.SentinelCellIndex;

      for (int i = 0; i < dynFaceCount; i++)
      {
        int regA = regionA[i];
        int regB = regionB[i];

        // Faces the job skips outright can't crash Ã¢â‚¬â€ leave them alone.
        if (regA == sentinelReg && regB == sentinelReg) continue;

        bool aIsDynamic = regA >= poolStart && regA < sentinelReg;
        bool bIsDynamic = regB >= poolStart && regB < sentinelReg;
        if (aIsDynamic == bIsDynamic) continue;

        int dynReg = aIsDynamic ? regA : regB;
        int staticReg = aIsDynamic ? regB : regA;
        if (staticReg == sentinelReg) continue;

        string? bad = null;

        if (dynReg < 0 || dynReg >= pressureLen)
          bad = $"dynReg {dynReg} outside PressureKpa (len={pressureLen})";
        else if (staticReg < 0 || staticReg >= pressureLen)
          bad = $"staticReg {staticReg} outside PressureKpa (len={pressureLen})";
        else
        {
          int edgeIdx = sourceEdge[i];
          // edgeIdx < 0 is handled (the job returns), only an out-of-range positive is fatal.
          if (edgeIdx >= cellFaceLen)
            bad = $"sourceEdge {edgeIdx} outside CellFaceCellA (len={cellFaceLen})";
          else if (edgeIdx >= 0)
          {
            int dynSlot = dynReg - poolStart;
            if (dynSlot < 0 || dynSlot >= dynWorldIdxLen)
              bad = $"dynSlot {dynSlot} outside DynRegionWorldIdx (len={dynWorldIdxLen})";
            else
            {
              int dynWorldIdx = State.DynamicRegions.WorldIdx[dynSlot];
              if (dynWorldIdx >= worldToSimLen)
                bad = $"dynWorldIdx {dynWorldIdx} outside WorldToSimIndex (len={worldToSimLen})";
              else
              {
                int simA = State.GridLookups.CellFaceCellA[edgeIdx];
                int simB = State.GridLookups.CellFaceCellB[edgeIdx];
                int dynSimIdx = (dynWorldIdx >= 0) ? State.GridLookups.WorldToSimIndex[dynWorldIdx] : -1;
                int neighborSimIdx = (simA == dynSimIdx) ? simB : simA;
                if (neighborSimIdx != sentinelCell && (neighborSimIdx < 0 || neighborSimIdx >= simToWorldLen))
                  bad = $"neighborSimIdx {neighborSimIdx} outside SimToWorldIndex (len={simToWorldLen})";
              }
            }
          }
        }

        if (bad != null)
        {
          PneumaLog.Error(
            $"[Pneuma] DetectBloom sanitizer tombstoned malformed dynamic face {i}: {bad}. " +
            $"regionA={regA} regionB={regB} sourceEdge={sourceEdge[i]} " +
            $"(poolStart={poolStart}, sentinelReg={sentinelReg}). This face would have caused an out-of-bounds crash.");
          regionA[i] = sentinelReg;
          regionB[i] = sentinelReg;
          sourceEdge[i] = -1;
        }
      }
    }
  }
}
