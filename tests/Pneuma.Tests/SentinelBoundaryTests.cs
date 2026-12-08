using NUnit.Framework;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simulation;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Covers the sentinel — the pseudo-region standing in for the outdoors — as a mass boundary.
  ///
  /// This was a total coverage gap: no test anywhere exercised gas mass across a sentinel face,
  /// which is precisely why a per-species asymmetry there silently drained rooms in play without
  /// any suite going red. The sentinel is an open boundary, so gas crossing it is genuinely
  /// created or destroyed; the invariant is not "mass never changes" but "every micromole that
  /// leaves is accounted for in RegionGasComposition.BoundaryFluxUMoles".
  ///
  /// The model these tests pin down: the outdoors is an INFINITE reservoir at fixed intensive
  /// state. Its density and composition are real and drive fluxes; its one-cell mole count is
  /// inventory, not capacity, and must never act as a rate limiter. See ThermalMath.LimitingMoles.
  /// </summary>
  [TestFixture]
  public class SentinelBoundaryTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int RegionA = 0;

    private const float AmbientKpa = 101.325f;
    private const float StartTempK = 293.15f;
    private const float GameTickSeconds = 4f / 60f;

    // ------------------------------------------------------------------ LimitingMoles

    [Test]
    public void LimitingMoles_PicksTheFiniteSide()
    {
      // The whole point: an unbounded reservoir cannot overshoot, so it must never set the scale.
      Assert.AreEqual(500f, ThermalMath.LimitingMoles(1000f, 500f, false, false),
          "Two finite regions: the smaller one still limits.");
      Assert.AreEqual(1000f, ThermalMath.LimitingMoles(1000f, 5f, false, true),
          "B is the outdoors: A must set the scale even though B holds less.");
      Assert.AreEqual(1000f, ThermalMath.LimitingMoles(5f, 1000f, true, false),
          "A is the outdoors: B must set the scale even though A holds less.");
      Assert.AreEqual(0f, ThermalMath.LimitingMoles(5f, 5f, true, true),
          "Outdoors on both sides is a tombstoned face and must carry no flux.");
    }

    [Test]
    public void LimitingMoles_IsIndependentOfAmbientPressure()
    {
      // The defect this replaces: the sentinel's inventory scales with ambient pressure, so using
      // it as the limiter made exchange with the outdoors ~10x slower on a terrestrial map and
      // ~10^5 slower against vacuum, for no physical reason.
      float roomMoles = 1.04e9f;
      float atSeaLevel = ThermalMath.LimitingMoles(roomMoles, 1.04e8f, false, true);
      float atVacuum = ThermalMath.LimitingMoles(roomMoles, 1.1e4f, false, true);

      Assert.AreEqual(atSeaLevel, atVacuum,
          "The limit must depend on the room, not on how much gas the outdoors happens to hold.");
    }

    // ------------------------------------------------------------------ DestinationHeadroom

    [Test]
    public void DestinationHeadroom_StopsAtTarget()
    {
      float invVolConst = AtmosphereConstantsInvVol();

      float belowTarget = ThermalMath.DestinationHeadroomUMoles(
          targetKpa: AmbientKpa, destKpa: 50f, invVolConst, StartTempK, sourceFrac: 1f, destFaceCount: 1);
      float atTarget = ThermalMath.DestinationHeadroomUMoles(
          targetKpa: AmbientKpa, destKpa: AmbientKpa, invVolConst, StartTempK, sourceFrac: 1f, destFaceCount: 1);
      float aboveTarget = ThermalMath.DestinationHeadroomUMoles(
          targetKpa: AmbientKpa, destKpa: 150f, invVolConst, StartTempK, sourceFrac: 1f, destFaceCount: 1);

      Assert.Greater(belowTarget, 0f, "A depressurized room must be allowed to refill.");
      Assert.AreEqual(0f, atTarget, "At ambient there is no headroom left, so no inflow.");
      Assert.AreEqual(0f, aboveTarget, "Above ambient the outdoors must not push more gas in.");
    }

    [Test]
    public void DestinationHeadroom_SharesBudgetAcrossFaces()
    {
      float invVolConst = AtmosphereConstantsInvVol();

      float oneFace = ThermalMath.DestinationHeadroomUMoles(
          AmbientKpa, 0f, invVolConst, StartTempK, 1f, destFaceCount: 1);
      float fourFaces = ThermalMath.DestinationHeadroomUMoles(
          AmbientKpa, 0f, invVolConst, StartTempK, 1f, destFaceCount: 4);

      Assert.AreEqual(oneFace / 4f, fourFaces, oneFace * 1e-4f,
          "N faces feeding one region must share the equilibration budget, not multiply it.");
    }

    // ------------------------------------------------------------------ boundary accounting

    [Test]
    public void BoundaryFlux_AccountsForEveryMicromoleThatLeaves()
    {
      // The regression guard for "rooms are losing gas to nowhere". A vented room legitimately
      // loses mass, but the amount lost must equal the amount booked at the boundary — exactly,
      // in integers. Any per-species asymmetry in the transport pipeline shows up as a mismatch.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        OpenRegionToOutdoors(grid, RegionA);
        PressurizeRegion(grid, RegionA, totalUMoles: 4_000_000_000L);

        long before = SumRegionMoles(grid, RegionA);

        long boundaryTotal = 0;
        for (int i = 0; i < 200; i++)
        {
          manager.Tick(GameTickSeconds);
          boundaryTotal += SumBoundaryFlux(grid);
        }

        long after = SumRegionMoles(grid, RegionA);

        Assert.AreEqual(before + boundaryTotal, after,
            $"Every micromole leaving through the open boundary must be booked. " +
            $"before={before} boundary={boundaryTotal} after={after} " +
            $"drift={after - before - boundaryTotal}.");
      }
    }

    [Test]
    public void OutdoorEmission_IsPositiveWhenGasLeaves_AndDrainsOnce()
    {
      // The planetary atmosphere model reads this ledger: a room venting to the outdoors must
      // register as a positive emission equal to the mass it lost, and draining must reset it.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        OpenRegionToOutdoors(grid, RegionA);
        PressurizeRegion(grid, RegionA, totalUMoles: 4_000_000_000L);
        long before = SumRegionMoles(grid, RegionA);

        for (int i = 0; i < 200; i++) manager.Tick(GameTickSeconds);

        long lost = before - SumRegionMoles(grid, RegionA);
        var drained = new long[grid.GasCount];
        manager.DrainOutdoorFlux(drained);
        long emitted = 0;
        foreach (long v in drained) emitted += v;

        Assert.That(lost, Is.GreaterThan(0), "The over-pressured room must vent.");
        Assert.That(emitted, Is.EqualTo(lost), "Outdoor emission must equal the mass the room lost.");

        manager.DrainOutdoorFlux(drained);
        long again = 0;
        foreach (long v in drained) again += v;
        Assert.That(again, Is.EqualTo(0), "Draining must reset the accumulator.");
      }
    }

    [Test]
    public void Boundary_AtEquilibrium_DoesNotDrain()
    {
      // A room already matching the outdoors in composition, temperature and pressure must be
      // exactly static. This is the shape of the bug that shipped: a per-species condition at the
      // boundary left the sum over species uncancelled, so a room at equilibrium still bled gas.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        OpenRegionToOutdoors(grid, RegionA);
        MatchRegionToAmbient(grid, RegionA);

        long before = SumRegionMoles(grid, RegionA);

        for (int i = 0; i < 400; i++) manager.Tick(GameTickSeconds);

        long after = SumRegionMoles(grid, RegionA);
        long drift = after - before;

        // A tolerance here would be a place for a leak to hide, but integer rounding of a genuinely
        // zero gradient can still tick a micromole either way per species per face. Bound it to
        // something that cannot accumulate into a visible loss over a play session.
        Assert.LessOrEqual(System.Math.Abs(drift), 400L,
            $"A room at equilibrium with the outdoors must not drain. drift={drift} uMol " +
            $"over 400 ticks (before={before}, after={after}).");
      }
    }

    [Test]
    public void Refill_ApproachesAmbient_AndStopsThere()
    {
      // Destination-limited refill: the room fills toward ambient and settles, rather than being
      // metered by whatever the sentinel's fictional one-cell inventory happened to be.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        OpenRegionToOutdoors(grid, RegionA);
        PressurizeRegion(grid, RegionA, totalUMoles: 0L);

        for (int i = 0; i < 600; i++) manager.Tick(GameTickSeconds);

        float pressure = grid.RegionGasComposition.PressureKpa[RegionA];

        Assert.Greater(pressure, AmbientKpa * 0.5f,
            $"A room open to the outdoors should refill substantially. Got {pressure:F2} kPa.");
        Assert.Less(pressure, AmbientKpa * 1.25f,
            $"Refill must converge on ambient, not overshoot it. Got {pressure:F2} kPa.");
      }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>InvVolConst for one 2.5 m^3 cell, matching what SyncAndPrecomputeRegions writes.</summary>
    private static float AtmosphereConstantsInvVol() => 8.314462618f / 2.5f;

    private static long SumRegionMoles(AtmosphereGrid grid, int region)
    {
      long total = 0;
      for (int g = 0; g < grid.GasCount; g++)
        total += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, region)];
      return total;
    }

    private static long SumBoundaryFlux(AtmosphereGrid grid)
    {
      var boundary = grid.RegionGasComposition.BoundaryFluxUMoles;
      if (!boundary.IsCreated) return 0;

      long total = 0;
      for (int g = 0; g < boundary.Length; g++) total += boundary[g];
      return total;
    }

    /// <summary>Repoints face 0 at the sentinel and makes it fully gas-permeable.</summary>
    private static void OpenRegionToOutdoors(AtmosphereGrid grid, int region)
    {
      var faces = grid.RegionFaceBuffer;
      faces.FaceRegionA[0] = region;
      faces.FaceRegionB[0] = grid.SentinelRegionIndex;
      faces.FaceGasPermeability[0] = 2.5f;
      faces.FaceSurfaceArea[0] = 2.5f;
      faces.FaceFlowDirection[0] = 0;
      faces.FaceRegulatorKpa[0] = -1f;
      faces.FaceActivePumpRate[0] = 0f;
      faces.MinCollisionDiameter[0] = 0f;
      faces.MaxCollisionDiameter[0] = float.MaxValue;
    }

    private static void PressurizeRegion(AtmosphereGrid grid, int region, long totalUMoles)
    {
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, region)] = (long)(totalUMoles * 0.79);
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, region)] = (long)(totalUMoles * 0.21);
      grid.RecalculateRegionPressure(region);
    }

    /// <summary>Copies the sentinel's exact composition and temperature into a region.</summary>
    private static void MatchRegionToAmbient(AtmosphereGrid grid, int region)
    {
      int sentinel = grid.SentinelRegionIndex;
      float volumeRatio = grid.RegionPhysicsBuffer.RegionVolumes[region] / 2.5f;

      for (int g = 0; g < grid.GasCount; g++)
      {
        long ambient = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, sentinel)];
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, region)] =
            (long)(ambient * volumeRatio);
      }

      grid.RegionPhysicsBuffer.TemperatureK[region] =
          grid.RegionPhysicsBuffer.TemperatureK[sentinel];
      grid.RecalculateRegionPressure(region);
    }
  }
}
