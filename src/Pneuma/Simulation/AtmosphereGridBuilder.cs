using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Simulation
{
  public static class AtmosphereGridBuilder
  {
    public static AtmosphereGrid RebuildSimulation(SimulationConfig config, GasRegistry gasRegistry, AtmosphereGrid? oldGrid = null, List<CellState>? savedStates = null, GridStateSnapshot? snapshot = null)
    {
      config.Ambient.Bake(gasRegistry);

      // Total region slots = static + dynamic pool + 1 sentinel
      int totalRegions = config.RegionCount + AtmosphereGrid.MaxDynRegions;

      AtmosphereGrid newGrid = new()
      {
        MapWidth = config.MapWidth,
        MapHeight = config.MapHeight,
        WorldCellCount = config.MapWidth * config.MapHeight,
        GasCount = config.Gases.Length,
        AmbientEnvironment = config.Ambient,
        SimCellCount = config.CellCount,
        SimRegionCount = config.RegionCount,
        DynamicRegionPoolStart = config.RegionCount,
        DynRegionCount = 0,
        SentinelRegionIndex = totalRegions, // = DynamicRegionPoolStart + MaxDynRegions
      };

      newGrid.GasLiquidMolarVolume = new float[newGrid.GasCount];
      for (int g = 0; g < newGrid.GasCount && g < gasRegistry.GasData.LiquidMolarVolume.Length; g++)
        newGrid.GasLiquidMolarVolume[g] = gasRegistry.GasData.LiquidMolarVolume[g];
      newGrid.GasSolidMolarVolume = new float[newGrid.GasCount];
      for (int g = 0; g < newGrid.GasCount && g < gasRegistry.GasData.SolidMolarVolume.Length; g++)
        newGrid.GasSolidMolarVolume[g] = gasRegistry.GasData.SolidMolarVolume[g];

      newGrid.Stride = (newGrid.SimCellCount + 1 + 15) & ~15;
      newGrid.RegionStride = (totalRegions + 1 + 15) & ~15; // includes sentinel

      int totalCellPairCount = config.RegionFaceCellSimA?.Count ?? 0;
      AllocateGridArrays(newGrid, config, config.RegionFaces.Count, totalCellPairCount);

      ExternalEnvironment.CopyToGrid(newGrid.AmbientEnvironment, newGrid, gasRegistry);

      // Build per-region face adjacency (static faces only; dynamic faces are in NativeLists)
      int[] tempRegionCounts = new int[newGrid.RegionStride];
      for (int f = 0; f < config.RegionFaces.Count; f++)
      {
        int a = config.RegionFaces[f].RegionA;
        int b = config.RegionFaces[f].RegionB;

        if (a >= 0 && a < newGrid.RegionStride)
          tempRegionCounts[a]++;

        if (b >= 0 && b < newGrid.RegionStride && b != newGrid.SentinelRegionIndex)
          tempRegionCounts[b]++;
      }

      int currentRegOffset = 0;
      for (int i = 0; i < newGrid.RegionStride; i++)
      {
        newGrid.RegionFaceBuffer.RegionFaceOffsets[i] = currentRegOffset;
        newGrid.RegionFaceBuffer.RegionFaceCounts[i] = 0;
        currentRegOffset += tempRegionCounts[i];
      }

      for (int f = 0; f < config.RegionFaces.Count; f++)
      {
        int a = config.RegionFaces[f].RegionA;
        int b = config.RegionFaces[f].RegionB;

        if (a >= 0 && a < newGrid.RegionStride)
        {
          int offsetA = newGrid.RegionFaceBuffer.RegionFaceOffsets[a];
          int indexInRegA = newGrid.RegionFaceBuffer.RegionFaceCounts[a]++;
          newGrid.RegionFaceBuffer.RegionFaceIndices[offsetA + indexInRegA] = f;
        }

        if (b >= 0 && b < newGrid.RegionStride && b != newGrid.SentinelRegionIndex)
        {
          int offsetB = newGrid.RegionFaceBuffer.RegionFaceOffsets[b];
          int indexInRegB = newGrid.RegionFaceBuffer.RegionFaceCounts[b]++;
          newGrid.RegionFaceBuffer.RegionFaceIndices[offsetB + indexInRegB] = f;
        }
      }

      for (int i = 0; i < newGrid.WorldCellCount; i++)
      {
        newGrid.GridLookups.WorldToSimIndex[i] = newGrid.SentinelCellIndex;
        newGrid.GridLookups.WorldToRegionIndex[i] = newGrid.SentinelRegionIndex;
        newGrid.WorldPhysicsBuffer.CellVolumes[i] = AtmosphereGrid.DefaultCellVolume;
      }

      if (config.CellThermalConductivity != null)
      {
        int n = newGrid.WorldCellCount;
        var topo = newGrid.TopologyBuffer;
        NativeArray<float>.Copy(config.CellThermalConductivity, topo.CellThermalConductivity, n);
        NativeArray<float>.Copy(config.CellThermalCapacity, topo.CellThermalCapacity, n);
        NativeArray<float>.Copy(config.CellStructuralConductance, topo.CellStructuralConductance, n);
        NativeArray<float>.Copy(config.CellGasPermeability, topo.CellGasPermeability, n);
        NativeArray<float>.Copy(config.CellFlowArea, topo.CellFlowArea, n);
        NativeArray<float>.Copy(config.CellMaxPressureDeltaKpa, topo.CellMaxPressureDeltaKpa, n);
        NativeArray<float>.Copy(config.CellMinColDia, topo.CellMinColDia, n);
        NativeArray<float>.Copy(config.CellMaxColDia, topo.CellMaxColDia, n);
        NativeArray<float>.Copy(config.CellPumpRate, topo.CellPumpRate, n);
        if (config.CellPumpPowerW != null) NativeArray<float>.Copy(config.CellPumpPowerW, topo.CellPumpPowerW, n);
        if (config.CellPumpMaxHeadKpa != null) NativeArray<float>.Copy(config.CellPumpMaxHeadKpa, topo.CellPumpMaxHeadKpa, n);
        NativeArray<sbyte>.Copy(config.CellFlowDirX, topo.CellFlowDirX, n);
        NativeArray<sbyte>.Copy(config.CellFlowDirZ, topo.CellFlowDirZ, n);
        NativeArray<byte>.Copy(config.CellFlags, topo.CellFlags, n);
        NativeArray<float>.Copy(config.CellTopPermeability, topo.CellTopPermeability, n);
        NativeArray<float>.Copy(config.CellTopConductivity, topo.CellTopConductivity, n);
        NativeArray<float>.Copy(config.CellBottomPermeability, topo.CellBottomPermeability, n);
        NativeArray<float>.Copy(config.CellBottomConductivity, topo.CellBottomConductivity, n);

        if (config.CellTopRadiativeConductivity != null)
          NativeArray<float>.Copy(config.CellTopRadiativeConductivity, topo.CellTopRadiativeConductivity, n);
        if (config.CellBottomRadiativeConductivity != null)
          NativeArray<float>.Copy(config.CellBottomRadiativeConductivity, topo.CellBottomRadiativeConductivity, n);

        if (config.CellTopMaxPressureDeltaKpa != null)
          NativeArray<float>.Copy(config.CellTopMaxPressureDeltaKpa, topo.CellTopMaxPressureDeltaKpa, n);
        else
          for (int i = 0; i < n; i++) topo.CellTopMaxPressureDeltaKpa[i] = float.MaxValue;

        if (config.CellBottomMaxPressureDeltaKpa != null)
          NativeArray<float>.Copy(config.CellBottomMaxPressureDeltaKpa, topo.CellBottomMaxPressureDeltaKpa, n);
        else
          for (int i = 0; i < n; i++) topo.CellBottomMaxPressureDeltaKpa[i] = float.MaxValue;

        if (config.CellTopCapacity != null)
          NativeArray<float>.Copy(config.CellTopCapacity, topo.CellTopCapacity, n);
        if (config.CellBottomCapacity != null)
          NativeArray<float>.Copy(config.CellBottomCapacity, topo.CellBottomCapacity, n);
        if (config.CellRadiativeConductivity != null)
          NativeArray<float>.Copy(config.CellRadiativeConductivity, topo.CellRadiativeConductivity, n);
      }

      if (config.LinkOffsets != null)
      {
        for (int i = 0; i < config.LinkOffsets.Count; i++)
          newGrid.TopologyBuffer.FaceLinkOffsets[i] = config.LinkOffsets[i];
        for (int i = 0; i < config.LinkCounts.Count; i++)
          newGrid.TopologyBuffer.FaceLinkCounts[i] = config.LinkCounts[i];
        for (int i = 0; i < config.LinkStartWorldIndices.Count; i++)
          newGrid.TopologyBuffer.FaceLinkWorldStart[i] = config.LinkStartWorldIndices[i];
        for (int i = 0; i < config.LinkDirections.Count; i++)
          newGrid.TopologyBuffer.FaceLinkDirection[i] = config.LinkDirections[i];
      }

      for (int i = 0; i < config.RegionCount; i++)
      {
        var regionData = config.RegionData[i];
        newGrid.RegionPhysicsBuffer.TemperatureK[i] = regionData.TemperatureK;

        float et = (regionData.EnclosingTemperatureK > 1f) ? regionData.EnclosingTemperatureK : regionData.TemperatureK;
        newGrid.RegionPhysicsBuffer.EnclosingTemperatureK[i] = et;

        float it = (regionData.InternalMassTemperatureK > 1f) ? regionData.InternalMassTemperatureK : regionData.TemperatureK;
        newGrid.RegionPhysicsBuffer.InternalMassTemperatureK[i] = it;

        newGrid.RegionPhysicsBuffer.MaxPressureKpa[i] = regionData.MaxPressureKpa;
        newGrid.RegionPhysicsBuffer.PreviousTemperatureK[i] = regionData.TemperatureK;
        newGrid.RegionStates.RegionToRoomID[i] = regionData.RoomID;
        newGrid.RegionPhysicsBuffer.SettledCondensate[i] = regionData.SettledCondensate ? (byte)1 : (byte)0;
        newGrid.RegionPhysicsBuffer.Floodable[i] = regionData.Floodable ? (byte)1 : (byte)0;
        float totalVolume = 0;

        int minX = int.MaxValue, minZ = int.MaxValue;
        int maxX = int.MinValue, maxZ = int.MinValue;

        foreach (var cell in regionData.RegionCells)
        {
          totalVolume += newGrid.WorldPhysicsBuffer.CellVolumes[cell];
          newGrid.GridLookups.WorldToRegionIndex[cell] = i;

          int x = cell % config.MapWidth;
          int z = cell / config.MapWidth;
          minX = System.Math.Min(minX, x);
          minZ = System.Math.Min(minZ, z);
          maxX = System.Math.Max(maxX, x);
          maxZ = System.Math.Max(maxZ, z);
        }

        newGrid.RegionPhysicsBuffer.RegionVolumes[i] = totalVolume;
        newGrid.RegionStates.MinX[i] = minX;
        newGrid.RegionStates.MinZ[i] = minZ;
        newGrid.RegionStates.MaxX[i] = maxX;
        newGrid.RegionStates.MaxZ[i] = maxZ;
      }

      for (int f = 0; f < config.RegionFaces.Count; f++)
      {
        var link = config.RegionFaces[f];
        newGrid.RegionFaceBuffer.FaceRegionA[f] = link.RegionA;
        newGrid.RegionFaceBuffer.FaceRegionB[f] = link.RegionB;
        newGrid.RegionFaceBuffer.FaceType[f] = link.FaceType;
        newGrid.RegionFaceBuffer.FaceGasPermeability[f] = link.TotalPermeability;
        newGrid.RegionFaceBuffer.FaceMaxPressureDeltaKpa[f] = link.MaxPressureDeltaKpa;
        newGrid.RegionFaceBuffer.FaceThermalConductivity[f] = link.TotalConductance;
        newGrid.RegionFaceBuffer.FaceRadiativeConductivity[f] = link.TotalRadiativeConductance;
        newGrid.RegionFaceBuffer.FaceSurfaceArea[f] = link.TotalSurfaceArea;
        newGrid.RegionFaceBuffer.FaceDirection[f] = link.Direction;
        newGrid.RegionFaceBuffer.FacePressureOffsetKpa[f] = 0f;

        newGrid.RegionFaceBuffer.MinCollisionDiameter[f] = link.MinCollisionDiameter;
        newGrid.RegionFaceBuffer.MaxCollisionDiameter[f] = link.MaxCollisionDiameter;
        newGrid.RegionFaceBuffer.FaceFlowDirection[f] = link.FlowDirection;
        newGrid.RegionFaceBuffer.FaceActivePumpRate[f] = link.ActivePumpRate;
        newGrid.RegionFaceBuffer.FaceMaxPumpPressureKpa[f] = link.MaxPumpPressureKpa;
        newGrid.RegionFaceBuffer.FaceMaxPumpPowerW[f] = link.MaxPumpPowerW;
        newGrid.RegionFaceBuffer.FaceRegulatorKpa[f] = link.RegulatorKpa;
        newGrid.RegionFaceBuffer.FaceRegulatorMode[f] = link.RegulatorMode;
        newGrid.RegionFaceBuffer.FacePortDepthA[f] = link.PortDepthA;
        newGrid.RegionFaceBuffer.FacePortDepthB[f] = link.PortDepthB;
        newGrid.RegionFaceBuffer.FaceWindExposureX[f] = link.WindExposureX;
        newGrid.RegionFaceBuffer.FaceWindExposureZ[f] = link.WindExposureZ;
        if (link.OutdoorWorldIndex >= 0) newGrid.FaceOutletCells[f] = link.OutdoorWorldIndex;
      }

      if (config.RegionFaceCellSimA != null)
      {
        for (int f = 0; f < config.RegionFaces.Count; f++)
        {
          newGrid.RegionFaceBuffer.RegionFaceToCellOffsets[f] = config.RegionFaceCellPairOffsets[f];
          newGrid.RegionFaceBuffer.RegionFaceToCellCounts[f] = config.RegionFaceCellPairCounts[f];
        }
        for (int p = 0; p < config.RegionFaceCellSimA.Count; p++)
        {
          newGrid.RegionFaceBuffer.RegionFaceToCellSimA[p] = config.RegionFaceCellSimA[p];
          newGrid.RegionFaceBuffer.RegionFaceToCellSimB[p] = config.RegionFaceCellSimB[p];
        }
      }

      for (int i = 0; i < config.CellCount; i++)
      {
        var cell = config.CellData[i];
        newGrid.GridLookups.SimToWorldIndex[i] = cell.WorldIndex;
        newGrid.GridLookups.WorldToSimIndex[cell.WorldIndex] = i;
        newGrid.WorldPhysicsBuffer.CellVolumes[cell.WorldIndex] = cell.CellProperties.Volume;

        ApplyStructuralProperties(newGrid, i, cell);
      }

      // Shell and internal mass come from the per-cell topology cache, through the same rebuild every
      // incremental update uses, so the two can never disagree about which bucket a cell belongs to.
      // This used to classify a region's edge cells' furniture as its "shell" — the walls, roof and floor
      // held no heat at all — and the incremental path classified cells differently again, so capacity
      // added under one rule was subtracted under the other.
      RegionStructureAggregator.RecomputeAll(newGrid);

      for (int i = 0; i < config.RegionCount; i++)
      {
        float initialTemp = newGrid.RegionPhysicsBuffer.TemperatureK[i];
        newGrid.RegionPhysicsBuffer.EnclosingTemperatureK[i] = initialTemp;
        newGrid.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[i] = initialTemp;
        newGrid.RegionPhysicsBuffer.InternalMassTemperatureK[i] = initialTemp;
        newGrid.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[i] = initialTemp;
      }

      // Ensure sentinel and dynamic pool are also initialized to ambient
      float ambientTemp = newGrid.AmbientEnvironment.TemperatureK;
      newGrid.RegionPhysicsBuffer.EnclosingTemperatureK[newGrid.SentinelRegionIndex] = ambientTemp;
      newGrid.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[newGrid.SentinelRegionIndex] = ambientTemp;
      newGrid.RegionPhysicsBuffer.InternalMassTemperatureK[newGrid.SentinelRegionIndex] = ambientTemp;
      newGrid.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[newGrid.SentinelRegionIndex] = ambientTemp;

      // Recompute all region faces now that the grid is built, ensuring consistency
      // between initialization and dynamic updates.
      if (config.RegionFaces.Count > 0)
      {
        // RecomputeDirtyFaceMetrics is Burst-compiled with no bounds checking in release
        // builds, so a single malformed face (out-of-range cell-pair or link index — seen
        // intermittently after wall/door topology changes) reads past a NativeArray and
        // hard-crashes the process with no managed stack. Validate every face's index math
        // on the main thread first; any face that would read out of bounds is logged with
        // full context and excluded from the job so it keeps its coarse aggregated metrics
        // instead of taking down the game.
        var safeFaces = BuildSafeFaceList(newGrid, config);

        NativeArray<int> allFaces = new NativeArray<int>(safeFaces.Count, Allocator.TempJob);
        for (int i = 0; i < safeFaces.Count; i++) allFaces[i] = safeFaces[i];

        new SolarWeb.Pneuma.Jobs.Diffusion.RecomputeDirtyFaceMetrics
        {
          DirtyFaceIndices = allFaces,
          CellThermalConductivity = newGrid.TopologyBuffer.CellThermalConductivity,
          CellGasPermeability = newGrid.TopologyBuffer.CellGasPermeability,
          CellMaxPressureDeltaKpa = newGrid.TopologyBuffer.CellMaxPressureDeltaKpa,
          CellMinColDia = newGrid.TopologyBuffer.CellMinColDia,
          CellMaxColDia = newGrid.TopologyBuffer.CellMaxColDia,
          CellPumpRate = newGrid.TopologyBuffer.CellPumpRate,
          CellPumpPowerW = newGrid.TopologyBuffer.CellPumpPowerW,
          CellPumpMaxHeadKpa = newGrid.TopologyBuffer.CellPumpMaxHeadKpa,
          FaceMaxPumpPowerW = newGrid.RegionFaceBuffer.FaceMaxPumpPowerW,
          FaceMaxPumpPressureKpa = newGrid.RegionFaceBuffer.FaceMaxPumpPressureKpa,
          CellFlowDirX = newGrid.TopologyBuffer.CellFlowDirX,
          CellFlowDirZ = newGrid.TopologyBuffer.CellFlowDirZ,
          CellFlags = newGrid.TopologyBuffer.CellFlags,
          CellRadiativeConductivity = newGrid.TopologyBuffer.CellRadiativeConductivity,

          CellTopPermeability = newGrid.TopologyBuffer.CellTopPermeability,
          CellTopConductivity = newGrid.TopologyBuffer.CellTopConductivity,
          CellBottomPermeability = newGrid.TopologyBuffer.CellBottomPermeability,
          CellBottomConductivity = newGrid.TopologyBuffer.CellBottomConductivity,
          CellTopRadiativeConductivity = newGrid.TopologyBuffer.CellTopRadiativeConductivity,
          CellBottomRadiativeConductivity = newGrid.TopologyBuffer.CellBottomRadiativeConductivity,
          CellTopMaxPressureDeltaKpa = newGrid.TopologyBuffer.CellTopMaxPressureDeltaKpa,
          CellBottomMaxPressureDeltaKpa = newGrid.TopologyBuffer.CellBottomMaxPressureDeltaKpa,

          WorldToRegionIndex = newGrid.GridLookups.WorldToRegionIndex,
          SimToWorldIndex = newGrid.GridLookups.SimToWorldIndex,
          FaceLinkOffsets = newGrid.TopologyBuffer.FaceLinkOffsets,
          FaceLinkCounts = newGrid.TopologyBuffer.FaceLinkCounts,
          FaceLinkWorldStart = newGrid.TopologyBuffer.FaceLinkWorldStart,
          FaceLinkDirection = newGrid.TopologyBuffer.FaceLinkDirection,

          FaceType = newGrid.RegionFaceBuffer.FaceType,
          RegionFaceToCellOffsets = newGrid.RegionFaceBuffer.RegionFaceToCellOffsets,
          RegionFaceToCellCounts = newGrid.RegionFaceBuffer.RegionFaceToCellCounts,
          RegionFaceToCellSimA = newGrid.RegionFaceBuffer.RegionFaceToCellSimA,

          MapWidth = newGrid.MapWidth,
          MapHeight = newGrid.MapHeight,
          SentinelRegionIndex = newGrid.SentinelRegionIndex,
          // A freshly built grid has no live dynamic regions (AbsorbAll runs before the rebuild),
          // so nothing is skipped here — the field just has to be correct if that ever changes.
          DynamicRegionPoolStart = newGrid.DynamicRegionPoolStart,
          FaceGasPermeability = newGrid.RegionFaceBuffer.FaceGasPermeability,
          FaceThermalConductivity = newGrid.RegionFaceBuffer.FaceThermalConductivity,
          FaceRadiativeConductivity = newGrid.RegionFaceBuffer.FaceRadiativeConductivity,
          FaceSurfaceArea = newGrid.RegionFaceBuffer.FaceSurfaceArea,
          FaceMaxPressureDeltaKpa = newGrid.RegionFaceBuffer.FaceMaxPressureDeltaKpa,
          MinCollisionDiameter = newGrid.RegionFaceBuffer.MinCollisionDiameter,
          MaxCollisionDiameter = newGrid.RegionFaceBuffer.MaxCollisionDiameter,
          FaceActivePumpRate = newGrid.RegionFaceBuffer.FaceActivePumpRate,
          FaceFlowDirection = newGrid.RegionFaceBuffer.FaceFlowDirection
        }.Schedule(allFaces.Length, 8).Complete();
        allFaces.Dispose();
      }

      // RegionGasComposition, SolidComposition, and LiquidComposition are freshly allocated with
      // Allocator.Persistent (NativeArrayOptions.ClearMemory), so all static region moles start at 0.
      ApplySavedState(newGrid, config, savedStates, snapshot);

      // Populate static cell-face topology cache in GridLookups.
      // This is used by RegionGraphMutator to create dynamic region faces at runtime.
      {
        int cellFaceCount = config.CellFaces.Count;

        for (int f = 0; f < cellFaceCount; f++)
        {
          FaceLink link = config.CellFaces[f];
          newGrid.GridLookups.CellFaceCellA[f] = link.CellA;
          newGrid.GridLookups.CellFaceCellB[f] = link.CellB;
          // Never copied before, so CellFaceType read 0 (=Wall) for every face. FaceScanner gives
          // each simulated cell a roof face (type 1) and a floor face (type 2) straight to the
          // sentinel, and with type 0 those were routed into ComputeCellFaceMetrics' horizontal
          // link walk, whose (0,±1,0) direction steps nowhere in the XZ plane — the walk instantly
          // re-read the cell's own isSimulated flag and reported a wide-open face to vacuum.
          newGrid.GridLookups.CellFaceType[f] = link.FaceType;
          newGrid.GridLookups.CellFacePermeability[f] = link.Props.FaceGasPermeability;
          newGrid.GridLookups.CellFaceConductivity[f] = link.Props.ThermalConductivity;
          newGrid.GridLookups.CellFaceSurfaceArea[f] = link.SurfaceArea;
          newGrid.GridLookups.CellFaceMinCollisionDiameter[f] = link.MinCollisionDiameter;
          newGrid.GridLookups.CellFaceMaxCollisionDiameter[f] = link.MaxCollisionDiameter;
          // link.Direction is the int3 step from CellA toward CellB. This used to assign
          // link.FlowDirection — an sbyte pump-orientation flag that implicitly widened to int3(0,0,0),
          // silently giving every cell face a zero direction.
          newGrid.GridLookups.CellFaceDirection[f] = link.Direction;
        }

        // Build per-cell face adjacency.
        int[] tempCellCounts = new int[newGrid.Stride];
        for (int f = 0; f < cellFaceCount; f++)
        {
          tempCellCounts[config.CellFaces[f].CellA]++;
          if (config.CellFaces[f].CellB != newGrid.SentinelCellIndex)
            tempCellCounts[config.CellFaces[f].CellB]++;
        }

        int currentCellOffset = 0;
        for (int i = 0; i < newGrid.SimCellCount; i++)
        {
          newGrid.GridLookups.CellFaceOffsets[i] = currentCellOffset;
          newGrid.GridLookups.CellFaceCounts[i] = 0;
          currentCellOffset += tempCellCounts[i];
        }

        for (int f = 0; f < cellFaceCount; f++)
        {
          int a = config.CellFaces[f].CellA;
          int b = config.CellFaces[f].CellB;

          int offsetA = newGrid.GridLookups.CellFaceOffsets[a];
          int indexInA = newGrid.GridLookups.CellFaceCounts[a]++;
          newGrid.GridLookups.CellFaceIndices[offsetA + indexInA] = f;

          if (b != newGrid.SentinelCellIndex)
          {
            int offsetB = newGrid.GridLookups.CellFaceOffsets[b];
            int indexInB = newGrid.GridLookups.CellFaceCounts[b]++;
            newGrid.GridLookups.CellFaceIndices[offsetB + indexInB] = f;
          }
        }
      }

      oldGrid?.Dispose();
      return newGrid;
    }

    public static Action<string>? DiagnosticLog;

    /// <summary>
    /// Mirrors every NativeArray index <see cref="Jobs.Diffusion.RecomputeDirtyFaceMetrics"/>
    /// will compute for a face, and returns only the faces whose reads are all in bounds.
    /// Out-of-range faces are logged (via <see cref="DiagnosticLog"/>) with the exact array,
    /// index and length that failed, then excluded — converting what would be a silent native
    /// Burst crash into an actionable log line plus a surviving simulation. Kept cheap enough
    /// (a few hundred faces, a handful of links each) to run on every rebuild.
    /// </summary>
    private static List<int> BuildSafeFaceList(AtmosphereGrid grid, SimulationConfig config)
    {
      int faceCount = config.RegionFaces.Count;
      var safe = new List<int>(faceCount);

      int pairLen = grid.RegionFaceBuffer.RegionFaceToCellSimA.Length;
      int simToWorldLen = grid.GridLookups.SimToWorldIndex.Length;
      int worldLen = grid.WorldCellCount;
      int linkStartLen = grid.TopologyBuffer.FaceLinkWorldStart.Length;
      int faceStride = grid.RegionFaceBuffer.FaceStride;

      int excluded = 0;
      for (int f = 0; f < faceCount; f++)
      {
        string? reason = null;

        if (f < 0 || f >= faceStride)
        {
          reason = $"faceIdx out of FaceType/link range (faceStride={faceStride})";
        }
        else
        {
          byte fType = grid.RegionFaceBuffer.FaceType[f];

          if (fType == 1 || fType == 2)
          {
            int pairOffset = grid.RegionFaceBuffer.RegionFaceToCellOffsets[f];
            int pairCount = grid.RegionFaceBuffer.RegionFaceToCellCounts[f];
            for (int p = 0; p < pairCount && reason == null; p++)
            {
              int pairIdx = pairOffset + p;
              if (pairIdx < 0 || pairIdx >= pairLen)
              {
                reason = $"top/bottom pair index {pairIdx} outside RegionFaceToCellSimA (len={pairLen}); pairOffset={pairOffset} pairCount={pairCount}";
                break;
              }
              int simA = grid.RegionFaceBuffer.RegionFaceToCellSimA[pairIdx];
              if (simA < 0 || simA >= simToWorldLen)
              {
                reason = $"simA {simA} outside SimToWorldIndex (len={simToWorldLen})";
                break;
              }
              int worldIdx = grid.GridLookups.SimToWorldIndex[simA];
              if (worldIdx < 0 || worldIdx >= worldLen)
              {
                reason = $"worldIdx {worldIdx} (from simA {simA}) outside world cells (len={worldLen})";
                break;
              }
            }
          }
          else
          {
            int linkOffset = grid.TopologyBuffer.FaceLinkOffsets[f];
            int linkCount = grid.TopologyBuffer.FaceLinkCounts[f];
            for (int l = 0; l < linkCount && reason == null; l++)
            {
              int linkIdx = linkOffset + l;
              if (linkIdx < 0 || linkIdx >= linkStartLen)
              {
                reason = $"link index {linkIdx} outside FaceLinkWorldStart (len={linkStartLen}); linkOffset={linkOffset} linkCount={linkCount}";
                break;
              }
              int startWorldIdx = grid.TopologyBuffer.FaceLinkWorldStart[linkIdx];
              if (startWorldIdx < 0 || startWorldIdx >= worldLen)
              {
                reason = $"link start world {startWorldIdx} outside world cells (len={worldLen})";
                break;
              }
            }
          }
        }

        if (reason == null)
        {
          safe.Add(f);
        }
        else
        {
          excluded++;
          int rA = (f < faceStride) ? grid.RegionFaceBuffer.FaceRegionA[f] : -1;
          int rB = (f < faceStride) ? grid.RegionFaceBuffer.FaceRegionB[f] : -1;
          byte ft = (f < faceStride) ? grid.RegionFaceBuffer.FaceType[f] : (byte)255;
          DiagnosticLog?.Invoke(
            $"[Pneuma] EXCLUDED malformed region face f={f} type={ft} regionA={rA} regionB={rB}: {reason}");
        }
      }

      if (excluded > 0)
        DiagnosticLog?.Invoke($"[Pneuma] RebuildSimulation excluded {excluded}/{faceCount} malformed face(s) from RecomputeDirtyFaceMetrics to prevent a native crash. See lines above for indices.");

      return safe;
    }

    private static void ApplySavedState(AtmosphereGrid newGrid, SimulationConfig config, List<CellState>? savedStates, GridStateSnapshot? snapshot = null)
    {
      bool[] cellReceivedState = new bool[newGrid.WorldCellCount];

      // Per-region "this region's contents are authoritative" flag. Needed because the ambient
      // refill at the bottom of this method cannot otherwise tell a brand-new region apart from
      // one that legitimately holds a hard vacuum — both have TotalUMoles == 0 — and would
      // manufacture a full atmosphere inside a deliberately evacuated room.
      bool[] regionReceivedState = new bool[newGrid.RegionStride];

      if (savedStates != null)
      {
        foreach (var savedState in savedStates)
        {
          savedState.ApplyToGrid(newGrid);
          if (savedState.HasValidPriorState) cellReceivedState[savedState.WorldPosition] = true;
        }
      }

      if (config.SavedRegions != null && snapshot == null)
      {
        for (int i = 0; i < config.RegionCount; i++)
        {
          int minX = newGrid.RegionStates.MinX[i];
          int minZ = newGrid.RegionStates.MinZ[i];
          int maxX = newGrid.RegionStates.MaxX[i];
          int maxZ = newGrid.RegionStates.MaxZ[i];

          foreach (var saved in config.SavedRegions)
          {
            if (saved.MinX == minX && saved.MinZ == minZ && saved.MaxX == maxX && saved.MaxZ == maxZ)
            {
              regionReceivedState[i] = true;
              newGrid.RegionStates.IsBurning[i] = saved.IsBurning;
              newGrid.RegionStates.BurnIntensity[i] = saved.BurnIntensity;
              newGrid.RegionPhysicsBuffer.TemperatureK[i] = saved.TemperatureK;

              float et = (saved.EnclosingTemperatureK > 1f) ? saved.EnclosingTemperatureK : saved.TemperatureK;
              newGrid.RegionPhysicsBuffer.EnclosingTemperatureK[i] = et;
              newGrid.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[i] = et;

              float it = (saved.InternalMassTemperatureK > 1f) ? saved.InternalMassTemperatureK : saved.TemperatureK;
              newGrid.RegionPhysicsBuffer.InternalMassTemperatureK[i] = it;
              newGrid.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[i] = it;

              for (int g = 0; g < System.Math.Min(newGrid.GasCount, saved.GasUMoles.Length); g++)
              {
                int regIdx = newGrid.GetRegionUMoleIndex(g, i);
                newGrid.RegionGasComposition.uMoles[regIdx] = saved.GasUMoles[g];
                newGrid.RegionGasComposition.TotalUMoles[i] += saved.GasUMoles[g];
                if (saved.SolidUMoles != null && g < saved.SolidUMoles.Length) newGrid.SolidComposition.uMoles[regIdx] = saved.SolidUMoles[g];
                if (saved.LiquidUMoles != null && g < saved.LiquidUMoles.Length) newGrid.LiquidComposition.uMoles[regIdx] = saved.LiquidUMoles[g];
              }
              break;
            }
          }
        }
      }

      if (snapshot != null)
        TransferStateFromSnapshot(newGrid, snapshot, regionReceivedState);

      for (int wIdx = 0; wIdx < newGrid.WorldCellCount; wIdx++)
      {
        if (cellReceivedState[wIdx]) continue;

        int regIdx = newGrid.GridLookups.WorldToRegionIndex[wIdx];
        if (regIdx < 0 || regIdx == newGrid.SentinelRegionIndex) continue;

        // A region that carried cells over from the previous grid is authoritative — including
        // when what it authoritatively holds is a hard vacuum. Only genuinely new regions get
        // ambient air. Testing TotalUMoles alone (as this used to) repressurized every evacuated
        // room on a planet map at each topology rebuild.
        if (regionReceivedState[regIdx]) continue;
        if (newGrid.RegionGasComposition.TotalUMoles[regIdx] > 0) continue;

        if (newGrid.AmbientEnvironment.TotalPressureKpa < 0.01f)
        {
          if (snapshot != null) DiagnosticLog?.Invoke($"[AtmosphereGridBuilder] Skipped ambient fill for region {regIdx} at cell {wIdx} because AmbientEnvironment.TotalPressureKpa is < 0.01.");
          continue;
        }

        if (snapshot != null)
        {
          DiagnosticLog?.Invoke($"[AtmosphereGridBuilder] WARNING: Region {regIdx} (Cell {wIdx}) had 0 moles after snapshot restoration. Refilling from ambient environment (TotalPressureKpa: {newGrid.AmbientEnvironment.TotalPressureKpa}).");
        }

        float regionVolume = newGrid.RegionPhysicsBuffer.RegionVolumes[regIdx];
        float initialTemp = newGrid.RegionPhysicsBuffer.TemperatureK[regIdx];

        if (initialTemp <= 0.1f) initialTemp = 293.15f;

        for (int g = 0; g < newGrid.GasCount; g++)
        {
          var proportion = newGrid.AmbientEnvironment.GasProportionsById[g];
          var totalPressurePa = newGrid.AmbientEnvironment.TotalPressureKpa * 1000.0;

          // Use the room's target temperature to calculate moles so it starts at 1 ATM (or ambient pressure)
          var moles = MathA.AtmosphereCalc.IdealGasLaw(totalPressurePa, regionVolume, initialTemp) * proportion;
          long uMoles = (long)(moles * 1_000_000);

          newGrid.RegionGasComposition.uMoles[newGrid.GetRegionUMoleIndex(g, regIdx)] += uMoles;
          newGrid.RegionGasComposition.TotalUMoles[regIdx] += uMoles;
        }
      }
    }

    private static void AllocateGridArrays(AtmosphereGrid grid, SimulationConfig config, int regionFaceCount, int totalCellPairCount)
    {
      int cellFaceCount = config.CellFaces.Count;
      int cellAdjSlots = cellFaceCount * 2;

      grid.GridLookups.Initialize(grid.MapHeight * grid.MapWidth, grid.Stride, cellFaceCount, cellAdjSlots);
      grid.WorldPhysicsBuffer.Initialize(grid.MapHeight * grid.MapWidth);

      int regionFaceStride = (regionFaceCount + 15) & ~15;
      grid.TopologyBuffer.Initialize(grid.MapHeight * grid.MapWidth, grid.Stride, regionFaceStride, config.LinkDirections?.Count ?? 0);
      grid.RegionPhysicsBuffer.Initialize(grid.GasCount, grid.RegionStride);
      grid.RegionGasComposition.Initialize(grid.RegionStride, grid.GasCount);
      grid.RegionFaceBuffer.Initialize(regionFaceCount, regionFaceStride, grid.GasCount, grid.RegionStride, totalCellPairCount);
      grid.RegionStates.Initialize(grid.RegionStride, grid.Stride);
      grid.LiquidComposition.Initialize(grid.GasCount, grid.RegionStride);
      grid.SolidComposition.Initialize(grid.GasCount, grid.RegionStride);

      grid.GasStoichiometry.Initialize(grid.GasCount, config.TotalAtomCount);
      grid.PlantMetabolismRegistry.Initialize(config.PlantProfileCount);
      grid.RegionPlantPopulation.Initialize(grid.RegionStride, config.PlantProfileCount);
      grid.RegionPlantStates.Initialize(grid.RegionStride, config.PlantProfileCount);

      // Initialize high-level dynamic and event buffers
      grid.DynamicRegions.Initialize(AtmosphereGrid.MaxDynRegions, grid.WorldCellCount, grid.RegionStride);
      grid.DynamicFaces.Initialize(64, grid.GasCount);
      grid.Events.Initialize(grid.RegionStride, regionFaceCount);

      // Initialize structural properties to zero for aggregation
      for (int i = 0; i < grid.RegionStride; i++)
      {
        grid.RegionPhysicsBuffer.EnclosingThermalCapacity[i] = 0f;
        grid.RegionPhysicsBuffer.EnclosingThermalConductance[i] = 0f;
        grid.RegionPhysicsBuffer.InternalMassThermalCapacity[i] = 0f;
        grid.RegionPhysicsBuffer.InternalMassThermalConductance[i] = 0f;
        grid.RegionPhysicsBuffer.RetainsLiquidPool[i] = 0;
        grid.RegionPhysicsBuffer.SettledCondensate[i] = 0;
        grid.RegionPhysicsBuffer.Floodable[i] = 0;
      }
    }

    public static void ApplyStructuralProperties(AtmosphereGrid grid, int simIdx, CellInitializationData cell)
    {
      grid.WorldPhysicsBuffer.CellVolumes[cell.WorldIndex] = cell.CellProperties.Volume;
    }

    public static int[] BuildWorldSimLookups(SimulationConfig config)
    {
      int[] worldToSimIndex = new int[config.MapWidth * config.MapHeight];
      int sentinelCellIndex = config.CellCount;

      for (int i = 0; i < worldToSimIndex.Length; i++)
        worldToSimIndex[i] = sentinelCellIndex;

      for (int i = 0; i < config.CellCount; i++)
      {
        var cellData = config.CellData[i];
        worldToSimIndex[cellData.WorldIndex] = i;
      }

      return worldToSimIndex;
    }

    /// <summary>
    /// Distributes gas and temperature from a pre-rebuild snapshot into the new grid topology.
    /// Gas is transferred count-proportionally, exactly: the per-cell share is an integer division,
    /// so the first cell of each old region to land somewhere valid also carries the remainder.
    /// Without that the rebuild destroyed `total % cellCount` µmol per old region per gas, which the
    /// conservation audit reported as a small, permanent, always-negative loss on every rebuild.
    /// Temperature is set as a
    /// volume-weighted average of the old regions that contributed cells to each new region.
    /// RoomCurrentTemperatureK is also initialized so the first CalculateRoomTemperatureDeltas
    /// tick sees a correct (near-zero) delta rather than a spurious spike from a zero baseline.
    /// </summary>
    /// <param name="regionReceivedState">
    /// Set to true for every new region that received at least one cell from the old grid. This is
    /// the caller's signal that the region's contents are restored and authoritative, so it must
    /// not be ambient-refilled even when those contents amount to zero moles.
    /// </param>
    private static void TransferStateFromSnapshot(AtmosphereGrid newGrid, GridStateSnapshot snap, bool[]? regionReceivedState = null)
    {
      int newRegionCount = newGrid.SimRegionCount;
      float[] weightedTemp = new float[newGrid.RegionStride];
      float[] weightedEnclosingTemp = new float[newGrid.RegionStride];
      float[] weightedInternalMassTemp = new float[newGrid.RegionStride];
      float[] totalVol = new float[newGrid.RegionStride];

      // Structure temperatures are weighted by the heat capacity each cell brings, not by its gas
      // volume: a cell under a heavy roof or holding a machine carries far more structural heat than a
      // bare one of the same volume, and volume weighting invented or destroyed the difference.
      float[] totalShellWeight = new float[newGrid.RegionStride];
      float[] totalInternalWeight = new float[newGrid.RegionStride];
      float[] maxBurnIntensity = new float[newGrid.RegionStride];

      // One flag per OLD region: the first of its cells to reach a valid new region also carries the
      // division remainder, so nothing is shaved off. Indexed by old region, not new, because the
      // remainder belongs to the source total being divided.
      bool[] remainderClaimed = new bool[snap.SimRegionCount];

      int worldLimit = System.Math.Min(snap.WorldCellCount, newGrid.WorldCellCount);
      for (int wIdx = 0; wIdx < worldLimit; wIdx++)
      {
        int oldR = snap.WorldToRegionIndex[wIdx];
        if (oldR < 0 || oldR >= snap.SimRegionCount) continue;

        int newR = newGrid.GridLookups.WorldToRegionIndex[wIdx];
        if (newR < 0 || newR == newGrid.SentinelRegionIndex) continue;

        int cellCount = snap.RegionCellCounts[oldR];
        if (cellCount <= 0) continue;

        // Gas: count-proportional share, with the remainder handed to the first cell of this old
        // region that gets here, so the division can neither create nor destroy µmol. Same technique
        // as RegionGraphMutator.DistributeDetachedGas, where the heaviest-weighted target takes what
        // the divisions left over.
        //
        // The divisor stays the OLD cell count on purpose. Cells that became walls are meant to lose
        // their share here and have it re-added by the wall-cell path in TopologyMapper; dividing by
        // a surviving-cell count instead would double-count against it.
        bool takesRemainder = !remainderClaimed[oldR];
        remainderClaimed[oldR] = true;

        for (int g = 0; g < snap.GasCount; g++)
        {
          int oldIdx = g * snap.RegionStride + oldR;
          int newIdx = newGrid.GetRegionUMoleIndex(g, newR);
          long gasTotal = snap.FlatUMoles[oldIdx];
          long solidTotal = snap.FlatSolidUMoles[oldIdx];
          long liquidTotal = snap.FlatLiquidUMoles[oldIdx];

          long gasShare = gasTotal / cellCount;
          long solidShare = solidTotal / cellCount;
          long liquidShare = liquidTotal / cellCount;

          if (takesRemainder)
          {
            gasShare += gasTotal % cellCount;
            solidShare += solidTotal % cellCount;
            liquidShare += liquidTotal % cellCount;
          }

          newGrid.RegionGasComposition.uMoles[newIdx] += gasShare;
          newGrid.RegionGasComposition.TotalUMoles[newR] += gasShare;
          newGrid.SolidComposition.uMoles[newIdx] += solidShare;
          newGrid.LiquidComposition.uMoles[newIdx] += liquidShare;
        }

        // Temperature: volume-weighted accumulation across contributing old regions
        float cellVol = newGrid.WorldPhysicsBuffer.CellVolumes[wIdx];
        // Energy content rather than temperature, so the blend conserves above 100 °C too.
        weightedTemp[newR] += SolarWeb.Pneuma.MathA.AtmosphereCalc.SpecificEnergyK(snap.TemperatureK[oldR]) * cellVol;
        totalVol[newR] += cellVol;

        // A cell with no structure of its own still carries its old region's structure temperature
        // forward at a token weight, so a region of bare cells does not come out at 0 K.
        var topo = newGrid.TopologyBuffer;
        float shellWeight = System.Math.Max(1e-3f, topo.CellTopCapacity[wIdx] + topo.CellBottomCapacity[wIdx]);
        float internalWeight = System.Math.Max(1e-3f, topo.CellThermalCapacity[wIdx]);
        weightedEnclosingTemp[newR] += SolarWeb.Pneuma.MathA.AtmosphereCalc.SpecificEnergyK(snap.EnclosingTemperatureK[oldR]) * shellWeight;
        weightedInternalMassTemp[newR] += SolarWeb.Pneuma.MathA.AtmosphereCalc.SpecificEnergyK(snap.InternalMassTemperatureK[oldR]) * internalWeight;
        totalShellWeight[newR] += shellWeight;
        totalInternalWeight[newR] += internalWeight;

        // Burn state: track the maximum intensity seen from any contributing old region
        if (snap.IsBurning[oldR])
        {
          newGrid.RegionStates.IsBurning[newR] = true;
          maxBurnIntensity[newR] = System.Math.Max(maxBurnIntensity[newR], snap.BurnIntensity[oldR]);
        }
      }

      // Finalize per-region values for all regions that received cells (static and dynamic)
      for (int r = 0; r < newGrid.RegionStride; r++)
      {
        if (totalVol[r] <= 0f) continue;

        // Received cells from the old grid, so its gas content — vacuum included — is real.
        if (regionReceivedState != null && r < regionReceivedState.Length) regionReceivedState[r] = true;

        float t = SolarWeb.Pneuma.MathA.AtmosphereCalc.TemperatureFromSpecificEnergyK(weightedTemp[r] / totalVol[r]);
        float et = SolarWeb.Pneuma.MathA.AtmosphereCalc.TemperatureFromSpecificEnergyK(weightedEnclosingTemp[r] / totalShellWeight[r]);
        float it = SolarWeb.Pneuma.MathA.AtmosphereCalc.TemperatureFromSpecificEnergyK(weightedInternalMassTemp[r] / totalInternalWeight[r]);

        newGrid.RegionPhysicsBuffer.TemperatureK[r] = t;
        newGrid.RegionPhysicsBuffer.PreviousTemperatureK[r] = t;
        newGrid.RegionPhysicsBuffer.EnclosingTemperatureK[r] = et;
        newGrid.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[r] = et;
        newGrid.RegionPhysicsBuffer.InternalMassTemperatureK[r] = it;
        newGrid.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[r] = it;
        newGrid.RegionPhysicsBuffer.RoomCurrentTemperatureK[r] = t;
        if (newGrid.RegionStates.IsBurning[r])
          newGrid.RegionStates.BurnIntensity[r] = maxBurnIntensity[r];
      }
    }

    public static void UpdateRegionFaceProperties(AtmosphereGrid grid, int faceIdx, float permeability, float thermalConductivity, float minColDia, float maxColDia, sbyte flowDir, float pumpRate, float maxPumpPressureKpa = 0f, float regulatorKpa = -1f, float radiativeConductivity = 0f, byte regulatorMode = RegulatorModes.CapDestination)
    {
      grid.RegionFaceBuffer.FaceGasPermeability[faceIdx] = permeability;
      grid.RegionFaceBuffer.FaceThermalConductivity[faceIdx] = thermalConductivity;
      grid.RegionFaceBuffer.FaceRadiativeConductivity[faceIdx] = radiativeConductivity;
      grid.RegionFaceBuffer.MinCollisionDiameter[faceIdx] = minColDia;
      grid.RegionFaceBuffer.MaxCollisionDiameter[faceIdx] = maxColDia;
      grid.RegionFaceBuffer.FaceFlowDirection[faceIdx] = flowDir;
      grid.RegionFaceBuffer.FaceActivePumpRate[faceIdx] = pumpRate;
      grid.RegionFaceBuffer.FaceMaxPumpPressureKpa[faceIdx] = maxPumpPressureKpa;
      grid.RegionFaceBuffer.FaceRegulatorKpa[faceIdx] = regulatorKpa;
      grid.RegionFaceBuffer.FaceRegulatorMode[faceIdx] = regulatorMode;

      int regA = grid.RegionFaceBuffer.FaceRegionA[faceIdx];
      int regB = grid.RegionFaceBuffer.FaceRegionB[faceIdx];

      if (regA != -1 && regA != grid.SentinelRegionIndex) grid.RegionStates.ActiveTicks[regA] = 10;
      if (regB != -1 && regB != grid.SentinelRegionIndex) grid.RegionStates.ActiveTicks[regB] = 10;
    }
  }
}