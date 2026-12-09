using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

/// <summary>Surface (ocean/dry/ice) and sunlight effects on planetary weather.</summary>
[TestFixture]
public sealed class PlanetaryGeographyTests
{
    private const double RefMol = 1.3e8;
    private const double Day = PlanetaryParams.SecondsPerDay;

    private static ExternalEnvironment Earth() => new()
    {
        Name = "Earth",
        TemperatureK = 290f,
        TotalPressureKpa = 101.325f,
        GasProportions = new List<ExternalEnvironment.GasProportion>
        {
            new("N2") { Proportion = 0.77f },
            new("O2") { Proportion = 0.21f },
            new("H2O") { Proportion = 0.01f },
            new("Ar") { Proportion = 0.0096f },
            new("CO2") { Proportion = 0.0004f },
        },
    };

    /// <summary>Western hemisphere ocean, eastern hemisphere dry land.</summary>
    private static PlanetarySurfaceMask HalfOcean()
    {
        var mask = new PlanetarySurfaceMask();
        for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
            for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
            {
                bool ocean = PlanetaryAtmosphereGrid.CellLonRad(iLon) < 0f;
                mask.SetCell(PlanetaryAtmosphereGrid.CellIndex(iLat, iLon), ocean ? 1f : 0f, ocean ? 0f : 1f, 0f);
            }
        return mask;
    }

    [Test]
    public void Sun_FollowsRimWorldTimeOfDayAndSeasons()
    {
        const float tilt = 0.41f;
        var midnightAtZero = PlanetarySun.SubSolarPoint(0, tilt, 60);
        var noonAtZero = PlanetarySun.SubSolarPoint(0.5 * Day, tilt, 60);
        var northSummer = PlanetarySun.SubSolarPoint(30 * Day, tilt, 60);

        Assert.Multiple(() =>
        {
            Assert.That(MathF.Abs(midnightAtZero.lonRad), Is.EqualTo(MathF.PI).Within(1e-4f), "Day start: the sun is over the far side.");
            Assert.That(noonAtZero.lonRad, Is.EqualTo(0f).Within(1e-4f), "Mid-day: the sun is over longitude 0.");
            Assert.That(midnightAtZero.latRad, Is.EqualTo(-tilt).Within(1e-4f), "Day 0 of the year is northern winter.");
            Assert.That(northSummer.latRad, Is.EqualTo(tilt).Within(1e-4f), "Day 30 is northern summer.");
            Assert.That(PlanetarySun.DailyMeanInsolation(0f, 0f), Is.EqualTo(1f).Within(1e-5f));
            Assert.That(PlanetarySun.DailyMeanInsolation(1.4f, -tilt), Is.EqualTo(0f), "Polar night.");
        });
    }

    [Test]
    public void WaterCyclones_FormMostlyOverOcean()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        int overOcean = 0, total = 0;
        for (ulong seed = 1; seed <= 60; seed++)
        {
            var sim = new PlanetaryWeatherSimulation(seed) { Surface = HalfOcean() };
            sim.SeedInitialSystems(planet);
            foreach (var s in sim.Systems.Where(s => s.Kind == PlanetaryWeatherKind.WaterCyclone))
            {
                total++;
                if (s.LongitudeRad < 0f) overOcean++;
            }
        }

        Assert.That(total, Is.GreaterThan(50));
        Assert.That((double)overOcean / total, Is.GreaterThan(0.65), "Cyclones should favour the ocean hemisphere.");
    }

    [Test]
    public void WaterCyclone_IsStrongerOverOceanThanLand()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        float Run(float lonRad)
        {
            var sim = new PlanetaryWeatherSimulation(7) { Surface = HalfOcean() };
            sim.RefreshChemistry(planet);
            var sys = sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.2f, lonRad, intensity: 0.5f, lifetimeDays: 6f);
            sys.PeakIntensity = 0.9f;
            for (int i = 0; i < 8; i++) sim.Step(planet, Day / 8);
            return sim.Systems.First(s => s.Id == sys.Id).Intensity;
        }

        float ocean = Run(-1.6f), land = Run(1.6f);
        Assert.That(ocean, Is.GreaterThan(land * 1.2f), $"ocean {ocean:F3} vs land {land:F3}");
    }

    [Test]
    public void FrostFronts_FavourTheWinterHemisphere()
    {
        var env = Earth();
        env.TemperatureK = 270f; // cold enough for plenty of frost
        var planet = new PlanetaryAtmosphere(env, RefMol);
        int north = 0, south = 0;
        for (ulong seed = 1; seed <= 60; seed++)
        {
            var sim = new PlanetaryWeatherSimulation(seed);
            sim.SetSolarClock(0); // day 0: northern winter
            sim.SeedInitialSystems(planet);
            foreach (var s in sim.Systems.Where(s => s.Kind == PlanetaryWeatherKind.CryoFrostFront))
            {
                if (s.LatitudeRad > 0f) north++; else south++;
            }
        }

        Assert.That(north + south, Is.GreaterThan(40));
        Assert.That(north, Is.GreaterThan(south * 1.5), $"north {north} vs south {south}");
    }

    [Test]
    public void TholinSmog_FadesOnTheNightSide()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(11);
        sim.RefreshChemistry(planet);
        sim.SpawnSystemAt(PlanetaryWeatherKind.TholinSmog, 0f, 0f, intensity: 0.9f, radiusRad: 0.5f);

        sim.SetSolarClock(0.5 * Day); // noon at lon 0
        var day = sim.SampleAt(0f, 0f);
        sim.SetSolarClock(0); // midnight at lon 0
        var night = sim.SampleAt(0f, 0f);

        Assert.Multiple(() =>
        {
            Assert.That(day.DominantKind, Is.EqualTo(PlanetaryWeatherKind.TholinSmog));
            Assert.That(night.SystemInfluence, Is.LessThan(day.SystemInfluence * 0.3f), "Smog haze should mostly fade at night.");
            Assert.That(night.CloudCover, Is.LessThan(day.CloudCover));
        });
    }
}
