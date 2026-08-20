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
  /// Regression tests for the "storage tank pressure runaway" bug: seeding a sealed,
  /// nearly-adiabatic holder region with supersaturated condensable vapor makes
  /// ComputePhaseTransitions condense it over time, dumping latent heat
  /// (hVap = B·R·ln10 ≈ 35 kJ/mol for water) into the region's gas temperature and
  /// steadily raising pressure (P = nRT/V) until the tank ruptures. Condensables must
  /// be seeded as liquid so evaporation self-regulates at the saturation pressure.
  /// </summary>
  [TestFixture]
  public class PhaseTransitionTankTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int H2O = 2;

    private const int TankRegion = 0;
    private const int RoomRegion = 1;

    private const float TankVolumeM3 = 6.1f;   // NutrientStorage PhysicalVolumeM3
    private const float RoomVolumeM3 = 250f;
    private const float StartTempK = 293.15f;
    private const float GameTickSeconds = 4f / 60f; // simulation runs every 4 game ticks

    [Test]
    public void SupersaturatedVaporInSealedTank_CausesTemperaturePressureRunaway()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankRoomSim(out grid))
      {
        // The old FillNutrientHolder mix: 25,000 mol N2 + 10,000 mol H2O, all as gas.
        // H2O partial pressure ≈ 4,000 kPa vs pSat(293 K) ≈ 2.3 kPa.
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = 25_000_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] = 10_000_000_000L;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(RoomRegion);

        float initialPressure = grid.RegionGasComposition.PressureKpa[TankRegion];

        Run(manager, seconds: 100f);

        float tempK = grid.RegionPhysicsBuffer.TemperatureK[TankRegion];
        float pressure = grid.RegionGasComposition.PressureKpa[TankRegion];
        long liquid = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)];

        Assert.Greater(liquid, 0L, "Supersaturated water vapor should have condensed");
        Assert.Greater(tempK, 350f,
            $"Latent heat of condensation should drive a large temperature rise. Temp: {tempK} K");
        Assert.Greater(pressure, initialPressure * 1.1f,
            $"Heating should outpace gas-mole loss and raise pressure. {initialPressure} -> {pressure} kPa");
      }
    }

    [Test]
    public void WaterSeededAsLiquid_TankStaysStable()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankRoomSim(out grid))
      {
        // The fixed fill: N2 as gas, water as liquid. Evaporation only supplies vapor up
        // to pSat(T) ≈ 2.3 kPa partial, absorbing (not releasing) a trivial amount of heat.
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = 25_000_000_000L;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] = 10_000_000_000L;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(RoomRegion);

        float initialPressure = grid.RegionGasComposition.PressureKpa[TankRegion];

        Run(manager, seconds: 100f);

        float tempK = grid.RegionPhysicsBuffer.TemperatureK[TankRegion];
        float pressure = grid.RegionGasComposition.PressureKpa[TankRegion];
        long liquid = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)];

        Assert.Less(math.abs(tempK - StartTempK), 5f,
            $"Tank temperature should stay near ambient. Temp: {tempK} K");
        Assert.Less(math.abs(pressure - initialPressure), initialPressure * 0.02f,
            $"Tank pressure should stay stable. {initialPressure} -> {pressure} kPa");
        Assert.Greater(liquid, 9_900_000_000L,
            "Only a saturation-pressure sliver of the liquid should evaporate");
      }
    }

    [Test]
    public void SealedTank_NonCondensableGas_HoldsInvariantsOverTime()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankRoomSim(out grid))
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = 30_000_000_000L;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(RoomRegion);

        float initialPressure = grid.RegionGasComposition.PressureKpa[TankRegion];

        Run(manager, seconds: 200f);

        long moles = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)];
        float tempK = grid.RegionPhysicsBuffer.TemperatureK[TankRegion];
        float pressure = grid.RegionGasComposition.PressureKpa[TankRegion];

        Assert.AreEqual(30_000_000_000L, moles, "No gas may leave or enter a sealed tank");
        Assert.Less(math.abs(tempK - StartTempK), 1f,
            $"Sealed tank at ambient temperature must not drift. Temp: {tempK} K");
        Assert.Less(math.abs(pressure - initialPressure), initialPressure * 0.005f,
            $"Sealed tank pressure must not drift. {initialPressure} -> {pressure} kPa");
      }
    }

    private static void Run(AtmosphereManager manager, float seconds)
    {
      int ticks = (int)(seconds / GameTickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        manager.Tick(GameTickSeconds);
      }
    }

    /// <summary>
    /// Two regions mirroring a GasHolder's virtual-region topology: a 6.1 m³ "tank"
    /// (region 0) joined to a room-sized region (region 1) by a thermal-only face
    /// (permeability 0, conductance ≈ a 2x2 steel tank's environmental face). Region gas
    /// contents start empty; tests seed compositions directly.
    /// </summary>
    private static AtmosphereManager CreateTankRoomSim(out AtmosphereGrid grid)
    {
      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } }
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
            // Same constants as the mod's Water def: log10(P_bar) = A − B/(C + T_K)
            AntoineA = 5.40221f,
            AntoineB = 1838.675f,
            AntoineC = -31.737f,
            BoilingPoint_K = 373.15f,
            MeltingPoint_K = 273.15f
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
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = TankRegion, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = RoomRegion, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = TankRegion, RoomID = -1, TemperatureK = StartTempK, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = RoomRegion, RoomID = 1, TemperatureK = StartTempK, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          // Thermal-only face like PipeNetworkMapper.CreateHolderEnvironmentalFaces:
          // airtight, conductance ≈ steel tank (2.2 W/K per cell × 4 cells).
          new RegionFaceLink
          {
            RegionA = TankRegion,
            RegionB = RoomRegion,
            FaceType = 1,
            TotalPermeability = 0f,
            TotalConductance = 8.8f,
            TotalSurfaceArea = 4f,
            FlowDirection = 0,
            ActivePumpRate = 0f,
            MinCollisionDiameter = 0f,
            MaxCollisionDiameter = float.MaxValue
          }
        },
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
      config.CellFlags = new byte[2] { 0x08, 0x08 }; // bit3 = isSimulated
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

      // Holder-style volumes: the builder derives volume from cell count; a tank's
      // virtual region uses Props.PhysicalVolumeM3 instead (PipeNetworkMapper).
      grid.RegionPhysicsBuffer.RegionVolumes[TankRegion] = TankVolumeM3;
      grid.RegionPhysicsBuffer.RegionVolumes[RoomRegion] = RoomVolumeM3;

      // Start both regions empty of the builder's ambient seed; tests set compositions.
      for (int g = 0; g < grid.GasCount; g++)
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, TankRegion)] = 0;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, RoomRegion)] = 0;
      }
      // Room holds plain air so it acts as a realistic thermal sink.
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RoomRegion)] = 8_000_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, RoomRegion)] = 2_000_000_000L;

      return manager;
    }
  }
}
