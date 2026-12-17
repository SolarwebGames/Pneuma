using System;
using SolarWeb.Pneuma.Scheduling;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Jobs.Plants;

namespace SolarWeb.Pneuma.Simulation
{
  public class PlantAtmosphereSimulator : IDisposable
  {
    private readonly AtmosphereManager manager;

    // Persistent scratch buffers reused across ticks so LimitPlantFlux does not allocate and
    // zero ~750 KB of TempJob memory every tick.
    private NativeArray<float> groupFluxScales;
    private NativeArray<double> demandBuffer;
    private NativeList<int> touchedDemandIndices;

    public PlantAtmosphereSimulator(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public JobHandle DoUpdate(float timeStep, JobHandle dependency)
    {
      var state = manager.State;
      var registry = state.PlantMetabolismRegistry;
      var population = state.RegionPlantPopulation;
      var plantStates = state.RegionPlantStates;
      var gasData = manager.GasRegistry.GasData;

      int groupCount = population.ProfileIdx.Length;
      if (groupCount == 0) return dependency;

      EnsureScratchBuffers(groupCount, state.GasCount * state.RegionStride);

      var evalJob = new EvaluatePlantAtmosphere
      {
        TimeStep = timeStep,
        GasCount = state.GasCount,
        SentinelRegionIndex = state.SentinelRegionIndex,
        RegionStride = state.RegionStride,
        MaxReagentsPerProfile = PlantMetabolismRegistry.MaxReagentsPerProfile,

        PerProfileCorrosiveness = registry.EffectiveCorrosiveness,
        PerProfileBioInterference = registry.EffectiveBioInterference,
        IonizingPotential = gasData.IonizingPotential,

        InputGasIds = registry.InputGasIds,
        InputMinPressuresPa = registry.InputMinPressuresPa,
        InputGrowthBonus = registry.InputGrowthBonus,
        InputIsRoot = registry.InputIsRoot,
        InputCounts = registry.InputCounts,

        RadiationAffinity = registry.RadiationAffinity,
        ChemicalTolerance = registry.ChemicalTolerance,
        ReactionRateUMolPerSecond = registry.ReactionRateUMolPerSecond,
        RespirationFraction = registry.RespirationFraction,

        GroupProfileIdx = population.ProfileIdx.AsArray(),
        GroupLeafRegionIdx = population.LeafRegionIdx.AsArray(),
        GroupRootInRegionIdx = population.RootInRegionIdx.AsArray(),
        GroupRootOutRegionIdx = population.RootOutRegionIdx.AsArray(),
        GroupCountMature = population.CountMature.AsArray(),
        GroupCountGrowing = population.CountGrowing.AsArray(),
        GroupCountSowing = population.CountSowing.AsArray(),
        GroupSumGrowthRate = population.SumGrowthRate.AsArray(),
        GroupSumBiomass = population.SumBiomass.AsArray(),
        GroupSumGrowthFertile = population.SumGrowthFertile.IsCreated ? population.SumGrowthFertile.AsArray() : default,
        GroupSumGrowthFixed = population.SumGrowthFixed.IsCreated ? population.SumGrowthFixed.AsArray() : default,
        StarvationThreshold = registry.StarvationThreshold,
        SaltThresholdMolality = registry.SaltThresholdMolality,
        SaltSlopePerMolality = registry.SaltSlopePerMolality,
        SaltBurnDamagePerTick = registry.SaltBurnDamagePerTick,

        GroupEfficiency = plantStates.Efficiency.AsArray(),
        GroupChemicalStress = plantStates.ChemicalStress.AsArray(),
        GroupRadiologicalStress = plantStates.RadiologicalStress.AsArray(),
        GroupFluxScale = groupFluxScales,

        RegionUMoles = state.RegionGasComposition.uMoles,
        RegionTotalUMoles = state.RegionGasComposition.TotalUMoles,
        RegionPressureKpa = state.RegionGasComposition.PressureKpa,
        RegionLiquidUMoles = state.LiquidComposition.uMoles,
        GasSolubility = gasData.Solubility,
        GasHenrySolubility = gasData.HenrySolubility,
        GasMolarMass = gasData.MolarMass
      };

      var evalHandle = evalJob.ScheduleOrRun(groupCount, 64, dependency);

      var limitJob = new LimitPlantFlux
      {
        GroupCount = groupCount,
        RegionStride = state.RegionStride,
        SentinelRegionIndex = state.SentinelRegionIndex,
        MaxReagentsPerProfile = PlantMetabolismRegistry.MaxReagentsPerProfile,

        InputGasIds = registry.InputGasIds,
        InputMolarRatios = registry.InputMolarRatios,
        InputIsRoot = registry.InputIsRoot,
        InputGrowthBonus = registry.InputGrowthBonus,
        InputCounts = registry.InputCounts,

        OutputGasIds = registry.OutputGasIds,
        OutputMolarRatios = registry.OutputMolarRatios,
        OutputIsRoot = registry.OutputIsRoot,
        OutputIsTranspired = registry.OutputIsTranspired,
        OutputCounts = registry.OutputCounts,

        GroupProfileIdx = population.ProfileIdx.AsArray(),
        GroupLeafRegionIdx = population.LeafRegionIdx.AsArray(),
        GroupRootInRegionIdx = population.RootInRegionIdx.AsArray(),

        RegionUMoles = state.RegionGasComposition.uMoles,
        RegionLiquidUMoles = state.LiquidComposition.uMoles,

        GroupFluxScale = groupFluxScales,
        GroupEfficiency = plantStates.Efficiency.AsArray(),
        Demand = demandBuffer,
        TouchedIndices = touchedDemandIndices
      };
      evalHandle = limitJob.ScheduleOrRun(evalHandle);

      JobHandle accHandle;
      if (groupCount <= 512)
      {
        accHandle = new AccumulatePlantFluxDirect
        {
          GroupCount = groupCount,
          SentinelRegionIndex = state.SentinelRegionIndex,
          RegionStride = state.RegionStride,
          MaxReagentsPerProfile = PlantMetabolismRegistry.MaxReagentsPerProfile,

          InputGasIds = registry.InputGasIds,
          InputMolarRatios = registry.InputMolarRatios,
          InputIsRoot = registry.InputIsRoot,
          InputCounts = registry.InputCounts,

          OutputGasIds = registry.OutputGasIds,
          OutputMolarRatios = registry.OutputMolarRatios,
          OutputIsRoot = registry.OutputIsRoot,
          OutputIsTranspired = registry.OutputIsTranspired,
          OutputCounts = registry.OutputCounts,

          GroupProfileIdx = population.ProfileIdx.AsArray(),
          GroupLeafRegionIdx = population.LeafRegionIdx.AsArray(),
          GroupRootInRegionIdx = population.RootInRegionIdx.AsArray(),
          GroupRootOutRegionIdx = population.RootOutRegionIdx.AsArray(),

          GroupFluxScale = groupFluxScales,
          FluxAccumulator = state.RegionGasComposition.PlantNetFlux
        }.ScheduleOrRun(evalHandle);
      }
      else
      {
        var accJob = new AccumulatePlantFlux
        {
          GroupCount = groupCount,
          SentinelRegionIndex = state.SentinelRegionIndex,
          RegionStride = state.RegionStride,
          MaxReagentsPerProfile = PlantMetabolismRegistry.MaxReagentsPerProfile,

          InputGasIds = registry.InputGasIds,
          InputMolarRatios = registry.InputMolarRatios,
          InputIsRoot = registry.InputIsRoot,
          InputCounts = registry.InputCounts,

          OutputGasIds = registry.OutputGasIds,
          OutputMolarRatios = registry.OutputMolarRatios,
          OutputIsRoot = registry.OutputIsRoot,
          OutputIsTranspired = registry.OutputIsTranspired,
          OutputCounts = registry.OutputCounts,

          GroupProfileIdx = population.ProfileIdx.AsArray(),
          GroupLeafRegionIdx = population.LeafRegionIdx.AsArray(),
          GroupRootInRegionIdx = population.RootInRegionIdx.AsArray(),
          GroupRootOutRegionIdx = population.RootOutRegionIdx.AsArray(),

          GroupFluxScale = groupFluxScales,
          FluxAccumulator = state.RegionGasComposition.PlantNetFlux
        };
        accHandle = accJob.ScheduleOrRun(state.GasCount, math.max(1, state.GasCount / 8), evalHandle);
      }

      var applyJob = new ApplyPlantFlux
      {
        RegionStride = state.RegionStride,
        LiveRegionEnd = state.LiveRegionEnd,
        SentinelRegionIndex = state.SentinelRegionIndex,

        PlantNetFlux = state.RegionGasComposition.PlantNetFlux,
        RegionUMoles = state.RegionGasComposition.uMoles,
        RegionLiquidUMoles = state.LiquidComposition.uMoles,
        TranspiredGasMask = registry.TranspiredGasMask,

        TemperatureK = state.RegionPhysicsBuffer.TemperatureK,
        TotalUMoles = state.RegionGasComposition.TotalUMoles,
        PressureKpa = state.RegionGasComposition.PressureKpa,
        RegionVolumes = state.RegionPhysicsBuffer.RegionVolumes,
        MixtureMolarCp = state.RegionPhysicsBuffer.MixtureMolarCp,
        CondensedHeatCapacity = state.RegionPhysicsBuffer.CondensedHeatCapacity,
        AntoineA = gasData.AntoineA,
        AntoineB = gasData.AntoineB,
        AntoineC = gasData.AntoineC,
        VaporLatentReferenceK = gasData.VaporLatentReferenceK,
        MolarHeatCapacityCv = gasData.MolarHeatCapacityCv,
        CondensedMolarHeatCapacity = gasData.CondensedMolarHeatCapacity
      };

      return applyJob.ScheduleOrRun(state.GasCount, math.max(1, state.GasCount / 8), accHandle);
    }

    private void EnsureScratchBuffers(int groupCount, int demandSize)
    {
      if (!groupFluxScales.IsCreated || groupFluxScales.Length < groupCount)
      {
        if (groupFluxScales.IsCreated) groupFluxScales.Dispose();
        groupFluxScales = new NativeArray<float>(math.max(groupCount, 64), Allocator.Persistent);
      }

      if (!demandBuffer.IsCreated || demandBuffer.Length < demandSize)
      {
        if (demandBuffer.IsCreated) demandBuffer.Dispose();
        demandBuffer = new NativeArray<double>(demandSize, Allocator.Persistent);
      }

      if (!touchedDemandIndices.IsCreated)
        touchedDemandIndices = new NativeList<int>(math.max(groupCount * 4, 64), Allocator.Persistent);
    }

    public void Dispose()
    {
      if (groupFluxScales.IsCreated) groupFluxScales.Dispose();
      if (demandBuffer.IsCreated) demandBuffer.Dispose();
      if (touchedDemandIndices.IsCreated) touchedDemandIndices.Dispose();
    }
  }
}
