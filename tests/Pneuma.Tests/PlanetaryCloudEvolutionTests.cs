using System;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

/// <summary>
/// The planetary cloud field must look like weather: clear gaps between cloud masses, patterns that
/// change from day to day, and cloud that travels with the wind instead of sitting on its forcing.
/// </summary>
[TestFixture]
public sealed class PlanetaryCloudEvolutionTests
{
    private const double RefMol = 1.3e8;
    private const double Day = PlanetaryParams.SecondsPerDay;
    private const double StepSeconds = 50.0;
    private const ulong Seed = 0xC10D_5EED_2026UL;

    private static ExternalEnvironment Env(string name, float tempK, float kpa, params (string f, float p)[] gases) => new()
    {
        Name = name,
        TemperatureK = tempK,
        TotalPressureKpa = kpa,
        GasProportions = gases.Select(g => new ExternalEnvironment.GasProportion(g.f) { Proportion = g.p }).ToList(),
    };

    private static ExternalEnvironment Earth() => Env("Earth", 290f, 101.325f,
        ("N2", 0.77f), ("O2", 0.21f), ("H2O", 0.01f), ("Ar", 0.0096f), ("CO2", 0.0004f));

    private static ExternalEnvironment Ketha() => Env("Ketha", 285.15f, 140f,
        ("N2", 0.50f), ("CO2", 0.20f), ("H2S", 0.12f), ("CH4", 0.10f), ("H3N", 0.04f), ("Ar", 0.04f));

    private static (PlanetaryWeatherSimulation sim, PlanetaryAtmosphere planet) Start(ExternalEnvironment env)
    {
        var planet = new PlanetaryAtmosphere(env, RefMol);
        var sim = new PlanetaryWeatherSimulation(Seed);
        sim.SeedInitialSystems(planet);
        return (sim, planet);
    }

    private static void Advance(PlanetaryWeatherSimulation sim, PlanetaryAtmosphere planet, double days)
    {
        int steps = (int)Math.Round(days * Day / StepSeconds);
        for (int i = 0; i < steps; i++) sim.Step(planet, StepSeconds);
    }

    private static float[] Clouds(PlanetaryWeatherSimulation sim) => sim.Grid.CloudDensity.ToArray();

    /// <summary>Rows between ±60° latitude, where the weather of interest lives.</summary>
    private static bool InBand(int iLat)
    {
        float lat = PlanetaryAtmosphereGrid.CellLatRad(iLat);
        return MathF.Abs(lat) < 60f * MathF.PI / 180f;
    }

    private static (double mean, double std) MeanStd(float[] f)
    {
        double sum = 0, sq = 0;
        int n = 0;
        for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
        {
            if (!InBand(iLat)) continue;
            for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
            {
                double v = f[PlanetaryAtmosphereGrid.CellIndex(iLat, iLon)];
                sum += v; sq += v * v; n++;
            }
        }
        double mean = sum / n;
        return (mean, Math.Sqrt(Math.Max(0, sq / n - mean * mean)));
    }

    private static double Correlation(float[] a, float[] b, int iLatMin, int iLatMax, int lonShift = 0)
    {
        double sa = 0, sb = 0, saa = 0, sbb = 0, sab = 0;
        int n = 0;
        const int lonCount = PlanetaryAtmosphereGrid.LonCount;
        for (int iLat = iLatMin; iLat <= iLatMax; iLat++)
        {
            for (int iLon = 0; iLon < lonCount; iLon++)
            {
                double x = a[PlanetaryAtmosphereGrid.CellIndex(iLat, iLon)];
                double y = b[PlanetaryAtmosphereGrid.CellIndex(iLat, ((iLon + lonShift) % lonCount + lonCount) % lonCount)];
                sa += x; sb += y; saa += x * x; sbb += y * y; sab += x * y; n++;
            }
        }
        double cov = sab / n - (sa / n) * (sb / n);
        double va = saa / n - (sa / n) * (sa / n);
        double vb = sbb / n - (sb / n) * (sb / n);
        return va <= 1e-12 || vb <= 1e-12 ? 1.0 : cov / Math.Sqrt(va * vb);
    }

    private static double BandCorrelation(float[] a, float[] b)
    {
        int lo = Enumerable.Range(0, PlanetaryAtmosphereGrid.LatCount).First(InBand);
        int hi = Enumerable.Range(0, PlanetaryAtmosphereGrid.LatCount).Last(InBand);
        return Correlation(a, b, lo, hi);
    }

    /// <summary>Northern mid-latitude rows (35°..55°), the westerly storm track.</summary>
    private static (int lo, int hi) MidLatRows()
    {
        var rows = Enumerable.Range(0, PlanetaryAtmosphereGrid.LatCount)
            .Where(i => PlanetaryAtmosphereGrid.CellLatRad(i) is var lat && lat > 35f * MathF.PI / 180f && lat < 55f * MathF.PI / 180f)
            .ToArray();
        return (rows.First(), rows.Last());
    }

    /// <summary>Eastward shift (cells) that best matches the earlier field onto the later one.</summary>
    private static int BestZonalShift(float[] earlier, float[] later, int maxShift)
    {
        var (lo, hi) = MidLatRows();
        int best = 0;
        double bestCorr = double.NegativeInfinity;
        for (int s = -maxShift; s <= maxShift; s++)
        {
            double c = Correlation(earlier, later, lo, hi, s);
            if (c > bestCorr) { bestCorr = c; best = s; }
        }
        return best;
    }

    private static object[] Planets => new object[] { new object[] { "Ketha" }, new object[] { "Earth" } };
    private static ExternalEnvironment ByName(string name) => name == "Ketha" ? Ketha() : Earth();

    private static PlanetarySurfaceMask BuildEarthLikeSurface()
    {
        var mask = new PlanetarySurfaceMask();
        for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
        {
            float absLat = MathF.Abs(PlanetaryAtmosphereGrid.CellLatRad(iLat)) * 180f / MathF.PI;
            for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
            {
                int ci = PlanetaryAtmosphereGrid.CellIndex(iLat, iLon);
                float lon = PlanetaryAtmosphereGrid.CellLonRad(iLon);
                if (absLat >= 66f)
                {
                    mask.SetCell(ci, ocean: 0.15f, dry: 0f, ice: 0.85f);
                }
                else
                {
                    // Rough continents covering ~35% of the globe with subtropical dry belts.
                    bool continent = MathF.Sin(lon * 2f + 0.4f) + 0.4f * MathF.Cos(latRad(iLat) * 3f - lon) > 0.55f;
                    if (!continent)
                        mask.SetCell(ci, ocean: 1f, dry: 0f, ice: 0f);
                    else if (absLat >= 18f && absLat <= 34f)
                        mask.SetCell(ci, ocean: 0f, dry: 0.75f, ice: 0f);
                    else
                        mask.SetCell(ci, ocean: 0f, dry: 0.10f, ice: 0f);
                }
            }
        }
        return mask;
        static float latRad(int i) => PlanetaryAtmosphereGrid.CellLatRad(i);
    }

    [Test]
    public void EarthWithSurfaceMask_SustainsRealisticCloudCover()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(Seed) { Surface = BuildEarthLikeSurface() };
        sim.SeedInitialSystems(planet);
        Advance(sim, planet, 10.0);
        var (mean, std) = MeanStd(Clouds(sim));
        TestContext.Out.WriteLine($"Earth (surface mask, day 10): cloud mean {mean:F3} std {std:F3}");
        Assert.Multiple(() =>
        {
            Assert.That(std, Is.GreaterThan(0.15), "cloud field must retain clear gaps and dense bands");
            Assert.That(mean, Is.InRange(0.40, 0.70), "Earth-like world with continents/deserts/ice should sustain Earth-like cloud cover");
        });
    }

    [TestCaseSource(nameof(Planets))]
    public void CloudField_HasClearAndCloudyRegions(string name)
    {
        var (sim, planet) = Start(ByName(name));
        Advance(sim, planet, 3.0);
        var (mean, std) = MeanStd(Clouds(sim));
        TestContext.Out.WriteLine($"{name}: cloud mean {mean:F3} std {std:F3}");
        Assert.Multiple(() =>
        {
            Assert.That(std, Is.GreaterThan(0.15), $"{name}: cloud field should not be a uniform sheet");
            Assert.That(mean, Is.InRange(0.25, 0.75), $"{name}: mean cloud cover");
        });
    }

    [TestCaseSource(nameof(Planets))]
    public void CloudPattern_ChangesFromDayToDay(string name)
    {
        var (sim, planet) = Start(ByName(name));
        Advance(sim, planet, 3.0);
        var day3 = Clouds(sim);
        Advance(sim, planet, 3.0);
        var day6 = Clouds(sim);
        double corr = BandCorrelation(day3, day6);
        TestContext.Out.WriteLine($"{name}: day3/day6 correlation {corr:F3}");
        Assert.That(corr, Is.LessThan(0.6), $"{name}: the cloud pattern three days on should be new weather");
    }

    [TestCaseSource(nameof(Planets))]
    public void MidLatitudeCloud_TravelsEastWithTheWesterlies(string name)
    {
        var (sim, planet) = Start(ByName(name));
        Advance(sim, planet, 3.0);
        var before = Clouds(sim);
        const double hours = 1.0; // one full day: the sun is back where it was, so the diurnal cycle cannot fake or mask travel
        Advance(sim, planet, hours);
        var after = Clouds(sim);

        // Expected shift from the background westerlies at 45°.
        float lat45 = 45f * MathF.PI / 180f;
        double radPerDay = PlanetaryWeatherSystem.ZonalCirculationRadPerSec(lat45, sim.CurrentIndices.DynamicEnergy) * Day;
        double expectedCells = radPerDay * hours / (2 * Math.PI / PlanetaryAtmosphereGrid.LonCount);
        int shift = BestZonalShift(before, after, 24);
        TestContext.Out.WriteLine($"{name}: best shift {shift} cells, expected ~{expectedCells:F1}");
        Assert.That(shift, Is.InRange((int)Math.Floor(expectedCells * 0.5), (int)Math.Ceiling(expectedCells * 1.6)),
            $"{name}: cloud should move with the wind");
    }

    [Test]
    public void FlowMap_StartsAtIdentity_AndStaysUnitLength()
    {
        var (sim, planet) = Start(Ketha());
        AssertIdentity(sim.CloudFlow.OriginA.ToArray(), 1e-5f);
        Advance(sim, planet, 0.2);
        var a = sim.CloudFlow.OriginA.ToArray();
        var b = sim.CloudFlow.OriginB.ToArray();
        for (int ci = 0; ci < PlanetaryAtmosphereGrid.CellCount; ci++)
        {
            Assert.That(Len(a, ci), Is.EqualTo(1f).Within(1e-4f));
            Assert.That(Len(b, ci), Is.EqualTo(1f).Within(1e-4f));
        }
        Assert.That(sim.CloudFlow.PhaseA, Is.EqualTo(0.2 / PlanetaryCloudFlowMap.PeriodDays).Within(0.01));
        Assert.That(sim.CloudFlow.PhaseB, Is.EqualTo(0.5 + 0.2 / PlanetaryCloudFlowMap.PeriodDays).Within(0.01));
    }

    [Test]
    public void FlowMap_OriginTrailsUpwindByWindTimesAge()
    {
        var (sim, planet) = Start(Ketha());
        Advance(sim, planet, 0.15);
        var a = sim.CloudFlow.OriginA.ToArray();
        double ageSeconds = sim.CloudFlow.PhaseA * PlanetaryCloudFlowMap.PeriodDays * Day;
        var (lo, hi) = MidLatRows();
        double measured = 0, expected = 0;
        int n = 0;
        for (int iLat = lo; iLat <= hi; iLat++)
        {
            for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
            {
                int ci = PlanetaryAtmosphereGrid.CellIndex(iLat, iLon);
                float originLon = MathF.Atan2(a[ci * 3], -a[ci * 3 + 2]);
                measured += PlanetaryWeatherSystem.WrapLongitude(PlanetaryAtmosphereGrid.CellLonRad(iLon) - originLon);
                expected += sim.Grid.WindLon[ci] * ageSeconds;
                n++;
            }
        }
        measured /= n;
        expected /= n;
        TestContext.Out.WriteLine($"mid-latitude origin offset {measured:F4} rad, wind x age {expected:F4} rad");
        Assert.That(measured, Is.GreaterThan(0.0), "westerlies: air came from the west");
        Assert.That(measured, Is.EqualTo(expected).Within(Math.Abs(expected) * 0.3));
    }

    [Test]
    public void FlowMap_ResetsToIdentityEachPeriod()
    {
        var (sim, planet) = Start(Ketha());
        // Step to just after map A's first reset.
        int steps = (int)Math.Ceiling(PlanetaryCloudFlowMap.PeriodDays * Day / StepSeconds);
        for (int i = 0; i < steps; i++) sim.Step(planet, StepSeconds);
        Assert.That(sim.CloudFlow.PhaseA, Is.LessThan(StepSeconds / (PlanetaryCloudFlowMap.PeriodDays * Day) + 1e-6));
        AssertIdentity(sim.CloudFlow.OriginA.ToArray(), 1e-5f);
        Assert.That(PlanetaryCloudFlowMap.WeightA(sim.CloudFlow.PhaseA), Is.LessThan(0.01f), "a freshly reset map is invisible");
    }

    private static float Len(float[] m, int ci) =>
        MathF.Sqrt(m[ci * 3] * m[ci * 3] + m[ci * 3 + 1] * m[ci * 3 + 1] + m[ci * 3 + 2] * m[ci * 3 + 2]);

    private static void AssertIdentity(float[] m, float tol)
    {
        for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
        {
            float lat = PlanetaryAtmosphereGrid.CellLatRad(iLat);
            for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
            {
                float lon = PlanetaryAtmosphereGrid.CellLonRad(iLon);
                int ci = PlanetaryAtmosphereGrid.CellIndex(iLat, iLon);
                Assert.That(m[ci * 3], Is.EqualTo(MathF.Cos(lat) * MathF.Sin(lon)).Within(tol));
                Assert.That(m[ci * 3 + 1], Is.EqualTo(MathF.Sin(lat)).Within(tol));
                Assert.That(m[ci * 3 + 2], Is.EqualTo(-MathF.Cos(lat) * MathF.Cos(lon)).Within(tol));
            }
        }
    }
}
