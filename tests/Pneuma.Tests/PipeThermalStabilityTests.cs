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
  /// <summary>
  /// Regression tests for the virtual-region thermal runaway: a tiny, cell-less "pipe"
  /// region (near-zero heat capacity, no structural anchor) fed moist room air through a
  /// one-way pumped vent used to run away to thousands of kelvin — latent heat from
  /// condensation and pump compression work landed in a ~100 J/K region, and P = nRT/V
  /// then blew past every pipe rating (observed in-game: 7207 °C, 817 kPa on ~4 mol).
  /// </summary>
  [TestFixture]
  public class PipeThermalStabilityTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int H2O = 2;

    private const int Room = 0;
    private const int Pipe = 1;

    private const float RoomTempK = 293.15f;
    private const float GameTickSeconds = 4f / 60f;

    /// <summary>
    /// Mirrors the station intake vent: one-way Room→Pipe face with a small pump
    /// (0.5 mol/s, 5 kPa head) regulated to 101.325 kPa, feeding a 0.3 m³ pipe region
    /// that starts cryogenic (the old ambient-seeded init) with no structural anchor.
    /// The pipe must equilibrate near room conditions, not run away.
    /// </summary>
    [Test]
    public void MoistAirVentedIntoColdTinyRegion_TemperatureStaysBounded()
    {
      var face = IntakeVentFace();

      AtmosphereGrid grid;
      using (var manager = CreateMoistAirSim(out grid, face, roomVolume: 250f, pipeVolume: 0.3f))
      {
        SeedMoistRoom(grid);

        // Worst-case legacy init: cryogenic pipe, no structural thermal mass.
        grid.RegionPhysicsBuffer.TemperatureK[Pipe] = 2.7f;
        grid.RegionPhysicsBuffer.PreviousTemperatureK[Pipe] = 2.7f;
        grid.RegionPhysicsBuffer.EnclosingTemperatureK[Pipe] = 2.7f;
        grid.RegionPhysicsBuffer.InternalMassTemperatureK[Pipe] = 2.7f;

        Run(manager, seconds: 200f);

        float pipeTemp = grid.RegionPhysicsBuffer.TemperatureK[Pipe];
        float pipePressure = grid.RegionGasComposition.PressureKpa[Pipe];

        Assert.Less(pipeTemp, 400f,
            $"Pipe region temperature must stay bounded near room temperature. T = {pipeTemp} K");
        Assert.Less(pipePressure, 200f,
            $"Pipe region pressure must stay near the 101.325 kPa regulator setpoint. P = {pipePressure} kPa");
      }
    }

    /// <summary>
    /// With the structural anchor Kalyphos now assigns (5 kJ/K and 5 W/K per segment —
    /// here 3 segments), the pipe's gas temperature must converge to and hold room
    /// temperature under continuous moist throughput.
    /// </summary>
    [Test]
    public void PipeWithStructuralMass_ConvergesToRoomTemperature()
    {
      var face = IntakeVentFace();

      AtmosphereGrid grid;
      using (var manager = CreateMoistAirSim(out grid, face, roomVolume: 250f, pipeVolume: 0.3f))
      {
        SeedMoistRoom(grid);

        grid.RegionPhysicsBuffer.EnclosingThermalCapacity[Pipe] = 15000f;
        grid.RegionPhysicsBuffer.EnclosingThermalConductance[Pipe] = 15f;

        Run(manager, seconds: 200f);

        float pipeTemp = grid.RegionPhysicsBuffer.TemperatureK[Pipe];
        float pipePressure = grid.RegionGasComposition.PressureKpa[Pipe];

        Assert.Less(math.abs(pipeTemp - RoomTempK), 15f,
            $"Anchored pipe must hold near room temperature. T = {pipeTemp} K");
        Assert.Less(pipePressure, 150f,
            $"Anchored pipe must hold near the regulator setpoint. P = {pipePressure} kPa");
      }
    }

    /// <summary>
    /// Pump compression work must stay bounded even against a near-vacuum source or an
    /// unphysically hot source temperature (both occurred during the runaway: the pipe
    /// drained to ~0 kPa while its temperature climbed past 7000 K).
    /// </summary>
    [Test]
    public void PumpWork_VacuumSourceAndHotSource_IsBounded()
    {
      const float inflow = 1_000_000f; // 1 mol
      float maxWorkPerMole = 8.314f * ThermalMath.PumpMaxSourceTempK * math.log(ThermalMath.PumpMaxPressureRatio);

      float vacuumSourceWork = ThermalMath.CalculatePumpWorkJ(
          pDest: 100f, pSrc: 0.01f, tSrc: RoomTempK,
          inflowUMoles: inflow, pumpRate: inflow, timeStep: 1f, maxPumpPressure: 0f);
      Assert.LessOrEqual(vacuumSourceWork, 8.314f * RoomTempK * math.log(ThermalMath.PumpMaxPressureRatio) * 1.001f,
          $"Near-vacuum source must not produce unbounded compression work. W = {vacuumSourceWork} J");

      float hotSourceWork = ThermalMath.CalculatePumpWorkJ(
          pDest: 100f, pSrc: 0.01f, tSrc: 7480f,
          inflowUMoles: inflow, pumpRate: inflow, timeStep: 1f, maxPumpPressure: 0f);
      Assert.LessOrEqual(hotSourceWork, maxWorkPerMole * 1.001f,
          $"A runaway source temperature must not multiply compression work without bound. W = {hotSourceWork} J");
    }

    private static RegionFaceLink IntakeVentFace()
    {
      return new RegionFaceLink
      {
        RegionA = Room,
        RegionB = Pipe,
        FaceType = 1,
        TotalPermeability = 0.5f,
        TotalConductance = 0.5f,
        TotalSurfaceArea = 1f,
        FlowDirection = 1, // Room → Pipe only (intake vent pushing into the network)
        ActivePumpRate = 500_000f,
        MaxPumpPressureKpa = 5f,
        RegulatorKpa = 101.325f,
        MinCollisionDiameter = 0f,
        MaxCollisionDiameter = float.MaxValue
      };
    }

    private static void SeedMoistRoom(AtmosphereGrid grid)
    {
      // ~101 kPa in 250 m³ at 293 K ≈ 10,400 mol: 79% N2, 20% O2, 1% H2O vapor
      // (~1 kPa partial pressure — under saturation at room temp, so the water only
      // condenses somewhere colder... like the legacy cryo-initialized pipe).
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, Room)] = 8_216_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, Room)] = 2_080_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H2O, Room)] = 104_000_000L;
      grid.RecalculateRegionPressure(Room);
      grid.RecalculateRegionPressure(Pipe);
    }

    private static void Run(AtmosphereManager manager, float seconds)
    {
      int ticks = (int)(seconds / GameTickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        manager.Tick(GameTickSeconds);
      }
    }

    private static AtmosphereManager CreateMoistAirSim(out AtmosphereGrid grid, RegionFaceLink face, float roomVolume, float pipeVolume)
    {
      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
        new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } }
      };
      var gases = new List<GasDefinition>
      {
        new GasDefinition
        {
          Id = N2,
          Name = "N2",
          ChemicalFormula = "N2",
          Properties = new GasProperties
          {
            MolarMass = 28.014f,
            CollisionDiameterAngstroms = 3.64f,
            DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 29.1f,
            MolarHeatCapacityCv = 20.8f
          }
        },
        new GasDefinition
        {
          Id = O2,
          Name = "O2",
          ChemicalFormula = "O2",
          Properties = new GasProperties
          {
            MolarMass = 31.999f,
            CollisionDiameterAngstroms = 3.46f,
            DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 29.4f,
            MolarHeatCapacityCv = 21.1f
          }
        },
        new GasDefinition
        {
          Id = H2O,
          Name = "Water",
          ChemicalFormula = "H2O",
          Properties = new GasProperties
          {
            MolarMass = 18.015f,
            CollisionDiameterAngstroms = 2.641f,
            DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 33.6f,
            MolarHeatCapacityCv = 25.3f,
            // Same Antoine coefficients as the Kalyphos water def (log10 P_bar).
            AntoineA = 5.40221f,
            AntoineB = 1838.675f,
            AntoineC = -31.737f
          }
        }
      };

      var config = new SimulationConfig
      {
        MapWidth = 2,
        MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = RoomTempK,
          TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.20f },
            new ExternalEnvironment.GasProportion("H2O") { Proportion = 0.01f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = Room, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = Pipe, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = Room, RoomID = 1, TemperatureK = RoomTempK, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = Pipe, RoomID = 2, TemperatureK = RoomTempK, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = new List<RegionFaceLink> { face },
        RegionFaceCellPairOffsets = new List<int> { 0 },
        RegionFaceCellPairCounts = new List<int> { 1 },
        RegionFaceCellSimA = new List<int> { 0 },
        RegionFaceCellSimB = new List<int> { 1 }
      };

      config.CellThermalConductivity = new float[2] { 0.1f, 0.1f };
      config.CellThermalCapacity = new float[2] { 1000f, 1000f };
      config.CellStructuralConductance = new float[2] { 0.1f, 0.1f };
      config.CellGasPermeability = new float[2] { 1.0f, 1.0f };
      config.CellFlowArea = new float[2] { 1.0f, 1.0f };
      config.CellMaxPressureDeltaKpa = new float[2] { 1000f, 1000f };
      config.CellMinColDia = new float[2];
      config.CellMaxColDia = new float[2] { 10f, 10f };
      config.CellPumpRate = new float[2];
      config.CellFlowDirX = new sbyte[2];
      config.CellFlowDirZ = new sbyte[2];
      // Roof/floor transfer path, added to SimulationConfig after these fixtures were
      // written. Zero means a sealed roof and floor with no vertical heat exchange, which
      // is what these face-to-face mixing fixtures assume.
      config.CellTopPermeability = new float[2];
      config.CellTopConductivity = new float[2];
      config.CellBottomPermeability = new float[2];
      config.CellBottomConductivity = new float[2];
      config.CellTopRadiativeConductivity = new float[2];
      config.CellBottomRadiativeConductivity = new float[2];
      config.CellTopCapacity = new float[2];
      config.CellBottomCapacity = new float[2];
      config.CellRadiativeConductivity = new float[2];
      config.CellFlags = new byte[2] { 0x08, 0x08 }; // bit3 = isSimulated
      // AtmosphereGridBuilder dereferences CellFaces unconditionally, so it cannot be left null.
      // An empty list gets the fixture as far as running, but note it is NOT sufficient for flow:
      // the builder's face-metric recompute re-derives FaceGasPermeability from the cells behind each
      // region face and leaves it at 0, i.e. a sealed face. Populating CellFaces with a cell pair
      // does not fix it either - the recompute reads the RegionFaceToCell* mapping, which is built
      // from another source. These fixtures need that mapping wired up before any flow assertion can
      // pass. See the port notes.
      config.CellFaces = new System.Collections.Generic.List<FaceLink>();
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

      grid.RegionPhysicsBuffer.RegionVolumes[Room] = roomVolume;
      grid.RegionPhysicsBuffer.RegionVolumes[Pipe] = pipeVolume;

      // Start both regions empty of the builder's ambient seed; tests set compositions.
      for (int g = 0; g < grid.GasCount; g++)
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, Room)] = 0;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, Pipe)] = 0;
      }

      return manager;
    }
  }
}
