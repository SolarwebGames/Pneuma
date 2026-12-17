using System;
using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Jobs.Diffusion;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simulation;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Heat leaving a station must obey the physics it claims to: Stefan–Boltzmann radiation from real
  /// surfaces at a true emissivity, energy conserved between every node it passes through, and no
  /// path that deletes heat. Each test asserts against an analytic expectation.
  ///
  /// Topology used by the radiation tests (<see cref="TestSimulationHelper.CreateTwoRegionSim"/> with
  /// one extra face on region 1): face 0 joins regions 0 and 1, face 1 joins region 1 to the
  /// sentinel. A test configures the faces it needs and seals the rest.
  /// </summary>
  [TestFixture]
  public class RadiatorAndVacuumHeatTests
  {
    private const float VacuumKpa = 0.0001f;
    private const float AtmosphereKpa = 101.325f;
    // Heat flows on the game clock: expected joules carry ThermalMath.PhysicalSecondsPerSimSecond.
    private const float TimeStep = 4f / 60f;
    private const float StefanBoltzmann = 5.670374419e-8f;
    private const float SkyK = 2.7f;

    private const int RoomRegion = 0;
    private const int VesselRegion = 1;
    private const int RoomToVesselFace = 0;
    private const int VesselToSpaceFace = 1;

    // ── Radiation law ─────────────────────────────────────────────────────────────────────────

    [Test]
    public void VesselRadiation_MatchesStefanBoltzmann()
    {
      float flux = VesselRadiationJoules(emissivity: 0.9f, areaM2: 60f, shellK: 300f);
      float expected = 0.9f * StefanBoltzmann * 60f * (Pow4(300f) - Pow4(SkyK)) * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
      Assert.AreEqual(expected, flux, expected * 0.01f, "A vessel wall radiates ε·σ·A·(T⁴ − T_sky⁴) per second.");
    }

    [Test]
    public void Radiation_IsLinearInEmissivityAndArea()
    {
      float baseline = VesselRadiationJoules(0.45f, 30f, 300f);
      Assert.AreEqual(2f * baseline, VesselRadiationJoules(0.9f, 30f, 300f), baseline * 1e-3f, "Doubling emissivity doubles radiation.");
      Assert.AreEqual(2f * baseline, VesselRadiationJoules(0.45f, 60f, 300f), baseline * 1e-3f, "Doubling area doubles radiation.");
    }

    [Test]
    public void Radiation_FollowsFourthPower()
    {
      float at400 = VesselRadiationJoules(0.9f, 10f, 400f);
      float at300 = VesselRadiationJoules(0.9f, 10f, 300f);
      float expectedRatio = (Pow4(400f) - Pow4(SkyK)) / (Pow4(300f) - Pow4(SkyK));
      Assert.AreEqual(expectedRatio, at400 / at300, expectedRatio * 1e-3f, "Radiated power goes as T⁴.");
    }

    [Test]
    public void Radiation_ZeroAgainstSinkAtSameTemperature()
    {
      float flux = VesselRadiationJoules(0.9f, 60f, 250f, skyK: 250f);
      Assert.AreEqual(0f, flux, 1e-3f, "A surface at the sink's temperature radiates no net heat.");
    }

    [Test]
    public void VesselFilm_InVacuum_CarriesNothing()
    {
      float inAir = VesselFilmJoules(sentinelKpa: AtmosphereKpa);
      float inVacuum = VesselFilmJoules(sentinelKpa: VacuumKpa);
      Assert.Greater(inAir, 0f, "Sanity: the fin film conducts at one atmosphere.");
      Assert.Less(Math.Abs(inVacuum), inAir * 1e-4f, "A fin film has no gas to conduct into in vacuum; only radiation can act.");
    }

    // ── Energy conservation and the second law ────────────────────────────────────────────────

    [Test]
    public void TwoShellRadiation_ConservesEnergy()
    {
      using var manager = TestSimulationHelper.CreateTwoRegionSim(out var grid, tempK: 300f, pressureKpa: VacuumKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(grid);
      SetFace(grid, RoomToVesselFace, RoomRegion, VesselRegion, faceType: 0, conductance: 0f, emissivity: 0.9f, areaM2: 10f);
      TestSimulationHelper.PrimeRegionActivity(manager);

      var phys = grid.RegionPhysicsBuffer;
      const float cap = 1e5f;
      phys.EnclosingThermalCapacity[0] = cap; phys.EnclosingThermalCapacity[1] = cap;
      phys.EnclosingTemperatureK[0] = 360f; phys.EnclosingTemperatureK[1] = 280f;
      double e0 = cap * (360.0 + 280.0);

      for (int step = 0; step < 400; step++)
      {
        manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();
        float hot = phys.EnclosingTemperatureK[0], cold = phys.EnclosingTemperatureK[1];
        Assert.GreaterOrEqual(hot + 1e-3f, cold, $"Step {step}: heat must never drive the colder shell above the hotter one.");
      }

      double e1 = cap * ((double)phys.EnclosingTemperatureK[0] + phys.EnclosingTemperatureK[1]);
      Assert.AreEqual(e0, e1, e0 * 1e-5, "Radiation between two shells moves energy; it must not create or destroy it.");
      Assert.Less(phys.EnclosingTemperatureK[0], 360f, "The hot shell cools.");
      Assert.Greater(phys.EnclosingTemperatureK[1], 280f, "The cold shell warms.");
    }

    [Test]
    public void RadiatorLoop_EnergyBalance()
    {
      // Room air → vessel film → vessel shell → radiation to space. The only sink is the radiating
      // face, so everything the room and the vessel lose must be what that face radiated.
      using var manager = CreateRadiatorLoop(out var grid, filmWPerK: 1800f, emissivity: 0.9f, areaM2: 60f, shellCapacity: 5e4f, startK: 300f);
      var phys = grid.RegionPhysicsBuffer;

      double accountedChange = 0, radiated = 0;
      for (int step = 0; step < 300; step++)
      {
        float roomBefore = phys.TemperatureK[RoomRegion];
        float shellBefore = phys.EnclosingTemperatureK[VesselRegion];
        float roomCap = RoomGasCapacity(grid, roomBefore);
        float shellCap = ThermalMath.GetStructureThermalCapacity(phys.EnclosingThermalCapacity[VesselRegion], shellBefore);

        manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

        accountedChange += roomCap * (phys.TemperatureK[RoomRegion] - roomBefore)
                         + shellCap * (phys.EnclosingTemperatureK[VesselRegion] - shellBefore);
        radiated += grid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace];
      }

      Assert.Greater(radiated, 0, "Sanity: the radiator sheds heat.");
      Assert.AreEqual(-radiated, accountedChange, radiated * 0.005,
          "Room and vessel lose exactly what the radiator radiates: no other sink, no energy created.");
    }

    [Test]
    public void RadiatorShell_ApproachesAnalyticEquilibrium()
    {
      const float coolantK = 300f, film = 1800f, eps = 0.9f, area = 60f;
      using var manager = CreateRadiatorLoop(out var grid, film, eps, area, shellCapacity: 2e4f, startK: coolantK);
      var phys = grid.RegionPhysicsBuffer;
      // The coolant is a reservoir, not one cell of air: on the game clock one step of film transfer
      // (~120 kJ) is far more than ~100 mol of air can give before matching the shell, and the face's
      // equilibrium clamp would rightly cap it there. A liquid-sized capacity makes it the fixed source
      // the analytic balance assumes.
      phys.CondensedHeatCapacity[RoomRegion] = 1e9f;

      for (int step = 0; step < 4000; step++)
      {
        phys.TemperatureK[RoomRegion] = coolantK; // the coolant is held at a fixed temperature
        manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();
      }

      // G·(Tc − Ts) = ε·σ·A·(Ts⁴ − T_sky⁴), with G scaled by the room air's film pressure factor.
      double g = film * ThermalMath.FilmPressureFactor(grid.RegionGasComposition.PressureKpa[RoomRegion]);
      double ts = coolantK;
      for (int i = 0; i < 50; i++)
      {
        double f = g * (coolantK - ts) - eps * StefanBoltzmann * area * (Math.Pow(ts, 4) - Math.Pow(SkyK, 4));
        double df = -g - 4 * eps * StefanBoltzmann * area * Math.Pow(ts, 3);
        ts -= f / df;
      }

      Assert.AreEqual(ts, phys.EnclosingTemperatureK[VesselRegion], 1.0,
          "The radiator shell settles where the coolant film's supply equals what the surface radiates.");
    }

    [Test]
    public void RadiatorFace_UsesRadiatorSkyTemperatureK_WhileTankAndHullUseSunlitSentinel()
    {
      // Sunlit orbital sentinel at 310 K (+37 C), shadowed radiator sky at 200 K (-73 C).
      // A RadiatorFaceType face at 295 K must reject heat to 200 K; a VesselFaceType tank at 295 K
      // must absorb heat from the 310 K sunlit sentinel.
      using var radMgr = TestSimulationHelper.CreateTwoRegionSim(out var radGrid, tempK: 295f, pressureKpa: VacuumKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(radGrid);
      SetFace(radGrid, VesselToSpaceFace, VesselRegion, radGrid.SentinelRegionIndex,
          faceType: ThermalMath.RadiatorFaceType, conductance: 0f, emissivity: 0.9f, areaM2: 80f);
      radGrid.RegionPhysicsBuffer.TemperatureK[radGrid.SentinelRegionIndex] = 310f;
      radGrid.RadiatorSkyTemperatureK = 200f;
      radGrid.RegionPhysicsBuffer.EnclosingTemperatureK[VesselRegion] = 295f;
      radGrid.RegionPhysicsBuffer.EnclosingThermalCapacity[VesselRegion] = 1e6f;
      TestSimulationHelper.PrimeRegionActivity(radMgr);
      radMgr.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

      float radFlux = radGrid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace];
      float expectedRad = 0.9f * StefanBoltzmann * 80f * (Pow4(295f) - Pow4(200f)) * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
      Assert.AreEqual(expectedRad, radFlux, expectedRad * 0.01f,
          "RadiatorFaceType must radiate to RadiatorSkyTemperatureK (200 K), not the 310 K sunlit sentinel.");

      using var tankMgr = TestSimulationHelper.CreateTwoRegionSim(out var tankGrid, tempK: 295f, pressureKpa: VacuumKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(tankGrid);
      SetFace(tankGrid, VesselToSpaceFace, VesselRegion, tankGrid.SentinelRegionIndex,
          faceType: ThermalMath.VesselFaceType, conductance: 0f, emissivity: 0.9f, areaM2: 80f);
      tankGrid.RegionPhysicsBuffer.TemperatureK[tankGrid.SentinelRegionIndex] = 310f;
      tankGrid.RadiatorSkyTemperatureK = 200f;
      tankGrid.RegionPhysicsBuffer.EnclosingTemperatureK[VesselRegion] = 295f;
      tankGrid.RegionPhysicsBuffer.EnclosingThermalCapacity[VesselRegion] = 1e6f;
      TestSimulationHelper.PrimeRegionActivity(tankMgr);
      tankMgr.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

      float tankFlux = tankGrid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace];
      Assert.Less(tankFlux, 0f, "A sunlit VesselFaceType tank at 295 K must absorb heat from the 310 K sentinel.");
    }

    [Test]
    public void RadiatorFace_FallsBackToSentinel_WhenRadiatorSkyUnset()
    {
      using var mgr = TestSimulationHelper.CreateTwoRegionSim(out var grid, tempK: 300f, pressureKpa: AtmosphereKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(grid);
      SetFace(grid, VesselToSpaceFace, VesselRegion, grid.SentinelRegionIndex,
          faceType: ThermalMath.RadiatorFaceType, conductance: 0f, emissivity: 0.9f, areaM2: 80f);
      grid.RegionPhysicsBuffer.TemperatureK[grid.SentinelRegionIndex] = 280f;
      grid.RadiatorSkyTemperatureK = 0f; // Atmospheric map: fall back to sentinel outdoor temperature.
      grid.RegionPhysicsBuffer.EnclosingTemperatureK[VesselRegion] = 300f;
      grid.RegionPhysicsBuffer.EnclosingThermalCapacity[VesselRegion] = 1e6f;
      TestSimulationHelper.PrimeRegionActivity(mgr);
      mgr.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

      float flux = grid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace];
      float expected = 0.9f * StefanBoltzmann * 80f * (Pow4(300f) - Pow4(280f)) * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
      Assert.AreEqual(expected, flux, expected * 0.01f,
          "When RadiatorSkyTemperatureK is unset (<= 0), RadiatorFaceType must fall back to the sentinel temperature.");
    }

    [Test]
    public void FloorFace_InVacuum_UsesShadedSky_WhileRoofUsesSunlitSentinel()
    {
      // Sunlit orbital sentinel at 310 K (+37 C), shaded underside/radiator sky at 211 K (-62 C).
      // A FloorFaceType (underside) at 295 K must reject heat to 211 K; a RoofFaceType at 295 K
      // must absorb heat from the 310 K sunlit sentinel.
      using var floorMgr = TestSimulationHelper.CreateTwoRegionSim(out var floorGrid, tempK: 295f, pressureKpa: VacuumKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(floorGrid);
      SetFace(floorGrid, VesselToSpaceFace, VesselRegion, floorGrid.SentinelRegionIndex,
          faceType: ThermalMath.FloorFaceType, conductance: 10f, emissivity: 0.1f, areaM2: 40f);
      floorGrid.RegionPhysicsBuffer.TemperatureK[floorGrid.SentinelRegionIndex] = 310f;
      floorGrid.RadiatorSkyTemperatureK = 211f;
      floorGrid.RegionPhysicsBuffer.EnclosingTemperatureK[VesselRegion] = 295f;
      floorGrid.RegionPhysicsBuffer.EnclosingThermalCapacity[VesselRegion] = 1e6f;
      TestSimulationHelper.PrimeRegionActivity(floorMgr);
      floorMgr.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

      Assert.Greater(floorGrid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace], 0f,
          "An orbital FloorFaceType at 295 K must radiate heat out to the 211 K shaded underside sky.");
      Assert.Greater(floorGrid.RegionFaceBuffer.EnclosingFaceThermalFlux[VesselToSpaceFace], 0f,
          "An orbital FloorFaceType at 295 K must not conduct heat in from the 310 K sunlit sentinel.");

      using var roofMgr = TestSimulationHelper.CreateTwoRegionSim(out var roofGrid, tempK: 295f, pressureKpa: VacuumKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(roofGrid);
      SetFace(roofGrid, VesselToSpaceFace, VesselRegion, roofGrid.SentinelRegionIndex,
          faceType: ThermalMath.RoofFaceType, conductance: 10f, emissivity: 0.1f, areaM2: 40f);
      roofGrid.RegionPhysicsBuffer.TemperatureK[roofGrid.SentinelRegionIndex] = 310f;
      roofGrid.RadiatorSkyTemperatureK = 211f;
      roofGrid.RegionPhysicsBuffer.EnclosingTemperatureK[VesselRegion] = 295f;
      roofGrid.RegionPhysicsBuffer.EnclosingThermalCapacity[VesselRegion] = 1e6f;
      TestSimulationHelper.PrimeRegionActivity(roofMgr);
      roofMgr.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

      Assert.Less(roofGrid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace], 0f,
          "A sunlit orbital RoofFaceType at 295 K must absorb radiative heat from the 310 K sunlit sentinel.");
    }

    [Test]
    public void VentJetStirring_AcceleratesOpenRoomHeatEqualization()
    {
      // Two open room regions (0 at 295 K, 1 at 290 K) joined by a wide-open interior face (area=20, perm=20).
      // Active vent jet stirring on region 1 must substantially increase convective heat transfer across face 0.
      // One step of the same physical time the comparison was written for. A full game-clock step
      // (5.8 physical seconds) lets both rooms reach equilibrium, so quiet and stirred would both
      // move the whole equalising amount and look identical.
      const float physicalStep = TimeStep / ThermalMath.PhysicalSecondsPerSimSecond;
      using var quietMgr = TestSimulationHelper.CreateTwoRegionSim(out var quietGrid, tempK: 295f, pressureKpa: AtmosphereKpa);
      quietGrid.RegionPhysicsBuffer.TemperatureK[0] = 295f;
      quietGrid.RegionPhysicsBuffer.TemperatureK[1] = 290f;
      quietGrid.RegionFaceBuffer.FaceGasPermeability[0] = 20f;
      quietGrid.RegionFaceBuffer.FaceSurfaceArea[0] = 20f;
      quietGrid.RegionFaceBuffer.RegionJetStirringUMolPerS[1] = 0f;
      TestSimulationHelper.PrimeRegionActivity(quietMgr);
      quietMgr.RegionDiffusion.DoThermalFlux(physicalStep).Complete();
      float quietFlux = quietGrid.RegionFaceBuffer.FaceThermalFlux[0];

      using var stirredMgr = TestSimulationHelper.CreateTwoRegionSim(out var stirredGrid, tempK: 295f, pressureKpa: AtmosphereKpa);
      stirredGrid.RegionPhysicsBuffer.TemperatureK[0] = 295f;
      stirredGrid.RegionPhysicsBuffer.TemperatureK[1] = 290f;
      stirredGrid.RegionFaceBuffer.FaceGasPermeability[0] = 20f;
      stirredGrid.RegionFaceBuffer.FaceSurfaceArea[0] = 20f;
      stirredGrid.RegionFaceBuffer.RegionJetStirringUMolPerS[1] = 30_000_000f; // 30 mol/s vent
      TestSimulationHelper.PrimeRegionActivity(stirredMgr);
      stirredMgr.RegionDiffusion.DoThermalFlux(physicalStep).Complete();
      float stirredFlux = stirredGrid.RegionFaceBuffer.FaceThermalFlux[0];

      Assert.Greater(stirredFlux, quietFlux * 3f,
          $"Active 30 mol/s vent jet stirring should accelerate open-room heat equalization (quiet={quietFlux:F1} J, stirred={stirredFlux:F1} J).");
    }

    [Test]
    public void PumpWork_RespectsMotorPowerCap_FirstLaw()
    {
      // A 50 W electric vent moving 30 mol/s uphill by 15 kPa cannot do ~7.5 kW of work on the gas
      // (First Law): its work is capped at the motor's budget over the physical time the step
      // stands for (50 W × efficiency × physical seconds per sim second × dt).
      float cappedJ = ThermalMath.CalculatePumpWorkJ(
          pDest: 103f, pSrc: 88f, tSrc: 290f,
          inflowUMoles: 2_000_000f, pumpRate: 30_000_000f, timeStep: TimeStep,
          maxPumpPressure: 50f, maxPumpPowerW: 50f);
      Assert.AreEqual(ThermalMath.PumpEnergyBudgetJPerSimSecond(50f) * TimeStep, cappedJ, 1e-3f,
          "High-head pumping must be capped at the motor's energy budget for the step.");

      // Uncapped (maxPumpPowerW = 0) preserves ideal isothermal compression work.
      float uncappedJ = ThermalMath.CalculatePumpWorkJ(
          pDest: 103f, pSrc: 88f, tSrc: 290f,
          inflowUMoles: 2_000_000f, pumpRate: 30_000_000f, timeStep: TimeStep,
          maxPumpPressure: 50f, maxPumpPowerW: 0f);
      Assert.Greater(uncappedJ, cappedJ, "Uncapped mode must still compute full isothermal work.");

      // Low-head pumping below the motor cap returns the exact unclipped isothermal work.
      float lowHeadCappedJ = ThermalMath.CalculatePumpWorkJ(
          pDest: 100.1f, pSrc: 100f, tSrc: 290f,
          inflowUMoles: 100_000f, pumpRate: 1_500_000f, timeStep: TimeStep,
          maxPumpPressure: 50f, maxPumpPowerW: 50f);
      float lowHeadUncappedJ = ThermalMath.CalculatePumpWorkJ(
          pDest: 100.1f, pSrc: 100f, tSrc: 290f,
          inflowUMoles: 100_000f, pumpRate: 1_500_000f, timeStep: TimeStep,
          maxPumpPressure: 50f, maxPumpPowerW: 0f);
      Assert.AreEqual(lowHeadUncappedJ, lowHeadCappedJ, 1e-6f,
          "Below the motor wattage cap, CalculatePumpWorkJ must return exact isothermal work.");
    }

    [Test]
    public void ClosedRadiatorLoop_PumpedPushAndPull_LowPressureDropAndNetCooling()
    {
      // Full 4-region StationRadiatorLoop topology in sunlit LEO vacuum:
      //   Room (0, 120 m³, 100 kPa, 295 K)
      //     -> Pump Out (30 mol/s, 50 kPa head) -> FeedPipe (1, 0.15 m³)
      //     -> Passive In port -> Radiator (2, 4.5 m³, 80 m², ε=0.9, radSky=211 K)
      //     -> Passive Out port -> ReturnPipe (3, 0.55 m³)
      //     -> Pump In (30 mol/s, 50 kPa head) -> Room (0)
      // Catches: daytime solar heating on radiator, push-side or pull-side short-pipe choke,
      // and phantom pump compression-heat runaway.
      const int room = 0, feed = 1, rad = 2, ret = 3;
      const float startK = 295f, startKpa = 100f;
      var gases = new[]
      {
        new SolarWeb.Pneuma.Gas.GasDefinition
        {
          Id = 0, Name = "N2", ChemicalFormula = "N2",
          Properties = new SolarWeb.Pneuma.Gas.GasProperties
          {
            MolarMass = 28.014f, CollisionDiameterAngstroms = 3.64f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 29.1f, MolarHeatCapacityCv = 20.8f
          }
        }
      };

      int sentinelIdx = 4 + AtmosphereGrid.MaxDynRegions;
      var faces = new List<SolarWeb.Pneuma.Data.RegionFaceLink>
      {
        // 0: Room -> FeedPipe (Pump Out, 30 mol/s, 50 kPa head, 50 W motor)
        new() { RegionA = room, RegionB = feed, TotalPermeability = 0.9f, TotalSurfaceArea = 1f, FlowDirection = 1, ActivePumpRate = 30_000_000f, MaxPumpPressureKpa = 50f, MaxPumpPowerW = 50f, RegulatorKpa = 400f },
        // 1: FeedPipe -> Radiator (passive pipe joint, ValvePermeability = 2.0)
        new() { RegionA = feed, RegionB = rad, TotalPermeability = 2.0f, TotalSurfaceArea = 1f, FlowDirection = 0, ActivePumpRate = 0f, RegulatorKpa = -1f },
        // 2: Radiator -> ReturnPipe (passive pipe joint, ValvePermeability = 2.0)
        new() { RegionA = rad, RegionB = ret, TotalPermeability = 2.0f, TotalSurfaceArea = 1f, FlowDirection = 0, ActivePumpRate = 0f, RegulatorKpa = -1f },
        // 3: ReturnPipe -> Room (Pump In, 30 mol/s, 50 kPa head, 50 W motor)
        new() { RegionA = ret, RegionB = room, TotalPermeability = 0.7f, TotalSurfaceArea = 1f, FlowDirection = 1, ActivePumpRate = 30_000_000f, MaxPumpPressureKpa = 50f, MaxPumpPowerW = 50f, RegulatorKpa = 400f },
        // 4: Radiator -> Sentinel (80 m², ε=0.9, RadiatorFaceType)
        new() { RegionA = rad, RegionB = sentinelIdx, FaceType = SolarWeb.Pneuma.Data.RegionFaceLink.RadiatorFaceType, TotalPermeability = 0f, TotalConductance = 45000f, TotalRadiativeConductance = 0.9f, TotalSurfaceArea = 80f, RegulatorKpa = -1f }
      };

      var config = new SolarWeb.Pneuma.Data.SimulationConfig
      {
        MapWidth = 4, MapHeight = 1, Gases = gases,
        Ambient = new SolarWeb.Pneuma.Data.ExternalEnvironment
        {
          TemperatureK = 310f, TotalPressureKpa = VacuumKpa,
          GasProportions = new List<SolarWeb.Pneuma.Data.ExternalEnvironment.GasProportion> { new("N2") { Proportion = 1f } }
        },
        CellData = new List<SolarWeb.Pneuma.Data.CellInitializationData>
        {
          new() { WorldIndex = 0, WorldPos = new(0, 0), RegionIndex = room, CellProperties = SolarWeb.Pneuma.Data.StructuralProperties.Empty },
          new() { WorldIndex = 1, WorldPos = new(1, 0), RegionIndex = feed, CellProperties = SolarWeb.Pneuma.Data.StructuralProperties.Empty },
          new() { WorldIndex = 2, WorldPos = new(2, 0), RegionIndex = rad,  CellProperties = SolarWeb.Pneuma.Data.StructuralProperties.Empty },
          new() { WorldIndex = 3, WorldPos = new(3, 0), RegionIndex = ret,  CellProperties = SolarWeb.Pneuma.Data.StructuralProperties.Empty },
        },
        RegionData = new List<SolarWeb.Pneuma.Data.RegionInitializationData>
        {
          new() { SimIndex = room, RoomID = 1, TemperatureK = startK, RegionCells = new() { 0 } },
          new() { SimIndex = feed, RoomID = -1, TemperatureK = startK, RegionCells = new() { 1 } },
          new() { SimIndex = rad,  RoomID = -1, TemperatureK = startK, RegionCells = new() { 2 } },
          new() { SimIndex = ret,  RoomID = -1, TemperatureK = startK, RegionCells = new() { 3 } },
        },
        RegionFaces = faces,
        RegionFaceCellPairOffsets = new List<int> { 0, 1, 2, 3, 4 },
        RegionFaceCellPairCounts = new List<int> { 1, 1, 1, 1, 1 },
        RegionFaceCellSimA = new List<int> { 0, 1, 2, 3, 2 },
        RegionFaceCellSimB = new List<int> { 1, 2, 3, 0, 4 },
        CellThermalConductivity = new float[4] { 0.1f, 0.1f, 0.1f, 0.1f },
        CellThermalCapacity = new float[4] { 1000f, 1000f, 1000f, 1000f },
        CellStructuralConductance = new float[4] { 0.1f, 0.1f, 0.1f, 0.1f },
        CellGasPermeability = new float[4] { 1f, 1f, 1f, 1f },
        CellFlowArea = new float[4] { 1f, 1f, 1f, 1f },
        CellMaxPressureDeltaKpa = new float[4] { 100000f, 100000f, 100000f, 100000f },
        CellMinColDia = new float[4],
        CellMaxColDia = new float[4] { 10f, 10f, 10f, 10f },
        CellPumpRate = new float[4],
        CellFlowDirX = new sbyte[4],
        CellFlowDirZ = new sbyte[4],
        CellTopPermeability = new float[4],
        CellTopConductivity = new float[4],
        CellBottomPermeability = new float[4],
        CellBottomConductivity = new float[4],
        CellTopRadiativeConductivity = new float[4],
        CellBottomRadiativeConductivity = new float[4],
        CellTopCapacity = new float[4],
        CellBottomCapacity = new float[4],
        CellRadiativeConductivity = new float[4],
        CellFlags = new byte[4] { 0x08, 0x08, 0x08, 0x08 },
        CellFaces = new List<SolarWeb.Pneuma.Data.FaceLink>(),
        LinkOffsets = Array.Empty<int>(),
        LinkCounts = Array.Empty<int>(),
        LinkStartWorldIndices = Array.Empty<int>(),
        LinkDirections = Array.Empty<int3>(),
      };

      var atoms = new List<SolarWeb.Pneuma.Atoms.AtomDefinition>
      {
        new() { Symbol = "N", Name = "Nitrogen", AtomicNumber = 7, Properties = new SolarWeb.Pneuma.Atoms.AtomicProperties { AtomicMass_u = 14.007f } }
      };
      var gasList = new List<SolarWeb.Pneuma.Gas.GasDefinition>(gases);
      var gasRegistry = new SolarWeb.Pneuma.Gas.GasRegistry();
      var atomicRegistry = new SolarWeb.Pneuma.Atoms.AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gasList.Count, atomicRegistry.TotalAtomCount);
      gasRegistry.Initialize(gasList, atomicRegistry, stoichiometry);

      var grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      using var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gasList);
      grid.RadiatorSkyTemperatureK = 211f; // sunlit LEO radiator sink

      float[] vols = { 120f, 0.15f, 4.5f, 0.55f };
      float[] caps = { 2_000_000f, 15_000f, 50_000f, 55_000f };
      float[] films = { 1_200f, 15f, 1_800f, 55f };
      for (int r = 0; r < 4; r++)
      {
        grid.RegionPhysicsBuffer.RegionVolumes[r] = vols[r];
        grid.RegionPhysicsBuffer.EnclosingThermalCapacity[r] = caps[r];
        grid.RegionPhysicsBuffer.EnclosingTemperatureK[r] = startK;
        grid.RegionPhysicsBuffer.EnclosingThermalConductance[r] = films[r];
        long umol = (long)(startKpa * 1000.0 * vols[r] / (8.314462618 * startK) * 1_000_000.0);
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(0, r)] = umol;
        grid.RecalculateRegionPressure(r);
      }
      grid.RegionPhysicsBuffer.TemperatureK[grid.SentinelRegionIndex] = 310f;

      double totalPumpJ = 0, totalRadJ = 0;
      for (int step = 0; step < 1800; step++) // 120 seconds
      {
        manager.Tick(TimeStep);
        totalRadJ += grid.RegionFaceBuffer.FaceRadiativeFlux[4];
        totalPumpJ += grid.RegionPhysicsBuffer.PumpWorkJoules[room] + grid.RegionPhysicsBuffer.PumpWorkJoules[feed];
      }

      float flowInMolS = math.abs(grid.RegionFaceBuffer.FaceTotalGasFlux[1]) / 1e6f / TimeStep;
      float flowOutMolS = math.abs(grid.RegionFaceBuffer.FaceTotalGasFlux[2]) / 1e6f / TimeStep;
      float pRoom = grid.RegionGasComposition.PressureKpa[room];
      float pFeed = grid.RegionGasComposition.PressureKpa[feed];
      float pRet = grid.RegionGasComposition.PressureKpa[ret];
      float roomAirEnd = grid.RegionPhysicsBuffer.TemperatureK[room];
      float roomShellEnd = grid.RegionPhysicsBuffer.EnclosingTemperatureK[room];
      float feedShellEnd = grid.RegionPhysicsBuffer.EnclosingTemperatureK[feed];

      Assert.Greater(flowInMolS, 20f, $"Push-side flow must not be choked by 0.15 m³ feed pipe (got {flowInMolS:F1} mol/s).");
      Assert.Greater(flowOutMolS, 20f, $"Pull-side flow must not be choked by 0.55 m³ return pipe (got {flowOutMolS:F1} mol/s).");
      Assert.Less(math.abs(pFeed - pRoom), 10f, $"Feed pipe pressure must stay close to room (room={pRoom:F1}, feed={pFeed:F1} kPa).");
      Assert.Less(math.abs(pRet - pRoom), 10f, $"Return pipe pressure must stay close to room (room={pRoom:F1}, ret={pRet:F1} kPa).");
      double twoVentBudgetJ = 2.0 * ThermalMath.PumpEnergyBudgetJPerSimSecond(50f) * 120.0 * 1.005;
      Assert.LessOrEqual(totalPumpJ, twoVentBudgetJ, $"Two 50 W vents must never do more work than their motors deliver ({totalPumpJ / 1e3:F2} kJ over 120 s vs {totalRadJ / 1e3:F1} kJ radiated).");
      Assert.Less(roomAirEnd, startK - 1.0f, $"Room air must cool substantially (started {startK:F1} K, ended {roomAirEnd:F2} K).");
      // The vents' compression work is booked to the room's shell; with that work now charged in
      // full (no longer clipped to 50 W of sim-clock power), the loop must still come out net cooling.
      Assert.Less(roomShellEnd, startK, $"Room shell must not heat: the loop must out-cool its own fan work (started {startK:F1} K, ended {roomShellEnd:F3} K).");
      Assert.Less(feedShellEnd, 305f, $"Feed pipe shell must stay near room temp (ended {feedShellEnd:F1} K).");
    }

    // ── Wall link walk: what a room's exterior wall radiates from ─────────────────────────────

    private const byte SimulatedFlag = 8;
    private const byte OutdoorsFlag = 32;

    [Test]
    public void WallWalk_StopsAtFirstOutdoorCell()
    {
      // room | wall (ε 0.1) | outdoor gap | machine (ε 0.9) | outdoor
      float eps = WalkEmissivity(new[]
      {
        Cell.Room, Cell.Solid(0.1f), Cell.Outdoor, Cell.Solid(0.9f), Cell.Outdoor
      });
      Assert.AreEqual(0.1f, eps, 1e-5f, "A wall radiates from its own outer surface; a machine standing in the open beyond it is not part of it.");
    }

    [Test]
    public void WallWalk_TakesOutermostSolidEmissivity()
    {
      // room | wall (ε 0.1) | cladding (ε 0.9) | outdoor
      float eps = WalkEmissivity(new[] { Cell.Room, Cell.Solid(0.1f), Cell.Solid(0.9f), Cell.Outdoor });
      Assert.AreEqual(0.9f, eps, 1e-5f, "A layered wall radiates from its outermost solid.");
    }

    [Test]
    public void WallWalk_EmissivityNeverExceedsOne()
    {
      foreach (float e in new[] { 0f, 0.05f, 0.5f, 0.9f, 1f })
      {
        float eps = WalkEmissivity(new[] { Cell.Room, Cell.Solid(e), Cell.Solid(e), Cell.Outdoor });
        Assert.LessOrEqual(eps, 1f, $"Emissivity {e} per cell must give a face emissivity ≤ 1.");
      }
    }

    // ── Heat released outdoors ────────────────────────────────────────────────────────────────

    private const int OutdoorCell = 1; // world cell 1, remapped to the sentinel
    private const float ShellCapacity = 1e6f;

    [Test]
    public void OutdoorHeat_InVacuum_GoesToAdjacentShell()
    {
      using var manager = CreateOutdoorRig(out var grid, VacuumKpa);
      float before = grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion];

      var route = OutdoorHeatRouter.Apply(grid, OutdoorCell, 50_000f);

      Assert.AreEqual(RoomRegion, route.HostRegion, "The structure next to the outdoor cell takes the heat.");
      Assert.AreEqual(50_000f, route.ShellJoules + route.CarriedAwayJoules, 1e-2f, "Every joule is accounted for.");
      Assert.Less(route.CarriedAwayJoules, 50_000f * 1e-4f, "Vacuum carries (almost) nothing away.");
      Assert.AreEqual(before + route.ShellJoules / ShellCapacity, grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion], 1e-4f,
          "The host shell warms by E / C.");
    }

    [Test]
    public void OutdoorHeat_InAtmosphere_IsCarriedAway()
    {
      using var manager = CreateOutdoorRig(out var grid, AtmosphereKpa);
      float before = grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion];

      var route = OutdoorHeatRouter.Apply(grid, OutdoorCell, 50_000f);

      Assert.AreEqual(50_000f, route.CarriedAwayJoules, 1e-2f, "Outdoor air takes an exchanger's heat by convection.");
      Assert.AreEqual(before, grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion], "No heat stays in the structure.");
    }

    [Test]
    public void OutdoorHeat_PartialPressure_Splits()
    {
      // FilmPressureFactor(p) = sqrt(p / 101.325) above 1 kPa, so 25.33 kPa gives exactly one half.
      using var manager = CreateOutdoorRig(out var grid, AtmosphereKpa * 0.25f);
      var route = OutdoorHeatRouter.Apply(grid, OutdoorCell, 40_000f);
      Assert.AreEqual(20_000f, route.ShellJoules, 20f, "A thin atmosphere carries off its film factor's share; the structure keeps the rest.");
      Assert.AreEqual(20_000f, route.CarriedAwayJoules, 20f);
    }

    [Test]
    public void OutdoorHeat_NoStructureInRange_IsDiscarded()
    {
      using var manager = CreateOutdoorRig(out var grid, VacuumKpa);
      grid.RegionPhysicsBuffer.EnclosingThermalCapacity[RoomRegion] = 0f; // nothing to hold heat
      float before = grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion];

      var route = OutdoorHeatRouter.Apply(grid, OutdoorCell, 50_000f);

      Assert.AreEqual(-1, route.HostRegion, "No structure in reach.");
      Assert.AreEqual(50_000f, route.CarriedAwayJoules, 1e-2f, "A lone device in vacuum is taken to radiate its own heat.");
      Assert.AreEqual(before, grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion]);
    }

    [Test]
    public void OutdoorHeat_NegativeEnergy_RoutesSymmetrically()
    {
      using var manager = CreateOutdoorRig(out var grid, VacuumKpa);
      float before = grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion];

      var route = OutdoorHeatRouter.Apply(grid, OutdoorCell, -50_000f);

      Assert.AreEqual(RoomRegion, route.HostRegion);
      Assert.Less(grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion], before, "A cold side facing vacuum chills its host structure.");
      Assert.AreEqual(before + route.ShellJoules / ShellCapacity, grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion], 1e-4f);
    }

    [Test]
    public void HeatSource_Outdoors_InjectorReceivesWorldCell()
    {
      using var manager = CreateOutdoorRig(out var grid, VacuumKpa);
      var calls = new List<(int worldIdx, int regIdx)>();
      manager.HeatInjector = (worldIdx, regIdx, _, _) => calls.Add((worldIdx, regIdx));

      // Thermostat in the room, element outdoors — a cooler's hot side facing space.
      manager.SetHeatSource(OutdoorCell, thermostatWorldIdx: 0, energyPerGameTick: 1f, targetTempK: 10_000f,
                            runWhileBelowTarget: true, source: "test", ttlSimTicks: 100);
      manager.Tick(TimeStep, elapsedTicks: 4);

      Assert.That(calls, Does.Contain((OutdoorCell, grid.SentinelRegionIndex)),
          "The host must learn which outdoor cell the heat was released at, or it can only throw it away.");
    }

    [Test]
    public void CoolerInVacuum_DoesNotDeleteHeat()
    {
      // A heat pump chills the room by E and rejects 1.25·E (the extra is compressor work) from its
      // hot side, which faces space. With no radiating faces, the system must gain exactly 0.25·E.
      // Discarding the outdoor share loses E outright.
      using var manager = CreateOutdoorRig(out var grid, VacuumKpa);
      var phys = grid.RegionPhysicsBuffer;
      const float e = 30_000f;

      double Energy()
      {
        float t = phys.TemperatureK[RoomRegion];
        return RoomGasCapacity(grid, t) * (double)t
             + ShellCapacity * (double)phys.EnclosingTemperatureK[RoomRegion];
      }

      double before = Energy();

      float roomT = phys.TemperatureK[RoomRegion];
      ThermalMath.ApplyHeat(ref roomT, (float)grid.RegionGasComposition.TotalUMoles[RoomRegion], phys.RegionVolumes[RoomRegion],
          phys.MixtureMolarCp[RoomRegion], -e);
      phys.TemperatureK[RoomRegion] = roomT;
      OutdoorHeatRouter.Apply(grid, OutdoorCell, 1.25f * e);

      Assert.AreEqual(0.25 * e, Energy() - before, e * 0.01, "A cooler venting to vacuum must not delete heat.");
    }

    // ── Rigs ──────────────────────────────────────────────────────────────────────────────────

    private static float VesselRadiationJoules(float emissivity, float areaM2, float shellK, float skyK = SkyK)
    {
      using var manager = TestSimulationHelper.CreateTwoRegionSim(out var grid, tempK: shellK, pressureKpa: VacuumKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(grid);
      SetFace(grid, VesselToSpaceFace, VesselRegion, grid.SentinelRegionIndex, ThermalMath.VesselFaceType, 0f, emissivity, areaM2);
      TestSimulationHelper.PrimeRegionActivity(manager);

      var phys = grid.RegionPhysicsBuffer;
      phys.EnclosingThermalCapacity[VesselRegion] = 1e7f;
      phys.EnclosingTemperatureK[VesselRegion] = shellK;
      phys.TemperatureK[grid.SentinelRegionIndex] = skyK;

      manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();
      return grid.RegionFaceBuffer.FaceRadiativeFlux[VesselToSpaceFace];
    }

    private static float VesselFilmJoules(float sentinelKpa)
    {
      using var manager = TestSimulationHelper.CreateTwoRegionSim(out var grid, tempK: 300f, pressureKpa: sentinelKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(grid);
      SetFace(grid, VesselToSpaceFace, VesselRegion, grid.SentinelRegionIndex, ThermalMath.VesselFaceType, 45_000f, 0f, 9f);
      TestSimulationHelper.PrimeRegionActivity(manager);

      var phys = grid.RegionPhysicsBuffer;
      phys.EnclosingThermalCapacity[VesselRegion] = 1e7f;
      phys.EnclosingTemperatureK[VesselRegion] = 300f;
      phys.TemperatureK[grid.SentinelRegionIndex] = 200f;
      grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex] = sentinelKpa;

      manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();
      return grid.RegionFaceBuffer.EnclosingFaceThermalFlux[VesselToSpaceFace];
    }

    /// <summary>Room (region 0, one atmosphere of air) → vessel film → vessel shell (region 1) → space.</summary>
    private static AtmosphereManager CreateRadiatorLoop(out AtmosphereGrid grid, float filmWPerK, float emissivity, float areaM2,
                                                        float shellCapacity, float startK)
    {
      var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: startK, pressureKpa: AtmosphereKpa, extraSealedFacesOnRegion1: 1);
      SealAllFaces(grid);
      // Vessel faces: RegionA is the vessel (its shell), RegionB the space around it (its gas).
      SetFace(grid, RoomToVesselFace, VesselRegion, RoomRegion, ThermalMath.VesselFaceType, filmWPerK, 0f, 9f);
      SetFace(grid, VesselToSpaceFace, VesselRegion, grid.SentinelRegionIndex, ThermalMath.VesselFaceType, 0f, emissivity, areaM2);
      TestSimulationHelper.PrimeRegionActivity(manager);

      var phys = grid.RegionPhysicsBuffer;
      phys.EnclosingThermalCapacity[RoomRegion] = 0f; // the room's own structure is not part of this balance
      phys.EnclosingThermalCapacity[VesselRegion] = shellCapacity;
      phys.EnclosingTemperatureK[VesselRegion] = startK;
      phys.TemperatureK[grid.SentinelRegionIndex] = SkyK;
      grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex] = VacuumKpa;
      return manager;
    }

    /// <summary>Room in world cell 0 with a heavy shell; world cell 1 is the outdoors.</summary>
    private static AtmosphereManager CreateOutdoorRig(out AtmosphereGrid grid, float outdoorKpa)
    {
      var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 293.15f, pressureKpa: AtmosphereKpa);
      SealAllFaces(grid);
      // Sync fills the mixture Cp and other derived physics the gas heat capacity reads.
      TestSimulationHelper.PrimeRegionActivity(manager);
      grid.GridLookups.WorldToRegionIndex[OutdoorCell] = grid.SentinelRegionIndex;
      grid.RegionPhysicsBuffer.EnclosingThermalCapacity[RoomRegion] = ShellCapacity;
      grid.RegionPhysicsBuffer.EnclosingTemperatureK[RoomRegion] = 293.15f;
      grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex] = outdoorKpa;
      return manager;
    }

    private static float RoomGasCapacity(AtmosphereGrid grid, float temperatureK) =>
      ThermalMath.GetRegionThermalCapacity((float)grid.RegionGasComposition.TotalUMoles[RoomRegion],
          grid.RegionPhysicsBuffer.RegionVolumes[RoomRegion], grid.RegionPhysicsBuffer.MixtureMolarCp[RoomRegion], temperatureK,
          condensedCapacity: grid.RegionPhysicsBuffer.CondensedHeatCapacity[RoomRegion]);

    private static void SealAllFaces(AtmosphereGrid grid)
    {
      var f = grid.RegionFaceBuffer;
      for (int i = 0; i < f.TotalFaceCount; i++)
      {
        f.FaceGasPermeability[i] = 0f;
        f.FaceThermalConductivity[i] = 0f;
        f.FaceRadiativeConductivity[i] = 0f;
      }
    }

    private static void SetFace(AtmosphereGrid grid, int face, int regionA, int regionB, byte faceType, float conductance, float emissivity, float areaM2)
    {
      var f = grid.RegionFaceBuffer;
      f.FaceRegionA[face] = regionA;
      f.FaceRegionB[face] = regionB;
      f.FaceType[face] = faceType;
      f.FaceGasPermeability[face] = 0f;
      f.FaceThermalConductivity[face] = conductance;
      f.FaceRadiativeConductivity[face] = emissivity;
      f.FaceSurfaceArea[face] = areaM2;
    }

    private static float Pow4(float t) => t * t * t * t;

    // ── Link-walk rig ─────────────────────────────────────────────────────────────────────────

    private readonly struct Cell
    {
      public readonly byte Flags;
      public readonly float Conductivity;
      public readonly float Emissivity;
      private Cell(byte flags, float k, float e) { Flags = flags; Conductivity = k; Emissivity = e; }
      public static Cell Room => new Cell(SimulatedFlag, 0f, 0f);
      public static Cell Outdoor => new Cell(OutdoorsFlag, 0f, 0f);
      public static Cell Solid(float emissivity) => new Cell(1, 10f, emissivity);
    }

    /// <summary>
    /// Builds a one-row map from <paramref name="row"/>, a wall face with a single link walking +x
    /// from the room cell at index 0, runs <see cref="RecomputeDirtyFaceMetrics"/> and returns the
    /// face's emissivity.
    /// </summary>
    private static float WalkEmissivity(Cell[] row)
    {
      int n = row.Length;
      var alloc = Allocator.TempJob;
      var disposables = new List<IDisposable>();
      NativeArray<T> Arr<T>(int len) where T : struct { var a = new NativeArray<T>(len, alloc); disposables.Add(a); return a; }

      try
      {
        var cellK = Arr<float>(n); var cellPerm = Arr<float>(n); var cellMaxP = Arr<float>(n);
        var cellMinCol = Arr<float>(n); var cellMaxCol = Arr<float>(n); var cellPump = Arr<float>(n);
        var cellDirX = Arr<sbyte>(n); var cellDirZ = Arr<sbyte>(n); var cellFlags = Arr<byte>(n); var cellRad = Arr<float>(n);
        for (int i = 0; i < n; i++)
        {
          cellK[i] = row[i].Conductivity;
          cellPerm[i] = row[i].Conductivity > 0f ? 0f : 1f;
          cellFlags[i] = row[i].Flags;
          cellRad[i] = row[i].Emissivity;
          cellMaxCol[i] = float.MaxValue;
        }

        var worldToRegion = Arr<int>(n);
        for (int i = 0; i < n; i++) worldToRegion[i] = i == 0 ? 0 : 10;

        var dirty = Arr<int>(1); dirty[0] = 0;
        var linkOffsets = Arr<int>(1); linkOffsets[0] = 0;
        var linkCounts = Arr<int>(1); linkCounts[0] = 1;
        var linkStart = Arr<int>(1); linkStart[0] = 0;
        var linkDir = Arr<int3>(1); linkDir[0] = new int3(1, 0, 0);
        var faceType = Arr<byte>(1);

        var faceRad = Arr<float>(1);
        new RecomputeDirtyFaceMetrics
        {
          DirtyFaceIndices = dirty,
          CellThermalConductivity = cellK, CellGasPermeability = cellPerm, CellMaxPressureDeltaKpa = cellMaxP,
          CellMinColDia = cellMinCol, CellMaxColDia = cellMaxCol, CellPumpRate = cellPump,
          CellFlowDirX = cellDirX, CellFlowDirZ = cellDirZ, CellFlags = cellFlags, CellRadiativeConductivity = cellRad,
          CellTopPermeability = Arr<float>(n), CellTopConductivity = Arr<float>(n),
          CellBottomPermeability = Arr<float>(n), CellBottomConductivity = Arr<float>(n),
          CellTopRadiativeConductivity = Arr<float>(n), CellBottomRadiativeConductivity = Arr<float>(n),
          CellTopMaxPressureDeltaKpa = Arr<float>(n), CellBottomMaxPressureDeltaKpa = Arr<float>(n),
          WorldToRegionIndex = worldToRegion, SimToWorldIndex = Arr<int>(1),
          FaceLinkOffsets = linkOffsets, FaceLinkCounts = linkCounts, FaceLinkWorldStart = linkStart, FaceLinkDirection = linkDir,
          FaceType = faceType,
          RegionFaceToCellOffsets = Arr<int>(1), RegionFaceToCellCounts = Arr<int>(1), RegionFaceToCellSimA = Arr<int>(1),
          MapWidth = n, MapHeight = 1, SentinelRegionIndex = 10, DynamicRegionPoolStart = 5,
          FaceGasPermeability = Arr<float>(1), FaceThermalConductivity = Arr<float>(1), FaceRadiativeConductivity = faceRad,
          FaceSurfaceArea = Arr<float>(1), FaceMaxPressureDeltaKpa = Arr<float>(1),
          MinCollisionDiameter = Arr<float>(1), MaxCollisionDiameter = Arr<float>(1),
          FaceActivePumpRate = Arr<float>(1), FaceFlowDirection = Arr<sbyte>(1)
        }.Schedule(1, 1).Complete();

        return faceRad[0];
      }
      finally
      {
        foreach (var d in disposables) d.Dispose();
      }
    }
  }
}
