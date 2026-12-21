using System;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Simulation
{
  /// <summary>
  /// The structural heat constants and helpers host code needs, forwarded from ThermalMath so callers
  /// outside the simulation do not have to reference the jobs assembly.
  /// </summary>
  public static class StructuralThermal
  {
    public const float IndoorFilmCoefficientWm2K = ThermalMath.IndoorFilmCoefficientWm2K;
    public const float VacuumCapacityPerCellJK = ThermalMath.VacuumCapacityPerCellJK;
    public const float MinShellCapacityJK = ThermalMath.MinShellCapacityJK;

    /// <summary>Heat capacity (J/K) of a region's gas node. See ThermalMath.GetRegionThermalCapacity.</summary>
    public static float GasCapacity(float totalUMoles, float volume, float mixtureMolarCp, float temperatureK,
                                    float condensedCapacity = 0f) =>
      ThermalMath.GetRegionThermalCapacity(totalUMoles, volume, mixtureMolarCp, temperatureK, condensedCapacity);

    /// <summary>Applies joules to a structural node. See ThermalMath.ApplyStructureHeat.</summary>
    public static void ApplyStructureHeat(ref float temperatureK, float capacity, float joules) =>
      ThermalMath.ApplyStructureHeat(ref temperatureK, capacity, joules);

    /// <summary>Which node carries a region's side of a structural or radiative face. See ThermalMath.UsesShellNode.</summary>
    public static bool UsesShellNode(float enclosingThermalCapacity, bool isAirSideOfVessel) =>
      ThermalMath.UsesShellNode(enclosingThermalCapacity, isAirSideOfVessel);

    /// <summary>Share of a room object's heat exchange carried by the air. See ThermalMath.ConvectiveShare.</summary>
    public static float ConvectiveShare(float pressureKpa, float mixtureMolarCp, float mixtureThermalConductivity = 0f) =>
      ThermalMath.ConvectiveShare(pressureKpa, mixtureMolarCp, mixtureThermalConductivity);

    /// <summary>Film-pressure factor of a region's gas. See ThermalMath.FilmGasFactor.</summary>
    public static float FilmGasFactor(float pressureKpa, float mixtureMolarCp, float mixtureThermalConductivity = 0f) =>
      ThermalMath.FilmGasFactor(pressureKpa, mixtureMolarCp, mixtureThermalConductivity);

    /// <summary>Physical seconds per simulated second for watt-based heat flow. See ThermalMath.PhysicalSecondsPerSimSecond.</summary>
    public const float PhysicalSecondsPerSimSecond = ThermalMath.PhysicalSecondsPerSimSecond;

    /// <summary>
    /// Operative temperature of a region: what an occupant feels. See ThermalMath.OperativeTemperatureK.
    /// Reads the region's node temperatures and conductances from the grid directly, so it is always
    /// current; the sentinel answers with its gas (ambient) temperature.
    /// </summary>
    public static float OperativeTemperatureK(AtmosphereGrid grid, int region)
    {
      var p = grid.RegionPhysicsBuffer;
      float gasK = p.TemperatureK[region];
      if (region == grid.SentinelRegionIndex) return gasK;
      float mrt = ThermalMath.MeanRadiantTemperatureK(
          p.EnclosingTemperatureK[region], p.EnclosingThermalCapacity[region], p.EnclosingThermalConductance[region],
          p.InternalMassTemperatureK[region], p.InternalMassThermalCapacity[region], p.InternalMassThermalConductance[region]);
      float k = p.MixtureThermalConductivity.IsCreated ? p.MixtureThermalConductivity[region] : 0f;
      float airSpeed = p.MeanAirSpeedMS.IsCreated ? p.MeanAirSpeedMS[region] : 0f;
      return ThermalMath.OperativeTemperatureK(gasK, grid.RegionGasComposition.PressureKpa[region], p.MixtureMolarCp[region], mrt, k, airSpeed);
    }

    /// <summary>Sky with no planet in view, K. See SkyRadiation.</summary>
    public const float DeepSpaceSkyK = SkyRadiation.DeepSpaceK;

    /// <summary>Orientation-averaged view factor of a planet from altitude h/R. See SkyRadiation.PlanetViewFactor.</summary>
    public static float PlanetViewFactor(float altitudeOverRadius) => SkyRadiation.PlanetViewFactor(altitudeOverRadius);

    /// <summary>Radiative sink temperature for a planet in partial view. See SkyRadiation.EffectiveSkyTemperatureK.</summary>
    public static float EffectiveSkyTemperatureK(float planetViewFactor, float planetInfraredK, float backgroundK = SkyRadiation.DeepSpaceK) =>
      SkyRadiation.EffectiveSkyTemperatureK(planetViewFactor, planetInfraredK, backgroundK);
  }

  /// <summary>
  /// Derives each region's structural heat capacity and surface-film conductance from the per-cell
  /// topology cache.
  ///
  /// A region has two structural nodes. Its shell (EnclosingThermalCapacity) is what bounds it: the
  /// roof and floor over every cell it owns, plus a share of every wall, closed door or blocking
  /// machine beside it. Its internal mass (InternalMassThermalCapacity) is what stands inside: the
  /// buildings in its own cells. Both trade heat with the region's gas through a film proportional to
  /// their exposed area.
  ///
  /// A wall is shared between the regions it bounds in proportion to how many of its four sides each
  /// occupies, so its mass is counted exactly once however the space around it is divided — including
  /// while a room has a cell split off into the dynamic pool. An open doorway (a detached dynamic
  /// region) holds no structure of its own; its door leaf still belongs to the rooms it joins.
  ///
  /// Totals are always rebuilt from cells, never adjusted by deltas. The full rebuild and every
  /// incremental change go through <see cref="RecomputeRegion"/>, so they cannot disagree about which
  /// bucket a cell belongs to — the drift the old add-and-subtract bookkeeping suffered.
  /// </summary>
  public static class RegionStructureAggregator
  {
    /// <summary>Area of one side of a wall cell: 1 m wide, one 2.5 m storey tall.</summary>
    public const float WallFaceAreaM2 = 2.5f;

    /// <summary>Roof or floor area over one cell.</summary>
    public const float SlabAreaPerCellM2 = 1f;

    /// <summary>CellFlags bit set on cells belonging to an outdoor room.</summary>
    private const byte OutdoorsFlag = 32;

    /// <summary>Rebuilds every region that owns cells: all static regions and every live split cell.</summary>
    public static void RecomputeAll(AtmosphereGrid grid)
    {
      for (int r = 0; r < grid.SimRegionCount; r++)
        RecomputeRegion(grid, r);

      for (int slot = 0; slot < grid.DynRegionHighWater; slot++)
      {
        if (grid.DynamicRegions.Parent[slot] >= 0)
          RecomputeRegion(grid, grid.DynamicRegionPoolStart + slot);
      }
    }

    /// <summary>
    /// Rebuilds one region's structural capacities and film conductances from the cells in and around
    /// it. A region that owns no cells — a pipe network or tank interior, whose structure
    /// PipeNetworkMapper sets directly, or an open doorway — is left untouched.
    /// </summary>
    public static void RecomputeRegion(AtmosphereGrid grid, int regIdx)
    {
      if (regIdx < 0 || regIdx >= grid.SentinelRegionIndex) return;

      int minX, maxX, minZ, maxZ;
      if (regIdx >= grid.DynamicRegionPoolStart)
      {
        int slot = regIdx - grid.DynamicRegionPoolStart;
        if (slot >= AtmosphereGrid.MaxDynRegions) return;
        if (grid.DynamicRegions.Parent[slot] < 0 || grid.DynamicRegions.Detached[slot] == 1) return;

        int worldIdx = grid.DynamicRegions.WorldIdx[slot];
        if (worldIdx < 0 || worldIdx >= grid.WorldCellCount) return;

        minX = maxX = worldIdx % grid.MapWidth;
        minZ = maxZ = worldIdx / grid.MapWidth;
      }
      else
      {
        minX = grid.RegionStates.MinX[regIdx];
        maxX = grid.RegionStates.MaxX[regIdx];
        minZ = grid.RegionStates.MinZ[regIdx];
        maxZ = grid.RegionStates.MaxZ[regIdx];
        if (minX > maxX || minZ > maxZ) return;
      }

      // One cell of margin picks up the walls bounding the region.
      minX = Math.Max(0, minX - 1);
      minZ = Math.Max(0, minZ - 1);
      maxX = Math.Min(grid.MapWidth - 1, maxX + 1);
      maxZ = Math.Min(grid.MapHeight - 1, maxZ + 1);

      var topo = grid.TopologyBuffer;
      var worldToRegion = grid.GridLookups.WorldToRegionIndex;

      float shellCapacity = 0f;
      float shellFilm = 0f;
      float internalCapacity = 0f;
      float internalFilm = 0f;
      int ownedCells = 0;

      for (int z = minZ; z <= maxZ; z++)
      {
        for (int x = minX; x <= maxX; x++)
        {
          int w = z * grid.MapWidth + x;
          int cellRegion = worldToRegion[w];

          if (cellRegion == regIdx)
          {
            ownedCells++;
            shellCapacity += topo.CellTopCapacity[w] + topo.CellBottomCapacity[w];
            shellFilm += ThermalMath.IndoorFilmCoefficientWm2K * 2f * SlabAreaPerCellM2;
            internalCapacity += topo.CellThermalCapacity[w];
            internalFilm += topo.CellStructuralConductance[w];
            continue;
          }

          if (!IsBoundingCell(grid, w, cellRegion)) continue;

          float wallCapacity = topo.CellThermalCapacity[w];
          if (wallCapacity <= 0f) continue;

          int sidesHere = 0;
          int sidesInRegions = 0;
          CountSide(grid, x - 1, z, regIdx, ref sidesHere, ref sidesInRegions);
          CountSide(grid, x + 1, z, regIdx, ref sidesHere, ref sidesInRegions);
          CountSide(grid, x, z - 1, regIdx, ref sidesHere, ref sidesInRegions);
          CountSide(grid, x, z + 1, regIdx, ref sidesHere, ref sidesInRegions);
          if (sidesHere == 0) continue;

          shellCapacity += wallCapacity * sidesHere / sidesInRegions;
          shellFilm += ThermalMath.IndoorFilmCoefficientWm2K * WallFaceAreaM2 * sidesHere;
        }
      }

      if (ownedCells == 0) return;

      grid.RegionPhysicsBuffer.EnclosingThermalCapacity[regIdx] = shellCapacity;
      grid.RegionPhysicsBuffer.EnclosingThermalConductance[regIdx] = shellFilm;
      grid.RegionPhysicsBuffer.InternalMassThermalCapacity[regIdx] = internalCapacity;
      grid.RegionPhysicsBuffer.InternalMassThermalConductance[regIdx] = internalFilm;
    }

    /// <summary>
    /// Whether a cell outside the region is structure that can bound it: a wall, closed door or
    /// blocking machine that belongs to no gas region, or the leaf of an open doorway.
    /// </summary>
    private static bool IsBoundingCell(AtmosphereGrid grid, int worldIdx, int cellRegion)
    {
      // Another region's gas cell — or a cell split off from this one — is not structure.
      if (cellRegion >= 0 && cellRegion < grid.SentinelRegionIndex)
        return IsDetached(grid, cellRegion);

      // Open ground in an outdoor room bounds nothing.
      return (grid.TopologyBuffer.CellFlags[worldIdx] & OutdoorsFlag) == 0;
    }

    private static bool IsDetached(AtmosphereGrid grid, int region)
    {
      int slot = region - grid.DynamicRegionPoolStart;
      return slot >= 0 && slot < AtmosphereGrid.MaxDynRegions && grid.DynamicRegions.Detached[slot] == 1;
    }

    /// <summary>Counts one side of a bounding cell toward the regions that can claim a share of it.</summary>
    private static void CountSide(AtmosphereGrid grid, int x, int z, int regIdx, ref int sidesHere, ref int sidesInRegions)
    {
      if (x < 0 || z < 0 || x >= grid.MapWidth || z >= grid.MapHeight) return;

      int r = grid.GridLookups.WorldToRegionIndex[z * grid.MapWidth + x];
      if (r < 0 || r >= grid.SentinelRegionIndex || IsDetached(grid, r)) return;

      sidesInRegions++;
      if (r == regIdx) sidesHere++;
    }
  }
}
