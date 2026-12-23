using System;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Grid;
using Unity.Collections;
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

    /// <summary>
    /// Scratch for the coupling-weighted split and merge. A cell has at most four horizontal
    /// neighbours plus a roof and a floor, so six entries is already the ceiling; sized past it and
    /// reused so neither direction allocates on the main thread. Only ever live inside a single
    /// SplitDetached or AbsorbRegion call, both of which run on the main thread with jobs complete.
    ///
    /// Shared by both directions on purpose: a doorway must be drawn from its neighbouring rooms on
    /// exactly the weights it is later handed back on, or the create/absorb cycle becomes a pump.
    /// </summary>
    private readonly int[] couplingTargets = new int[8];
    private readonly float[] couplingWeights = new float[8];
    private readonly long[] absorbShares = new long[8];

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
        // A save keeps the grid, and plume cells are saved on their own (OutdoorGasSimulator.Capture),
        // so they stay. A rebuild replaces the grid: the simulator has captured them by now.
        if (!discardPendingSplits && State.DynamicRegions.Outdoor[slot] == 1) continue;
        AbsorbRegion(State.DynamicRegionPoolStart + slot);
      }

      // Every region is now absorbed, so any queued merge index refers to a freed slot.
      State.DynamicRegions.MergeQueue.Clear();

      if (discardPendingSplits)
        State.DynamicRegions.PendingSplitWorldIndices.Clear();
    }

    /// <summary>
    /// Request that a live dynamic region be merged back into its donor at the end of this tick.
    ///
    /// The equilibrium detector enqueues merges on its own for regions that have settled, but a
    /// region held open deliberately (a doorway whose ActiveTicks is refreshed every tick) never
    /// settles, so the owner has to say when it is done.
    /// </summary>
    public void EnqueueMerge(int dynRegIdx)
    {
      int slot = dynRegIdx - State.DynamicRegionPoolStart;
      if (slot < 0 || slot >= AtmosphereGrid.MaxDynRegions)
        return;

      if (State.DynamicRegions.Parent[slot] < 0)
        return; // already merged or never allocated

      State.DynamicRegions.MergeQueue.Add(dynRegIdx);
    }

    /// <summary>
    /// Create a dynamic region for a cell that belongs to no static region, with a caller-supplied
    /// volume and caller-supplied faces. Returns the new region index, or -1 if it could not be
    /// created.
    ///
    /// <see cref="EnqueueSplit"/> carves a cell *out of* the static region that already owns it, and
    /// derives the new region's faces from that cell's entry in the static cell-face cache. Neither
    /// applies to a cell the host never simulated — a doorway — which resolves to the sentinel and
    /// has no simIdx, so the normal path would produce a sealed, zero-face pocket.
    ///
    /// The cell's volume is taken *out of* the rooms it opens between, not conjured alongside them,
    /// and each lends gas in the same proportion as volume — so every contributor keeps the density
    /// and pressure it had. <see cref="AbsorbRegion"/> returns both on the same weights, making a
    /// create/absorb cycle neutral. <paramref name="donorRegIdx"/> is only the fallback source for a
    /// doorway that couples to no room at all; normally the face requests decide who contributes.
    ///
    /// Applied immediately, unlike EnqueueSplit — the caller is already on the main thread with jobs
    /// complete, and callers that seal a static face in the same breath need the region to exist
    /// before the tick runs. All of a region's faces must be supplied here in one call, because
    /// <c>DynamicRegions.FaceStart/FaceCount</c> describe a contiguous range in the shared face lists.
    /// </summary>
    public int SplitDetached(int worldIdx, int donorRegIdx, float volume,
                             NativeArray<DynamicFaceRequest> faces)
    {
      if (worldIdx < 0 || worldIdx >= State.WorldCellCount)
        return -1;

      if (donorRegIdx < 0 || donorRegIdx >= State.SimRegionCount)
        return -1;

      if (volume <= 0f)
        return -1;

      // A cell already carved into the pool must not be claimed a second time — the second region
      // would overwrite WorldToRegionIndex and orphan the first, stranding its gas until a rebuild.
      // Open air is the exception: a plume passing through an open door gives way to the doorway.
      int existingReg = State.GridLookups.WorldToRegionIndex[worldIdx];
      if (State.IsOutdoorRegion(existingReg))
        ReleaseOutdoor(existingReg);
      else if (existingReg >= State.DynamicRegionPoolStart && existingReg < State.SentinelRegionIndex)
        return -1;

      if (State.DynRegionCount >= AtmosphereGrid.MaxDynRegions - 1)
      {
        Debug.LogWarning($"[RegionGraphMutator] Dynamic region pool exhausted — skipping detached split for worldIdx {worldIdx}");
        return -1;
      }

      int slot = FindFreeSlot();
      if (slot == -1)
      {
        Debug.LogWarning("[RegionGraphMutator] No free dynamic region slot for detached split.");
        return -1;
      }

      int dynRegIdx = State.DynamicRegionPoolStart + slot;

      // ── Draw volume and gas together, so no contributor changes density ─────
      //
      // A room lending volFrom out of V and the SAME fraction of its moles keeps n(1 - volFrom/V) in
      // V - volFrom, which is the density it started at. Nothing depressurizes, so nothing refills,
      // so no work is charged in either direction.
      //
      // Getting this wrong is what made an unrelated wall build warm a room by ~2 K. The doorway's
      // volume used to be conjured rather than borrowed, so the donor kept V while losing moles; its
      // pressure dropped, the vent refilled it over ~150 ticks, and that refill was charged full
      // compression heating while the original withdrawal — happening here in the mutator, not across
      // a face — was charged no expansion cooling at all. Every open/close cycle netted free heat.
      //
      // The fraction is therefore volFrom/V, not volFrom/(V + volFrom). Both forms have been in here
      // and each is correct only against the volume model it pairs with: the combined-volume form is
      // right when the doorway's volume is genuinely new, this one when the doorway is carved out of
      // the rooms. Change one and the other has to follow.
      int sourceCount = CollectSplitSources(faces);
      if (sourceCount == 0)
      {
        // A doorway coupled to no room at all — every face impermeable, or facing only the sentinel.
        // Fall back to the nominated donor so the region is still seeded with sane gas.
        couplingTargets[0] = donorRegIdx;
        couplingWeights[0] = 1f;
        sourceCount = 1;
      }

      float totalSourceWeight = 0f;
      for (int i = 0; i < sourceCount; i++) totalSourceWeight += couplingWeights[i];
      if (totalSourceWeight <= 0f)
        return -1;

      // A contributor cannot lend more volume than it has. This is a one-cell room whose only
      // neighbour is the door; the caller unwinds and lets the static face model carry it. Returning
      // silently on purpose — unlike pool exhaustion above, the handler retries this every time the
      // door is re-seeded, so a log line here would repeat forever.
      for (int i = 0; i < sourceCount; i++)
      {
        float srcVol = State.RegionPhysicsBuffer.RegionVolumes[couplingTargets[i]];
        if (srcVol - volume * (couplingWeights[i] / totalSourceWeight) <= 1e-3f)
          return -1;
      }

      for (int g = 0; g < State.GasCount; g++)
        State.RegionGasComposition.uMoles[State.GetRegionUMoleIndex(g, dynRegIdx)] = 0;

      long dynTotal = 0;
      double tempMoleSum = 0.0;   // for the mole-weighted seed temperature below

      for (int i = 0; i < sourceCount; i++)
      {
        int src = couplingTargets[i];
        float srcVol = State.RegionPhysicsBuffer.RegionVolumes[src];
        float volFrom = volume * (couplingWeights[i] / totalSourceWeight);
        float frac = (srcVol > 1e-6f) ? Math.Min(volFrom / srcVol, 1f) : 0f;

        long takenFromSrc = 0;
        for (int g = 0; g < State.GasCount; g++)
        {
          int srcIdx = State.GetRegionUMoleIndex(g, src);
          int dynIdx = State.GetRegionUMoleIndex(g, dynRegIdx);

          long srcAmt = State.RegionGasComposition.uMoles[srcIdx];
          long extracted = (long)(srcAmt * frac);

          State.RegionGasComposition.uMoles[dynIdx] += extracted;
          State.RegionGasComposition.uMoles[srcIdx] = srcAmt - extracted;
          takenFromSrc += extracted;
        }

        long srcTotal = State.RegionGasComposition.TotalUMoles[src];
        State.RegionGasComposition.TotalUMoles[src] = srcTotal - takenFromSrc;
        dynTotal += takenFromSrc;

        // Energy content, not temperature, so the blend holds above 100 °C (AtmosphereCalc.SpecificEnergyK).
        tempMoleSum += (double)takenFromSrc * SolarWeb.Pneuma.MathA.AtmosphereCalc.SpecificEnergyK(State.RegionPhysicsBuffer.TemperatureK[src]);

        State.RegionPhysicsBuffer.RegionVolumes[src] = srcVol - volFrom;

        // Volume moved without pressure or temperature moving, so nothing here trips the dirty check
        // in SyncAndPrecomputeRegions — and a quiescent region skips its derived-physics writes, so
        // RegionInvVolConst would keep the volume this call just invalidated.
        State.RegionStates.ActiveTicks[src] = HysteresisTicks;
      }

      State.RegionGasComposition.TotalUMoles[dynRegIdx] = dynTotal;

      // ── Physics ───────────────────────────────────────────────────────
      //
      // Mole-weighted across the contributors, mirroring the blend DistributeDetachedGas performs on
      // the way back. Labelling gas drawn from a cold room at the donor's temperature would create
      // energy out of the graph mutation — the exact failure this change exists to close.
      float donorTempK = (dynTotal > 0)
        ? SolarWeb.Pneuma.MathA.AtmosphereCalc.TemperatureFromSpecificEnergyK((float)(tempMoleSum / dynTotal))
        : State.RegionPhysicsBuffer.TemperatureK[donorRegIdx];
      State.RegionPhysicsBuffer.MaxPressureKpa[dynRegIdx] = State.RegionPhysicsBuffer.MaxPressureKpa[donorRegIdx];
      SeedDerivedThermal(dynRegIdx, donorRegIdx);
      State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] = donorTempK;
      State.RegionPhysicsBuffer.PreviousTemperatureK[dynRegIdx] = donorTempK;
      if (State.RegionPhysicsBuffer.RoomCurrentTemperatureK.IsCreated && donorRegIdx < State.RegionPhysicsBuffer.RoomCurrentTemperatureK.Length)
      {
        State.RegionPhysicsBuffer.RoomCurrentTemperatureK[dynRegIdx] = State.RegionPhysicsBuffer.RoomCurrentTemperatureK[donorRegIdx];
      }

      // Exactly what the contributors gave up above, so total simulated volume is unchanged.
      State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx] = volume;

      // The cell was never part of the donor's structural aggregate, so nothing is taken from the
      // donor: that would strip thermal mass out of the room every time a door opened. The region does
      // get the structure of its own cell, though, as a static region would (RegionStructureAggregator,
      // owned cells): the building occupying it (an airlock's frame and doors) as internal mass, and
      // its floor and ceiling slabs as shell. Gas only, a 1.5 m³ chamber had ~1 kJ/K to absorb a
      // waiting colonist's body heat and flashed to several hundred kelvin. Temperatures are seeded
      // from the donor.
      float donorETemp = State.RegionPhysicsBuffer.EnclosingTemperatureK[donorRegIdx];
      float donorITemp = State.RegionPhysicsBuffer.InternalMassTemperatureK[donorRegIdx];
      var cellTopo = State.TopologyBuffer;
      bool hasCellTopo = worldIdx >= 0 && cellTopo.CellThermalCapacity.IsCreated && worldIdx < cellTopo.CellThermalCapacity.Length;
      State.RegionPhysicsBuffer.EnclosingThermalCapacity[dynRegIdx] = hasCellTopo
          ? cellTopo.CellTopCapacity[worldIdx] + cellTopo.CellBottomCapacity[worldIdx] : 0f;
      State.RegionPhysicsBuffer.EnclosingThermalConductance[dynRegIdx] = hasCellTopo
          ? SolarWeb.Pneuma.MathA.ThermalMath.IndoorFilmCoefficientWm2K * 2f * RegionStructureAggregator.SlabAreaPerCellM2 : 0f;
      State.RegionPhysicsBuffer.InternalMassThermalCapacity[dynRegIdx] = hasCellTopo ? cellTopo.CellThermalCapacity[worldIdx] : 0f;
      State.RegionPhysicsBuffer.InternalMassThermalConductance[dynRegIdx] = hasCellTopo ? cellTopo.CellStructuralConductance[worldIdx] : 0f;
      State.RegionPhysicsBuffer.RetainsLiquidPool[dynRegIdx] = 0;
      // Map cells: whatever condenses here lies on the floor, as in the room it came from.
      State.RegionPhysicsBuffer.SettledCondensate[dynRegIdx] = State.RegionPhysicsBuffer.SettledCondensate[donorRegIdx];
      State.RegionPhysicsBuffer.Floodable[dynRegIdx] = State.RegionPhysicsBuffer.Floodable[donorRegIdx];
      State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx] = donorETemp;
      State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[dynRegIdx] = donorETemp;
      State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx] = donorITemp;
      State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[dynRegIdx] = donorITemp;

      // ── Activate slot ─────────────────────────────────────────────────
      State.RegionStates.IsActive[dynRegIdx] = true;
      State.RegionStates.ActiveTicks[dynRegIdx] = HysteresisTicks;
      State.RegionStates.EquilibriumTicks[dynRegIdx] = 0;

      // No room, deliberately — the same convention virtual pipe and holder regions use.
      //
      // A detached region is a space of its own (a doorway), not part of the room its air came from.
      // Inheriting the donor's mapping the way ProcessSplit does would fold it into that room's
      // aggregates, so every open door would add its volume to the room's total and dilute the room's
      // weighted pressure and temperature until the door shut again. A cell carved *out of* a room by
      // ProcessSplit genuinely is part of that room and does still inherit.
      //
      // This does not isolate it thermally: ComputeFaceThermalFlux and ComputeFaceRadiativeFlux
      // decide what counts as an infinite reservoir from the region index, not the room index, and
      // both document that a region with no room must still exchange and radiate normally.
      State.RegionStates.RegionToRoomIndex[dynRegIdx] = -1;
      State.RegionStates.RegionToRoomID[dynRegIdx] = -1;
      State.RegionGasComposition.PressureKpa[dynRegIdx] = State.RegionGasComposition.PressureKpa[donorRegIdx];

      State.GridLookups.WorldToRegionIndex[worldIdx] = dynRegIdx;
      State.DynamicRegions.Parent[slot] = donorRegIdx;
      State.DynamicRegions.WorldIdx[slot] = worldIdx;
      State.DynamicRegions.Detached[slot] = 1;

      BuildRequestedFaces(slot, dynRegIdx, faces);

      // Deliberately no MarkParentEnvironmentFacesDirty: the cell is absent from every static
      // region's roof/floor cell-pair list, so the donor's aggregate never included it and does not
      // need correcting in either direction.

      ResizeDynFluxLists(State.DynamicFaces.RegionA.Length);
      MarkSlotLive(slot);

      return dynRegIdx;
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

      // The cell takes its share of the parent's liquid and ice too, so a flooded room split around
      // a breach keeps its water level instead of piling the whole pool into the shrunken parent.
      MoveCondensed(parentRegIdx, dynRegIdx, frac);

      // Keep TotalUMoles consistent (will be recomputed by SyncRegionTotalMoles next tick)
      long parentTotal = State.RegionGasComposition.TotalUMoles[parentRegIdx];
      long dynTotal = (long)(parentTotal * frac);
      State.RegionGasComposition.TotalUMoles[dynRegIdx] = dynTotal;
      State.RegionGasComposition.TotalUMoles[parentRegIdx] = parentTotal - dynTotal;

      // ── Copy temperature and volume ───────────────────────────────────
      float parentTempK = State.RegionPhysicsBuffer.TemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.MaxPressureKpa[dynRegIdx] = State.RegionPhysicsBuffer.MaxPressureKpa[parentRegIdx];
      SeedDerivedThermal(dynRegIdx, parentRegIdx);
      State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] = parentTempK;
      State.RegionPhysicsBuffer.PreviousTemperatureK[dynRegIdx] = parentTempK;
      if (State.RegionPhysicsBuffer.RoomCurrentTemperatureK.IsCreated && parentRegIdx < State.RegionPhysicsBuffer.RoomCurrentTemperatureK.Length)
      {
        State.RegionPhysicsBuffer.RoomCurrentTemperatureK[dynRegIdx] = State.RegionPhysicsBuffer.RoomCurrentTemperatureK[parentRegIdx];
      }
      State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx] = cellVol;
      State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx] -= cellVol;

      // The split cell's roof, floor, wall shares and furnishings go with it, at the parent's structure
      // temperatures, so the move conserves energy. The capacities themselves are rebuilt from cells
      // below, once the lookups say which region owns the cell — a share of the parent's totals by gas
      // volume would hand a bare cell the mass of the furniture on the other side of the room.
      float parentETemp = State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx] = parentETemp;
      State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[dynRegIdx] = parentETemp;

      float parentITemp = State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx] = parentITemp;
      State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[dynRegIdx] = parentITemp;

      // ── Activate dynamic slot ─────────────────────────────────────────
      State.RegionStates.IsActive[dynRegIdx] = true;
      State.RegionStates.ActiveTicks[dynRegIdx] = HysteresisTicks;
      State.RegionStates.EquilibriumTicks[dynRegIdx] = 0;
      State.RegionStates.RegionToRoomIndex[dynRegIdx] = State.RegionStates.RegionToRoomIndex[parentRegIdx];
      State.RegionPhysicsBuffer.SettledCondensate[dynRegIdx] = State.RegionPhysicsBuffer.SettledCondensate[parentRegIdx];
      State.RegionPhysicsBuffer.Floodable[dynRegIdx] = State.RegionPhysicsBuffer.Floodable[parentRegIdx];
      State.RegionStates.RegionToRoomID[dynRegIdx] = State.RegionStates.RegionToRoomID[parentRegIdx];
      State.RegionGasComposition.PressureKpa[dynRegIdx] = State.RegionGasComposition.PressureKpa[parentRegIdx];

      // ── Update lookups ────────────────────────────────────────────────
      State.GridLookups.WorldToRegionIndex[worldIdx] = dynRegIdx;
      State.DynamicRegions.Parent[slot] = parentRegIdx;
      State.DynamicRegions.WorldIdx[slot] = worldIdx;

      RegionStructureAggregator.RecomputeRegion(State, parentRegIdx);
      RegionStructureAggregator.RecomputeRegion(State, dynRegIdx);

      // ── Build dynamic faces from static cell topology cache ───────────
      BuildFacesForDynamicRegion(slot, dynRegIdx, parentRegIdx, worldIdx, false);

      // The cell now carries its own roof/floor coupling; drop it from the parent's aggregate.
      MarkParentEnvironmentFacesDirty(parentRegIdx);

      // ── Resize per-tick flux output lists to match new total face count ─
      int totalFaces = State.DynamicFaces.RegionA.Length;
      ResizeDynFluxLists(totalFaces);

      MarkSlotLive(slot);
    }

    private void ProcessInjection(InjectionRequest req)
    {
      int worldIdx = req.WorldIdx;
      int parentRegIdx = State.GridLookups.WorldToRegionIndex[worldIdx];

      if (parentRegIdx < 0)
        return;

      if (parentRegIdx >= State.DynamicRegionPoolStart && parentRegIdx < State.SentinelRegionIndex)
      {
        int dynGasIdx = State.GetRegionUMoleIndex(req.GasId, parentRegIdx);
        long prevTotal = State.RegionGasComposition.TotalUMoles[parentRegIdx];
        long newTotal = prevTotal + req.AmountUMol;
        State.RegionGasComposition.uMoles[dynGasIdx] += req.AmountUMol;
        State.RegionGasComposition.TotalUMoles[parentRegIdx] = newTotal;

        if (newTotal > 0)
        {
          float prevT = State.RegionPhysicsBuffer.TemperatureK[parentRegIdx];
          State.RegionPhysicsBuffer.TemperatureK[parentRegIdx] =
            SolarWeb.Pneuma.MathA.ThermalMath.BlendTemperature(prevTotal, prevT, req.AmountUMol, req.TemperatureK);
        }

        if (State.RegionStates.IsActive.IsCreated && parentRegIdx < State.RegionStates.IsActive.Length)
        {
          State.RegionStates.IsActive[parentRegIdx] = true;
          State.RegionStates.ActiveTicks[parentRegIdx] = Math.Max(State.RegionStates.ActiveTicks[parentRegIdx], 60);
        }
        return;
      }

      if (parentRegIdx == State.SentinelRegionIndex)
      {
        manager.OutdoorGas.Emit(worldIdx, req.GasId, req.AmountUMol, req.TemperatureK);
        return;
      }

      if (parentRegIdx >= State.SimRegionCount)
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
      SeedDerivedThermal(dynRegIdx, parentRegIdx);
      if (dynTotal + req.AmountUMol > 0)
      {
        State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] =
          SolarWeb.Pneuma.MathA.ThermalMath.BlendTemperature(dynTotal, tParent, req.AmountUMol, req.TemperatureK);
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

      // As in ProcessSplit: the cell's structure moves with it at the parent's structure temperatures,
      // and the capacities are rebuilt from cells once the lookups below say who owns the cell.
      float parentETemp = State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx] = parentETemp;
      State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[dynRegIdx] = parentETemp;

      float parentITemp = State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx];
      State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx] = parentITemp;
      State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[dynRegIdx] = parentITemp;

      // ── Activate dynamic slot ─────────────────────────────────────────
      State.RegionStates.IsActive[dynRegIdx] = true;
      State.RegionStates.ActiveTicks[dynRegIdx] = HysteresisTicks;
      State.RegionStates.EquilibriumTicks[dynRegIdx] = 0;
      State.RegionStates.RegionToRoomIndex[dynRegIdx] = State.RegionStates.RegionToRoomIndex[parentRegIdx];
      State.RegionPhysicsBuffer.SettledCondensate[dynRegIdx] = State.RegionPhysicsBuffer.SettledCondensate[parentRegIdx];
      State.RegionPhysicsBuffer.Floodable[dynRegIdx] = State.RegionPhysicsBuffer.Floodable[parentRegIdx];
      State.RegionStates.RegionToRoomID[dynRegIdx] = State.RegionStates.RegionToRoomID[parentRegIdx];
      State.RegionGasComposition.PressureKpa[dynRegIdx] = State.RegionGasComposition.PressureKpa[parentRegIdx];

      State.GridLookups.WorldToRegionIndex[worldIdx] = dynRegIdx;
      State.DynamicRegions.Parent[slot] = parentRegIdx;
      State.DynamicRegions.WorldIdx[slot] = worldIdx;

      RegionStructureAggregator.RecomputeRegion(State, parentRegIdx);
      RegionStructureAggregator.RecomputeRegion(State, dynRegIdx);

      // ── Build bidirectional dynamic faces ─────────────────────────────
      BuildFacesForDynamicRegion(slot, dynRegIdx, parentRegIdx, worldIdx, false);
      MarkParentEnvironmentFacesDirty(parentRegIdx);

      int totalFaces = State.DynamicFaces.RegionA.Length;
      ResizeDynFluxLists(totalFaces);
      MarkSlotLive(slot);
    }

    /// <summary>
    /// Appends the host-supplied faces for a detached region, in place of the cell-face-cache walk
    /// in <see cref="BuildFacesForDynamicRegion"/>.
    ///
    /// Every per-face row list is appended in lockstep for the same reason it is there: each
    /// dynamic-face job iterates <c>RegionA.Length</c> and indexes the rest by that count, so a
    /// short list is an unchecked out-of-bounds native read inside Burst.
    /// </summary>
    private void BuildRequestedFaces(int slot, int dynRegIdx, NativeArray<DynamicFaceRequest> faces)
    {
      int faceStart = State.DynamicFaces.RegionA.Length;
      int facesAdded = 0;

      if (faces.IsCreated)
      {
        for (int i = 0; i < faces.Length; i++)
        {
          var req = faces[i];

          // Mirrors the normalization in BuildFacesForDynamicRegion: a negative or out-of-range
          // neighbour index reaches Burst as an unchecked array read. Fail to the sentinel, which
          // every face consumer already handles as an open boundary.
          int neighborRegIdx = req.NeighborRegion;
          if (neighborRegIdx < 0 || neighborRegIdx > State.SentinelRegionIndex)
          {
            Logging.PneumaLog.Error(
              $"[Pneuma] RegionGraphMutator: detached region {dynRegIdx} was given an invalid neighbour " +
              $"region {neighborRegIdx} (SentinelRegionIndex={State.SentinelRegionIndex}). " +
              "Normalizing to sentinel to avoid an out-of-bounds crash.");
            neighborRegIdx = State.SentinelRegionIndex;
          }

          // A face that couples nothing is dead weight in every per-face job for the life of the
          // region. Radiation counts as a live coupling even with no permeability or conduction.
          if (req.Permeability <= 0f && req.ThermalConductivity <= 0f && req.RadiativeConductivity <= 0f)
            continue;

          State.DynamicFaces.RegionA.Add(dynRegIdx);
          State.DynamicFaces.RegionB.Add(neighborRegIdx);
          State.DynamicFaces.Type.Add(req.FaceType);
          State.DynamicFaces.GasPermeability.Add(req.Permeability);
          State.DynamicFaces.ThermalConductivity.Add(req.ThermalConductivity);
          State.DynamicFaces.RadiativeConductivity.Add(req.RadiativeConductivity);
          State.DynamicFaces.MaxPressureDeltaKpa.Add(float.MaxValue);
          State.DynamicFaces.SurfaceArea.Add(req.SurfaceArea);
          State.DynamicFaces.MinCollisionDiameter.Add(0f);
          State.DynamicFaces.MaxCollisionDiameter.Add(float.MaxValue);
          // No backing static cell face — nothing can dedup or recompute against this one.
          State.DynamicFaces.SourceEdge.Add(-1);

          State.DynamicFaces.LimitedVel.Add(0f);
          State.DynamicFaces.MaxSafeAdvection.Add(0f);
          State.DynamicFaces.TFactor.Add(0f);
          State.DynamicFaces.FlowDirection.Add(0);
          State.DynamicFaces.ActivePumpRate.Add(0f);
          State.DynamicFaces.MaxPumpPressureKpa.Add(0f);
          State.DynamicFaces.RegulatorKpa.Add(-1f);
          State.DynamicFaces.RegulatorMode.Add(0);
          State.DynamicFaces.WindExposureX.Add(0f);
          State.DynamicFaces.WindExposureZ.Add(0f);
          State.DynamicFaces.FanVelocityNormal.Add(0f);
          State.DynamicFaces.FanSpeed.Add(0f);
          State.DynamicFaces.FacePressureOffsetKpa.Add(0f);

          facesAdded++;
        }
      }

      State.DynamicRegions.FaceStart[slot] = faceStart;
      State.DynamicRegions.FaceCount[slot] = facesAdded;

      // Only the fan field depends on the region graph. Wind exposure reads BlocksWind/IsRoofed and
      // static face geometry, none of which a split changes (dynamic faces carry zero exposure), so
      // a full wind refresh here recomputed every map cell to the same values: 2-3 ms per split.
      manager.FanJetField?.MarkDirty();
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
            if (State.IsOutdoorRegion(neighborRegIdx)) neighborRegIdx = State.SentinelRegionIndex;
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
                                 out float radiativeConductivity, out float minColDia, out float maxColDia,
                                 out float pumpRate, out sbyte cellFlowDir);
          float surfaceArea = State.GridLookups.CellFaceSurfaceArea[faceIdx];

          // Radiation counts as a live coupling: a sealed, perfectly insulating but emissive roof
          // has no permeability and no conduction, yet still radiates to the sky. Dropping it here
          // would silently remove that path for the whole life of the split.
          if (permeability <= 0f && conductivity <= 0f && radiativeConductivity <= 0f && pumpRate <= 0f)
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
            State.DynamicFaces.FlowDirection.Add(cellFlowDir != 0 ? cellFlowDir : (isOneWay ? (sbyte)1 : (sbyte)0));
            State.DynamicFaces.ActivePumpRate.Add(pumpRate);
            State.DynamicFaces.MaxPumpPressureKpa.Add(0f);
            State.DynamicFaces.RegulatorKpa.Add(-1f);
          State.DynamicFaces.RegulatorMode.Add(0);
            State.DynamicFaces.WindExposureX.Add(0f);
            State.DynamicFaces.WindExposureZ.Add(0f);
            State.DynamicFaces.FanVelocityNormal.Add(0f);
            State.DynamicFaces.FanSpeed.Add(0f);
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

      // Only the fan field depends on the region graph. Wind exposure reads BlocksWind/IsRoofed and
      // static face geometry, none of which a split changes (dynamic faces carry zero exposure), so
      // a full wind refresh here recomputed every map cell to the same values: 2-3 ms per split.
      manager.FanJetField?.MarkDirty();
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
                                        out float radiativeConductivity, out float minColDia,
                                        out float maxColDia, out float pumpRate, out sbyte flowDir)
    {
      var topo = State.TopologyBuffer;
      int worldIdx = State.GridLookups.SimToWorldIndex[simIdx];
      minColDia = 0f;
      maxColDia = float.MaxValue;
      pumpRate = 0f;
      flowDir = 0;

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

      // Half a cell of open air at each end of the gas path, matching RecomputeDirtyFaceMetrics.
      float gasR = 0.5f / (1.0f * 2.5f);

      // The solid path carries no air — conduction through structure, shell to shell, mirroring
      // RecomputeDirtyFaceMetrics. A crossed cell with no solid breaks it, and a walk that crosses no
      // solid at all conducts nothing.
      float solidR = 0f;
      bool anySolid = false;
      bool solidBroken = false;
      bool endsOutdoors = false;
      float outerEmissivity = 0f;

      int curX = worldIdx % State.MapWidth;
      int curZ = worldIdx / State.MapWidth;

      while (true)
      {
        curX += dir.x;
        curZ += dir.z;

        if (curX < 0 || curX >= State.MapWidth || curZ < 0 || curZ >= State.MapHeight)
        {
          gasR += 0.5f / (1.0f * 2.5f);
          endsOutdoors = true;
          break;
        }

        int curWorldIdx = (curZ * State.MapWidth) + curX;
        byte flags = topo.CellFlags[curWorldIdx];

        // bit3 = isSimulated, bit5 = isOutdoors — either terminates the link. A barrier standing in
        // an outdoor cell (bit0: a shut door under open sky) still lies in the path, so its own
        // resistance is counted before the walk ends; see RecomputeDirtyFaceMetrics.
        bool outdoorBarrier = (flags & 8) == 0 && (flags & 32) != 0 && (flags & 1) != 0;
        if (((flags & 8) != 0 || (flags & 32) != 0) && !outdoorBarrier)
        {
          gasR += 0.5f / (1.0f * 2.5f);
          endsOutdoors = (flags & 32) != 0;
          break;
        }

        float cellPerm = topo.CellGasPermeability[curWorldIdx];
        float cellCond = topo.CellThermalConductivity[curWorldIdx];

        // A solid cell has zero permeability, so this term is +Infinity and the reciprocal below
        // collapses to exactly zero — no gas crosses a wall.
        gasR += 1.0f / (cellPerm * 2.5f);

        minColDia = math.max(minColDia, topo.CellMinColDia[curWorldIdx]);
        maxColDia = math.min(maxColDia, topo.CellMaxColDia[curWorldIdx]);

        sbyte fdirX = topo.CellFlowDirX[curWorldIdx];
        sbyte fdirZ = topo.CellFlowDirZ[curWorldIdx];
        if (fdirX != 0 || fdirZ != 0)
        {
          pumpRate = topo.CellPumpRate[curWorldIdx];
          int dot = dir.x * fdirX + dir.z * fdirZ;
          if (dot > 0) flowDir = 1;
          else if (dot < 0) flowDir = -1;
        }

        if (cellCond > 0f)
        {
          solidR += 1.0f / cellCond;
          anySolid = true;
          outerEmissivity = topo.CellRadiativeConductivity[curWorldIdx];
        }
        else
        {
          solidBroken = true;
        }

        if (outdoorBarrier)
        {
          gasR += 0.5f / (1.0f * 2.5f);
          endsOutdoors = true;
          break;
        }
      }

      permeability = 1.0f / math.max(0.0001f, gasR);
      conductivity = (anySolid && !solidBroken) ? 1.0f / solidR : 0f;

      // A wall open to the outdoors on its far side radiates from that outer face.
      if (anySolid && endsOutdoors)
        radiativeConductivity = outerEmissivity;

      if (float.IsNaN(permeability) || float.IsInfinity(permeability)) permeability = 0f;
      if (float.IsNaN(conductivity) || float.IsInfinity(conductivity)) conductivity = 0f;
    }

    // ── Merge ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Moves a dynamic region's whole gas content into one target, blending the target's temperature
    /// mole-weighted so thermal energy is conserved. The target's mole count must be read before the
    /// gases are added, or the blend weights itself against the post-merge total.
    /// </summary>
    private void MergeGasInto(int dynRegIdx, int targetRegIdx, long dynTotal)
    {
      long targetTotal = State.RegionGasComposition.TotalUMoles[targetRegIdx];
      MoveCondensed(dynRegIdx, targetRegIdx, 1.0);

      for (int g = 0; g < State.GasCount; g++)
      {
        int dynIdx = State.GetRegionUMoleIndex(g, dynRegIdx);
        int targetIdx = State.GetRegionUMoleIndex(g, targetRegIdx);

        State.RegionGasComposition.uMoles[targetIdx] += State.RegionGasComposition.uMoles[dynIdx];
        State.RegionGasComposition.uMoles[dynIdx] = 0;
      }

      State.RegionGasComposition.TotalUMoles[targetRegIdx] += dynTotal;
      State.RegionGasComposition.TotalUMoles[dynRegIdx] = 0;

      float totalMoles = (float)(dynTotal + targetTotal);
      if (totalMoles > 1e-6f)
      {
        float tDyn = State.RegionPhysicsBuffer.TemperatureK[dynRegIdx];
        float tTarget = State.RegionPhysicsBuffer.TemperatureK[targetRegIdx];
        State.RegionPhysicsBuffer.TemperatureK[targetRegIdx] =
          SolarWeb.Pneuma.MathA.ThermalMath.BlendTemperature(dynTotal, tDyn, targetTotal, tTarget);
      }
    }

    /// <summary>
    /// Collects the static regions a detached region borders, weighted by how strongly it is coupled
    /// to each, into <see cref="couplingTargets"/> / <see cref="couplingWeights"/>. Returns the count.
    ///
    /// Reads the region's own face rows — the same range <see cref="AbsorbRegion"/> tombstones. Only
    /// static regions qualify: the sentinel is not a room, and a sibling doorway cell lives in the
    /// dynamic pool and is being absorbed in the same pass, so handing gas to one would strand it.
    /// </summary>
    private int CollectAbsorbTargets(int slot, int dynRegIdx)
    {
      int faceStart = State.DynamicRegions.FaceStart[slot];
      int faceCount = State.DynamicRegions.FaceCount[slot];
      int count = 0;

      for (int k = faceStart; k < faceStart + faceCount; k++)
      {
        int a = State.DynamicFaces.RegionA[k];
        int b = State.DynamicFaces.RegionB[k];
        int other = (a == dynRegIdx) ? b : a;

        if (other < 0 || other >= State.SimRegionCount) continue;

        // The same coupling that filled the pocket decides how much of it each room takes back.
        float weight = State.DynamicFaces.GasPermeability[k] * State.DynamicFaces.SurfaceArea[k];
        if (weight <= 0f || float.IsNaN(weight) || float.IsInfinity(weight)) continue;

        count = AddCouplingWeight(other, weight, count);
      }

      return count;
    }

    /// <summary>
    /// Collects the static regions a detached region is about to be carved out of, weighted exactly
    /// as <see cref="CollectAbsorbTargets"/> weights them on the way back, into
    /// <see cref="couplingTargets"/> / <see cref="couplingWeights"/>. Returns the count.
    ///
    /// Walks the caller's face requests rather than built faces, because the region does not exist
    /// yet — <see cref="BuildRequestedFaces"/> runs after the gas has been drawn. The two walks agree
    /// by construction: BuildRequestedFaces copies Permeability and SurfaceArea across verbatim, and
    /// the only face it drops has all three conductivities at zero, so its weight would be zero and
    /// the filter below would skip it anyway.
    ///
    /// That agreement is the whole point. A doorway drawn from one room but handed back to several
    /// moves gas between rooms on every open/close cycle, and because a topology rebuild absorbs and
    /// re-creates every doorway, building a wall anywhere on the map used to run one such cycle per
    /// door.
    /// </summary>
    private int CollectSplitSources(NativeArray<DynamicFaceRequest> faces)
    {
      int count = 0;
      if (!faces.IsCreated) return 0;

      for (int i = 0; i < faces.Length; i++)
      {
        var req = faces[i];
        int other = req.NeighborRegion;

        // Same filter as CollectAbsorbTargets: only static rooms lend volume. The sentinel is an
        // infinite reservoir and a sibling doorway cell is itself borrowed space, so neither can.
        if (other < 0 || other >= State.SimRegionCount) continue;

        float weight = req.Permeability * req.SurfaceArea;
        if (weight <= 0f || float.IsNaN(weight) || float.IsInfinity(weight)) continue;

        count = AddCouplingWeight(other, weight, count);
      }

      return count;
    }

    /// <summary>
    /// Adds one face's coupling into the scratch, merging a room reachable across more than one face
    /// into a single entry with the weights summed. Returns the new count.
    /// </summary>
    private int AddCouplingWeight(int other, float weight, int count)
    {
      for (int i = 0; i < count; i++)
      {
        if (couplingTargets[i] == other)
        {
          couplingWeights[i] += weight;
          return count;
        }
      }

      if (count < couplingTargets.Length)
      {
        couplingTargets[count] = other;
        couplingWeights[count] = weight;
        count++;
      }

      return count;
    }

    /// <summary>
    /// Hands a detached region's gas back to every room it bordered, in proportion to the coupling
    /// that filled it.
    ///
    /// A doorway exchanges with both rooms while the door stands open and settles somewhere between
    /// them, pulled hardest by whichever side is colder — it holds one cell of gas and, correctly,
    /// no structural mass to resist. Emptying all of that into the single split-time donor moved a
    /// doorway-volume of the coldest neighbour's air into whichever room merely happened to have the
    /// highest pressure when the door opened, every time a door cycled, with nothing ever flowing
    /// the other way. That ratchet cooled the receiving room a little on every close regardless of
    /// which side was warmer, and showed up in the heat audit as a one-tick temperature drop far
    /// larger than any conduction step.
    ///
    /// Each share is blended mole-weighted into its own target, so energy is conserved per region
    /// rather than only in aggregate.
    /// </summary>
    private void DistributeDetachedGas(int dynRegIdx, long dynTotal, int targetCount)
    {
      float totalWeight = 0f;
      int heaviest = 0;
      for (int i = 0; i < targetCount; i++)
      {
        totalWeight += couplingWeights[i];
        if (couplingWeights[i] > couplingWeights[heaviest]) heaviest = i;
        absorbShares[i] = 0;
      }

      if (totalWeight <= 0f)
        return;

      // ── Hand the borrowed volume back on the same weights as the gas ──
      //
      // SplitDetached carved this volume out of these rooms; returning it anywhere else — or not at
      // all, which is what used to happen — changes their density and starts a refill transient that
      // the thermal path then charges as compression heating. Volume and gas must travel together or
      // neither room ends at the density it lent from.
      //
      // The weights are recomputed from the built faces rather than remembered from the split. They
      // agree unless a face's permeability changed while the door stood open, and any residue is
      // bounded by one cell and erased by the next topology rebuild, which reconstructs RegionVolumes
      // from cells (AtmosphereGridBuilder). Storing them per slot would make it exact; not worth a
      // buffer change unless an audit shows drift.
      float dynVolume = State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx];
      if (dynVolume > 0f)
      {
        float volAssigned = 0f;
        for (int i = 0; i < targetCount; i++)
        {
          if (i == heaviest) continue;

          float share = dynVolume * (couplingWeights[i] / totalWeight);
          volAssigned += share;
          State.RegionPhysicsBuffer.RegionVolumes[couplingTargets[i]] += share;
        }

        // Heaviest takes the remainder, so the volume returned is exactly the volume lent.
        State.RegionPhysicsBuffer.RegionVolumes[couplingTargets[heaviest]] += dynVolume - volAssigned;
      }

      for (int g = 0; g < State.GasCount; g++)
      {
        int dynIdx = State.GetRegionUMoleIndex(g, dynRegIdx);
        long amount = State.RegionGasComposition.uMoles[dynIdx];
        if (amount == 0) continue;

        long assigned = 0;
        for (int i = 0; i < targetCount; i++)
        {
          if (i == heaviest) continue;

          long share = (long)(amount * (couplingWeights[i] / totalWeight));
          if (share <= 0) continue;

          assigned += share;
          absorbShares[i] += share;
          State.RegionGasComposition.uMoles[State.GetRegionUMoleIndex(g, couplingTargets[i])] += share;
        }

        // The heaviest-weighted target takes whatever the divisions left over, so rounding can
        // neither create nor destroy µmol.
        long rest = amount - assigned;
        absorbShares[heaviest] += rest;
        State.RegionGasComposition.uMoles[State.GetRegionUMoleIndex(g, couplingTargets[heaviest])] += rest;

        State.RegionGasComposition.uMoles[dynIdx] = 0;
      }

      float tDyn = State.RegionPhysicsBuffer.TemperatureK[dynRegIdx];
      for (int i = 0; i < targetCount; i++)
      {
        long received = absorbShares[i];
        if (received <= 0) continue;

        int target = couplingTargets[i];
        long targetTotal = State.RegionGasComposition.TotalUMoles[target];
        State.RegionGasComposition.TotalUMoles[target] = targetTotal + received;

        float combined = (float)(targetTotal + received);
        if (combined > 1e-6f)
        {
          float tTarget = State.RegionPhysicsBuffer.TemperatureK[target];
          State.RegionPhysicsBuffer.TemperatureK[target] =
            SolarWeb.Pneuma.MathA.ThermalMath.BlendTemperature(received, tDyn, targetTotal, tTarget);
        }

        // See SplitDetached: volume changed here too, and a quiescent region skips the derived
        // physics that depend on it.
        State.RegionStates.ActiveTicks[target] = HysteresisTicks;
      }

      State.RegionGasComposition.TotalUMoles[dynRegIdx] = 0;

      // Liquid and ice lie on the floor of one room, not spread on coupling weights.
      MoveCondensed(dynRegIdx, couplingTargets[heaviest], 1.0);
    }

    /// <summary>
    /// Moves <paramref name="frac"/> of every species' liquid and solid from one region to another.
    /// Gas has its own paths; condensed matter was never moved by region-graph changes, which lost a
    /// flood's water whenever a breach cell was absorbed and left it in freed slots to reappear.
    /// </summary>
    /// <summary>
    /// Gives a newly split region its donor's mixture Cp until SyncRegionTotalMoles recomputes it.
    /// The slot otherwise keeps whatever its last occupant left, or 0, for the rest of the tick, and
    /// heat sources inject before any job runs: a heater whose cell had just been split priced its
    /// pulse at the 1 J/mol/K floor, ~20x too hot, and the jobs then re-priced that gas at its real Cp.
    /// The split gas is drawn in the donor's proportions, so its Cp is the donor's exactly.
    /// </summary>
    private void SeedDerivedThermal(int dynRegIdx, int donorRegIdx)
    {
      var phys = State.RegionPhysicsBuffer;
      if (phys.MixtureMolarCp.IsCreated && donorRegIdx >= 0 && donorRegIdx < phys.MixtureMolarCp.Length)
        phys.MixtureMolarCp[dynRegIdx] = phys.MixtureMolarCp[donorRegIdx];
      if (phys.MixtureThermalConductivity.IsCreated && donorRegIdx >= 0 && donorRegIdx < phys.MixtureThermalConductivity.Length)
        phys.MixtureThermalConductivity[dynRegIdx] = phys.MixtureThermalConductivity[donorRegIdx];
    }

    private void MoveCondensed(int src, int dst, double frac)
    {
      if (frac <= 0) return;

      // The condensed phase's heat capacity travels with it, or the split cell's share of a pool sits
      // at zero capacity (and the donor keeps it) until the next sync.
      var condensedCap = State.RegionPhysicsBuffer.CondensedHeatCapacity;
      if (condensedCap.IsCreated && src >= 0 && dst >= 0 && src < condensedCap.Length && dst < condensedCap.Length)
      {
        float moved = (float)(condensedCap[src] * frac);
        condensedCap[src] -= moved;
        condensedCap[dst] += moved;
      }

      MoveCondensedRows(State.LiquidComposition, src, dst, frac);
      MoveCondensedRows(State.SolidComposition, src, dst, frac);
    }

    private void MoveCondensedRows(LiquidComposition comp, int src, int dst, double frac)
    {
      if (!comp.uMoles.IsCreated) return;
      for (int g = 0; g < State.GasCount; g++)
      {
        int s = State.GetRegionUMoleIndex(g, src);
        int d = State.GetRegionUMoleIndex(g, dst);
        long amount = comp.uMoles[s];
        if (amount <= 0) continue;
        long moved = frac >= 1.0 ? amount : (long)(amount * frac);
        comp.uMoles[s] = amount - moved;
        comp.uMoles[d] += moved;
        if (comp.PreviousuMoles.IsCreated)
        {
          comp.PreviousuMoles[s] = comp.uMoles[s];
          comp.PreviousuMoles[d] = comp.uMoles[d];
        }
      }
    }

    /// <summary>Zeroes a slot's liquid and solid rows before reuse.</summary>
    private void ClearCondensed(int region)
    {
      for (int g = 0; g < State.GasCount; g++)
      {
        int i = State.GetRegionUMoleIndex(g, region);
        if (State.LiquidComposition.uMoles.IsCreated) State.LiquidComposition.uMoles[i] = 0;
        if (State.SolidComposition.uMoles.IsCreated) State.SolidComposition.uMoles[i] = 0;
        if (State.LiquidComposition.PreviousuMoles.IsCreated) State.LiquidComposition.PreviousuMoles[i] = 0;
        if (State.SolidComposition.PreviousuMoles.IsCreated) State.SolidComposition.PreviousuMoles[i] = 0;
      }
    }

    private void AbsorbRegion(int dynRegIdx)
    {
      int slot = dynRegIdx - State.DynamicRegionPoolStart;
      if (slot < 0 || slot >= AtmosphereGrid.MaxDynRegions)
        return;

      int parentRegIdx = State.DynamicRegions.Parent[slot];
      if (parentRegIdx < 0)
        return; // already merged or slot was never allocated

      if (State.DynamicRegions.Outdoor[slot] == 1)
      {
        ReleaseOutdoor(dynRegIdx);
        return;
      }

      int worldIdx = State.DynamicRegions.WorldIdx[slot];

      // A detached region (SplitDetached) borrowed both volume and gas from the rooms it opens
      // between, so both go back — but through DistributeDetachedGas on the coupling weights, not to
      // the nominal parent, because more than one room may have lent. Structural mass genuinely was
      // never any room's and is still not credited back. Either way the cell returns to being
      // unsimulated rather than becoming part of the parent.
      bool detached = State.DynamicRegions.Detached[slot] == 1;

      // ── Merge gas back ────────────────────────────────────────────────
      long dynTotal = State.RegionGasComposition.TotalUMoles[dynRegIdx];

      // A detached region borders rooms it was never part of, so it must not empty into just one of
      // them — see DistributeDetachedGas. Everything else (ProcessSplit's cells, holders) genuinely
      // belongs to its parent and goes straight back there.
      int targetCount = detached ? CollectAbsorbTargets(slot, dynRegIdx) : 0;

      if (targetCount > 0)
        DistributeDetachedGas(dynRegIdx, dynTotal, targetCount);
      else
        MergeGasInto(dynRegIdx, parentRegIdx, dynTotal);

      // ── Restore parent volume and structural capacity ─────────────────
      //
      // A detached region with coupled rooms returned its volume inside DistributeDetachedGas, spread
      // over every room that lent it. Everything else goes to the single parent:
      //   - a ProcessSplit cell genuinely belongs to one parent, so its cell volume goes back;
      //   - a detached region that found no coupled room was drawn entirely from its donor by
      //     SplitDetached's fallback, so it must be returned the same way or the volume simply leaks.
      if (!detached)
      {
        float cellVol = State.WorldPhysicsBuffer.CellVolumes[worldIdx];
        State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx] += cellVol;
        State.RegionStates.ActiveTicks[parentRegIdx] = HysteresisTicks;
      }
      else if (targetCount == 0)
      {
        State.RegionPhysicsBuffer.RegionVolumes[parentRegIdx] +=
          State.RegionPhysicsBuffer.RegionVolumes[dynRegIdx];
        State.RegionStates.ActiveTicks[parentRegIdx] = HysteresisTicks;
      }

      // A detached region's structure is its own cell's, which is no room's: blending it into the
      // parent's would move energy into a room whose capacity never included it.
      float dynECap = detached ? 0f : State.RegionPhysicsBuffer.EnclosingThermalCapacity[dynRegIdx];
      float parentECap = State.RegionPhysicsBuffer.EnclosingThermalCapacity[parentRegIdx];
      float totalECap = dynECap + parentECap;
      if (totalECap > 1e-6f)
      {
        float tDynE = State.RegionPhysicsBuffer.EnclosingTemperatureK[dynRegIdx];
        float tParentE = State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx];
        float blended = SolarWeb.Pneuma.MathA.ThermalMath.BlendTemperature(dynECap, tDynE, parentECap, tParentE);
        State.RegionPhysicsBuffer.EnclosingTemperatureK[parentRegIdx] = blended;
        State.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[parentRegIdx] = blended;
      }

      float dynICap = detached ? 0f : State.RegionPhysicsBuffer.InternalMassThermalCapacity[dynRegIdx];
      float parentICap = State.RegionPhysicsBuffer.InternalMassThermalCapacity[parentRegIdx];
      float totalICap = dynICap + parentICap;
      if (totalICap > 1e-6f)
      {
        float tDynI = State.RegionPhysicsBuffer.InternalMassTemperatureK[dynRegIdx];
        float tParentI = State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx];
        float blended = SolarWeb.Pneuma.MathA.ThermalMath.BlendTemperature(dynICap, tDynI, parentICap, tParentI);
        State.RegionPhysicsBuffer.InternalMassTemperatureK[parentRegIdx] = blended;
        State.RegionPhysicsBuffer.PreviousInternalMassTemperatureK[parentRegIdx] = blended;
      }

      // The parent's capacities and films are not added back here: they are rebuilt from cells once
      // WorldToRegionIndex returns the cell to it, below. The capacity-weighted blend above is what
      // conserves the structure's energy across the merge.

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
      State.RegionPhysicsBuffer.RetainsLiquidPool[dynRegIdx] = 0;
      State.RegionPhysicsBuffer.SettledCondensate[dynRegIdx] = 0;
      State.RegionPhysicsBuffer.Floodable[dynRegIdx] = 0;
      State.RegionPhysicsBuffer.TemperatureK[dynRegIdx] = 0f;
      if (State.RegionPhysicsBuffer.CondensedHeatCapacity.IsCreated) State.RegionPhysicsBuffer.CondensedHeatCapacity[dynRegIdx] = 0f;

      // ── Tombstone dynamic faces (zero-flux sentinel-sentinel) ─────────
      int faceStart = State.DynamicRegions.FaceStart[slot];
      int faceCount = State.DynamicRegions.FaceCount[slot];
      for (int k = faceStart; k < faceStart + faceCount; k++)
      {
        if (!detached) RestoreSiblingFaceBeforeTombstone(k, dynRegIdx, parentRegIdx);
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
      if (!detached) RepointSiblingFacesToParent(slot, dynRegIdx, parentRegIdx);
      State.DynamicRegions.Detached[slot] = 0;

      // Region-range passes stop at LiveRegionEnd, so a slot above the high-water mark is never
      // re-synced. Clear the derived state the sync would otherwise have zeroed, so a reused slot
      // (or anything reading the pool) never sees the previous occupant's pressure or composition.
      State.RegionGasComposition.PressureKpa[dynRegIdx] = 0f;
      State.RegionGasComposition.PreviousPressureKpa[dynRegIdx] = 0f;
      State.RegionGasComposition.InvTotalUMoles[dynRegIdx] = 0f;
      State.RegionPhysicsBuffer.AverageMolarMass[dynRegIdx] = 28.97f; // what the sync writes for an empty region
      State.RegionPhysicsBuffer.PreviousTemperatureK[dynRegIdx] = 0f;
      for (int g = 0; g < State.GasCount; g++)
        State.RegionPhysicsBuffer.MolarFractions[g * State.RegionStride + dynRegIdx] = 0f;

      while (State.DynRegionHighWater > 0 && State.DynamicRegions.Parent[State.DynRegionHighWater - 1] < 0)
        State.DynRegionHighWater--;

      // ── Restore world-to-region lookup ────────────────────────────────
      // A detached cell was never the donor's, so it goes back to the sentinel — the value every
      // unsimulated cell carries. Handing it to the donor instead would permanently graft a doorway
      // onto whichever room happened to fill it.
      State.GridLookups.WorldToRegionIndex[worldIdx] =
        detached ? State.SentinelRegionIndex : parentRegIdx;

      if (!detached)
      {
        // The cell is the parent's again, so its roof/floor must go back into the parent's aggregate —
        // both its faces and its structure. Must follow the WorldToRegionIndex restore above: both
        // recomputes read it to decide which cells still belong to the dynamic pool. A detached cell is
        // in no region's cell-pair list and held no structure, so there is nothing to restore.
        MarkParentEnvironmentFacesDirty(parentRegIdx);
        RegionStructureAggregator.RecomputeRegion(State, parentRegIdx);
      }

      State.DynRegionCount = Math.Max(0, State.DynRegionCount - 1);
    }

    // ── Open air ────────────────────────────────────────────────────────────

    /// <summary>
    /// Gives an outdoor cell a region of its own, empty, for OutdoorGasSimulator to fill. Returns the
    /// region index, or -1 when the cell is not open air or the pool is full.
    /// </summary>
    internal int CreateOutdoor(int worldIdx)
    {
      if (State.GridLookups.WorldToRegionIndex[worldIdx] != State.SentinelRegionIndex) return -1;
      if (State.DynRegionCount >= AtmosphereGrid.MaxDynRegions - 1) return -1;
      int slot = FindFreeSlot();
      if (slot == -1) return -1;

      int region = State.DynamicRegionPoolStart + slot;
      int sentinel = State.SentinelRegionIndex;
      var phys = State.RegionPhysicsBuffer;
      float ambientK = State.AmbientEnvironment.TemperatureK;

      SeedDerivedThermal(region, sentinel);
      phys.MaxPressureKpa[region] = float.MaxValue;
      phys.RegionVolumes[region] = AtmosphereGrid.DefaultCellVolume;
      phys.TemperatureK[region] = ambientK;
      phys.PreviousTemperatureK[region] = ambientK;
      phys.EnclosingTemperatureK[region] = ambientK;
      phys.PreviousEnclosingTemperatureK[region] = ambientK;
      phys.InternalMassTemperatureK[region] = ambientK;
      phys.PreviousInternalMassTemperatureK[region] = ambientK;
      phys.EnclosingThermalCapacity[region] = 0f;
      phys.EnclosingThermalConductance[region] = 0f;
      phys.InternalMassThermalCapacity[region] = 0f;
      phys.InternalMassThermalConductance[region] = 0f;
      phys.RetainsLiquidPool[region] = 0;
      phys.SettledCondensate[region] = 1; // what condenses falls to the ground
      phys.Floodable[region] = 0;

      State.RegionStates.IsActive[region] = true;
      State.RegionStates.ActiveTicks[region] = HysteresisTicks;
      State.RegionStates.EquilibriumTicks[region] = 0;
      State.RegionStates.IsBurning[region] = false;
      State.RegionStates.BurnIntensity[region] = 0f;
      State.RegionStates.FlameFrontSpeed[region] = 0f;
      State.RegionStates.RegionToRoomIndex[region] = -1;
      State.RegionStates.RegionToRoomID[region] = -1;

      State.GridLookups.WorldToRegionIndex[worldIdx] = region;
      State.DynamicRegions.Parent[slot] = sentinel;
      State.DynamicRegions.WorldIdx[slot] = worldIdx;
      State.DynamicRegions.FaceStart[slot] = 0;
      State.DynamicRegions.FaceCount[slot] = 0;
      State.DynamicRegions.Detached[slot] = 1;
      State.DynamicRegions.Outdoor[slot] = 1;
      MarkSlotLive(slot);
      return region;
    }

    /// <summary>Returns a plume cell to plain open air. Whatever it held is the wind's now.</summary>
    internal void ReleaseOutdoor(int region)
    {
      int slot = region - State.DynamicRegionPoolStart;
      int worldIdx = State.DynamicRegions.WorldIdx[slot];
      if (worldIdx >= 0 && State.GridLookups.WorldToRegionIndex[worldIdx] == region)
        State.GridLookups.WorldToRegionIndex[worldIdx] = State.SentinelRegionIndex;

      var phys = State.RegionPhysicsBuffer;
      for (int g = 0; g < State.GasCount; g++)
      {
        State.RegionGasComposition.uMoles[State.GetRegionUMoleIndex(g, region)] = 0;
        phys.MolarFractions[g * State.RegionStride + region] = 0f;
      }
      ClearCondensed(region);
      State.RegionGasComposition.TotalUMoles[region] = 0;
      State.RegionGasComposition.PressureKpa[region] = 0f;
      State.RegionGasComposition.PreviousPressureKpa[region] = 0f;
      State.RegionGasComposition.InvTotalUMoles[region] = 0f;

      phys.RegionVolumes[region] = 0f;
      phys.AverageMolarMass[region] = 28.97f; // what the sync writes for an empty region
      phys.TemperatureK[region] = 0f;
      phys.PreviousTemperatureK[region] = 0f;
      phys.EnclosingTemperatureK[region] = 0f;
      phys.PreviousEnclosingTemperatureK[region] = 0f;
      phys.InternalMassTemperatureK[region] = 0f;
      phys.PreviousInternalMassTemperatureK[region] = 0f;
      phys.SettledCondensate[region] = 0;
      if (phys.CondensedHeatCapacity.IsCreated) phys.CondensedHeatCapacity[region] = 0f;

      State.RegionStates.IsActive[region] = false;
      State.RegionStates.IsBurning[region] = false;
      State.RegionStates.BurnIntensity[region] = 0f;
      State.RegionStates.FlameFrontSpeed[region] = 0f;
      State.RegionStates.ActiveTicks[region] = 0;
      State.RegionStates.EquilibriumTicks[region] = 0;

      State.DynamicRegions.Parent[slot] = -1;
      State.DynamicRegions.WorldIdx[slot] = -1;
      State.DynamicRegions.Detached[slot] = 0;
      State.DynamicRegions.Outdoor[slot] = 0;
      while (State.DynRegionHighWater > 0 && State.DynamicRegions.Parent[State.DynRegionHighWater - 1] < 0)
        State.DynRegionHighWater--;
      State.DynRegionCount = Math.Max(0, State.DynRegionCount - 1);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Case 1 of sibling-face restoration: if <paramref name="dynRegIdx"/> tombstoned a
    /// previously-split sibling's face to <paramref name="parentRegIdx"/> when it split, move
    /// face <paramref name="k"/> back into that sibling's tombstoned slot pointing to
    /// <paramref name="parentRegIdx"/> before <paramref name="k"/> is tombstoned.
    /// </summary>
    private void RestoreSiblingFaceBeforeTombstone(int k, int dynRegIdx, int parentRegIdx)
    {
      int a = State.DynamicFaces.RegionA[k];
      int b = State.DynamicFaces.RegionB[k];
      int otherReg = (a == dynRegIdx) ? b : a;
      if (otherReg < State.DynamicRegionPoolStart || otherReg >= State.SentinelRegionIndex)
        return;

      int otherSlot = otherReg - State.DynamicRegionPoolStart;
      if (State.DynamicRegions.Parent[otherSlot] != parentRegIdx || State.DynamicRegions.Detached[otherSlot] != 0)
        return;

      int oStart = State.DynamicRegions.FaceStart[otherSlot];
      int oCount = State.DynamicRegions.FaceCount[otherSlot];
      for (int n = 0; n < oCount; n++)
      {
        int ni = oStart + n;
        if (State.DynamicFaces.RegionA[ni] == State.SentinelRegionIndex &&
            State.DynamicFaces.RegionB[ni] == State.SentinelRegionIndex)
        {
          State.DynamicFaces.RegionA[ni] = otherReg;
          State.DynamicFaces.RegionB[ni] = parentRegIdx;
          State.DynamicFaces.Type[ni] = State.DynamicFaces.Type[k];
          State.DynamicFaces.GasPermeability[ni] = State.DynamicFaces.GasPermeability[k];
          State.DynamicFaces.ThermalConductivity[ni] = State.DynamicFaces.ThermalConductivity[k];
          State.DynamicFaces.RadiativeConductivity[ni] = State.DynamicFaces.RadiativeConductivity[k];
          State.DynamicFaces.MaxPressureDeltaKpa[ni] = State.DynamicFaces.MaxPressureDeltaKpa[k];
          State.DynamicFaces.SurfaceArea[ni] = State.DynamicFaces.SurfaceArea[k];
          State.DynamicFaces.MinCollisionDiameter[ni] = State.DynamicFaces.MinCollisionDiameter[k];
          State.DynamicFaces.MaxCollisionDiameter[ni] = State.DynamicFaces.MaxCollisionDiameter[k];
          State.DynamicFaces.SourceEdge[ni] = State.DynamicFaces.SourceEdge[k];
          State.DynamicFaces.LimitedVel[ni] = 0f;
          State.DynamicFaces.MaxSafeAdvection[ni] = 0f;
          State.DynamicFaces.TFactor[ni] = 0f;
          State.DynamicFaces.FlowDirection[ni] = State.DynamicFaces.FlowDirection[k];
          State.DynamicFaces.ActivePumpRate[ni] = 0f;
          State.DynamicFaces.MaxPumpPressureKpa[ni] = State.DynamicFaces.MaxPumpPressureKpa[k];
          State.DynamicFaces.RegulatorKpa[ni] = State.DynamicFaces.RegulatorKpa[k];
          State.DynamicFaces.RegulatorMode[ni] = State.DynamicFaces.RegulatorMode[k];
          State.DynamicFaces.WindExposureX[ni] = 0f;
          State.DynamicFaces.WindExposureZ[ni] = 0f;
          State.DynamicFaces.FanVelocityNormal[ni] = 0f;
          State.DynamicFaces.FanSpeed[ni] = 0f;
          State.DynamicFaces.FacePressureOffsetKpa[ni] = State.DynamicFaces.FacePressureOffsetKpa[k];
          return;
        }
      }
    }

    /// <summary>
    /// Case 2 of sibling-face restoration: any sibling that split after
    /// <paramref name="dynRegIdx"/> owns a face in its own range referencing
    /// <paramref name="dynRegIdx"/>. Re-point it to <paramref name="parentRegIdx"/> before
    /// <paramref name="dynRegIdx"/> is zeroed and freed.
    /// </summary>
    private void RepointSiblingFacesToParent(int absorbedSlot, int dynRegIdx, int parentRegIdx)
    {
      for (int s = 0; s < State.DynRegionHighWater; s++)
      {
        if (s == absorbedSlot || State.DynamicRegions.Parent[s] != parentRegIdx) continue;
        int sStart = State.DynamicRegions.FaceStart[s];
        int sCount = State.DynamicRegions.FaceCount[s];
        for (int n = 0; n < sCount; n++)
        {
          int ni = sStart + n;
          if (State.DynamicFaces.RegionA[ni] == dynRegIdx)
            State.DynamicFaces.RegionA[ni] = parentRegIdx;
          if (State.DynamicFaces.RegionB[ni] == dynRegIdx)
            State.DynamicFaces.RegionB[ni] = parentRegIdx;
        }
      }
    }

    /// <summary>Counts a newly activated slot and raises the pool high-water mark to cover it.</summary>
    private void MarkSlotLive(int slot)
    {
      State.DynRegionCount++;
      if (slot + 1 > State.DynRegionHighWater)
        State.DynRegionHighWater = slot + 1;
    }

    /// <summary>
    /// Lowest free slot first, which keeps live regions packed against the start of the pool and the
    /// high-water mark (and so every region-range pass) as small as possible.
    /// </summary>
    private int FindFreeSlot()
    {
      for (int s = 0; s < AtmosphereGrid.MaxDynRegions; s++)
      {
        if (State.DynamicRegions.Parent[s] == -1)
        {
          // A freed slot may still hold condensed matter from an older build; start it dry.
          ClearCondensed(State.DynamicRegionPoolStart + s);
          return s;
        }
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

      if (State.DynamicFaces.TotalHeatCapFlux.Length != totalFaces)
        State.DynamicFaces.TotalHeatCapFlux.Resize(totalFaces, Unity.Collections.NativeArrayOptions.UninitializedMemory);

      if (State.DynamicFaces.ThermalFlux.Length != thermalFluxLength)
        State.DynamicFaces.ThermalFlux.Resize(thermalFluxLength, Unity.Collections.NativeArrayOptions.UninitializedMemory);

      // RadiativeFlux is a per-face output buffer written by the dynamic ComputeFaceRadiativeFlux
      // job and read by ApplyDynamicThermalFlux; it must be sized with the other flux buffers, or
      // those jobs write past a zero-length allocation and corrupt adjacent native memory.
      if (State.DynamicFaces.RadiativeFlux.Length != thermalFluxLength)
        State.DynamicFaces.RadiativeFlux.Resize(thermalFluxLength, Unity.Collections.NativeArrayOptions.UninitializedMemory);

      // Written by the dynamic ComputeEnclosingFaceThermalFlux and read by ApplyDynamicSolidThermalFlux;
      // same sizing rule, same consequence if it lags.
      if (State.DynamicFaces.SolidThermalFlux.Length != thermalFluxLength)
        State.DynamicFaces.SolidThermalFlux.Resize(thermalFluxLength, Unity.Collections.NativeArrayOptions.UninitializedMemory);
    }
  }
}
