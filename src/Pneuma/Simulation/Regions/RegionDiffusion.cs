using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Scheduling;
using Unity.Jobs;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.Jobs.Thermal;
using SolarWeb.Pneuma.Logging;

namespace SolarWeb.Pneuma.Simulation
{
  public class RegionDiffusion : System.IDisposable
  {
    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    // Per-face conductance and per-region stability caches for DoThermalFlux (see ComputeFaceThermalFlux.Pass).
    private Unity.Collections.NativeArray<float> faceConductanceCache;
    private Unity.Collections.NativeArray<float> regionPhiCache;

    private static void EnsureCapacity(ref Unity.Collections.NativeArray<float> array, int length)
    {
      if (array.IsCreated && array.Length >= length) return;
      if (array.IsCreated) array.Dispose();
      array = new Unity.Collections.NativeArray<float>(System.Math.Max(length, 64), Unity.Collections.Allocator.Persistent);
    }

    public void Dispose()
    {
      if (faceConductanceCache.IsCreated) faceConductanceCache.Dispose();
      if (regionPhiCache.IsCreated) regionPhiCache.Dispose();
    }

    public RegionDiffusion(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public JobHandle DoGasDiffusion(float timeStep, JobHandle dependency = default)
    {
      var job = new ComputeRegionGasDiffusion
      {
        MolarFractions = State.RegionPhysicsBuffer.MolarFractions,
        FaceGasFlux = State.RegionFaceBuffer.FaceGasFlux,
        GasMolarHeatCapacityCp = manager.GasRegistry.GasData.MolarHeatCapacityCp,
        FaceTotalGasFlux = State.RegionFaceBuffer.FaceTotalGasFlux,
        FaceTotalHeatCapFlux = State.RegionFaceBuffer.FaceTotalHeatCapFlux,

        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceLimitedVel = State.RegionFaceBuffer.FaceLimitedVel,
        FaceMaxSafeAdvection = State.RegionFaceBuffer.FaceMaxSafeAdvection,
        FaceTFactor = State.RegionFaceBuffer.FaceTFactor,
        FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        S_Constants = manager.GasRegistry.GasData.S_Constants,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        RegionInvVolConst = State.RegionPhysicsBuffer.InvVolConst,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        GasCollisionDiameters = manager.GasRegistry.GasData.CollisionDiameter,
        MinCollisionDiameter = State.RegionFaceBuffer.MinCollisionDiameter,
        MaxCollisionDiameter = State.RegionFaceBuffer.MaxCollisionDiameter,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,
        FaceMaxPumpPowerW = State.RegionFaceBuffer.FaceMaxPumpPowerW,
        FaceEffectivePumpRate = State.RegionFaceBuffer.FaceEffectivePumpRate,
        FacePumpSourceCreditUMol = State.RegionFaceBuffer.FacePumpSourceCreditUMol,
        FaceRegulatorOutflowCreditA = State.RegionFaceBuffer.FaceRegulatorOutflowCreditA,
        FaceRegulatorOutflowCreditB = State.RegionFaceBuffer.FaceRegulatorOutflowCreditB,
        FaceRegulatorKpa = State.RegionFaceBuffer.FaceRegulatorKpa,
        FaceRegulatorMode = State.RegionFaceBuffer.FaceRegulatorMode,
        FacePortDepthA = State.RegionFaceBuffer.FacePortDepthA,
        FacePortDepthB = State.RegionFaceBuffer.FacePortDepthB,
        RetainsLiquidPool = State.RegionPhysicsBuffer.RetainsLiquidPool,
        LiquidVolumeM3 = State.RegionPhysicsBuffer.LiquidVolumeM3,
        SolidVolumeM3 = State.RegionPhysicsBuffer.SolidVolumeM3,
        Floodable = State.RegionPhysicsBuffer.Floodable,
        SentinelSubmerged = State.SentinelSubmerged,

        FaceWindExposureX = State.RegionFaceBuffer.FaceWindExposureX,
        FaceWindExposureZ = State.RegionFaceBuffer.FaceWindExposureZ,
        FaceFanVelocityNormal = State.RegionFaceBuffer.FaceFanVelocityNormal,
        FaceFanSpeed = State.RegionFaceBuffer.FaceFanSpeed,
        AverageMolarMass = State.RegionPhysicsBuffer.AverageMolarMass,
        WindVelocity = manager.WindVelocity,

        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionFaceCounts = State.RegionFaceBuffer.RegionOpenFaceCounts,
        RegionPumpedInflowPerOutflowFace = State.RegionFaceBuffer.RegionPumpedInflowPerOutflowFace,
        DynRegionFaceCount = State.DynamicRegions.FaceCount,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        SentinelRegionIndex = State.SentinelRegionIndex,

        RegionStride = State.RegionStride,
        FaceStride = State.RegionFaceBuffer.FaceStride,
        GasCount = State.GasCount,
        TimeStep = timeStep,
        SentinelCellVolume = AtmosphereGrid.DefaultCellVolume,
        SkipQuiescentFaces = manager.SkipQuiescentFaces,
        ActiveTicks = State.RegionStates.ActiveTicks,
        GasPresentMask = manager.RegionPhysics.GasPresentMaskForJobs,
      };

      var handle = job.ScheduleOrRunBatch(State.RegionFaceBuffer.TotalFaceCount, ComputeRegionGasDiffusion.MaxBatch, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoSumTotalFlux(JobHandle dependency = default)
    {
      // Fused into ComputeRegionGasDiffusion so FaceTotalGasFlux and FaceTotalHeatCapFlux are
      // accumulated while each gas's flux row is still hot in L1 cache.
      return dependency;
    }

    public JobHandle DoAccumulateFlux(float timeStep, JobHandle dependency = default)
    {
      var job = new AccumulateRegionDiffusionFlux
      {
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceGasFlux = State.RegionFaceBuffer.FaceGasFlux,
        FaceTotalGasFlux = State.RegionFaceBuffer.FaceTotalGasFlux,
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
        GasPresentMask = manager.RegionPhysics.GasPresentMaskForJobs,
        TimeStep = timeStep,
        FacePortDepthA = State.RegionFaceBuffer.FacePortDepthA,
        FacePortDepthB = State.RegionFaceBuffer.FacePortDepthB,
        FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,
        FaceMaxPumpPowerW = State.RegionFaceBuffer.FaceMaxPumpPowerW,
        FaceRegulatorKpa = State.RegionFaceBuffer.FaceRegulatorKpa,
        FaceRegulatorMode = State.RegionFaceBuffer.FaceRegulatorMode,
        ClearDiagnostics = true,
        SkipCondensed = true,
        PendingGasDelta = State.RegionGasComposition.PendinguMolesDelta,
        PendingLiquidDelta = State.LiquidComposition.PendinguMolesDelta,
        PendingSolidDelta = State.SolidComposition.PendinguMolesDelta,
        BoundaryFluxUMoles = State.RegionGasComposition.BoundaryFluxUMoles,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        FaceStride = State.RegionFaceBuffer.FaceStride,
        FaceCount = State.RegionFaceBuffer.TotalFaceCount,
        SentinelIndex = State.SentinelRegionIndex
      };
      var gasHandle = job.ScheduleOrRun(State.GasCount, 4, dependency);

      var condensedJob = new AccumulateCondensedFlux
      {
        Floodable = State.RegionPhysicsBuffer.Floodable,
        MolarMass = manager.GasRegistry.GasData.MolarMass,
        SentinelSubmerged = State.SentinelSubmerged,
        SentinelLiquidUMoles = State.AmbientEnvironment.LiquidUMolesInOneCell,
        SentinelLiquidDensityKgM3 = State.AmbientEnvironment.LiquidDensityKgM3,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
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
        FacePortDepthA = State.RegionFaceBuffer.FacePortDepthA,
        FacePortDepthB = State.RegionFaceBuffer.FacePortDepthB,
        FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,
        FaceMaxPumpPowerW = State.RegionFaceBuffer.FaceMaxPumpPowerW,
        FaceRegulatorKpa = State.RegionFaceBuffer.FaceRegulatorKpa,
        FaceRegulatorMode = State.RegionFaceBuffer.FaceRegulatorMode,
        ClearDiagnostics = true,
        PendingLiquidDelta = State.LiquidComposition.PendinguMolesDelta,
        PendingSolidDelta = State.SolidComposition.PendinguMolesDelta,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        FaceCount = State.RegionFaceBuffer.TotalFaceCount,
        SentinelIndex = State.SentinelRegionIndex
      };
      condensedJob.FaceTotalGasFlux = State.RegionFaceBuffer.FaceTotalGasFlux;
      var condensedHandle = condensedJob.ScheduleOrRun(dependency);
      var handle = JobHandle.CombineDependencies(gasHandle, condensedHandle);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoApplyConservativeFlux(JobHandle dependency = default)
    {
      var job = new ApplyConservativeRegionFlux
      {
        PendingGasDelta = State.RegionGasComposition.PendinguMolesDelta,
        PendingLiquidDelta = State.LiquidComposition.PendinguMolesDelta,
        PendingSolidDelta = State.SolidComposition.PendinguMolesDelta,
        uMoles = State.RegionGasComposition.uMoles,
        LiquidUMoles = State.LiquidComposition.uMoles,
        SolidUMoles = State.SolidComposition.uMoles,
        RegionNetFlux = State.RegionGasComposition.RegionNetFlux,
        PendingCondensedHeatJ = State.RegionPhysicsBuffer.PendingCondensedHeatJ,
        PendingCondensedArrivingJK = State.RegionPhysicsBuffer.PendingCondensedArrivingJK,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        TotalUMolesSnapshot = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        PendingCondensedCapacityDeltaJK = State.RegionPhysicsBuffer.PendingCondensedCapacityDeltaJK,
        ActiveTicks = State.RegionStates.ActiveTicks,
        HysteresisTicks = 10,
        // Matches PressureDirtyThreshold (0.001 kPa) as a fraction of atmospheric.
        WakeMassFraction = 1e-5f,
        CondensableGasIndices = manager.GasRegistry.GasData.CondensableGasIndices,
        CondensableGasCount = manager.GasRegistry.GasData.CondensableGasCount,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        GasPresentMask = manager.RegionPhysics.GasPresentMaskForJobs,
      };

      // Every region that can hold gas, not the active list Ã¢â‚¬â€ see ApplyConservativeRegionFlux docs.
      // The sentinel is excluded: it is never written by accumulation.
      var handle = job.ScheduleOrRunBatch(State.LiveRegionEnd, ApplyConservativeRegionFlux.MaxBatch, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    /// <summary>Convective counterflow between the gas of neighbouring static regions.</summary>
    public JobHandle DoThermalFlux(float timeStep, JobHandle dependency = default)
    {
      var computeJob = new ComputeFaceThermalFlux
      {
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceGasPermeability = State.RegionFaceBuffer.FaceGasPermeability,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceFanSpeed = State.RegionFaceBuffer.FaceFanSpeed,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        RegionJetStirringUMolPerS = State.RegionFaceBuffer.RegionJetStirringUMolPerS,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        SentinelCellVolume = AtmosphereGrid.DefaultCellVolume,
        FaceThermalFlux = State.RegionFaceBuffer.FaceThermalFlux,
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
      };

      int faceCount = State.RegionFaceBuffer.TotalFaceCount;
      int phiCount = System.Math.Min(State.LiveRegionEnd, State.DynamicRegionPoolStart);
      EnsureCapacity(ref faceConductanceCache, faceCount);
      EnsureCapacity(ref regionPhiCache, phiCount);
      computeJob.FaceConductanceCache = faceConductanceCache;
      computeJob.RegionPhiCache = regionPhiCache;
      computeJob.PhiCacheCount = phiCount;

      computeJob.Pass = ComputeFaceThermalFlux.PassConductance;
      var conductanceHandle = computeJob.ScheduleOrRun(faceCount, 64, dependency);
      computeJob.Pass = ComputeFaceThermalFlux.PassStability;
      var stabilityHandle = computeJob.ScheduleOrRun(phiCount, 64, conductanceHandle);
      computeJob.Pass = ComputeFaceThermalFlux.PassFlux;
      var computeHandle = computeJob.ScheduleOrRun(faceCount, 64, stabilityHandle);

      var applyJob = new ApplyRegionThermalFlux
      {
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceThermalFlux = State.RegionFaceBuffer.FaceThermalFlux,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        GasHeatCarryJ = State.RegionPhysicsBuffer.GasHeatCarryJ,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        SentinelIndex = State.SentinelRegionIndex
      };

      var applyHandle = applyJob.ScheduleOrRun(State.RegionStates.ActiveIndices, 64, computeHandle);
      return AtmosphereManager.CompleteIfNeeded(applyHandle);
    }

    /// <summary>
    /// Solid conduction and radiation across static faces, applied to each side's shell Ã¢â‚¬â€ or its gas,
    /// where it has no shell or is the air side of a vessel wall.
    /// </summary>
    public JobHandle DoSolidThermalFlux(float timeStep, JobHandle dependency = default)
    {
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
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceThermalConductivity = State.RegionFaceBuffer.FaceThermalConductivity,
        FaceRadiativeConductivity = State.RegionFaceBuffer.FaceRadiativeConductivity,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        FaceType = State.RegionFaceBuffer.FaceType,
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        RadiatorSkyTemperatureK = State.RadiatorSkyTemperatureK,
        EnclosingFaceThermalFlux = State.RegionFaceBuffer.EnclosingFaceThermalFlux,
        FaceRadiativeFlux = State.RegionFaceBuffer.FaceRadiativeFlux
      };
      var solidHandle = solidJob.ScheduleOrRun(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);


      var applyJob = new ApplyEnclosingFaceThermalFlux
      {
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceType = State.RegionFaceBuffer.FaceType,
        EnclosingFaceThermalFlux = State.RegionFaceBuffer.EnclosingFaceThermalFlux,
        FaceRadiativeFlux = State.RegionFaceBuffer.FaceRadiativeFlux,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        GasHeatCarryJ = State.RegionPhysicsBuffer.GasHeatCarryJ,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        SentinelIndex = State.SentinelRegionIndex
      };

      var applyHandle = applyJob.ScheduleOrRun(State.RegionStates.ActiveIndices, 64, solidHandle);

      return AtmosphereManager.CompleteIfNeeded(applyHandle);
    }

    public JobHandle DoAdvectiveThermal(float timeStep, JobHandle dependency = default)
    {
      State.AdvectionStamp++;
      var job = new ApplyRegionAdvectiveThermal
      {
        AdvectedNetUMoles = State.RegionPhysicsBuffer.AdvectedNetUMoles,
        AdvectedNetStamp = State.RegionPhysicsBuffer.AdvectedNetStamp,
        Stamp = State.AdvectionStamp,
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceTotalGasFlux = State.RegionFaceBuffer.FaceTotalGasFlux,
        FaceTotalHeatCapFlux = State.RegionFaceBuffer.FaceTotalHeatCapFlux,
        TemperatureKSnapshot = State.RegionPhysicsBuffer.PreviousTemperatureK,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        GasHeatCarryJ = State.RegionPhysicsBuffer.GasHeatCarryJ,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        AdvectiveEnthalpyJoules = State.RegionPhysicsBuffer.AdvectiveEnthalpyJoules,
        FlowWorkJoules = State.RegionPhysicsBuffer.FlowWorkJoules,
        PumpWorkJoules = State.RegionPhysicsBuffer.PumpWorkJoules,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,

        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,
        FaceMaxPumpPowerW = State.RegionFaceBuffer.FaceMaxPumpPowerW,

        GasCount = State.GasCount,
        FaceStride = State.RegionFaceBuffer.FaceStride,
        SentinelIndex = State.SentinelRegionIndex,
        TimeStep = timeStep
      };

      var handle = job.ScheduleOrRun(State.RegionStates.ActiveIndices, 64, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    /// <summary>
    /// Surface-film exchange between each region's gas and its shell and internal mass. Face conduction
    /// and radiation into the shell run before this, in DoSolidThermalFlux.
    /// </summary>
    public JobHandle DoStructuralThermalPasses(float timeStep, JobHandle dependency = default)
    {
      var fusedJob = new ProcessStructureAndMassGasThermalExchange
      {
        PressureKpa = State.RegionGasComposition.PressureKpa,
        EnclosingThermalConductance = State.RegionPhysicsBuffer.EnclosingThermalConductance,
        InternalMassThermalConductance = State.RegionPhysicsBuffer.InternalMassThermalConductance,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        MixtureThermalConductivity = State.RegionPhysicsBuffer.MixtureThermalConductivity,
        MeanAirSpeedMS = State.RegionPhysicsBuffer.MeanAirSpeedMS,
        CondensedHeatCapacity = State.RegionPhysicsBuffer.CondensedHeatCapacity,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,
        InternalMassThermalCapacity = State.RegionPhysicsBuffer.InternalMassThermalCapacity,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        InternalMassTemperatureK = State.RegionPhysicsBuffer.InternalMassTemperatureK,
        EnclosingGasHeatFlux = State.RegionPhysicsBuffer.EnclosingGasHeatFlux,
        InternalMassGasHeatFlux = State.RegionPhysicsBuffer.InternalMassGasHeatFlux,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        TimeStep = timeStep,
        SentinelIndex = State.SentinelRegionIndex
      };
      var handle = fusedJob.ScheduleOrRun(State.RegionStates.ActiveIndices, 64, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }
  }
}
