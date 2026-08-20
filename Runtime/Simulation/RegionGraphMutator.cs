using System;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Grid;
using Unity.Mathematics;
using UnityEngine;

namespace SolarWeb.Pneuma.Simulation
{
  /// <summary>
  /// Main-thread utility for dynamic region split and merge operations.
  /// Must be called on the main thread with all jobs complete.
  /// </summary>
  public class RegionGraphMutator
  {
    private const int HysteresisTicks = 10;

    private AtmosphereGrid State => manager.State;
    private readonly AtmosphereManager manager;

    public RegionGraphMutator(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    // ── Public API ──────────────────────────────────────────────────────────

    /// <summary>
    /// Queue a world cell for splitting into a dynamic mini-region.
    /// Safe to call during topology events (breach handling, TopologyMapper).
    /// The split is deferred until ProcessQueue() is called.
    /// </summary>
    public void EnqueueSplit(int worldIdx)
    {
      if (worldIdx < 0 || worldIdx >= State.WorldCellCount)
        return;

      int existingReg = State.GridLookups.WorldToRegionIndex[worldIdx];

      // Already dynamic — skip
      if (existingReg >= State.DynamicRegionPoolStart && existingReg < State.SentinelRegionIndex)
        return;

      // No valid static region — skip
      if (existingReg < 0 || existingReg >= State.SimRegionCount)
        return;

      // Pool cap guard
      if (State.DynRegionCount >= AtmosphereGrid.MaxDynRegions - 1)
      {
        Debug.LogWarning($"[RegionGraphMutator] Dynamic region pool exhausted — skipping split for worldIdx {worldIdx}");
        return;
      }

      State.DynamicRegions.PendingSplitWorldIndices.Add(worldIdx);
    }

    /// <summary>
    /// Drain PendingSplitWorldIndices and materialise each split.
    /// Call once per tick on the main thread, BEFORE scheduling diffusion jobs.
    /// After this returns, DynFaceGasFlux and DynFaceThermalFlux are sized correctly.
    /// </summary>
    public void ProcessQueue()
    {
      var splitIndices = State.DynamicRegions.PendingSplitWorldIndices;
      for (int i = 0; i < splitIndices.Length; i++)
        ProcessSplit(splitIndices[i]);
      splitIndices.Clear();

      while (State.Events.PendingInjections.TryDequeue(out var req))
        ProcessInjection(req);
    }

    /// <summary>
    /// Drain DynMergeQueue, merging each equilibrated dynamic region back into its parent.
    /// Call once per tick on the main thread, AFTER all dynamic face flux jobs complete.
    /// </summary>
    public void AbsorbEquilibrated()
    {
      var mergeQueue = State.DynamicRegions.MergeQueue;
      for (int i = 0; i < mergeQueue.Length; i++)
        AbsorbRegion(mergeQueue[i]);
      mergeQueue.Clear();
    }

    /// <summary>
    /// Merges EVERY live dynamic region back into its parent, regardless of equilibrium state.
    ///
    /// Call before anything that discards or snapshots the grid. The dynamic pool is not carried
    /// across a topology rebuild — TransferStateFromSnapshot skips any cell whose old region index
    /// is in the pool, and the old grid is then disposed — nor across a save, which only emits
    /// state for static regions. A region left live at that moment has its gas destroyed outright.
    ///
    /// AbsorbEquilibrated is not sufficient: it only drains regions that reached equilibrium, and
    /// a continuously heated cell is by definition never in thermal equilibrium with its parent,
    /// so it would remain live forever.
    ///
    /// Set <paramref name="discardPendingSplits"/> only when the grid itself is being replaced —
    /// those indices are re-seeded against the new grid by the caller. On a save the grid survives,
    /// so queued splits are still legitimate work and must be left alone.
    /// </summary>
    public void AbsorbAll(bool discardPendingSplits = false)
    {
      for (int slot = 0; slot < AtmosphereGrid.MaxDynRegions; slot++)
      {
        if (State.DynamicRegions.Parent[slot] < 0) continue;
        AbsorbRegion(State.DynamicRegionPoolStart + slot);
      }

      // Every region is now absorbed, so any queued merge index refers to a freed slot.
      State.DynamicRegions.MergeQueue.Clear();

      if (discardPendingSplits)
        State.DynamicRegions.PendingSplitWorldIndices.Clear();
    }

    // ── Split ───────────────────────────────────────────────────────────────

    private void ProcessSplit(int worldIdx)
    {
      int parentRegIdx = State.GridLookups.WorldToRegionIndex[worldIdx];

      // Re-validate: must still point to a static region (state may have changed since enqueue)
      if (parentRegIdx < 0 || parentRegIdx >= State.SimRegionCount)
        return;

      // Find a free dynamic pool slot (scan for DynRegionParent[slot] == -1)
      int slot = FindFreeSlot();
      if (slot == -1)
      {
        Debug.LogWarning("[RegionGraphMutator] No free dynamic region slot.");
        return;
      }

      int dynRegIdx = State.DynamicRegionPoolStart + slot;

      // ── Extract proportional gas from parent ──────────────────────────
      float cellVol = State.WorldPhysicsBuffer.CellVolumes[worldIdx];
      float parentVol = State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx];
      float frac = (parentVol > 1e-6f) ? Math.Min(cellVol / parentVol, 1f) : 0f;

      for (int g = 0; g < State.GasCount; g++)
      {
        int parentIdx = State.GetRegionUMoleIndex(g, parentRegIdx);
        int dynIdx = State.GetRegionUMoleIndex(g, dynRegIdx);

        long parentAmt = State.RegionGasComposition.uMoles[parentIdx];
        long extracted = (long)(parentAmt * frac);

        State.RegionGasComposition.uMoles[dynIdx] = extracted;
        State.RegionGasComposition.uMoles[parentIdx] = parentAmt - extracted;
      }

      // Keep TotalUMoles consistent (will be recomputed by SyncRegionTotalMoles next tick)
      long parentTotal = State.RegionGasComposition.TotalUMoles[parentRegIdx];
      long dynTotal = (long)(parentTotal * frac);
      State.RegionGasComposition.TotalUMoles[dynRegIdx] = dynTotal;
      State.RegionGasComposition.TotalUMoles[parentRegIdx] = parentTotal - dynTotal;

      // ── Copy temperature and volume ───────────────────────────────────
      float parentTempK = State.RegionPhysicsBuffer.TemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.MaxPressureKpa[dynRegIdx] = State.RegionPhysicsBuffer.MaxPressureKpa[parentRegIdx];
      State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] = parentTempK;
      State.RegionPhysicsBuffer.PreviousTemperatureK[dynRegIdx] = parentTempK;
      if (State.RegionPhysicsBuffer.RoomCurrentTemperatureK.IsCreated && parentRegIdx < State.RegionPhysicsBuffer.RoomCurrentTemperatureK.Length)
      {
        State.RegionPhysicsBuffer.RoomCurrentTemperatureK[dynRegIdx] = State.RegionPhysicsBuffer.RoomCurrentTemperatureK[parentRegIdx];
      }
      State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx] = cellVol;
      State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx] -= cellVol;

      float parentECap = State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx];
      float dynECap = parentECap * frac;
      State.RegionPhysicsBuffer.EnclosingThermalCapacity[dynRegIdx] = dynECap;
      State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx] = parentECap - dynECap;

      float parentICap = State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx];
      float dynICap = parentICap * frac;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[dynRegIdx] = dynICap;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx] = parentICap - dynICap;

      float parentETemp = State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx] = parentETemp;
      State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[dynRegIdx] = parentETemp;

      float parentITemp = State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx] = parentITemp;
      State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[dynRegIdx] = parentITemp;

      float parentECond = State.RegionPhysicsBuffer.EnclosingThermalConductance[parentRegIdx];
      float dynECond = parentECond * frac;
      State.RegionPhysicsBuffer.EnclosingThermalConductance[dynRegIdx] = dynECond;
      State.RegionPhysicsBuffer.EnclosingThermalConductance[parentRegIdx] = parentECond - dynECond;

      float parentICond = State.RegionPhysicsBuffer.InternalMassThermalConductance[parentRegIdx];
      float dynICond = parentICond * frac;
      State.RegionPhysicsBuffer.InternalMassThermalConductance[dynRegIdx] = dynICond;
      State.RegionPhysicsBuffer.InternalMassThermalConductance[parentRegIdx] = parentICond - dynICond;

      // ── Activate dynamic slot ─────────────────────────────────────────
      State.RegionStates.IsActive[dynRegIdx] = true;
      State.RegionStates.ActiveTicks[dynRegIdx] = HysteresisTicks;
      State.RegionStates.EquilibriumTicks[dynRegIdx] = 0;
      State.RegionStates.RegionToRoomIndex[dynRegIdx] = State.RegionStates.RegionToRoomIndex[parentRegIdx];
      State.RegionStates.RegionToRoomID[dynRegIdx] = State.RegionStates.RegionToRoomID[parentRegIdx];
      State.RegionGasComposition.PressureKpa[dynRegIdx] = State.RegionGasComposition.PressureKpa[parentRegIdx];

      // ── Update lookups ────────────────────────────────────────────────
      State.GridLookups.WorldToRegionIndex[worldIdx] = dynRegIdx;
      State.DynamicRegions.Parent[slot] = parentRegIdx;
      State.DynamicRegions.WorldIdx[slot] = worldIdx;

      // ── Build dynamic faces from static cell topology cache ───────────
      BuildFacesForDynamicRegion(slot, dynRegIdx, parentRegIdx, worldIdx, false);

      // The cell now carries its own roof/floor coupling; drop it from the parent's aggregate.
      MarkParentEnvironmentFacesDirty(parentRegIdx);

      // ── Resize per-tick flux output lists to match new total face count ─
      int totalFaces = State.DynamicFaces.RegionA.Length;
      ResizeDynFluxLists(totalFaces);

      State.DynRegionCount++;
    }

    private void ProcessInjection(InjectionRequest req)
    {
      int worldIdx = req.WorldIdx;
      int parentRegIdx = State.GridLookups.WorldToRegionIndex[worldIdx];

      // Already dynamic or invalid — skip
      if (parentRegIdx < 0 || parentRegIdx >= State.SimRegionCount)
        return;

      int slot = FindFreeSlot();
      if (slot == -1) return;

      int dynRegIdx = State.DynamicRegionPoolStart + slot;

      // ── Extract proportional gas from parent ──────────────────────────
      float cellVol = State.WorldPhysicsBuffer.CellVolumes[worldIdx];
      float parentVol = State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx];
      float frac = (parentVol > 1e-6f) ? Math.Min(cellVol / parentVol, 1f) : 0f;

      for (int g = 0; g < State.GasCount; g++)
      {
        int parentIdx = State.GetRegionUMoleIndex(g, parentRegIdx);
        int dynIdx = State.GetRegionUMoleIndex(g, dynRegIdx);

        long parentAmt = State.RegionGasComposition.uMoles[parentIdx];
        long extracted = (long)(parentAmt * frac);

        State.RegionGasComposition.uMoles[dynIdx] = extracted + ((g == req.GasId) ? req.AmountUMol : 0L);
        State.RegionGasComposition.uMoles[parentIdx] = parentAmt - extracted;
      }

      long parentTotal = State.RegionGasComposition.TotalUMoles[parentRegIdx];
      long dynTotal = (long)(parentTotal * frac);
      State.RegionGasComposition.TotalUMoles[dynRegIdx] = dynTotal + req.AmountUMol;
      State.RegionGasComposition.TotalUMoles[parentRegIdx] = parentTotal - dynTotal;

      // ── Mix temperatures and split volume/capacity ────────────────────
      float tParent = State.RegionPhysicsBuffer.TemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.MaxPressureKpa[dynRegIdx] = State.RegionPhysicsBuffer.MaxPressureKpa[parentRegIdx];
      if (dynTotal + req.AmountUMol > 0)
      {
        State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] =
          ((tParent * dynTotal) + (req.TemperatureK * req.AmountUMol)) / (dynTotal + req.AmountUMol);
      }
      else
      {
        State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] = req.TemperatureK;
      }

      if (State.RegionPhysicsBuffer.RoomCurrentTemperatureK.IsCreated && parentRegIdx < State.RegionPhysicsBuffer.RoomCurrentTemperatureK.Length)
      {
        State.RegionPhysicsBuffer.RoomCurrentTemperatureK[dynRegIdx] = State.RegionPhysicsBuffer.RoomCurrentTemperatureK[parentRegIdx];
      }

      State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx] = cellVol;
      State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx] -= cellVol;

      float parentECap = State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx];
      float dynECap = parentECap * frac;
      State.RegionPhysicsBuffer.EnclosingThermalCapacity[dynRegIdx] = dynECap;
      State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx] = parentECap - dynECap;

      float parentICap = State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx];
      float dynICap = parentICap * frac;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[dynRegIdx] = dynICap;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx] = parentICap - dynICap;

      float parentETemp = State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx] = parentETemp;
      State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[dynRegIdx] = parentETemp;

      float parentITemp = State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx] = parentITemp;
      State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[dynRegIdx] = parentITemp;

      float parentECond = State.RegionPhysicsBuffer.EnclosingThermalConductance[parentRegIdx];
      float dynECond = parentECond * frac;
      State.RegionPhysicsBuffer.EnclosingThermalConductance[dynRegIdx] = dynECond;
      State.RegionPhysicsBuffer.EnclosingThermalConductance[parentRegIdx] = parentECond - dynECond;

      float parentICond = State.RegionPhysicsBuffer.InternalMassThermalConductance[parentRegIdx];
      float dynICond = parentICond * frac;
      State.RegionPhysicsBuffer.InternalMassThermalConductance[dynRegIdx] = dynICond;
      State.RegionPhysicsBuffer.InternalMassThermalConductance[parentRegIdx] = parentICond - dynICond;

      // ── Activate dynamic slot ─────────────────────────────────────────
      State.RegionStates.IsActive[dynRegIdx] = true;
      State.RegionStates.ActiveTicks[dynRegIdx] = HysteresisTicks;
      State.RegionStates.EquilibriumTicks[dynRegIdx] = 0;
      State.RegionStates.RegionToRoomIndex[dynRegIdx] = State.RegionStates.RegionToRoomIndex[parentRegIdx];
      State.RegionStates.RegionToRoomID[dynRegIdx] = State.RegionStates.RegionToRoomID[parentRegIdx];
      State.RegionGasComposition.PressureKpa[dynRegIdx] = State.RegionGasComposition.PressureKpa[parentRegIdx];

      State.GridLookups.WorldToRegionIndex[worldIdx] = dynRegIdx;
      State.DynamicRegions.Parent[slot] = parentRegIdx;
      State.DynamicRegions.WorldIdx[slot] = worldIdx;

      // ── Build bidirectional dynamic faces ─────────────────────────────
      BuildFacesForDynamicRegion(slot, dynRegIdx, parentRegIdx, worldIdx, false);
      MarkParentEnvironmentFacesDirty(parentRegIdx);

      int totalFaces = State.DynamicFaces.RegionA.Length;
      ResizeDynFluxLists(totalFaces);
      State.DynRegionCount++;
    }

    private void BuildFacesForDynamicRegion(int slot, int dynRegIdx, int parentRegIdx, int worldIdx, bool isOneWay)
    {
      int simIdx = State.GridLookups.WorldToSimIndex[worldIdx];
      int faceStart = State.DynamicFaces.RegionA.Length;
      int facesAdded = 0;

      if (simIdx >= 0 && simIdx < State.SimCellCount)
      {
        int cellOffset = State.GridLookups.CellFaceOffsets[simIdx];
        int cellCount = State.GridLookups.CellFaceCounts[simIdx];

        for (int k = 0; k < cellCount; k++)
        {
          int faceIdx = State.GridLookups.CellFaceIndices[cellOffset + k];

          int cellA = State.GridLookups.CellFaceCellA[faceIdx];
          int cellB = State.GridLookups.CellFaceCellB[faceIdx];

          int neighborSimIdx = (cellA == simIdx) ? cellB : cellA;

          int neighborRegIdx;
          if (neighborSimIdx == State.SentinelCellIndex)
          {
            neighborRegIdx = State.SentinelRegionIndex;
          }
          else
          {
            int neighborWorldIdx = State.GridLookups.SimToWorldIndex[neighborSimIdx];
            neighborRegIdx = State.GridLookups.WorldToRegionIndex[neighborWorldIdx];
          }

          // A neighbor cell in unmapped/vacuum space (e.g. a breach cell adjacent to open
          // space) resolves to region -1. Storing that negative index in a dynamic face
          // makes DetectDynamicRegionBloom later read PressureKpa[-1] — a hard native crash
          // in Burst, which has no bounds checking. Normalize any out-of-range neighbor to
          // the sentinel, which is exactly the "open/vacuum boundary" every face consumer
          // already handles correctly. Log it as an error (with a stack trace) so the source
          // of the invalid region index can be traced — this should not normally happen, as
          // unmapped cells are expected to carry the sentinel index, not a negative one.
          if (neighborRegIdx < 0 || neighborRegIdx > State.SentinelRegionIndex)
          {
            Logging.PneumaLog.Error(
              $"[Pneuma] RegionGraphMutator: neighbor cell resolved to invalid region {neighborRegIdx} " +
              $"while building faces for dynamic region {dynRegIdx} (parent {parentRegIdx}) at worldIdx {worldIdx}. " +
              $"neighborSimIdx={neighborSimIdx}, faceIdx={faceIdx}, SimRegionCount={State.SimRegionCount}, " +
              $"SentinelRegionIndex={State.SentinelRegionIndex}. Normalizing to sentinel to avoid an out-of-bounds crash.");
            neighborRegIdx = State.SentinelRegionIndex;
          }

          byte faceType = State.GridLookups.CellFaceType[faceIdx];

          // CellFacePermeability / CellFaceConductivity are placeholders: FaceScanner builds every
          // horizontal cell face with literal dummy resistances, and only the REGION face buffer is
          // ever corrected (by RecomputeDirtyFaceMetrics) — the cell-face arrays keep the dummy
          // forever. Reading them here gave every dynamic face the same fixed permeability no
          // matter what stood between the two cells, so a dynamic region leaked gas straight
          // through solid walls and out to the sentinel, and DetectDynamicRegionBloom's
          // permeability gate never fired. Compute the real series resistance instead.
          ComputeCellFaceMetrics(faceIdx, simIdx, faceType, out float permeability, out float conductivity,
                                 out float radiativeConductivity);
          float surfaceArea = State.GridLookups.CellFaceSurfaceArea[faceIdx];
          float minColDia = State.GridLookups.CellFaceMinCollisionDiameter[faceIdx];
          float maxColDia = State.GridLookups.CellFaceMaxCollisionDiameter[faceIdx];

          // Radiation counts as a live coupling: a sealed, perfectly insulating but emissive roof
          // has no permeability and no conduction, yet still radiates to the sky. Dropping it here
          // would silently remove that path for the whole life of the split.
          if (permeability <= 0f && conductivity <= 0f && radiativeConductivity <= 0f)
            continue;

          if (neighborRegIdx >= State.DynamicRegionPoolStart && neighborRegIdx < State.SentinelRegionIndex)
          {
            int neighborSlot = neighborRegIdx - State.DynamicRegionPoolStart;
            if (State.DynamicRegions.Parent[neighborSlot] == parentRegIdx)
            {
              int nFaceStart = State.DynamicRegions.FaceStart[neighborSlot];
              int nFaceCount = State.DynamicRegions.FaceCount[neighborSlot];
              for (int n = 0; n < nFaceCount; n++)
              {
                int ni = nFaceStart + n;
                if (State.DynamicFaces.SourceEdge[ni] == faceIdx)
                {
                  State.DynamicFaces.RegionA[ni] = State.SentinelRegionIndex;
                  State.DynamicFaces.RegionB[ni] = State.SentinelRegionIndex;
                  State.DynamicFaces.SourceEdge[ni] = -1;
                  break;
                }
              }
            }
          }

          // All dynamic-face row lists are appended in lockstep — every dynamic-face job iterates
          // RegionA.Length and indexes the others by the same count, so a missing/short list is a
          // native out-of-bounds read (the RadiativeConductivity/RadiativeFlux desync bug). That is
          // fixed at the source: release builds append every list directly, below. DEBUG builds
          // additionally wrap the batch to roll a partial append back and log it, in case a
          // NativeList safety violation (a job still reading the list) ever interrupts it.
#if DEBUG
          int rowLenBefore = State.DynamicFaces.RegionA.Length;
          try
          {
#endif
            State.DynamicFaces.RegionA.Add(dynRegIdx);
            State.DynamicFaces.RegionB.Add(neighborRegIdx);
            State.DynamicFaces.Type.Add(faceType);
            State.DynamicFaces.GasPermeability.Add(permeability);
            State.DynamicFaces.ThermalConductivity.Add(conductivity);
            // RadiativeConductivity is consumed per-face by the dynamic ComputeFaceRadiativeFlux job
            // — it MUST be appended in lockstep or that job reads/writes past a zero-length buffer
            // and corrupts adjacent native memory. MaxPressureDeltaKpa is currently unread for dynamic
            // faces but is appended too so every per-face row list stays the same length.
            //
            // Roof/floor faces carry the cell's real emissivity, mirroring what
            // RecomputeDirtyFaceMetrics gives the parent's aggregated face. Hardcoding zero here made
            // a cell stop radiating to the sky the moment it split, so a heated cell ran hotter while
            // split than the same cell does inside its parent — the split itself changed the physics.
            State.DynamicFaces.RadiativeConductivity.Add(radiativeConductivity);
            State.DynamicFaces.MaxPressureDeltaKpa.Add(float.MaxValue);
            State.DynamicFaces.SurfaceArea.Add(surfaceArea);
            State.DynamicFaces.MinCollisionDiameter.Add(minColDia);
            State.DynamicFaces.MaxCollisionDiameter.Add(maxColDia);
            State.DynamicFaces.SourceEdge.Add(faceIdx);

            State.DynamicFaces.LimitedVel.Add(0f);
            State.DynamicFaces.MaxSafeAdvection.Add(0f);
            State.DynamicFaces.TFactor.Add(0f);
            State.DynamicFaces.FlowDirection.Add(isOneWay ? (sbyte)1 : (sbyte)0);
            State.DynamicFaces.ActivePumpRate.Add(0f);
            State.DynamicFaces.MaxPumpPressureKpa.Add(0f);
            State.DynamicFaces.RegulatorKpa.Add(-1f);
            State.DynamicFaces.WindExposureX.Add(0f);
            State.DynamicFaces.WindExposureZ.Add(0f);
            State.DynamicFaces.FacePressureOffsetKpa.Add(0f);

            facesAdded++;
#if DEBUG
          }
          catch (Exception e)
          {
            State.DynamicFaces.HealRowLengths(out _, out _);
            Logging.PneumaLog.Error(
              $"[Pneuma] RegionGraphMutator: dynamic-face append interrupted for region {dynRegIdx} " +
              $"(parent {parentRegIdx}) at worldIdx {worldIdx}; rolled row lists back to length {rowLenBefore}. " +
              $"Remaining faces for this region skipped. {e.Message}");
            break;
          }
#endif
        }
      }

      State.DynamicRegions.FaceStart[slot] = faceStart;
      State.DynamicRegions.FaceCount[slot] = facesAdded;

      manager.WindMap?.MarkDirty();
    }

    /// <summary>
    /// Queues the parent region's roof and floor faces for recomputation.
    ///
    /// Those faces are the sum (and, for emissivity, the mean) over every cell the region owns, and
    /// a split does not change that list — only WorldToRegionIndex. Without this the split cell's
    /// roof is counted twice, once on the parent's aggregated face and once on the dynamic region's
    /// own face, so the map conducts and radiates through the same roof tile twice for as long as
    /// the split lives. RecomputeDirtyFaceMetrics skips cells that currently belong to the dynamic
    /// pool, so re-running it is all that is needed — in both directions, since a merge has to
    /// restore the cell to the parent's totals.
    ///
    /// The recompute runs at the top of the next tick, so the correction lands one simulation step
    /// (4 game ticks) late. Over that window the error is a single cell's worth of roof.
    /// </summary>
    private void MarkParentEnvironmentFacesDirty(int parentRegIdx)
    {
      if (parentRegIdx < 0 || parentRegIdx >= State.SimRegionCount)
        return;

      var faces = State.RegionFaceBuffer;
      if (!manager.DirtyFaceIndices.IsCreated)
        return;

      int offset = faces.RegionFaceOffsets[parentRegIdx];
      int count = faces.RegionFaceCounts[parentRegIdx];

      for (int i = 0; i < count; i++)
      {
        int faceIdx = faces.RegionFaceIndices[offset + i];
        if (faceIdx < 0 || faceIdx >= faces.FaceStride)
          continue;

        byte t = faces.FaceType[faceIdx];
        if (t != 1 && t != 2)
          continue;

        manager.DirtyFaceIndices.Add(faceIdx);
      }
    }

    /// <summary>
    /// Computes a cell face's true gas permeability and thermal conductivity by walking the cells
    /// between its two endpoints and summing their resistances in series, mirroring the link walk
    /// in <see cref="Jobs.Diffusion.RecomputeDirtyFaceMetrics"/>.
    ///
    /// FaceScanner deliberately walks *through* unsimulated cells to link the two simulated cells
    /// on either side of a wall, so a cell face may span solid structure. A solid cell has zero
    /// permeability, which contributes an infinite series resistance and correctly yields zero
    /// permeability for the whole face — that is what stops gas and pressure fronts crossing walls.
    ///
    /// Roof/floor faces (type 1/2) are not link walks; they read the per-cell surface properties
    /// directly, as RecomputeDirtyFaceMetrics does for those types.
    /// </summary>
    private void ComputeCellFaceMetrics(int faceIdx, int simIdx, byte faceType,
                                        out float permeability, out float conductivity,
                                        out float radiativeConductivity)
    {
      var topo = State.TopologyBuffer;
      int worldIdx = State.GridLookups.SimToWorldIndex[simIdx];

      if (faceType == 1)
      {
        permeability = topo.CellTopPermeability[worldIdx];
        conductivity = topo.CellTopConductivity[worldIdx];
        radiativeConductivity = topo.CellTopRadiativeConductivity[worldIdx];
        return;
      }
      if (faceType == 2)
      {
        permeability = topo.CellBottomPermeability[worldIdx];
        conductivity = topo.CellBottomConductivity[worldIdx];
        radiativeConductivity = topo.CellBottomRadiativeConductivity[worldIdx];
        return;
      }

      // Horizontal faces couple two cells, not a cell and the sky, so there is nothing to radiate
      // to. Only the roof and floor faces above see the environment.
      radiativeConductivity = 0f;

      int3 dir = State.GridLookups.CellFaceDirection[faceIdx];

      // The face is stored from CellA to CellB; walk outward from whichever end we are.
      if (State.GridLookups.CellFaceCellA[faceIdx] != simIdx)
        dir = new int3(-dir.x, -dir.y, -dir.z);

      // A zero direction means the face carries no usable geometry. Seal it rather than walking
      // nowhere and reporting the wide-open two-half-cells-of-air value — a bad read here leaks gas
      // out of sealed rooms, so this must fail closed.
      if (dir.x == 0 && dir.z == 0)
      {
        permeability = 0f;
        conductivity = 0f;
        return;
      }

      // Half a cell of open air at each end, matching RecomputeDirtyFaceMetrics' link seeding.
      float gasR = 0.5f / (1.0f * 2.5f);
      float thermR = 0.5f / (0.065f * 2.5f);

      int curX = worldIdx % State.MapWidth;
      int curZ = worldIdx / State.MapWidth;

      while (true)
      {
        curX += dir.x;
        curZ += dir.z;

        if (curX < 0 || curX >= State.MapWidth || curZ < 0 || curZ >= State.MapHeight)
        {
          gasR += 0.5f / (1.0f * 2.5f);
          thermR += 0.5f / (0.065f * 2.5f);
          break;
        }

        int curWorldIdx = (curZ * State.MapWidth) + curX;
        byte flags = topo.CellFlags[curWorldIdx];

        // bit3 = isSimulated, bit5 = isOutdoors — either terminates the link.
        if ((flags & 8) != 0 || (flags & 32) != 0)
        {
          gasR += 0.5f / (1.0f * 2.5f);
          thermR += 0.5f / (0.065f * 2.5f);
          break;
        }

        float cellPerm = topo.CellGasPermeability[curWorldIdx];
        float cellCond = topo.CellThermalConductivity[curWorldIdx];

        // A solid cell has zero permeability, so this term is +Infinity and the reciprocal below
        // collapses to exactly zero — no gas crosses a wall.
        gasR += 1.0f / (cellPerm * 2.5f);
        thermR += 1.0f / (math.max(0.0001f, cellCond) * 2.5f);
      }

      permeability = 1.0f / math.max(0.0001f, gasR);
      conductivity = 1.0f / math.max(0.0001f, thermR);

      if (float.IsNaN(permeability) || float.IsInfinity(permeability)) permeability = 0f;
      if (float.IsNaN(conductivity) || float.IsInfinity(conductivity)) conductivity = 0f;
    }

    // ── Merge ───────────────────────────────────────────────────────────────

    private void AbsorbRegion(int dynRegIdx)
    {
      int slot = dynRegIdx - State.DynamicRegionPoolStart;
      if (slot < 0 || slot >= AtmosphereGrid.MaxDynRegions)
        return;

      int parentRegIdx = State.DynamicRegions.Parent[slot];
      if (parentRegIdx < 0)
        return; // already merged or slot was never allocated

      int worldIdx = State.DynamicRegions.WorldIdx[slot];

      // ── Merge gas back to parent ──────────────────────────────────────
      long dynTotal = State.RegionGasComposition.TotalUMoles[dynRegIdx];
      long parentTotal = State.RegionGasComposition.TotalUMoles[parentRegIdx];

      for (int g = 0; g < State.GasCount; g++)
      {
        int dynIdx = State.GetRegionUMoleIndex(g, dynRegIdx);
        int parentIdx = State.GetRegionUMoleIndex(g, parentRegIdx);

        State.RegionGasComposition.uMoles[parentIdx] += State.RegionGasComposition.uMoles[dynIdx];
        State.RegionGasComposition.uMoles[dynIdx] = 0;
      }

      State.RegionGasComposition.TotalUMoles[parentRegIdx] += dynTotal;
      State.RegionGasComposition.TotalUMoles[dynRegIdx] = 0;

      // ── Merge temperature (mole-weighted to conserve thermal energy) ──
      float totalMoles = (float)(dynTotal + parentTotal);
      if (totalMoles > 1e-6f)
      {
        float tDyn = State.RegionPhysicsBuffer.TemperatureK[dynRegIdx];
        float tParent = State.RegionPhysicsBuffer.TemperatureK[parentRegIdx];
        State.RegionPhysicsBuffer.TemperatureK[parentRegIdx] =
          (tDyn * dynTotal + tParent * parentTotal) / totalMoles;
      }

      // ── Restore parent volume and structural capacity ─────────────────
      float cellVol = State.WorldPhysicsBuffer.CellVolumes[worldIdx];
      State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx] += cellVol;

      float dynECap = State.RegionPhysicsBuffer.EnclosingThermalCapacity[dynRegIdx];
      float parentECap = State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx];
      float totalECap = dynECap + parentECap;
      if (totalECap > 1e-6f)
      {
        float tDynE = State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx];
        float tParentE = State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx];
        float blended = (dynECap * tDynE + parentECap * tParentE) / totalECap;
        State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx] = blended;
        State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[parentRegIdx] = blended;
      }

      float dynICap = State.RegionPhysicsBuffer.InternalMassThermalCapacity[dynRegIdx];
      float parentICap = State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx];
      float totalICap = dynICap + parentICap;
      if (totalICap > 1e-6f)
      {
        float tDynI = State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx];
        float tParentI = State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx];
        float blended = (dynICap * tDynI + parentICap * tParentI) / totalICap;
        State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx] = blended;
        State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[parentRegIdx] = blended;
      }

      State.RegionPhysicsBuffer.EnclosingThermalConductance[parentRegIdx] +=
        State.RegionPhysicsBuffer.EnclosingThermalConductance[dynRegIdx];
      State.RegionPhysicsBuffer.InternalMassThermalConductance[parentRegIdx] +=
        State.RegionPhysicsBuffer.InternalMassThermalConductance[dynRegIdx];

      State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx] += dynECap;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx] += dynICap;

      // Reset dynamic slot physics
      State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.EnclosingThermalCapacity[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.EnclosingThermalConductance[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.InternalMassThermalConductance[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] = 0f;

      // ── Tombstone dynamic faces (zero-flux sentinel-sentinel) ─────────
      int faceStart = State.DynamicRegions.FaceStart[slot];
      int faceCount = State.DynamicRegions.FaceCount[slot];
      for (int k = faceStart; k < faceStart + faceCount; k++)
      {
        State.DynamicFaces.RegionA[k] = State.SentinelRegionIndex;
        State.DynamicFaces.RegionB[k] = State.SentinelRegionIndex;
        State.DynamicFaces.SourceEdge[k] = -1;
      }

      // ── Mark slot free ────────────────────────────────────────────────
      State.RegionStates.IsActive[dynRegIdx] = false;
      State.RegionStates.ActiveTicks[dynRegIdx] = 0;
      State.RegionStates.EquilibriumTicks[dynRegIdx] = 0;
      State.RegionStates.RegionToRoomIndex[dynRegIdx] = -1;
      State.RegionStates.RegionToRoomID[dynRegIdx] = -1;
      State.DynamicRegions.Parent[slot] = -1;
      State.DynamicRegions.WorldIdx[slot] = -1;
      State.DynamicRegions.FaceStart[slot] = 0;
      State.DynamicRegions.FaceCount[slot] = 0;

      // ── Restore world-to-region lookup ────────────────────────────────
      State.GridLookups.WorldToRegionIndex[worldIdx] = parentRegIdx;

      // The cell is the parent's again, so its roof/floor must go back into the parent's aggregate.
      // Must follow the WorldToRegionIndex restore above — the recompute reads it to decide which
      // cells still belong to the dynamic pool.
      MarkParentEnvironmentFacesDirty(parentRegIdx);

      State.DynRegionCount = Math.Max(0, State.DynRegionCount - 1);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private int FindFreeSlot()
    {
      for (int s = 0; s < AtmosphereGrid.MaxDynRegions; s++)
      {
        if (State.DynamicRegions.Parent[s] == -1)
          return s;
      }
      return -1;
    }

    private void ResizeDynFluxLists(int totalFaces)
    {
      int gasFluxLength = totalFaces * State.GasCount;
      int thermalFluxLength = totalFaces;

      if (State.DynamicFaces.GasFlux.Length != gasFluxLength)
        State.DynamicFaces.GasFlux.Resize(gasFluxLength, Unity.Collections.NativeArrayOptions.UninitializedMemory);

      if (State.DynamicFaces.TotalGasFlux.Length != totalFaces)
        State.DynamicFaces.TotalGasFlux.Resize(totalFaces, Unity.Collections.NativeArrayOptions.UninitializedMemory);

      if (State.DynamicFaces.ThermalFlux.Length != thermalFluxLength)
        State.DynamicFaces.ThermalFlux.Resize(thermalFluxLength, Unity.Collections.NativeArrayOptions.UninitializedMemory);

      // RadiativeFlux is a per-face output buffer written by the dynamic ComputeFaceRadiativeFlux
      // job and read by ApplyDynamicThermalFlux; it must be sized with the other flux buffers, or
      // those jobs write past a zero-length allocation and corrupt adjacent native memory.
      if (State.DynamicFaces.RadiativeFlux.Length != thermalFluxLength)
        State.DynamicFaces.RadiativeFlux.Resize(thermalFluxLength, Unity.Collections.NativeArrayOptions.UninitializedMemory);
    }
  }
}
