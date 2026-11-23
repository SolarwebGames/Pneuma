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
  /// Ice and water lying in rooms, and the latent heat of melting and freezing them.
  ///
  /// A room is several regions trading air every tick. Its puddles and ice used to ride that air as
  /// if they were mist, so a single melting ice chunk spread across every region of the room and
  /// through its doors, and the host kept spawning and destroying ice to follow it. Melting also
  /// cost no energy and took seconds.
  /// </summary>
  [TestFixture]
  public class CondensedTransportTests
  {
    private const int N2 = 0, O2 = 1, H2O = 2;
    private const int A = 0, B = 1;
    private const float TickSeconds = 4f / 60f;
    private const float WaterFusionJmol = 6010f;
    private const double CondensedWaterCp = 3 * 3 * 8.314462618;
    private static readonly double[] GasCv = { 29.1 - 8.314, 29.4 - 8.314, 33.6 - 8.314 };

    // ------------------------------------------------------------------------------------
    // Settled condensate

    [Test]
    public void SettledIceAndWater_StayWhereTheyLie_WhileTheAirMoves()
    {
      using var manager = CreateSim(out var grid, settled: true, fusion: false, connected: true);
      PourIntoA(grid);
      long gasBBefore = grid.RegionGasComposition.TotalUMoles[B];

      Run(manager, seconds: 60f);

      Assert.Greater(grid.RegionGasComposition.TotalUMoles[B], gasBBefore + 10_000_000L, "Precondition: air flowed from A into B");
      Assert.AreEqual(0L, Liquid(grid, B), "No water may follow the air out of a room region");
      Assert.AreEqual(0L, Solid(grid, B), "No ice may follow the air out of a room region");
    }

    /// <summary>The old behaviour, still right for a pipe: condensed matter there is carried with the gas.</summary>
    [Test]
    public void UnsettledCondensate_RidesTheGas()
    {
      using var manager = CreateSim(out var grid, settled: false, fusion: false, connected: true);
      PourIntoA(grid);

      Run(manager, seconds: 60f);

      Assert.Greater(Liquid(grid, B) + Solid(grid, B), 0L, "In a pipe the gas carries its liquid and solid along");
    }

    // ------------------------------------------------------------------------------------
    // Latent heat of fusion

    /// <summary>Ice in a warm room melts by taking the room's heat, and the books close.</summary>
    [Test]
    public void MeltingIce_ChillsTheRoom_AndConservesEnergy()
    {
      using var manager = CreateSim(out var grid, settled: true, fusion: true, connected: false);
      Solid(grid, A, 100_000_000L); // 100 mol
      double before = Energy(grid, A);
      float t0 = grid.RegionPhysicsBuffer.TemperatureK[A];

      Run(manager, seconds: 10f);

      double melted = Liquid(grid, A) / 1e6;
      float t1 = grid.RegionPhysicsBuffer.TemperatureK[A];
      Assert.AreEqual(100.0, melted, 0.5, "A warm room has the heat to melt it all");
      Assert.Less(t1, t0 - 5f, $"Melting 100 mol must chill the room. {t0:F1} K -> {t1:F1} K");
      Assert.AreEqual(before, Energy(grid, A), WaterFusionJmol * melted * 0.01,
          "The latent heat taken must equal the sensible heat the room lost");
    }

    /// <summary>More ice than the room can melt: it stops at the melting point with both phases present.</summary>
    [Test]
    public void TooMuchIce_SettlesAtTheMeltingPoint()
    {
      using var manager = CreateSim(out var grid, settled: true, fusion: true, connected: false);
      Solid(grid, A, 600_000_000L); // 600 mol: more than 20 K of the room's heat can melt
      double before = Energy(grid, A);

      Run(manager, seconds: 20f);

      Assert.AreEqual(273.15f, grid.RegionPhysicsBuffer.TemperatureK[A], 0.1f, "Ice and water coexist at the melting point");
      Assert.Greater(Solid(grid, A), 0L, "Some ice must be left");
      Assert.Greater(Liquid(grid, A), 0L, "and some water made");
      Assert.AreEqual(before, Energy(grid, A), WaterFusionJmol * (Liquid(grid, A) / 1e6) * 0.01);
    }

    /// <summary>Freezing gives its latent heat back: water in a cold room warms it toward 0 C.</summary>
    [Test]
    public void FreezingWater_WarmsTheRoom_AndConservesEnergy()
    {
      using var manager = CreateSim(out var grid, settled: true, fusion: true, connected: false, startTempK: 263.15f);
      Liquid(grid, A, 600_000_000L);
      double before = Energy(grid, A);

      Run(manager, seconds: 20f);

      Assert.AreEqual(273.15f, grid.RegionPhysicsBuffer.TemperatureK[A], 0.1f, "Freezing warms the room to the melting point");
      Assert.Greater(Solid(grid, A), 0L, "Some water froze");
      Assert.AreEqual(before, Energy(grid, A), WaterFusionJmol * (Solid(grid, A) / 1e6) * 0.01);
    }

    // ------------------------------------------------------------------------------------

    private static void Run(AtmosphereManager manager, float seconds)
    {
      int ticks = (int)math.round(seconds / TickSeconds);
      for (int i = 0; i < ticks; i++) manager.Tick(TickSeconds);
    }

    private static int Idx(AtmosphereGrid g, int gas, int r) => g.GetRegionUMoleIndex(gas, r);
    private static long Liquid(AtmosphereGrid g, int r) => g.LiquidComposition.uMoles[Idx(g, H2O, r)];
    private static long Solid(AtmosphereGrid g, int r) => g.SolidComposition.uMoles[Idx(g, H2O, r)];
    private static void Liquid(AtmosphereGrid g, int r, long v) => g.LiquidComposition.uMoles[Idx(g, H2O, r)] = v;
    private static void Solid(AtmosphereGrid g, int r, long v) => g.SolidComposition.uMoles[Idx(g, H2O, r)] = v;

    /// <summary>50 mol of ice and 50 mol of water in region A.</summary>
    private static void PourIntoA(AtmosphereGrid grid)
    {
      Solid(grid, A, 50_000_000L);
      Liquid(grid, A, 50_000_000L);
    }

    /// <summary>
    /// Internal energy with solid as the zero of latent heat: each gas n*Cv*T, the condensed water
    /// c*n*T, and the liquid's n*Lf.
    /// </summary>
    private static double Energy(AtmosphereGrid grid, int r)
    {
      double t = grid.RegionPhysicsBuffer.TemperatureK[r];
      double e = 0;
      for (int g = 0; g < 3; g++) e += grid.RegionGasComposition.uMoles[Idx(grid, g, r)] * 1e-6 * GasCv[g] * t;
      double liquid = Liquid(grid, r) * 1e-6, solid = Solid(grid, r) * 1e-6;
      e += (liquid + solid) * CondensedWaterCp * t;
      e += liquid * WaterFusionJmol;
      return e;
    }

    /// <summary>
    /// Two 62.5 m^3 regions of air. Region A starts at ~120 kPa and B at ~80 kPa so air flows A to B
    /// through the face when connected. Water has no vapour curve here, so evaporation stays out of
    /// the energy books.
    /// </summary>
    private static AtmosphereManager CreateSim(out AtmosphereGrid grid, bool settled, bool fusion, bool connected,
                                               float startTempK = 293.15f)
    {
      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } }
      };
      var gases = new List<GasDefinition>
      {
        new GasDefinition { Id = N2, Name = "N2", ChemicalFormula = "N2", Properties = new GasProperties
          { MolarMass = 28.014f, CollisionDiameterAngstroms = 3.64f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.1f, MolarHeatCapacityCv = 29.1f - 8.314f } },
        new GasDefinition { Id = O2, Name = "O2", ChemicalFormula = "O2", Properties = new GasProperties
          { MolarMass = 31.999f, CollisionDiameterAngstroms = 3.46f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.4f, MolarHeatCapacityCv = 29.4f - 8.314f } },
        new GasDefinition { Id = H2O, Name = "Water", ChemicalFormula = "H2O", Properties = new GasProperties
          {
            MolarMass = 18.015f, CollisionDiameterAngstroms = 2.641f, DiffusionConstant = 1f,
            MolarHeatCapacityCp = 33.6f, MolarHeatCapacityCv = 33.6f - 8.314f,
            MeltingPoint_K = 273.15f, LiquidMolarVolume_m3 = 1.807e-5f,
            EnthalpyOfFusion_Jmol = fusion ? WaterFusionJmol : 0f
          } }
      };

      var faces = new List<RegionFaceLink>();
      if (connected)
        faces.Add(new RegionFaceLink
        {
          RegionA = A, RegionB = B, FaceType = 0,
          TotalPermeability = 1f, TotalConductance = 0f, TotalSurfaceArea = 1f,
          FlowDirection = 0, RegulatorKpa = -1f,
          MinCollisionDiameter = 0f, MaxCollisionDiameter = float.MaxValue
        });

      const int cells = 2;
      var config = new SimulationConfig
      {
        MapWidth = cells, MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = startTempK, TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = A, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = B, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = A, RoomID = 1, TemperatureK = startTempK, RegionCells = new List<int> { 0 }, SettledCondensate = settled },
          new RegionInitializationData { SimIndex = B, RoomID = 1, TemperatureK = startTempK, RegionCells = new List<int> { 1 }, SettledCondensate = settled }
        },
        RegionFaces = faces,
        RegionFaceCellPairOffsets = new List<int>(), RegionFaceCellPairCounts = new List<int>(),
        RegionFaceCellSimA = new List<int>(), RegionFaceCellSimB = new List<int>(),
        CellThermalConductivity = new float[cells],
        CellThermalCapacity = new float[cells],
        CellStructuralConductance = new float[cells],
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
      foreach (var face in faces)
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

      grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);

      grid.RegionPhysicsBuffer.RegionVolumes[A] = 62.5f;
      grid.RegionPhysicsBuffer.RegionVolumes[B] = 62.5f;
      for (int g = 0; g < grid.GasCount; g++)
        for (int r = 0; r < 2; r++)
          grid.RegionGasComposition.uMoles[Idx(grid, g, r)] = 0;

      // ~120 kPa in A, ~80 kPa in B at 293 K (n = PV/RT).
      double perKpa = 62.5 * 1000 / (8.314462618 * startTempK) * 1e6; // µmol per kPa
      grid.RegionGasComposition.uMoles[Idx(grid, N2, A)] = (long)(0.79 * 120 * perKpa);
      grid.RegionGasComposition.uMoles[Idx(grid, O2, A)] = (long)(0.21 * 120 * perKpa);
      grid.RegionGasComposition.uMoles[Idx(grid, N2, B)] = (long)(0.79 * 80 * perKpa);
      grid.RegionGasComposition.uMoles[Idx(grid, O2, B)] = (long)(0.21 * 80 * perKpa);
      for (int r = 0; r < 2; r++) grid.RecalculateRegionPressure(r);
      return manager;
    }
  }
}
