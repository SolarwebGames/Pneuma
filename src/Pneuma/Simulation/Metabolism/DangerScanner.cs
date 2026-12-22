using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Jobs.Metabolism;
using SolarWeb.Pneuma.Scheduling;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Simulation
{
  public class DangerScanner
  {
    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    public DangerScanner(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public JobHandle DoComputeDanger(JobHandle dependency = default, bool updateBiological = true)
    {
      // No early-out when no metabolism batch exists: the physical hazards (explosion risk, radiation,
      // corrosion) act on buildings too, and a map with nobody breathing on it still corrodes. With zero
      // batches the jobs only fill PhysicalHazardLevels; their per-batch loops run zero times.

      // Reset cell-level danger buffers before sync to prevent stale values from inactive cells persisting.
      manager.Metabolism.ClearCellDangerBuffers((int)System.Math.Min(int.MaxValue, (long)manager.Metabolism.PawnBatchCount * State.Stride + 1));

      var handle = new ComputeMetabolismDanger
      {
        ActiveRegionIndices = State.RegionStates.ActiveIndices.AsDeferredJobArray(),
        uMoles = State.RegionGasComposition.uMoles,
        TotalUMoles = State.RegionGasComposition.TotalUMoles,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        TemperatureK = State.RegionPhysicsBuffer.TemperatureK,

        LowerExplosiveLimit = manager.GasRegistry.GasData.LowerExplosiveLimit,
        UpperExplosiveLimit = manager.GasRegistry.GasData.UpperExplosiveLimit,
        OxidizingPotency = manager.GasRegistry.GasData.OxidizingPotency,
        Radioactivity = manager.GasRegistry.GasData.Radioactivity,
        Corrosiveness = manager.GasRegistry.GasData.Corrosiveness,
        MolarHeatCapacityCp = manager.GasRegistry.GasData.MolarHeatCapacityCp,
        FuelGasMask = manager.GasRegistry.GasData.FuelGasMask,

        BatchDangerSpecs = manager.Metabolism.BatchDangerSpecs,
        BatchGasDangerMatrix = manager.Metabolism.BatchGasDangerMatrix,
        BatchRelevantGasMasks = manager.Metabolism.BatchRelevantGasMasks,
        BatchRequiredGasMasks = manager.Metabolism.BatchRequiredGasMasks,
        DangerLevels = manager.Metabolism.DangerLevels,
        PhysicalHazardLevels = manager.Metabolism.PhysicalHazardLevels,

        BatchCount = manager.Metabolism.PawnBatchCount,
        GasCount = State.GasCount,
        RegionStride = State.RegionStride,
        SentinelRegionIndex = State.SentinelRegionIndex,
        UpdateBiological = updateBiological
      }.ScheduleOrRun(State.RegionStates.ActiveIndices, 64, dependency);

      // Map region-level danger results to cell-level buffers for UI and pathfinding
      var syncHandle = new SyncRegionDangerToCells
      {
        ActiveCellIndices = State.RegionStates.ActiveCellIndices.AsDeferredJobArray(),
        SimToWorldIndex = State.GridLookups.SimToWorldIndex,
        WorldToRegionIndex = State.GridLookups.WorldToRegionIndex,
        DangerLevels = manager.Metabolism.DangerLevels,
        PhysicalHazardLevels = manager.Metabolism.PhysicalHazardLevels,
        CellDangerLevels = manager.Metabolism.CellDangerLevels,
        CellPhysicalHazardLevels = manager.Metabolism.CellPhysicalHazardLevels,
        BatchCount = manager.Metabolism.PawnBatchCount,
        Stride = State.Stride,
        RegionStride = State.RegionStride,
        SentinelRegionIndex = State.SentinelRegionIndex,
        SentinelCellIndex = State.SentinelCellIndex
      }.ScheduleOrRun(State.RegionStates.ActiveCellIndices, 64, handle);

      return AtmosphereManager.CompleteIfNeeded(syncHandle);
    }
  }
}
