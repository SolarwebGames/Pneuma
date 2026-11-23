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

    /// <summary>Water charge seeded entirely as vapour: 10,000 mol.</summary>
    private const long SeededWaterUMoles = 10_000_000_000L;

    [Test]
    public void SupersaturatedVaporInSealedTank_CausesTemperaturePressureRunaway()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankRoomSim(out grid))
      {
        // The old FillNutrientHolder mix: 25,000 mol N2 + 10,000 mol H2O, all as gas.
        // H2O partial pressure ≈ 4,000 kPa vs pSat(293 K) ≈ 2.3 kPa.
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = 25_000_000_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)] = SeededWaterUMoles;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(RoomRegion);

        float initialPressure = grid.RegionGasComposition.PressureKpa[TankRegion];

        Run(manager, seconds: 100f);

        float tempK = grid.RegionPhysicsBuffer.TemperatureK[TankRegion];
        float pressure = grid.RegionGasComposition.PressureKpa[TankRegion];
        long liquid = grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)];

        long vaporLeft = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(H2O, TankRegion)];

        Assert.Greater(liquid, 0L, "Supersaturated water vapor should have condensed");
        Assert.Greater(tempK, 350f,
            $"Latent heat of condensation should drive a large temperature rise. Temp: {tempK} K");

        // Condensation stops where the vapour left behind is saturated at the new, higher
        // temperature. With the latent heat all retained, that is near 514 K with ~5,500 of the
        // 10,000 mol still vapour: 4,480 mol x 35.2 kJ/mol into ~735 kJ/K of gas. This used to
        // demand under 200 mol left, which was only reachable because a 2 K-per-tick clamp on the
        // phase step threw most of the heat away (measured then: 354 K, 104 mol).
        long totalUMoles = grid.RegionGasComposition.TotalUMoles[TankRegion];
        float vaporKpa = pressure * (float)((double)vaporLeft / totalUMoles);
        float pSatKpa = math.pow(10f, 5.40221f - 1838.675f / (-31.737f + tempK)) * 100f;
        Assert.Less(vaporLeft, SeededWaterUMoles * 3 / 5,
            $"A large share of the supersaturated vapour should condense. {vaporLeft} uMol left of {SeededWaterUMoles}.");
        Assert.AreEqual(pSatKpa, vaporKpa, pSatKpa * 0.05f,
            $"The remaining vapour should sit at saturation for the final temperature ({tempK:F1} K).");

        // NOT a pressure rise. This assertion used to demand pressure > initial * 1.1, which cannot
        // happen and contradicted the temperature assertion above: 28% of the gas moles leave the gas
        // phase, so P = nRT/V only recovers its starting value if T rises by more than 35000/25104,
        // i.e. above 409 K — while the test itself only asks for 350 K. Measured end state is
        // 25,104 mol at 354.3 K, and 12,122 kPa is exactly what that predicts from 35,000 mol at
        // 293.15 K and 13,985 kPa.
        //
        // What is worth pinning is that pressure still tracks the ideal-gas law on the remaining gas,
        // which is what catches a mole-accounting error in the phase change.
        // The condensate takes its share of the vessel (18.015 cm^3/mol, the 1 g/cm^3 default), so the
        // gas has the rest.
        float volume = grid.RegionPhysicsBuffer.RegionVolumes[TankRegion] - liquid * 1e-6f * 18.015e-6f;
        long totalGasUMoles = grid.RegionGasComposition.TotalUMoles[TankRegion];
        float predictedKpa = (float)((totalGasUMoles * 1e-6 * 8.314462618 * tempK) / (volume * 1000.0));
        Assert.AreEqual(predictedKpa, pressure, predictedKpa * 0.01f,
            $"Tank pressure must track nRT/V on the gas that is left. {totalGasUMoles} uMol at " +
            $"{tempK:F1} K in {volume} m^3 predicts {predictedKpa:F1} kPa, observed {pressure:F1}.");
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
