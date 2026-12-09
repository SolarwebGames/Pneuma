using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

/// <summary>Weather systems forming from grid state, and systems merging when they meet.</summary>
[TestFixture]
public sealed class PlanetarySystemInteractionTests
{
    private const double RefMol = 1.3e8;
    private const double Day = PlanetaryParams.SecondsPerDay;

    private static PlanetaryAtmosphere Earth() => new(new ExternalEnvironment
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
    }, RefMol);

    [Test]
    public void Cyclones_FormAlongStrongTemperatureContrasts()
    {
        var planet = Earth();
        // A warm block over longitudes [0, π/2): sharp contrasts along its two edges.
        static bool NearEdge(float lon) => MathF.Abs(lon) < 0.35f || MathF.Abs(lon - MathF.PI / 2f) < 0.35f;

        int nearEdge = 0, total = 0;
        for (ulong seed = 1; seed <= 80; seed++)
        {
            var sim = new PlanetaryWeatherSimulation(seed);
            sim.RefreshChemistry(planet);
            for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
                for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
                {
                    float lon = PlanetaryAtmosphereGrid.CellLonRad(iLon);
                    if (lon >= 0f && lon < MathF.PI / 2f)
                        sim.Grid.InjectPlume(PlanetaryAtmosphereGrid.CellLatRad(iLat), lon, "H2O", 0f, tempDeltaC: 12f);
                }

            for (int k = 0; k < 4; k++)
            {
                var sys = sim.SpawnNaturalSystem(planet);
                if (sys is not { Kind: PlanetaryWeatherKind.WaterCyclone }) continue;
                total++;
                if (NearEdge(sys.LongitudeRad)) nearEdge++;
            }
        }

        // Edge bands cover 1.4 / 2π ≈ 22% of longitudes; unweighted spawning would land there that often.
        Assert.That(total, Is.GreaterThan(80));
        Assert.That((double)nearEdge / total, Is.GreaterThan(0.35), $"{nearEdge}/{total} cyclones near the contrast edges");
    }

    [Test]
    public void SameKindSystems_MergeIntoOneStrongerSystem()
    {
        var planet = Earth();
        var sim = new PlanetaryWeatherSimulation(3);
        var a = sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.3f, 0.0f, intensity: 0.6f, radiusRad: 0.3f, frontType: PlanetaryFrontType.ColdFront);
        var b = sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.3f, 0.1f, intensity: 0.4f, radiusRad: 0.3f, frontType: PlanetaryFrontType.ColdFront);

        sim.Step(planet, 1.0);

        var cyclones = sim.Systems.Where(s => s.Kind == PlanetaryWeatherKind.WaterCyclone && (s.Id == a.Id || s.Id == b.Id)).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(cyclones, Has.Count.EqualTo(1), "Overlapping same-front systems should merge.");
            Assert.That(cyclones[0].Id, Is.EqualTo(a.Id), "The stronger system survives.");
            Assert.That(cyclones[0].Intensity, Is.GreaterThan(0.75f), "The merged system is stronger.");
            Assert.That(cyclones[0].AngularRadiusRad, Is.GreaterThan(0.35f), "The merged system is larger.");
            Assert.That(cyclones[0].LongitudeRad, Is.InRange(0.0f, 0.1f), "The merged centre lies between the two.");
        });
    }

    [Test]
    public void ColdFrontMeetingWarmFront_Occludes()
    {
        var planet = Earth();
        var sim = new PlanetaryWeatherSimulation(5);
        var cold = sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, -0.5f, 1.0f, intensity: 0.7f, radiusRad: 0.3f, frontType: PlanetaryFrontType.ColdFront);
        sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, -0.5f, 1.12f, intensity: 0.5f, radiusRad: 0.3f, frontType: PlanetaryFrontType.WarmFront);

        sim.Step(planet, 1.0);

        var survivor = sim.Systems.Single(s => s.Id == cold.Id);
        Assert.Multiple(() =>
        {
            Assert.That(sim.Systems.Count(s => s.Kind == PlanetaryWeatherKind.WaterCyclone), Is.EqualTo(1));
            Assert.That(survivor.FrontType, Is.EqualTo(PlanetaryFrontType.OccludedFront));
        });
    }

    [Test]
    public void DistantOrDifferentSystems_DoNotMerge()
    {
        var planet = Earth();
        var sim = new PlanetaryWeatherSimulation(9);
        sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.3f, 0.0f, frontType: PlanetaryFrontType.ColdFront);
        sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.3f, 1.5f, frontType: PlanetaryFrontType.ColdFront);   // far away
        sim.SpawnSystemAt(PlanetaryWeatherKind.CryoFrostFront, 0.3f, 0.05f, frontType: PlanetaryFrontType.ColdFront); // other kind
        sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.3f, 0.05f, frontType: PlanetaryFrontType.OccludedFront); // other front type

        sim.Step(planet, 1.0);

        Assert.That(sim.Systems, Has.Count.EqualTo(4));
    }
}
