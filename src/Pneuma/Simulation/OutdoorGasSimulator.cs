using System;
using System.Collections.Generic;
using SolarWeb.Pneuma.Constants;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Simulation
{
  /// <summary>What one plume cell held, carried across a grid rebuild or a save.</summary>
  public sealed class OutdoorGasRecord
  {
    public int WorldIndex;
    public float TemperatureK;
    public long[] GasUMoles = Array.Empty<long>();
    public long[] LiquidUMoles = Array.Empty<long>();
    public long[] SolidUMoles = Array.Empty<long>();

    /// <summary>
    /// True for air that was a room's until now (its roof is gone), so its release has not been
    /// counted in <see cref="AtmosphereManager.CumulativeOutdoorEmissionUMol"/> yet.
    /// </summary>
    public bool IsNewRelease;
  }

  /// <summary>
  /// Gas in the open air: plumes that drift, spread and thin out instead of vanishing at the wall.
  ///
  /// The outdoors is still the sentinel, an endless reservoir at ambient. Where released gas makes the
  /// air measurably different from ambient, that cell gets a region of its own from the dynamic pool
  /// (see <see cref="AtmosphereGrid.IsOutdoorRegion"/>), so breathing, danger, fire and overlays read
  /// it like any other region. The cell returns to the sentinel once it is ambient again.
  ///
  /// Rooms are not coupled to plume cells by faces. A room vents against the ambient air as it always
  /// did, and what crossed is placed in the cell outside the opening; where a plume stands at that
  /// opening, what the room draws in is the plume's air rather than clean ambient.
  ///
  /// Plume cells sit at ambient pressure, since nothing holds open air back, and exchange volumes of
  /// air. Per step each cell sends a share of its contents:
  ///  - downwind, at the ground wind scaled by the cells' shelter (WindMapManager exposure);
  ///  - to every side by eddies, which grow with the wind, and faster when the gas is heavier than air
  ///    and slumps along the ground;
  ///  - up into the air above, slowly in calm, faster in wind, fast for hot or light gas, and barely
  ///    for heavy gas on a still day. A roof overhead stops this.
  /// Clean ambient air takes the place of what left.
  ///
  /// Main thread only, with every job complete.
  /// </summary>
  public sealed class OutdoorGasSimulator
  {
    // ── Tuning ──────────────────────────────────────────────────────────────

    /// <summary>Off by default: hosts opt in. While off, gas that leaves the map is simply gone.</summary>
    public bool Enabled;

    /// <summary>Most plume cells alive at once. As it fills, thinner air counts as clean.</summary>
    public int MaxCells = 800;

    /// <summary>
    /// How far a cell's composition may be from ambient, as a mole fraction, and still count as clean
    /// air. 1e-4 is 100 ppm.
    /// </summary>
    public float CleanFraction = 1e-4f;

    /// <summary>How far (K) a cell's temperature may be from ambient and still count as clean air.</summary>
    public float CleanTemperatureK = 2f;

    /// <summary>Wind at breathing height as a share of the host's wind, which is the free wind above.</summary>
    public float GroundWindFactor = 0.3f;

    /// <summary>
    /// Below this ambient pressure (kPa) released gas is not tracked: with next to no air to hold it
    /// back it leaves at the speed of sound.
    /// </summary>
    public float MinAmbientKpa = 0.1f;

    private const double CellWidthM = 1.0;
    private const double CellHeightM = 2.5;
    private const double CellVolumeM3 = AtmosphereGrid.DefaultCellVolume;
    private const double Gravity = 9.81;

    private const double CalmEddyMs = 0.05, EddyPerWind = 0.10;
    private const double CalmRiseMs = 0.05, RisePerWind = 0.08;
    private const double BuoyantRise = 0.5, HeavySlump = 0.3;

    /// <summary>Largest share of a cell's contents that may leave in one substep.</summary>
    private const double MaxOutflow = 0.6;
    private const int MaxSubsteps = 6;

    /// <summary>A release fills cells outward from its opening, each to at most this share over what it holds at ambient pressure.</summary>
    private const double FillPerCell = 0.5;
    private const int MaxFillCells = 64;

    /// <summary>A burst bigger than the cells around it can take waits this many steps' worth; the rest blows clear.</summary>
    private const int MaxBacklogSteps = 60;

    private const int MaxWallWalkCells = 6;
    private static readonly int[] Dx = { 1, -1, 0, 0 };
    private static readonly int[] Dz = { 0, 0, 1, -1 };

    // ── State ───────────────────────────────────────────────────────────────

    private readonly AtmosphereManager manager;
    private AtmosphereGrid State => manager.State;

    private sealed class Release
    {
      public double[] UMol = Array.Empty<double>();
      public double Total;
      public double Energy; // Σ µmol * SpecificEnergyK
      public bool Backlog;
    }

    private readonly Dictionary<int, Release> releases = new();
    private readonly Stack<Release> releasePool = new();
    private readonly List<int> releaseCells = new();
    private readonly List<(int worldIdx, int gas, long uMol, float tempK)> emitted = new();
    private List<OutdoorGasRecord>? pendingRestore;

    /// <summary>Per gas, everything plume cells held (all phases) when this class last let go of them.</summary>
    private long[] inventory = Array.Empty<long>();
    private long[] inventoryNow = Array.Empty<long>();
    private double[] dispersed = Array.Empty<double>();

    // Plume cells of the current step, as local rows.
    private int count;
    private int capacity;
    private int gasCount;
    private int[] cellOf = Array.Empty<int>();
    private int[] regionOf = Array.Empty<int>();
    private double[] mol = Array.Empty<double>();   // row * gasCount + gas, µmol
    private double[] delta = Array.Empty<double>();
    private double[] energy = Array.Empty<double>();
    private double[] energyDelta = Array.Empty<double>();
    private int[] rowOfCell = Array.Empty<int>();   // -1 where no plume

    /// <summary>Gases in the ambient air, a plume or a release this step. The rest are zero everywhere and are skipped.</summary>
    private readonly List<int> present = new();

    private double[] ambient = Array.Empty<double>();      // µmol per cell
    private double[] ambientFraction = Array.Empty<double>();
    private double[] molarMass = Array.Empty<double>();
    private double ambientTotal, ambientSpecificEnergy, ambientMass, ambientKpa;
    private float ambientK;
    private double cleanFraction;

    private readonly HashSet<int> changedCells = new();
    private readonly List<(int cell, double weight)> outlets = new();
    private readonly List<int> fill = new();
    private readonly HashSet<int> fillSeen = new();
    private double[] inflowMix = Array.Empty<double>();
    private long[] inflowChange = Array.Empty<long>();

    private AtmosphereGrid? facesOf;
    private readonly List<int> outdoorFaces = new();

    public OutdoorGasSimulator(AtmosphereManager manager)
    {
      this.manager = manager;
    }

    /// <summary>
    /// Whether this map's outdoors can hold a plume: turned on, with air rather than vacuum or a sea.
    /// </summary>
    public bool IsActive
    {
      get
      {
        var env = State?.AmbientEnvironment;
        return Enabled && env != null && !env.IsSubmerged && env.uMolesInOneCell.IsCreated
          && env.TotalUMolesInOneCell > 0 && env.SentinelGasPressureKpa >= MinAmbientKpa;
      }
    }

    /// <summary>Plume cells alive after the last step.</summary>
    public int CellCount { get; private set; }

    /// <summary>
    /// Per gas, net µmol the plumes have passed on to the open air around them, ever. What was released
    /// and is not in a plume cell is here.
    /// </summary>
    public IReadOnlyList<double> DispersedUMol => dispersed;

    // ── Host API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Releases gas into the open air at a cell, for gas that leaves the map without crossing a face
    /// (a burst outdoor tank, a cut pipe). Counted as an outdoor emission. Survives a grid rebuild.
    /// </summary>
    public void Emit(int worldIdx, int gasId, long uMol, float tempK)
    {
      if (uMol <= 0 || gasId < 0 || worldIdx < 0) return;
      emitted.Add((worldIdx, gasId, uMol, tempK));
    }

    /// <summary>Drops every plume and pending release (test maps).</summary>
    public void Clear()
    {
      emitted.Clear();
      pendingRestore = null;
      RecycleReleases();
      ReleaseAllCells();
      Array.Clear(inventory, 0, inventory.Length);
      CellCount = 0;
    }

    /// <summary>Copies out every plume cell, for a save. The plumes themselves are left alone.</summary>
    public List<OutdoorGasRecord> Capture()
    {
      var list = new List<OutdoorGasRecord>();
      var st = State;
      if (st != null && st.DynamicRegions.Outdoor.IsCreated)
      {
        for (int slot = 0; slot < st.DynRegionHighWater; slot++)
        {
          if (st.DynamicRegions.Outdoor[slot] != 1) continue;
          int region = st.DynamicRegionPoolStart + slot;
          var rec = new OutdoorGasRecord
          {
            WorldIndex = st.DynamicRegions.WorldIdx[slot],
            TemperatureK = st.RegionPhysicsBuffer.TemperatureK[region],
            GasUMoles = new long[st.GasCount],
            LiquidUMoles = new long[st.GasCount],
            SolidUMoles = new long[st.GasCount]
          };
          for (int g = 0; g < st.GasCount; g++)
          {
            int idx = st.GetRegionUMoleIndex(g, region);
            rec.GasUMoles[g] = st.RegionGasComposition.uMoles[idx];
            rec.LiquidUMoles[g] = st.LiquidComposition.uMoles[idx];
            rec.SolidUMoles[g] = st.SolidComposition.uMoles[idx];
          }
          list.Add(rec);
        }
      }
      // Loaded or captured, but no Tick since to place them: still part of the map.
      if (pendingRestore != null) list.AddRange(pendingRestore);
      return list;
    }

    /// <summary>
    /// Puts plume cells back at the start of the next Tick: from a save, or with
    /// <see cref="OutdoorGasRecord.IsNewRelease"/> the air of a room that just became open ground.
    /// </summary>
    public void QueueRestore(IEnumerable<OutdoorGasRecord> records)
    {
      pendingRestore ??= new List<OutdoorGasRecord>();
      pendingRestore.AddRange(records);
    }

    internal void CaptureForRebuild()
    {
      var records = Capture();
      pendingRestore = records.Count > 0 ? records : null;
    }

    /// <summary>Places queued plume cells on the current grid now. Tick does this itself.</summary>
    public void RestorePending()
    {
      if (pendingRestore == null) return;
      var records = pendingRestore;
      pendingRestore = null;
      if (!IsActive) return;

      var st = State;
      EnsureGasArrays();
      LoadAmbient();
      int placed = 0;
      foreach (var rec in records)
      {
        int w = rec.WorldIndex;
        if (w < 0 || w >= st.WorldCellCount || rec.GasUMoles.Length != st.GasCount || rec.TemperatureK <= 0f) continue;

        int region = st.GridLookups.WorldToRegionIndex[w];
        if (region >= 0 && region < st.SimRegionCount)
        {
          MixIntoNewRoom(region, rec);
          continue;
        }

        if (rec.IsNewRelease)
          for (int g = 0; g < st.GasCount; g++)
            manager.AddOutdoorEmission(g, rec.GasUMoles[g] + At(rec.LiquidUMoles, g) + At(rec.SolidUMoles, g));

        // Not IsOpenAir: right after a rebuild the host may not have settled which cells are outdoors.
        if (region != st.SentinelRegionIndex || IsBarrier(w) || ++placed > capacity) continue;
        region = manager.RegionGraphMutator.CreateOutdoor(w);
        if (region < 0) continue;

        st.RegionPhysicsBuffer.TemperatureK[region] = rec.TemperatureK;
        for (int g = 0; g < st.GasCount; g++)
        {
          int idx = st.GetRegionUMoleIndex(g, region);
          st.RegionGasComposition.uMoles[idx] = rec.GasUMoles[g];
          st.LiquidComposition.uMoles[idx] = At(rec.LiquidUMoles, g);
          st.SolidComposition.uMoles[idx] = At(rec.SolidUMoles, g);
        }
        st.RecalculateRegionPressure(region);
        changedCells.Add(w);
      }
      SumInventory(inventory);
      RefreshExchangers();
    }

    private static long At(long[] values, int g) => g < values.Length ? values[g] : 0L;

    /// <summary>
    /// Walls went up around a plume: the new room was filled with ambient air, so trade that cell's
    /// share for what was really standing there.
    /// </summary>
    private void MixIntoNewRoom(int region, OutdoorGasRecord rec)
    {
      if (rec.IsNewRelease) return;
      var st = State;
      long moved = 0;
      for (int g = 0; g < st.GasCount; g++)
      {
        int idx = st.GetRegionUMoleIndex(g, region);
        long have = st.RegionGasComposition.uMoles[idx];
        long change = Math.Max(rec.GasUMoles[g] - (long)ambient[g], -have);
        if (change == 0) continue;
        st.RegionGasComposition.uMoles[idx] = have + change;
        manager.AddOutdoorEmission(g, -change);
        moved += change;
      }
      st.RegionGasComposition.TotalUMoles[region] += moved;
      st.RegionStates.ActiveTicks[region] = Math.Max(st.RegionStates.ActiveTicks[region], 60);
    }

    // ── Step ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Collects what left the map this step and moves the plumes. Must run while this step's face
    /// fluxes are still in place, before dynamic regions are absorbed.
    /// </summary>
    internal void Step(float timeStep)
    {
      if (!IsActive)
      {
        emitted.Clear();
        if (CellCount > 0 || releases.Count > 0) Clear();
        return;
      }

      EnsureGasArrays();
      LoadAmbient();
      LoadCells();
      BookReactions();

      CollectFaces(timeStep);
      CollectExchangers();
      CollectEmitted();

      if (count > 0 || releases.Count > 0)
      {
        FindPresentGases();
        PlaceReleases(timeStep);
        Transport(timeStep);
        StoreCells();
      }
      else CellCount = 0;

      SumInventory(inventory);
      RefreshExchangers();
      for (int i = 0; i < count; i++) rowOfCell[cellOf[i]] = -1;
    }

    private void EnsureGasArrays()
    {
      var st = State;
      if (gasCount != st.GasCount || capacity != Math.Max(1, MaxCells))
      {
        gasCount = st.GasCount;
        capacity = Math.Max(1, MaxCells);
        cellOf = new int[capacity];
        regionOf = new int[capacity];
        energy = new double[capacity];
        energyDelta = new double[capacity];
        mol = new double[capacity * gasCount];
        delta = new double[capacity * gasCount];
        ambient = new double[gasCount];
        ambientFraction = new double[gasCount];
        molarMass = new double[gasCount];
        inflowMix = new double[gasCount];
        inflowChange = new long[gasCount];
        Array.Resize(ref inventory, gasCount);
        inventoryNow = new long[gasCount];
        Array.Resize(ref dispersed, gasCount);
        releasePool.Clear();
        releases.Clear();
      }
      if (rowOfCell.Length != st.WorldCellCount)
      {
        rowOfCell = new int[st.WorldCellCount];
        Array.Fill(rowOfCell, -1);
      }
    }

    private void LoadAmbient()
    {
      var env = State.AmbientEnvironment;
      ambientK = env.TemperatureK;
      ambientKpa = env.SentinelGasPressureKpa;
      ambientSpecificEnergy = AtmosphereCalc.SpecificEnergyK(ambientK);
      ambientTotal = 0;
      ambientMass = 0;
      var data = manager.GasRegistry.GasData;
      for (int g = 0; g < gasCount; g++)
      {
        ambient[g] = env.uMolesInOneCell[g];
        ambientTotal += ambient[g];
        molarMass[g] = data.MolarMass[g];
        ambientMass += ambient[g] * molarMass[g];
      }
      for (int g = 0; g < gasCount; g++) ambientFraction[g] = ambientTotal > 0 ? ambient[g] / ambientTotal : 0;
      ambientMass = ambientTotal > 0 ? ambientMass / ambientTotal : 28.97;
    }

    private void FindPresentGases()
    {
      present.Clear();
      for (int g = 0; g < gasCount; g++)
      {
        bool found = ambient[g] > 0;
        for (int i = 0; i < count && !found; i++) found = mol[i * gasCount + g] > 0;
        if (!found)
          foreach (var r in releases.Values)
            if (r.UMol[g] > 0) { found = true; break; }
        if (found) present.Add(g);
      }
    }

    private void LoadCells()
    {
      var st = State;
      count = 0;
      for (int slot = 0; slot < st.DynRegionHighWater; slot++)
      {
        if (st.DynamicRegions.Outdoor[slot] != 1) continue;
        int region = st.DynamicRegionPoolStart + slot;
        int w = st.DynamicRegions.WorldIdx[slot];

        // Something was built here, or the cap was lowered.
        if (count >= capacity || IsBarrier(w))
        {
          for (int g = 0; g < gasCount; g++) dispersed[g] += st.RegionGasComposition.uMoles[st.GetRegionUMoleIndex(g, region)];
          Drop(region, w);
          continue;
        }

        int i = count++;
        cellOf[i] = w;
        regionOf[i] = region;
        rowOfCell[w] = i;
        double total = 0;
        for (int g = 0; g < gasCount; g++)
        {
          double u = st.RegionGasComposition.uMoles[st.GetRegionUMoleIndex(g, region)];
          mol[i * gasCount + g] = u;
          total += u;
        }
        energy[i] = total * AtmosphereCalc.SpecificEnergyK(Math.Max(1f, st.RegionPhysicsBuffer.TemperatureK[region]));
      }

      // As the pool fills, let the faintest air go first rather than refuse a fresh leak.
      double load = (double)count / capacity;
      double over = Math.Max(0, load - 0.5) * 2;
      cleanFraction = CleanFraction * (1 + 20 * over * over);
    }

    /// <summary>
    /// Anything that changed inside plume cells since the last step was the map's doing (breathing,
    /// fire, plants, an injection), not dispersal, so it is outdoor traffic to book.
    /// </summary>
    private void BookReactions()
    {
      SumInventory(inventoryNow);
      for (int g = 0; g < gasCount; g++)
      {
        long change = inventoryNow[g] - inventory[g];
        if (change != 0) manager.AddOutdoorEmission(g, change);
      }
    }

    private long Held(int idx) => State.RegionGasComposition.uMoles[idx] + State.LiquidComposition.uMoles[idx] + State.SolidComposition.uMoles[idx];

    private void SumInventory(long[] into)
    {
      Array.Clear(into, 0, into.Length);
      var st = State;
      for (int slot = 0; slot < st.DynRegionHighWater; slot++)
      {
        if (st.DynamicRegions.Outdoor[slot] != 1) continue;
        for (int g = 0; g < gasCount; g++)
          into[g] += Held(st.GetRegionUMoleIndex(g, st.DynamicRegionPoolStart + slot));
      }
    }

    // ── Collecting releases ─────────────────────────────────────────────────

    private void CollectFaces(float timeStep)
    {
      var st = State;
      int sentinel = st.SentinelRegionIndex;
      var sf = st.RegionFaceBuffer;

      if (!ReferenceEquals(facesOf, st))
      {
        // Which static faces touch the outdoors is fixed for the life of a grid.
        facesOf = st;
        outdoorFaces.Clear();
        for (int f = 0; f < sf.TotalFaceCount; f++)
          if (sf.FaceType[f] == 0 && (sf.FaceRegionA[f] == sentinel) != (sf.FaceRegionB[f] == sentinel))
            outdoorFaces.Add(f);
      }

      foreach (int f in outdoorFaces)
      {
        if (sf.FaceGasPermeability[f] <= 0f && sf.FaceActivePumpRate[f] <= 0f) continue;
        bool aInside = sf.FaceRegionB[f] == sentinel;
        FindStaticOutlets(f);
        if (outlets.Count == 0) continue;
        CollectFace(sf.FaceGasFlux, f, sf.FaceStride, aInside ? sf.FaceRegionA[f] : sf.FaceRegionB[f], aInside,
          sf.FaceFlowDirection[f] != 0, Math.Min(sf.FaceGasPermeability[f], sf.FaceSurfaceArea[f]),
          sf.MinCollisionDiameter[f], sf.MaxCollisionDiameter[f], timeStep);
      }

      var df = st.DynamicFaces;
      int dynFaces = df.RegionA.Length;
      if (dynFaces == 0 || df.GasFlux.Length < dynFaces * gasCount) return;
      var dynFlux = df.GasFlux.AsArray();
      for (int f = 0; f < dynFaces; f++)
      {
        int a = df.RegionA[f], b = df.RegionB[f];
        if ((a == sentinel) == (b == sentinel) || df.Type[f] != 0 || df.GasPermeability[f] <= 0f) continue;
        bool aInside = b == sentinel;
        int inside = aInside ? a : b;
        if (inside < st.DynamicRegionPoolStart) continue;

        outlets.Clear();
        AddOpenNeighbours(st.DynamicRegions.WorldIdx[inside - st.DynamicRegionPoolStart]);
        if (outlets.Count == 0) continue;
        CollectFace(dynFlux, f, dynFaces, inside, aInside, df.FlowDirection[f] != 0,
          Math.Min(df.GasPermeability[f], df.SurfaceArea[f]),
          df.MinCollisionDiameter[f], df.MaxCollisionDiameter[f], timeStep);
      }
    }

    /// <summary>
    /// Books one face: its outflow becomes a release at the outlets, and where a plume stands there the
    /// inside region gets the plume's air for the ambient air the flux job gave it.
    /// </summary>
    private void CollectFace(Unity.Collections.NativeArray<float> flux, int face, int stride, int inside, bool aInside,
      bool oneWay, double openArea, float minDiameter, float maxDiameter, float timeStep)
    {
      var st = State;
      double sign = aInside ? 1 : -1;
      double outTotal = 0, inTotal = 0;
      for (int g = 0; g < gasCount; g++)
      {
        double u = flux[g * stride + face] * sign;
        if (u > 0) outTotal += u; else inTotal -= u;
      }

      double plumeWeight = 0, allWeight = 0;
      foreach (var (cell, weight) in outlets)
      {
        allWeight += weight;
        if (rowOfCell[cell] >= 0) plumeWeight += weight;
      }
      if (allWeight <= 0) return;

      if (outTotal >= 1)
      {
        double specific = AtmosphereCalc.SpecificEnergyK(Math.Max(1f, st.RegionPhysicsBuffer.PreviousTemperatureK[inside]));
        foreach (var (cell, weight) in outlets)
        {
          double share = weight / allWeight;
          var r = ReleaseAt(cell);
          for (int g = 0; g < gasCount; g++)
          {
            double u = flux[g * stride + face] * sign * share;
            if (u > 0) r.UMol[g] += u;
          }
          r.Total += outTotal * share;
          r.Energy += outTotal * share * specific;
        }
      }

      if (plumeWeight <= 0) return;

      double plumeShare = plumeWeight / allWeight;
      double insideTotal = Math.Max(0, st.RegionGasComposition.TotalUMoles[inside]);

      // The air standing at the opening, less any species its filter stops.
      var diameters = manager.GasRegistry.GasData.CollisionDiameter;
      Array.Clear(inflowMix, 0, gasCount);
      double mixTotal = 0;
      double mixEnergy = 0, mixAll = 0;
      foreach (var (cell, weight) in outlets)
      {
        int row = rowOfCell[cell];
        if (row < 0) continue;
        double rowTotal = RowTotal(row);
        if (rowTotal <= 0) continue;
        double w = weight / plumeWeight;
        mixEnergy += energy[row] / rowTotal * w;
        mixAll += w;
        for (int g = 0; g < gasCount; g++)
        {
          if (diameters[g] < minDiameter || diameters[g] > maxDiameter) continue;
          double x = mol[row * gasCount + g] / rowTotal * w;
          inflowMix[g] += x;
          mixTotal += x;
        }
      }
      if (mixTotal <= 0) return;

      // An opening trades air both ways even with no net flow. The flux job did that trade against
      // ambient air, whatever stands outside, so a cloud at an open door was held out by clean air
      // that is not there. Undo its two-way part and trade with the plume instead, at the job's own
      // rate (diffusion, capped at a quarter of the room per step over its openings) or by eddies.
      double twoWay = 0, swapped = 0;
      if (!oneWay && insideTotal > 0)
      {
        twoWay = Math.Min(outTotal, inTotal);
        double weightSum = 0, conductance = 0;
        var diffusion = manager.GasRegistry.GasData.S_Constants;
        for (int g = 0; g < gasCount; g++)
        {
          double gap = Math.Abs(inflowMix[g] - st.RegionGasComposition.uMoles[st.GetRegionUMoleIndex(g, inside)] / insideTotal);
          weightSum += gap;
          conductance += gap * diffusion[g];
        }
        double rate = weightSum > 0 ? conductance / weightSum * 1e6 : 0;
        double eddies = (CalmEddyMs + EddyPerWind * WindSpeedAt(outlets[0].cell)) * ambientTotal / CellVolumeM3;
        int openings = inside >= st.DynamicRegionPoolStart
          ? st.DynamicRegions.FaceCount[inside - st.DynamicRegionPoolStart]
          : st.RegionFaceBuffer.RegionOpenFaceCounts[inside];
        swapped = plumeShare * Math.Min((rate + eddies) * openArea * timeStep, 0.25 * insideTotal / Math.Max(1, openings));
      }
      double drawn = (inTotal - twoWay) * plumeShare;
      if (drawn + swapped + twoWay < 1) return;

      long netMoved = 0;
      for (int g = 0; g < gasCount; g++)
      {
        double u = flux[g * stride + face] * sign;
        // What the flux job did that the plume does instead: all it drew in, and the matching share of
        // what it let out.
        double undo = (u < 0 ? u : outTotal > 0 ? u * twoWay / outTotal : 0) * plumeShare;
        int idx = st.GetRegionUMoleIndex(g, inside);
        long have = st.RegionGasComposition.uMoles[idx];
        bool passes = diameters[g] >= minDiameter && diameters[g] <= maxDiameter;
        double left = passes ? swapped * Math.Max(0, have + undo) / insideTotal : 0;
        double arrives = drawn * inflowMix[g] / mixTotal + swapped * inflowMix[g];
        long change = Math.Max((long)(arrives + undo - left), -have);
        inflowChange[g] = change;
        if (change == 0) continue;
        st.RegionGasComposition.uMoles[idx] = have + change;
        netMoved += change;
        manager.AddOutdoorEmission(g, -change);
      }

      // Out of the plume, or into it: the ambient air that was not drawn after all stays outside.
      foreach (var (cell, weight) in outlets)
      {
        int row = rowOfCell[cell];
        if (row < 0) continue;
        double specific = energy[row] / Math.Max(1, RowTotal(row));
        double share = weight / plumeWeight;
        for (int g = 0; g < gasCount; g++)
        {
          int k = row * gasCount + g;
          double wanted = mol[k] - inflowChange[g] * share;
          double now = Math.Max(0, wanted);
          energy[row] += (now - mol[k]) * specific;
          mol[k] = now;
          dispersed[g] += wanted - now; // a cell too thin to supply it drew on the air around
        }
      }

      double arrived = drawn + swapped;
      double insideSpecific = AtmosphereCalc.SpecificEnergyK(Math.Max(1f, st.RegionPhysicsBuffer.TemperatureK[inside]));
      double airSpecific = mixAll > 0 ? mixEnergy / mixAll : ambientSpecificEnergy;
      // What the flux job drew was already mixed in at ambient temperature by the advective pass.
      double gain = drawn * (airSpecific - ambientSpecificEnergy) + swapped * (airSpecific - insideSpecific);
      double after = Math.Max(arrived, insideTotal + netMoved);
      st.RegionPhysicsBuffer.TemperatureK[inside] = AtmosphereCalc.TemperatureFromSpecificEnergyK(
        (float)Math.Max(1, insideSpecific + gain / after));
      st.RegionGasComposition.TotalUMoles[inside] += netMoved;
      st.RegionStates.ActiveTicks[inside] = Math.Max(st.RegionStates.ActiveTicks[inside], 10);
    }

    private void CollectExchangers()
    {
      var buf = manager.ExchangerBuffer;
      if (buf == null || buf.Count == 0 || !buf.BatchRegionIndices.IsCreated) return;
      int sentinel = State.SentinelRegionIndex;
      for (int b = 0; b < buf.BatchRegionIndices.Length; b++)
      {
        if (buf.BatchRegionIndices[b] != sentinel) continue;
        int end = buf.BatchStartIndices[b] + buf.BatchCounts[b];
        for (int ex = buf.BatchStartIndices[b]; ex < end; ex++)
        {
          long u = buf.ActualFluxResultsUMol[ex];
          int gas = buf.GasIds[ex];
          if (u > 0 && gas >= 0 && gas < gasCount) AddRelease(buf.ExchangerWorldIndices[ex], gas, u, ambientK);
        }
      }
    }

    private void CollectEmitted()
    {
      foreach (var (w, gas, u, tempK) in emitted)
      {
        if (gas >= gasCount) continue;
        manager.AddOutdoorEmission(gas, u);
        AddRelease(w, gas, u, tempK > 0f ? tempK : ambientK);
      }
      emitted.Clear();
    }

    private void AddRelease(int worldIdx, int gas, double u, float tempK)
    {
      if (worldIdx < 0 || worldIdx >= State.WorldCellCount) return;
      outlets.Clear();
      if (IsOpenAir(worldIdx)) outlets.Add((worldIdx, 1));
      else AddOpenNeighbours(worldIdx);
      if (outlets.Count == 0) { dispersed[gas] += u; return; }

      double share = u / outlets.Count;
      foreach (var (cell, _) in outlets)
      {
        var r = ReleaseAt(cell);
        r.UMol[gas] += share;
        r.Total += share;
        r.Energy += share * AtmosphereCalc.SpecificEnergyK(tempK);
      }
    }

    private Release ReleaseAt(int cell)
    {
      if (!releases.TryGetValue(cell, out var r))
      {
        r = releasePool.Count > 0 ? releasePool.Pop() : new Release { UMol = new double[gasCount] };
        releases[cell] = r;
      }
      return r;
    }

    private void RecycleReleases()
    {
      foreach (var r in releases.Values) Recycle(r);
      releases.Clear();
    }

    private void Recycle(Release r)
    {
      Array.Clear(r.UMol, 0, r.UMol.Length);
      r.Total = 0;
      r.Energy = 0;
      r.Backlog = false;
      releasePool.Push(r);
    }

    // ── Where a face opens ──────────────────────────────────────────────────

    /// <summary>
    /// Outdoor cells a static face opens at, weighted by how freely gas reaches each: a wall with one
    /// vent in it lets its gas out at the vent.
    /// </summary>
    private void FindStaticOutlets(int face)
    {
      outlets.Clear();
      var st = State;
      if (st.FaceOutletCells.TryGetValue(face, out int outlet))
      {
        if (outlet < 0 || outlet >= st.WorldCellCount) return;
        if (IsOpenAir(outlet)) outlets.Add((outlet, 1));
        else AddOpenNeighbours(outlet);
        return;
      }

      var topo = st.TopologyBuffer;
      if (!topo.FaceLinkCounts.IsCreated || face >= topo.FaceLinkCounts.Length) return;
      int offset = topo.FaceLinkOffsets[face];
      for (int l = 0; l < topo.FaceLinkCounts[face]; l++)
      {
        int start = topo.FaceLinkWorldStart[offset + l];
        var dir = topo.FaceLinkDirection[offset + l];
        if (dir.x == 0 && dir.z == 0) continue;
        int x = start % st.MapWidth, z = start / st.MapWidth;
        double resistance = 1;
        for (int step = 0; step < MaxWallWalkCells; step++)
        {
          x += dir.x;
          z += dir.z;
          if (x < 0 || x >= st.MapWidth || z < 0 || z >= st.MapHeight) break;
          int w = z * st.MapWidth + x;
          if (IsOpenAir(w))
          {
            AddOutlet(w, 1 / resistance);
            break;
          }
          if ((topo.CellFlags[w] & 8) != 0) break; // another room
          double perm = topo.CellGasPermeability[w];
          if (perm <= 0) break;
          resistance += 1 / perm;
        }
      }
    }

    private void AddOutlet(int cell, double weight)
    {
      for (int i = 0; i < outlets.Count; i++)
      {
        if (outlets[i].cell != cell) continue;
        outlets[i] = (cell, outlets[i].weight + weight);
        return;
      }
      outlets.Add((cell, weight));
    }

    private void AddOpenNeighbours(int worldIdx)
    {
      if (worldIdx < 0) return;
      for (int d = 0; d < 4; d++)
      {
        int n = Neighbour(worldIdx, d);
        if (n >= 0 && IsOpenAir(n)) AddOutlet(n, 1);
      }
    }

    private int Neighbour(int worldIdx, int d)
    {
      int x = worldIdx % State.MapWidth + Dx[d], z = worldIdx / State.MapWidth + Dz[d];
      return x < 0 || x >= State.MapWidth || z < 0 || z >= State.MapHeight ? -1 : z * State.MapWidth + x;
    }

    private bool IsBarrier(int w)
    {
      var flags = State.TopologyBuffer.CellFlags;
      return !flags.IsCreated || w >= flags.Length || (flags[w] & 1) != 0;
    }

    /// <summary>A cell under open air that gas can stand in: marked outdoors, not solid, and no other region's.</summary>
    private bool IsOpenAir(int w)
    {
      var flags = State.TopologyBuffer.CellFlags;
      if (!flags.IsCreated || w >= flags.Length) return false;
      if ((flags[w] & (1 | 8 | 32)) != 32) return false; // barrier, simulated, outdoors
      return State.IsOutdoors(State.GridLookups.WorldToRegionIndex[w]);
    }

    // ── Placing releases ────────────────────────────────────────────────────

    private void PlaceReleases(float timeStep)
    {
      releaseCells.Clear();
      releaseCells.AddRange(releases.Keys);
      double room = FillPerCell * ambientTotal;

      foreach (int cell in releaseCells)
      {
        var r = releases[cell];
        if (r.Total <= 0 || !IsOpenAir(cell) || (rowOfCell[cell] < 0 && !r.Backlog && !IsNoticeable(cell, r, timeStep)))
        {
          Disperse(r, 1);
          releases.Remove(cell);
          Recycle(r);
          continue;
        }

        // The opening's own cell takes what it can, then open cells outward from it, nearest first.
        double left = r.Total;
        double perUMol = 1 / r.Total;
        fill.Clear();
        fillSeen.Clear();
        fill.Add(cell);
        fillSeen.Add(cell);
        for (int i = 0; i < fill.Count && left > 0; i++)
        {
          int row = RowFor(fill[i]);
          if (row < 0) break;
          double total = RowTotal(row);
          double take = Math.Min(left, CellFull(RowTemperature(row, total)) * (1 + FillPerCell) - total);
          if (take > 0)
          {
            double share = take * perUMol;
            foreach (int g in present) mol[row * gasCount + g] += r.UMol[g] * share;
            energy[row] += r.Energy * share;
            left -= take;
          }
          for (int d = 0; d < 4 && fill.Count < MaxFillCells; d++)
          {
            int n = Neighbour(fill[i], d);
            if (n >= 0 && IsOpenAir(n) && fillSeen.Add(n)) fill.Add(n);
          }
        }

        if (left <= 1)
        {
          releases.Remove(cell);
          Recycle(r);
          continue;
        }

        // More than the air around the opening takes in one step: hold it there for the next.
        double keep = Math.Min(left, room * MaxFillCells * MaxBacklogSteps);
        Disperse(r, (left - keep) * perUMol);
        double kept = keep * perUMol;
        foreach (int g in present) r.UMol[g] *= kept;
        r.Energy *= kept;
        r.Total = keep;
        r.Backlog = true;
      }
    }

    /// <summary>
    /// Whether a release would leave a mark: the difference from ambient it would settle at if it kept
    /// up, against the rate the cell's air is replaced. A pawn breathing outdoors is not a plume.
    /// </summary>
    private bool IsNoticeable(int cell, Release r, float timeStep)
    {
      double wind = WindSpeedAt(cell);
      double replaced = timeStep * ((wind + 4 * (CalmEddyMs + EddyPerWind * wind)) / CellWidthM
        + (CalmRiseMs + RisePerWind * wind) / CellHeightM);
      double scale = 1 / (ambientTotal * Math.Clamp(replaced, 0.005, 1));

      double differs = 0;
      foreach (int g in present) differs += Math.Abs(r.UMol[g] - r.Total * ambientFraction[g]);
      if (differs * 0.5 * scale > cleanFraction * 1.5) return true;
      return Math.Abs(r.Energy - r.Total * ambientSpecificEnergy) * scale > CleanTemperatureK * 1.5;
    }

    private void Disperse(Release r, double share)
    {
      if (share <= 0) return;
      foreach (int g in present) dispersed[g] += r.UMol[g] * share;
    }

    /// <summary>The cell's row, starting it as a plume of plain ambient air if it had none. -1 when full.</summary>
    private int RowFor(int cell)
    {
      int row = rowOfCell[cell];
      if (row >= 0) return row;
      if (count >= capacity) return -1;
      int region = manager.RegionGraphMutator.CreateOutdoor(cell);
      if (region < 0) return -1;

      row = count++;
      cellOf[row] = cell;
      regionOf[row] = region;
      rowOfCell[cell] = row;
      for (int g = 0; g < gasCount; g++)
      {
        mol[row * gasCount + g] = ambient[g];
        delta[row * gasCount + g] = 0;
        dispersed[g] -= ambient[g];
      }
      energy[row] = ambientTotal * ambientSpecificEnergy;
      energyDelta[row] = 0;
      changedCells.Add(cell);
      return row;
    }

    // ── Moving the plumes ───────────────────────────────────────────────────

    private (double x, double z) WindAt(int cell)
    {
      var map = manager.WindMap;
      double shelter = map != null && map.IsInitialized && cell < map.CellWindExposure.Length ? map.CellWindExposure[cell] : 1;
      double k = GroundWindFactor * shelter;
      return (manager.WindVelocity.x * k, manager.WindVelocity.y * k);
    }

    private double WindSpeedAt(int cell)
    {
      var (x, z) = WindAt(cell);
      return Math.Sqrt(x * x + z * z);
    }

    private bool IsRoofed(int cell)
    {
      var map = manager.WindMap;
      return map != null && map.IsRoofed.IsCreated && cell < map.IsRoofed.Length && map.IsRoofed[cell] == 1;
    }

    private void Transport(float timeStep)
    {
      double freeWind = GroundWindFactor * Math.Sqrt(manager.WindVelocity.x * manager.WindVelocity.x + manager.WindVelocity.y * manager.WindVelocity.y);
      // A wind along the diagonal crosses two sides at once.
      int substeps = (int)Math.Clamp(Math.Ceiling(freeWind * 1.5 * timeStep / CellWidthM / (MaxOutflow * 0.8)), 1, MaxSubsteps);
      double dt = timeStep / substeps;
      for (int s = 0; s < substeps; s++) MoveOnce(dt);
    }

    private void MoveOnce(double dt)
    {
      int before = count;
      Span<double> sides = stackalloc double[4];
      Span<int> neighbours = stackalloc int[4];

      for (int i = 0; i < before; i++)
      {
        int cell = cellOf[i];
        double total = 0, mass = 0, differs = 0;
        foreach (int g in present)
        {
          double u = mol[i * gasCount + g];
          total += u;
          mass += u * molarMass[g];
        }
        if (total <= 0) continue;
        foreach (int g in present) differs += Math.Abs(mol[i * gasCount + g] / total - ambientFraction[g]);
        differs *= 0.5;

        double specific = energy[i] / total;
        double tempK = AtmosphereCalc.TemperatureFromSpecificEnergyK((float)specific);
        double full = CellFull(tempK);

        // Lift per weight of ambient air: positive rises, negative sinks. Compared at ambient pressure.
        double lift = 1 - (mass / total * full) / (ambientMass * ambientTotal);
        var (wx, wz) = WindAt(cell);
        double wind = Math.Sqrt(wx * wx + wz * wz);
        double eddy = CalmEddyMs + EddyPerWind * wind;
        double rise = CalmRiseMs + RisePerWind * wind;
        if (lift > 0) rise += BuoyantRise * Math.Sqrt(Gravity * CellHeightM * lift);
        else
        {
          double sink = Gravity * CellHeightM * -lift;
          eddy += HeavySlump * Math.Sqrt(sink);
          rise /= 1 + 4 * sink / (wind * wind + 0.25);
        }

        bool roofed = IsRoofed(cell);
        int openings = roofed ? 0 : 1;
        for (int d = 0; d < 4; d++)
        {
          int n = Neighbour(cell, d);
          bool open = n < 0 || IsOpenAir(n); // off the map edge is open country
          neighbours[d] = open ? n : -2;
          sides[d] = 0;
          if (!open) continue;
          openings++;
          double along = wx * Dx[d] + wz * Dz[d];
          if (n >= 0)
          {
            var (nx, nz) = WindAt(n);
            along = 0.5 * (along + nx * Dx[d] + nz * Dz[d]);
          }
          sides[d] = (Math.Max(0, along) + eddy) * dt / CellWidthM;
        }
        double up = roofed ? 0 : rise * dt / CellHeightM;
        if (openings == 0) continue;

        // Open air cannot hold pressure: whatever is over a cell's worth pushes out every open side.
        double excess = Math.Max(0, 1 - full / total) / openings;
        double leaving = 0;
        for (int d = 0; d < 4; d++)
        {
          if (neighbours[d] == -2) continue;
          sides[d] += excess;
          leaving += sides[d];
        }
        if (!roofed) up += excess;
        leaving += up;
        double scale = leaving > MaxOutflow ? MaxOutflow / leaving : 1;

        double heat = Math.Abs(tempK - ambientK);
        double toAir = up * scale;
        for (int d = 0; d < 4; d++)
        {
          double share = sides[d] * scale;
          if (share <= 0) continue;
          int n = neighbours[d];
          int row = n >= 0 ? rowOfCell[n] : -1;
          if (row < 0 && n >= 0)
          {
            // Clean air next door joins the plume once what reaches it would still be noticeable there.
            double reaches = Math.Min(1, sides[d] / Math.Max(leaving, 1e-9));
            if (differs * reaches > cleanFraction * 1.5 || heat * reaches > CleanTemperatureK * 1.5) row = RowFor(n);
          }
          if (row < 0) { toAir += share; continue; }
          foreach (int g in present)
          {
            double moved = mol[i * gasCount + g] * share;
            delta[i * gasCount + g] -= moved;
            delta[row * gasCount + g] += moved;
          }
          energyDelta[i] -= energy[i] * share;
          energyDelta[row] += energy[i] * share;
        }

        if (toAir > 0)
        {
          foreach (int g in present)
          {
            double moved = mol[i * gasCount + g] * toAir;
            delta[i * gasCount + g] -= moved;
            dispersed[g] += moved;
          }
          energyDelta[i] -= energy[i] * toAir;
        }
      }

      for (int i = 0; i < count; i++)
      {
        double total = 0;
        foreach (int g in present)
        {
          int k = i * gasCount + g;
          mol[k] = Math.Max(0, mol[k] + delta[k]);
          delta[k] = 0;
          total += mol[k];
        }
        energy[i] = Math.Max(total, energy[i] + energyDelta[i]);
        energyDelta[i] = 0;

        // Clean air fills in behind what left.
        double tempK = RowTemperature(i, total);
        double room = 1 - total / CellFull(tempK);
        if (room <= 0) continue;
        foreach (int g in present)
        {
          double u = ambient[g] * room;
          mol[i * gasCount + g] += u;
          dispersed[g] -= u;
        }
        energy[i] += ambientTotal * room * ambientSpecificEnergy;
      }
    }

    /// <summary>µmol a cell holds at ambient pressure and this temperature.</summary>
    private double CellFull(double tempK) =>
      ambientKpa * 1000.0 * CellVolumeM3 / (AtmosphereConstants.R * Math.Max(1, tempK)) * 1e6;

    private float RowTemperature(int row, double total) =>
      total > 0 ? AtmosphereCalc.TemperatureFromSpecificEnergyK((float)(energy[row] / total)) : ambientK;

    private double RowTotal(int row)
    {
      double total = 0;
      for (int g = 0; g < gasCount; g++) total += mol[row * gasCount + g];
      return total;
    }

    // ── Writing back ────────────────────────────────────────────────────────

    private void StoreCells()
    {
      var st = State;
      var phys = st.RegionPhysicsBuffer;
      int kept = 0;
      for (int i = 0; i < count; i++)
      {
        int region = regionOf[i], cell = cellOf[i];
        double total = RowTotal(i);
        float tempK = RowTemperature(i, total);

        double differs = 0;
        foreach (int g in present)
          differs += Math.Abs((total > 0 ? mol[i * gasCount + g] / total : 0) - ambientFraction[g]);
        bool clean = differs * 0.5 < cleanFraction
          && Math.Abs(tempK - ambientK) < CleanTemperatureK
          && total < CellFull(tempK) * 1.02
          && !releases.ContainsKey(cell);
        if (clean)
        {
          foreach (int g in present) dispersed[g] += mol[i * gasCount + g];
          Drop(region, cell);
          rowOfCell[cell] = -1;
          continue;
        }

        long stored = 0;
        double mass = 0, cp = 0;
        foreach (int g in present)
        {
          long u = (long)Math.Round(mol[i * gasCount + g]);
          dispersed[g] += mol[i * gasCount + g] - u;
          st.RegionGasComposition.uMoles[st.GetRegionUMoleIndex(g, region)] = u;
          double x = total > 0 ? mol[i * gasCount + g] / total : 0;
          phys.MolarFractions[g * st.RegionStride + region] = (float)x;
          mass += x * molarMass[g];
          cp += x * manager.GasRegistry.GasData.MolarHeatCapacityCp[g];
          stored += u;
        }
        st.RegionGasComposition.TotalUMoles[region] = stored;
        st.RegionGasComposition.InvTotalUMoles[region] = stored > 0 ? 1f / stored : 0f;
        st.RegionGasComposition.PressureKpa[region] = (float)(total * 1e-6 * AtmosphereConstants.R * tempK / CellVolumeM3 / 1000.0);
        phys.AverageMolarMass[region] = (float)mass;
        phys.MixtureMolarCp[region] = (float)cp;
        phys.TemperatureK[region] = tempK;
        phys.RegionVolumes[region] = AtmosphereGrid.DefaultCellVolume;
        // No structure of its own: these only have to agree with the air so nothing reads as a draught.
        phys.EnclosingTemperatureK[region] = tempK;
        phys.InternalMassTemperatureK[region] = tempK;
        st.RegionStates.ActiveTicks[region] = 10;
        st.RegionStates.IsActive[region] = true;

        // Close ranks over dropped rows, so rowOfCell stays right for the cleanup at the end of Step.
        cellOf[kept] = cell;
        regionOf[kept] = region;
        kept++;
      }
      count = kept;
      CellCount = kept;
    }

    private void Drop(int region, int cell)
    {
      manager.RegionGraphMutator.ReleaseOutdoor(region);
      changedCells.Add(cell);
    }

    private void ReleaseAllCells()
    {
      var st = State;
      if (st == null || !st.DynamicRegions.Outdoor.IsCreated) return;
      for (int slot = st.DynRegionHighWater - 1; slot >= 0; slot--)
        if (st.DynamicRegions.Outdoor[slot] == 1)
          Drop(st.DynamicRegionPoolStart + slot, st.DynamicRegions.WorldIdx[slot]);
      RefreshExchangers();
    }

    /// <summary>
    /// Exchangers are batched by region and re-batched only when marked dirty. One standing in a cell
    /// that just gained or lost its region would go on using the old index.
    /// </summary>
    private void RefreshExchangers()
    {
      if (changedCells.Count == 0) return;
      var buf = manager.ExchangerBuffer;
      if (buf != null && !buf.IsDirty)
      {
        for (int i = 0; i < buf.Count; i++)
        {
          if (!changedCells.Contains(buf.ExchangerWorldIndices[i])) continue;
          buf.IsDirty = true;
          break;
        }
      }
      changedCells.Clear();
    }
  }
}
