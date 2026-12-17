using System;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Kind of surface a weather kind prefers to form over and strengthen above.</summary>
  public enum PlanetarySurfaceAffinity
  {
    None = 0,
    Ocean = 1,
    Dry = 2,
    Ice = 3,
  }

  /// <summary>
  /// Per-cell surface makeup of a planet on the <see cref="PlanetaryAtmosphereGrid"/> lattice: the
  /// fraction of each cell that is open water, dry ground (desert, dust), ice, and normalized terrain
  /// elevation (0 = sea level, 1 = alpine peaks) for orographic lift and rain-shadow breakup. Built by
  /// the host from its world map; cells with no data are 0 everywhere (neutral).
  /// </summary>
  public sealed class PlanetarySurfaceMask
  {
    public readonly float[] Ocean = new float[PlanetaryAtmosphereGrid.CellCount];
    public readonly float[] Dry = new float[PlanetaryAtmosphereGrid.CellCount];
    public readonly float[] Ice = new float[PlanetaryAtmosphereGrid.CellCount];
    public readonly float[] Elevation = new float[PlanetaryAtmosphereGrid.CellCount];

    private readonly int[] sampleCount = new int[PlanetaryAtmosphereGrid.CellCount];

    /// <summary>Grid cell containing a sphere coordinate.</summary>
    public static int CellAt(float latRad, float lonRad)
    {
      int iLat = Math.Clamp((int)MathF.Floor((latRad + PlanetaryWeatherSystem.HalfPi) / MathF.PI * PlanetaryAtmosphereGrid.LatCount), 0, PlanetaryAtmosphereGrid.LatCount - 1);
      float wrapped = PlanetaryWeatherSystem.WrapLongitude(lonRad);
      int iLon = ((int)MathF.Floor((wrapped + MathF.PI) / PlanetaryWeatherSystem.TwoPi * PlanetaryAtmosphereGrid.LonCount) % PlanetaryAtmosphereGrid.LonCount
                  + PlanetaryAtmosphereGrid.LonCount) % PlanetaryAtmosphereGrid.LonCount;
      return PlanetaryAtmosphereGrid.CellIndex(iLat, iLon);
    }

    /// <summary>Adds one surface sample (e.g. one world tile); cells average their samples.</summary>
    public void AddSample(float latRad, float lonRad, float ocean, float dry, float ice, float elevation = 0f)
    {
      int c = CellAt(latRad, lonRad);
      int n = ++sampleCount[c];
      Ocean[c] += (Math.Clamp(ocean, 0f, 1f) - Ocean[c]) / n;
      Dry[c] += (Math.Clamp(dry, 0f, 1f) - Dry[c]) / n;
      Ice[c] += (Math.Clamp(ice, 0f, 1f) - Ice[c]) / n;
      Elevation[c] += (Math.Clamp(elevation, 0f, 1f) - Elevation[c]) / n;
    }

    /// <summary>Sets a cell directly (tests, hand-made planets).</summary>
    public void SetCell(int cell, float ocean, float dry, float ice, float elevation = 0f)
    {
      Ocean[cell] = Math.Clamp(ocean, 0f, 1f);
      Dry[cell] = Math.Clamp(dry, 0f, 1f);
      Ice[cell] = Math.Clamp(ice, 0f, 1f);
      Elevation[cell] = Math.Clamp(elevation, 0f, 1f);
      sampleCount[cell] = Math.Max(1, sampleCount[cell]);
    }

    /// <summary>Central-difference elevation gradient (dElev/dLon, dElev/dLat) in normalized elevation per radian.</summary>
    public (float dLon, float dLat) ElevationGradientAt(int iLat, int iLon)
    {
      int latN = Math.Min(PlanetaryAtmosphereGrid.LatCount - 1, iLat + 1);
      int latS = Math.Max(0, iLat - 1);
      int lonE = (iLon + 1) % PlanetaryAtmosphereGrid.LonCount;
      int lonW = (iLon - 1 + PlanetaryAtmosphereGrid.LonCount) % PlanetaryAtmosphereGrid.LonCount;

      float dLonStep = PlanetaryWeatherSystem.TwoPi / PlanetaryAtmosphereGrid.LonCount;
      float dLatStep = MathF.PI / PlanetaryAtmosphereGrid.LatCount;

      float eE = Elevation[PlanetaryAtmosphereGrid.CellIndex(iLat, lonE)];
      float eW = Elevation[PlanetaryAtmosphereGrid.CellIndex(iLat, lonW)];
      float eN = Elevation[PlanetaryAtmosphereGrid.CellIndex(latN, iLon)];
      float eS = Elevation[PlanetaryAtmosphereGrid.CellIndex(latS, iLon)];

      float dLon = (eE - eW) / (2f * dLonStep);
      float dLat = latN != latS ? (eN - eS) / ((latN - latS) * dLatStep) : 0f;
      return (dLon, dLat);
    }

    /// <summary>Fraction (0..1) of the given surface kind at a sphere coordinate.</summary>
    public float FractionAt(PlanetarySurfaceAffinity kind, float latRad, float lonRad)
    {
      int c = CellAt(latRad, lonRad);
      return kind switch
      {
        PlanetarySurfaceAffinity.Ocean => Ocean[c],
        PlanetarySurfaceAffinity.Dry => Dry[c],
        PlanetarySurfaceAffinity.Ice => Ice[c],
        _ => 0f,
      };
    }
  }

  /// <summary>
  /// Sun geometry for a planet, using RimWorld's conventions so the simulation's sun matches the one
  /// players see: local noon at day fraction 0.5 (sub-solar longitude = (0.5 - dayFrac) * 360°), and a
  /// seasonal declination of -tilt * cos(2π · dayOfYear / yearDays), so the north has summer mid-year.
  /// </summary>
  public static class PlanetarySun
  {
    /// <summary>Sub-solar point (radians) at <paramref name="clockSeconds"/> of simulation time.</summary>
    public static (float latRad, float lonRad) SubSolarPoint(double clockSeconds, float axialTiltRad, double yearDays)
    {
      double day = clockSeconds / PlanetaryParams.SecondsPerDay;
      double dayFrac = day - Math.Floor(day);
      float lon = PlanetaryWeatherSystem.WrapLongitude((float)((0.5 - dayFrac) * PlanetaryWeatherSystem.TwoPi));
      double dayOfYear = yearDays > 0 ? day % yearDays : 0;
      float decl = yearDays > 0 ? -axialTiltRad * (float)Math.Cos(dayOfYear / yearDays * 2.0 * Math.PI) : 0f;
      return (decl, lon);
    }

    /// <summary>Instantaneous insolation (cosine of the sun's zenith angle, 0 at night) at a point.</summary>
    public static float Insolation(float latRad, float lonRad, float subLatRad, float subLonRad)
    {
      float cosZ = MathF.Sin(latRad) * MathF.Sin(subLatRad)
                 + MathF.Cos(latRad) * MathF.Cos(subLatRad) * MathF.Cos(lonRad - subLonRad);
      return MathF.Max(0f, cosZ);
    }

    /// <summary>
    /// Daily-mean insolation at a latitude for a solar declination, normalized so the equator at
    /// equinox is 1 (polar night 0, polar midsummer ≈ 1.37 at Earth's tilt).
    /// </summary>
    public static float DailyMeanInsolation(float latRad, float declRad)
    {
      double x = -Math.Tan(latRad) * Math.Tan(declRad);
      double h0 = x >= 1 ? 0 : x <= -1 ? Math.PI : Math.Acos(x);
      double q = h0 * Math.Sin(latRad) * Math.Sin(declRad) + Math.Cos(latRad) * Math.Cos(declRad) * Math.Sin(h0);
      return (float)Math.Max(0, q);
    }
  }
}
