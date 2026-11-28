using SolarWeb.Pneuma.Scheduling;
using Unity.Jobs;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.Logging;

namespace SolarWeb.Pneuma.Simulation
{
  public class RegionOverpressure
  {
    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    public RegionOverpressure(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public JobHandle DoDetectOverpressure(JobHandle dependency = default)
    {
      JobHandle regionHandle = dependency;
      if (State.SimRegionCount > 0)
      {
        regionHandle = new DetectRegionOverpressure
        {
          PressureKpa = State.RegionGasComposition.PressureKpa,
          MaxPressureKpa = State.RegionPhysicsBuffer.MaxPressureKpa,
          OverpressureEvents = State.Events.OverpressureEvents.AsParallelWriter()
        }.ScheduleOrRun(State.RegionStates.ActiveIndices, 64, dependency);
      }

      JobHandle faceHandle = dependency;
      if (State.RegionFaceBuffer.TotalFaceCount > 0)
      {
        faceHandle = new DetectFaceOverpressure
        {
          FaceRegionA = State.RegionFaceBuffer.FaceRegionA,
          FaceRegionB = State.RegionFaceBuffer.FaceRegionB,
          PressureKpa = State.RegionGasComposition.PressureKpa,
          FaceMaxPressureDeltaKpa = State.RegionFaceBuffer.FaceMaxPressureDeltaKpa,
          SentinelRegionIndex = State.SentinelRegionIndex,
          OverpressureEvents = State.Events.OverpressureEvents.AsParallelWriter()
        }.ScheduleOrRun(State.RegionFaceBuffer.TotalFaceCount, 64, dependency);
      }

      return AtmosphereManager.CompleteIfNeeded(JobHandle.CombineDependencies(regionHandle, faceHandle));
    }
  }
}