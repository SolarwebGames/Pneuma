using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Data;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.UI
{
  /// <summary>
  /// Splats per-face gas flux onto every individual boundary cell pair (CellA and CellB)
  /// so multi-cell region faces seed the entire opening instead of a single midpoint.
  /// Tracks the active padded bounding box in <see cref="FlowBounds"/> so downstream
  /// diffusion and gather jobs skip quiet portions of the map (or early-out completely).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct SplatFlowFieldJob : IJob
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
    [ReadOnly] public NativeArray<float2> CellFanVelocity;
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;

    public NativeArray<float2> OutVel;
    public NativeArray<float3> OutColorWeighted;
    public NativeArray<float> OutWeight;

    // Ping-pong B buffers cleared over the previous tick's active bounds so boundary reads
    // in DiffuseFlowFieldJob never observe stale values from earlier ticks.
    public NativeArray<float2> ScratchVel;
    public NativeArray<float3> ScratchColorWeighted;
    public NativeArray<float> ScratchWeight;

    // 1-element array storing (minX, minZ, maxX, maxZ). Empty when maxX < minX.
    public NativeArray<int4> FlowBounds;

    public int FaceStride;
    public int GasCount;
    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;
    public float SentinelCellVolume;
    public int SentinelCellIndex;
    public float VisibilityThresholdUMol;
    public float MinPermeabilityThreshold;
    public int DiffusionPadding;

    public void Execute()
    {
      // Clear only the previous tick's active padded bounding box across both A and B buffers.
      int4 prev = FlowBounds[0];
      if (prev.z >= prev.x && prev.w >= prev.y)
      {
        int pMinX = math.clamp(prev.x, 0, MapWidth - 1);
        int pMaxX = math.clamp(prev.z, 0, MapWidth - 1);
        int pMinZ = math.clamp(prev.y, 0, MapHeight - 1);
        int pMaxZ = math.clamp(prev.w, 0, MapHeight - 1);
        int spanX = pMaxX - pMinX + 1;

        var velAPtr = (float2*)OutVel.GetUnsafePtr();
        var colAPtr = (float3*)OutColorWeighted.GetUnsafePtr();
        var wAPtr = (float*)OutWeight.GetUnsafePtr();
        var velBPtr = (float2*)ScratchVel.GetUnsafePtr();
        var colBPtr = (float3*)ScratchColorWeighted.GetUnsafePtr();
        var wBPtr = (float*)ScratchWeight.GetUnsafePtr();

        long velBytes = (long)spanX * sizeof(float2);
        long colBytes = (long)spanX * sizeof(float3);
        long wBytes = (long)spanX * sizeof(float);

        for (int z = pMinZ; z <= pMaxZ; z++)
        {
          int rowOffset = z * MapWidth + pMinX;
          UnsafeUtility.MemClear(velAPtr + rowOffset, velBytes);
          UnsafeUtility.MemClear(colAPtr + rowOffset, colBytes);
          UnsafeUtility.MemClear(wAPtr + rowOffset, wBytes);
          UnsafeUtility.MemClear(velBPtr + rowOffset, velBytes);
          UnsafeUtility.MemClear(colBPtr + rowOffset, colBytes);
          UnsafeUtility.MemClear(wBPtr + rowOffset, wBytes);
        }
      }

      int minX = MapWidth;
      int minZ = MapHeight;
      int maxX = -1;
      int maxZ = -1;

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

        // True per-cell flux magnitude so linear flux density is uniform across wide open seams and narrow vents
        float cellFlux = absNet / math.max(1, count);
        float2 fluxVec = dir * cellFlux;
        float3 col = (maxAbsFlux > 0f) ? GasOverlayColor[maxGasIdx] : new float3(1f, 1f, 1f);

        for (int i = 0; i < count; i++)
        {
          int simA = RegionFaceToCellSimA[offset + i];
          int simB = RegionFaceToCellSimB[offset + i];
          SplatCellPair(simA, simB, dirI, fluxVec, cellFlux, col, ref minX, ref minZ, ref maxX, ref maxZ);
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
        SplatCellPair(simA, simB, dirI, fluxVec, absNet, col, ref minX, ref minZ, ref maxX, ref maxZ);
      }

      // 3. Direct fan-jet cell velocity splat (so streamlines visualize indoor jets even within one static region)
      if (CellFanVelocity.IsCreated && WorldToRegionIndex.IsCreated && RegionPressureKpa.IsCreated)
      {
        int totalCells = math.min(CellFanVelocity.Length, OutVel.Length);
        float3 fanColor = new float3(0.65f, 0.90f, 1.0f);
        for (int wIdx = 0; wIdx < totalCells; wIdx++)
        {
          float2 fv = CellFanVelocity[wIdx];
          float speedSq = math.lengthsq(fv);
          if (speedSq < 0.0225f) continue; // 0.15 m/s cutoff
          float speed = math.sqrt(speedSq);

          int reg = WorldToRegionIndex[wIdx];
          if (reg < 0 || reg >= RegionPressureKpa.Length) continue;
          if (RegionPressureKpa[reg] < 1.0f) continue;

          // Scale fan speed (m/s) into the flow-field flux visual range (~25k µmol per m/s).
          float visualMag = speed * 25000f;
          float2 scaledVel = fv * (visualMag / speed);
          OutVel[wIdx] += scaledVel;
          OutColorWeighted[wIdx] += fanColor * visualMag;
          OutWeight[wIdx] += visualMag;

          int x = wIdx % MapWidth;
          int z = wIdx / MapWidth;
          if (x < minX) minX = x;
          if (x > maxX) maxX = x;
          if (z < minZ) minZ = z;
          if (z > maxZ) maxZ = z;
        }
      }

      if (maxX >= minX)
      {
        // Pad to match the diffusion pass count so flow spreads without clipping against FlowBounds
        int pad = math.max(1, DiffusionPadding > 0 ? DiffusionPadding : 4);
        FlowBounds[0] = new int4(
            math.max(0, minX - pad),
            math.max(0, minZ - pad),
            math.min(MapWidth - 1, maxX + pad),
            math.min(MapHeight - 1, maxZ + pad));
      }
      else
      {
        FlowBounds[0] = new int4(0, 0, -1, -1);
      }
    }

    private void SplatCellPair(
        int simA, int simB, int3 dirI, float2 fluxVec, float weight, float3 col,
        ref int minX, ref int minZ, ref int maxX, ref int maxZ)
    {
      if (simA >= 0 && simA != SentinelCellIndex && simA < SimToWorldIndex.Length)
      {
        int worldA = SimToWorldIndex[simA];
        if (worldA >= 0 && worldA < OutVel.Length)
        {
          OutVel[worldA] += fluxVec;
          OutColorWeighted[worldA] += col * weight;
          OutWeight[worldA] += weight;
          int ax = worldA % MapWidth;
          int az = worldA / MapWidth;
          if (ax < minX) minX = ax;
          if (ax > maxX) maxX = ax;
          if (az < minZ) minZ = az;
          if (az > maxZ) maxZ = az;
        }

        if (simB >= 0 && simB != SentinelCellIndex && simB < SimToWorldIndex.Length)
        {
          int worldB = SimToWorldIndex[simB];
          if (worldB >= 0 && worldB < OutVel.Length)
          {
            OutVel[worldB] += fluxVec;
            OutColorWeighted[worldB] += col * weight;
            OutWeight[worldB] += weight;
            int bx = worldB % MapWidth;
            int bz = worldB / MapWidth;
            if (bx < minX) minX = bx;
            if (bx > maxX) maxX = bx;
            if (bz < minZ) minZ = bz;
            if (bz > maxZ) maxZ = bz;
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
            if (nx < minX) minX = nx;
            if (nx > maxX) maxX = nx;
            if (nz < minZ) minZ = nz;
            if (nz > maxZ) maxZ = nz;
          }
        }
      }
    }
  }

  /// <summary>
  /// One pass of wall/room-aware isotropic 8-neighbor diffusion on the cell flow field.
  /// Parallelized per row (arrayLength = MapHeight) and restricted to the active
  /// padded bounding box in <see cref="FlowBounds"/>. Repeated via ping-pong
  /// buffers so boundary fluxes spread smoothly into room interiors without leaking
  /// across airtight walls or closed doors.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct DiffuseFlowFieldJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;
    [ReadOnly] public NativeArray<float2> InVel;
    [ReadOnly] public NativeArray<float3> InColorWeighted;
    [ReadOnly] public NativeArray<float> InWeight;
    [ReadOnly] public NativeArray<int4> FlowBounds;

    [NativeDisableParallelForRestriction] public NativeArray<float2> OutVel;
    [NativeDisableParallelForRestriction] public NativeArray<float3> OutColorWeighted;
    [NativeDisableParallelForRestriction] public NativeArray<float> OutWeight;

    public int MapWidth;
    public int MapHeight;
    public int SentinelRegionIndex;

    public void Execute(int z)
    {
      int4 bounds = FlowBounds[0];
      if (bounds.z < bounds.x || z < bounds.y || z > bounds.w) return;

      int width = MapWidth;
      int height = MapHeight;
      int rowStart = z * width;
      int minX = bounds.x;
      int maxX = bounds.z;
      bool hasDown = z > 0;
      bool hasUp = z + 1 < height;

      for (int x = minX; x <= maxX; x++)
      {
        int i = rowStart + x;

        // Fast zero-skip: if cell and all 8 neighbors have zero flow weight,
        // output is guaranteed zero without region/room lookups or division.
        float wCenter = InWeight[i];
        bool hasLeft = x > 0;
        bool hasRight = x + 1 < width;
        bool anyFlow = wCenter != 0f
            || (hasLeft && InWeight[i - 1] != 0f)
            || (hasRight && InWeight[i + 1] != 0f)
            || (hasDown && InWeight[i - width] != 0f)
            || (hasUp && InWeight[i + width] != 0f)
            || (hasDown && hasLeft && InWeight[i - width - 1] != 0f)
            || (hasDown && hasRight && InWeight[i - width + 1] != 0f)
            || (hasUp && hasLeft && InWeight[i + width - 1] != 0f)
            || (hasUp && hasRight && InWeight[i + width + 1] != 0f);

        if (!anyFlow)
        {
          OutVel[i] = float2.zero;
          OutColorWeighted[i] = float3.zero;
          OutWeight[i] = 0f;
          continue;
        }

        int reg = WorldToRegionIndex[i];
        if (reg < 0 || reg >= RegionToRoomIndex.Length)
        {
          OutVel[i] = float2.zero;
          OutColorWeighted[i] = float3.zero;
          OutWeight[i] = 0f;
          continue;
        }

        int centerRoom = (reg == SentinelRegionIndex) ? -2 : RegionToRoomIndex[reg];

        float2 velSum = InVel[i];
        float3 colSum = InColorWeighted[i];
        float wSum = wCenter;
        float denom = 1.0f;

        // 4 orthogonal neighbors (weight 1.0)
        if (hasLeft) Accumulate(i - 1, reg, centerRoom, 1.0f, ref velSum, ref colSum, ref wSum, ref denom);
        if (hasRight) Accumulate(i + 1, reg, centerRoom, 1.0f, ref velSum, ref colSum, ref wSum, ref denom);
        if (hasDown) Accumulate(i - width, reg, centerRoom, 1.0f, ref velSum, ref colSum, ref wSum, ref denom);
        if (hasUp) Accumulate(i + width, reg, centerRoom, 1.0f, ref velSum, ref colSum, ref wSum, ref denom);

        // 4 diagonal neighbors (weight 0.5) for isotropic spread instead of axis-aligned crosses
        if (hasDown && hasLeft) Accumulate(i - width - 1, reg, centerRoom, 0.5f, ref velSum, ref colSum, ref wSum, ref denom);
        if (hasDown && hasRight) Accumulate(i - width + 1, reg, centerRoom, 0.5f, ref velSum, ref colSum, ref wSum, ref denom);
        if (hasUp && hasLeft) Accumulate(i + width - 1, reg, centerRoom, 0.5f, ref velSum, ref colSum, ref wSum, ref denom);
        if (hasUp && hasRight) Accumulate(i + width + 1, reg, centerRoom, 0.5f, ref velSum, ref colSum, ref wSum, ref denom);

        float inv = 1f / denom;
        OutVel[i] = velSum * inv;
        OutColorWeighted[i] = colSum * inv;
        OutWeight[i] = wSum * inv;
      }
    }

    private void Accumulate(
        int nIdx,
        int centerReg,
        int centerRoom,
        float weight,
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

      velSum += InVel[nIdx] * weight;
      colSum += InColorWeighted[nIdx] * weight;
      wSum += InWeight[nIdx] * weight;
      denom += weight;
    }
  }

  /// <summary>
  /// Collects active interior flow cells for particle streamlines and a clean staggered
  /// cell grid (plus narrow doorway/vent choke points) for animated chevrons.
  /// Scans only the active padded bounding box in <see cref="FlowBounds"/>.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct GatherFlowFieldSamplesJob : IJob
  {
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float2> FlowVel;
    [ReadOnly] public NativeArray<float3> FlowColorWeighted;
    [ReadOnly] public NativeArray<float> FlowWeight;
    [ReadOnly] public NativeArray<int4> FlowBounds;

    public NativeList<FlowCellSample> OutFlowCells;
    public NativeList<FlowCellSample> OutFlowChevrons;

    public int MapWidth;
    public int MapHeight;
    public float MinCellFluxUMol;
    public float MinChevronFluxUMol;

    public void Execute()
    {
      int4 bounds = FlowBounds[0];
      if (bounds.z < bounds.x || bounds.w < bounds.y) return;

      int width = MapWidth;
      int height = MapHeight;
      float minCellSq = MinCellFluxUMol * MinCellFluxUMol;

      for (int z = bounds.y; z <= bounds.w; z++)
      {
        int rowStart = z * width;
        for (int x = bounds.x; x <= bounds.z; x++)
        {
          int i = rowStart + x;
          if (WorldToRegionIndex[i] < 0) continue;

          float2 v = FlowVel[i];
          float magSq = math.lengthsq(v);
          if (magSq < minCellSq) continue;

          float mag = math.sqrt(magSq);
          float2 dir = v * (1f / mag);
          float w = FlowWeight[i];
          float3 col = (w > 0.001f) ? (FlowColorWeighted[i] / w) : new float3(1f, 1f, 1f);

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
          if (!onStaggeredGrid && mag >= MinChevronFluxUMol * 2.5f && x > 0 && x + 1 < width && z > 0 && z + 1 < height)
          {
            bool wallEW = WorldToRegionIndex[i - 1] < 0 && WorldToRegionIndex[i + 1] < 0;
            bool wallNS = WorldToRegionIndex[i - width] < 0 && WorldToRegionIndex[i + width] < 0;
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
}
