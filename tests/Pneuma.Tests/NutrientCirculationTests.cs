using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Tests for the Kalyphos nutrient tank's liquid loop, and the liquid transport under it.
  ///
  /// The original bug: a photobioreactor strips only H2O from its nutrient line. The tank's only
  /// connection was a regulated port drawing from its gas space, ~12,000 kPa of N2/KCl over liquid
  /// water, so ~0.02% vapor. Once the reactor took the water, the leftover carrier held the line at
  /// the setpoint and nothing more flowed.
  ///
  /// The tank now pumps LIQUID: its Out port sits at the bottom, under the water, and its pump
  /// lifts the pool into the line. The In port is a two-way vent at the top, so the line's gas
  /// stays at the tank's pressure and the pumped water floods the line until it is full.
  /// Consumers drink the liquid; no evaporation is needed to carry it.
  ///
  /// Topology, as PipeNetworkMapper builds a circulating holder whose two ports share a network:
  ///  - Out face: RegionA = tank, RegionB = pipe, flowDir +1, pumped, port at the bottom (depth 1),
  ///    regulator = setpoint.
  ///  - In face:  RegionA = tank, RegionB = pipe, flowDir 0, port at the top (depth 0).
  ///  - A thermal-only face to a room, like CreateHolderEnvironmentalFaces.
  /// The consumer is modeled the way GasRefueler draws water: liquid H2O from the pipe first, then
  /// vapor, up to the demand, between simulation steps.
  /// </summary>
  [TestFixture]
  public class NutrientCirculationTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int H2O = 2;
    private const int KCl = 3;

    private const int TankRegion = 0;
    private const int PipeRegion = 1;
    private const int RoomRegion = 2;

    private const float TankVolumeM3 = 6.1f;      // NutrientStorage PhysicalVolumeM3
    private const float PipeVolumeM3 = 0.5f;      // roughly the hydroponics loop's pipe volume
    private const float RoomVolumeM3 = 250f;
    private const float StartTempK = 293.15f;
    private const float ValvePermeability = 0.5f; // NutrientStorage ValvePermeability
    private const float GameTickSeconds = 4f / 60f;

    private const float SetpointKpa = 200f;       // NutrientStorage Regulator default
    private const float OldSetpointKpa = 120f;    // ... before the loop
    private const float LiquidPumpRate = 2_000_000f; // circulationRateUMolesPerSecond: 2 mol/s, ~36 mL/s
    private const float PumpHeadKpa = 20f;        // circulationHeadKpa
    private const float PumpRatedWatts = 50f;     // NutrientStorage CompPowerTrader

    /// <summary>Photobioreactor water draw: 64,000 uMol/s each.</summary>
    private const float ReactorDemandUMolPerSec = 64_000f;

    private const long LiquidWaterUMoles = 10_000_000_000L;   // FillNutrientHolder: 10,000 mol
    private const long CarrierUMoles = 250_000_000L;          // 210 mol N2 + 40 mol KCl ~= 100 kPa
    private const long OldCarrierUMoles = 30_000_000_000L;    // 25,000 N2 + 5,000 KCl ~= 12,000 kPa

    private const double CondensedWaterCp = 3 * 3 * 8.314462618;
    private const double CondensedKClCp = 3 * 2 * 8.314462618;
    private const float KClSolubility = 4.6f;     // mol per kg of water at 20 C, as the mod's def
    private const double VaporWaterCv = 25.3;

    /// <summary>
    /// Energy a mole of vapor holds over the liquid, on the model's basis: the Antoine latent heat
    /// at 298.15 K, less the sensible heat the two phases' capacities already count there
    /// (ComputePhaseTransitions.LatentReferenceK).
    /// </summary>
    private const double HVap = 1838.675 * 8.314462618 * 2.302585093 + (CondensedWaterCp - VaporWaterCv) * 298.15;

    // ------------------------------------------------------------------------------------
    // The original failure

    /// <summary>
    /// The old design: a dead-end line fed by a regulated port in the tank's gas space, from the
    /// ~12,000 kPa fill, delivers almost none of the water seven reactors need.
    /// </summary>
    [Test]
    public void OldDesign_DeadEndLineFromGasSpace_StarvesSevenReactors()
    {
      var faces = new List<RegionFaceLink>
      {
        PortFace(flowDir: 0, pumpRate: 0f, regulatorKpa: OldSetpointKpa, portDepth: 0f),
        TankShellFace()
      };
      using (var manager = CreateSim(out var grid, faces))
      {
        Seed(grid, OldCarrierUMoles);

        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);
        var result = Run(manager, grid, seconds: 300f, demandUMolPerSec: 7 * ReactorDemandUMolPerSec);

        Assert.Less(result.DeliveredFraction, 0.1f,
            $"A dead-end line from the old fill should starve seven reactors. Delivered {result.DeliveredFraction:P1} of demand.");
      }
    }

    // ------------------------------------------------------------------------------------
    // The liquid loop

    /// <summary>Pumping liquid, one tank carries twenty reactors: far past the ~7 the vapor route could.</summary>
    [Test]
    public void LiquidLoop_SuppliesTwentyReactors()
    {
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate))
      {
        Seed(grid, CarrierUMoles);

        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);
        var result = Run(manager, grid, seconds: 300f, demandUMolPerSec: 20 * ReactorDemandUMolPerSec);

        Assert.Greater(result.DeliveredFraction, 0.95f,
            $"The liquid loop should keep twenty reactors supplied. Delivered {result.DeliveredFraction:P1} of demand.");
      }
    }

    /// <summary>
    /// Drinking liquid costs the tank no latent heat. The vapor route chilled it by ~2.3 kW per
    /// reactor; twenty reactors on liquid must leave it at room temperature.
    /// </summary>
    [Test]
    public void LiquidLoop_UnderLoad_TankStaysAtRoomTemperature()
    {
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate))
      {
        Seed(grid, CarrierUMoles);

        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);
        Run(manager, grid, seconds: 300f, demandUMolPerSec: 20 * ReactorDemandUMolPerSec);

        float tankTempK = grid.RegionPhysicsBuffer.TemperatureK[TankRegion];
        Assert.Less(math.abs(tankTempK - StartTempK), 1f,
            $"Pumping liquid should not cool the tank. {StartTempK} -> {tankTempK:F2} K");
      }
    }

    /// <summary>Every mole the consumers draw comes out of the system's water: transport creates none.</summary>
    [Test]
    public void LiquidLoop_UnderLoad_ConservesWater()
    {
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate))
      {
        Seed(grid, CarrierUMoles);

        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);
        long waterBefore = TotalWater(grid);

        var result = Run(manager, grid, seconds: 300f, demandUMolPerSec: 20 * ReactorDemandUMolPerSec);

        long waterAfter = TotalWater(grid);
        Assert.Greater(result.DeliveredUMol, 0.0, "Precondition: the consumers drew water");
        Assert.AreEqual(result.DeliveredUMol, waterBefore - waterAfter, result.DeliveredUMol * 0.01,
            $"Every mole delivered must come out of the system's water. Delivered {result.DeliveredUMol:F0}, " +
            $"water fell by {waterBefore - waterAfter}.");
      }
    }

    /// <summary>
    /// Idle, the pump floods the line and then stops: it fills to the transport cap and no further,
    /// and the line's gas stays at the tank's pressure through the vent, under the setpoint. A
    /// 50 L line, so 2 mol/s (36 mL/s) floods it inside the run.
    /// </summary>
    [Test]
    public void LiquidLoop_Idle_FloodsLineWithoutOverfilling()
    {
      const float smallLineM3 = 0.05f;
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate, pipeVolumeM3: smallLineM3))
      {
        Seed(grid, CarrierUMoles);
        Run(manager, grid, seconds: 2000f, demandUMolPerSec: 0f);

        float fill = grid.RegionPhysicsBuffer.LiquidVolumeM3[PipeRegion] / smallLineM3;
        Assert.Greater(fill, 0.5f, $"The pump should flood the line. Liquid fills {fill:P0} of it.");
        Assert.LessOrEqual(fill, SolarWeb.Pneuma.MathA.LiquidMath.MaxLiquidFillFraction + 0.01f,
            $"Transport must stop at the fill cap. Liquid fills {fill:P0} of the line.");

        float pipeKpa = grid.RegionGasComposition.PressureKpa[PipeRegion];
        Assert.Less(pipeKpa, SetpointKpa, $"The line must stay under the setpoint. Pressure: {pipeKpa:F1} kPa");
      }
    }

    /// <summary>Pumping ~36 mL/s against a few kPa is a small pump's job.</summary>
    [Test]
    public void LiquidLoop_PumpWorkStaysWithinRating()
    {
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate))
      {
        Seed(grid, CarrierUMoles);
        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);
        var result = Run(manager, grid, seconds: 300f, demandUMolPerSec: 20 * ReactorDemandUMolPerSec);

        Assert.Less(result.PumpWatts, PumpRatedWatts,
            $"Pump work must stay within the {PumpRatedWatts} W motor. Measured {result.PumpWatts:F1} W.");
      }
    }

    /// <summary>
    /// With the pump off the loop is closed (tank, line and room, nothing crossing the boundary), so
    /// its energy (gas, liquid, structure, and the latent heat held by vapor) must stay constant.
    /// </summary>
    [Test]
    public void PassiveLoop_Idle_ConservesEnergy()
    {
      using (var manager = CreateLoopSim(out var grid, pumpRate: 0f))
      {
        Seed(grid, CarrierUMoles);
        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);

        double before = Energy(grid);
        Run(manager, grid, seconds: 240f, demandUMolPerSec: 0f);
        double drift = Energy(grid) - before;

        Assert.Less(math.abs(drift), 5_000.0,
            $"A closed, idle loop must conserve energy. It drifted by {drift / 1000:F1} kJ over 240 s.");
      }
    }

    /// <summary>
    /// Pumping liquid, the loop's energy changes by exactly the work done on it. Liquid moved
    /// between regions now carries its heat and its displacement work, so nothing else may appear.
    /// </summary>
    [Test]
    public void LiquidLoop_WhileFilling_GainsOnlyPumpWork()
    {
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate))
      {
        Seed(grid, CarrierUMoles);
        Run(manager, grid, seconds: 5f, demandUMolPerSec: 0f);

        double before = Energy(grid);
        var result = Run(manager, grid, seconds: 120f, demandUMolPerSec: 0f);
        double drift = Energy(grid) - before - result.PumpWorkJ;

        Assert.Greater(grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, PipeRegion)], 0L,
            "Precondition: liquid was pumped");
        Assert.Less(math.abs(drift), 3_000.0,
            $"Energy must change by the pump's work ({result.PumpWorkJ / 1000:F2} kJ). " +
            $"It was off by {drift / 1000:F1} kJ over 120 s.");
      }
    }

    // ------------------------------------------------------------------------------------
    // Ports and the liquid surface

    /// <summary>
    /// A port above the liquid passes gas, plus spray. Pumping from the tank's gas space must not
    /// slosh its pool into the line.
    /// </summary>
    [Test]
    public void TopPort_PassesNoLiquid()
    {
      var faces = new List<RegionFaceLink>
      {
        PortFace(flowDir: 1, pumpRate: 30_000_000f, regulatorKpa: SetpointKpa, portDepth: 0f, headKpa: 5f),
        PortFace(flowDir: 0, pumpRate: 0f, regulatorKpa: -1f, portDepth: 0f),
        TankShellFace()
      };
      using (var manager = CreateSim(out var grid, faces))
      {
        Seed(grid, CarrierUMoles);
        Run(manager, grid, seconds: 300f, demandUMolPerSec: 0f);

        double pipeLiquidMol = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, PipeRegion)] / 1e6;
        Assert.Less(pipeLiquidMol, 1.0,
            $"A port in the gas space should not carry the pool. {pipeLiquidMol:F1} mol of liquid ended up in the line.");
      }
    }

    /// <summary>
    /// A port under the liquid passes liquid only: none of the tank's gas reaches the line through
    /// it. The line starts at the tank's pressure in a different gas (O2), so any N2 found there
    /// came through the port.
    /// </summary>
    [Test]
    public void SubmergedPort_PassesNoGas()
    {
      var faces = new List<RegionFaceLink>
      {
        PortFace(flowDir: 1, pumpRate: LiquidPumpRate, regulatorKpa: SetpointKpa, portDepth: 1f, headKpa: PumpHeadKpa),
        TankShellFace()
      };
      using (var manager = CreateSim(out var grid, faces))
      {
        Seed(grid, CarrierUMoles, seedLine: false);
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, PipeRegion)] = CarrierUMoles * 5 / 61; // ~0.5/6.1 of the tank's
        grid.RecalculateRegionPressure(PipeRegion);
        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f);

        long pipeN2 = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, PipeRegion)];
        long pipeLiquid = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, PipeRegion)];
        Assert.Greater(pipeLiquid, 0L, "Precondition: the submerged port pumped liquid");
        Assert.AreEqual(0L, pipeN2, "No carrier gas may pass a port under the liquid surface");
      }
    }

    // ------------------------------------------------------------------------------------
    // Liquid flow between pipes, and the heat it carries

    /// <summary>
    /// Liquid in a partly flooded pipe flows to a lower-pressure pipe, carrying its heat. Gas flows
    /// too and heats the cold pipe by itself, so the check is against the same pipes run dry with
    /// the same gas space: warm liquid arriving must leave the cold pipe warmer still, and the
    /// system's energy must not change. Before this, liquid crossed faces with no heat at all.
    /// </summary>
    [Test]
    public void FloodedPipe_DrainsToLowerPressure_CarryingItsHeat()
    {
      float wetEnd = DrainColdPipe(wet: true, out long coldLiquid, out double wetDrift);
      float dryEnd = DrainColdPipe(wet: false, out _, out double dryDrift);

      Assert.Greater(coldLiquid, 100_000_000L, "Liquid should drain from the high-pressure pipe into the low one");
      Assert.Greater(wetEnd, dryEnd + 5f,
          $"Warm liquid arriving should heat the cold pipe beyond what the gas alone does. Wet {wetEnd:F1} K, dry {dryEnd:F1} K");
      // The liquid carries ~9 MJ of sensible heat between the pipes (n * c * 40 K); the energy it
      // adds over the dry run's must be a rounding error against that. Measured: ~0.02%.
      double carriedJ = coldLiquid * 1e-6 * CondensedWaterCp * (330.0 - 290.0);
      Assert.Less(math.abs(wetDrift - dryDrift), carriedJ * 1e-3,
          $"Liquid transport must conserve energy. Drift {wetDrift / 1000:F2} kJ wet against {dryDrift / 1000:F2} kJ dry " +
          $"over 20 s, with {carriedJ / 1e6:F1} MJ carried.");
    }

    /// <summary>Hot pipe (330 K, ~300 kPa of N2, optionally 40% liquid water) draining into a cold dry one (290 K, ~100 kPa).</summary>
    private static float DrainColdPipe(bool wet, out long coldLiquid, out double drift)
    {
      const int Hot = 0, Cold = 1;
      const float hotGasSpaceM3 = 0.3f;
      var faces = new List<RegionFaceLink>
      {
        new RegionFaceLink
        {
          RegionA = Hot, RegionB = Cold,
          TotalPermeability = 1f, TotalConductance = 0f, TotalSurfaceArea = 1f,
          FlowDirection = 0, RegulatorKpa = -1f,
          MinCollisionDiameter = 0f, MaxCollisionDiameter = float.MaxValue
        }
      };
      // Dry, the hot pipe is just its gas space; wet, it is 0.5 m^3 with ~0.2 m^3 of water.
      float hotVolume = wet ? 0.5f : hotGasSpaceM3;
      using (var manager = CreateSim(out var grid, faces, volumes: new[] { hotVolume, 0.5f, 1f },
                                     temperatures: new[] { 330f, 290f, StartTempK }, pooledTank: false))
      {
        for (int g = 0; g < grid.GasCount; g++)
          grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, RoomRegion)] = 0;

        if (wet) grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, Hot)] = 11_000_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, Hot)] = 33_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, Cold)] = 20_000_000L;
        for (int r = 0; r < 3; r++) grid.RecalculateRegionPressure(r);

        Run(manager, grid, seconds: GameTickSeconds, demandUMolPerSec: 0f, drawFrom: -1);
        double before = Energy(grid, regions: 2);
        Run(manager, grid, seconds: 20f, demandUMolPerSec: 0f, drawFrom: -1);
        drift = Energy(grid, regions: 2) - before;

        coldLiquid = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, Cold)];
        return grid.RegionPhysicsBuffer.TemperatureK[Cold];
      }
    }

    // ------------------------------------------------------------------------------------
    // Dissolved nutrients

    /// <summary>KCl dissolved in the tank's water rides the pumped liquid into the line at the tank's concentration.</summary>
    [Test]
    public void DissolvedNutrient_RidesTheLiquidLoop()
    {
      using (var manager = CreateLoopSim(out var grid, LiquidPumpRate))
      {
        Seed(grid, CarrierUMoles);
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(KCl, TankRegion)] = 40_000_000L; // ~0.22 mol/kg
        float tankMolality = Molality(grid, TankRegion);

        Run(manager, grid, seconds: 300f, demandUMolPerSec: 0f);

        float lineMolality = Molality(grid, PipeRegion);
        Assert.Greater(grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(KCl, PipeRegion)], 0L,
            "Dissolved KCl should reach the line with the water");
        Assert.AreEqual(tankMolality, lineMolality, tankMolality * 0.05f,
            $"The line should carry the tank's solution. Tank {tankMolality:F3}, line {lineMolality:F3} mol/kg.");
        Assert.AreEqual(0L, grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(KCl, PipeRegion)],
            "None of it should travel as gas");
      }
    }

    /// <summary>
    /// Solid KCl dissolves up to its solubility and the rest stays solid; adding water dissolves
    /// more, and taking water away precipitates it again.
    /// </summary>
    [Test]
    public void Solute_DissolvesToSolubility_AndPrecipitatesWhenConcentrated()
    {
      var faces = new List<RegionFaceLink> { TankShellFace() };
      using (var manager = CreateSim(out var grid, faces))
      {
        int water = grid.GetRegionUMoleIndex(H2O, TankRegion);
        int salt = grid.GetRegionUMoleIndex(KCl, TankRegion);
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = CarrierUMoles;
        grid.LiquidComposition.uMoles[water] = 1_000_000_000L;  // 18.0 kg
        grid.SolidComposition.uMoles[salt] = 200_000_000L;
        grid.RecalculateRegionPressure(TankRegion);

        Run(manager, grid, seconds: 30f, demandUMolPerSec: 0f, drawFrom: -1);
        double saturated = KClSolubility * 18.015;
        Assert.AreEqual(saturated, grid.LiquidComposition.uMoles[salt] / 1e6, saturated * 0.02,
            "Solid should dissolve up to the solubility limit");
        Assert.AreEqual(200.0 - saturated, grid.SolidComposition.uMoles[salt] / 1e6, saturated * 0.02,
            "The rest should stay solid");

        grid.LiquidComposition.uMoles[water] += 1_000_000_000L;
        Run(manager, grid, seconds: 30f, demandUMolPerSec: 0f, drawFrom: -1);
        Assert.AreEqual(2 * saturated, grid.LiquidComposition.uMoles[salt] / 1e6, saturated * 0.04,
            "Twice the water should dissolve twice the salt");

        grid.LiquidComposition.uMoles[water] = 500_000_000L;
        Run(manager, grid, seconds: 30f, demandUMolPerSec: 0f, drawFrom: -1);
        Assert.AreEqual(saturated / 2, grid.LiquidComposition.uMoles[salt] / 1e6, saturated * 0.02,
            "Taking water away should precipitate the excess");
        Assert.AreEqual(200.0, (grid.LiquidComposition.uMoles[salt] + grid.SolidComposition.uMoles[salt]) / 1e6, 1e-3,
            "Dissolving and precipitating must conserve the salt");
      }
    }

    /// <summary>Raoult's law: water over a brine holds a lower vapor pressure than over pure water.</summary>
    [Test]
    public void Brine_HoldsLowerVaporPressure()
    {
      float pure = EquilibriumVaporShare(dissolvedKClUMoles: 0L);
      float brine = EquilibriumVaporShare(dissolvedKClUMoles: 80_000_000L); // water is 1000/1080 of the liquid

      Assert.AreEqual(1f, pure, 0.03f, $"Over pure water the vapor should reach saturation. Got {pure:P1} of pSat.");
      Assert.AreEqual(1000f / 1080f, brine, 0.03f, $"Over the brine it should reach the water's share of it. Got {brine:P1} of pSat.");
    }

    /// <summary>Vapor partial pressure over a sealed tank's liquid, as a fraction of pSat at its temperature.</summary>
    private static float EquilibriumVaporShare(long dissolvedKClUMoles)
    {
      var faces = new List<RegionFaceLink> { TankShellFace() };
      using (var manager = CreateSim(out var grid, faces))
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = CarrierUMoles;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] = 1_000_000_000L;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(KCl, TankRegion)] = dissolvedKClUMoles;
        grid.RecalculateRegionPressure(TankRegion);

        Run(manager, grid, seconds: 120f, demandUMolPerSec: 0f, drawFrom: -1);

        float t = grid.RegionPhysicsBuffer.TemperatureK[TankRegion];
        float pSat = math.pow(10f, 5.40221f - 1838.675f / (-31.737f + t)) * 100f;
        long total = grid.RegionGasComposition.TotalUMoles[TankRegion];
        float vapor = grid.RegionGasComposition.PressureKpa[TankRegion]
                    * (float)((double)grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] / total);
        return vapor / pSat;
      }
    }

    /// <summary>Dissolved KCl per kg of the region's water.</summary>
    private static float Molality(AtmosphereGrid grid, int region)
    {
      double waterKg = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, region)] * 1e-9 * 18.015;
      if (waterKg <= 0) return 0f;
      return (float)(grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(KCl, region)] * 1e-6 / waterKg);
    }

    // ------------------------------------------------------------------------------------
    // Gas pumps

    /// <summary>
    /// A gas pump circulating a dry loop adds exactly its own work. Flow work used to integrate a
    /// continuous adiabatic path that disagreed with the mixing term about the temperature crossing
    /// gas arrives at, and the mismatch created energy wherever net flow swung from tick to tick:
    /// at 5 kPa of head this loop gained 13 kJ more than the pump's 45 kJ over 240 s.
    /// </summary>
    [TestCase(2f)]
    [TestCase(5f)]
    [TestCase(10f)]
    public void PumpedGasLoop_GainsOnlyPumpWork(float headKpa)
    {
      var faces = new List<RegionFaceLink>
      {
        PortFace(flowDir: 0, pumpRate: 0f, regulatorKpa: SetpointKpa, portDepth: 0f),
        PortFace(flowDir: -1, pumpRate: 30_000_000f, regulatorKpa: 23_750f, portDepth: 0f, headKpa: headKpa),
        TankShellFace()
      };
      using (var manager = CreateSim(out var grid, faces))
      {
        Seed(grid, CarrierUMoles);
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] = 0;
        for (int r = 0; r < 3; r++) grid.RecalculateRegionPressure(r);
        Run(manager, grid, seconds: 60f, demandUMolPerSec: 0f, drawFrom: -1);

        double before = Energy(grid);
        var result = Run(manager, grid, seconds: 240f, demandUMolPerSec: 0f, drawFrom: -1);
        double excess = Energy(grid) - before - result.PumpWorkJ;

        Assert.Greater(result.PumpWorkJ, 0.0, "Precondition: the pump did work");
        Assert.Less(math.abs(excess), 3_000.0,
            $"The loop must gain exactly the pump's work ({result.PumpWorkJ / 1000:F1} kJ). It was off by {excess / 1000:F1} kJ.");
      }
    }

    // ------------------------------------------------------------------------------------

    /// <summary>
    /// Total internal energy: gas, liquid, structure, and the latent heat of vapor. Counted from the
    /// moles actually held, per gas, rather than TotalUMoles and MixtureMolarCp: those are
    /// start-of-tick snapshots, and a tick that moves a lot of gas leaves them well out of date.
    /// </summary>
    private static double Energy(AtmosphereGrid grid, int regions = 3)
    {
      var p = grid.RegionPhysicsBuffer;
      double e = 0;
      for (int r = 0; r < regions; r++)
      {
        double gasCapacity = 0;
        for (int g = 0; g < grid.GasCount; g++)
          gasCapacity += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] * 1e-6 * GasCv[g];
        double vac = p.RegionVolumes[r] / 2.5 * SolarWeb.Pneuma.MathA.ThermalMath.VacuumCapacityPerCellJK;

        // Liquid and solid, 3R per atom as ThermalMath counts them.
        int w = grid.GetRegionUMoleIndex(H2O, r);
        int k = grid.GetRegionUMoleIndex(KCl, r);
        double condensed = (grid.LiquidComposition.uMoles[w] + grid.SolidComposition.uMoles[w]) * 1e-6 * CondensedWaterCp
                         + (grid.LiquidComposition.uMoles[k] + grid.SolidComposition.uMoles[k]) * 1e-6 * CondensedKClCp;

        e += (gasCapacity + vac + condensed) * p.TemperatureK[r];
        e += p.EnclosingThermalCapacity[r] * p.EnclosingTemperatureK[r];
        e += p.InternalMassThermalCapacity[r] * p.InternalMassTemperatureK[r];
        e += grid.RegionGasComposition.uMoles[w] * 1e-6 * HVap;
      }
      return e;
    }

    /// <summary>Cv of N2, O2, H2O, KCl as the fixture defines them.</summary>
    private static readonly double[] GasCv = { 20.8, 21.1, VaporWaterCv, 51.3 - 8.314 };

    private struct RunResult
    {
      public double DemandedUMol;
      public double DeliveredUMol;
      public double PumpWorkJ;
      public double Seconds;
      public float DeliveredFraction => DemandedUMol > 0 ? (float)(DeliveredUMol / DemandedUMol) : 1f;
      public double PumpWatts => Seconds > 0 ? PumpWorkJ / Seconds : 0;
    }

    /// <summary>
    /// Steps the simulation, drawing water from a region between steps the way GasRefueler does:
    /// liquid first, then vapor, up to the demand. Pump work counts both the gas pump's compression
    /// and the liquid pump's lift, wherever they land.
    /// </summary>
    private static RunResult Run(AtmosphereManager manager, AtmosphereGrid grid, float seconds, float demandUMolPerSec,
                                 int drawFrom = PipeRegion)
    {
      var result = new RunResult();
      int ticks = math.max(1, (int)math.round(seconds / GameTickSeconds));

      for (int i = 0; i < ticks; i++)
      {
        manager.Tick(GameTickSeconds);
        result.Seconds += GameTickSeconds;
        for (int r = 0; r < 3; r++)
        {
          result.PumpWorkJ += grid.RegionPhysicsBuffer.PumpWorkJoules[r];
          result.PumpWorkJ += grid.RegionPhysicsBuffer.LiquidPumpWorkJ[r];
        }

        if (demandUMolPerSec <= 0f || drawFrom < 0) continue;
        int idx = grid.GetRegionUMoleIndex(H2O, drawFrom);
        double want = demandUMolPerSec * GameTickSeconds;
        long fromLiquid = (long)math.min(want, grid.LiquidComposition.uMoles[idx]);
        grid.LiquidComposition.uMoles[idx] -= fromLiquid;
        long fromGas = (long)math.min(want - fromLiquid, grid.RegionGasComposition.uMoles[idx]);
        if (fromGas > 0) grid.RegionGasComposition.uMoles[idx] -= fromGas;
        grid.RecalculateRegionPressure(drawFrom);
        result.DemandedUMol += want;
        result.DeliveredUMol += fromLiquid + fromGas;
      }
      return result;
    }

    /// <summary>
    /// Fills the tank with carrier over its water and, unless told otherwise, the line with carrier
    /// at the tank's pressure: a real line is never a vacuum, and filling one from empty is a gas
    /// transient these tests are not about.
    /// </summary>
    private static void Seed(AtmosphereGrid grid, long carrierUMoles, bool seedLine = true)
    {
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = carrierUMoles;
      if (seedLine)
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, PipeRegion)] =
            (long)(carrierUMoles * (double)(grid.RegionPhysicsBuffer.RegionVolumes[PipeRegion] / TankVolumeM3));
      grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] = LiquidWaterUMoles;
      for (int r = 0; r < 3; r++) grid.RecalculateRegionPressure(r);
    }

    private static long TotalWater(AtmosphereGrid grid)
    {
      long sum = 0;
      foreach (int region in new[] { TankRegion, PipeRegion })
      {
        int idx = grid.GetRegionUMoleIndex(H2O, region);
        sum += grid.RegionGasComposition.uMoles[idx];
        sum += grid.LiquidComposition.uMoles[idx];
        sum += grid.SolidComposition.uMoles[idx];
      }
      return sum;
    }

    /// <summary>A port face between the tank (A) and the pipe (B).</summary>
    private static RegionFaceLink PortFace(sbyte flowDir, float pumpRate, float regulatorKpa, float portDepth,
                                           float headKpa = 0f)
    {
      return new RegionFaceLink
      {
        RegionA = TankRegion, RegionB = PipeRegion,
        TotalPermeability = ValvePermeability, TotalConductance = 0.01f, TotalSurfaceArea = 1f,
        FlowDirection = flowDir, ActivePumpRate = pumpRate, MaxPumpPressureKpa = pumpRate > 0f ? headKpa : 0f,
        RegulatorKpa = regulatorKpa, PortDepthA = portDepth,
        MinCollisionDiameter = 0f, MaxCollisionDiameter = float.MaxValue
      };
    }

    /// <summary>Tank shell to room: airtight, conductance ~= a 2x2 steel tank.</summary>
    private static RegionFaceLink TankShellFace()
    {
      return new RegionFaceLink
      {
        RegionA = TankRegion, RegionB = RoomRegion, FaceType = 0,
        TotalPermeability = 0f, TotalConductance = 8.8f, TotalSurfaceArea = 4f,
        FlowDirection = 0, ActivePumpRate = 0f, RegulatorKpa = -1f,
        MinCollisionDiameter = 0f, MaxCollisionDiameter = float.MaxValue
      };
    }

    /// <summary>The nutrient tank as Kalyphos builds it: pumped bottom outlet, vented top return.</summary>
    private static AtmosphereManager CreateLoopSim(out AtmosphereGrid grid, float pumpRate,
                                                   float pipeVolumeM3 = PipeVolumeM3)
    {
      var faces = new List<RegionFaceLink>
      {
        PortFace(flowDir: 1, pumpRate: pumpRate, regulatorKpa: SetpointKpa, portDepth: 1f, headKpa: PumpHeadKpa),
        PortFace(flowDir: 0, pumpRate: 0f, regulatorKpa: -1f, portDepth: 0f),
        TankShellFace()
      };
      return CreateSim(out grid, faces, volumes: new[] { TankVolumeM3, pipeVolumeM3, RoomVolumeM3 });
    }

    /// <summary>
    /// Three regions: tank (pooled), pipe and room by default, with the given faces. Gas starts
    /// empty except the room's air; tests seed the rest.
    /// </summary>
    private static AtmosphereManager CreateSim(out AtmosphereGrid grid, List<RegionFaceLink> faces,
                                               float[]? volumes = null, float[]? temperatures = null,
                                               bool pooledTank = true)
    {
      volumes ??= new[] { TankVolumeM3, PipeVolumeM3, RoomVolumeM3 };
      temperatures ??= new[] { StartTempK, StartTempK, StartTempK };

      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
        new AtomDefinition { Name = "Chlorine", Symbol = "Cl", AtomicNumber = 17, Properties = new AtomicProperties { AtomicMass_u = 35.45f } },
        new AtomDefinition { Name = "Potassium", Symbol = "K", AtomicNumber = 19, Properties = new AtomicProperties { AtomicMass_u = 39.098f } }
      };
      var gases = new List<GasDefinition>
      {
        new GasDefinition
        {
          Id = N2, Name = "N2", ChemicalFormula = "N2",
          Properties = new GasProperties
          {
            MolarMass = 28.014f, CollisionDiameterAngstroms = 3.64f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 29.1f, MolarHeatCapacityCv = 20.8f
          }
        },
        new GasDefinition
        {
          Id = O2, Name = "O2", ChemicalFormula = "O2",
          Properties = new GasProperties
          {
            MolarMass = 31.999f, CollisionDiameterAngstroms = 3.46f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 29.4f, MolarHeatCapacityCv = 21.1f
          }
        },
        new GasDefinition
        {
          Id = H2O, Name = "Water", ChemicalFormula = "H2O",
          Properties = new GasProperties
          {
            MolarMass = 18.015f, CollisionDiameterAngstroms = 2.641f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 33.6f, MolarHeatCapacityCv = 25.3f,
            // Same constants as the mod's Water def: log10(P_bar) = A - B/(C + T_K)
            AntoineA = 5.40221f, AntoineB = 1838.675f, AntoineC = -31.737f,
            BoilingPoint_K = 373.15f, MeltingPoint_K = 273.15f,
            LiquidMolarVolume_m3 = 1.807e-5f
          }
        },
        new GasDefinition
        {
          // As the mod's def: a nutrient salt, dissolved in the water rather than ever molten.
          Id = KCl, Name = "Potassium Chloride", ChemicalFormula = "KCl",
          Properties = new GasProperties
          {
            MolarMass = 74.551f, CollisionDiameterAngstroms = 4.5f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 51.3f, MolarHeatCapacityCv = 51.3f - 8.314f,
            MeltingPoint_K = 1043f,
            LiquidMolarVolume_m3 = 2.7e-5f,
            SolubilityMolPerKgSolvent = KClSolubility
          }
        }
      };

      var config = new SimulationConfig
      {
        MapWidth = 3,
        MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = StartTempK,
          TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = 0, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = 1, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 2, WorldPos = new WorldPos(2, 0), RegionIndex = 2, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = 0, RoomID = -1, TemperatureK = temperatures[0], RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = 1, RoomID = -1, TemperatureK = temperatures[1], RegionCells = new List<int> { 1 } },
          new RegionInitializationData { SimIndex = 2, RoomID = 1, TemperatureK = temperatures[2], RegionCells = new List<int> { 2 } }
        },
        RegionFaces = faces,
        RegionFaceCellPairOffsets = new List<int>(),
        RegionFaceCellPairCounts = new List<int>(),
        RegionFaceCellSimA = new List<int>(),
        RegionFaceCellSimB = new List<int>()
      };
      foreach (var face in faces)
      {
        config.RegionFaceCellPairOffsets.Add(config.RegionFaceCellSimA.Count);
        config.RegionFaceCellPairCounts.Add(1);
        config.RegionFaceCellSimA.Add(face.RegionA);
        config.RegionFaceCellSimB.Add(face.RegionB);
      }

      const int cells = 3;
      config.CellThermalConductivity = new float[cells] { 0.1f, 0.1f, 0.1f };
      config.CellThermalCapacity = new float[cells] { 1000f, 1000f, 1000f };
      config.CellStructuralConductance = new float[cells] { 0.1f, 0.1f, 0.1f };
      config.CellGasPermeability = new float[cells] { 1.0f, 1.0f, 1.0f };
      config.CellFlowArea = new float[cells] { 1.0f, 1.0f, 1.0f };
      config.CellMaxPressureDeltaKpa = new float[cells] { 100000f, 100000f, 100000f };
      config.CellMinColDia = new float[cells];
      config.CellMaxColDia = new float[cells] { 10f, 10f, 10f };
      config.CellPumpRate = new float[cells];
      config.CellFlowDirX = new sbyte[cells];
      config.CellFlowDirZ = new sbyte[cells];
      config.CellTopPermeability = new float[cells];
      config.CellTopConductivity = new float[cells];
      config.CellBottomPermeability = new float[cells];
      config.CellBottomConductivity = new float[cells];
      config.CellTopRadiativeConductivity = new float[cells];
      config.CellBottomRadiativeConductivity = new float[cells];
      config.CellTopCapacity = new float[cells];
      config.CellBottomCapacity = new float[cells];
      config.CellRadiativeConductivity = new float[cells];
      config.CellFlags = new byte[cells] { 0x08, 0x08, 0x08 }; // bit3 = isSimulated
      config.CellFaces = new List<FaceLink>();
      config.LinkOffsets = new int[0];
      config.LinkCounts = new int[0];
      config.LinkStartWorldIndices = new int[0];
      config.LinkDirections = new int3[0];

      var gasRegistry = new GasRegistry();
      var atomicRegistry = new AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
      gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

      grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);

      // Virtual regions take their volume from the building, not the cell count.
      for (int r = 0; r < 3; r++) grid.RegionPhysicsBuffer.RegionVolumes[r] = volumes[r];

      // PipeNetworkMapper marks every holder region as holding a settled pool.
      if (pooledTank) grid.RegionPhysicsBuffer.RetainsLiquidPool[TankRegion] = 1;

      for (int g = 0; g < grid.GasCount; g++)
        for (int r = 0; r < 3; r++)
          grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] = 0;

      // Room holds plain air (~101 kPa in 250 m^3) as the tank's thermal sink.
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RoomRegion)] = 8_200_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, RoomRegion)] = 2_200_000_000L;
      for (int r = 0; r < 3; r++) grid.RecalculateRegionPressure(r);

      return manager;
    }
  }
}
