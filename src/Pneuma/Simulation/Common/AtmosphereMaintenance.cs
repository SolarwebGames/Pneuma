using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Jobs.Sync;
using SolarWeb.Pneuma.Scheduling;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Simulation
{
  public class AtmosphereMaintenance
  {
    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    public AtmosphereMaintenance(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    /// <summary>
    /// Re-copies ambient gas to the sentinel region when the ambient atmosphere changes
    /// (e.g. season/biome update). Runs on the main thread; no job overhead needed for
    /// a single sentinel slot.
    /// </summary>
    public JobHandle DoSyncAmbientToGrid(JobHandle dependency = default)
    {
      dependency.Complete();
      var env = State.AmbientEnvironment;
      for (int g = 0; g < State.GasCount; g++)
      {
        var regionIndex = State.GetRegionUMoleIndex(g, State.SentinelRegionIndex);
        State.RegionGasComposition.uMoles[regionIndex] = env.uMolesInOneCell[g];
      }
      State.RegionGasComposition.TotalUMoles[State.SentinelRegionIndex] = env.TotalUMolesInOneCell;
      State.RegionGasComposition.PressureKpa[State.SentinelRegionIndex] = env.SentinelGasPressureKpa;
      State.RegionPhysicsBuffer.TemperatureK[State.SentinelRegionIndex] = env.TemperatureK;
      State.RegionPhysicsBuffer.EnclosingTemperatureK[State.SentinelRegionIndex] = env.TemperatureK;
      State.RegionPhysicsBuffer.InternalMassTemperatureK[State.SentinelRegionIndex] = env.TemperatureK;
      return default;
    }

    public JobHandle DoCalculateRoomTemperatureDeltas(JobHandle dependency = default)
    {
      // The deltas move vanilla's stored room temperature toward the room mean AggregateRoomData
      // reports, which is operative; measured in gas they would never settle and walk the stored value
      // by the gas-to-operative gap every sync.
      dependency = DoComputeOperativeTemperature(dependency);
      var handle = new CalculateRoomTemperatureDeltas
      {
        RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
        TemperatureK = State.RegionPhysicsBuffer.OperativeTemperatureK,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        RoomCurrentTemperatureK = State.RegionPhysicsBuffer.RoomCurrentTemperatureK,
        RegionRoomTempDeltas = State.RegionStates.RegionRoomTempDeltas,
        ActiveTicks = State.RegionStates.ActiveTicks,
        SentinelRegionIndex = State.SentinelRegionIndex,
        HysteresisTicks = 10
      }.ScheduleOrRun(State.SimRegionCount, 64, dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    /// <summary>
    /// Refills RegionPhysicsBuffer.OperativeTemperatureK for every slot from the current node
    /// temperatures. Cheap and stateless, so each reader (the danger scan, the room aggregation)
    /// calls it right before it reads rather than relying on a value left from an earlier stage.
    /// </summary>
    public JobHandle DoComputeOperativeTemperature(JobHandle dependency = default)
    {
      var phys = State.RegionPhysicsBuffer;
      var handle = new SolarWeb.Pneuma.Jobs.Thermal.ComputeOperativeTemperature
      {
        TemperatureK = phys.TemperatureK,
        PressureKpa = State.RegionGasComposition.PressureKpa,
        MixtureMolarCp = phys.MixtureMolarCp,
        MixtureThermalConductivity = phys.MixtureThermalConductivity,
        MeanAirSpeedMS = phys.MeanAirSpeedMS,
        EnclosingTemperatureK = phys.EnclosingTemperatureK,
        EnclosingThermalCapacity = phys.EnclosingThermalCapacity,
        EnclosingThermalConductance = phys.EnclosingThermalConductance,
        InternalMassTemperatureK = phys.InternalMassTemperatureK,
        InternalMassThermalCapacity = phys.InternalMassThermalCapacity,
        InternalMassThermalConductance = phys.InternalMassThermalConductance,
        SentinelIndex = State.SentinelRegionIndex,
        OperativeTemperatureK = phys.OperativeTemperatureK,
      }.ScheduleOrRun(phys.OperativeTemperatureK.Length, 256, dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }

    public JobHandle DoAggregateRoomData(JobHandle dependency = default)
    {
      // Room temperature is what the room's occupants feel (vanilla Room.Temperature reads it).
      dependency = DoComputeOperativeTemperature(dependency);
      var handle = new AggregateRoomData
      {
        RegionToRoomIndex = State.RegionStates.RegionToRoomIndex,
        RegionVolumes = State.RegionPhysicsBuffer.RegionVolumes,
        RegionPressureKpa = State.RegionGasComposition.PressureKpa,
        RegionTemperatureK = State.RegionPhysicsBuffer.OperativeTemperatureK,
        RegionRoomTempDeltas = State.RegionStates.RegionRoomTempDeltas,

        FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
        FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
        FaceMaxPressureDeltaKpa = State.RegionFaceBuffer.FaceMaxPressureDeltaKpa,

        RoomWeightedPressure = State.RegionStates.RoomWeightedPressure,
        RoomWeightedTemperature = State.RegionStates.RoomWeightedTemperature,
        RoomTotalVolume = State.RegionStates.RoomTotalVolume,
        RoomWeightedTempDelta = State.RegionStates.RoomWeightedTempDelta,
        RoomMinPressureRating = State.RegionStates.RoomMinPressureRating,
        RoomMaxCurrentDeltaP = State.RegionStates.RoomMaxCurrentDeltaP,

        SimRegionCount = State.SimRegionCount,
        TotalFaceCount = State.RegionFaceBuffer.TotalFaceCount,
        RoomCount = State.RegionStates.RoomCount,
        SentinelRegionIndex = State.SentinelRegionIndex
      }.ScheduleOrRun(dependency);

      return AtmosphereManager.CompleteIfNeeded(handle);
    }
  }
}
