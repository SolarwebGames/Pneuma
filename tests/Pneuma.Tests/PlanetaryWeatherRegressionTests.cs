using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Planetary;

namespace SolarWeb.Pneuma.Tests;

/// <summary>
/// Long-run regression guard for the planetary weather simulation: deterministic 100-day runs on
/// three reference planets. Records how often each weather kind is present and how far the gas mix
/// drifts, and checks both against fixed bands so tuning changes show up as test failures.
/// When a change is meant to shift the weather mix, update the bands here on purpose.
/// </summary>
[TestFixture]
public sealed class PlanetaryWeatherRegressionTests
{
    private const double RefMol = 1.3e8;
    private const double Day = PlanetaryParams.SecondsPerDay;
    private const int Days = 100;
    /// <summary>Same step the game's debug advance uses.</summary>
    private const double StepSeconds = 50.0;
    private const int SamplesPerDay = 4;
    private const ulong Seed = 0xD0_0D_BEEF_2026UL;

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

    /// <summary>Ketha partway through terraforming: sulfur mostly gone, a little O2 and water, CH4 falling.</summary>
    private static ExternalEnvironment Terraforming() => Env("Terraforming", 282f, 118f,
        ("N2", 0.69f), ("CO2", 0.14f), ("O2", 0.03f), ("CH4", 0.04f), ("H2S", 0.02f),
        ("H2O", 0.012f), ("H3N", 0.008f), ("Ar", 0.06f));

    internal sealed class RunStats
    {
        public readonly Dictionary<PlanetaryWeatherKind, double> PresentShare = new();
        public readonly Dictionary<string, double> StartFraction = new();
        public readonly Dictionary<string, double> EndFraction = new();
        public double MeanSystemCount;
        public int MaxSystemCount;
        public float StartPressureKpa, EndPressureKpa;
    }

    internal static RunStats Run(ExternalEnvironment env)
    {
        var planet = new PlanetaryAtmosphere(env, RefMol);
        var sim = new PlanetaryWeatherSimulation(Seed);
        sim.SeedInitialSystems(planet);

        var stats = new RunStats { StartPressureKpa = planet.PressureKpa };
        foreach (var g in planet.Moles.Keys) stats.StartFraction[g] = planet.Fraction(g);

        var presentCount = new Dictionary<PlanetaryWeatherKind, int>();
        int samples = 0;
        long systemTotal = 0;
        int stepsPerSample = (int)Math.Round(Day / SamplesPerDay / StepSeconds);
        int totalSteps = (int)Math.Round(Days * Day / StepSeconds);

        for (int i = 1; i <= totalSteps; i++)
        {
          sim.Step(planet, StepSeconds);
          if (i % stepsPerSample != 0) continue;

          samples++;
          systemTotal += sim.Systems.Count;
          stats.MaxSystemCount = Math.Max(stats.MaxSystemCount, sim.Systems.Count);
          foreach (var kind in sim.Systems.Where(s => s.Intensity > 0.1f).Select(s => s.Kind).Distinct())
            presentCount[kind] = presentCount.TryGetValue(kind, out int c) ? c + 1 : 1;
        }

        foreach (PlanetaryWeatherKind kind in Enum.GetValues(typeof(PlanetaryWeatherKind)))
          stats.PresentShare[kind] = presentCount.TryGetValue(kind, out int c) ? (double)c / samples : 0.0;
        foreach (var g in stats.StartFraction.Keys.Union(planet.Moles.Keys)) stats.EndFraction[g] = planet.Fraction(g);
        stats.MeanSystemCount = (double)systemTotal / samples;
        stats.EndPressureKpa = planet.PressureKpa;
        return stats;
    }

    private static void Report(string name, RunStats s)
    {
        TestContext.Out.WriteLine($"== {name}: systems mean {s.MeanSystemCount:F2} max {s.MaxSystemCount}, pressure {s.StartPressureKpa:F2} -> {s.EndPressureKpa:F2} kPa");
        foreach (var kv in s.PresentShare)
            TestContext.Out.WriteLine($"   {kv.Key,-18} present {kv.Value:P1}");
        foreach (var kv in s.EndFraction.OrderByDescending(k => k.Value))
        {
            s.StartFraction.TryGetValue(kv.Key, out double start);
            TestContext.Out.WriteLine($"   {kv.Key,-5} {start:F5} -> {kv.Value:F5}");
        }
    }

    /// <summary>Allowed absolute difference from the recorded share of days a kind is present.</summary>
    private const double ShareTolerance = 0.15;
    /// <summary>Kinds recorded as absent must stay below this share.</summary>
    private const double AbsentMaxShare = 0.02;

    private static void AssertBaseline(string name, RunStats s, Dictionary<PlanetaryWeatherKind, double> expectedShares,
        double expectedMeanSystems, double maxRelativeGasDrift)
    {
        Report(name, s);
        Assert.Multiple(() =>
        {
            foreach (PlanetaryWeatherKind kind in Enum.GetValues(typeof(PlanetaryWeatherKind)))
            {
                double actual = s.PresentShare[kind];
                if (expectedShares.TryGetValue(kind, out double expected))
                    Assert.That(actual, Is.EqualTo(expected).Within(ShareTolerance), $"{name}: share of days with {kind}");
                else
                    Assert.That(actual, Is.LessThan(AbsentMaxShare), $"{name}: {kind} should not appear");
            }

            Assert.That(s.MeanSystemCount, Is.EqualTo(expectedMeanSystems).Within(1.0), $"{name}: mean concurrent systems");
            Assert.That(s.EndPressureKpa, Is.EqualTo(s.StartPressureKpa).Within(s.StartPressureKpa * 0.01), $"{name}: pressure drift");

            foreach (var kv in s.StartFraction.Where(k => k.Value >= 0.01))
            {
                double drift = Math.Abs(s.EndFraction[kv.Key] - kv.Value) / kv.Value;
                Assert.That(drift, Is.LessThan(maxRelativeGasDrift), $"{name}: {kv.Key} drifted {drift:P2}");
            }
        });
    }

    // Baselines recorded 2026-12-08 (after the profile refactor, frost SmoothStep fix, seasons/daylight, and grid-driven spawning with merging).
    // Runs use no surface mask, so they cover chemistry, seasons and daylight but not geography.

    [Test]
    public void Earth_100Days_StaysWithinBaseline() => AssertBaseline("Earth", Run(Earth()),
        new()
        {
            [PlanetaryWeatherKind.ClearHigh] = 0.557,
            [PlanetaryWeatherKind.WaterCyclone] = 0.998,
            [PlanetaryWeatherKind.CryoFrostFront] = 0.515,
        },
        expectedMeanSystems: 5.37, maxRelativeGasDrift: 0.01);

    [Test]
    public void Ketha_100Days_StaysWithinBaseline() => AssertBaseline("Ketha", Run(Ketha()),
        new()
        {
            [PlanetaryWeatherKind.ClearHigh] = 0.36,
            [PlanetaryWeatherKind.SulfurHazeBank] = 0.677,
            [PlanetaryWeatherKind.AmmoniaCloudBelt] = 0.818,
            [PlanetaryWeatherKind.SulfideDustFront] = 0.843,
            [PlanetaryWeatherKind.CryoFrostFront] = 0.485,
            [PlanetaryWeatherKind.TholinSmog] = 0.757,
        },
        // Daytime tholin photolysis removes ~0.7% of the CH4 over 100 days with no geological resupply in this run.
        expectedMeanSystems: 6.33, maxRelativeGasDrift: 0.02);

    [Test]
    public void Terraforming_100Days_StaysWithinBaseline() => AssertBaseline("Terraforming", Run(Terraforming()),
        new()
        {
            [PlanetaryWeatherKind.ClearHigh] = 0.47,
            [PlanetaryWeatherKind.WaterCyclone] = 1.0,
            [PlanetaryWeatherKind.SulfurHazeBank] = 0.087,
            [PlanetaryWeatherKind.AmmoniaCloudBelt] = 0.058,
            [PlanetaryWeatherKind.CryoFrostFront] = 0.767,
        },
        expectedMeanSystems: 5.40, maxRelativeGasDrift: 0.01);

    [Test]
    public void Run_IsDeterministic()
    {
        var a = Run(Ketha());
        var b = Run(Ketha());
        Assert.That(b.PresentShare, Is.EqualTo(a.PresentShare));
        Assert.That(b.EndFraction, Is.EqualTo(a.EndFraction));
    }

    [Test, Explicit("Prints the measured 100-day statistics used to set the bands.")]
    public void Probe_PrintStatistics()
    {
        Report("Earth", Run(Earth()));
        Report("Ketha", Run(Ketha()));
        Report("Terraforming", Run(Terraforming()));
    }
}
