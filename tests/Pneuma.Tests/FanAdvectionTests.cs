using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class FanAdvectionTests
  {
    private const float Dt = 4f / 60f; // 15 Hz sim tick (4 RimWorld ticks)
    private const float AmbientK = 293.15f;
    private const float StdPressureKpa = 101.325f;

    [Test]
    public void JetProfile_MatchesAbramovichSchlichtingDecayAndGaussianSpread()
    {
      float d0 = 0.45f;
      float u0 = 5.0f;

      float uNear = FanJetMath.ComputeCellVelocityMS(1.0f, 0f, d0, u0);
      float uMid = FanJetMath.ComputeCellVelocityMS(4.0f, 0f, d0, u0);
      float uFar = FanJetMath.ComputeCellVelocityMS(8.0f, 0f, d0, u0);
      float uOffAxis = FanJetMath.ComputeCellVelocityMS(4.0f, 1.0f, d0, u0);
      float uVeryFar = FanJetMath.ComputeCellVelocityMS(60.0f, 0f, d0, u0);

      Assert.Greater(uNear, 0f, "Jet must have positive velocity near nozzle.");
      Assert.Greater(uMid, uFar, "Centerline velocity must decay with axial distance.");
      Assert.Greater(uMid, uOffAxis, "Off-axis velocity must decay via lateral Gaussian spread.");
      Assert.AreEqual(0f, uVeryFar, "Dissipated jet below cutoff must be zero.");
    }

    [Test]
    public void FanPower_MatchesActuatorDiskPhysics_AndDeratesInDenseAtmosphere()
    {
      // Tier 1 domestic fan: D0=0.45 m, U0=5.0 m/s, eta=0.35, P_idle=4 W, P_max=76 W
      FanJetMath.ComputeFanPowerAndVelocity(
        0.45f, 5.0f, FanJetMath.StandardAirDensityKgM3, 0.35f, 4f, 76f,
        out float domVel, out float domW);
      Assert.AreEqual(5.0f, domVel, 1e-4f);
      Assert.That(domW, Is.InRange(36f, 40f), "Domestic fan 1-atm power should be ~38 W.");

      // Tier 2 industrial blower: D0=0.85 m, U0=11.0 m/s, eta=0.55, P_idle=30 W, P_max=1720 W
      FanJetMath.ComputeFanPowerAndVelocity(
        0.85f, 11.0f, FanJetMath.StandardAirDensityKgM3, 0.55f, 30f, 1720f,
        out float indVel, out float indW);
      Assert.AreEqual(11.0f, indVel, 1e-4f);
      Assert.That(indW, Is.InRange(845f, 870f), "Industrial blower 1-atm power should be ~857 W.");

      // Vacuum: power drops to idle loss and aerodynamic velocity is zero.
      FanJetMath.ComputeFanPowerAndVelocity(
        0.45f, 5.0f, 0f, 0.35f, 4f, 76f,
        out float vacVel, out float vacW);
      Assert.AreEqual(0f, vacVel);
      Assert.AreEqual(4f, vacW, 1e-4f);

      // Dense alien atmosphere (5x density): motor caps at P_max and derates velocity as cube root.
      FanJetMath.ComputeFanPowerAndVelocity(
        0.45f, 5.0f, FanJetMath.StandardAirDensityKgM3 * 5f, 0.35f, 4f, 76f,
        out float denseVel, out float denseW);
      Assert.AreEqual(76f, denseW, 1e-3f, "Motor should cap at maxMotorPowerW in dense atmosphere.");
      Assert.Less(denseVel, 5.0f, "Exit velocity must derate in dense atmosphere.");
      Assert.Greater(denseVel, 2.5f, "Cube-root derating should retain substantial velocity.");
    }

    [Test]
    public void JetOcclusion_BlockedByWall_PassesThroughOpenDoorway()
    {
      using var manager = CreateOpenMapSim(width: 10, height: 3, out var grid);
      // Place a solid wall at x=4 across z=0,1,2 EXCEPT leave z=1 open as a doorway? First test full wall:
      for (int z = 0; z < 3; z++) manager.WindMap.BlocksWind[z * 10 + 4] = 1;

      manager.FanJetField.AddFan(new FanSource
      {
        OriginWorldIdx = 1 * 10 + 1, // (1, 1) blowing East (+X)
        Direction = new float2(1f, 0f),
        NozzleDiameterM = 0.85f,
        ExitVelocityMS = 11.0f,
        MaxRangeM = 12f,
        SpreadingRate = FanJetMath.DefaultSpreadingRate,
        CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
      });

      manager.Tick(Dt);

      Assert.Greater(manager.FanJetField.CellFanVelocity[1 * 10 + 3].x, 0.5f, "Cell before wall must receive jet.");
      Assert.AreEqual(0f, manager.FanJetField.CellFanVelocity[1 * 10 + 5].x, 1e-5f, "Cell behind solid wall must be occluded.");

      // Open doorway at (4, 1) and mark dirty.
      manager.WindMap.BlocksWind[1 * 10 + 4] = 0;
      manager.WindMap.MarkDirty(1 * 10 + 4);
      manager.Tick(Dt);

      Assert.Greater(manager.FanJetField.CellFanVelocity[1 * 10 + 6].x, 0.5f, "Jet must pass through open doorway.");
    }

    /// <summary>
    /// Only cells the last jets reached are zeroed. After walls, pressure and the fan list change, the
    /// field and the region air speed must equal, bit for bit, those of a sim that never saw the earlier jets.
    /// </summary>
    [Test]
    public void JetField_LeavesNothingBehind_WhenWallsPressureAndFansChange()
    {
      using var used = CreateOpenMapSim(width: 30, height: 9, out var grid);
      used.FanJetField.AddFan(Blower(4 * 30 + 1, new float2(1f, 0f)));
      used.FanJetField.AddFan(Blower(1 * 30 + 15, new float2(0f, 1f)));
      used.Tick(Dt);
      Assert.Greater(used.FanJetField.CellFanVelocity[4 * 30 + 9].x, 0f, "Control: the first jet reaches x=9");

      // A wall cuts the first jet short.
      used.WindMap.BlocksWind[4 * 30 + 5] = 1;
      used.WindMap.MarkDirty(4 * 30 + 5);
      used.Tick(Dt);

      // Vacuum stops every jet without anything marking the field dirty.
      var moles = grid.RegionGasComposition.uMoles.ToArray();
      for (int g = 0; g < grid.GasCount; g++) grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, 0)] = 0;
      used.Tick(Dt);
      for (int i = 0; i < used.FanJetField.CellFanVelocity.Length; i++)
        Assert.AreEqual(0f, math.lengthsq(used.FanJetField.CellFanVelocity[i]), $"Cell {i} must be still in vacuum.");
      for (int g = 0; g < grid.GasCount; g++)
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, 0)] = moles[grid.GetRegionUMoleIndex(g, 0)];

      // One new fan replaces both.
      var final = Blower(7 * 30 + 20, new float2(-1f, 0f));
      used.FanJetField.SetFans(new[] { final });
      used.Tick(Dt);

      using var fresh = CreateOpenMapSim(width: 30, height: 9, out var freshGrid);
      fresh.WindMap.BlocksWind[4 * 30 + 5] = 1;
      fresh.WindMap.MarkDirty();
      fresh.FanJetField.AddFan(final);
      fresh.Tick(Dt);

      Assert.That(used.FanJetField.CellFanVelocity.ToArray(), Is.EqualTo(fresh.FanJetField.CellFanVelocity.ToArray()));
      Assert.AreEqual(freshGrid.RegionPhysicsBuffer.MeanAirSpeedMS[0], grid.RegionPhysicsBuffer.MeanAirSpeedMS[0]);
      Assert.Greater(grid.RegionPhysicsBuffer.MeanAirSpeedMS[0], 0f, "Control: the final jet stirs the region");
    }

    private static FanSource Blower(int cell, float2 direction) => new FanSource
    {
      OriginWorldIdx = cell,
      Direction = direction,
      NozzleDiameterM = 0.85f,
      ExitVelocityMS = 11.0f,
      MaxRangeM = 12f,
      SpreadingRate = FanJetMath.DefaultSpreadingRate,
      CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
    };

    [Test]
    public void CorridorLoop_DrivesDirectionalCirculation_AndConservesMassExactly()
    {
      // 4-region closed loop (2x2 layout):
      //   R2(0,1) <-> R3(1,1)
      //      ^           ^
      //      v           v
      //   R0(0,0) ->  R1(1,0)   (fan at R0 blowing East into R1)
      using var manager = CreateFourRegionLoopSim(out var grid);

      // Seed a tracer pulse (O2 rich) in R0, pure N2 in R1, R2, R3 at identical pressure & temperature.
      int stride = grid.RegionStride;
      long totalR0 = grid.RegionGasComposition.TotalUMoles[0];
      grid.RegionGasComposition.uMoles[0 * stride + 0] = totalR0 / 2; // 50% N2
      grid.RegionGasComposition.uMoles[1 * stride + 0] = totalR0 - (totalR0 / 2); // 50% O2
      for (int r = 1; r < 4; r++)
      {
        long tot = grid.RegionGasComposition.TotalUMoles[r];
        grid.RegionGasComposition.uMoles[0 * stride + r] = tot; // 100% N2
        grid.RegionGasComposition.uMoles[1 * stride + r] = 0;   // 0% O2
      }

      long initialTotalMoles = SumAllRealMoles(grid);

      manager.FanJetField.AddFan(new FanSource
      {
        OriginWorldIdx = 0, // (0,0) in R0 blowing East (+X) into R1
        Direction = new float2(1f, 0f),
        NozzleDiameterM = 0.85f,
        ExitVelocityMS = 11.0f,
        MaxRangeM = 6f,
        SpreadingRate = FanJetMath.DefaultSpreadingRate,
        CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
      });

      bool prevLedger = AtmosphereManager.TransportMassLedgerEnabled;
      AtmosphereManager.TransportMassLedgerEnabled = true;
      try
      {
        // Sample during the transient (3 ticks) before fast 1-cell molecular diffusion flattens the loop.
        for (int t = 0; t < 3; t++) manager.Tick(Dt);
      }
      finally
      {
        AtmosphereManager.TransportMassLedgerEnabled = prevLedger;
      }

      long finalTotalMoles = SumAllRealMoles(grid);
      Assert.AreEqual(initialTotalMoles, finalTotalMoles, "Total gas mass must be conserved to the last micromole.");

      // Because the fan blows R0 -> R1, downstream R1 must receive more O2 tracer
      // than sideways R2 (symmetric under pure diffusion, asymmetric under directional advection!).
      long o2InR1 = grid.RegionGasComposition.uMoles[1 * stride + 1];
      long o2InR2 = grid.RegionGasComposition.uMoles[1 * stride + 2];
      Assert.Greater(o2InR1, o2InR2 * 1.05,
        $"Directional fan advection must carry more O2 downstream into R1 ({o2InR1}) than sideways into R2 ({o2InR2}).");
    }

    [Test]
    public void DeadEndRoom_StallsAtDynamicHead_WithoutOverpressure()
    {
      using var manager = CreateTwoRoomDeadEndSim(out var grid, tempA: 313.15f, tempB: 293.15f);

      manager.FanJetField.AddFan(new FanSource
      {
        OriginWorldIdx = 0, // R0 blowing East (+X) into dead-end R1
        Direction = new float2(1f, 0f),
        NozzleDiameterM = 0.85f,
        ExitVelocityMS = 11.0f,
        MaxRangeM = 10f,
        SpreadingRate = FanJetMath.DefaultSpreadingRate,
        CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
      });

      for (int t = 0; t < 120; t++) manager.Tick(Dt);

      float pA = grid.RegionGasComposition.PressureKpa[0];
      float pB = grid.RegionGasComposition.PressureKpa[1];
      Assert.Less(pB - pA, 0.5f, "Dead-end room must stall at realistic low fan static head (< 0.5 kPa), never overpressurize.");

      // Turbulent entrainment must also equalize temperature substantially between R0 and R1.
      float dT = math.abs(grid.RegionPhysicsBuffer.TemperatureK[0] - grid.RegionPhysicsBuffer.TemperatureK[1]);
      Assert.Less(dT, 10f, "Fan turbulent entrainment should rapidly mix temperature into dead-end room.");
    }

    [Test]
    public void VacuumRoom_ProducesZeroAdvectionAndZeroForcedConvection()
    {
      using var manager = CreateTwoRoomDeadEndSim(out var grid, tempA: 313.15f, tempB: 293.15f, pressureKpa: StdPressureKpa);
      // Evacuate both rooms to hard vacuum.
      int stride = grid.RegionStride;
      for (int g = 0; g < grid.GasCount; g++)
      {
        grid.RegionGasComposition.uMoles[g * stride + 0] = 0;
        grid.RegionGasComposition.uMoles[g * stride + 1] = 0;
      }
      grid.RegionGasComposition.TotalUMoles[0] = 0;
      grid.RegionGasComposition.TotalUMoles[1] = 0;
      grid.RegionGasComposition.PressureKpa[0] = 0f;
      grid.RegionGasComposition.PressureKpa[1] = 0f;

      manager.FanJetField.AddFan(new FanSource
      {
        OriginWorldIdx = 0,
        Direction = new float2(1f, 0f),
        NozzleDiameterM = 0.85f,
        ExitVelocityMS = 11.0f,
        MaxRangeM = 10f,
        SpreadingRate = FanJetMath.DefaultSpreadingRate,
        CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
      });

      for (int t = 0; t < 10; t++) manager.Tick(Dt);

      Assert.AreEqual(0f, manager.FanJetField.CellFanVelocity[0].x, 1e-6f);
      Assert.AreEqual(0f, grid.RegionFaceBuffer.FaceFanVelocityNormal[0], 1e-6f);
      Assert.AreEqual(0f, grid.RegionPhysicsBuffer.MeanAirSpeedMS[0], 1e-6f);
      Assert.AreEqual(0f, ThermalMath.ConvectiveShare(0f, 29.1f, 0.0234f, airSpeedMS: 5f), 1e-6f);
    }

    [Test]
    public void ForcedConvection_BoostsSurfaceHeatExchangeAndOperativeTemperature()
    {
      float gasK = 293.15f;
      float wallK = 333.15f;

      float opStill = ThermalMath.OperativeTemperatureK(gasK, StdPressureKpa, 29.1f, wallK, 0.0234f, airSpeedMS: 0f);
      float opFan = ThermalMath.OperativeTemperatureK(gasK, StdPressureKpa, 29.1f, wallK, 0.0234f, airSpeedMS: 4.0f);

      // Moving air raises convective share h_c / (h_c + h_r), pulling operative temperature closer to air temperature.
      Assert.Less(math.abs(opFan - gasK), math.abs(opStill - gasK),
        "Forced convection must shift operative temperature closer to air temperature.");

      // Verify full-sim structural wall-to-gas heat transfer runs faster with a fan than without.
      float deltaStill = RunWallCoolingTrial(withFan: false);
      float deltaFan = RunWallCoolingTrial(withFan: true);
      Assert.Greater(deltaFan, deltaStill * 1.5f,
        $"Fan forced convection must accelerate gas-to-wall heat exchange (still={deltaStill:F3} K, fan={deltaFan:F3} K).");
    }

    [Test]
    public void SingleRegionFan_JetEndsBeforeSeam_StillAdvectsIntoNextRegion()
    {
      // 16x1 strip: R0 spans x=0..11 (12 cells), R1 spans x=12..15 (4 cells), open seam at x=11 -> 12.
      // Fan sits at x=0 blowing East (+X) with MaxRangeM=5 so CellFanVelocity at x=11 is strictly 0.
      // Region-level momentum projection (RegionFanDriftVel) must still drive FaceFanVelocityNormal > 0
      // across the R0 -> R1 seam and conserve mass exactly.
      var (atoms, gases) = StandardAirDefs();
      var cellData = new List<CellInitializationData>(16);
      var r0Cells = new List<int>();
      var r1Cells = new List<int>();
      for (int x = 0; x < 16; x++)
      {
        int reg = x < 12 ? 0 : 1;
        cellData.Add(new CellInitializationData { WorldIndex = x, WorldPos = new WorldPos(x, 0), RegionIndex = reg, CellProperties = StructuralProperties.Empty });
        if (reg == 0) r0Cells.Add(x); else r1Cells.Add(x);
      }

      var config = new SimulationConfig
      {
        MapWidth = 16,
        MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = AmbientK,
          TotalPressureKpa = StdPressureKpa,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = cellData,
        CellFaces = new List<FaceLink>(),
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = 0, RoomID = 1, TemperatureK = AmbientK, RegionCells = r0Cells },
          new RegionInitializationData { SimIndex = 1, RoomID = 1, TemperatureK = AmbientK, RegionCells = r1Cells }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          new RegionFaceLink
          {
            RegionA = 0, RegionB = 1, FaceType = 0,
            TotalSurfaceArea = 2.5f, TotalPermeability = 1.0f,
            Direction = new int3(1, 0, 0),
            MaxCollisionDiameter = float.MaxValue, MaxPressureDeltaKpa = float.MaxValue
          }
        },
        RegionFaceCellPairOffsets = new List<int> { 0 },
        RegionFaceCellPairCounts = new List<int> { 1 },
        RegionFaceCellSimA = new List<int> { 11 },
        RegionFaceCellSimB = new List<int> { 12 }
      };

      var registry = new GasRegistry();
      var atomicReg = new AtomicRegistry();
      atomicReg.Initialize(atoms);
      var stoich = new GasStoichiometry();
      stoich.Initialize(gases.Count, atomicReg.TotalAtomCount);
      registry.Initialize(gases, atomicReg, stoich);

      var grid = AtmosphereGridBuilder.RebuildSimulation(config, registry);
      using var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);

      manager.FanJetField.AddFan(new FanSource
      {
        OriginWorldIdx = 0,
        Direction = new float2(1f, 0f),
        NozzleDiameterM = 0.85f,
        ExitVelocityMS = 11.0f,
        MaxRangeM = 5f, // terminates at x=5, far short of seam at x=11->12
        SpreadingRate = FanJetMath.DefaultSpreadingRate,
        CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
      });

      long molesBefore = SumAllRealMoles(grid);
      bool prevLedger = AtmosphereManager.TransportMassLedgerEnabled;
      AtmosphereManager.TransportMassLedgerEnabled = true;
      try
      {
        for (int t = 0; t < 10; t++) manager.Tick(Dt);
      }
      finally
      {
        AtmosphereManager.TransportMassLedgerEnabled = prevLedger;
      }

      Assert.AreEqual(0f, manager.FanJetField.CellFanVelocity[11].x, 1e-5f, "Local jet should have ended before seam cell x=11.");
      Assert.Greater(grid.RegionFaceBuffer.FaceFanVelocityNormal[0], 0.1f,
        "Region-level momentum must still project positive FaceFanVelocityNormal onto aligned seam R0 -> R1.");
      Assert.AreEqual(molesBefore, SumAllRealMoles(grid), "Mass must be conserved to the last micromole.");
    }

    [Test]
    public void ConfinedCorridor_CarriesDraftFartherThanFreeJet()
    {
      // Compare 20x5 open room vs 20x5 map with side walls forming a 3-wide corridor (z=1..3, walls at z=0 and z=4).
      using var openMgr = CreateOpenMapSim(width: 20, height: 5, out _);
      using var ductMgr = CreateOpenMapSim(width: 20, height: 5, out _);

      for (int x = 0; x < 20; x++)
      {
        ductMgr.WindMap.BlocksWind[0 * 20 + x] = 1;
        ductMgr.WindMap.BlocksWind[4 * 20 + x] = 1;
      }

      var fan = new FanSource
      {
        OriginWorldIdx = 2 * 20 + 1, // (1, 2) blowing East (+X)
        Direction = new float2(1f, 0f),
        NozzleDiameterM = 0.45f,
        ExitVelocityMS = 5.0f,
        MaxRangeM = 10f,
        SpreadingRate = FanJetMath.DefaultSpreadingRate,
        CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
      };
      openMgr.FanJetField.AddFan(fan);
      ductMgr.FanJetField.AddFan(fan);

      openMgr.Tick(Dt);
      ductMgr.Tick(Dt);

      float openVelAt14 = openMgr.FanJetField.CellFanVelocity[2 * 20 + 15].x; // 14 cells downstream
      float ductVelAt14 = ductMgr.FanJetField.CellFanVelocity[2 * 20 + 15].x;

      Assert.AreEqual(0f, openVelAt14, 1e-5f, "Free jet must cut off past MaxRangeM=10 in an open room.");
      Assert.Greater(ductVelAt14, 0.4f, "Confined 3-wide corridor must carry a Darcy-Weisbach draft well past 10 cells.");
    }

    // ---------------------------------------------------------------- helpers

    private static float RunWallCoolingTrial(bool withFan)
    {
      using var manager = CreateTwoRoomDeadEndSim(out var grid, tempA: AmbientK, tempB: AmbientK);
      // Give Region 0 a hot enclosing shell (350 K) and measure how much it warms the air over 30 ticks.
      grid.RegionPhysicsBuffer.EnclosingThermalCapacity[0] = 500_000f;
      grid.RegionPhysicsBuffer.EnclosingThermalConductance[0] = 50f;
      grid.RegionPhysicsBuffer.EnclosingTemperatureK[0] = 350f;
      grid.RegionPhysicsBuffer.PreviousEnclosingTemperatureK[0] = 350f;

      if (withFan)
      {
        manager.FanJetField.AddFan(new FanSource
        {
          OriginWorldIdx = 0,
          Direction = new float2(1f, 0f),
          NozzleDiameterM = 0.85f,
          ExitVelocityMS = 11.0f,
          MaxRangeM = 10f,
          SpreadingRate = FanJetMath.DefaultSpreadingRate,
          CoreLengthFactor = FanJetMath.DefaultCoreLengthFactor
        });
      }

      for (int t = 0; t < 2; t++) manager.Tick(Dt);
      return grid.RegionPhysicsBuffer.TemperatureK[0] - AmbientK;
    }

    private static long SumAllRealMoles(AtmosphereGrid grid)
    {
      long sum = 0;
      int stride = grid.RegionStride;
      for (int g = 0; g < grid.GasCount; g++)
      {
        int row = g * stride;
        for (int r = 0; r < grid.SimRegionCount; r++) sum += grid.RegionGasComposition.uMoles[row + r];
      }
      return sum;
    }

    private static (List<AtomDefinition>, List<GasDefinition>) StandardAirDefs()
    {
      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } }
      };
      var gases = new List<GasDefinition>
      {
        new GasDefinition
        {
          Id = 0, Name = "N2", ChemicalFormula = "N2",
          Properties = new GasProperties
          {
            MolarMass = 28.014f, CollisionDiameterAngstroms = 3.798f, LJWellDepth_K = 71.4f,
            DiffusionConstant = 1.0f, MolarHeatCapacityCp = 29.1f, MolarHeatCapacityCv = 20.8f
          }
        },
        new GasDefinition
        {
          Id = 1, Name = "O2", ChemicalFormula = "O2",
          Properties = new GasProperties
          {
            MolarMass = 31.999f, CollisionDiameterAngstroms = 3.467f, LJWellDepth_K = 106.7f,
            DiffusionConstant = 1.0f, MolarHeatCapacityCp = 29.4f, MolarHeatCapacityCv = 21.1f
          }
        }
      };
      return (atoms, gases);
    }

    private static AtmosphereManager CreateOpenMapSim(int width, int height, out AtmosphereGrid grid)
    {
      var (atoms, gases) = StandardAirDefs();
      var cellData = new List<CellInitializationData>(width * height);
      var regCells = new List<int>(width * height);
      for (int z = 0; z < height; z++)
      {
        for (int x = 0; x < width; x++)
        {
          int idx = z * width + x;
          cellData.Add(new CellInitializationData { WorldIndex = idx, WorldPos = new WorldPos(x, z), RegionIndex = 0, CellProperties = StructuralProperties.Empty });
          regCells.Add(idx);
        }
      }

      var config = new SimulationConfig
      {
        MapWidth = width,
        MapHeight = height,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = AmbientK,
          TotalPressureKpa = StdPressureKpa,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = cellData,
        CellFaces = new List<FaceLink>(),
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = 0, RoomID = 1, TemperatureK = AmbientK, RegionCells = regCells }
        },
        RegionFaces = new List<RegionFaceLink>()
      };

      var registry = new GasRegistry();
      var atomicReg = new AtomicRegistry();
      atomicReg.Initialize(atoms);
      var stoich = new GasStoichiometry();
      stoich.Initialize(gases.Count, atomicReg.TotalAtomCount);
      registry.Initialize(gases, atomicReg, stoich);

      grid = AtmosphereGridBuilder.RebuildSimulation(config, registry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);
      return manager;
    }

    private static AtmosphereManager CreateTwoRoomDeadEndSim(out AtmosphereGrid grid, float tempA, float tempB, float pressureKpa = StdPressureKpa)
    {
      var (atoms, gases) = StandardAirDefs();
      var config = new SimulationConfig
      {
        MapWidth = 2,
        MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = AmbientK,
          TotalPressureKpa = pressureKpa,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = 0, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = 1, CellProperties = StructuralProperties.Empty }
        },
        CellFaces = new List<FaceLink>(),
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = 0, RoomID = 1, TemperatureK = tempA, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = 1, RoomID = 1, TemperatureK = tempB, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          new RegionFaceLink
          {
            RegionA = 0, RegionB = 1, FaceType = 0,
            TotalSurfaceArea = 2.5f, TotalPermeability = 1.0f, TotalConductance = 0f,
            Direction = new int3(1, 0, 0),
            MinCollisionDiameter = 0f, MaxCollisionDiameter = float.MaxValue,
            MaxPressureDeltaKpa = float.MaxValue
          }
        },
        RegionFaceCellPairOffsets = new List<int> { 0 },
        RegionFaceCellPairCounts = new List<int> { 1 },
        RegionFaceCellSimA = new List<int> { 0 },
        RegionFaceCellSimB = new List<int> { 1 }
      };

      var registry = new GasRegistry();
      var atomicReg = new AtomicRegistry();
      atomicReg.Initialize(atoms);
      var stoich = new GasStoichiometry();
      stoich.Initialize(gases.Count, atomicReg.TotalAtomCount);
      registry.Initialize(gases, atomicReg, stoich);

      grid = AtmosphereGridBuilder.RebuildSimulation(config, registry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);
      return manager;
    }

    private static AtmosphereManager CreateFourRegionLoopSim(out AtmosphereGrid grid)
    {
      var (atoms, gases) = StandardAirDefs();
      var config = new SimulationConfig
      {
        MapWidth = 2,
        MapHeight = 2,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = AmbientK,
          TotalPressureKpa = StdPressureKpa,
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
          new CellInitializationData { WorldIndex = 2, WorldPos = new WorldPos(0, 1), RegionIndex = 2, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 3, WorldPos = new WorldPos(1, 1), RegionIndex = 3, CellProperties = StructuralProperties.Empty }
        },
        CellFaces = new List<FaceLink>(),
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = 0, RoomID = 1, TemperatureK = AmbientK, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = 1, RoomID = 1, TemperatureK = AmbientK, RegionCells = new List<int> { 1 } },
          new RegionInitializationData { SimIndex = 2, RoomID = 1, TemperatureK = AmbientK, RegionCells = new List<int> { 2 } },
          new RegionInitializationData { SimIndex = 3, RoomID = 1, TemperatureK = AmbientK, RegionCells = new List<int> { 3 } }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          // 0 -> 1 (+X)
          new RegionFaceLink { RegionA = 0, RegionB = 1, FaceType = 0, TotalSurfaceArea = 2.5f, TotalPermeability = 1.0f, Direction = new int3(1, 0, 0), MaxCollisionDiameter = float.MaxValue, MaxPressureDeltaKpa = float.MaxValue },
          // 1 -> 3 (+Z)
          new RegionFaceLink { RegionA = 1, RegionB = 3, FaceType = 0, TotalSurfaceArea = 2.5f, TotalPermeability = 1.0f, Direction = new int3(0, 0, 1), MaxCollisionDiameter = float.MaxValue, MaxPressureDeltaKpa = float.MaxValue },
          // 2 -> 3 (+X)
          new RegionFaceLink { RegionA = 2, RegionB = 3, FaceType = 0, TotalSurfaceArea = 2.5f, TotalPermeability = 1.0f, Direction = new int3(1, 0, 0), MaxCollisionDiameter = float.MaxValue, MaxPressureDeltaKpa = float.MaxValue },
          // 0 -> 2 (+Z)
          new RegionFaceLink { RegionA = 0, RegionB = 2, FaceType = 0, TotalSurfaceArea = 2.5f, TotalPermeability = 1.0f, Direction = new int3(0, 0, 1), MaxCollisionDiameter = float.MaxValue, MaxPressureDeltaKpa = float.MaxValue }
        },
        RegionFaceCellPairOffsets = new List<int> { 0, 1, 2, 3 },
        RegionFaceCellPairCounts = new List<int> { 1, 1, 1, 1 },
        RegionFaceCellSimA = new List<int> { 0, 1, 2, 0 },
        RegionFaceCellSimB = new List<int> { 1, 3, 3, 2 }
      };

      var registry = new GasRegistry();
      var atomicReg = new AtomicRegistry();
      atomicReg.Initialize(atoms);
      var stoich = new GasStoichiometry();
      stoich.Initialize(gases.Count, atomicReg.TotalAtomCount);
      registry.Initialize(gases, atomicReg, stoich);

      grid = AtmosphereGridBuilder.RebuildSimulation(config, registry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);
      return manager;
    }
  }
}
