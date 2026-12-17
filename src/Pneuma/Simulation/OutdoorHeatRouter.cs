using System;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Simulation
{
  /// <summary>Where heat released into an outdoor cell ended up. See <see cref="OutdoorHeatRouter"/>.</summary>
  public readonly struct OutdoorHeatRoute
  {
    /// <summary>Region whose shell takes <see cref="ShellJoules"/>, or -1 when nothing does.</summary>
    public readonly int HostRegion;

    /// <summary>Joules that stay in the structure the device is mounted on.</summary>
    public readonly float ShellJoules;

    /// <summary>Joules the outdoor medium carries away: gone into an infinite reservoir.</summary>
    public readonly float CarriedAwayJoules;

    public OutdoorHeatRoute(int hostRegion, float shellJoules, float carriedAwayJoules)
    {
      HostRegion = hostRegion;
      ShellJoules = shellJoules;
      CarriedAwayJoules = carriedAwayJoules;
    }
  }

  /// <summary>
  /// Decides what happens to heat a device releases into an outdoor cell.
  ///
  /// The outdoors is an infinite reservoir pinned to ambient each tick, so heat handed to it is gone.
  /// That is right only where an outdoor medium is there to carry it off: air or a liquid body takes
  /// a heat exchanger's output by convection. In vacuum nothing does. A cooler whose hot side faces
  /// space cannot shed its heat into the void; the heat stays in the exchanger and the hull it is
  /// built into, and leaves only by radiation from real surfaces. Discarding it made any wall cooler
  /// in vacuum free, unlimited heat deletion — cheaper than any radiator.
  ///
  /// The share the outdoor medium carries follows <see cref="ThermalMath.FilmPressureFactor"/>, the
  /// same factor that scales every outdoor surface film: 1 at one atmosphere and above, tapering to 0
  /// in vacuum. A liquid outdoors carries it all. The rest goes to the shell of the nearest simulated
  /// region within <see cref="SearchRadius"/> cells — the room whose wall the device sits in — whose
  /// exterior faces then radiate it at their real emissivity, and whose film returns part of it to the
  /// room. With no structure in reach (a lone device on an open platform) it is discarded, standing in
  /// for the device radiating its own heat.
  /// </summary>
  public static class OutdoorHeatRouter
  {
    /// <summary>
    /// How far (cells) to look for the structure a device is mounted on. 2.9 reaches across an
    /// exchanger cell and a wall cell into the room behind them, diagonals included.
    /// </summary>
    public const float SearchRadius = 2.9f;

    /// <summary>Offsets within <see cref="SearchRadius"/>, nearest first, origin excluded.</summary>
    private static readonly (int dx, int dz)[] Offsets = BuildOffsets();

    private static (int dx, int dz)[] BuildOffsets()
    {
      int r = (int)Math.Ceiling(SearchRadius);
      float r2 = SearchRadius * SearchRadius;
      var list = new System.Collections.Generic.List<(int dx, int dz, int d2)>();
      for (int dz = -r; dz <= r; dz++)
        for (int dx = -r; dx <= r; dx++)
        {
          int d2 = dx * dx + dz * dz;
          if (d2 == 0 || d2 > r2) continue;
          list.Add((dx, dz, d2));
        }
      // Stable on equal distance, so the choice is deterministic: nearest, then row-major.
      list.Sort((a, b) => a.d2 != b.d2 ? a.d2.CompareTo(b.d2) : a.dz != b.dz ? a.dz.CompareTo(b.dz) : a.dx.CompareTo(b.dx));
      var result = new (int, int)[list.Count];
      for (int i = 0; i < list.Count; i++) result[i] = (list[i].dx, list[i].dz);
      return result;
    }

    /// <summary>
    /// Fraction of heat released outdoors that the outdoor medium carries away, in [0, 1].
    /// </summary>
    public static float CarriedAwayFraction(AtmosphereGrid grid)
    {
      if (grid.SentinelSubmerged) return 1f;
      float p = grid.RegionGasComposition.PressureKpa.IsCreated
        ? grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex]
        : grid.AmbientEnvironment?.SentinelGasPressureKpa ?? 0f;
      return Math.Clamp(ThermalMath.FilmPressureFactor(p), 0f, 1f);
    }

    /// <summary>
    /// Splits <paramref name="joules"/> released at outdoor cell <paramref name="worldIdx"/> between
    /// the outdoor medium and the shell of the structure nearby. Signed: a cold side facing vacuum
    /// chills the host shell the same way. Pure — changes nothing.
    /// </summary>
    public static OutdoorHeatRoute Route(AtmosphereGrid grid, int worldIdx, float joules)
    {
      if (joules == 0f) return new OutdoorHeatRoute(-1, 0f, 0f);

      float carried = CarriedAwayFraction(grid);
      float remainder = joules * (1f - carried);
      if (remainder == 0f) return new OutdoorHeatRoute(-1, 0f, joules);

      int host = FindHostRegion(grid, worldIdx);
      if (host < 0) return new OutdoorHeatRoute(-1, 0f, joules);

      return new OutdoorHeatRoute(host, remainder, joules - remainder);
    }

    /// <summary>
    /// Routes the heat as <see cref="Route"/> does and applies the shell share to the host region's
    /// shell, waking it so the change is simulated.
    /// </summary>
    public static OutdoorHeatRoute Apply(AtmosphereGrid grid, int worldIdx, float joules)
    {
      var route = Route(grid, worldIdx, joules);
      if (route.HostRegion < 0) return route;

      var phys = grid.RegionPhysicsBuffer;
      float t = phys.EnclosingTemperatureK[route.HostRegion];
      ThermalMath.ApplyStructureHeat(ref t, phys.EnclosingThermalCapacity[route.HostRegion], route.ShellJoules);
      phys.EnclosingTemperatureK[route.HostRegion] = t;

      if (grid.RegionStates.ActiveTicks.IsCreated && route.HostRegion < grid.RegionStates.ActiveTicks.Length)
        grid.RegionStates.ActiveTicks[route.HostRegion] = Math.Max(grid.RegionStates.ActiveTicks[route.HostRegion], 10);

      return route;
    }

    /// <summary>
    /// The nearest simulated region within <see cref="SearchRadius"/> of <paramref name="worldIdx"/>
    /// that has a shell to hold heat, resolved to its enclosing region (a cell split off into the
    /// dynamic pool reports its room). -1 if none.
    /// </summary>
    public static int FindHostRegion(AtmosphereGrid grid, int worldIdx)
    {
      int width = grid.MapWidth;
      int height = grid.MapHeight;
      if (width <= 0 || height <= 0 || worldIdx < 0 || worldIdx >= width * height) return -1;

      var worldToRegion = grid.GridLookups.WorldToRegionIndex;
      var shellCap = grid.RegionPhysicsBuffer.EnclosingThermalCapacity;
      int x0 = worldIdx % width;
      int z0 = worldIdx / width;

      for (int i = 0; i < Offsets.Length; i++)
      {
        int x = x0 + Offsets[i].dx;
        int z = z0 + Offsets[i].dz;
        if (x < 0 || x >= width || z < 0 || z >= height) continue;

        int reg = ResolveEnclosing(grid, worldToRegion[z * width + x]);
        if (reg < 0 || reg >= grid.SentinelRegionIndex) continue;
        if (reg >= shellCap.Length || !ThermalMath.UsesShellNode(shellCap[reg], false)) continue;
        return reg;
      }

      return -1;
    }

    private static int ResolveEnclosing(AtmosphereGrid grid, int regIdx)
    {
      if (regIdx < grid.DynamicRegionPoolStart || regIdx >= grid.SentinelRegionIndex) return regIdx;
      var parent = grid.DynamicRegions.Parent;
      int slot = regIdx - grid.DynamicRegionPoolStart;
      if (!parent.IsCreated || slot >= parent.Length) return regIdx;
      int p = parent[slot];
      return p >= 0 ? p : regIdx;
    }
  }
}
