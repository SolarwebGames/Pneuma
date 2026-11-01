using SolarWeb.Pneuma.Grid;
using Unity.Jobs;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.Jobs.Thermal;
using SolarWeb.Pneuma.Logging;

namespace SolarWeb.Pneuma.Simulation
{
  public class RegionDiffusion
  {
    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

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
        FaceRegulatorKpa = State.RegionFaceBuffer.FaceRegulatorKpa,

        FaceWindExposureX = State.RegionFaceBuffer.FaceWindExposureX,
        FaceWindExposureZ = State.RegionFaceBuffer.FaceWindExposureZ,
        WindVelocity = manager.WindVelocity,

        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        DynRegionFaceCount = State.DynamicRegions.FaceCount,
        DynamicRegionPoolStart = State.DynamicRegionPoolStart,
        SentinelRegionIndex = State.SentinelRegionIndex,

        RegionStride = State.RegionStride,
        FaceStride = State.RegionFaceBuffer.FaceStride,
        GasCount = State.GasCount,
        TimeStep = timeStep,
        SentinelCellVolume = AtmosphereGrid.DefaultCellVolume,
      };

      var handle = job.ScheduleBatch(State.RegionFaceBuffer.TotalFaceCount, ComputeRegionGasDiffusion.MaxBatch, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoSumTotalFlux(JobHandle dependency = default)
    {
      var job = new SumFaceTotalFlux
      {
        FaceGasFlux = State.RegionFaceBuffer.FaceGasFlux,
        FaceTotalGasFlux = State.RegionFaceBuffer.FaceTotalGasFlux,
        GasCount = State.GasCount,
        FaceStride = State.RegionFaceBuffer.FaceStride
      };

      var handle = job.Schedule(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoAccumulateFlux(JobHandle dependency = default)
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
      var handle = job.Schedule(State.GasCount, 8, dependency);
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
        ActiveTicks = State.RegionStates.ActiveTicks,
        HysteresisTicks = 10,
        CondensableGasIndices = manager.GasRegistry.GasData.CondensableGasIndices,
        CondensableGasCount = manager.GasRegistry.GasData.CondensableGasCount,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
      };

      // Every region that can hold gas, not the active list — see ApplyConservativeRegionFlux docs.
      // The sentinel is excluded: it is never written by accumulation.
      var handle = job.ScheduleBatch(State.LiveRegionEnd, ApplyConservativeRegionFlux.MaxBatch, dependency);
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
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        SentinelCellVolume = AtmosphereGrid.DefaultCellVolume,
        FaceThermalFlux = State.RegionFaceBuffer.FaceThermalFlux,
      };

      var computeHandle = computeJob.Schedule(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);

      var applyJob = new ApplyRegionThermalFlux
      {
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceThermalFlux = State.RegionFaceBuffer.FaceThermalFlux,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        SentinelIndex = State.SentinelRegionIndex
      };

      var applyHandle = applyJob.Schedule(State.RegionStates.ActiveIndices, 32, computeHandle);
      return AtmosphereManager.CompleteIfNeeded(applyHandle);
    }

    /// <summary>
    /// Solid conduction and radiation across static faces, applied to each side's shell — or its gas,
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
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        RegionPressureKpa = State.RegionGasComposition.PressureKpa,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceThermalConductivity = State.RegionFaceBuffer.FaceThermalConductivity,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        FaceType = State.RegionFaceBuffer.FaceType,
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        EnclosingFaceThermalFlux = State.RegionFaceBuffer.EnclosingFaceThermalFlux
      };
      var solidHandle = solidJob.Schedule(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);

      var radiativeJob = new ComputeFaceRadiativeFlux
      {
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceRadiativeConductivity = State.RegionFaceBuffer.FaceRadiativeConductivity,
        FaceSurfaceArea = State.RegionFaceBuffer.FaceSurfaceArea,
        TimeStep = timeStep,
        SentinelRegionIndex = State.SentinelRegionIndex,
        FaceRadiativeFlux = State.RegionFaceBuffer.FaceRadiativeFlux
      };
      var radiativeHandle = radiativeJob.Schedule(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);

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
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        SentinelIndex = State.SentinelRegionIndex
      };
      var applyHandle = applyJob.Schedule(State.RegionStates.ActiveIndices, 32,
          JobHandle.CombineDependencies(solidHandle, radiativeHandle));

      return AtmosphereManager.CompleteIfNeeded(applyHandle);
    }

    public JobHandle DoAdvectiveThermal(float timeStep, JobHandle dependency = default)
    {
      var job = new ApplyRegionAdvectiveThermal
      {
        RegionFaceOffsets = State.RegionFaceBuffer.RegionFaceOffsets,
        RegionFaceCounts = State.RegionFaceBuffer.RegionFaceCounts,
        RegionFaceIndices = State.RegionFaceBuffer.RegionFaceIndices,
        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceGasFlux = State.RegionFaceBuffer.FaceGasFlux,
        GasMolarHeatCapacityCp = manager.GasRegistry.GasData.MolarHeatCapacityCp,
        TemperatureKSnapshot = State.RegionPhysicsBuffer.PreviousTemperatureK,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        AdvectiveEnthalpyJoules = State.RegionPhysicsBuffer.AdvectiveEnthalpyJoules,
        FlowWorkJoules = State.RegionPhysicsBuffer.FlowWorkJoules,
        PumpWorkJoules = State.RegionPhysicsBuffer.PumpWorkJoules,

        FaceActivePumpRate = State.RegionFaceBuffer.FaceActivePumpRate,
        FaceFlowDirection = State.RegionFaceBuffer.FaceFlowDirection,
        FaceMaxPumpPressureKpa = State.RegionFaceBuffer.FaceMaxPumpPressureKpa,

        GasCount = State.GasCount,
        FaceStride = State.RegionFaceBuffer.FaceStride,
        SentinelIndex = State.SentinelRegionIndex,
        TimeStep = timeStep
      };

      var handle = job.Schedule(State.RegionStates.ActiveIndices, 32, dependency);
      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    /// <summary>
    /// Surface-film exchange between each region's gas and its shell and internal mass. Face conduction
    /// and radiation into the shell run before this, in DoSolidThermalFlux.
    /// </summary>
    public JobHandle DoStructuralThermalPasses(float timeStep, JobHandle dependency = default)
    {
      // 1. Compute gas-to-structure exchange (Both Enclosing and InternalMass)
      var computeExchJob = new ComputeStructureAndMassGasThermalExchange
      {
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        InternalMassTemperatureK = State.RegionPhysicsBuffer.InternalMassTemperatureK,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        EnclosingThermalConductance = State.RegionPhysicsBuffer.EnclosingThermalConductance,
        InternalMassThermalConductance = State.RegionPhysicsBuffer.InternalMassThermalConductance,
        TimeStep = timeStep,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        SentinelIndex = State.SentinelRegionIndex,
        EnclosingGasHeatFlux = State.RegionPhysicsBuffer.EnclosingGasHeatFlux,
        InternalMassGasHeatFlux = State.RegionPhysicsBuffer.InternalMassGasHeatFlux
      };
      var exchHandle = computeExchJob.Schedule(State.RegionStates.ActiveIndices, 32, dependency);

      // 2. Apply gas-to-structure exchange (Both Enclosing and InternalMass)
      var applyExchJob = new ApplyStructureAndMassGasThermalExchange
      {
        EnclosingGasHeatFlux = State.RegionPhysicsBuffer.EnclosingGasHeatFlux,
        InternalMassGasHeatFlux = State.RegionPhysicsBuffer.InternalMassGasHeatFlux,
        MixtureMolarCp = State.RegionPhysicsBuffer.MixtureMolarCp,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        EnclosingThermalCapacity = State.RegionPhysicsBuffer.EnclosingThermalCapacity,
        InternalMassThermalCapacity = State.RegionPhysicsBuffer.InternalMassThermalCapacity,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,
        EnclosingTemperatureK = State.RegionPhysicsBuffer.EnclosingTemperatureK,
        InternalMassTemperatureK = State.RegionPhysicsBuffer.InternalMassTemperatureK,
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        SentinelIndex = State.SentinelRegionIndex
      };
      var applyExchHandle = applyExchJob.Schedule(State.RegionStates.ActiveIndices, 32, exchHandle);

      return AtmosphereManager.CompleteIfNeeded(applyExchHandle);
    }
  }
}
