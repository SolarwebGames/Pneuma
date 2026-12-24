using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

[TestFixture]
public sealed class PlanetaryWeatherTests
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

    private static ExternalEnvironment Ketha() => new()
    {
        Name = "Ketha",
        TemperatureK = 285.15f,
        TotalPressureKpa = 140f,
        GasProportions = new List<ExternalEnvironment.GasProportion>
        {
            new("N2") { Proportion = 0.50f },
            new("CO2") { Proportion = 0.20f },
            new("H2S") { Proportion = 0.12f },
            new("CH4") { Proportion = 0.10f },
            new("H3N") { Proportion = 0.04f },
            new("Ar") { Proportion = 0.04f },
        },
    };

    private static ExternalEnvironment Vacuum() => new()
    {
        Name = "Vacuum",
        TemperatureK = 150f,
        TotalPressureKpa = 0.01f,
        GasProportions = new List<ExternalEnvironment.GasProportion>
        {
            new("H2") { Proportion = 0.8f },
            new("He") { Proportion = 0.2f },
        },
    };

    [Test]
    public void WeatherGasEffects_AreHeldToWhatThePlanetHas()
    {
        // A sulfide front adds 0.8% H2S. Over native Ketha (12% H2S) that stands; over a planet
        // terraformed free of it, weather has nothing to concentrate and adds none.
        var native = new PlanetaryAtmosphere(Ketha(), RefMol);
        var clean = new PlanetaryAtmosphere(Ketha(), RefMol);
        clean.SetComposition(new Dictionary<string, double> { ["N2"] = 0.77, ["O2"] = 0.23 }, 103f);

        LocalWeatherSample Front()
        {
            var s = new LocalWeatherSample();
            s.GasPerturbations["H2S"] = 0.008f;
            s.GasPerturbations["N2"] = -0.008f;
            return s;
        }

        var overNative = Front();
        PlanetaryWeatherSimulation.LimitToPlanet(overNative, native);
        var overClean = Front();
        PlanetaryWeatherSimulation.LimitToPlanet(overClean, clean);

        Assert.Multiple(() =>
        {
            Assert.That(overNative.GasPerturbations["H2S"], Is.EqualTo(0.008f), "A native sky keeps the front's H2S");
            Assert.That(overClean.GasPerturbations["H2S"], Is.EqualTo(0f), "No H2S on the planet: the front adds none");
            Assert.That(overClean.GasPerturbations["N2"], Is.EqualTo(-0.008f), "Gases the planet has still move");
        });
    }

    [Test]
    public void ChemistryIndices_DifferBetweenEarthKethaAndVacuum()
    {
        var earth = new PlanetaryAtmosphere(Earth(), RefMol);
        var ketha = new PlanetaryAtmosphere(Ketha(), RefMol);
        var vac = new PlanetaryAtmosphere(Vacuum(), RefMol);

        var (eIdx, eTint) = PlanetaryWeatherChemistry.Evaluate(earth);
        var (kIdx, kTint) = PlanetaryWeatherChemistry.Evaluate(ketha);
        var (vIdx, _) = PlanetaryWeatherChemistry.Evaluate(vac);

        // SO2 + H2O acid-rain planet
        var acid = new PlanetaryAtmosphere(Earth(), RefMol);
        acid.SetComposition(new Dictionary<string, double> { ["N2"] = 0.76, ["O2"] = 0.21, ["H2O"] = 0.015, ["O2S"] = 0.015 }, 105f);
        var (aIdx, _) = PlanetaryWeatherChemistry.Evaluate(acid);

        // Flammable CH4 + O2 planet
        var flam = new PlanetaryAtmosphere(Ketha(), RefMol);
        flam.SetComposition(new Dictionary<string, double> { ["N2"] = 0.65, ["CH4"] = 0.10, ["O2"] = 0.15, ["CO2"] = 0.10 }, 120f);
        var (fIdx, _) = PlanetaryWeatherChemistry.Evaluate(flam);

        Assert.Multiple(() =>
        {
            Assert.That(eIdx.DynamicEnergy, Is.GreaterThan(0.8f));
            Assert.That(eIdx.WaterCycle, Is.GreaterThan(0.5f));
            Assert.That(eIdx.SulfurAerosol, Is.LessThan(0.01f));
            Assert.That(eTint.HazeStrength, Is.LessThan(0.05f));
            Assert.That(eTint.OxygenAuroraWeight, Is.GreaterThan(0.95f));

            Assert.That(kIdx.DynamicEnergy, Is.GreaterThan(1.0f));
            Assert.That(kIdx.WaterCycle, Is.LessThan(0.01f));
            Assert.That(kIdx.SulfurAerosol, Is.GreaterThan(0.7f));
            Assert.That(kIdx.AmmoniaCloud, Is.GreaterThan(0.7f));
            Assert.That(kIdx.DustPotential, Is.GreaterThan(0.5f));
            Assert.That(kTint.HazeStrength, Is.GreaterThan(0.7f));
            Assert.That(kTint.SkyR, Is.GreaterThan(kTint.SkyB + 0.15f));
            Assert.That(kTint.OxygenAuroraWeight, Is.LessThan(0.01f));

            Assert.That(aIdx.AcidRainPotential, Is.GreaterThan(0.7f));
            Assert.That(fIdx.FlammableStormPotential, Is.GreaterThan(0.7f));

            Assert.That(vIdx.DynamicEnergy, Is.EqualTo(0f));
        });

        var vacSim = new PlanetaryWeatherSimulation(42);
        vacSim.SeedInitialSystems(vac);
        vacSim.Step(vac, Day);
        Assert.That(vacSim.Systems, Is.Empty, "Vacuum must not spawn weather systems.");
    }

    [Test]
    public void Advection_FollowsThreeCellCirculationAndWrapsLongitude()
    {
        var tropical = new PlanetaryWeatherSystem
        {
            Id = 1, Kind = PlanetaryWeatherKind.WaterCyclone,
            LatitudeRad = 0.2f, LongitudeRad = -MathF.PI + 0.05f,
            AngularRadiusRad = 0.3f, Intensity = 0.8f, PeakIntensity = 0.8f,
            LifetimeSeconds = (float)(10 * Day),
        };
        var midLat = new PlanetaryWeatherSystem
        {
            Id = 2, Kind = PlanetaryWeatherKind.WaterCyclone,
            LatitudeRad = 0.78f, LongitudeRad = MathF.PI - 0.05f,
            AngularRadiusRad = 0.3f, Intensity = 0.8f, PeakIntensity = 0.8f,
            LifetimeSeconds = (float)(10 * Day),
        };

        float tropLonBefore = tropical.LongitudeRad;
        float midLonBefore = midLat.LongitudeRad;

        tropical.Advance(Day * 0.5, dynamicEnergy: 1f, chemicalSupport: 1f);
        midLat.Advance(Day * 0.5, dynamicEnergy: 1f, chemicalSupport: 1f);

        Assert.Multiple(() =>
        {
            // Tropical trades move westward -> crossed -pi into positive longitude.
            Assert.That(tropical.LongitudeRad, Is.InRange(-MathF.PI, MathF.PI));
            Assert.That(tropical.LongitudeRad, Is.GreaterThan(2.5f), "Westward drift across -pi should wrap to +pi side.");

            // Mid-latitude westerlies move eastward -> crossed +pi into negative longitude.
            Assert.That(midLat.LongitudeRad, Is.InRange(-MathF.PI, MathF.PI));
            Assert.That(midLat.LongitudeRad, Is.LessThan(-2.5f), "Eastward drift across +pi should wrap to -pi side.");
            Assert.That(tropLonBefore, Is.Not.EqualTo(tropical.LongitudeRad));
            Assert.That(midLonBefore, Is.Not.EqualTo(midLat.LongitudeRad));
        });
    }

    [Test]
    public void TerraformingTransition_ShiftsWeatherRegimeAndSkyTint()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        var sim = new PlanetaryWeatherSimulation(12345);
        sim.SeedInitialSystems(planet);

        Assert.That(sim.CurrentSkyTint.HazeStrength, Is.GreaterThan(0.7f));
        Assert.That(sim.Systems.Any(s => s.Kind == PlanetaryWeatherKind.WaterCyclone), Is.False);

        // Transition to breathable Earth-like composition with H2O.
        planet.SetComposition(new Dictionary<string, double>
        {
            ["N2"] = 0.77, ["O2"] = 0.21, ["H2O"] = 0.012, ["Ar"] = 0.008,
        }, 101.325f);

        bool cycloneSeen = false;
        for (int i = 0; i < 60; i++)
        {
            sim.Step(planet, Day * 0.25);
            cycloneSeen |= sim.Systems.Any(s => s.Kind == PlanetaryWeatherKind.WaterCyclone);
        }

        Assert.Multiple(() =>
        {
            Assert.That(sim.CurrentSkyTint.HazeStrength, Is.LessThan(0.05f), "Haze should clear once sulfur/methane/ammonia are gone.");
            Assert.That(sim.CurrentSkyTint.OxygenAuroraWeight, Is.GreaterThan(0.95f));
            Assert.That(cycloneSeen, Is.True, "Water cyclones should emerge once H2O is present.");
            Assert.That(sim.Systems.Any(s => s.Kind == PlanetaryWeatherKind.SulfurHazeBank || s.Kind == PlanetaryWeatherKind.SulfideDustFront), Is.False, "Sulfur fronts should die out without H2S/SO2.");
        });
    }

    [Test]
    public void TwoWayFeedback_AcidRainScrubsSO2_AndRecordsWeatherLedger()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        planet.SetComposition(new Dictionary<string, double>
        {
            ["N2"] = 0.76, ["O2"] = 0.21, ["H2O"] = 0.015, ["O2S"] = 0.015,
        }, 105f);

        var sim = new PlanetaryWeatherSimulation(999);
        sim.SpawnSystemAt(PlanetaryWeatherKind.AcidRainFront, 0.4f, 0.2f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);

        double so2Before = planet.MolesOf("O2S");
        sim.Step(planet, Day);
        double so2After = planet.MolesOf("O2S");

        Assert.Multiple(() =>
        {
            Assert.That(so2After, Is.LessThan(so2Before), "AcidRainFront should scrub SO2 from the planetary atmosphere.");
            Assert.That(planet.CurrentLedger.ContainsKey(PlanetaryAtmosphere.LedgerWeather), Is.True);
            Assert.That(planet.CurrentLedger[PlanetaryAtmosphere.LedgerWeather]["O2S"], Is.LessThan(0.0));
        });
    }

    [Test]
    public void SmoothStep_SupportsDescendingEdges()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlanetaryAtmosphere.SmoothStep(10f, 20f, 5f), Is.EqualTo(0f));
            Assert.That(PlanetaryAtmosphere.SmoothStep(10f, 20f, 25f), Is.EqualTo(1f));
            Assert.That(PlanetaryAtmosphere.SmoothStep(10f, 20f, 15f), Is.EqualTo(0.5f).Within(1e-6f));
            // Descending: 1 below edge1, 0 above edge0.
            Assert.That(PlanetaryAtmosphere.SmoothStep(20f, 10f, 5f), Is.EqualTo(1f));
            Assert.That(PlanetaryAtmosphere.SmoothStep(20f, 10f, 25f), Is.EqualTo(0f));
            Assert.That(PlanetaryAtmosphere.SmoothStep(20f, 10f, 15f), Is.EqualTo(0.5f).Within(1e-6f));
        });
    }

    [Test]
    public void CryoFrost_IsStrongerOnColderPlanets()
    {
        float FrostAt(float tempK)
        {
            var env = Earth();
            env.TemperatureK = tempK;
            return PlanetaryWeatherChemistry.Evaluate(new PlanetaryAtmosphere(env, RefMol)).indices.CryoFrostPotential;
        }

        float hot = FrostAt(310f), earth = FrostAt(290f), cool = FrostAt(280f), cold = FrostAt(260f);
        Assert.Multiple(() =>
        {
            Assert.That(hot, Is.EqualTo(0f), "No frost fronts above 302 K.");
            Assert.That(earth, Is.GreaterThan(0f));
            Assert.That(cool, Is.GreaterThan(earth));
            Assert.That(cold, Is.GreaterThan(cool));
        });
    }

    [Test]
    public void TholinSmog_EmergesInReducingMethaneSky_AndIsQuenchedByOxygen()
    {
        var ketha = new PlanetaryAtmosphere(Ketha(), RefMol);
        var earth = new PlanetaryAtmosphere(Earth(), RefMol);
        var oxic = new PlanetaryAtmosphere(Ketha(), RefMol);
        oxic.SetComposition(new Dictionary<string, double> { ["N2"] = 0.70, ["CH4"] = 0.10, ["O2"] = 0.08, ["CO2"] = 0.12 }, 120f);

        var (kIdx, _) = PlanetaryWeatherChemistry.Evaluate(ketha);
        var (eIdx, _) = PlanetaryWeatherChemistry.Evaluate(earth);
        var (oIdx, _) = PlanetaryWeatherChemistry.Evaluate(oxic);

        Assert.Multiple(() =>
        {
            Assert.That(kIdx.TholinSmogPotential, Is.GreaterThan(0.5f), "Ketha's CH4/N2 sky should support tholin smog.");
            Assert.That(eIdx.TholinSmogPotential, Is.EqualTo(0f), "Earth has no methane for photolysis.");
            Assert.That(oIdx.TholinSmogPotential, Is.LessThan(0.01f), "Free O2 should quench the tholin pathway.");
            Assert.That(PlanetaryWeatherChemistry.SupportFor(PlanetaryWeatherKind.TholinSmog, kIdx), Is.EqualTo(kIdx.TholinSmogPotential));
        });
    }

    /// <summary>Solar clock (s) at which <paramref name="lonRad"/> has local noon (or midnight) after one whole-day step.</summary>
    private static double ClockForLocalTime(float lonRad, bool noon)
    {
        double dayFrac = 0.5 - lonRad / (2 * Math.PI) + (noon ? 0.0 : 0.5);
        dayFrac -= Math.Floor(dayFrac);
        return dayFrac * Day;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TholinSmog_PhotolysesMethaneIntoHydrogen_OnlyInDaylight(bool noon)
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        var sim = new PlanetaryWeatherSimulation(4242);
        sim.SpawnSystemAt(PlanetaryWeatherKind.TholinSmog, 0.3f, 0.1f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);
        // One whole-day step leaves the clock at the same time of day, so feedback sees that local time.
        sim.SetSolarClock(ClockForLocalTime(0.1f, noon));

        double ch4Before = planet.MolesOf("CH4");
        sim.Step(planet, Day);
        planet.CurrentLedger.TryGetValue(PlanetaryAtmosphere.LedgerWeather, out var ledger);
        double ch4 = ledger != null && ledger.TryGetValue("CH4", out var c) ? c : 0.0;
        double h2 = ledger != null && ledger.TryGetValue("H2", out var h) ? h : 0.0;

        if (noon)
        {
            Assert.Multiple(() =>
            {
                Assert.That(planet.MolesOf("CH4"), Is.LessThan(ch4Before));
                Assert.That(ch4, Is.LessThan(0.0));
                Assert.That(h2, Is.EqualTo(-ch4 * 1.5).Within(1e-6 * Math.Abs(h2) + 1e-9));
            });
        }
        else
        {
            Assert.That(ch4, Is.EqualTo(0.0), "No sunlight, no photolysis.");
        }
    }

    [Test]
    public void ChlorineFog_EmergesWithCl2_AndDepositsIt()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.77, ["O2"] = 0.21, ["Cl2"] = 0.01, ["Ar"] = 0.01 }, 101f);
        var (idx, _) = PlanetaryWeatherChemistry.Evaluate(planet);
        var (earthIdx, _) = PlanetaryWeatherChemistry.Evaluate(new PlanetaryAtmosphere(Earth(), RefMol));
        float FogAt(double cl2)
        {
            var p = new PlanetaryAtmosphere(Earth(), RefMol);
            p.SetComposition(new Dictionary<string, double> { ["N2"] = 0.78 - cl2, ["O2"] = 0.21, ["Cl2"] = cl2, ["Ar"] = 0.01 }, 101f);
            return PlanetaryWeatherChemistry.Evaluate(p).indices.ChlorineFogPotential;
        }

        var sim = new PlanetaryWeatherSimulation(77);
        var sys = sim.SpawnSystemAt(PlanetaryWeatherKind.ChlorineFogBank, 0.2f, 0.0f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);
        double cl2Before = planet.MolesOf("Cl2");
        sim.Step(planet, Day);
        var sample = sim.SampleAt(sys.LatitudeRad, sys.LongitudeRad);

        Assert.Multiple(() =>
        {
            Assert.That(idx.ChlorineFogPotential, Is.GreaterThan(0.9f));
            Assert.That(earthIdx.ChlorineFogPotential, Is.EqualTo(0f));
            Assert.That(FogAt(0.001), Is.GreaterThan(0.12f), "Fog should form from ~0.1% Cl2.");
            Assert.That(FogAt(0.0002), Is.EqualTo(0f), "Trace Cl2 should not form fog.");
            Assert.That(planet.MolesOf("Cl2"), Is.LessThan(cl2Before), "Chlorine fog should deposit Cl2 onto the surface.");
            Assert.That(sample.AcidIntensity, Is.GreaterThan(0.2f));
            Assert.That(sample.GasPerturbations.ContainsKey("Cl2"), Is.False, "Fog Cl2 comes from map-side enrichment, not a fixed perturbation.");
        });
    }

    [Test]
    public void Forecast_PredictsApproachingFrontEta()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(777);
        sim.RefreshChemistry(planet);

        // Place a WaterCyclone upwind (west) of a mid-latitude colony at (lat=45 deg, lon=0).
        float targetLat = 45f * (MathF.PI / 180f);
        float targetLon = 0f;
        sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, targetLat, targetLon - 0.55f, intensity: 0.85f, radiusRad: 0.28f, lifetimeDays: 5f);

        var forecast = sim.ForecastAt(targetLat, targetLon, horizonDays: 3f);

        Assert.That(forecast, Is.Not.Empty, "Upwind mid-latitude cyclone should appear in the 3-day forecast.");
        Assert.That(forecast[0].Kind, Is.EqualTo(PlanetaryWeatherKind.WaterCyclone));
        Assert.That(forecast[0].EtaDays, Is.InRange(0.25f, 2.5f));
    }

    [Test]
    public void SaveLoad_RoundTripPreservesSystemsAndRng()
    {
        var planetA = new PlanetaryAtmosphere(Ketha(), RefMol);
        var simA = new PlanetaryWeatherSimulation(314159);
        simA.SeedInitialSystems(planetA);
        simA.Step(planetA, Day * 0.5);

        var snapshot = simA.ExportState();

        var planetB = new PlanetaryAtmosphere(Ketha(), RefMol);
        planetB.Restore(planetA.Moles.ToDictionary(k => k.Key, k => k.Value), planetA.FloraHealth, planetA.FaunaHealth, planetA.MatHealth, planetA.Revision);
        var simB = new PlanetaryWeatherSimulation(1);
        simB.Restore(snapshot);

        for (int i = 0; i < 12; i++)
        {
            simA.Step(planetA, Day * 0.25);
            simB.Step(planetB, Day * 0.25);
        }

        Assert.That(simB.Systems.Count, Is.EqualTo(simA.Systems.Count));
        for (int i = 0; i < simA.Systems.Count; i++)
        {
            Assert.That(simB.Systems[i].Id, Is.EqualTo(simA.Systems[i].Id));
            Assert.That(simB.Systems[i].Kind, Is.EqualTo(simA.Systems[i].Kind));
            Assert.That(simB.Systems[i].LatitudeRad, Is.EqualTo(simA.Systems[i].LatitudeRad).Within(1e-6f));
            Assert.That(simB.Systems[i].LongitudeRad, Is.EqualTo(simA.Systems[i].LongitudeRad).Within(1e-6f));
        }
        Assert.That(simB.Grid.CloudDensity.ToArray(), Is.EqualTo(simA.Grid.CloudDensity.ToArray()));
        Assert.That(simB.Grid.TempAnomalyC.ToArray(), Is.EqualTo(simA.Grid.TempAnomalyC.ToArray()));
    }

    [Test]
    public void SaveLoad_RefreshGridDerivedFieldsPopulatesWindAndUpliftImmediately()
    {
        var planetA = new PlanetaryAtmosphere(Ketha(), RefMol);
        var simA = new PlanetaryWeatherSimulation(314159);
        simA.SeedInitialSystems(planetA);
        simA.Step(planetA, Day * 0.5);
        // Step one realistic RimWorld interval (250 ticks = 4.17 s) so simA's cached wind reflects current temperature.
        simA.Step(planetA, 250.0 / 60.0);

        var snapshot = simA.ExportState();

        var planetB = new PlanetaryAtmosphere(Ketha(), RefMol);
        planetB.Restore(planetA.Moles.ToDictionary(k => k.Key, k => k.Value), planetA.FloraHealth, planetA.FaunaHealth, planetA.MatHealth, planetA.Revision);
        var simB = new PlanetaryWeatherSimulation(1);
        simB.Restore(snapshot);
        simB.RefreshChemistry(planetB);
        simB.RefreshGridDerivedFields();

        float maxWindLonB = 0f, maxWindLatB = 0f, maxUpliftB = 0f;
        float maxWindLonDiff = 0f;
        for (int i = 0; i < PlanetaryAtmosphereGrid.CellCount; i++)
        {
            maxWindLonB = MathF.Max(maxWindLonB, MathF.Abs(simB.Grid.WindLon[i]));
            maxWindLatB = MathF.Max(maxWindLatB, MathF.Abs(simB.Grid.WindLat[i]));
            maxUpliftB = MathF.Max(maxUpliftB, MathF.Abs(simB.Grid.VerticalVelocity[i]));
            maxWindLonDiff = MathF.Max(maxWindLonDiff, MathF.Abs(simB.Grid.WindLon[i] - simA.Grid.WindLon[i]));
        }

        Assert.Multiple(() =>
        {
            Assert.That(maxWindLonB, Is.GreaterThan(1e-4f), "Restored grid should have non-zero zonal wind before the first Step.");
            Assert.That(maxWindLatB, Is.GreaterThan(1e-5f), "Restored grid should have non-zero meridional wind before the first Step.");
            Assert.That(maxUpliftB, Is.GreaterThan(0.05f), "Restored grid should have non-zero vertical velocity before the first Step.");
            Assert.That(maxWindLonDiff, Is.LessThan(2e-4f), "Recomputed zonal wind should closely match pre-save wind.");
        });
    }

    [Test]
    public void GridAdvection_MovesTemperatureAndGasPlumeDownwind()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(2026);
        sim.RefreshChemistry(planet);

        // Inject a localized O2S + warm plume at mid-latitude (45 deg N, lon = 0), where westerlies blow eastward (+lon).
        float lat = 45f * (MathF.PI / 180f);
        sim.Grid.InjectPlume(lat, 0f, "O2S", deltaFraction: 0.03f, tempDeltaC: 10f);

        for (int i = 0; i < 8; i++)
            sim.Grid.Step(planet, Array.Empty<PlanetaryWeatherSystem>(), sim.CurrentIndices, Day * 0.25);

        var eastSample = sim.Grid.SampleBilinear(lat, 0.65f);
        var westSample = sim.Grid.SampleBilinear(lat, -0.65f);

        Assert.Multiple(() =>
        {
            Assert.That(sim.Grid.SampleGas(lat, 0.65f, "O2S"), Is.GreaterThan(sim.Grid.SampleGas(lat, -0.65f, "O2S")), "Mid-latitude westerlies should advect the gas plume eastward.");
            Assert.That(eastSample.TempAnomalyC, Is.GreaterThan(westSample.TempAnomalyC), "Mid-latitude westerlies should advect the warm anomaly eastward.");
        });
    }

    [TestCase("Cl2")]
    [TestCase("H2")]
    [TestCase("CO2")]
    [TestCase("COCl2")]
    public void GridAdvection_CarriesAnyInjectedGasDownwind(string formula)
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(2026);
        sim.RefreshChemistry(planet);

        float lat = 45f * (MathF.PI / 180f);
        sim.Grid.InjectPlume(lat, 0f, formula, deltaFraction: 0.03f);
        for (int i = 0; i < 8; i++)
            sim.Grid.Step(planet, Array.Empty<PlanetaryWeatherSystem>(), sim.CurrentIndices, Day * 0.25);

        var local = sim.SampleAt(lat, 0.65f);

        Assert.Multiple(() =>
        {
            Assert.That(sim.Grid.FindGasIndex(formula), Is.GreaterThanOrEqualTo(0), $"Injecting {formula} should start tracking it.");
            Assert.That(sim.Grid.SampleGas(lat, 0.65f, formula), Is.GreaterThan(sim.Grid.SampleGas(lat, -0.65f, formula)), $"Westerlies should carry the {formula} plume eastward.");
            Assert.That(local.GasPerturbations.ContainsKey(formula), Is.True, $"The {formula} plume should reach the local weather sample.");
        });
    }

    [Test]
    public void GridState_RoundTripsByFormula_EvenWhenSlotsDiffer()
    {
        var source = new PlanetaryAtmosphereGrid();
        source.InjectPlume(0.3f, 0.2f, "Cl2", 0.02f);
        source.InjectPlume(-0.4f, 1.1f, "H2", 0.01f);
        var state = source.ExportState();

        // The target already tracks other gases, so Cl2 and H2 land in different slots than in the source.
        var target = new PlanetaryAtmosphereGrid();
        target.TrackGases(new[] { "H2O", "H2", "CO2" });
        target.Restore(state);

        Assert.Multiple(() =>
        {
            Assert.That(state.GasFormulas, Is.EqualTo(new[] { "Cl2", "H2" }));
            Assert.That(target.SampleGas(0.3f, 0.2f, "Cl2"), Is.EqualTo(source.SampleGas(0.3f, 0.2f, "Cl2")).Within(1e-7f));
            Assert.That(target.SampleGas(-0.4f, 1.1f, "H2"), Is.EqualTo(source.SampleGas(-0.4f, 1.1f, "H2")).Within(1e-7f));
            Assert.That(target.SampleGas(0.3f, 0.2f, "CO2"), Is.EqualTo(0f), "Gases absent from the save start empty.");
        });
    }

    [Test]
    public void GridCloudCondensation_IncreasesInColdAnomaly()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(404);
        sim.RefreshChemistry(planet);
        // Start from a seeded (moist) atmosphere: from bone-dry air, half a day of evaporation does not
        // reach saturation anywhere, so neither anomaly would condense.
        sim.Grid.SeedFromChemistry(sim.CurrentIndices, Array.Empty<PlanetaryWeatherSystem>());

        float lat = 0.1f;
        sim.Grid.InjectPlume(lat, -1.0f, "H2O", 0f, tempDeltaC: -12f);
        sim.Grid.InjectPlume(lat, 1.0f, "H2O", 0f, tempDeltaC: 12f);

        sim.Grid.Step(planet, Array.Empty<PlanetaryWeatherSystem>(), sim.CurrentIndices, Day * 0.5);

        // Sample slightly downwind (westward in tropics) of each anomaly.
        var cold = sim.Grid.SampleBilinear(lat, -1.15f);
        var warm = sim.Grid.SampleBilinear(lat, 0.85f);

        Assert.That(cold.CloudDensity, Is.GreaterThan(warm.CloudDensity), "Cooler air should condense a thicker cloud deck than warmer air.");
    }

    [Test]
    public void ElongatedFront_HasAnisotropicFootprint_AndTemperatureAnomaly()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(808);
        sim.RefreshChemistry(planet);

        var front = sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0f, 0f, intensity: 0.9f, radiusRad: 0.25f, lifetimeDays: 4f,
            frontType: PlanetaryFrontType.ColdFront, tempAnomalyC: -10f);
        front.OrientationRad = 0f; // Stretched east-west
        front.AspectRatio = 2.4f;

        float alongInf = front.InfluenceAt(0f, 0.35f);
        float acrossInf = front.InfluenceAt(0.35f, 0f);
        var center = sim.SampleAt(0f, 0f);

        Assert.Multiple(() =>
        {
            Assert.That(alongInf, Is.GreaterThan(0.1f), "Elongated front should still have strong influence along its major axis.");
            Assert.That(acrossInf, Is.EqualTo(0f), "Elongated front should fall off faster across its minor axis.");
            Assert.That(center.TemperatureAnomalyC, Is.LessThan(-5f), "ColdFront should produce a negative temperature anomaly.");
            Assert.That(center.DominantFrontType, Is.EqualTo(PlanetaryFrontType.ColdFront));
        });
    }

    [Test]
    public void CycloneWindField_SpinsCounterClockwiseInNorth_AndClockwiseInSouth()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var simNorth = new PlanetaryWeatherSimulation(901);
        simNorth.RefreshChemistry(planet);
        simNorth.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, 0.70f, 0f, intensity: 0.95f, radiusRad: 0.30f);
        simNorth.Step(planet, 60.0);

        // East of a Northern Hemisphere low, CCW circulation blows northward (+WindLat); west blows southward (-WindLat).
        var nhEast = simNorth.Grid.SampleBilinear(0.70f, 0.22f);
        var nhWest = simNorth.Grid.SampleBilinear(0.70f, -0.22f);

        var simSouth = new PlanetaryWeatherSimulation(902);
        simSouth.RefreshChemistry(planet);
        simSouth.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, -0.70f, 0f, intensity: 0.95f, radiusRad: 0.30f);
        simSouth.Step(planet, 60.0);

        // East of a Southern Hemisphere low, CW circulation blows southward (-WindLat); west blows northward (+WindLat).
        var shEast = simSouth.Grid.SampleBilinear(-0.70f, 0.22f);
        var shWest = simSouth.Grid.SampleBilinear(-0.70f, -0.22f);

        Assert.Multiple(() =>
        {
            Assert.That(nhEast.WindLatRadPerSec, Is.GreaterThan(nhWest.WindLatRadPerSec), "NH cyclone should circulate counter-clockwise.");
            Assert.That(shEast.WindLatRadPerSec, Is.LessThan(shWest.WindLatRadPerSec), "SH cyclone should circulate clockwise.");
            Assert.That(simNorth.Grid.SampleBilinear(0.70f, 0f).VerticalVelocity, Is.GreaterThan(0.15f), "Cyclone core should exhibit upward vertical velocity.");
        });
    }

    [Test]
    public void CloudMicrophysics_FormsInCycloneUplift_AndBreaksUpInClearHighSubsidence()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(903);
        sim.RefreshChemistry(planet);
        sim.Grid.SeedFromChemistry(sim.CurrentIndices, Array.Empty<PlanetaryWeatherSystem>());

        float lat = 0.65f;
        sim.SpawnSystemAt(PlanetaryWeatherKind.WaterCyclone, lat, -1.2f, intensity: 0.95f, radiusRad: 0.32f, lifetimeDays: 5f);
        sim.SpawnSystemAt(PlanetaryWeatherKind.ClearHigh, lat, 1.2f, intensity: 0.95f, radiusRad: 0.35f, lifetimeDays: 5f);

        for (int i = 0; i < 6; i++)
            sim.Grid.Step(planet, sim.Systems, sim.CurrentIndices, Day * 0.15);

        var underCyclone = sim.Grid.SampleBilinear(lat, -1.2f);
        var underHigh = sim.Grid.SampleBilinear(lat, 1.2f);

        Assert.Multiple(() =>
        {
            Assert.That(underCyclone.VerticalVelocity, Is.GreaterThan(0.1f), "Cyclone should produce rising air.");
            Assert.That(underHigh.VerticalVelocity, Is.LessThan(-0.1f), "ClearHigh ridge should produce subsiding air.");
            Assert.That(underCyclone.CloudDensity, Is.GreaterThan(underHigh.CloudDensity + 0.25f), "Rising cyclone air should hold dense clouds while subsiding high-pressure air breaks clouds up.");
            Assert.That(underCyclone.ConvectiveCloud, Is.GreaterThan(underHigh.ConvectiveCloud), "Cyclone uplift should build convective storm tops.");
        });
    }

    [Test]
    public void OrographicLift_FormsCloudsWindward_AndClearsRainShadowLeeward()
    {
        var planet = new PlanetaryAtmosphere(Earth(), RefMol);
        var sim = new PlanetaryWeatherSimulation(904);
        sim.RefreshChemistry(planet);

        // Build a north-south mountain ridge centered at lon = 0 in the mid-latitude westerlies (wind blows west -> east).
        var surface = new PlanetarySurfaceMask();
        for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
        {
            for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
            {
                float lon = PlanetaryAtmosphereGrid.CellLonRad(iLon);
                float ridge = MathF.Exp(-MathF.Pow(lon / 0.16f, 2f));
                float ocean = lon < -0.25f ? 1f : 0f;
                surface.SetCell(PlanetaryAtmosphereGrid.CellIndex(iLat, iLon), ocean, 0f, 0f, ridge);
            }
        }
        sim.Surface = surface;
        sim.Grid.SeedFromChemistry(sim.CurrentIndices, Array.Empty<PlanetaryWeatherSystem>(), surface);

        float midLat = 45f * (MathF.PI / 180f);
        for (int i = 0; i < 6; i++)
            sim.Grid.Step(planet, Array.Empty<PlanetaryWeatherSystem>(), sim.CurrentIndices, Day * 0.12, surface, i * 120.0);

        // Windward slope (west of crest, lon = -0.14) rises; leeward slope (east of crest, lon = +0.18) descends.
        var windward = sim.Grid.SampleBilinear(midLat, -0.14f);
        var leeward = sim.Grid.SampleBilinear(midLat, 0.18f);

        Assert.Multiple(() =>
        {
            Assert.That(windward.VerticalVelocity, Is.GreaterThan(leeward.VerticalVelocity), "Westerlies climbing the ridge should lift air windward and force subsidence leeward.");
            Assert.That(windward.CloudDensity, Is.GreaterThan(leeward.CloudDensity), "Windward slope should condense more cloud than the leeward rain shadow.");
        });
    }

    [Test]
    public void LegacyGridAndDepositsRestore_ResamplesCleanly_AndConservesDepositMoles()
    {
        // Construct a legacy 12×24 grid snapshot and 12×24 deposits snapshot.
        const int oldLat = 12, oldLon = 24, oldCells = oldLat * oldLon;
        var legacyGrid = new PlanetaryAtmosphereGridState
        {
            TempAnomalyC = new float[oldCells],
            CloudDensity = new float[oldCells],
            GasFormulas = new[] { "O2S" },
            GasAnomalies = new float[oldCells],
        };
        for (int iLat = 0; iLat < oldLat; iLat++)
        {
            for (int iLon = 0; iLon < oldLon; iLon++)
            {
                int c = iLat * oldLon + iLon;
                legacyGrid.TempAnomalyC[c] = iLat >= oldLat / 2 ? 6f : -6f;
                legacyGrid.CloudDensity[c] = 0.7f;
                legacyGrid.GasAnomalies[c] = 0.01f;
            }
        }

        var grid = new PlanetaryAtmosphereGrid();
        grid.Restore(legacyGrid);

        var legacyDeposits = new PlanetarySurfaceDepositsState
        {
            Materials = new[] { PlanetaryDepositMaterials.Water },
            Moles = new double[oldCells],
        };
        legacyDeposits.Moles[5 * oldLon + 10] = 1000.0;
        var deposits = new PlanetarySurfaceDeposits();
        deposits.Restore(legacyDeposits);

        Assert.Multiple(() =>
        {
            Assert.That(grid.SampleBilinear(0.8f, 0f).TempAnomalyC, Is.GreaterThan(4f), "Resampled northern hemisphere should preserve warm anomaly.");
            Assert.That(grid.SampleBilinear(-0.8f, 0f).TempAnomalyC, Is.LessThan(-4f), "Resampled southern hemisphere should preserve cold anomaly.");
            Assert.That(grid.SampleBilinear(0f, 0f).CloudDensity, Is.EqualTo(0.7f).Within(0.05f));
            Assert.That(grid.SampleGas(0f, 0f, "O2S"), Is.EqualTo(0.01f).Within(1e-4f));
            Assert.That(deposits.Total(PlanetaryDepositMaterials.Water), Is.EqualTo(1000.0).Within(1e-6), "Resampling legacy deposits must strictly conserve total moles.");
        });
    }
}
