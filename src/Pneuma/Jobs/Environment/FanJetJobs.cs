using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.MathA;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Environment
{
  /// <summary>
  /// Ray-marches each active <see cref="FanSource"/> into the per-cell <see cref="CellFanVelocity"/>
  /// vector field (m/s), applying Abramovich–Schlichting free-jet decay, confined-duct Darcy–Weisbach
  /// transition in hallways, obstacle occlusion (with open-vent permeability pass-through), rarefied
  /// vacuum attenuation, and per-region momentum aggregation (<see cref="RegionFanDriftVel"/>).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct ComputeCellFanVelocityJob : IJob
  {
    [ReadOnly] public NativeArray<FanSource> ActiveFans;
    [ReadOnly] public NativeArray<byte> BlocksWind;
    /// <summary>Optional per-cell gas permeability from TopologyBuffer; lets jets pass open vents.</summary>
    [ReadOnly] public NativeArray<float> CellGasPermeability;
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float2> CellFanVelocity;
    /// <summary>
    /// One bit per world cell, set for each cell a jet reached. On entry it names the cells the last
    /// run wrote; only those are zeroed, since jets cover a tiny part of a map.
    /// </summary>
    public NativeArray<ulong> TouchedCells;
    public NativeArray<float2> RegionFanDriftVel;

    public int MapWidth;
    public int MapHeight;
    public int LiveRegionEnd;
    public int SentinelRegionIndex;

    public void Execute()
    {
      int cellCount = CellFanVelocity.Length;
      for (int w = 0; w < TouchedCells.Length; w++)
      {
        ulong bits = TouchedCells[w];
        if (bits == 0) continue;
        TouchedCells[w] = 0;
        for (; bits != 0; bits &= bits - 1)
          CellFanVelocity[(w << 6) + math.tzcnt(bits)] = float2.zero;
      }

      int regLen = math.min(LiveRegionEnd, RegionFanDriftVel.Length);
      if (regLen > 0)
      {
        UnsafeUtility.MemClear(RegionFanDriftVel.GetUnsafePtr(), (long)regLen * sizeof(float2));
      }
      if (SentinelRegionIndex >= 0 && SentinelRegionIndex < RegionFanDriftVel.Length)
      {
        RegionFanDriftVel[SentinelRegionIndex] = float2.zero;
      }

      int fanCount = ActiveFans.Length;
      if (fanCount == 0) return;

      for (int f = 0; f < fanCount; f++)
      {
        FanSource fan = ActiveFans[f];
        if (fan.OriginWorldIdx < 0 || fan.OriginWorldIdx >= cellCount) continue;
        if (fan.ExitVelocityMS <= 0f || fan.NozzleDiameterM <= 0f || fan.MaxRangeM <= 0f) continue;

        int originReg = -1;
        float pressureScale = 1f;
        if (WorldToRegionIndex.IsCreated && PressureKpa.IsCreated && fan.OriginWorldIdx < WorldToRegionIndex.Length)
        {
          originReg = WorldToRegionIndex[fan.OriginWorldIdx];
          if (originReg >= 0 && originReg < PressureKpa.Length)
          {
            float pKpa = PressureKpa[originReg];
            if (pKpa <= 1e-4f) continue;
            if (pKpa < ThermalMath.RarefiedFilmPressureKpa)
            {
              pressureScale = math.saturate(pKpa / ThermalMath.RarefiedFilmPressureKpa);
            }
          }
        }

        float dirLenSq = math.lengthsq(fan.Direction);
        if (dirLenSq < 1e-6f) continue;
        float2 dir = fan.Direction * (1f / math.sqrt(dirLenSq));
        float2 perp = new float2(-dir.y, dir.x);

        // Accumulate kinematic momentum flux J_kin = A_0 * U_eff^2 * dir into the fan's region so
        // aligned downstream/upstream region faces still advect even if the local jet core stays inside 1 region.
        if (originReg >= 0 && originReg < regLen && originReg != SentinelRegionIndex)
        {
          float a0 = 0.25f * System.MathF.PI * fan.NozzleDiameterM * fan.NozzleDiameterM;
          float uEff = fan.ExitVelocityMS * pressureScale;
          RegionFanDriftVel[originReg] += dir * (a0 * uEff * uEff);
        }

        int ox = fan.OriginWorldIdx % MapWidth;
        int oz = fan.OriginWorldIdx / MapWidth;

        // Seed the origin cell itself (axialDist = 0.5 m) so faces leaving the fan's own cell carry the jet.
        float uOrigin = FanJetMath.ComputeCellVelocityMS(
          0.5f, 0f, fan.NozzleDiameterM, fan.ExitVelocityMS, fan.SpreadingRate, fan.CoreLengthFactor) * pressureScale;
        if (uOrigin > 0f)
        {
          CellFanVelocity[fan.OriginWorldIdx] += dir * uOrigin;
          TouchedCells[fan.OriginWorldIdx >> 6] |= 1UL << (fan.OriginWorldIdx & 63);
        }

        // Allow confined corridors to carry momentum up to 2x free-jet range (attenuated by Darcy-Weisbach friction).
        int maxStepsFree = math.max(1, (int)math.ceil(fan.MaxRangeM));
        int maxStepsConfined = math.max(maxStepsFree, (int)math.ceil(fan.MaxRangeM * 2f));
        float maxRangeConfined = fan.MaxRangeM * 2f;

        for (int step = 1; step <= maxStepsConfined; step++)
        {
          float axialM = step;
          int centerX = ox + (int)math.round(dir.x * step);
          int centerZ = oz + (int)math.round(dir.y * step);

          // Probe transverse walls around the jet centerline to detect corridor confinement (width <= 6 m).
          bool confined = ProbeCorridorWidth(centerX, centerZ, perp, out float corridorWidthM);
          if (!confined && step > maxStepsFree) break;

          int maxLat = FanJetMath.MaxLateralRadiusCells(axialM, fan.NozzleDiameterM, fan.SpreadingRate);
          if (confined) maxLat = math.max(maxLat, math.min(4, (int)math.ceil(corridorWidthM)));

          bool anyHitAtStep = false;
          for (int lat = -maxLat; lat <= maxLat; lat++)
          {
            int cx = ox + (int)math.round(dir.x * step + perp.x * lat);
            int cz = oz + (int)math.round(dir.y * step + perp.y * lat);
            if (cx < 0 || cx >= MapWidth || cz < 0 || cz >= MapHeight) continue;

            int targetIdx = cz * MapWidth + cx;
            if (IsCellBlocked(targetIdx)) continue;
            if (IsRayBlocked(ox, oz, cx, cz)) continue;

            float dx = cx - ox;
            float dz = cz - oz;
            float projAxial = dx * dir.x + dz * dir.y;
            if (projAxial <= 0f || projAxial > (confined ? maxRangeConfined : fan.MaxRangeM)) continue;
            float projLat = math.abs(dx * perp.x + dz * perp.y);

            float uFree = (projAxial <= fan.MaxRangeM)
              ? FanJetMath.ComputeCellVelocityMS(
                  projAxial, projLat, fan.NozzleDiameterM, fan.ExitVelocityMS,
                  fan.SpreadingRate, fan.CoreLengthFactor)
              : 0f;

            float uDuct = 0f;
            if (confined && projLat <= corridorWidthM * 0.5f + 0.5f)
            {
              uDuct = FanJetMath.ComputeConfinedDuctVelocityMS(
                projAxial, corridorWidthM, fan.NozzleDiameterM, fan.ExitVelocityMS);
            }

            float uCell = math.max(uFree, uDuct) * pressureScale;
            if (uCell > 0f)
            {
              CellFanVelocity[targetIdx] += dir * uCell;
              TouchedCells[targetIdx >> 6] |= 1UL << (targetIdx & 63);
              anyHitAtStep = true;
            }
          }

          if (!anyHitAtStep) break;
        }
      }

      // Convert accumulated kinematic momentum flux J_kin per region into induced drift velocity (m/s).
      for (int r = 0; r < regLen; r++)
      {
        float2 jKin = RegionFanDriftVel[r];
        if (math.lengthsq(jKin) <= 1e-8f) continue;
        float vol = (RegionVolumes.IsCreated && r < RegionVolumes.Length) ? RegionVolumes[r] : FanJetMath.CellCrossSectionAreaM2;
        RegionFanDriftVel[r] = FanJetMath.ComputeRegionDriftVelocity(jKin, vol);
      }
    }

    private bool ProbeCorridorWidth(int cx, int cz, float2 perp, out float widthM)
    {
      widthM = 0f;
      if (cx < 0 || cx >= MapWidth || cz < 0 || cz >= MapHeight) return false;

      const int maxProbe = 4;
      int negDist = -1;
      int posDist = -1;

      for (int d = 1; d <= maxProbe; d++)
      {
        int nx = cx + (int)math.round(perp.x * d);
        int nz = cz + (int)math.round(perp.y * d);
        if (nx < 0 || nx >= MapWidth || nz < 0 || nz >= MapHeight) return false;
        if (IsCellBlocked(nz * MapWidth + nx))
        {
          posDist = d - 1;
          break;
        }
      }

      for (int d = 1; d <= maxProbe; d++)
      {
        int nx = cx - (int)math.round(perp.x * d);
        int nz = cz - (int)math.round(perp.y * d);
        if (nx < 0 || nx >= MapWidth || nz < 0 || nz >= MapHeight) return false;
        if (IsCellBlocked(nz * MapWidth + nx))
        {
          negDist = d - 1;
          break;
        }
      }

      if (posDist >= 0 && negDist >= 0)
      {
        widthM = 1f + posDist + negDist;
        return widthM <= 6f;
      }
      return false;
    }

    /// <summary>
    /// A cell blocks the fan jet when BlocksWind is set AND it is not an open gas-permeable vent/doorway.
    /// </summary>
    private bool IsCellBlocked(int worldIdx)
    {
      if (!BlocksWind.IsCreated || BlocksWind[worldIdx] == 0) return false;
      if (CellGasPermeability.IsCreated && worldIdx < CellGasPermeability.Length && CellGasPermeability[worldIdx] > 0.05f)
        return false;
      return true;
    }

    private bool IsRayBlocked(int x0, int z0, int x1, int z1)
    {
      if (!BlocksWind.IsCreated) return false;
      int dx = math.abs(x1 - x0);
      int dz = math.abs(z1 - z0);
      int sx = x0 < x1 ? 1 : -1;
      int sz = z0 < z1 ? 1 : -1;
      int err = dx - dz;

      int x = x0;
      int z = z0;
      while (x != x1 || z != z1)
      {
        int e2 = 2 * err;
        if (e2 > -dz)
        {
          err -= dz;
          x += sx;
        }
        if (e2 < dx)
        {
          err += dx;
          z += sz;
        }
        if (x == x1 && z == z1) break;
        if (x < 0 || x >= MapWidth || z < 0 || z >= MapHeight) return true;
        if (IsCellBlocked(z * MapWidth + x)) return true;
      }
      return false;
    }
  }

  /// <summary>
  /// Projects per-cell <see cref="CellFanVelocity"/> and region-scale <see cref="RegionFanDriftVel"/>
  /// onto static region faces so fans drive advection both when their jet directly crosses a face
  /// and when their momentum pushes/pulls air through aligned faces of their enclosing region.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ProjectFanVelocityToFacesJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<byte> FaceType;
    [ReadOnly] public NativeArray<int> RegionFaceToCellOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceToCellCounts;
    [ReadOnly] public NativeArray<int> RegionFaceToCellSimA;
    [ReadOnly] public NativeArray<int> RegionFaceToCellSimB;
    [ReadOnly] public NativeArray<int> SimToWorldIndex;
    [ReadOnly] public NativeArray<int3> FaceDirection;
    [ReadOnly] public NativeArray<float2> CellFanVelocity;
    [ReadOnly] public NativeArray<float2> RegionFanDriftVel;

    public int SentinelCellIndex;

    [WriteOnly] public NativeArray<float> FaceFanVelocityNormal;
    [WriteOnly] public NativeArray<float> FaceFanSpeed;

    public void Execute(int fIdx)
    {
      if (FaceType[fIdx] != 0)
      {
        FaceFanVelocityNormal[fIdx] = 0f;
        FaceFanSpeed[fIdx] = 0f;
        return;
      }

      int3 dirI = FaceDirection[fIdx];
      float2 rawDir = new float2(dirI.x, dirI.z);
      float dirLenSq = math.lengthsq(rawDir);
      if (dirLenSq < 1e-6f)
      {
        FaceFanVelocityNormal[fIdx] = 0f;
        FaceFanSpeed[fIdx] = 0f;
        return;
      }
      float2 faceDir = rawDir * (1f / math.sqrt(dirLenSq));

      float localNormal = 0f;
      float localSpeed = 0f;

      int count = RegionFaceToCellCounts[fIdx];
      if (count > 0)
      {
        int offset = RegionFaceToCellOffsets[fIdx];
        int cellLen = CellFanVelocity.Length;
        int simLen = SimToWorldIndex.Length;

        float sumNormal = 0f;
        float sumSpeed = 0f;
        for (int i = 0; i < count; i++)
        {
          int simA = RegionFaceToCellSimA[offset + i];
          int simB = RegionFaceToCellSimB[offset + i];

          float2 vA = float2.zero;
          bool hasA = false;
          if (simA >= 0 && simA != SentinelCellIndex && simA < simLen)
          {
            int worldA = SimToWorldIndex[simA];
            if (worldA >= 0 && worldA < cellLen)
            {
              vA = CellFanVelocity[worldA];
              hasA = true;
            }
          }

          float2 vB = vA;
          if (simB >= 0 && simB != SentinelCellIndex && simB < simLen)
          {
            int worldB = SimToWorldIndex[simB];
            if (worldB >= 0 && worldB < cellLen)
            {
              vB = CellFanVelocity[worldB];
              if (!hasA) vA = vB;
            }
          }

          float2 vFace = (vA + vB) * 0.5f;
          sumNormal += vFace.x * faceDir.x + vFace.y * faceDir.y;
          sumSpeed += math.sqrt(math.lengthsq(vFace));
        }

        float invCount = 1f / count;
        localNormal = sumNormal * invCount;
        localSpeed = sumSpeed * invCount;
      }

      // Region-level momentum projection: ensures a fan whose local jet stays inside its own
      // region still pushes air out aligned downstream faces and draws makeup air from upstream faces.
      float inducedNormal = 0f;
      float inducedSpeed = 0f;
      if (RegionFanDriftVel.IsCreated && FaceRegionA.IsCreated && FaceRegionB.IsCreated)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];
        float2 dA = (iA >= 0 && iA < RegionFanDriftVel.Length) ? RegionFanDriftVel[iA] : float2.zero;
        float2 dB = (iB >= 0 && iB < RegionFanDriftVel.Length) ? RegionFanDriftVel[iB] : float2.zero;
        float2 avgDrift = (dA + dB) * 0.5f;
        inducedNormal = avgDrift.x * faceDir.x + avgDrift.y * faceDir.y;
        inducedSpeed = math.sqrt(math.lengthsq(avgDrift));
      }

      FaceFanVelocityNormal[fIdx] = math.abs(localNormal) >= math.abs(inducedNormal) ? localNormal : inducedNormal;
      FaceFanSpeed[fIdx] = math.max(localSpeed, inducedSpeed);
    }
  }

  /// <summary>
  /// Projects per-cell <see cref="CellFanVelocity"/> and region-scale <see cref="RegionFanDriftVel"/>
  /// onto live dynamic faces via their source edges.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ProjectFanVelocityToDynamicFacesJob : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<byte> FaceType;
    [ReadOnly] public NativeArray<int> FaceSourceEdge;
    [ReadOnly] public NativeArray<int> CellFaceCellA;
    [ReadOnly] public NativeArray<int> CellFaceCellB;
    [ReadOnly] public NativeArray<int3> CellFaceDirection;
    [ReadOnly] public NativeArray<int> SimToWorldIndex;
    [ReadOnly] public NativeArray<float2> CellFanVelocity;
    [ReadOnly] public NativeArray<float2> RegionFanDriftVel;

    public int SentinelCellIndex;

    [WriteOnly] public NativeArray<float> FaceFanVelocityNormal;
    [WriteOnly] public NativeArray<float> FaceFanSpeed;

    public void Execute(int fIdx)
    {
      if (FaceType[fIdx] != 0)
      {
        FaceFanVelocityNormal[fIdx] = 0f;
        FaceFanSpeed[fIdx] = 0f;
        return;
      }

      int edge = FaceSourceEdge[fIdx];
      if (edge < 0 || edge >= CellFaceDirection.Length)
      {
        FaceFanVelocityNormal[fIdx] = 0f;
        FaceFanSpeed[fIdx] = 0f;
        return;
      }

      int3 dirI = CellFaceDirection[edge];
      float2 rawDir = new float2(dirI.x, dirI.z);
      float dirLenSq = math.lengthsq(rawDir);
      if (dirLenSq < 1e-6f)
      {
        FaceFanVelocityNormal[fIdx] = 0f;
        FaceFanSpeed[fIdx] = 0f;
        return;
      }
      float2 faceDir = rawDir * (1f / math.sqrt(dirLenSq));

      int simA = CellFaceCellA[edge];
      int simB = CellFaceCellB[edge];
      int cellLen = CellFanVelocity.Length;
      int simLen = SimToWorldIndex.Length;

      float2 vA = float2.zero;
      bool hasA = false;
      if (simA >= 0 && simA != SentinelCellIndex && simA < simLen)
      {
        int worldA = SimToWorldIndex[simA];
        if (worldA >= 0 && worldA < cellLen)
        {
          vA = CellFanVelocity[worldA];
          hasA = true;
        }
      }

      float2 vB = vA;
      if (simB >= 0 && simB != SentinelCellIndex && simB < simLen)
      {
        int worldB = SimToWorldIndex[simB];
        if (worldB >= 0 && worldB < cellLen)
        {
          vB = CellFanVelocity[worldB];
          if (!hasA) vA = vB;
        }
      }

      float2 vFace = (vA + vB) * 0.5f;
      float localNormal = vFace.x * faceDir.x + vFace.y * faceDir.y;
      float localSpeed = math.sqrt(math.lengthsq(vFace));

      float inducedNormal = 0f;
      float inducedSpeed = 0f;
      if (RegionFanDriftVel.IsCreated && FaceRegionA.IsCreated && FaceRegionB.IsCreated)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];
        float2 dA = (iA >= 0 && iA < RegionFanDriftVel.Length) ? RegionFanDriftVel[iA] : float2.zero;
        float2 dB = (iB >= 0 && iB < RegionFanDriftVel.Length) ? RegionFanDriftVel[iB] : float2.zero;
        float2 avgDrift = (dA + dB) * 0.5f;
        inducedNormal = avgDrift.x * faceDir.x + avgDrift.y * faceDir.y;
        inducedSpeed = math.sqrt(math.lengthsq(avgDrift));
      }

      FaceFanVelocityNormal[fIdx] = math.abs(localNormal) >= math.abs(inducedNormal) ? localNormal : inducedNormal;
      FaceFanSpeed[fIdx] = math.max(localSpeed, inducedSpeed);
    }
  }

  /// <summary>
  /// Aggregates cell-level fan speeds into per-region <see cref="RegionMeanAirSpeedMS"/> so
  /// forced-convection surface films and operative temperature reflect airflow in each region.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct AggregateRegionAirSpeedJob : IJob
  {
    [ReadOnly] public NativeArray<float2> CellFanVelocity;
    /// <summary>Cells with a jet, from <see cref="ComputeCellFanVelocityJob.TouchedCells"/>; every other cell is still air.</summary>
    [ReadOnly] public NativeArray<ulong> TouchedCells;
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float> RegionMeanAirSpeedMS;

    public int LiveRegionEnd;
    public int SentinelRegionIndex;

    public void Execute()
    {
      int len = math.min(LiveRegionEnd, RegionMeanAirSpeedMS.Length);
      if (len > 0)
      {
        UnsafeUtility.MemClear(RegionMeanAirSpeedMS.GetUnsafePtr(), (long)len * sizeof(float));
      }
      if (SentinelRegionIndex >= 0 && SentinelRegionIndex < RegionMeanAirSpeedMS.Length)
      {
        RegionMeanAirSpeedMS[SentinelRegionIndex] = 0f;
      }

      int cellCount = math.min(CellFanVelocity.Length, WorldToRegionIndex.Length);
      // Ascending cell order, as a full scan would visit them, so the float sums do not change.
      for (int w = 0; w < TouchedCells.Length; w++)
      {
        for (ulong bits = TouchedCells[w]; bits != 0; bits &= bits - 1)
        {
          int i = (w << 6) + math.tzcnt(bits);
          if (i >= cellCount) break;
          float speedSq = math.lengthsq(CellFanVelocity[i]);
          if (speedSq <= 1e-6f) continue;

          int reg = WorldToRegionIndex[i];
          if (reg < 0 || reg >= len || reg == SentinelRegionIndex) continue;

          RegionMeanAirSpeedMS[reg] += math.sqrt(speedSq);
        }
      }

      for (int r = 0; r < len; r++)
      {
        float sum = RegionMeanAirSpeedMS[r];
        if (sum <= 0f) continue;
        float approxCells = math.max(1f, RegionVolumes[r] / FanJetMath.CellCrossSectionAreaM2);
        RegionMeanAirSpeedMS[r] = sum / approxCells;
      }
    }
  }
}
