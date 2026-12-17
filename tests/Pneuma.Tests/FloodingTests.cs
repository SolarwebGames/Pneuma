using System;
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
  /// Rooms that flood: liquid deeper than a puddle flows between floodable regions by the pressure at
  /// the floor, and a submerged outdoors pushes its liquid in through breaches until the trapped air
  /// is compressed to match the depth (or has escaped as bubbles).
  /// </summary>
  [TestFixture]
  public class FloodingTests
  {
    internal const int N2 = 0, O2 = 1, H2O = 2;
    internal const int A = 0, B = 1;
    internal const float TickSeconds = 4f / 60f;
    internal const float RoomVolume = 25f; // 10 tiles
    internal const float WaterMolarVolume = 1.807e-5f;
    internal const float DepthM = 20f;

    // ------------------------------------------------------------------------------------
    // Hydrostatics

    [Test]
    public void SubmergedEnvironment_PressureGrowsWithDepth()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 0);
      var env = grid.AmbientEnvironment;

      Assert.IsTrue(env.IsSubmerged);
      Assert.AreEqual(1000f, env.LiquidDensityKgM3, 5f, "Water's density from its molar mass and volume");
      float expectedFloor = 101.325f + 1000f * 9.80665f * DepthM / 1000f;
      Assert.AreEqual(expectedFloor, env.FloorPressureKpa, 1.5f, "Floor pressure is the surface plus rho*g*depth");
      Assert.AreEqual(env.FloorPressureKpa - LiquidMath.HeadKpa(env.LiquidDensityKgM3, LiquidMath.CellHeightM),
          env.SentinelGasPressureKpa, 0.01f, "The sentinel's gas sits at ceiling height");
      Assert.AreEqual(env.SentinelGasPressureKpa, grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex], 0.5f);
    }

    /// <summary>The sentinel is re-synced from the environment every tick; it must keep the depth's pressure.</summary>
    [Test]
    public void SubmergedSentinel_KeepsItsPressure_AcrossTicks()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 0);
      Run(manager, seconds: 2f);
      Assert.AreEqual(grid.AmbientEnvironment.SentinelGasPressureKpa,
          grid.RegionGasComposition.PressureKpa[grid.SentinelRegionIndex], 0.5f);
    }

    // ------------------------------------------------------------------------------------
    // Room to room

    [Test]
    public void FloodedRoom_SpillsIntoTheNext_UntilLevelsMatch_AndConservesWater()
    {
      using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, roomFace: true);
      Water(grid, A, VolumeToUMol(10f)); // 1 m deep
      long total = Water(grid, A) + Water(grid, B);

      Run(manager, seconds: 120f);

      float hA = Height(grid, A), hB = Height(grid, B);
      Assert.AreEqual(0.5f, hA, 0.03f, $"Levels meet halfway. A {hA:F3} m, B {hB:F3} m");
      Assert.AreEqual(0.5f, hB, 0.03f, $"Levels meet halfway. A {hA:F3} m, B {hB:F3} m");
      Assert.AreEqual(total, Water(grid, A) + Water(grid, B), "Not a micromole of water made or lost");
    }

    [Test]
    public void Puddle_DoesNotFlow()
    {
      using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, roomFace: true);
      Water(grid, A, VolumeToUMol(0.02f)); // 2 mm over the room

      Run(manager, seconds: 30f);

      Assert.AreEqual(0L, Water(grid, B), "A puddle stays where it lies");
    }

    // ------------------------------------------------------------------------------------
    // Breaches onto a submerged outdoors

    /// <summary>
    /// A breach only at floor level (a moon pool): the air cannot get out, so the sea rises until the
    /// compressed air plus the water's head balance the pressure outside at the floor.
    /// </summary>
    [Test]
    public void FloorBreach_FillsToTheAirBellEquilibrium()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 1, sentinelPortDepth: 1f);
      long gasBefore = grid.RegionGasComposition.TotalUMoles[A];

      Run(manager, seconds: 300f);

      var env = grid.AmbientEnvironment;
      float floor = grid.RegionGasComposition.PressureKpa[A] + LiquidMath.HeadKpa(1000f, Height(grid, A));
      Assert.Greater(Height(grid, A), 1.0f, "At 20 m the sea compresses the air into well under half the room");
      Assert.Less(Height(grid, A), 2.3f, "but cannot flood it: the air is trapped");
      Assert.AreEqual(env.FloorPressureKpa, floor, env.FloorPressureKpa * 0.03f, "Floor pressures balance");
      Assert.AreEqual(gasBefore, grid.RegionGasComposition.TotalUMoles[A], gasBefore * 0.01,
          "The trapped air stays in the room");
    }

    /// <summary>A full-height breach: the air bubbles out of the top as the sea pours in at the bottom.</summary>
    [Test]
    public void FullHeightBreach_FloodsTheRoom()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 1, sentinelPortDepth: 0f);
      long gasBefore = grid.RegionGasComposition.TotalUMoles[A];

      Run(manager, seconds: 600f);

      float fill = LiquidMath.FillFraction(grid.RegionPhysicsBuffer.LiquidVolumeM3[A], RoomVolume);
      Assert.Greater(fill, 0.9f, $"The room floods. Fill {fill:P1}");
      Assert.Less(grid.RegionGasComposition.TotalUMoles[A], gasBefore / 2, "Most of the air escaped as bubbles");
    }

    [Test]
    public void SubmergedOutdoors_PushesNoGasIn()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 1, sentinelPortDepth: 0f,
          roomPressureKpa: 20f);
      long n2Before = Gas(grid, N2, A);

      Run(manager, seconds: 30f);

      Assert.LessOrEqual(Gas(grid, N2, A), n2Before, "No air arrives from under the sea");
      Assert.Greater(Water(grid, A), 0L, "Water does");
      // The only oxygen in the room is what the water brought dissolved (some of it bubbling out
      // into the low-pressure air): never more than the sea's share of what arrived.
      long o2 = Gas(grid, O2, A) + grid.LiquidComposition.uMoles[Idx(grid, O2, A)];
      Assert.LessOrEqual(o2, (long)(Water(grid, A) * (0.00001 / 0.99999)) + 1000,
          "Oxygen arrives only dissolved in the water");
    }

    [Test]
    public void Floodwater_CarriesItsDissolvedOxygen()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 1, sentinelPortDepth: 0f);
      Assert.AreEqual(0L, Gas(grid, O2, A), "Precondition: the room holds only nitrogen");

      Run(manager, seconds: 60f);

      long o2 = Gas(grid, O2, A) + grid.LiquidComposition.uMoles[Idx(grid, O2, A)];
      Assert.Greater(o2, 0L, "Oxygen dissolved in the sea arrives with it");
    }

    [Test]
    public void SealedRoom_StaysDry()
    {
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 1, sentinelPortDepth: 0f,
          breachPermeability: 0f);

      Run(manager, seconds: 60f);

      Assert.AreEqual(0L, Water(grid, A), "An intact hull keeps the sea out");
    }

    // ------------------------------------------------------------------------------------
    // Pumps

    [Test]
    public void BilgePump_AtTheFloor_DrainsAFloodedRoom()
    {
      var pump = new RegionFaceLink
      {
        RegionA = A, RegionB = B, FaceType = 0, TotalPermeability = 0.1f, TotalSurfaceArea = 1f,
        FlowDirection = 1, ActivePumpRate = 3e9f, RegulatorKpa = -1f, PortDepthA = 1f, PortDepthB = 0f
      };
      using var manager = CreateSim(out var grid, submerged: false, sentinelFaces: 0, bIsTank: true,
          extraFaces: new List<RegionFaceLink> { pump });
      Water(grid, A, VolumeToUMol(5f));
      long total = Water(grid, A);

      Run(manager, seconds: 60f);

      Assert.Less(Water(grid, A), total * 0.7, "The pump empties the room from the bottom");
      Assert.AreEqual(total, Water(grid, A) + Water(grid, B), total * 1e-6, "into the tank, losing nothing");
    }

    [Test]
    public void SeaIntake_PumpsTheSeaIntoATank()
    {
      var intake = new RegionFaceLink
      {
        RegionA = B, RegionB = SentinelPlaceholder, FaceType = 0, TotalPermeability = 0.1f, TotalSurfaceArea = 1f,
        FlowDirection = -1, ActivePumpRate = 3e9f, RegulatorKpa = -1f
      };
      using var manager = CreateSim(out var grid, submerged: true, sentinelFaces: 0, bIsTank: true,
          extraFaces: new List<RegionFaceLink> { intake });

      Run(manager, seconds: 30f);

      Assert.Greater(Water(grid, B), VolumeToUMol(0.5f), "Sea water arrives in the tank");
      Assert.Greater(grid.LiquidComposition.uMoles[Idx(grid, O2, B)], 0L, "with its dissolved oxygen");
    }

    internal const int SentinelPlaceholder = -99;

    internal static void Run(AtmosphereManager manager, float seconds)
    {
      int ticks = (int)math.round(seconds / TickSeconds);
      for (int i = 0; i < ticks; i++) manager.Tick(TickSeconds);
    }

    internal static int Idx(AtmosphereGrid g, int gas, int r) => g.GetRegionUMoleIndex(gas, r);
    internal static long Water(AtmosphereGrid g, int r) => g.LiquidComposition.uMoles[Idx(g, H2O, r)];
    internal static void Water(AtmosphereGrid g, int r, long v) => g.LiquidComposition.uMoles[Idx(g, H2O, r)] = v;
    internal static long Gas(AtmosphereGrid g, int gas, int r) => g.RegionGasComposition.uMoles[Idx(g, gas, r)];
    internal static long VolumeToUMol(float m3) => (long)(m3 / WaterMolarVolume * 1e6);
    internal static float Height(AtmosphereGrid g, int r) =>
        LiquidMath.LiquidHeight(Water(g, r) * 1e-6f * WaterMolarVolume, g.RegionPhysicsBuffer.RegionVolumes[r]);

    /// <summary>
    /// Two floodable 25 m^3 rooms of air (N2 only, so oxygen can be traced), optionally joined by a
    /// doorway, region A optionally breached onto the outdoors, which is optionally a 20 m deep sea of
    /// oxygenated water.
    /// </summary>
    internal static AtmosphereManager CreateSim(out AtmosphereGrid grid, bool submerged, int sentinelFaces,
        bool roomFace = false, float sentinelPortDepth = 0f, float breachPermeability = 0.5f,
        float roomPressureKpa = 101.325f, float tempK = 283.15f,
        bool bIsTank = false, List<RegionFaceLink>? extraFaces = null,
        float waterFusionJmol = 0f, float iceMolarVolume = 0f,
        Action<List<AtomDefinition>, List<GasDefinition>>? customizeGases = null)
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
          { MolarMass = 31.999f, CollisionDiameterAngstroms = 3.46f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.4f, MolarHeatCapacityCv = 29.4f - 8.314f,
            HenrySolubilityMolPerKgAtm = 0.0013f } },
        new GasDefinition { Id = H2O, Name = "Water", ChemicalFormula = "H2O", Properties = new GasProperties
          {
            MolarMass = 18.015f, CollisionDiameterAngstroms = 2.641f, DiffusionConstant = 1f,
            MolarHeatCapacityCp = 33.6f, MolarHeatCapacityCv = 33.6f - 8.314f,
            MeltingPoint_K = 273.15f, LiquidMolarVolume_m3 = WaterMolarVolume,
            EnthalpyOfFusion_Jmol = waterFusionJmol, SolidMolarVolume_m3 = iceMolarVolume
          } }
      };

      customizeGases?.Invoke(atoms, gases);

      const int cells = 2;
      int sentinel = cells + AtmosphereGrid.MaxDynRegions;
      var faces = new List<RegionFaceLink>();
      if (roomFace)
        faces.Add(new RegionFaceLink
        {
          RegionA = A, RegionB = B, FaceType = 0,
          TotalPermeability = 2f, TotalSurfaceArea = 2.5f, RegulatorKpa = -1f
        });
      if (extraFaces != null)
        foreach (var f in extraFaces)
        {
          if (f.RegionB == SentinelPlaceholder) f.RegionB = sentinel;
          faces.Add(f);
        }
      for (int i = 0; i < sentinelFaces; i++)
        faces.Add(new RegionFaceLink
        {
          RegionA = A, RegionB = sentinel, FaceType = 0,
          TotalPermeability = breachPermeability, TotalSurfaceArea = 2.5f, RegulatorKpa = -1f,
          PortDepthA = sentinelPortDepth, PortDepthB = sentinelPortDepth
        });

      var ambient = new ExternalEnvironment
      {
        TemperatureK = tempK, TotalPressureKpa = 101.325f,
        GasProportions = new List<ExternalEnvironment.GasProportion>
        {
          new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
          new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
        }
      };
      if (submerged)
      {
        ambient.LiquidDepthM = DepthM;
        ambient.LiquidProportions = new List<ExternalEnvironment.GasProportion>
        {
          new ExternalEnvironment.GasProportion("H2O") { Proportion = 0.99999f },
          new ExternalEnvironment.GasProportion("O2") { Proportion = 0.00001f }
        };
      }

      var config = new SimulationConfig
      {
        MapWidth = cells, MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = ambient,
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = A, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = B, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = A, RoomID = 1, TemperatureK = tempK, RegionCells = new List<int> { 0 }, SettledCondensate = true, Floodable = true },
          new RegionInitializationData { SimIndex = B, RoomID = 2, TemperatureK = tempK, RegionCells = new List<int> { 1 }, SettledCondensate = !bIsTank, Floodable = !bIsTank }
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
        bool toSentinel = face.RegionB == sentinel;
        config.RegionFaceCellPairCounts.Add(toSentinel ? 0 : 1);
        if (!toSentinel)
        {
          config.RegionFaceCellSimA.Add(face.RegionA);
          config.RegionFaceCellSimB.Add(face.RegionB);
        }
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

      // The face-metric recompute derives permeability from the cells behind a face; these fixtures
      // state it directly.
      for (int f = 0; f < faces.Count; f++)
      {
        grid.RegionFaceBuffer.FaceGasPermeability[f] = faces[f].TotalPermeability;
        grid.RegionFaceBuffer.FacePortDepthA[f] = faces[f].PortDepthA;
        grid.RegionFaceBuffer.FacePortDepthB[f] = faces[f].PortDepthB;
      }

      if (bIsTank) grid.RegionPhysicsBuffer.RetainsLiquidPool[B] = 1;
      for (int r = 0; r < cells; r++)
      {
        grid.RegionPhysicsBuffer.RegionVolumes[r] = RoomVolume;
        for (int g = 0; g < grid.GasCount; g++)
          grid.RegionGasComposition.uMoles[Idx(grid, g, r)] = 0;
        double perKpa = RoomVolume * 1000 / (8.314462618 * tempK) * 1e6; // µmol per kPa
        grid.RegionGasComposition.uMoles[Idx(grid, N2, r)] = (long)(roomPressureKpa * perKpa);
        grid.RecalculateRegionPressure(r);
      }
      return manager;
    }
  }
}
