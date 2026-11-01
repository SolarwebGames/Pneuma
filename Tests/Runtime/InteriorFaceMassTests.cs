using NUnit.Framework;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Covers mass conservation across an INTERIOR face — one joining two regions of the same room.
  ///
  /// `ComputeRegionGasDiffusion` runs IJobParallelFor over gases, and is mass-neutral only as a sum:
  /// at any face `sum_g(fracA_g - fracB_g) = 1 - 1 = 0`. Every rate must therefore be a common
  /// multiple of `(fracA - fracB)`, so a per-gas condition anywhere in the pipeline breaks the
  /// cancellation and the face acquires a net mass flux.
  ///
  /// Two clamps used to pick their scale from whichever side was the *source*, chosen per gas by the
  /// sign of that gas's own flux. Gases moving A->B were divided by `faceCount(A)` and gases moving
  /// B->A by `faceCount(B)`, so regions of different shape inside one room pumped mass across the
  /// face forever. Nothing exercised this: it needs a composition gradient across an interior face,
  /// which in play only appears once a pawn has been breathing in the room, and it stayed dormant
  /// until the convective-mixing term grew large enough to make the clamp bind at every open face.
  ///
  /// The default two-region sim is already the right shape — both regions carry `RoomID = 1` and are
  /// joined by a single permeable face.
  /// </summary>
  [TestFixture]
  public class InteriorFaceMassTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int RegionA = 0;
    private const int RegionB = 1;

    private const float AmbientKpa = 101.325f;
    private const float StartTempK = 293.15f;
    private const float GameTickSeconds = 4f / 60f;

    private const long RoomMolesPerRegion = 2_000_000_000L;

    [Test]
    public void InteriorFace_WithCompositionGradient_ConservesRoomMass()
    {
      // The direct regression guard. Different face counts are the trigger: they are what made the
      // two clamp scales disagree between gases flowing one way and gases flowing the other.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        GiveRegionsDifferentFaceCounts(grid);

        // Same total moles on both sides, different composition — a pressure-neutral gradient, so
        // only the fraction-driven terms can move anything.
        SeedRegion(grid, RegionA, RoomMolesPerRegion, n2Fraction: 0.79);
        SeedRegion(grid, RegionB, RoomMolesPerRegion, n2Fraction: 0.50);

        long before = SumRoomMoles(grid);

        for (int i = 0; i < 200; i++) manager.Tick(GameTickSeconds);

        long after = SumRoomMoles(grid);

        Assert.AreEqual(before, after,
            $"An interior face must relocate gas, never create or destroy it. " +
            $"before={before} after={after} drift={after - before} uMol.");
      }
    }

    [Test]
    public void InteriorFace_WithClampBinding_StillConservesRoomMass()
    {
      // The regime the convective term actually put every open face into: a gradient steep enough
      // that gradEquilLimit binds on every gas, every tick. Conservation must survive the clamp,
      // not merely survive its absence.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        GiveRegionsDifferentFaceCounts(grid);

        // Effectively pure N2 against effectively pure O2 — the steepest gradient two gases allow.
        SeedRegion(grid, RegionA, RoomMolesPerRegion, n2Fraction: 0.999);
        SeedRegion(grid, RegionB, RoomMolesPerRegion, n2Fraction: 0.001);

        long before = SumRoomMoles(grid);

        for (int i = 0; i < 200; i++) manager.Tick(GameTickSeconds);

        long after = SumRoomMoles(grid);

        Assert.AreEqual(before, after,
            $"Conservation must hold while the stability clamp is binding. " +
            $"before={before} after={after} drift={after - before} uMol.");

        // Guards the test itself: if the gradient equalized instantly the clamp never bound and the
        // assertion above proved nothing about the clamped path.
        double fracA = (double)grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)]
                     / grid.RegionGasComposition.TotalUMoles[RegionA];
        double fracB = (double)grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)]
                     / grid.RegionGasComposition.TotalUMoles[RegionB];
        Assert.Greater(System.Math.Abs(fracA - fracB), 1e-4,
            "The gradient equalized completely, so the clamped regime was never exercised.");
      }
    }

    [Test]
    public void PawnShapedGradient_DoesNotSinkRoomMass()
    {
      // End-to-end shape of the reported bug: a pawn shifts one region's composition, leaves, and
      // the room goes on losing gas. Nothing crosses a boundary here, so room total must be flat.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        GiveRegionsDifferentFaceCounts(grid);

        // Region A as a pawn leaves it: depleted in O2 relative to its neighbour.
        SeedRegion(grid, RegionA, RoomMolesPerRegion, n2Fraction: 0.88);
        SeedRegion(grid, RegionB, RoomMolesPerRegion, n2Fraction: 0.79);

        long before = SumRoomMoles(grid);

        for (int i = 0; i < 600; i++) manager.Tick(GameTickSeconds);

        long after = SumRoomMoles(grid);

        Assert.AreEqual(before, after,
            $"A sealed room must not lose gas to an interior gradient. " +
            $"before={before} after={after} drift={after - before} uMol.");
        Assert.AreEqual(0L, SumBoundaryFlux(grid),
            "No face touches the sentinel here, so nothing may be booked at the boundary.");
      }
    }

    [Test]
    public void SealedFace_IgnoresWind()
    {
      // Wind used to skip the permeability gate that pressure-driven flow goes through: only
      // FaceLimitedVel was scaled by permeability, while FaceAggregator accumulates wind exposure
      // for every contributing cell however sealed it is. An intact wall advected gas.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, StartTempK, AmbientKpa))
      {
        var faces = grid.RegionFaceBuffer;
        faces.FaceGasPermeability[0] = 0f;
        faces.FaceWindExposureX[0] = 1f;
        faces.FaceWindExposureZ[0] = 0f;

        manager.WindVelocity = new float2(20f, 0f);

        // A gradient in both composition and pressure, so anything that does leak shows up.
        SeedRegion(grid, RegionA, RoomMolesPerRegion * 2, n2Fraction: 0.79);
        SeedRegion(grid, RegionB, RoomMolesPerRegion, n2Fraction: 0.50);

        long beforeA = SumRegionMoles(grid, RegionA);
        long beforeB = SumRegionMoles(grid, RegionB);

        for (int i = 0; i < 200; i++) manager.Tick(GameTickSeconds);

        Assert.AreEqual(beforeA, SumRegionMoles(grid, RegionA),
            "A sealed face must pass nothing, however hard the wind blows on it.");
        Assert.AreEqual(beforeB, SumRegionMoles(grid, RegionB),
            "A sealed face must pass nothing, however hard the wind blows on it.");
      }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Makes the two regions disagree on face count, which is what turns the per-gas source
    /// selection into a net mass flux. Regions of different shape inside one room differ this way
    /// naturally; the two-cell test sim does not, so it has to be arranged.
    /// </summary>
    private static void GiveRegionsDifferentFaceCounts(AtmosphereGrid grid)
    {
      grid.RegionFaceBuffer.RegionFaceCounts[RegionA] = 1;
      grid.RegionFaceBuffer.RegionFaceCounts[RegionB] = 4;
    }

    private static void SeedRegion(AtmosphereGrid grid, int region, long totalUMoles, double n2Fraction)
    {
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, region)] = (long)(totalUMoles * n2Fraction);
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, region)] = (long)(totalUMoles * (1.0 - n2Fraction));
      grid.RecalculateRegionPressure(region);
    }

    private static long SumRegionMoles(AtmosphereGrid grid, int region)
    {
      long total = 0;
      for (int g = 0; g < grid.GasCount; g++)
        total += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, region)];
      return total;
    }

    private static long SumRoomMoles(AtmosphereGrid grid)
      => SumRegionMoles(grid, RegionA) + SumRegionMoles(grid, RegionB);

    private static long SumBoundaryFlux(AtmosphereGrid grid)
    {
      var boundary = grid.RegionGasComposition.BoundaryFluxUMoles;
      if (!boundary.IsCreated) return 0;

      long total = 0;
      for (int g = 0; g < boundary.Length; g++) total += boundary[g];
      return total;
    }
  }
}
