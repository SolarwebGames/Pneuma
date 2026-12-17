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
  /// Covers the three-node structural heat model. Each region's gas, shell (roof, floor and its share of
  /// the walls) and internal mass are separate nodes with their own capacities; the capacities come from
  /// the per-cell topology cache; and heat moves between the nodes only along explicit paths.
  /// </summary>
  [TestFixture]
  public class StructuralHeatTests
  {
    private const int N2 = 0;
    private const int O2 = 1;
    private const int RoomA = 0;
    private const int RoomB = 1;

    private const float AmbientKpa = 101.325f;
    private const float VacuumKpa = 0.0001f;
    // Heat flows on the game clock: one sim second carries ThermalMath.PhysicalSecondsPerSimSecond
    // physical seconds of W-based transfer, so expected joules scale by that factor.
    private const float GameTickSeconds = 4f / 60f;

    // ------------------------------------------------------------------ gas node

    [Test]
    public void GasHeat_DividesByGasCapacityOnly()
    {
      // The gas node holds the gas and nothing else. Structure used to be added to this capacity as
      // well, which made a room's air respond as sluggishly as its walls.
      const float uMoles = 100_000_000f;
      const float volume = 2.5f;
      const float cp = 29.1f;

      float capacity = (cp - 8.314f) * 100f + ThermalMath.VacuumCapacityPerCellJK;
      float temperature = 300f;
      ThermalMath.ApplyHeat(ref temperature, uMoles, volume, cp, capacity);

      Assert.AreEqual(301f, temperature, 1e-3f, "One gas capacity of joules must raise the gas exactly 1 K.");
    }

    // ------------------------------------------------------------------ films

    [Test]
    public void Film_InVacuumRoom_ExchangesNothing()
    {
      // A vented room's walls keep their heat: there is no gas to carry a film.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 300f, pressureKpa: VacuumKpa))
      {
        float flux = RunFilm(manager, grid, pressureKpa: VacuumKpa);
        Assert.Less(System.Math.Abs(flux), 0.01f * ThermalMath.PhysicalSecondsPerSimSecond, $"No gas, no film. Observed {flux:F5} J.");
      }
    }

    [Test]
    public void Film_AtOneAtmosphere_MatchesItsConductance()
    {
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 300f, pressureKpa: AmbientKpa))
      {
        float flux = RunFilm(manager, grid, pressureKpa: AmbientKpa);
        float expected = 50f * 100f * GameTickSeconds * ThermalMath.PhysicalSecondsPerSimSecond;
        Assert.AreEqual(expected, flux, expected * 0.01f, "At one atmosphere the film carries h·A·ΔT.");
      }
    }

    [Test]
    public void FilmGasFactor_ScalesWithMolarCp_AndMatchesAirAtStandardCp()
    {
      float airFactor = ThermalMath.FilmGasFactor(AmbientKpa, ThermalMath.StandardAirMolarCp);
      Assert.AreEqual(ThermalMath.FilmPressureFactor(AmbientKpa), airFactor, 1e-4f,
          "At standard air molar Cp, FilmGasFactor should match FilmPressureFactor.");

      float highCpFactor = ThermalMath.FilmGasFactor(AmbientKpa, ThermalMath.StandardAirMolarCp * 1.5f);
      float lowCpFactor = ThermalMath.FilmGasFactor(AmbientKpa, ThermalMath.StandardAirMolarCp * 0.7f);
      Assert.Greater(highCpFactor, airFactor, "Higher molar Cp gas should carry more convective film heat.");
      Assert.Less(lowCpFactor, airFactor, "Lower molar Cp gas should carry less convective film heat.");
      Assert.AreEqual(0f, ThermalMath.FilmGasFactor(0f, ThermalMath.StandardAirMolarCp), 1e-6f,
          "Vacuum must still have zero film factor.");
    }

    // ------------------------------------------------------------------ aggregation

    [Test]
    public void WallBetweenRooms_IsSharedEqually()
    {
      AtmosphereGrid grid;
      using (CreateWalledSim(out grid, wallCapacity: 1000f, slabCapacity: 100f, cellCapacity: 0f, cellFilm: 0f))
      {
        var phys = grid.RegionPhysicsBuffer;

        Assert.AreEqual(700f, phys.EnclosingThermalCapacity[RoomA], 1e-3f,
            "Room A's shell: its roof and floor plus half the wall it shares with room B.");
        Assert.AreEqual(700f, phys.EnclosingThermalCapacity[RoomB], 1e-3f,
            "Room B's shell: its roof and floor plus the other half of the wall.");

        float expectedFilm = ThermalMath.IndoorFilmCoefficientWm2K
                           * (2f * RegionStructureAggregator.SlabAreaPerCellM2 + RegionStructureAggregator.WallFaceAreaM2);
        Assert.AreEqual(expectedFilm, phys.EnclosingThermalConductance[RoomA], 1e-3f,
            "The shell film covers the roof, the floor and the one wall face the room sees.");
      }
    }

    [Test]
    public void RecomputeRegion_TracksCellChangesExactly()
    {
      // Totals are rebuilt from cells, so changing a cell and changing it back must return the region
      // exactly to where it was — the drift the old add-and-subtract bookkeeping could not avoid.
      AtmosphereGrid grid;
      using (CreateWalledSim(out grid, wallCapacity: 1000f, slabCapacity: 100f, cellCapacity: 250f, cellFilm: 3f))
      {
        var phys = grid.RegionPhysicsBuffer;
        float shellBefore = phys.EnclosingThermalCapacity[RoomA];
        float internalBefore = phys.InternalMassThermalCapacity[RoomA];

        grid.TopologyBuffer.CellThermalCapacity[1] = 3000f;
        RegionStructureAggregator.RecomputeRegion(grid, RoomA);
        RegionStructureAggregator.RecomputeRegion(grid, RoomB);

        Assert.AreEqual(1700f, phys.EnclosingThermalCapacity[RoomA], 1e-3f, "A heavier wall must reach both rooms' shells.");

        grid.TopologyBuffer.CellThermalCapacity[1] = 1000f;
        RegionStructureAggregator.RecomputeRegion(grid, RoomA);
        RegionStructureAggregator.RecomputeRegion(grid, RoomB);

        Assert.AreEqual(shellBefore, phys.EnclosingThermalCapacity[RoomA], "Shell capacity must return exactly.");
        Assert.AreEqual(internalBefore, phys.InternalMassThermalCapacity[RoomA], "Internal mass must be untouched.");
        Assert.AreEqual(250f, internalBefore, 1e-3f, "A room's own cell contents are its internal mass.");
      }
    }

    // ------------------------------------------------------------------ conservation

    [Test]
    public void SealedRooms_ConserveEnergyAcrossGasShellAndMass()
    {
      // Two sealed rooms joined by a wall, every node at a different temperature, nothing coupled to the
      // outdoors. Heat may move between gas, shell and furnishings, and between the rooms through the
      // wall, but the total must not change.
      AtmosphereGrid grid;
      using (var manager = CreateWalledSim(out grid, wallCapacity: 20000f, slabCapacity: 5000f, cellCapacity: 8000f, cellFilm: 10f))
      {
        grid.RegionFaceBuffer.FaceThermalConductivity[0] = 50f;

        Pressurize(grid, RoomA, 100_000_000L);
        Pressurize(grid, RoomB, 100_000_000L);

        var phys = grid.RegionPhysicsBuffer;
        SetTemperatures(phys, RoomA, gas: 320f, shell: 280f, mass: 300f);
        SetTemperatures(phys, RoomB, gas: 290f, shell: 310f, mass: 330f);

        manager.Tick(GameTickSeconds);
        double before = TotalEnergy(grid);

        for (int i = 0; i < 1000; i++) manager.Tick(GameTickSeconds);
        double after = TotalEnergy(grid);

        Assert.AreEqual(before, after, System.Math.Abs(before) * 1e-3,
            $"Energy drifted by {after - before:F1} J of {before:F1} J.");
        Assert.Less(System.Math.Abs(phys.TemperatureK[RoomA] - phys.EnclosingTemperatureK[RoomA]), 40f,
            "The nodes must actually have exchanged heat, or the conservation check proves nothing.");
      }
    }

    // ------------------------------------------------------------------ insulated assemblies

    [Test]
    public void SlabConductance_WithInsulation_IsSeriesResistance()
    {
      var wall = new StructuralProperties { ThermalConductivity = 50f, ThicknessM = 0.03f, InsulationRSI = 3.5f };

      float expected = 2.5f / (0.03f / 50f + 3.5f);
      Assert.AreEqual(expected, wall.SlabConductance(2.5f), expected * 1e-4f,
          "Insulation must sit in series with the solid: A / (t/k + R).");
    }

    [Test]
    public void EffectiveEmissivity_BehindInsulation_Drops()
    {
      var bare = new StructuralProperties { RadiativeConductivity = 0.35f };
      var insulated = new StructuralProperties { RadiativeConductivity = 0.35f, InsulationRSI = 3.5f };

      Assert.AreEqual(0.35f, bare.EffectiveEmissivity(), "A bare surface keeps its emissivity exactly.");
      Assert.AreEqual(0.044f, insulated.EffectiveEmissivity(), 0.002f,
          "Steel behind R 3.5 insulation should radiate like an insulated hull.");
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>
    /// Runs the gas-structure film pass for room A with its shell 100 K above its gas and a 50 W/K film,
    /// and returns the shell-to-gas flux computed.
    /// </summary>
    private static float RunFilm(AtmosphereManager manager, AtmosphereGrid grid, float pressureKpa)
    {
      // DoStructuralThermalPasses runs over the active-region list, so it must be populated first
      // or the exchange computes for nobody and the flux reads zero.
      TestSimulationHelper.PrimeRegionActivity(manager);

      var phys = grid.RegionPhysicsBuffer;
      phys.EnclosingThermalCapacity[RoomA] = 1e6f;
      phys.EnclosingThermalConductance[RoomA] = 50f;
      phys.EnclosingTemperatureK[RoomA] = 400f;
      phys.TemperatureK[RoomA] = 300f;
      grid.RegionGasComposition.PressureKpa[RoomA] = pressureKpa;

      manager.RegionDiffusion.DoStructuralThermalPasses(GameTickSeconds).Complete();
      return phys.EnclosingGasHeatFlux[RoomA];
    }

    private static void SetTemperatures(RegionPhysicsBuffer phys, int region, float gas, float shell, float mass)
    {
      phys.TemperatureK[region] = gas;
      phys.PreviousTemperatureK[region] = gas;
      phys.EnclosingTemperatureK[region] = shell;
      phys.PreviousEnclosingTemperatureK[region] = shell;
      phys.InternalMassTemperatureK[region] = mass;
      phys.PreviousInternalMassTemperatureK[region] = mass;
    }

    /// <summary>Σ C·T over every node of both rooms. All temperatures stay below 100 °C, so capacities are constant.</summary>
    private static double TotalEnergy(AtmosphereGrid grid)
    {
      var phys = grid.RegionPhysicsBuffer;
      double total = 0;
      for (int r = RoomA; r <= RoomB; r++)
      {
        float gasCapacity = ThermalMath.GetRegionThermalCapacity(
            grid.RegionGasComposition.TotalUMoles[r], phys.RegionVolumes[r], phys.MixtureMolarCp[r], phys.TemperatureK[r]);
        total += (double)gasCapacity * phys.TemperatureK[r];
        total += (double)phys.EnclosingThermalCapacity[r] * phys.EnclosingTemperatureK[r];
        total += (double)phys.InternalMassThermalCapacity[r] * phys.InternalMassTemperatureK[r];
      }
      return total;
    }

    private static void Pressurize(AtmosphereGrid grid, int region, long totalUMoles)
    {
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, region)] = (long)(totalUMoles * 0.79);
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, region)] = totalUMoles - (long)(totalUMoles * 0.79);
      grid.RegionGasComposition.TotalUMoles[region] = totalUMoles;
      grid.RecalculateRegionPressure(region);
    }

    /// <summary>
    /// A 3×1 map: room A in cell 0, a wall in cell 1, room B in cell 2. Face 0 joins the rooms through the
    /// wall, sealed. Every simulated cell has a roof and a floor of <paramref name="slabCapacity"/> each
    /// and contents of <paramref name="cellCapacity"/> with a film of <paramref name="cellFilm"/> W/K.
    /// </summary>
    private static AtmosphereManager CreateWalledSim(out AtmosphereGrid grid, float wallCapacity, float slabCapacity,
                                                     float cellCapacity, float cellFilm)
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
          Id = N2, Name = "N2", ChemicalFormula = "N2",
          Properties = new GasProperties { MolarMass = 28.014f, CollisionDiameterAngstroms = 3.64f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 29.1f, MolarHeatCapacityCv = 20.8f }
        },
        new GasDefinition
        {
          Id = O2, Name = "O2", ChemicalFormula = "O2",
          Properties = new GasProperties { MolarMass = 31.999f, CollisionDiameterAngstroms = 3.46f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 29.4f, MolarHeatCapacityCv = 21.1f }
        }
      };

      var config = new SimulationConfig
      {
        MapWidth = 3,
        MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = 293.15f,
          TotalPressureKpa = AmbientKpa,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = RoomA, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 2, WorldPos = new WorldPos(2, 0), RegionIndex = RoomB, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = RoomA, RoomID = 1, TemperatureK = 293.15f, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = RoomB, RoomID = 2, TemperatureK = 293.15f, RegionCells = new List<int> { 2 } }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          new RegionFaceLink { RegionA = RoomA, RegionB = RoomB, FaceType = 0, TotalPermeability = 0f, TotalConductance = 0f, TotalSurfaceArea = 2.5f }
        },
        RegionFaceCellPairOffsets = new List<int> { 0 },
        RegionFaceCellPairCounts = new List<int> { 1 },
        RegionFaceCellSimA = new List<int> { 0 },
        RegionFaceCellSimB = new List<int> { 1 }
      };

      config.CellThermalConductivity = new float[3] { 0f, 50f, 0f };
      config.CellThermalCapacity = new float[3] { cellCapacity, wallCapacity, cellCapacity };
      config.CellStructuralConductance = new float[3] { cellFilm, 0f, cellFilm };
      config.CellGasPermeability = new float[3] { 1f, 0f, 1f };
      config.CellFlowArea = new float[3] { 1f, 1f, 1f };
      config.CellMaxPressureDeltaKpa = new float[3] { 1000f, 1000f, 1000f };
      config.CellMinColDia = new float[3];
      config.CellMaxColDia = new float[3] { 10f, 10f, 10f };
      config.CellPumpRate = new float[3];
      config.CellFlowDirX = new sbyte[3];
      config.CellFlowDirZ = new sbyte[3];
      // Roof/floor transfer path, added to SimulationConfig after these fixtures were
      // written. Zero means a sealed roof and floor with no vertical heat exchange, which
      // is what these face-to-face mixing fixtures assume.
      config.CellTopRadiativeConductivity = new float[3];
      config.CellBottomRadiativeConductivity = new float[3];
      config.CellFlags = new byte[3] { 0x08, 0x01, 0x08 }; // simulated, wall (barrier), simulated
      config.CellTopPermeability = new float[3];
      config.CellTopConductivity = new float[3];
      config.CellBottomPermeability = new float[3];
      config.CellBottomConductivity = new float[3];
      config.CellTopCapacity = new float[3] { slabCapacity, 0f, slabCapacity };
      config.CellBottomCapacity = new float[3] { slabCapacity, 0f, slabCapacity };
      config.CellRadiativeConductivity = new float[3];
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

      return manager;
    }
  }
}
