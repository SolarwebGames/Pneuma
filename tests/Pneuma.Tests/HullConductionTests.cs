using NUnit.Framework;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simulation;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Covers conduction across a face through solid structure.
  ///
  /// Conduction runs shell to shell: a wall or roof carries heat between the structural shells on
  /// either side, and each side's gas reaches its shell only through a surface film. Toward the
  /// outdoors an outdoor film sits in series and vanishes with outdoor pressure, so against vacuum a
  /// roof or wall conducts nothing and only radiates. Floors are exempt because they rest on terrain,
  /// which genuinely conducts; a floor over space gets zero conductance from its Space layer instead.
  ///
  /// A vessel face (a pipe run or tank) couples the vessel's shell to the surrounding room's GAS.
  /// </summary>
  [TestFixture]
  public class HullConductionTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int RegionA = 0;
    private const int RegionB = 1;

    private const float AmbientKpa = 101.325f;
    private const float VacuumKpa = 0.0001f;
    // Heat flows on the game clock: one sim second carries ThermalMath.PhysicalSecondsPerSimSecond
    // physical seconds of W-based transfer, so expected joules scale by that factor.
    private const float GameTickSeconds = 4f / 60f;

    /// <summary>Solid conductance of the test face, W/K.</summary>
    private const float FaceConductance = 100f;
    private const float FaceArea = 2.5f;

    /// <summary>Large enough that no equilibrium clamp can engage within one tick.</summary>
    private const float HeavyShellJK = 1e7f;

    // ------------------------------------------------------------------ outdoors

    [Test]
    public void ShellConduction_RoofAgainstVacuum_CarriesNothing()
    {
      // A roof conducts only as far as its own skin; with no gas outside there is no film to carry the
      // heat on, and the whole path is zero. This used to conduct into space at full solid rate.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 100f, pressureKpa: VacuumKpa))
      {
        int sentinel = grid.SentinelRegionIndex;
        float flux = RunSolidFace(manager, grid, RegionA, sentinel, ThermalMath.RoofFaceType,
                                  tA: 400f, tB: 100f, sentinelKpa: VacuumKpa);

        float unthrottled = FaceConductance * 300f * GameTickSeconds * ThermalMath.PhysicalSecondsPerSimSecond;
        Assert.Less(System.Math.Abs(flux), unthrottled * 1e-4f,
            $"A roof facing vacuum must not conduct into it. Observed {flux:F5} J against an unthrottled {unthrottled:F1} J.");
      }
    }

    [Test]
    public void ShellConduction_RoofAgainstAtmosphere_HasOutdoorFilmInSeries()
    {
      // Terrestrially the heat still has to leave on the outdoor film: G = solid ⊕ (h·A).
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 100f, pressureKpa: AmbientKpa))
      {
        int sentinel = grid.SentinelRegionIndex;
        float flux = RunSolidFace(manager, grid, RegionA, sentinel, ThermalMath.RoofFaceType,
                                  tA: 400f, tB: 100f, sentinelKpa: AmbientKpa);

        float film = ThermalMath.OutdoorFilmCoefficientWm2K * FaceArea;
        float series = FaceConductance * film / (FaceConductance + film);
        float expected = series * 300f * GameTickSeconds * ThermalMath.PhysicalSecondsPerSimSecond;

        Assert.AreEqual(expected, flux, expected * 0.01f,
            "A roof facing a full atmosphere conducts through its solid and the outdoor film in series.");
      }
    }

    [Test]
    public void ShellConduction_FloorAgainstVacuum_KeepsGroundContact()
    {
      // A floor's far side is terrain, not air: an airless moon's regolith still conducts.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 100f, pressureKpa: VacuumKpa))
      {
        int sentinel = grid.SentinelRegionIndex;
        float flux = RunSolidFace(manager, grid, RegionA, sentinel, ThermalMath.FloorFaceType,
                                  tA: 400f, tB: 100f, sentinelKpa: VacuumKpa);

        float expected = FaceConductance * 300f * GameTickSeconds * ThermalMath.PhysicalSecondsPerSimSecond;
        Assert.AreEqual(expected, flux, expected * 0.01f,
            "A floor against a vacuum sentinel keeps its terrain conduction.");
      }
    }

    // ------------------------------------------------------------------ between regions

    [Test]
    public void ShellConduction_BetweenRooms_IsTheSolidConductanceAlone()
    {
      // Inside, a wall joins two shells directly. No film and no fudge factor sits in the path.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 300f, pressureKpa: AmbientKpa))
      {
        float flux = RunSolidFace(manager, grid, RegionA, RegionB, 0,
                                  tA: 400f, tB: 300f, sentinelKpa: AmbientKpa, shellOnB: true);

        float expected = FaceConductance * 100f * GameTickSeconds * ThermalMath.PhysicalSecondsPerSimSecond;
        Assert.AreEqual(expected, flux, expected * 0.01f,
            "Conduction between two rooms' shells is the wall's solid conductance.");
      }
    }

    [Test]
    public void VesselFace_CouplesVesselShellToRoomGas()
    {
      // The room side of a vessel face is its air, not its walls. The room's shell is deliberately at a
      // different temperature from its gas, so the test can tell which one the face read.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 300f, pressureKpa: AmbientKpa))
      {
        PressurizeRegion(grid, RegionB, totalUMoles: 4_000_000_000L);

        var phys = grid.RegionPhysicsBuffer;
        phys.EnclosingThermalCapacity[RegionB] = HeavyShellJK;
        phys.EnclosingTemperatureK[RegionB] = 350f;

        float flux = RunSolidFace(manager, grid, RegionA, RegionB, ThermalMath.VesselFaceType,
                                  tA: 400f, tB: 300f, sentinelKpa: AmbientKpa);

        float expected = FaceConductance * 100f * GameTickSeconds * ThermalMath.PhysicalSecondsPerSimSecond;
        Assert.AreEqual(expected, flux, expected * 0.01f,
            $"A vessel wall exchanges with the room's gas (ΔT 100 K), not its shell (ΔT 50 K). Observed {flux:F1} J.");
      }
    }

    // ------------------------------------------------------------------ mass vs. heat

    [Test]
    public void SealedRoom_CoolsWithoutLosingMoles()
    {
      // Separates the thermal path from the mass path, which is the confusion that started this:
      // a cooling room loses pressure through P = nRT/V with no gas going anywhere. A sealed room
      // must therefore be able to cool hard and still hold every micromole it started with.
      AtmosphereGrid grid;
      // Ambient is the cold side here, not just the sentinel's current buffer value: this test
      // runs the full tick, which re-syncs the sentinel from the environment each step.
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 2.7f, pressureKpa: VacuumKpa))
      {
        int sentinel = grid.SentinelRegionIndex;
        SealedFace(grid, RegionA, sentinel, ThermalMath.RoofFaceType);
        // Radiation is the only path to vacuum, so this is what does the cooling.
        grid.RegionFaceBuffer.FaceRadiativeConductivity[0] = 0.35f;

        PressurizeRegion(grid, RegionA, totalUMoles: 4_000_000_000L);
        grid.RegionPhysicsBuffer.TemperatureK[RegionA] = 293.15f;
        // PressurizeRegion derives pressure from P = nRT/V at the temperature in force when it runs,
        // i.e. the 2.7 K the sim was built at. Without recomputing after warming the room to 293 K,
        // pressureBefore is a stale 36 kPa while the first tick resyncs it to ~3900 kPa - so the
        // "pressure falls" assertion saw a 100x rise and failed for a reason unrelated to cooling.
        grid.RecalculateRegionPressure(RegionA);

        long molesBefore = SumRegionMoles(grid, RegionA);
        float tempBefore = grid.RegionPhysicsBuffer.TemperatureK[RegionA];
        float pressureBefore = grid.RegionGasComposition.PressureKpa[RegionA];

        for (int i = 0; i < 400; i++) manager.Tick(GameTickSeconds);

        long molesAfter = SumRegionMoles(grid, RegionA);
        float tempAfter = grid.RegionPhysicsBuffer.TemperatureK[RegionA];
        float pressureAfter = grid.RegionGasComposition.PressureKpa[RegionA];

        Assert.Less(tempAfter, tempBefore,
            "A sealed room facing space must still cool — by radiation.");
        Assert.AreEqual(molesBefore, molesAfter,
            $"A sealed face moves no mass. before={molesBefore} after={molesAfter} " +
            $"drift={molesAfter - molesBefore} uMol.");
        Assert.AreEqual(0L, SumBoundaryFlux(grid),
            "Nothing crossed the boundary, so nothing should have been booked at it.");
        Assert.Less(pressureAfter, pressureBefore,
            "Pressure still falls, purely from cooling — the symptom that read as a leak.");
      }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Repoints face 0 at the given pair as an airtight, purely conductive face of the given type.
    /// Permeability is zero so nothing convects or diffuses.
    /// </summary>
    private static void SealedFace(AtmosphereGrid grid, int regionA, int regionB, byte faceType)
    {
      var faces = grid.RegionFaceBuffer;
      faces.FaceRegionA[0] = regionA;
      faces.FaceRegionB[0] = regionB;
      faces.FaceType[0] = faceType;
      faces.FaceThermalConductivity[0] = FaceConductance;
      faces.FaceRadiativeConductivity[0] = 0f;
      faces.FaceSurfaceArea[0] = FaceArea;
      faces.FaceGasPermeability[0] = 0f;
      faces.FaceFlowDirection[0] = 0;
      faces.FaceActivePumpRate[0] = 0f;
      faces.FaceRegulatorKpa[0] = -1f;
      faces.MinCollisionDiameter[0] = 0f;
      faces.MaxCollisionDiameter[0] = float.MaxValue;
    }

    /// <summary>
    /// Runs the solid-conduction pass over face 0 and returns the flux it computed, positive from A to B.
    /// Region A always has a heavy shell at <paramref name="tA"/>; region B's shell is set likewise when
    /// <paramref name="shellOnB"/>, and otherwise B's gas is at <paramref name="tB"/>.
    /// </summary>
    private static float RunSolidFace(AtmosphereManager manager, AtmosphereGrid grid, int regionA, int regionB,
                                      byte faceType, float tA, float tB, float sentinelKpa, bool shellOnB = false)
    {
      SealedFace(grid, regionA, regionB, faceType);

      var phys = grid.RegionPhysicsBuffer;
      int sentinel = grid.SentinelRegionIndex;

      phys.EnclosingThermalCapacity[regionA] = HeavyShellJK;
      phys.EnclosingTemperatureK[regionA] = tA;

      if (regionB == sentinel)
      {
        phys.TemperatureK[sentinel] = tB;
        phys.EnclosingTemperatureK[sentinel] = tB;
      }
      else
      {
        phys.TemperatureK[regionB] = tB;
        if (shellOnB)
        {
          phys.EnclosingThermalCapacity[regionB] = HeavyShellJK;
          phys.EnclosingTemperatureK[regionB] = tB;
        }
      }

      grid.RegionGasComposition.PressureKpa[regionA] = AmbientKpa;
      if (regionB != sentinel) grid.RegionGasComposition.PressureKpa[regionB] = AmbientKpa;
      grid.RegionGasComposition.PressureKpa[sentinel] = sentinelKpa;

      manager.RegionDiffusion.DoSolidThermalFlux(GameTickSeconds).Complete();

      return grid.RegionFaceBuffer.EnclosingFaceThermalFlux[0];
    }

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

    private static void PressurizeRegion(AtmosphereGrid grid, int region, long totalUMoles)
    {
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, region)] = (long)(totalUMoles * 0.79);
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, region)] = (long)(totalUMoles * 0.21);
      grid.RegionGasComposition.TotalUMoles[region] = totalUMoles;
      grid.RecalculateRegionPressure(region);
    }
  }
}
