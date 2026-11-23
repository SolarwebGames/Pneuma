using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Plant gas exchange through the whole AtmosphereManager tick, not just the plant jobs: a lit
  /// hydroponic group in a sealed room must actually move the room's CO2 and O2. PlantFluxTests
  /// drives the jobs directly and cannot see a later phase discarding or overwriting their work.
  /// </summary>
  [TestFixture]
  public class PlantPipelineTests
  {
    private const int N2 = 0, O2 = 1, CO2 = 2, H2O = 3;
    private const int Room = 0, Line = 1;
    private const float TickSeconds = 4f / 60f;
    private const float Rate = 8600f;

    [Test]
    public void LitCrop_InSealedRoom_TradesCO2ForO2()
    {
      using var manager = CreateSim(out var grid);
      AddGroup(grid, growthRate: 32 * 2f, biomass: 32f);

      long co2Before = Gas(grid, CO2, Room), o2Before = Gas(grid, O2, Room);
      for (int i = 0; i < 300; i++) manager.Tick(TickSeconds); // 20 s

      long co2Used = co2Before - Gas(grid, CO2, Room);
      long o2Made = Gas(grid, O2, Room) - o2Before;
      double expected = (32 * 2f - 0.15f * 32f) * Rate * 300 * TickSeconds;

      Assert.AreEqual(expected, co2Used, expected * 0.02, $"CO2 fixed: {co2Used} µmol, expected {expected:F0}");
      Assert.AreEqual(co2Used, o2Made, 300, "Every CO2 fixed returns an O2");
    }

    [Test]
    public void DarkCrop_InSealedRoom_Respires()
    {
      using var manager = CreateSim(out var grid);
      AddGroup(grid, growthRate: 0f, biomass: 32f);

      long co2Before = Gas(grid, CO2, Room);
      for (int i = 0; i < 300; i++) manager.Tick(TickSeconds);

      double expected = 0.15f * 32f * Rate * 300 * TickSeconds;
      Assert.AreEqual(expected, Gas(grid, CO2, Room) - co2Before, expected * 0.02, "Unlit plants breathe out CO2");
    }

    // ------------------------------------------------------------------------------------

    private static long Gas(AtmosphereGrid grid, int gas, int region)
      => grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(gas, region)];

    /// <summary>One CO2 + H2O(root) → O2 group with its leaves in the room and roots in the line.</summary>
    private static void AddGroup(AtmosphereGrid grid, float growthRate, float biomass)
    {
      var reg = grid.PlantMetabolismRegistry;
      reg.InputGasIds[0] = CO2; reg.InputMolarRatios[0] = 1f; reg.InputMinPressuresPa[0] = 40f;
      reg.InputGasIds[1] = H2O; reg.InputMolarRatios[1] = 1f; reg.InputMinPressuresPa[1] = 100f; reg.InputIsRoot[1] = true;
      reg.InputCounts[0] = 2;
      reg.OutputGasIds[0] = O2; reg.OutputMolarRatios[0] = 1f;
      reg.OutputCounts[0] = 1;
      reg.RadiationAffinity[0] = -1f;
      reg.ReactionRateUMolPerSecond[0] = Rate;
      reg.RespirationFraction[0] = 0.15f;
      reg.StarvationThreshold[0] = 0.25f;
      reg.GasCount = grid.GasCount;
      reg.EffectiveCorrosiveness = new NativeArray<float>(grid.GasCount, Allocator.Persistent);
      reg.EffectiveBioInterference = new NativeArray<float>(grid.GasCount, Allocator.Persistent);

      var pop = grid.RegionPlantPopulation;
      pop.ProfileIdx.Add(0); pop.LeafRegionIdx.Add(Room); pop.RootInRegionIdx.Add(Line); pop.RootOutRegionIdx.Add(Line);
      pop.CountMature.Add(32); pop.CountGrowing.Add(0); pop.CountSowing.Add(0);
      pop.SumGrowthRate.Add(growthRate); pop.SumBiomass.Add(biomass);
      pop.SumGrowthFertile.Add(growthRate); pop.SumGrowthFixed.Add(0f);

      var st = grid.RegionPlantStates;
      st.Efficiency.Add(1f); st.ChemicalStress.Add(0f); st.RadiologicalStress.Add(0f);
    }

    private static AtmosphereManager CreateSim(out AtmosphereGrid grid)
    {
      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
        new AtomDefinition { Name = "Carbon", Symbol = "C", AtomicNumber = 6, Properties = new AtomicProperties { AtomicMass_u = 12.011f } },
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } }
      };
      GasDefinition Def(int id, string name, string formula, float mm, float cp, float d)
        => new GasDefinition
        {
          Id = id, Name = name, ChemicalFormula = formula,
          Properties = new GasProperties
          {
            MolarMass = mm, CollisionDiameterAngstroms = d, DiffusionConstant = 1f,
            MolarHeatCapacityCp = cp, MolarHeatCapacityCv = cp - 8.314f
          }
        };
      var water = Def(H2O, "Water", "H2O", 18.015f, 33.6f, 2.641f);
      water.Properties.AntoineA = 5.40221f; water.Properties.AntoineB = 1838.675f; water.Properties.AntoineC = -31.737f;
      water.Properties.BoilingPoint_K = 373.15f; water.Properties.MeltingPoint_K = 273.15f;
      water.Properties.LiquidMolarVolume_m3 = 1.807e-5f;
      var gases = new List<GasDefinition>
      {
        Def(N2, "N2", "N2", 28.014f, 29.1f, 3.64f),
        Def(O2, "O2", "O2", 31.999f, 29.4f, 3.46f),
        Def(CO2, "CO2", "CO2", 44.01f, 37.1f, 3.94f),
        water
      };

      const int cells = 2;
      var config = new SimulationConfig
      {
        MapWidth = cells, MapHeight = 1,
        Gases = gases.ToArray(),
        PlantProfileCount = 1,
        Ambient = new ExternalEnvironment
        {
          TemperatureK = 293.15f, TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = Room, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = Line, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = Room, RoomID = 1, TemperatureK = 293.15f, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = Line, RoomID = -1, TemperatureK = 293.15f, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = new List<RegionFaceLink>(),
        RegionFaceCellPairOffsets = new List<int>(), RegionFaceCellPairCounts = new List<int>(),
        RegionFaceCellSimA = new List<int>(), RegionFaceCellSimB = new List<int>(),
        CellThermalConductivity = new float[cells] { 0.1f, 0.1f },
        CellThermalCapacity = new float[cells] { 1000f, 1000f },
        CellStructuralConductance = new float[cells] { 0.1f, 0.1f },
        CellGasPermeability = new float[cells] { 1f, 1f },
        CellFlowArea = new float[cells] { 1f, 1f },
        CellMaxPressureDeltaKpa = new float[cells] { 100000f, 100000f },
        CellMinColDia = new float[cells],
        CellMaxColDia = new float[cells] { 10f, 10f },
        CellPumpRate = new float[cells],
        CellFlowDirX = new sbyte[cells], CellFlowDirZ = new sbyte[cells],
        CellTopPermeability = new float[cells], CellTopConductivity = new float[cells],
        CellBottomPermeability = new float[cells], CellBottomConductivity = new float[cells],
        CellTopRadiativeConductivity = new float[cells], CellBottomRadiativeConductivity = new float[cells],
        CellTopCapacity = new float[cells], CellBottomCapacity = new float[cells],
        CellRadiativeConductivity = new float[cells],
        CellFlags = new byte[cells] { 0x08, 0x08 },
        CellFaces = new List<FaceLink>(),
        LinkOffsets = new int[0], LinkCounts = new int[0], LinkStartWorldIndices = new int[0],
        LinkDirections = new int3[0]
      };

      var gasRegistry = new GasRegistry();
      var atomicRegistry = new AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
      gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

      grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);

      grid.RegionPhysicsBuffer.RegionVolumes[Room] = 62.5f;
      grid.RegionPhysicsBuffer.RegionVolumes[Line] = 1f;
      for (int g = 0; g < grid.GasCount; g++)
        for (int r = 0; r < 2; r++)
          grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] = 0;

      // Room: ~101 kPa of air at 0.5% CO2 in 62.5 m^3 (2.6 kmol). Line: 18 kg of water under N2.
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, Room)] = 2_040_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, Room)] = 540_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(CO2, Room)] = 13_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, Line)] = 40_000_000L;
      grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, Line)] = 1_000_000_000L;
      for (int r = 0; r < 2; r++) grid.RecalculateRegionPressure(r);
      return manager;
    }
  }
}
