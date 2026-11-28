using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Data;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.UI
{
  /// <summary>
  /// Splats per-face gas flux onto every individual boundary cell pair (CellA and CellB)
  /// so multi-cell region faces seed the entire opening instead of a single midpoint.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct SplatFlowFieldJob : IJob
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<byte> FaceType;
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<float> FaceGasFlux;
    [ReadOnly] public NativeArray<int> RegionFaceToCellOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceToCellCounts;
    [ReadOnly] public NativeArray<int> RegionFaceToCellSimA;
    [ReadOnly] public NativeArray<int> RegionFaceToCellSimB;
    [ReadOnly] public NativeArray<int3> FaceDirection;
    [ReadOnly] public NativeArray<int> SimToWorldIndex;
    [ReadOnly] public NativeArray<float3> GasOverlayColor;

    [ReadOnly] public NativeArray<int> DynFaceRegionA;
    [ReadOnly] public NativeArray<int> DynFaceRegionB;
    [ReadOnly] public NativeArray<byte> DynFaceType;
    [ReadOnly] public NativeArray<float> DynFaceGasPermeability;
    [ReadOnly] public NativeArray<float> DynFaceGasFlux;
    [ReadOnly] public NativeArray<int> DynFaceSourceEdge;
    [ReadOnly] public NativeArray<int3> CellFaceDirection;
    [ReadOnly] public NativeArray<int> CellFaceCellA;
    [ReadOnly] public NativeArray<int> CellFaceCellB;

    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float2> OutVel;
    public NativeArray<float3> OutColorWeighted;
    public NativeArray<float> OutWeight;

    public int FaceStride;
    public int GasCount;
    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;
    public float SentinelCellVolume;
    public int SentinelCellIndex;
    public float VisibilityThresholdUMol;
    public float MinPermeabilityThreshold;

    public void Execute()
    {
      int cellCount = MapWidth * MapHeight;
      for (int i = 0; i < cellCount; i++)
      {
        OutVel[i] = float2.zero;
        OutColorWeighted[i] = float3.zero;
        OutWeight[i] = 0f;
      }

      // 1. Static faces
      for (int fIdx = 0; fIdx < RegionFaceToCellOffsets.Length; fIdx++)
      {
        if (FaceType[fIdx] != 0) continue;
        if (FaceGasPermeability[fIdx] < MinPermeabilityThreshold) continue;

        int regA = FaceRegionA[fIdx];
        int regB = FaceRegionB[fIdx];
        float volA = (regA == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[regA];
        float volB = (regB == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[regB];
        if (volA <= 2.501f || volB <= 2.501f) continue;

        float netFlux = 0f;
        float maxAbsFlux = -1f;
        int maxGasIdx = 0;
        for (int g = 0; g < GasCount; g++)
        {
          float flux = FaceGasFlux[g * FaceStride + fIdx];
          netFlux += flux;
          float absFlux = math.abs(flux);
          if (absFlux > maxAbsFlux)
          {
            maxAbsFlux = absFlux;
            maxGasIdx = g;
          }
        }

        float absNet = math.abs(netFlux);
        if (absNet < VisibilityThresholdUMol) continue;

        int3 dirI = FaceDirection[fIdx];
        float2 dir = new float2(dirI.x, dirI.z);
        float dirLenSq = math.lengthsq(dir);
        if (dirLenSq < 0.001f) continue;
        dir = dir * (1f / math.sqrt(dirLenSq));
        if (netFlux < 0f) dir = dir * -1f;

        int offset = RegionFaceToCellOffsets[fIdx];
        int count = RegionFaceToCellCounts[fIdx];
        if (count <= 0) continue;

        // Per-cell flux magnitude so wide open boundaries don't overpower narrow vents
        float cellFlux = absNet / math.sqrt(count);
        float2 fluxVec = dir * cellFlux;
        float3 col = (maxAbsFlux > 0f) ? GasOverlayColor[maxGasIdx] : new float3(1f, 1f, 1f);

        for (int i = 0; i < count; i++)
        {
          int simA = RegionFaceToCellSimA[offset + i];
          int simB = RegionFaceToCellSimB[offset + i];
          SplatCellPair(simA, simB, dirI, fluxVec, cellFlux, col);
        }
      }

      // 2. Dynamic faces
      int dynCount = DynFaceRegionA.Length;
      for (int fIdx = 0; fIdx < dynCount; fIdx++)
      {
        int regA = DynFaceRegionA[fIdx];
        int regB = DynFaceRegionB[fIdx];
        if (regA == SentinelRegionIndex) continue;
        if (DynFaceType[fIdx] != 0) continue;
        if (DynFaceGasPermeability[fIdx] < MinPermeabilityThreshold) continue;

        float volA = RegionVolumes[regA];
        float volB = (regB == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[regB];
        if (volA <= 2.501f || volB <= 2.501f) continue;

        float netFlux = 0f;
        float maxAbsFlux = -1f;
        int maxGasIdx = 0;
        for (int g = 0; g < GasCount; g++)
        {
          float flux = DynFaceGasFlux[g * dynCount + fIdx];
          netFlux += flux;
          float absFlux = math.abs(flux);
          if (absFlux > maxAbsFlux)
          {
            maxAbsFlux = absFlux;
            maxGasIdx = g;
          }
        }

        float absNet = math.abs(netFlux);
        if (absNet < VisibilityThresholdUMol) continue;

        int sourceEdge = DynFaceSourceEdge[fIdx];
        if (sourceEdge < 0) continue;

        int3 dirI = CellFaceDirection[sourceEdge];
        float2 dir = new float2(dirI.x, dirI.z);
        float dirLenSq = math.lengthsq(dir);
        if (dirLenSq < 0.001f) continue;
        dir = dir * (1f / math.sqrt(dirLenSq));
        if (netFlux < 0f) dir = dir * -1f;

        float2 fluxVec = dir * absNet;
        float3 col = (maxAbsFlux > 0f) ? GasOverlayColor[maxGasIdx] : new float3(1f, 1f, 1f);

        int simA = CellFaceCellA[sourceEdge];
        int simB = CellFaceCellB[sourceEdge];
        SplatCellPair(simA, simB, dirI, fluxVec, absNet, col);
      }
    }

    private void SplatCellPair(int simA, int simB, int3 dirI, float2 fluxVec, float weight, float3 col)
    {
      if (simA >= 0 && simA != SentinelCellIndex && simA < SimToWorldIndex.Length)
      {
        int worldA = SimToWorldIndex[simA];
        if (worldA >= 0 && worldA < OutVel.Length)
        {
          OutVel[worldA] += fluxVec;
          OutColorWeighted[worldA] += col * weight;
          OutWeight[worldA] += weight;
        }

        if (simB >= 0 && simB != SentinelCellIndex && simB < SimToWorldIndex.Length)
        {
          int worldB = SimToWorldIndex[simB];
          if (worldB >= 0 && worldB < OutVel.Length)
          {
            OutVel[worldB] += fluxVec;
            OutColorWeighted[worldB] += col * weight;
            OutWeight[worldB] += weight;
          }
        }
        else if (worldA >= 0 && worldA < OutVel.Length)
        {
          // Neighbor is sentinel (outdoors/vacuum); step one cell along dirI if in bounds
          int nx = (worldA % MapWidth) + dirI.x;
          int nz = (worldA / MapWidth) + dirI.z;
          if (nx >= 0 && nx < MapWidth && nz >= 0 && nz < MapHeight)
          {
            int worldB = nz * MapWidth + nx;
            OutVel[worldB] += fluxVec;
            OutColorWeighted[worldB] += col * weight;
            OutWeight[worldB] += weight;
          }
        }
      }
    }
  }

  /// <summary>
  /// One pass of wall/room-aware orthogonal diffusion on the cell flow field.
  /// Repeated 4 times via ping-pong buffers so boundary fluxes spread smoothly into
  /// room interiors without leaking across airtight walls or closed doors.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct DiffuseFlowFieldJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;
    [ReadOnly] public NativeArray<float2> InVel;
    [ReadOnly] public NativeArray<float3> InColorWeighted;
    [ReadOnly] public NativeArray<float> InWeight;

    public NativeArray<float2> OutVel;
    public NativeArray<float3> OutColorWeighted;
    public NativeArray<float> OutWeight;

    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;

    public void Execute(int i)
    {
      int reg = WorldToRegionIndex[i];
      if (reg < 0 || reg >= RegionToRoomIndex.Length)
      {
        OutVel[i] = float2.zero;
        OutColorWeighted[i] = float3.zero;
        OutWeight[i] = 0f;
        return;
      }

      int centerRoom = (reg == SentinelRegionIndex) ? -2 : RegionToRoomIndex[reg];
      int x = i % MapWidth;
      int z = i / MapWidth;

      float2 velSum = InVel[i] * 2.0f;
      float3 colSum = InColorWeighted[i] * 2.0f;
      float wSum = InWeight[i] * 2.0f;
      float denom = 2.0f;

      // 4 orthogonal neighbors
      if (x > 0) Accumulate(i - 1, reg, centerRoom, ref velSum, ref colSum, ref wSum, ref denom);
      if (x + 1 < MapWidth) Accumulate(i + 1, reg, centerRoom, ref velSum, ref colSum, ref wSum, ref denom);
      if (z > 0) Accumulate(i - MapWidth, reg, centerRoom, ref velSum, ref colSum, ref wSum, ref denom);
      if (z + 1 < MapHeight) Accumulate(i + MapWidth, reg, centerRoom, ref velSum, ref colSum, ref wSum, ref denom);

      float inv = 1f / denom;
      OutVel[i] = velSum * inv;
      OutColorWeighted[i] = colSum * inv;
      OutWeight[i] = wSum * inv;
    }

    private void Accumulate(
        int nIdx,
        int centerReg,
        int centerRoom,
        ref float2 velSum,
        ref float3 colSum,
        ref float wSum,
        ref float denom)
    {
      int nReg = WorldToRegionIndex[nIdx];
      if (nReg < 0 || nReg >= RegionToRoomIndex.Length) return;

      if (nReg != centerReg)
      {
        int nRoom = (nReg == SentinelRegionIndex) ? -2 : RegionToRoomIndex[nReg];
        if (nRoom != centerRoom) return;
      }

      velSum += InVel[nIdx];
      colSum += InColorWeighted[nIdx];
      wSum += InWeight[nIdx];
      denom += 1f;
    }
  }

  /// <summary>
  /// Collects active interior flow cells for particle streamlines and a clean staggered
  /// cell grid (plus narrow doorway/vent choke points) for animated chevrons.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct GatherFlowFieldSamplesJob : IJob
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float2> FlowVel;
    [ReadOnly] public NativeArray<float3> FlowColorWeighted;
    [ReadOnly] public NativeArray<float> FlowWeight;

    public NativeList<FlowCellSample> OutFlowCells;
    public NativeList<FlowCellSample> OutFlowChevrons;

    public int MapWidth;
    public int MapHeight;
    public float MinCellFluxUMol;
    public float MinChevronFluxUMol;

    public void Execute()
    {
      int cellCount = MapWidth * MapHeight;
      for (int i = 0; i < cellCount; i++)
      {
        if (WorldToRegionIndex[i] < 0) continue;

        float2 v = FlowVel[i];
        float magSq = math.lengthsq(v);
        if (magSq < MinCellFluxUMol * MinCellFluxUMol) continue;

        float mag = math.sqrt(magSq);
        float2 dir = v * (1f / mag);
        float w = FlowWeight[i];
        float3 col = (w > 0.001f) ? (FlowColorWeighted[i] / w) : new float3(1f, 1f, 1f);

        int x = i % MapWidth;
        int z = i / MapWidth;
        var sample = new FlowCellSample
        {
          Position = new float3(x + 0.5f, 0f, z + 0.5f),
          Direction = dir,
          FluxMagnitude = mag,
          Color = col
        };

        OutFlowCells.Add(sample);

        if (mag < MinChevronFluxUMol) continue;

        // Staggered 3-tile grid so chevrons read as a clean, uniform cell field
        bool onStaggeredGrid = ((x + (z / 3)) % 3 == 0) && (z % 3 == 1);

        // Also show chevrons at narrow 1-tile doorways/breaches (walled on opposite sides)
        bool isChokepoint = false;
        if (!onStaggeredGrid && mag >= MinChevronFluxUMol * 2.5f && x > 0 && x + 1 < MapWidth && z > 0 && z + 1 < MapHeight)
        {
          bool wallEW = WorldToRegionIndex[i - 1] < 0 && WorldToRegionIndex[i + 1] < 0;
          bool wallNS = WorldToRegionIndex[i - MapWidth] < 0 && WorldToRegionIndex[i + MapWidth] < 0;
          isChokepoint = wallEW || wallNS;
        }

        if (onStaggeredGrid || isChokepoint)
        {
          OutFlowChevrons.Add(sample);
        }
      }
    }
  }
}
