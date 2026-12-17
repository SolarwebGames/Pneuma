using System;
using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Metabolism;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests;

/// <summary>
/// Breathing with the head under liquid: an air-breather holds its breath (exchanges nothing), and a
/// water-breather ventilates the gases dissolved in the liquid at their Henry's-law partial pressures.
/// </summary>
[TestFixture]
public sealed class BreathingUnderLiquidTests
{
    private const int N2 = 0, O2 = 1, CO2 = 2, H2O = 3;
    private const int AirRoom = 0, WaterRoom = 1;

    [Test]
    public void BreathHold_ExchangesNothing_AndRunsDownTheLungs()
    {
        var (manager, grid, def) = CreateSim();
        try
        {
            var pawn = new StubMetabolizer(position: AirRoom);
            manager.Metabolism.AddMetabolizer(pawn, def);
            var batch = (MetabolismBatch)pawn.BatchReference!;
            Saturate(batch, pawn);

            for (int t = 0; t < 60; t++) manager.Tick(1f / 15f, 4); // let the lungs fill with air first
            long lungO2Before = batch.LungStorage[batch.GetGasIndex(pawn.BatchIndex, O2)];
            long roomO2Before = Gas(grid, O2, AirRoom);
            long roomCO2Before = Gas(grid, CO2, AirRoom);

            batch.BreathingMode[pawn.BatchIndex] = BreathingModes.BreathHold;
            for (int t = 0; t < 150; t++) manager.Tick(1f / 15f, 4);

            Assert.Multiple(() =>
            {
                Assert.That(Gas(grid, O2, AirRoom), Is.EqualTo(roomO2Before), "No oxygen is drawn from the room");
                Assert.That(Gas(grid, CO2, AirRoom), Is.EqualTo(roomCO2Before), "and no CO2 exhaled into it");
                Assert.That(batch.LungStorage[batch.GetGasIndex(pawn.BatchIndex, O2)], Is.LessThan(lungO2Before),
                    "The blood keeps drawing on the oxygen held in the lungs");
            });
        }
        finally { Dispose(manager, grid); }
    }

    [Test]
    public void Gills_DrawDissolvedOxygen_FromTheLiquid_NotTheAir()
    {
        var (manager, grid, def) = CreateSim();
        try
        {
            var fish = new StubMetabolizer(position: WaterRoom);
            manager.Metabolism.AddMetabolizer(fish, def);
            var batch = (MetabolismBatch)fish.BatchReference!;
            batch.BreathingMode[fish.BatchIndex] = BreathingModes.Water;
            Saturate(batch, fish);

            long dissolvedO2Before = Liquid(grid, O2, WaterRoom);
            for (int t = 0; t < 150; t++) manager.Tick(1f / 15f, 4);

            Assert.Multiple(() =>
            {
                Assert.That(batch.LungStorage[batch.GetGasIndex(fish.BatchIndex, O2)], Is.GreaterThan(0L),
                    "Gills fill with oxygen from the water");
                Assert.That(Liquid(grid, O2, WaterRoom), Is.LessThan(dissolvedO2Before),
                    "and that oxygen leaves the water");
                Assert.That(Liquid(grid, CO2, WaterRoom), Is.GreaterThan(0L),
                    "CO2 is exhaled into the water");
            });
        }
        finally { Dispose(manager, grid); }
    }

    [Test]
    public void Gills_InWaterAtEquilibriumWithAir_BreatheAtOneAtmosphere_LikeLungsInAir()
    {
        // Water in equilibrium with air holds its gases at the air's partial pressures, so a gill
        // should see about one atmosphere of medium, as a lung in that air does. The dissolved total
        // was in kPa but read as atm, so gills breathed at the 10x clamp.
        var (manager, grid, def) = CreateSim();
        try
        {
            var fish = new StubMetabolizer(position: WaterRoom);
            var lunger = new StubMetabolizer(position: AirRoom);
            manager.Metabolism.AddMetabolizer(fish, def);
            manager.Metabolism.AddMetabolizer(lunger, def);
            var batch = (MetabolismBatch)fish.BatchReference!;
            batch.BreathingMode[fish.BatchIndex] = BreathingModes.Water;
            Saturate(batch, fish);
            Saturate(batch, lunger);

            for (int t = 0; t < 300; t++) manager.Tick(1f / 15f, 4);

            long Lungs(StubMetabolizer m)
            {
                long sum = 0;
                for (int g = 0; g < grid.GasCount; g++) sum += batch.LungStorage[batch.GetGasIndex(m.BatchIndex, g)];
                return sum;
            }
            long gill = Lungs(fish), lung = Lungs(lunger);
            TestContext.Progress.WriteLine($"gill {gill}, lung {lung}");
            Assert.That(gill, Is.InRange(lung / 2, lung * 3 / 2),
                "Gills in air-equilibrated water hold about what lungs in that air do, not ten times it");
        }
        finally { Dispose(manager, grid); }
    }

    [Test]
    public void Gills_InDryAir_HoldBreath()
    {
        var (manager, grid, def) = CreateSim();
        try
        {
            var fish = new StubMetabolizer(position: AirRoom);
            manager.Metabolism.AddMetabolizer(fish, def);
            var batch = (MetabolismBatch)fish.BatchReference!;
            batch.BreathingMode[fish.BatchIndex] = BreathingModes.Water;
            long roomO2Before = Gas(grid, O2, AirRoom);

            for (int t = 0; t < 60; t++) manager.Tick(1f / 15f, 4);

            Assert.That(Gas(grid, O2, AirRoom), Is.EqualTo(roomO2Before), "A fish out of water gets nothing from the air");
            Assert.That(batch.LungStorage[batch.GetGasIndex(fish.BatchIndex, O2)], Is.EqualTo(0L));
        }
        finally { Dispose(manager, grid); }
    }

    // ------------------------------------------------------------------------------------

    private static long Gas(AtmosphereGrid g, int gas, int r) => g.RegionGasComposition.uMoles[g.GetRegionUMoleIndex(gas, r)];
    private static long Liquid(AtmosphereGrid g, int gas, int r) => g.LiquidComposition.uMoles[g.GetRegionUMoleIndex(gas, r)];

    private static void Saturate(MetabolismBatch batch, StubMetabolizer m)
    {
        batch.GlobinLevels[batch.GetGlobinIndex(m.BatchIndex, 0)] = new GlobinState
        {
            OccupantGasId = O2,
            OccupiedUMol = batch.GlobinCapacities[0]
        };
    }

    private static void Dispose(AtmosphereManager manager, AtmosphereGrid grid)
    {
        grid.AmbientEnvironment.Dispose();
        grid.Dispose();
        manager.ExchangerBuffer.Dispose();
        manager.Metabolism.Dispose();
        manager.Dispose();
    }

    /// <summary>Two sealed one-cell rooms: one of air, one of water in equilibrium with air.</summary>
    private static (AtmosphereManager, AtmosphereGrid, GasMetabolism) CreateSim()
    {
        var atoms = new List<AtomDefinition>
        {
            new() { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f, Electronegativity_Pauling = 2.20f } },
            new() { Name = "Carbon", Symbol = "C", AtomicNumber = 6, Properties = new AtomicProperties { AtomicMass_u = 12.011f, Electronegativity_Pauling = 2.55f } },
            new() { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f, Electronegativity_Pauling = 3.04f } },
            new() { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f, Electronegativity_Pauling = 3.44f } },
            new() { Name = "Iron", Symbol = "Fe", AtomicNumber = 26, Properties = new AtomicProperties { AtomicMass_u = 55.845f, Electronegativity_Pauling = 1.83f } },
        };
        var gases = new List<GasDefinition>
        {
            new() { Id = N2, Name = "Nitrogen", ChemicalFormula = "N2", Properties = new GasProperties { MolarMass = 28.013f, CollisionDiameterAngstroms = 3.798f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.12f, MolarHeatCapacityCv = 20.8f, PlasmaSolubility = 40f, ChemicalAffinity = 1f, HenrySolubilityMolPerKgAtm = 0.00065f } },
            new() { Id = O2, Name = "Oxygen", ChemicalFormula = "O2", Properties = new GasProperties { MolarMass = 31.998f, CollisionDiameterAngstroms = 3.467f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.38f, MolarHeatCapacityCv = 21.1f, PlasmaSolubility = 4400f, ChemicalAffinity = 1f, OxidizingPotency = 1f, HenrySolubilityMolPerKgAtm = 0.0013f } },
            new() { Id = CO2, Name = "Carbon Dioxide", ChemicalFormula = "CO2", Properties = new GasProperties { MolarMass = 44.01f, CollisionDiameterAngstroms = 3.941f, DiffusionConstant = 1f, MolarHeatCapacityCp = 37.11f, MolarHeatCapacityCv = 28.8f, PlasmaSolubility = 20000f, ChemicalAffinity = 1f, HenrySolubilityMolPerKgAtm = 0.034f } },
            new() { Id = H2O, Name = "Water", ChemicalFormula = "H2O", Properties = new GasProperties { MolarMass = 18.015f, CollisionDiameterAngstroms = 2.641f, DiffusionConstant = 1f, MolarHeatCapacityCp = 33.6f, MolarHeatCapacityCv = 25.3f, MeltingPoint_K = 273.15f, LiquidMolarVolume_m3 = 1.807e-5f } },
        };

        var config = new SimulationConfig
        {
            MapWidth = 2, MapHeight = 1,
            Gases = gases.ToArray(),
            Ambient = new ExternalEnvironment
            {
                Name = "Air", TemperatureK = 293.15f, TotalPressureKpa = 101.325f,
                GasProportions = new List<ExternalEnvironment.GasProportion> { new("N2") { Proportion = 0.79f }, new("O2") { Proportion = 0.21f } }
            },
            CellData = new List<CellInitializationData>
            {
                new() { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = AirRoom, CellProperties = StructuralProperties.Empty },
                new() { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = WaterRoom, CellProperties = StructuralProperties.Empty },
            },
            RegionData = new List<RegionInitializationData>
            {
                new() { SimIndex = AirRoom, RoomID = 1, TemperatureK = 293.15f, RegionCells = new List<int> { 0 }, SettledCondensate = true, Floodable = true },
                new() { SimIndex = WaterRoom, RoomID = 2, TemperatureK = 293.15f, RegionCells = new List<int> { 1 }, SettledCondensate = true, Floodable = true },
            },
            RegionFaces = new List<RegionFaceLink>(),
            RegionFaceCellPairOffsets = new List<int>(), RegionFaceCellPairCounts = new List<int>(),
            RegionFaceCellSimA = new List<int>(), RegionFaceCellSimB = new List<int>(),
            CellThermalConductivity = new float[2],
            CellThermalCapacity = new float[2] { 1000f, 1000f },
            CellStructuralConductance = new float[2],
            CellGasPermeability = new float[2], CellFlowArea = new float[2],
            CellMaxPressureDeltaKpa = new float[2] { 1000f, 1000f },
            CellMinColDia = new float[2], CellMaxColDia = new float[2] { 10f, 10f },
            CellPumpRate = new float[2], CellFlowDirX = new sbyte[2], CellFlowDirZ = new sbyte[2],
            CellTopRadiativeConductivity = new float[2], CellBottomRadiativeConductivity = new float[2],
            CellTopCapacity = new float[2], CellBottomCapacity = new float[2],
            CellRadiativeConductivity = new float[2],
            CellFlags = new byte[2] { 0x08, 0x08 },
            CellTopPermeability = new float[2], CellTopConductivity = new float[2],
            CellBottomPermeability = new float[2], CellBottomConductivity = new float[2],
            CellFaces = new List<FaceLink>(),
            LinkOffsets = Array.Empty<int>(), LinkCounts = Array.Empty<int>(),
            LinkStartWorldIndices = Array.Empty<int>(), LinkDirections = Array.Empty<int3>()
        };

        var gasRegistry = new GasRegistry();
        var atomicRegistry = new AtomicRegistry();
        atomicRegistry.Initialize(atoms);
        var stoichiometry = new GasStoichiometry();
        stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
        gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

        var grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);

        // The air room: 2.5 m^3 of air. The water room: 2.2 m^3 of water under 0.3 m^3 of air, the
        // water holding the oxygen and nitrogen air would dissolve into it (Henry, 1 atm).
        for (int r = 0; r < 2; r++)
            for (int g = 0; g < grid.GasCount; g++)
                grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] = 0L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, AirRoom)] = 81_844_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, AirRoom)] = 21_756_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, WaterRoom)] = 9_821_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, WaterRoom)] = 2_611_000L;
        double waterMol = 2.2 / 1.807e-5;
        double waterKg = waterMol * 0.018015;
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(H2O, WaterRoom)] = (long)(waterMol * 1e6);
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(O2, WaterRoom)] = (long)(waterKg * 0.0013 * 0.21 * 1e6);
        grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(N2, WaterRoom)] = (long)(waterKg * 0.00065 * 0.79 * 1e6);
        grid.RecalculateRegionPressure(AirRoom);
        grid.RecalculateRegionPressure(WaterRoom);

        var manager = new AtmosphereManager(grid);
        manager.Initialize(atoms, gases);

        var def = new GasMetabolism
        {
            Id = 1, Name = "Breather", CentralElementSymbol = "Fe",
            MinPressureKpa = 50f, MaxPressureKpa = 200f, MinPressureFullDangerKpa = 20f, MaxPressureFullDangerKpa = 500f,
            Properties = new MetabolismProperties
            {
                VentilationRate = 3_200_000L, LungCapacityUMol = 2_400_000L,
                PlasmaCapacityUMol = 5_000_000L, PlasmaFiltrationRateUMol = 312_000L, PlasmaExchangeRate = 5_000_000L,
                BodyTemperature = 310.15f, ReactivityTolerance = 0.5f, AllostericSensitivity = 1.0f,
            },
            GasDangerThresholds = new List<GasDangerThresholdXML> { new() { Formula = "O2", MinFraction = 0.16f, MinFullDangerFraction = 0.06f } },
            Demands = new List<MetabolicDemand>
            {
                new() { Formula = "O2", Properties = new MetabolicDemandProperties { RequiredUMolPerSecond = 128_000L, PenaltyMultiplier = 1.0f, CriticalThresholdBP = 2000 } }
            },
            Reactions = new List<MetabolicReaction>
            {
                new() { InputFormula = "O2", OutputFormula = "CO2", Properties = new MetabolicReactionProperties { TargetMetabolicRatePerSecond = 128_000L, EfficiencyBP = 82000, BindingPriority = 1.0f } }
            },
            GlobinLevels = new List<StorageGlobinCriteria>
            {
                new() { Name = "Hemoglobin", MetalSymbol = "Fe", CapacityUMol = 32_000_000L, HillCoefficient = 2.8f, P50LungFraction = 0.035f, BaseAffinity = 1.0f, IsCompetitive = false }
            },
            GasReaction = new GasReaction { Reactions = new List<GasReactionThresholds>() }
        };
        return (manager, grid, def);
    }

    private sealed class StubMetabolizer : IMetabolizer
    {
        public int Position { get; }
        public int Region => Position;
        public bool IsActive => true;
        public int Id { get; set; }
        public int BatchIndex { get; set; }
        public IMetabolismBatch? BatchReference { get; set; }
        public float BreathStrength => 1.0f;
        public StubMetabolizer(int position) { Position = position; }
        public void OnStageTriggered(int subscriptionIndex) { }
        public void OnStageReset(int subscriptionIndex) { }
    }
}
