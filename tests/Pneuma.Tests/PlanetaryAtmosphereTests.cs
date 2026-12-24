using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

[TestFixture]
public sealed class PlanetaryAtmosphereTests
{
    private const double RefMol = 1.3e8;
    private const double Day = PlanetaryParams.SecondsPerDay;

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

    private static ExternalEnvironment VentFields() => new()
    {
        Name = "VentFields",
        TemperatureK = 320f,
        TotalPressureKpa = 140f,
        GasProportions = new List<ExternalEnvironment.GasProportion>
        {
            new("N2") { Proportion = 0.47f },
            new("CO2") { Proportion = 0.20f },
            new("H2S") { Proportion = 0.15f },
            new("CH4") { Proportion = 0.10f },
            new("H3N") { Proportion = 0.04f },
            new("Ar") { Proportion = 0.04f },
        },
    };

    private static float Prop(ExternalEnvironment env, string formula) =>
        env.GasProportions.Where(g => g.Formula == formula).Sum(g => g.Proportion);

    // ── Engine processes (mirrors Defs/Recipes/PlanetaryProcesses.xml) ─────────

    internal static PlanetaryProcess Sulfide() => new()
    { Name = "Sulfide", LimitingFormula = "H2S", Km = 0.004, Inputs = { ("H2S", 1) }, Outputs = { ("H2", 1) } };
    internal static PlanetaryProcess Ammonia() => new()
    { Name = "Ammonia", LimitingFormula = "H3N", Km = 0.002, Inputs = { ("H3N", 1) }, Outputs = { ("N2", 0.5), ("H2", 1.5) } };
    internal static PlanetaryProcess Methane() => new()
    { Name = "Methane", LimitingFormula = "CH4", Km = 0.003, Inputs = { ("CH4", 1) }, Outputs = { ("H2", 2) } };
    internal static PlanetaryProcess Carbon() => new()
    { Name = "Carbon", LimitingFormula = "CO2", Km = 0.002, Inputs = { ("CO2", 1) }, Outputs = { ("O2", 1) } };
    internal static PlanetaryProcess COOx() => new()
    { Name = "COOx", LimitingFormula = "CO", Km = 0.0001, Inputs = { ("CO", 1), ("O2", 0.5) }, Outputs = { ("CO2", 1) } };
    internal static PlanetaryProcess SO2Red() => new()
    { Name = "SO2", LimitingFormula = "O2S", Km = 0.00002, Inputs = { ("O2S", 1) }, Outputs = { ("O2", 1) } };

    private const double EngineVmax = 85.0;

    [Test]
    public void Canonical_IsIdentityAndStable()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        Assert.That(planet.PressureKpa, Is.EqualTo(140f).Within(0.01f));
        Assert.That(planet.Fraction("H2S"), Is.EqualTo(0.12).Within(1e-6));
        Assert.That(planet.FlammabilityRisk(), Is.EqualTo(0f), "Ketha air has no oxidizer, so it cannot burn.");

        for (int i = 0; i < 1000; i++) planet.Step(Day / 10);
        Assert.Multiple(() =>
        {
            Assert.That(planet.Fraction("H2S"), Is.EqualTo(0.12).Within(1e-4), "Canonical air must be a fixed point.");
            Assert.That(planet.BiosphereHealth, Is.GreaterThan(0.95f));
            Assert.That(planet.Revision, Is.EqualTo(0));
            Assert.That(planet.UpdateRevision(), Is.False);
        });
    }

    [Test]
    public void ExpressRelative_ReturnsLocalBeforeTerraforming_AndKeepsLocalExcessAfter()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        var vents = VentFields();
        Assert.That(planet.ExpressRelative(vents, Ketha()), Is.SameAs(vents));

        // Halve planetary H2S and add 5% O2.
        planet.ApplyDelta("H2S", -planet.MolesOf("H2S") / 2);
        planet.ApplyDelta("O2", 0.05 * RefMol);
        Assert.That(planet.UpdateRevision(), Is.True);

        var expressed = planet.ExpressRelative(vents, Ketha());
        double planetH2S = planet.Fraction("H2S");
        Assert.Multiple(() =>
        {
            Assert.That(Prop(expressed, "H2S") / Prop(planet.ExpressRelative(Ketha(), Ketha()), "H2S"),
                Is.EqualTo(0.15 / 0.12).Within(0.02), "Vent fields keep their 1.25x H2S excess.");
            Assert.That(Prop(planet.ExpressRelative(Ketha(), Ketha()), "H2S"), Is.EqualTo(planetH2S).Within(1e-4),
                "The canonical biome expresses the planet exactly.");
            Assert.That(Prop(expressed, "O2"), Is.GreaterThan(0.04f), "New gases are added from the planet.");
            Assert.That(expressed.GasProportions.Sum(g => g.Proportion), Is.EqualTo(1f).Within(1e-4));
            Assert.That(expressed.TemperatureK, Is.EqualTo(320f).Within(3f));
        });
    }

    [Test]
    public void Combustion_ConservesAtoms()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        planet.ApplyDelta("O2", 0.15 * RefMol);
        var before = Atoms(planet);
        for (int i = 0; i < 200; i++) planet.Step(Day / 10);
        var after = Atoms(planet);
        // H2O condensation, SO2 rainout and H2 escape remove atoms; account for them via the ledger sinks.
        var sinks = planet.CurrentLedger.TryGetValue(PlanetaryAtmosphere.LedgerSinks, out var s) ? s : new();
        var bio = planet.CurrentLedger.TryGetValue(PlanetaryAtmosphere.LedgerBiosphere, out var b) ? b : new();
        var geo = planet.CurrentLedger.TryGetValue(PlanetaryAtmosphere.LedgerGeology, out var g) ? g : new();
        var external = new Dictionary<string, double>();
        foreach (var ledger in new[] { sinks, bio, geo })
            foreach (var kvp in ledger)
                foreach (var atom in AtomsOf(kvp.Key))
                    external[atom.Key] = (external.TryGetValue(atom.Key, out var v) ? v : 0) + atom.Value * kvp.Value;

        foreach (var atom in new[] { "C", "H", "O", "N", "S" })
        {
            double expected = before.GetValueOrDefault(atom) + external.GetValueOrDefault(atom);
            Assert.That(after.GetValueOrDefault(atom), Is.EqualTo(expected).Within(Math.Max(1.0, expected * 1e-9)),
                $"Atom {atom} must balance across combustion and oxidation.");
        }
        Assert.That(planet.MolesOf("O2"), Is.LessThan(0.15 * RefMol), "Oxygen must burn in a fuel-rich sky.");
    }

    [Test]
    public void Flammability_OnlyWhenFuelAndOxygenCoexist()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        planet.ApplyDelta("O2", 0.01 * RefMol);
        Assert.That(planet.FlammabilityRisk(), Is.GreaterThan(0f), "Ketha air plus 1% O2 is flammable.");

        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.7, ["O2"] = 0.2, ["CO2"] = 0.1 }, 110f);
        Assert.That(planet.FlammabilityRisk(), Is.EqualTo(0f));

        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.69, ["O2"] = 0.2, ["CH4"] = 0.002, ["H2S"] = 0.0001 }, 110f);
        Assert.That(planet.FlammabilityRisk(), Is.LessThan(0.2f), "Traces far below LEL must stay under the Skyfire threshold.");
    }

    [Test]
    public void TerranLife_NeedsDetoxedAirOxygenAndSomeCO2()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        Assert.Multiple(() =>
        {
            Assert.That(planet.TerranPlantSuitability, Is.LessThan(0.01f), "Native Ketha air is toxic to Earth plants.");
            Assert.That(planet.TerranAnimalSuitability, Is.LessThan(0.01f), "Native Ketha air has no oxygen.");
        });

        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.75, ["O2"] = 0.21, ["CO2"] = 0.0006, ["Ar"] = 0.04 }, 103f);
        Assert.Multiple(() =>
        {
            Assert.That(planet.TerranPlantSuitability, Is.GreaterThan(0.95f), "Earth-like air grows Earth plants.");
            Assert.That(planet.TerranAnimalSuitability, Is.GreaterThan(0.95f), "Earth-like air keeps Earth animals.");
        });

        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.75, ["O2"] = 0.21, ["Ar"] = 0.04 }, 103f);
        Assert.That(planet.TerranPlantSuitability, Is.LessThan(0.01f), "Sequestering every last bit of CO2 starves Earth plants.");
        Assert.That(planet.TerranAnimalSuitability, Is.GreaterThan(0.95f));

        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.7, ["CO2"] = 0.25, ["Ar"] = 0.05 }, 110f);
        Assert.That(planet.TerranPlantSuitability, Is.GreaterThan(0.95f), "Detoxed, CO2-rich air already grows Earth plants.");
        Assert.That(planet.TerranAnimalSuitability, Is.LessThan(0.01f), "but no animals without oxygen.");
    }

    [Test]
    public void OnlyFreeOxidizersSupportCombustion()
    {
        Assert.Multiple(() =>
        {
            foreach (var f in new[] { "O2", "O3", "N2O", "F2", "Cl2" })
                Assert.That(PlanetaryAtmosphere.IsFreeOxidizer(f), Is.True, f);
            foreach (var f in new[] { "CO2", "H2O", "O2S", "N2", "CH4", "H2S", "Ar", "CO" })
                Assert.That(PlanetaryAtmosphere.IsFreeOxidizer(f), Is.False, f);
        });
    }

    [Test]
    public void H2_ReachesSteadyStateBelowLEL()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        var proc = Methane();
        for (int i = 0; i < 400; i++)
        {
            for (int e = 0; e < 4; e++) proc.Run(planet, EngineVmax, 1, Day / 10);
            planet.Step(Day / 10);
        }
        Assert.That(planet.Fraction("H2"), Is.LessThan(0.02), "Escaping H2 must stay well below its 4% LEL.");
    }

    [Test]
    public void Biosphere_LagsBehindSuitability()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        planet.SetComposition(new Dictionary<string, double> { ["N2"] = 0.75, ["O2"] = 0.21, ["Ar"] = 0.04 }, 106f);
        Assert.That(planet.BiosphereSuitability, Is.LessThan(0.01f));
        planet.Step(5 * Day);
        Assert.That(planet.BiosphereHealth, Is.InRange(0.6f, 0.95f), "Die-off takes weeks, not ticks.");
        for (int i = 0; i < 100; i++) planet.Step(Day);
        Assert.That(planet.BiosphereHealth, Is.LessThan(0.05f));
    }

    // ── Timeline harness ───────────────────────────────────────────────────────

    private sealed record TimelineResult(double VictoryDays, double DetoxDays, double MethaneDays, double FireMol);

    /// <summary>
    /// Runs a greedy engine policy (detox → methane → oxygenate, with by-product cleanup) and returns
    /// the day the planet has stayed breathable with a dead biosphere for 30 days.
    /// </summary>
    private static TimelineResult RunTimeline(int engines, bool oxygenateFirst = false, double maxDays = 1200, bool trace = false)
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        var criteria = new BreathabilityCriteria();
        double dt = 50; // seconds
        double t = 0, sustain = 0, detoxDays = -1, methaneDays = -1, fire = 0;
        int phase = 0;
        var processes = new[] { Sulfide(), Ammonia(), Methane(), Carbon(), COOx(), SO2Red() };

        while (t < maxDays * Day)
        {
            for (int e = 0; e < engines; e++)
            {
                PlanetaryProcess proc;
                if (phase == 0 && planet.Fraction("H2S") < 0.002 && planet.Fraction("H3N") < 0.001) phase = 1;
                if (phase == 1 && planet.Fraction("CH4") < 0.002) phase = 2;
                if (oxygenateFirst) proc = processes[3];
                else if (phase == 0)
                    proc = (e % 4 == 3 && planet.Fraction("H3N") > 0.001) || planet.Fraction("H2S") < 0.002 ? processes[1] : processes[0];
                else if (phase == 1) proc = e == 0 && planet.Fraction("H2S") > 0.002 ? processes[0] : processes[2];
                else if (e == 0 && planet.Fraction("CH4") > 0.002) proc = processes[2];
                else if (e == 0 && planet.Fraction("O2S") > 0.00004) proc = processes[5];
                else if (e == 0 && planet.Fraction("CO") > 0.00015) proc = processes[4];
                else if (e == 0 && planet.Fraction("H2S") > 0.00005) proc = processes[0];
                else proc = processes[3];
                proc.Run(planet, EngineVmax, 1, dt);
            }
            planet.Step(dt);
            t += dt;
            if (trace && (int)(t / Day) % 20 == 0 && (int)((t - dt) / Day) % 20 != 0)
                TestContext.WriteLine($"  d{t / Day:F0} ph{phase} H2S={planet.Fraction("H2S"):P3} NH3={planet.Fraction("H3N"):P3} CH4={planet.Fraction("CH4"):P3} CO2={planet.Fraction("CO2"):P2} O2={planet.Fraction("O2"):P2} H2={planet.Fraction("H2"):P2} SO2={planet.Fraction("O2S"):P4} risk={planet.FlammabilityRisk():F2} fl={planet.FloraHealth:F2} fa={planet.FaunaHealth:F2} mat={planet.MatHealth:F2} fails=[{string.Join(",", criteria.Failures(planet))}]");

            if (detoxDays < 0 && planet.Fraction("H2S") < 0.001 && planet.Fraction("H3N") < 0.003) detoxDays = t / Day;
            if (methaneDays < 0 && detoxDays >= 0 && planet.Fraction("CH4") < 0.005) methaneDays = t / Day;

            bool ok = criteria.IsBreathable(planet) && planet.BiosphereHealth <= 0.05f;
            sustain = ok ? sustain + dt : 0;
            if (sustain >= 30 * Day) break;
        }
        if (planet.LastLedger.Count == 0) planet.RollLedger();
        fire = planet.LastLedger.TryGetValue(PlanetaryAtmosphere.LedgerFire, out var f) ? -f.GetValueOrDefault("O2") : 0;
        TestContext.WriteLine($"engines={engines} oxFirst={oxygenateFirst} days={t / Day:F0} detox={detoxDays:F0} methane={methaneDays:F0} " +
            $"O2={planet.Fraction("O2"):P1} P={planet.PressureKpa:F0}kPa H={planet.BiosphereHealth:F2} (fl {planet.FloraHealth:F2} fa {planet.FaunaHealth:F2} mat {planet.MatHealth:F2}) " +
            $"H2S={planet.Fraction("H2S"):P3} CH4={planet.Fraction("CH4"):P3} CO2={planet.Fraction("CO2"):P2} SO2={planet.Fraction("O2S"):P4} CO={planet.Fraction("CO"):P4} " +
            $"fails=[{string.Join(",", criteria.Failures(planet))}] progress={criteria.Progress(planet):P0}");
        return new TimelineResult(sustain >= 30 * Day ? t / Day : double.PositiveInfinity, detoxDays, methaneDays, fire);
    }

    private const double DaysPerYear = 60;

    [Test]
    public void Timeline_FourEnginesWinInThreeToSixYears()
    {
        var r = RunTimeline(4, trace: true);
        Assert.That(r.VictoryDays / DaysPerYear, Is.InRange(3.0, 6.0));
    }

    [Test]
    public void Timeline_TwoEnginesTakeLongerThanSixYears()
    {
        var r = RunTimeline(2, maxDays: 900);
        Assert.That(r.VictoryDays / DaysPerYear, Is.GreaterThan(6.0));
    }

    [Test]
    public void Timeline_EightEnginesAreFasterThanFour()
    {
        var four = RunTimeline(4);
        var eight = RunTimeline(8);
        Assert.That(eight.VictoryDays, Is.LessThan(four.VictoryDays * 0.75));
    }

    [Test]
    public void Timeline_OxygenatingFirstStallsOnFire()
    {
        var planet = new PlanetaryAtmosphere(Ketha(), RefMol);
        var carbon = Carbon();
        double produced = 0;
        for (int i = 0; i < 60 * 20; i++)
        {
            for (int e = 0; e < 4; e++) produced += carbon.Run(planet, EngineVmax, 1, Day / 20);
            planet.Step(Day / 20);
        }
        Assert.Multiple(() =>
        {
            Assert.That(planet.MolesOf("O2"), Is.LessThan(produced * 0.5), "Most oxygen made into a fuel-rich sky must burn.");
            Assert.That(planet.FlammabilityRisk(), Is.GreaterThan(0.2f), "The sky stays Skyfire-prone while fuels remain.");
        });
    }

    // ── Atom bookkeeping ───────────────────────────────────────────────────────

    private static Dictionary<string, double> Atoms(PlanetaryAtmosphere planet)
    {
        var d = new Dictionary<string, double>();
        foreach (var kvp in planet.Moles)
            foreach (var atom in AtomsOf(kvp.Key))
                d[atom.Key] = d.GetValueOrDefault(atom.Key) + atom.Value * kvp.Value;
        return d;
    }

    private static Dictionary<string, int> AtomsOf(string formula) => formula switch
    {
        "N2" => new() { ["N"] = 2 },
        "O2" => new() { ["O"] = 2 },
        "H2" => new() { ["H"] = 2 },
        "CO2" => new() { ["C"] = 1, ["O"] = 2 },
        "CO" => new() { ["C"] = 1, ["O"] = 1 },
        "CH4" => new() { ["C"] = 1, ["H"] = 4 },
        "H2S" => new() { ["H"] = 2, ["S"] = 1 },
        "O2S" => new() { ["S"] = 1, ["O"] = 2 },
        "H3N" => new() { ["N"] = 1, ["H"] = 3 },
        "H2O" => new() { ["H"] = 2, ["O"] = 1 },
        _ => new(),
    };
}
