using System;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Jobs.Environment;
using SolarWeb.Pneuma.Scheduling;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Simulation.Environment
{
  /// <summary>
  /// Maintains the map's active directional fan sources and projects their turbulent jets onto
  /// the world cell grid, static region faces, dynamic faces, and region airspeed buffers.
  ///
  /// Recomputes cell and static-face projections only when dirty (fan list changed, topology
  /// rebuilt, or wind-blocking walls/doors changed); dynamic faces are re-projected whenever live
  /// dynamic faces exist and at least one fan is active.
  /// </summary>
  public class FanJetFieldManager : IDisposable
  {
    public NativeList<FanSource> ActiveFans;
    public NativeArray<float2> CellFanVelocity;
    private NativeArray<ulong> touchedCells;
    public NativeArray<float2> RegionFanDriftVel;

    private readonly AtmosphereManager manager;
    private bool fieldDirty = true;
    private bool hadActiveFans = false;

    public bool IsInitialized => CellFanVelocity.IsCreated && ActiveFans.IsCreated && RegionFanDriftVel.IsCreated;
    public bool HasActiveFans => ActiveFans.IsCreated && ActiveFans.Length > 0;

    public FanJetFieldManager(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    public void Initialize()
    {
      int cellCount = manager.State.WorldCellCount;
      int regionStride = manager.State.RegionStride;

      if (RegionFanDriftVel.IsCreated) RegionFanDriftVel.Dispose();
      if (!ActiveFans.IsCreated) ActiveFans = new NativeList<FanSource>(16, Allocator.Persistent);

      AllocateCells(cellCount);
      RegionFanDriftVel = new NativeArray<float2>(regionStride, Allocator.Persistent);
      fieldDirty = true;
    }

    /// <summary>The velocity field and its touched-cell bits always start zeroed together.</summary>
    private void AllocateCells(int cellCount)
    {
      if (CellFanVelocity.IsCreated) CellFanVelocity.Dispose();
      if (touchedCells.IsCreated) touchedCells.Dispose();
      CellFanVelocity = new NativeArray<float2>(cellCount, Allocator.Persistent);
      touchedCells = new NativeArray<ulong>((cellCount + 63) >> 6, Allocator.Persistent);
    }

    public void OnGridRebuilt()
    {
      int cellCount = manager.State.WorldCellCount;
      int regionStride = manager.State.RegionStride;
      if (!CellFanVelocity.IsCreated || CellFanVelocity.Length != cellCount)
      {
        AllocateCells(cellCount);
      }
      if (!RegionFanDriftVel.IsCreated || RegionFanDriftVel.Length != regionStride)
      {
        if (RegionFanDriftVel.IsCreated) RegionFanDriftVel.Dispose();
        RegionFanDriftVel = new NativeArray<float2>(regionStride, Allocator.Persistent);
      }
      if (!ActiveFans.IsCreated) ActiveFans = new NativeList<FanSource>(16, Allocator.Persistent);
      fieldDirty = true;
    }

    /// <summary>Replaces the active fan list and marks the jet field dirty.</summary>
    public void SetFans(ReadOnlySpan<FanSource> fans)
    {
      if (!ActiveFans.IsCreated) ActiveFans = new NativeList<FanSource>(Math.Max(16, fans.Length), Allocator.Persistent);
      ActiveFans.Clear();
      for (int i = 0; i < fans.Length; i++)
      {
        ActiveFans.Add(fans[i]);
      }
      fieldDirty = true;
    }

    /// <summary>Convenience overload for tests and single-fan callers.</summary>
    public void AddFan(FanSource fan)
    {
      if (!ActiveFans.IsCreated) ActiveFans = new NativeList<FanSource>(16, Allocator.Persistent);
      ActiveFans.Add(fan);
      fieldDirty = true;
    }

    public void ClearFans()
    {
      if (ActiveFans.IsCreated) ActiveFans.Clear();
      fieldDirty = true;
    }

    public void MarkDirty() => fieldDirty = true;

    public JobHandle UpdateFanField(JobHandle dependency)
    {
      if (!IsInitialized) return dependency;

      bool hasFans = ActiveFans.Length > 0;
      if (!hasFans && !hadActiveFans && !fieldDirty) return dependency;

      var state = manager.State;
      JobHandle handle = dependency;

      // Always recompute when dirty or when active fans exist (pressure at fan origin can change
      // e.g. depressurization to vacuum, so re-evaluating is cheap and guarantees vacuum safety).
      if (fieldDirty || hasFans || hadActiveFans)
      {
        fieldDirty = false;
        hadActiveFans = hasFans;

        var cellJob = new ComputeCellFanVelocityJob
        {
          ActiveFans = ActiveFans.AsArray(),
          BlocksWind = manager.WindMap.BlocksWind,
          CellGasPermeability = state.TopologyBuffer.CellGasPermeability,
          WorldToRegionIndex = state.GridLookups.WorldToRegionIndex,
          PressureKpa = state.RegionGasComposition.PressureKpa,
          RegionVolumes = state.RegionPhysicsBuffer.RegionVolumes,
          CellFanVelocity = CellFanVelocity,
          TouchedCells = touchedCells,
          RegionFanDriftVel = RegionFanDriftVel,
          MapWidth = state.MapWidth,
          MapHeight = state.MapHeight,
          LiveRegionEnd = state.LiveRegionEnd,
          SentinelRegionIndex = state.SentinelRegionIndex
        };
        handle = cellJob.ScheduleOrRun(handle);

        var staticFacesJob = new ProjectFanVelocityToFacesJob
        {
          FaceRegionA = state.RegionFaceBuffer.FaceRegionA,
          FaceRegionB = state.RegionFaceBuffer.FaceRegionB,
          FaceType = state.RegionFaceBuffer.FaceType,
          RegionFaceToCellOffsets = state.RegionFaceBuffer.RegionFaceToCellOffsets,
          RegionFaceToCellCounts = state.RegionFaceBuffer.RegionFaceToCellCounts,
          RegionFaceToCellSimA = state.RegionFaceBuffer.RegionFaceToCellSimA,
          RegionFaceToCellSimB = state.RegionFaceBuffer.RegionFaceToCellSimB,
          SimToWorldIndex = state.GridLookups.SimToWorldIndex,
          FaceDirection = state.RegionFaceBuffer.FaceDirection,
          CellFanVelocity = CellFanVelocity,
          RegionFanDriftVel = RegionFanDriftVel,
          SentinelCellIndex = state.SentinelCellIndex,
          FaceFanVelocityNormal = state.RegionFaceBuffer.FaceFanVelocityNormal,
          FaceFanSpeed = state.RegionFaceBuffer.FaceFanSpeed
        };
        handle = staticFacesJob.ScheduleOrRun(state.RegionFaceBuffer.TotalFaceCount, 64, handle);

        var regionSpeedJob = new AggregateRegionAirSpeedJob
        {
          CellFanVelocity = CellFanVelocity,
          TouchedCells = touchedCells,
          WorldToRegionIndex = state.GridLookups.WorldToRegionIndex,
          RegionVolumes = state.RegionPhysicsBuffer.RegionVolumes,
          RegionMeanAirSpeedMS = state.RegionPhysicsBuffer.MeanAirSpeedMS,
          LiveRegionEnd = state.LiveRegionEnd,
          SentinelRegionIndex = state.SentinelRegionIndex
        };
        handle = regionSpeedJob.ScheduleOrRun(handle);
      }

      int dynFaceCount = state.DynamicFaces.RegionA.Length;
      if (dynFaceCount > 0 && (hasFans || hadActiveFans))
      {
        var dynFacesJob = new ProjectFanVelocityToDynamicFacesJob
        {
          FaceRegionA = state.DynamicFaces.RegionA.AsArray(),
          FaceRegionB = state.DynamicFaces.RegionB.AsArray(),
          FaceType = state.DynamicFaces.Type.AsArray(),
          FaceSourceEdge = state.DynamicFaces.SourceEdge.AsArray(),
          CellFaceCellA = state.GridLookups.CellFaceCellA,
          CellFaceCellB = state.GridLookups.CellFaceCellB,
          CellFaceDirection = state.GridLookups.CellFaceDirection,
          SimToWorldIndex = state.GridLookups.SimToWorldIndex,
          CellFanVelocity = CellFanVelocity,
          RegionFanDriftVel = RegionFanDriftVel,
          SentinelCellIndex = state.SentinelCellIndex,
          FaceFanVelocityNormal = state.DynamicFaces.FanVelocityNormal.AsArray(),
          FaceFanSpeed = state.DynamicFaces.FanSpeed.AsArray()
        };
        handle = dynFacesJob.ScheduleOrRun(dynFaceCount, 64, handle);
      }

      return handle;
    }

    public void Dispose()
    {
      if (ActiveFans.IsCreated) ActiveFans.Dispose();
      if (CellFanVelocity.IsCreated) CellFanVelocity.Dispose();
      if (touchedCells.IsCreated) touchedCells.Dispose();
      if (RegionFanDriftVel.IsCreated) RegionFanDriftVel.Dispose();
    }
  }
}
