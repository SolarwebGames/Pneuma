using System;
using System.Threading.Tasks;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>
  /// Dual-phase reference map that carries cloud texture with the simulated wind. Each map holds, per
  /// grid cell, the unit-sphere point the cell's air started from at the map's last reset; a renderer
  /// evaluates its cloud noise at that point instead of the cell's own position, so fine cloud detail
  /// travels, shears and swirls with the same wind that moves the cloud field. A map distorts as it
  /// ages, so map A is reset to identity every <see cref="PeriodDays"/> and map B runs half a period
  /// behind; blending them with <see cref="WeightA"/> (zero for each map at its own reset) hides the resets.
  ///
  /// Vectors use the RimWorld world convention: (cos lat · sin lon, sin lat, −cos lat · cos lon).
  /// Not saved: it is purely visual and restarts from identity on load.
  /// </summary>
  public sealed class PlanetaryCloudFlowMap
  {
    /// <summary>Reset period of each map (simulation days).</summary>
    public const double PeriodDays = 0.5;

    private const int CellCount = PlanetaryAtmosphereGrid.CellCount;
    private const int LatCount = PlanetaryAtmosphereGrid.LatCount;
    private const int LonCount = PlanetaryAtmosphereGrid.LonCount;

    private static readonly double PeriodSeconds = PeriodDays * PlanetaryParams.SecondsPerDay;

    private float[] mapA = new float[CellCount * 3];
    private float[] mapB = new float[CellCount * 3];
    private float[] scratch = new float[CellCount * 3];
    private double ageA;
    private double ageB;

    public PlanetaryCloudFlowMap() => Reset();

    /// <summary>Origin vectors of map A (xyz per cell, cell-major).</summary>
    public ReadOnlySpan<float> OriginA => mapA;
    /// <summary>Origin vectors of map B (xyz per cell, cell-major).</summary>
    public ReadOnlySpan<float> OriginB => mapB;

    /// <summary>Age of map A as a fraction of its period (0 right after a reset).</summary>
    public float PhaseA => (float)(ageA / PeriodSeconds);
    /// <summary>Age of map B as a fraction of its period.</summary>
    public float PhaseB => (float)(ageB / PeriodSeconds);

    /// <summary>Blend weight of map A (B gets 1 − this): a triangle wave that is 0 when A resets and 1 when B does.</summary>
    public static float WeightA(float phaseA) => 1f - MathF.Abs(2f * (phaseA - MathF.Floor(phaseA)) - 1f);

    /// <summary>Restarts both maps from identity, B half a period ahead.</summary>
    public void Reset()
    {
      ResetMap(mapA);
      ResetMap(mapB);
      ageA = 0;
      ageB = 0.5 * PeriodSeconds;
    }

    /// <summary>
    /// Carries both maps along the departure points of the grid's last step and ages them, resetting
    /// a map once it has lived a full period. Does nothing if the grid has not stepped.
    /// </summary>
    public void Advance(PlanetaryAtmosphereGrid grid)
    {
      double dt = grid.LastStepSeconds;
      if (dt <= 0) return;
      Advect(ref mapA, grid);
      Advect(ref mapB, grid);

      ageA += dt;
      if (ageA >= PeriodSeconds) { ResetMap(mapA); ageA %= PeriodSeconds; }
      ageB += dt;
      if (ageB >= PeriodSeconds) { ResetMap(mapB); ageB %= PeriodSeconds; }
    }

    private void Advect(ref float[] map, PlanetaryAtmosphereGrid grid)
    {
      var src = map;
      var dst = scratch;
      // Rows write disjoint cells of dst and only read src, so they run in parallel with bit-identical results.
      Parallel.For(0, LatCount, PlanetaryAtmosphereGrid.RowParallelOptions, iLat =>
      {
        var depLat = grid.DepartureLat;
        var depLon = grid.DepartureLon;
        for (int ci = iLat * LonCount, end = ci + LonCount; ci < end; ci++)
        {
          Sample(src, depLat[ci], depLon[ci], out float x, out float y, out float z);
          float len = MathF.Sqrt(x * x + y * y + z * z);
          float inv = len > 1e-6f ? 1f / len : 0f;
          dst[ci * 3] = x * inv;
          dst[ci * 3 + 1] = y * inv;
          dst[ci * 3 + 2] = z * inv;
        }
      });
      scratch = src;
      map = dst;
    }

    /// <summary>Bilinear sample of a vector map at a sphere point (same lattice as the grid).</summary>
    private static void Sample(float[] map, float latRad, float lonRad, out float x, out float y, out float z)
    {
      float fLat = ((Math.Clamp(latRad, -PlanetaryWeatherSystem.HalfPi, PlanetaryWeatherSystem.HalfPi) + PlanetaryWeatherSystem.HalfPi) / MathF.PI) * LatCount - 0.5f;
      float fLon = ((PlanetaryWeatherSystem.WrapLongitude(lonRad) + MathF.PI) / PlanetaryWeatherSystem.TwoPi) * LonCount - 0.5f;
      int lat0 = Math.Clamp((int)MathF.Floor(fLat), 0, LatCount - 1);
      int lat1 = Math.Min(LatCount - 1, lat0 + 1);
      float tLat = Math.Clamp(fLat - lat0, 0f, 1f);
      int lon0 = ((int)MathF.Floor(fLon) % LonCount + LonCount) % LonCount;
      int lon1 = (lon0 + 1) % LonCount;
      float tLon = fLon - MathF.Floor(fLon);

      int i00 = (lat0 * LonCount + lon0) * 3, i10 = (lat0 * LonCount + lon1) * 3;
      int i01 = (lat1 * LonCount + lon0) * 3, i11 = (lat1 * LonCount + lon1) * 3;
      float w00 = (1f - tLat) * (1f - tLon), w10 = (1f - tLat) * tLon, w01 = tLat * (1f - tLon), w11 = tLat * tLon;
      x = w00 * map[i00] + w10 * map[i10] + w01 * map[i01] + w11 * map[i11];
      y = w00 * map[i00 + 1] + w10 * map[i10 + 1] + w01 * map[i01 + 1] + w11 * map[i11 + 1];
      z = w00 * map[i00 + 2] + w10 * map[i10 + 2] + w01 * map[i01 + 2] + w11 * map[i11 + 2];
    }

    private static void ResetMap(float[] map)
    {
      for (int iLat = 0; iLat < LatCount; iLat++)
      {
        float lat = PlanetaryAtmosphereGrid.CellLatRad(iLat);
        float sinLat = MathF.Sin(lat), cosLat = MathF.Cos(lat);
        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = PlanetaryAtmosphereGrid.CellLonRad(iLon);
          int i = (iLat * LonCount + iLon) * 3;
          map[i] = cosLat * MathF.Sin(lon);
          map[i + 1] = sinLat;
          map[i + 2] = -cosLat * MathF.Cos(lon);
        }
      }
    }
  }
}
