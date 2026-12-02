using System;
using NUnit.Framework;
using SolarWeb.Pneuma.Bench;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// The gate for skipping gas diffusion on faces between quiescent regions
  /// (<see cref="AtmosphereManager.SkipQuiescentFaces"/>), a candidate speedup for the costliest
  /// stage of the tick.
  ///
  /// Each case builds the same map twice, runs one manager with the skip off (the reference) and one
  /// with it on, applies identical disturbances to both, and compares where every gas ended up. The
  /// skip is acceptable only if every case stays inside the fidelity bar below.
  ///
  /// The cases are the ways "quiescent" can be true while gas is still moving. A region is quiescent
  /// when its pressure moved less than 0.001 kPa and its temperature less than 0.5 K for a few ticks,
  /// which is not the same as nothing crossing its faces:
  ///  - Counter-diffusion at equal pressure: two gases swapping places leave the pressure flat.
  ///  - Pumped circulation: at steady state a pump and its return path hold every pressure constant
  ///    while gas flows round the loop.
  ///  - A slow source: a tracer added below the pressure threshold never wakes its region.
  ///  - A settling map: the bench scenario's seeded pressure differences relaxing to equilibrium.
  /// </summary>
  [TestFixture]
  public class QuiescentFaceSkipTests
  {
    private const float TickSeconds = 4f / 60f;

    /// <summary>
    /// Fidelity bar, per gas: the share of that gas's total that ends up in a different region than
    /// in the reference run (sum over regions of |candidate - reference|, over the total).
    /// 0.1% is well under anything a player could read off a gas readout.
    /// </summary>
    private const double MaxGasMisplacedFraction = 1e-3;

    /// <summary>Fidelity bar for region gas temperature, K.</summary>
    private const double MaxTemperatureErrorK = 0.05;

    /// <summary>Gases holding less than this many micromoles map-wide are too sparse to compare.</summary>
    private const long MinComparableUMoles = 1_000_000;

    private bool prevSequential;

    [SetUp]
    public void SetUp()
    {
      // Sequential mode is deterministic, so the reference run is reproducible and any difference is
      // the skip's doing (asserted by Reference_IsDeterministic).
      prevSequential = AtmosphereManager.SequentialMode;
      AtmosphereManager.SequentialMode = true;
    }

    [TearDown]
    public void TearDown() => AtmosphereManager.SequentialMode = prevSequential;

    public enum Case { SettlingMap, CounterDiffusionAtEqualPressure, PumpedLoopWithTracer, SlowTracerSource }

    /// <summary>
    /// Without this, a difference between the two runs could be noise rather than the skip.
    /// Always runs; it is the harness's own guarantee.
    /// </summary>
    [Test]
    public void Reference_IsDeterministic([Values] Case scenario)
    {
      var a = Run(scenario, skip: false, out _);
      var b = Run(scenario, skip: false, out _);
      var cmp = Compare(a, b);
      Assert.That(cmp.WorstGasFraction, Is.EqualTo(0.0), $"{scenario}: reference run is not reproducible ({cmp})");
      Assert.That(cmp.WorstTemperatureK, Is.EqualTo(0.0), $"{scenario}: reference run is not reproducible ({cmp})");
    }

    /// <summary>
    /// The gate itself. Explicit while the skip is experimental, so the default suite stays green
    /// with a candidate that fails it; run with <c>dotnet test --filter Category=QuiescentSkipGate</c>.
    /// Drop Explicit once a skip criterion passes every case, so it cannot regress.
    /// </summary>
    [Test, Explicit("Gate for the experimental quiescent-face skip"), Category("QuiescentSkipGate")]
    public void SkipQuiescentFaces_MatchesReference([Values] Case scenario)
    {
      var reference = Run(scenario, skip: false, out _);
      var candidate = Run(scenario, skip: true, out double skippedShare);
      var cmp = Compare(reference, candidate);
      TestContext.WriteLine($"{scenario}: {cmp}; faces skipped on average {skippedShare:P1}");

      Assert.That(cmp.WorstGasFraction, Is.LessThanOrEqualTo(MaxGasMisplacedFraction),
          $"{scenario}: gas {cmp.WorstGas} misplaced by {cmp.WorstGasFraction:P3} of its total");
      Assert.That(cmp.WorstTemperatureK, Is.LessThanOrEqualTo(MaxTemperatureErrorK),
          $"{scenario}: temperature off by {cmp.WorstTemperatureK:F4} K in region {cmp.WorstTemperatureRegion}");
    }

    // ---------------------------------------------------------------------------------------------

    private sealed class Snapshot
    {
      public int GasCount, Regions, Stride;
      public long[] UMoles = Array.Empty<long>();   // [gas * Regions + region]
      public float[] TemperatureK = Array.Empty<float>();
    }

    private readonly struct Comparison
    {
      public readonly double WorstGasFraction; public readonly int WorstGas;
      public readonly double WorstTemperatureK; public readonly int WorstTemperatureRegion;
      public Comparison(double gf, int g, double t, int tr)
      { WorstGasFraction = gf; WorstGas = g; WorstTemperatureK = t; WorstTemperatureRegion = tr; }
      public override string ToString() =>
          $"worst gas misplacement {WorstGasFraction:P4} (gas {WorstGas}), worst temperature error {WorstTemperatureK:F4} K (region {WorstTemperatureRegion})";
    }

    private static Comparison Compare(Snapshot reference, Snapshot candidate)
    {
      double worstFrac = 0; int worstGas = -1;
      for (int g = 0; g < reference.GasCount; g++)
      {
        long total = 0; long misplaced = 0;
        for (int r = 0; r < reference.Regions; r++)
        {
          long a = reference.UMoles[g * reference.Regions + r];
          long b = candidate.UMoles[g * reference.Regions + r];
          total += a;
          misplaced += Math.Abs(a - b);
        }
        if (total < MinComparableUMoles) continue;
        double frac = (double)misplaced / total;
        if (frac > worstFrac) { worstFrac = frac; worstGas = g; }
      }

      double worstT = 0; int worstTr = -1;
      for (int r = 0; r < reference.Regions; r++)
      {
        double d = Math.Abs(reference.TemperatureK[r] - candidate.TemperatureK[r]);
        if (d > worstT) { worstT = d; worstTr = r; }
      }
      return new Comparison(worstFrac, worstGas, worstT, worstTr);
    }

    private static Snapshot Run(Case scenario, bool skip, out double skippedShare)
    {
      var spec = scenario == Case.SettlingMap
          ? ScenarioSpec.FromPreset(ScenarioPreset.Medium)              // plants and seeded pressures
          : new ScenarioSpec(scenario.ToString(), 50, 50, 16, 16, 29, 0, 0); // same grid, nothing else

      using var manager = BenchmarkScenarioBuilder.Create(spec);
      var grid = manager.State;
      manager.SkipQuiescentFaces = skip;

      const int Ticks = 1500; // 100 s of simulation, long past the regions' 5-tick hysteresis
      int tracer = 2; // CO2 in the bench gas set
      int sourceRegion = 0, pumpFace = -1;

      switch (scenario)
      {
        case Case.CounterDiffusionAtEqualPressure:
          // Left half 79/21 of gases 0/1, right half the reverse, everything else at the same
          // pressure and temperature: a composition gradient with no pressure gradient at all.
          SetUniform(grid, r => (r % 16) < 8 ? 0.79 : 0.21);
          break;

        case Case.PumpedLoopWithTracer:
          SetUniform(grid, _ => 0.79);
          pumpFace = FindInteriorFace(grid, 8 * 16 + 8);
          grid.RegionFaceBuffer.FaceActivePumpRate[pumpFace] = 200_000f; // µmol/s
          grid.RegionFaceBuffer.FaceFlowDirection[pumpFace] = 1;
          grid.RegionFaceBuffer.FaceMaxPumpPressureKpa[pumpFace] = 50f;
          sourceRegion = 8 * 16 + 4; // upstream of the pump, inside its loop
          break;

        case Case.SlowTracerSource:
          SetUniform(grid, _ => 0.79);
          sourceRegion = 8 * 16 + 8;
          break;
      }

      // Below the 0.001 kPa wake threshold for a ~24 m^3 region (~9,900 µmol), so the source alone
      // never makes its region active. About a quarter of a colonist's CO2 output.
      const long TracerPerTick = 2_000;
      bool injectTracer = scenario == Case.PumpedLoopWithTracer || scenario == Case.SlowTracerSource;

      long skippedFaceTicks = 0;
      int faces = grid.RegionFaceBuffer.TotalFaceCount;
      for (int t = 0; t < Ticks; t++)
      {
        if (injectTracer)
          grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(tracer, sourceRegion)] += TracerPerTick;

        manager.Tick(TickSeconds);

        if (skip) skippedFaceTicks += CountQuiescentFaces(grid);
      }
      skippedShare = skip && faces > 0 ? (double)skippedFaceTicks / ((long)faces * Ticks) : 0.0;

      int regions = grid.SimRegionCount;
      var snap = new Snapshot
      {
        GasCount = grid.GasCount, Regions = regions, Stride = grid.RegionStride,
        UMoles = new long[grid.GasCount * regions], TemperatureK = new float[regions],
      };
      for (int g = 0; g < grid.GasCount; g++)
        for (int r = 0; r < regions; r++)
          snap.UMoles[g * regions + r] = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)];
      for (int r = 0; r < regions; r++)
        snap.TemperatureK[r] = grid.RegionPhysicsBuffer.TemperatureK[r];
      return snap;
    }

    /// <summary>
    /// Every static region at 293.15 K and 101.325 kPa, holding only gases 0 and 1 in the given
    /// share of gas 0. Enclosing and internal-mass temperatures match, so no heat moves either.
    /// </summary>
    private static void SetUniform(AtmosphereGrid grid, Func<int, double> gas0Share)
    {
      const double T = 293.15, P = 101_325.0, R = 8.314462618;
      for (int r = 0; r < grid.SimRegionCount; r++)
      {
        double volume = grid.RegionPhysicsBuffer.RegionVolumes[r];
        long total = (long)(P * volume / (R * T) * 1e6);
        double share = gas0Share(r);
        for (int g = 0; g < grid.GasCount; g++)
          grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] =
              g == 0 ? (long)(total * share) : g == 1 ? total - (long)(total * share) : 0L;

        grid.RegionPhysicsBuffer.TemperatureK[r] = (float)T;
        grid.RegionPhysicsBuffer.EnclosingTemperatureK[r] = (float)T;
        grid.RegionPhysicsBuffer.InternalMassTemperatureK[r] = (float)T;
        grid.RecalculateRegionPressure(r);
      }
    }

    /// <summary>A face from <paramref name="region"/> to another static region.</summary>
    private static int FindInteriorFace(AtmosphereGrid grid, int region)
    {
      var fb = grid.RegionFaceBuffer;
      for (int f = 0; f < fb.TotalFaceCount; f++)
      {
        int a = fb.FaceRegionA[f], b = fb.FaceRegionB[f];
        if (a == region && b < grid.SimRegionCount) return f;
      }
      throw new InvalidOperationException($"No interior face from region {region}");
    }

    /// <summary>Faces the skip would have zeroed on the tick just run, for the report.</summary>
    private static int CountQuiescentFaces(AtmosphereGrid grid)
    {
      var fb = grid.RegionFaceBuffer;
      var active = grid.RegionStates.ActiveTicks;
      int sentinel = grid.SentinelRegionIndex, n = 0;
      for (int f = 0; f < fb.TotalFaceCount; f++)
      {
        int a = fb.FaceRegionA[f], b = fb.FaceRegionB[f];
        if (a != sentinel && b != sentinel && active[a] == 0 && active[b] == 0) n++;
      }
      return n;
    }
  }
}
