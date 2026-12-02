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
  [TestFixture]
  public class GasDissolutionTests
  {
    private const int N2 = 0;
    private const int H2O = 1;
    private const int H3N = 2;

    private static (AtmosphereManager manager, AtmosphereGrid grid) CreateSim(
        float volumeM3 = 6.1f,
        List<RegionFaceLink>? faces = null)
    {
      var atoms = new List<AtomDefinition>
      {
        new() { AtomicNumber = 7, Symbol = "N", Name = "Nitrogen", Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new() { AtomicNumber = 1, Symbol = "H", Name = "Hydrogen", Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
        new() { AtomicNumber = 8, Symbol = "O", Name = "Oxygen", Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
      };

      var gases = new List<GasDefinition>
      {
        new()
        {
          Id = N2, Name = "Nitrogen", ChemicalFormula = "N2",
          Properties = new GasProperties
          {
            MolarMass = 28.013f, CollisionDiameterAngstroms = 3.798f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 29.12f, MolarHeatCapacityCv = 20.8f
          }
        },
        new()
        {
          Id = H2O, Name = "Water", ChemicalFormula = "H2O",
          Properties = new GasProperties
          {
            MolarMass = 18.015f, CollisionDiameterAngstroms = 2.641f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 33.6f, MolarHeatCapacityCv = 25.3f,
            AntoineA = 5.40221f, AntoineB = 1838.675f, AntoineC = -31.737f,
            BoilingPoint_K = 373.15f, MeltingPoint_K = 273.15f,
            LiquidMolarVolume_m3 = 1.807e-5f,
          }
        },
        new()
        {
          Id = H3N, Name = "Ammonia", ChemicalFormula = "H3N",
          Properties = new GasProperties
          {
            MolarMass = 17.031f, CollisionDiameterAngstroms = 2.900f, DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 35.06f, MolarHeatCapacityCv = 26.7f,
            AntoineA = 4.86886f, AntoineB = 1113.928f, AntoineC = -10.409f,
            BoilingPoint_K = 239.7f, MeltingPoint_K = 195.4f,
            LiquidMolarVolume_m3 = 2.497e-5f,
            HenrySolubilityMolPerKgAtm = 31.0f,
          }
        }
      };

      var regionFaces = faces ?? new List<RegionFaceLink>();
      var config = new SimulationConfig
      {
        MapWidth = 2,
        MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = 293.15f,
          TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new("N2") { Proportion = 1.0f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new() { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = 0, CellProperties = StructuralProperties.Empty },
          new() { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = 1, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new() { SimIndex = 0, RoomID = -1, TemperatureK = 293.15f, RegionCells = new List<int> { 0 } },
          new() { SimIndex = 1, RoomID = -1, TemperatureK = 293.15f, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = regionFaces,
        RegionFaceCellPairOffsets = new List<int>(),
        RegionFaceCellPairCounts = new List<int>(),
        RegionFaceCellSimA = new List<int>(),
        RegionFaceCellSimB = new List<int>(),
        CellThermalConductivity = new float[2] { 0.1f, 0.1f },
        CellThermalCapacity = new float[2] { 1000f, 1000f },
        CellStructuralConductance = new float[2] { 0.1f, 0.1f },
        CellGasPermeability = new float[2] { 1f, 1f },
        CellFlowArea = new float[2] { 1f, 1f },
        CellMaxPressureDeltaKpa = new float[2] { 100000f, 100000f },
        CellMinColDia = new float[2],
        CellMaxColDia = new float[2] { 10f, 10f },
        CellPumpRate = new float[2],
        CellFlowDirX = new sbyte[2],
        CellFlowDirZ = new sbyte[2],
        CellTopPermeability = new float[2],
        CellTopConductivity = new float[2],
        CellBottomPermeability = new float[2],
        CellBottomConductivity = new float[2],
        CellTopRadiativeConductivity = new float[2],
        CellBottomRadiativeConductivity = new float[2],
        CellTopCapacity = new float[2],
        CellBottomCapacity = new float[2],
        CellRadiativeConductivity = new float[2],
        CellFlags = new byte[2] { 0x08, 0x08 },
        CellFaces = new List<FaceLink>(),
        LinkOffsets = new int[0],
        LinkCounts = new int[0],
        LinkStartWorldIndices = new int[0],
        LinkDirections = new int3[0]
      };
      foreach (var face in regionFaces)
      {
        config.RegionFaceCellPairOffsets.Add(config.RegionFaceCellSimA.Count);
        config.RegionFaceCellPairCounts.Add(1);
        config.RegionFaceCellSimA.Add(face.RegionA);
        config.RegionFaceCellSimB.Add(face.RegionB);
      }

      var gasRegistry = new GasRegistry();
      var atomicRegistry = new AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
      gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

      var grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);
      grid.RegionPhysicsBuffer.RegionVolumes[0] = volumeM3;
      grid.RegionPhysicsBuffer.RegionVolumes[1] = 0.5f;
      return (manager, grid);
    }

    [Test]
    public void HenryLaw_DissolvesAmmoniaIntoWater_AndSkipsAntoineBoiling()
    {
      var (manager, grid) = CreateSim();
      using (manager)
      {
        // Seed 1000 mol H2O (18 kg), 250 mol N2 gas, and 100 mol H3N gas in region 0
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, 0)] = 1_000_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 0)] = 250_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)] = 100_000_000L;
        grid.RecalculateRegionPressure(0);

        for (int i = 0; i < 90; i++)
          manager.Tick(1f / 15f);

        long dissolvedH3N = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)];
        long gasH3N = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)];

        Assert.Greater(dissolvedH3N, 50_000_000L, "H3N gas should dissolve into H2O via Henry's law and not be boiled off by Antoine.");
        Assert.Less(gasH3N, 50_000_000L, "Gas H3N should decrease as it dissolves into water.");
      }
    }

    [Test]
    public void HenryLaw_OutgassesAmmonia_WhenSolventIsRemoved()
    {
      var (manager, grid) = CreateSim();
      using (manager)
      {
        // Seed dissolved H3N with no H2O solvent
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)] = 50_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 0)] = 250_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 1)] = 10_000_000L;
        grid.RecalculateRegionPressure(0);
        grid.RecalculateRegionPressure(1);

        for (int i = 0; i < 900; i++)
          manager.Tick(1f / 15f);

        long gasH3N = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)];

        // Without water it is pure liquid ammonia at 20 C, far above its -33 C boiling point: it boils
        // off through ComputePhaseTransitions rather than Henry's law. Its latent heat (~23 kJ/mol)
        // chills this sealed, insulated region until boiling stalls with a little liquid left.
        Assert.GreaterOrEqual(gasH3N, 30_000_000L, "Most of the liquid H3N should boil off once no solvent remains.");
        Assert.Less(grid.RegionPhysicsBuffer.TemperatureK[0], 293.15f - 20f, "Boiling the ammonia should cool the region (latent heat).");
      }
    }

    [Test]
    public void HenryLaw_SettlesAtEquilibrium_AndConservesAmmonia()
    {
      var (manager, grid) = CreateSim();
      using (manager)
      {
        const long seededH3N = 100_000_000L;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, 0)] = 1_000_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 0)] = 250_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)] = seededH3N;
        grid.RecalculateRegionPressure(0);

        for (int i = 0; i < 300; i++)
          manager.Tick(1f / 15f);

        int gasIdx = grid.GetRegionUMoleIndex(H3N, 0);
        long dissolved = grid.LiquidComposition.uMoles[gasIdx];
        long gas = grid.RegionGasComposition.uMoles[gasIdx];
        long solid = grid.SolidComposition.uMoles[gasIdx];

        Assert.That(dissolved + gas + solid, Is.EqualTo(seededH3N).Within(seededH3N / 1000),
            "Dissolution and outgassing must conserve NH3 in the region.");

        double solventKg = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, 0)] * 1e-9 * 18.015;
        long totalGas = grid.RegionGasComposition.TotalUMoles[0];
        double pNH3Kpa = (double)gas / totalGas * grid.RegionGasComposition.PressureKpa[0];
        double henryPerKpa = manager.GasRegistry.GasData.HenrySolubility[H3N];
        double expectedDissolved = henryPerKpa * pNH3Kpa * solventKg * 1e6;

        Assert.That(henryPerKpa, Is.EqualTo(31.0 / 101.325).Within(1e-4),
            "HenrySolubilityMolPerKgAtm must be converted to mol/(kg·kPa).");
        Assert.That((double)dissolved, Is.EqualTo(expectedDissolved).Within(expectedDissolved * 0.05),
            $"Dissolved NH3 should settle at C_eq = H·P·m (pNH3={pNH3Kpa:F3} kPa, solvent={solventKg:F2} kg).");
      }
    }

    [Test]
    public void StationNutrientTankCharge_KeepsAmmoniaInSolution_AtRoomTemperature()
    {
      // Mirrors KalyphosStartPlatform.FillNutrientHolder: 6.1 m³ tank, 250 mol N2 head space,
      // 90,000 mol liquid water and 1,200 mol dissolved NH3 (~0.74 mol/kg) at 20 °C. NH3 boils at -33 °C, so
      // without the Henry's law gate Antoine would flash it all into the head space.
      var (manager, grid) = CreateSim(volumeM3: 6.1f);
      using (manager)
      {
        const long seededH3N = 1_200_000_000L;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, 0)] = 90_000_000_000L;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)] = seededH3N;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 0)] = 250_000_000L;
        grid.RecalculateRegionPressure(0);

        for (int i = 0; i < 900; i++)
          manager.Tick(1f / 15f);

        int idx = grid.GetRegionUMoleIndex(H3N, 0);
        long dissolved = grid.LiquidComposition.uMoles[idx];
        long gas = grid.RegionGasComposition.uMoles[idx];

        Assert.That(dissolved, Is.GreaterThan(seededH3N * 98 / 100),
            $"At ~0.74 mol/kg NH3 should stay dissolved; only ~4 mol belongs in the head space (gas={gas / 1e6:F2} mol).");
        Assert.That(gas, Is.GreaterThan(0L), "A small equilibrium NH3 partial pressure should form over the solution.");
        Assert.That(dissolved + gas, Is.EqualTo(seededH3N).Within(seededH3N / 1000), "NH3 must be conserved.");
      }
    }

    [Test]
    public void PureLiquidAmmonia_BelowItsBoilingPoint_StaysLiquid_WithNoSolvent()
    {
      // A 0.25 m3 canister of liquefied ammonia at -55 C (boiling point -33 C): no water, so it is
      // not a solution and Henry's law must leave it alone. NH3's ~30 kPa vapor pressure there fills
      // the head space with ~4 mol of vapor; the rest stays liquid.
      var (manager, grid) = CreateSim(volumeM3: 0.25f);
      using (manager)
      {
        const float tempK = 218.15f;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)] = 15_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 0)] = 2_000_000L;
        grid.RegionPhysicsBuffer.TemperatureK[0] = tempK;
        grid.RegionPhysicsBuffer.PreviousTemperatureK[0] = tempK;
        grid.RegionPhysicsBuffer.EnclosingTemperatureK[0] = tempK;
        grid.RegionPhysicsBuffer.InternalMassTemperatureK[0] = tempK;
        grid.RecalculateRegionPressure(0);

        for (int i = 0; i < 90; i++)
          manager.Tick(1f / 15f);

        long liquid = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)];
        Assert.Greater(liquid, 9_000_000L, "Pure liquid NH3 well below its boiling point should stay mostly liquid.");
      }
    }

    [Test]
    public void LiquidLoop_PumpsDissolvedAmmoniaThroughBottomPort()
    {
      var faces = new List<RegionFaceLink>
      {
        new()
        {
          RegionA = 0, RegionB = 1,
          TotalPermeability = 0.5f, TotalConductance = 0.01f, TotalSurfaceArea = 1f,
          FlowDirection = 1, ActivePumpRate = 2_000_000f, MaxPumpPressureKpa = 20f,
          RegulatorKpa = 200f, PortDepthA = 1f, MinCollisionDiameter = 0f, MaxCollisionDiameter = float.MaxValue
        }
      };
      var (manager, grid) = CreateSim(volumeM3: 6.1f, faces: faces);
      using (manager)
      {
        grid.RegionPhysicsBuffer.RetainsLiquidPool[0] = 1;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, 0)] = 90_000_000_000L;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 0)] = 150_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 0)] = 250_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, 1)] = 10_000_000L;
        grid.RecalculateRegionPressure(0);
        grid.RecalculateRegionPressure(1);

        for (int i = 0; i < 60; i++)
          manager.Tick(1f / 15f);

        long pipeH2O = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, 1)];
        long pipeH3N = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H3N, 1)];

        Assert.Greater(pipeH2O, 0L, "Liquid H2O should be pumped from bottom port to pipe.");
        Assert.Greater(pipeH3N, 0L, "Dissolved H3N should be carried with pumped H2O through the bottom port.");
      }
    }
  }
}
