using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Recomputes face metrics (permeability, conductivity, etc.) for a set of dirty region
  /// faces using the per-cell physics cache in TopologyBuffer.  Mirrors the logic of
  /// FaceScanner.CalculateLinkMetrics but runs in Burst without any managed allocations.
  ///
  /// CellFlags bit layout (set by TopologyMapper.ComputeCellTopology):
  ///   bit0 = isBarrier       – building has near-zero permeability
  ///   bit1 = (Reserved)
  ///   bit2 = hasBuilding     – at least one structural building (edifice) occupies the cell
  ///   bit3 = isSimulated     – cell belongs to a tracked region; link walk must stop here
  ///   bit4 = isStandable     – pawns can stand in this cell (furniture is usually standable)
  ///   bit5 = isOutdoors      – cell belongs to a room that uses outdoor temperature
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct RecomputeDirtyFaceMetrics : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> DirtyFaceIndices;

    [ReadOnly] public NativeArray<float> CellThermalConductivity;
    [ReadOnly] public NativeArray<float> CellGasPermeability;
    [ReadOnly] public NativeArray<float> CellMaxPressureDeltaKpa;
    [ReadOnly] public NativeArray<float> CellMinColDia;
    [ReadOnly] public NativeArray<float> CellMaxColDia;
    [ReadOnly] public NativeArray<float> CellPumpRate;
    /// <summary>Motor rating (W) of a wall-seated pump in each cell. Optional.</summary>
    [ReadOnly] public NativeArray<float> CellPumpPowerW;
    /// <summary>Shut-off head (kPa) of a wall-seated pump in each cell. Optional.</summary>
    [ReadOnly] public NativeArray<float> CellPumpMaxHeadKpa;
    [ReadOnly] public NativeArray<sbyte> CellFlowDirX;
    [ReadOnly] public NativeArray<sbyte> CellFlowDirZ;
    [ReadOnly] public NativeArray<byte> CellFlags;
    [ReadOnly] public NativeArray<float> CellRadiativeConductivity;

    [ReadOnly] public NativeArray<float> CellTopPermeability;
    [ReadOnly] public NativeArray<float> CellTopConductivity;
    [ReadOnly] public NativeArray<float> CellBottomPermeability;
    [ReadOnly] public NativeArray<float> CellBottomConductivity;
    [ReadOnly] public NativeArray<float> CellTopRadiativeConductivity;
    [ReadOnly] public NativeArray<float> CellBottomRadiativeConductivity;
    [ReadOnly] public NativeArray<float> CellTopMaxPressureDeltaKpa;
    [ReadOnly] public NativeArray<float> CellBottomMaxPressureDeltaKpa;

    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<int> SimToWorldIndex;
    [ReadOnly] public NativeArray<int> FaceLinkOffsets;
    [ReadOnly] public NativeArray<int> FaceLinkCounts;
    [ReadOnly] public NativeArray<int> FaceLinkWorldStart;
    [ReadOnly] public NativeArray<int3> FaceLinkDirection;

    [ReadOnly] public NativeArray<byte> FaceType;
    [ReadOnly] public NativeArray<int> RegionFaceToCellOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceToCellCounts;
    [ReadOnly] public NativeArray<int> RegionFaceToCellSimA;

    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;

    /// <summary>
    /// First region index in the dynamic pool. Cells at or above it have split out of their static
    /// region and carry their own roof/floor faces, so they must not be counted here as well.
    /// </summary>
    public int DynamicRegionPoolStart;

    // RegionFaceBuffer write targets — each Execute touches a unique faceIdx
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceGasPermeability;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceThermalConductivity;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceRadiativeConductivity;
    // Written for roof/floor faces only; horizontal faces keep the area assigned at build time.
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceSurfaceArea;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceMaxPressureDeltaKpa;
    [NativeDisableParallelForRestriction] public NativeArray<float> MinCollisionDiameter;
    [NativeDisableParallelForRestriction] public NativeArray<float> MaxCollisionDiameter;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceActivePumpRate;
    [NativeDisableParallelForRestriction] public NativeArray<sbyte> FaceFlowDirection;
    // Written only for faces that cross a pump, so pipe and holder faces keep their own ratings.
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceMaxPumpPowerW;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceMaxPumpPressureKpa;

    public void Execute(int i)
    {
      int faceIdx = DirtyFaceIndices[i];
      byte fType = FaceType[faceIdx];

      if (fType == 1 || fType == 2)
      {
        int pairOffset = RegionFaceToCellOffsets[faceIdx];
        int pairCount = RegionFaceToCellCounts[faceIdx];

        float totalP = 0f;
        float totalK = 0f;
        float totalRad = 0f;
        float slabMinMaxPressure = float.MaxValue;
        int counted = 0;

        for (int p = 0; p < pairCount; p++)
        {
          int simA = RegionFaceToCellSimA[pairOffset + p];
          int worldIdx = SimToWorldIndex[simA];

          // A cell that has split into a dynamic region owns its roof and floor coupling directly
          // (RegionGraphMutator.BuildFacesForDynamicRegion). Counting it in the parent's aggregate
          // too would conduct and radiate through the same roof tile twice. RegionGraphMutator
          // re-dirties these faces on both split and merge, so the totals track the live membership.
          if (WorldToRegionIndex[worldIdx] >= DynamicRegionPoolStart)
            continue;

          counted++;

          if (fType == 1)
          {
            totalP += CellTopPermeability[worldIdx];
            totalK += CellTopConductivity[worldIdx];
            totalRad += CellTopRadiativeConductivity[worldIdx];
            float cellMaxP = CellTopMaxPressureDeltaKpa[worldIdx];
            if (cellMaxP < slabMinMaxPressure) slabMinMaxPressure = cellMaxP;
          }
          else
          {
            totalP += CellBottomPermeability[worldIdx];
            totalK += CellBottomConductivity[worldIdx];
            totalRad += CellBottomRadiativeConductivity[worldIdx];
            float cellMaxP = CellBottomMaxPressureDeltaKpa[worldIdx];
            if (cellMaxP < slabMinMaxPressure) slabMinMaxPressure = cellMaxP;
          }
        }

        FaceGasPermeability[faceIdx] = totalP;
        FaceThermalConductivity[faceIdx] = totalK;
        // Averaged, not summed, unlike permeability and conductance: those are extensive (parallel
        // paths add), but emissivity is intensive and ComputeFaceRadiativeFlux already multiplies
        // by the face's total surface area. Summing would count the area twice.
        //
        // Divided by `counted`, not pairCount, so skipped (dynamic) cells do not drag the mean down.
        FaceRadiativeConductivity[faceIdx] = counted > 0 ? totalRad / counted : 0f;
        // ComputeFaceRadiativeFlux scales Stefan-Boltzmann by this area, so it has to shrink with
        // the cell list or the parent keeps radiating over a roof tile it no longer owns — the mean
        // emissivity alone would not shed it. FaceScanner gives every roof/floor cell face an area
        // of exactly 1, and FaceAggregator sums them, so one unit per counted cell reproduces the
        // build-time total when nothing is split out.
        FaceSurfaceArea[faceIdx] = counted;
        FaceMaxPressureDeltaKpa[faceIdx] = slabMinMaxPressure;
        MinCollisionDiameter[faceIdx] = 0f;
        MaxCollisionDiameter[faceIdx] = float.MaxValue;
        FaceActivePumpRate[faceIdx] = 0f;
        FaceFlowDirection[faceIdx] = 0;
        return;
      }

      int linkOffset = FaceLinkOffsets[faceIdx];
      int linkCount = FaceLinkCounts[faceIdx];

      // Faces with no link walk — pipe, tank and radiator faces — keep the metrics they were built
      // with, emissivity included.
      if (linkCount == 0) return;

      float totalGasConductance = 0f;
      float totalThermalConductance = 0f;
      float totalOuterEmissivity = 0f;
      float minColDia = 0f;
      float maxColDia = float.MaxValue;
      float finalPumpRate = 0f;
      sbyte finalFlowDir = 0;
      float finalPumpPowerW = 0f;
      float finalPumpHeadKpa = 0f;
      bool anyPump = false;
      float minMaxPressure = float.MaxValue;

      for (int l = 0; l < linkCount; l++)
      {
        int linkIdx = linkOffset + l;
        int startWorldIdx = FaceLinkWorldStart[linkIdx];
        int3 dir = FaceLinkDirection[linkIdx];

        // Half a cell of open air at each end of the gas path.
        float linkGasR = 0.5f / (1.0f * 2.5f);

        // The solid path carries no air: it is conduction through structure, shell to shell, with the
        // air on each side reached through surface films instead. Any crossed cell with no solid in it
        // breaks the path, and a walk that crosses no solid at all conducts nothing.
        float linkSolidR = 0f;
        bool anySolid = false;
        bool solidBroken = false;
        bool endsOutdoors = false;
        float outerEmissivity = 0f;

        float linkMaxP = 0f;
        float linkMinColDia = 0f;
        float linkMaxColDia = float.MaxValue;
        float linkPumpRate = 0f;
        sbyte linkFlowDir = 0;
        bool hitBarrier = false;

        int curX = startWorldIdx % MapWidth;
        int curZ = startWorldIdx / MapWidth;

        while (true)
        {
          curX += dir.x;
          curZ += dir.z;

          if (curX < 0 || curX >= MapWidth || curZ < 0 || curZ >= MapHeight)
          {
            linkGasR += 0.5f / (1.0f * 2.5f);
            if (!hitBarrier) linkMaxP = float.MaxValue;
            endsOutdoors = true;
            break;
          }

          int currentWorldIdx = curZ * MapWidth + curX;

          byte flags = CellFlags[currentWorldIdx];

          // A barrier in an outdoor cell — a shut door with open sky above it, which RimWorld counts
          // as a one-cell outdoor room — still seals the opening. Ending the walk on the outdoor flag
          // alone skipped the door and left every unroofed exterior door wide open (on a seafloor
          // map the sea poured straight through a closed hatch). Count it, then end the walk.
          bool outdoorBarrier = (flags & 8) == 0 && (flags & 32) != 0 && (flags & 1) != 0;

          if (((flags & 8) != 0 || (flags & 32) != 0) && !outdoorBarrier)
          {
            linkGasR += 0.5f / (1.0f * 2.5f);
            if (!hitBarrier) linkMaxP = float.MaxValue;
            endsOutdoors = (flags & 32) != 0;
            break;
          }

          float cellPerm = CellGasPermeability[currentWorldIdx];
          float cellCond = CellThermalConductivity[currentWorldIdx];

          linkGasR += 1.0f / (cellPerm * 2.5f);

          if (cellCond > 0f)
          {
            linkSolidR += 1.0f / cellCond;
            anySolid = true;
            outerEmissivity = CellRadiativeConductivity[currentWorldIdx];
          }
          else
          {
            solidBroken = true;
          }

          linkMaxP += CellMaxPressureDeltaKpa[currentWorldIdx];
          hitBarrier = true;

          linkMinColDia = math.max(linkMinColDia, CellMinColDia[currentWorldIdx]);
          linkMaxColDia = math.min(linkMaxColDia, CellMaxColDia[currentWorldIdx]);

          // Pump rate and flow direction are evaluated via stored direction components,
          // as a disabled pump still has an orientation.
          sbyte fdirX = CellFlowDirX[currentWorldIdx];
          sbyte fdirZ = CellFlowDirZ[currentWorldIdx];
          if (fdirX != 0 || fdirZ != 0)
          {
            linkPumpRate = CellPumpRate[currentWorldIdx];
            anyPump = true;
            // Pumps side by side across one face add their motors; their shut-off head is the
            // strongest one's.
            if (CellPumpPowerW.IsCreated) finalPumpPowerW += CellPumpPowerW[currentWorldIdx];
            if (CellPumpMaxHeadKpa.IsCreated) finalPumpHeadKpa = math.max(finalPumpHeadKpa, CellPumpMaxHeadKpa[currentWorldIdx]);
            int dot = dir.x * fdirX + dir.z * fdirZ;
            if (dot > 0) linkFlowDir = 1;
            else if (dot < 0) linkFlowDir = -1;
          }

          if (outdoorBarrier)
          {
            linkGasR += 0.5f / (1.0f * 2.5f);
            endsOutdoors = true;
            break;
          }
        }

        totalGasConductance += 1.0f / math.max(0.0001f, linkGasR);

        if (anySolid && !solidBroken)
          totalThermalConductance += 1.0f / linkSolidR;

        // A wall whose far side is open to the outdoors radiates from that outer face, at the
        // emissivity of the outermost solid it crossed. Walls between two rooms radiate nothing: both
        // sides are inside, and heat between them is conduction.
        if (anySolid && endsOutdoors)
          totalOuterEmissivity += outerEmissivity;

        if (linkMaxP < minMaxPressure) minMaxPressure = linkMaxP;

        minColDia = math.max(minColDia, linkMinColDia);
        maxColDia = math.min(maxColDia, linkMaxColDia);

        finalPumpRate += linkPumpRate;
        if (linkFlowDir != 0) finalFlowDir = linkFlowDir;
      }

      FaceGasPermeability[faceIdx] = totalGasConductance;
      FaceThermalConductivity[faceIdx] = totalThermalConductance;
      // The mean over links, not the sum: each link is one 2.5 m² cell side of the face's area, and
      // ComputeFaceRadiativeFlux multiplies by that whole area.
      FaceRadiativeConductivity[faceIdx] = totalOuterEmissivity / linkCount;
      FaceMaxPressureDeltaKpa[faceIdx] = minMaxPressure;
      MinCollisionDiameter[faceIdx] = minColDia;
      MaxCollisionDiameter[faceIdx] = maxColDia;
      FaceActivePumpRate[faceIdx] = finalPumpRate;
      FaceFlowDirection[faceIdx] = finalFlowDir;
      if (anyPump && FaceMaxPumpPowerW.IsCreated && FaceMaxPumpPressureKpa.IsCreated)
      {
        FaceMaxPumpPowerW[faceIdx] = finalPumpPowerW;
        FaceMaxPumpPressureKpa[faceIdx] = finalPumpHeadKpa;
      }
    }
  }
}
