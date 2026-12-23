using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

/// <summary>Surface deposits left by weather, and surface water returning to the air.</summary>
[TestFixture]
public sealed class PlanetaryDepositTests
{
    private const double RefMol = 1.3e8;
    private const double Day = PlanetaryParams.SecondsPerDay;

    private static PlanetaryAtmosphere Planet(Dictionary<string, double> fractions, float kpa = 101f)
    {
        var p = new PlanetaryAtmosphere(new ExternalEnvironment
        {
            Name = "Test",
            TemperatureK = 290f,
            TotalPressureKpa = 101.325f,
            GasProportions = new List<ExternalEnvironment.GasProportion>
            {
                new("N2") { Proportion = 0.78f }, new("O2") { Proportion = 0.21f }, new("H2O") { Proportion = 0.01f },
            },
        }, RefMol);
        p.SetComposition(fractions, kpa);
        return p;
    }

    private static double Ledger(PlanetaryAtmosphere p, string formula) =>
        p.CurrentLedger.TryGetValue(PlanetaryAtmosphere.LedgerWeather, out var l) && l.TryGetValue(formula, out var v) ? v : 0.0;

    /// <summary>Clock (s) giving local noon at <paramref name="lonRad"/> (also after whole-day steps).</summary>
    private static double NoonAt(float lonRad)
    {
        double f = 0.5 - lonRad / (2 * Math.PI);
        return (f - Math.Floor(f)) * Day;
    }

    [Test]
    public void AcidRain_DepositsExactlyTheSulfateAndChlorideItScrubs_UnderTheFront()
    {
        var planet = Planet(new() { ["N2"] = 0.75, ["O2"] = 0.21, ["H2O"] = 0.02, ["OS2"] = 0.015, ["Cl2"] = 0.005 });
        var sim = new PlanetaryWeatherSimulation(21);
        var front = sim.SpawnSystemAt(PlanetaryWeatherKind.AcidRainFront, 0.4f, 0.2f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);
        sim.Step(planet, Day);

        double sulfate = sim.Deposits.Total(PlanetaryDepositMaterials.Sulfate);
        double chloride = sim.Deposits.Total(PlanetaryDepositMaterials.Chloride);
        double underFront = sim.Deposits.AtPoint(PlanetaryDepositMaterials.Sulfate, front.LatitudeRad, front.LongitudeRad);
        double farAway = sim.Deposits.AtPoint(PlanetaryDepositMaterials.Sulfate, -0.4f, 2.8f);

        Assert.Multiple(() =>
        {
            Assert.That(sulfate, Is.GreaterThan(0));
            Assert.That(sulfate, Is.EqualTo(-Ledger(planet, "OS2")).Within(1e-6 * sulfate), "Every mol of SO2 scrubbed lands as sulfate.");
            Assert.That(chloride, Is.EqualTo(-Ledger(planet, "Cl2")).Within(1e-6 * chloride), "Every mol of Cl2 scrubbed lands as chloride.");
            Assert.That(underFront, Is.GreaterThan(0), "Deposits land under the front.");
            Assert.That(farAway, Is.EqualTo(0), "Nothing lands far from the front.");
        });
    }

    [Test]
    public void ChlorineFogAndTholinSmog_LeaveTheirDeposits()
    {
        var chlorine = Planet(new() { ["N2"] = 0.775, ["O2"] = 0.21, ["Cl2"] = 0.005, ["Ar"] = 0.01 });
        var fogSim = new PlanetaryWeatherSimulation(31);
        fogSim.SpawnSystemAt(PlanetaryWeatherKind.ChlorineFogBank, 0.1f, 0.3f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);
        fogSim.Step(chlorine, Day);

        var methane = Planet(new() { ["N2"] = 0.80, ["CH4"] = 0.10, ["CO2"] = 0.10 }, 140f);
        var smogSim = new PlanetaryWeatherSimulation(41);
        smogSim.SpawnSystemAt(PlanetaryWeatherKind.TholinSmog, 0.2f, 0.5f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);
        smogSim.SetSolarClock(NoonAt(0.5f));
        smogSim.Step(methane, Day);

        double chloride = fogSim.Deposits.Total(PlanetaryDepositMaterials.Chloride);
        double tholin = smogSim.Deposits.Total(PlanetaryDepositMaterials.Tholin);
        Assert.Multiple(() =>
        {
            Assert.That(chloride, Is.GreaterThan(0).And.EqualTo(-Ledger(chlorine, "Cl2")).Within(1e-6 * chloride));
            Assert.That(tholin, Is.GreaterThan(0).And.EqualTo(-Ledger(methane, "CH4")).Within(1e-6 * tholin));
        });
    }

    [Test]
    public void SurfaceWater_EvaporatesInDaylight_WithoutLosingAnyWater()
    {
        var planet = Planet(new() { ["N2"] = 0.78, ["O2"] = 0.21, ["H2O"] = 0.01 });
        var sim = new PlanetaryWeatherSimulation(51) { Params = { BaseSystemCount = 0 } };
        int cell = PlanetarySurfaceMask.CellAt(0.1f, 0.0f);
        sim.Deposits.Add(PlanetaryDepositMaterials.Water, cell, 50_000);
        double h2oBefore = planet.MolesOf("H2O");

        // Midnight at lon 0: nothing evaporates.
        sim.SetSolarClock(0);
        sim.Step(planet, 10);
        double afterNight = sim.Deposits.At(PlanetaryDepositMaterials.Water, cell);

        // Noon at lon 0, for an hour of game time.
        sim.SetSolarClock(NoonAt(0f));
        for (int i = 0; i < 10; i++) sim.Step(planet, 4);
        double afterNoon = sim.Deposits.At(PlanetaryDepositMaterials.Water, cell);
        double h2oGained = planet.MolesOf("H2O") - h2oBefore;

        Assert.Multiple(() =>
        {
            Assert.That(afterNight, Is.EqualTo(50_000), "No evaporation at night.");
            Assert.That(afterNoon, Is.LessThan(afterNight), "Water evaporates under the noon sun.");
            Assert.That(h2oGained, Is.EqualTo(50_000 - afterNoon).Within(1e-6), "Evaporated water returns to the air exactly.");
        });
    }

    [Test]
    public void SurfaceWater_DoesNotEvaporateFromIce()
    {
        var planet = Planet(new() { ["N2"] = 0.78, ["O2"] = 0.21, ["H2O"] = 0.01 });
        var mask = new PlanetarySurfaceMask();
        int cell = PlanetarySurfaceMask.CellAt(0.1f, 0.0f);
        mask.SetCell(cell, 0f, 0f, 1f);
        var sim = new PlanetaryWeatherSimulation(61) { Surface = mask, Params = { BaseSystemCount = 0 } };
        sim.Deposits.Add(PlanetaryDepositMaterials.Water, cell, 50_000);
        sim.SetSolarClock(NoonAt(0f));
        for (int i = 0; i < 10; i++) sim.Step(planet, 4);

        Assert.That(sim.Deposits.At(PlanetaryDepositMaterials.Water, cell), Is.EqualTo(50_000));
    }

    [Test]
    public void Deposits_SurviveSaveAndLoad()
    {
        var sim = new PlanetaryWeatherSimulation(71);
        sim.Deposits.Add(PlanetaryDepositMaterials.Tholin, 10, 123.5);
        sim.Deposits.Add("Soot", 200, 7.25); // any material name works

        var restored = new PlanetaryWeatherSimulation(72);
        restored.Deposits.Track(PlanetaryDepositMaterials.Water); // different slot order
        restored.Restore(sim.ExportState());

        Assert.Multiple(() =>
        {
            Assert.That(restored.Deposits.At(PlanetaryDepositMaterials.Tholin, 10), Is.EqualTo(123.5));
            Assert.That(restored.Deposits.At("Soot", 200), Is.EqualTo(7.25));
            Assert.That(restored.Deposits.Total(PlanetaryDepositMaterials.Water), Is.EqualTo(0));
        });
    }
    [Test]
    public void Weather_IsBitIdentical_OnOneThreadAndOnAll()
    {
        (PlanetaryWeatherState state, float[] rain, float[] cloudFlow) Run(int threads)
        {
            PlanetaryAtmosphereGrid.MaxParallelism = threads;
            var planet = Planet(new() { ["N2"] = 0.75, ["O2"] = 0.21, ["H2O"] = 0.02, ["OS2"] = 0.015, ["Cl2"] = 0.005 });
            var sim = new PlanetaryWeatherSimulation(21);
            // Two fronts laying several materials each, so the shared influence field has to switch between them.
            sim.SpawnSystemAt(PlanetaryWeatherKind.AcidRainFront, 0.4f, 0.2f, intensity: 0.9f, radiusRad: 0.4f, lifetimeDays: 5f);
            sim.SpawnSystemAt(PlanetaryWeatherKind.AcidRainFront, -0.6f, 2.2f, intensity: 0.7f, radiusRad: 0.3f, lifetimeDays: 5f);
            for (int i = 0; i < 200; i++) sim.Step(planet, 250 / 60.0);
            return (sim.ExportState(), sim.Grid.PrecipitationRate.ToArray(), sim.CloudFlow.OriginA.ToArray());
        }

        int before = PlanetaryAtmosphereGrid.MaxParallelism;
        try
        {
            var one = Run(1);
            var all = Run(-1);
            Assert.Multiple(() =>
            {
                Assert.That(one.state.Deposits!.Moles.Any(m => m > 0), "The scene must lay deposits to test them.");
                Assert.That(all.state.Deposits!.Materials, Is.EqualTo(one.state.Deposits.Materials));
                Assert.That(all.state.Deposits.Moles.AsSpan().SequenceEqual(one.state.Deposits.Moles), "deposits");
                Assert.That(all.state.GridState!.Moisture.AsSpan().SequenceEqual(one.state.GridState!.Moisture), "moisture");
                Assert.That(all.state.GridState.CloudDensity.AsSpan().SequenceEqual(one.state.GridState.CloudDensity), "clouds");
                Assert.That(all.state.GridState.TempAnomalyC.AsSpan().SequenceEqual(one.state.GridState.TempAnomalyC), "temperature");
                Assert.That(all.rain.AsSpan().SequenceEqual(one.rain), "precipitation");
                Assert.That(all.cloudFlow.AsSpan().SequenceEqual(one.cloudFlow), "cloud flow");
            });
        }
        finally { PlanetaryAtmosphereGrid.MaxParallelism = before; }
    }
}
