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

[TestFixture]
public sealed class MetabolismDangerAndProviderTests
{
    private const int GasN2 = 0;
    private const int GasO2 = 1;
    private const int GasCO2 = 2;
    private const int GasH2S = 3;
    private const int GasCH4 = 4;
    private const int GasH3N = 5;

    private static (AtmosphereManager manager, AtmosphereGrid grid, GasMetabolism humanDef) CreateKethaSim()
    {
        var atoms = new List<AtomDefinition>
        {
            new() { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f, Electronegativity_Pauling = 2.20f } },
            new() { Name = "Carbon", Symbol = "C", AtomicNumber = 6, Properties = new AtomicProperties { AtomicMass_u = 12.011f, Electronegativity_Pauling = 2.55f } },
            new() { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f, Electronegativity_Pauling = 3.04f } },
            new() { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f, Electronegativity_Pauling = 3.44f } },
            new() { Name = "Sulfur", Symbol = "S", AtomicNumber = 16, Properties = new AtomicProperties { AtomicMass_u = 32.06f, Electronegativity_Pauling = 2.58f } },
            new() { Name = "Iron", Symbol = "Fe", AtomicNumber = 26, Properties = new AtomicProperties { AtomicMass_u = 55.845f, Electronegativity_Pauling = 1.83f } },
        };

        var gases = new List<GasDefinition>
        {
            new() { Id = GasN2, Name = "Nitrogen", ChemicalFormula = "N2", Properties = new GasProperties { MolarMass = 28.013f, CollisionDiameterAngstroms = 3.798f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 29.12f, MolarHeatCapacityCv = 20.8f, PlasmaSolubility = 40f, ChemicalAffinity = 1f } },
            new() { Id = GasO2, Name = "Oxygen", ChemicalFormula = "O2", Properties = new GasProperties { MolarMass = 31.998f, CollisionDiameterAngstroms = 3.467f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 29.38f, MolarHeatCapacityCv = 21.1f, PlasmaSolubility = 4400f, ChemicalAffinity = 1f, OxidizingPotency = 1f } },
            new() { Id = GasCO2, Name = "Carbon Dioxide", ChemicalFormula = "CO2", Properties = new GasProperties { MolarMass = 44.01f, CollisionDiameterAngstroms = 3.941f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 37.11f, MolarHeatCapacityCv = 28.8f, PlasmaSolubility = 20000f, ChemicalAffinity = 1f } },
            new() { Id = GasH2S, Name = "Hydrogen Sulfide", ChemicalFormula = "H2S", Properties = new GasProperties { MolarMass = 34.08f, CollisionDiameterAngstroms = 3.623f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 34.23f, MolarHeatCapacityCv = 25.9f, PlasmaSolubility = 6800f, ChemicalAffinity = 1200f } },
            new() { Id = GasCH4, Name = "Methane", ChemicalFormula = "CH4", Properties = new GasProperties { MolarMass = 16.043f, CollisionDiameterAngstroms = 3.758f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 35.69f, MolarHeatCapacityCv = 27.4f, PlasmaSolubility = 160f, ChemicalAffinity = 1.2f } },
            new() { Id = GasH3N, Name = "Ammonia", ChemicalFormula = "H3N", Properties = new GasProperties { MolarMass = 17.031f, CollisionDiameterAngstroms = 2.900f, DiffusionConstant = 1.0f, MolarHeatCapacityCp = 35.06f, MolarHeatCapacityCv = 26.7f, PlasmaSolubility = 8500f, ChemicalAffinity = 80f } },
        };

        // 3 cells: cell 0 = sealed Ketha room (region 0), cell 1 = sealed breathable room (region 1),
        // cell 2 = outdoor sentinel cell.
        var config = new SimulationConfig
        {
            MapWidth = 3,
            MapHeight = 1,
            Gases = gases.ToArray(),
            Ambient = new ExternalEnvironment
            {
                Name = "Ketha Surface",
                TemperatureK = 285.15f,
                TotalPressureKpa = 140f,
                GasProportions = new List<ExternalEnvironment.GasProportion>
                {
                    new("N2") { Proportion = 0.54f },
                    new("CO2") { Proportion = 0.20f },
                    new("H2S") { Proportion = 0.12f },
                    new("CH4") { Proportion = 0.10f },
                    new("H3N") { Proportion = 0.04f },
                }
            },
            CellData = new List<CellInitializationData>
            {
                new() { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = 0, CellProperties = StructuralProperties.Empty },
                new() { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = 1, CellProperties = StructuralProperties.Empty },
            },
            RegionData = new List<RegionInitializationData>
            {
                new() { SimIndex = 0, RoomID = 1, TemperatureK = 285.15f, RegionCells = new List<int> { 0 } },
                new() { SimIndex = 1, RoomID = 2, TemperatureK = 294.15f, RegionCells = new List<int> { 1 } },
            },
            RegionFaces = new List<RegionFaceLink>(),
            RegionFaceCellPairOffsets = new List<int>(),
            RegionFaceCellPairCounts = new List<int>(),
            RegionFaceCellSimA = new List<int>(),
            RegionFaceCellSimB = new List<int>(),
            CellThermalConductivity = new float[3],
            CellThermalCapacity = new float[3] { 1000f, 1000f, 1000f },
            CellStructuralConductance = new float[3],
            CellGasPermeability = new float[3],
            CellFlowArea = new float[3],
            CellMaxPressureDeltaKpa = new float[3] { 1000f, 1000f, 1000f },
            CellMinColDia = new float[3],
            CellMaxColDia = new float[3] { 10f, 10f, 10f },
            CellPumpRate = new float[3],
            CellFlowDirX = new sbyte[3],
            CellFlowDirZ = new sbyte[3],
            CellTopRadiativeConductivity = new float[3],
            CellBottomRadiativeConductivity = new float[3],
            CellTopCapacity = new float[3],
            CellBottomCapacity = new float[3],
            CellRadiativeConductivity = new float[3],
            CellFlags = new byte[3] { 0x08, 0x08, 0x00 },
            CellTopPermeability = new float[3],
            CellTopConductivity = new float[3],
            CellBottomPermeability = new float[3],
            CellBottomConductivity = new float[3],
            CellFaces = new List<FaceLink>(),
            LinkOffsets = Array.Empty<int>(),
            LinkCounts = Array.Empty<int>(),
            LinkStartWorldIndices = Array.Empty<int>(),
            LinkDirections = Array.Empty<int3>()
        };

        var gasRegistry = new GasRegistry();
        var atomicRegistry = new AtomicRegistry();
        atomicRegistry.Initialize(atoms);
        var stoichiometry = new GasStoichiometry();
        stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
        gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

        var grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);

        // Fill region 1 with Earth-like breathable air (79% N2, 21% O2 at ~101.3 kPa).
        // Cell volume = 2.5 m3 -> ~103.6 mol = 103,600,000 uMol.
        for (int g = 0; g < grid.GasCount; g++)
            grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, 1)] = 0L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(GasN2, 1)] = 81_844_000L;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(GasO2, 1)] = 21_756_000L;
        grid.RegionGasComposition.TotalUMoles[1] = 103_600_000L;
        grid.RegionGasComposition.PressureKpa[1] = 101.325f;

        var manager = new AtmosphereManager(grid);
        manager.Initialize(atoms, gases);

        var humanDef = new GasMetabolism
        {
            Id = 1,
            Name = "Human",
            CentralElementSymbol = "Fe",
            MinPressureKpa = 50f,
            MaxPressureKpa = 200f,
            MinPressureFullDangerKpa = 20f,
            MaxPressureFullDangerKpa = 500f,
            Properties = new MetabolismProperties
            {
                VentilationRate = 3_200_000L,
                LungCapacityUMol = 2_400_000L,
                PlasmaCapacityUMol = 5_000_000L,
                PlasmaFiltrationRateUMol = 312_000L,
                PlasmaExchangeRate = 5_000_000L,
                BodyTemperature = 310.15f,
                ReactivityTolerance = 0.5f,
                AllostericSensitivity = 1.0f,
            },
            GasDangerThresholds = new List<GasDangerThresholdXML>
            {
                new() { Formula = "O2", MinFraction = 0.16f, MinFullDangerFraction = 0.06f },
            },
            Demands = new List<MetabolicDemand>
            {
                new()
                {
                    Formula = "O2",
                    Properties = new MetabolicDemandProperties { RequiredUMolPerSecond = 128_000L, PenaltyMultiplier = 1.0f, CriticalThresholdBP = 2000 }
                }
            },
            Reactions = new List<MetabolicReaction>
            {
                new()
                {
                    InputFormula = "O2",
                    OutputFormula = "CO2",
                    Properties = new MetabolicReactionProperties { TargetMetabolicRatePerSecond = 128_000L, EfficiencyBP = 82000, BindingPriority = 1.0f }
                }
            },
            GlobinLevels = new List<StorageGlobinCriteria>
            {
                new()
                {
                    Name = "Hemoglobin",
                    MetalSymbol = "Fe",
                    CapacityUMol = 32_000_000L,
                    HillCoefficient = 2.8f,
                    P50LungFraction = 0.035f,
                    BaseAffinity = 1.0f,
                    IsCompetitive = false,
                }
            },
            GasReaction = new GasReaction
            {
                Reactions = new List<GasReactionThresholds>
                {
                    new()
                    {
                        Formula = "H3N",
                        TracksLungLevel = true,
                        Stages = new List<GasThresholdStage> { new() { MinPercentage = 0.005f, HediffName = "AmmoniaExposure" } }
                    },
                    new()
                    {
                        Formula = "H2S",
                        TracksLungLevel = false,
                        Stages = new List<GasThresholdStage> { new() { MinPercentage = 0.0005f, HediffName = "CellularAsphyxiation" } }
                    }
                }
            }
        };

        return (manager, grid, humanDef);
    }

    [Test]
    public void DangerBuffersDirty_ForcesImmediateBiologicalDangerAfterNewBatchAndRebuild()
    {
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            var metabolizer = new StubMetabolizer(position: 2, region: grid.SentinelRegionIndex);
            manager.Metabolism.AddMetabolizer(metabolizer, humanDef);
            var batch = (MetabolismBatch)metabolizer.BatchReference!;

            // First tick after adding a new batch must compute biological danger immediately (not wait 4 ticks).
            manager.Tick(1f / 15f, 4);
            float sentinelDangerAfterFirstTick = batch.GetDangerLevel(grid.SentinelRegionIndex);
            Assert.That(sentinelDangerAfterFirstTick, Is.GreaterThanOrEqualTo(0.99f),
                "Biological danger for Ketha ambient must be computed on the very first tick after batch creation.");

            // Simulate a topology rebuild clearing DangerLevels mid-cycle.
            manager.Metabolism.InitializeDangerBuffers(grid.RegionStride, grid.Stride);
            Assert.That(batch.GetDangerLevel(grid.SentinelRegionIndex), Is.EqualTo(0f),
                "Sanity check: InitializeDangerBuffers zeroes DangerLevels.");

            // The very next tick must repopulate DangerLevels immediately because DangerBuffersDirty was set.
            manager.Tick(1f / 15f, 4);
            float sentinelDangerAfterRebuild = batch.GetDangerLevel(grid.SentinelRegionIndex);
            Assert.That(sentinelDangerAfterRebuild, Is.GreaterThanOrEqualTo(0.99f),
                "Biological danger must be recomputed on the first tick after InitializeDangerBuffers.");
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    [Test]
    public void ComputeRegionDangerDirect_DetectsKethaAmbientAndInactiveEnclosedRoom()
    {
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            var metabolizer = new StubMetabolizer(position: 2, region: grid.SentinelRegionIndex);
            manager.Metabolism.AddMetabolizer(metabolizer, humanDef);
            var batch = (MetabolismBatch)metabolizer.BatchReference!;

            // Before any Tick() has run, DangerLevels is 0, but ComputeRegionDangerDirect must still
            // detect Ketha's toxic/anoxic 140 kPa atmosphere immediately.
            float sentinelDanger = batch.ComputeRegionDangerDirect(grid, grid.SentinelRegionIndex);
            Assert.That(sentinelDanger, Is.GreaterThanOrEqualTo(0.99f),
                "Ketha sentinel (140 kPa, 0% O2, 12% H2S, 4% H3N) must report full danger directly.");

            // Mark enclosed Ketha room (region 0) inactive (equilibrated) — direct evaluation must still report full danger.
            grid.RegionStates.IsActive[0] = false;
            float inactiveKethaRoomDanger = batch.ComputeRegionDangerDirect(grid, 0);
            Assert.That(inactiveKethaRoomDanger, Is.GreaterThanOrEqualTo(0.99f),
                "Inactive enclosed room filled with Ketha air must report full danger directly.");

            // Breathable Earth-like room (region 1) must report 0 danger.
            float breathableRoomDanger = batch.ComputeRegionDangerDirect(grid, 1);
            Assert.That(breathableRoomDanger, Is.EqualTo(0f),
                "Breathable 101.3 kPa N2/O2 room must report 0 danger.");

            // Freed/tombstoned slot with 0 volume must report 0 danger.
            int unusedDynSlot = grid.DynamicRegionPoolStart;
            grid.RegionPhysicsBuffer.RegionVolumes[unusedDynSlot] = 0f;
            float freedSlotDanger = batch.ComputeRegionDangerDirect(grid, unusedDynSlot);
            Assert.That(freedSlotDanger, Is.EqualTo(0f),
                "Zero-volume/freed region slot must report 0 danger.");
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    [Test]
    public void DangerBreakdown_MaxFactorMatchesJobDanger_AndNamesTheCause()
    {
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            var metabolizer = new StubMetabolizer(position: 2, region: grid.SentinelRegionIndex);
            manager.Metabolism.AddMetabolizer(metabolizer, humanDef);
            var batch = (MetabolismBatch)metabolizer.BatchReference!;
            manager.Tick(1f / 15f, 4);

            var factors = new List<DangerFactor>();
            foreach (int reg in new[] { 0, 1, grid.SentinelRegionIndex })
            {
                MetabolismDangerBreakdown.Collect(manager, batch.DangerBufferIndex, reg, factors);
                float maxFactor = 0f;
                foreach (var f in factors) maxFactor = Math.Max(maxFactor, f.Danger);
                Assert.That(maxFactor, Is.EqualTo(batch.GetDangerLevel(reg)).Within(1e-5f),
                    $"Region {reg}: the breakdown's worst factor must equal the job's danger.");
            }

            // The Ketha room has no oxygen: the breakdown must name the O2 deficit and its limit.
            MetabolismDangerBreakdown.Collect(manager, batch.DangerBufferIndex, 0, factors);
            var o2 = factors.Find(f => f.GasId == GasO2);
            Assert.That(o2.Kind, Is.EqualTo(DangerFactorKind.GasDeficit));
            Assert.That(o2.Limit, Is.EqualTo(0.16f).Within(1e-6f));
            Assert.That(o2.Danger, Is.EqualTo(1f).Within(1e-6f));

            MetabolismDangerBreakdown.Collect(manager, batch.DangerBufferIndex, 1, factors);
            Assert.That(factors, Is.Empty, "Breathable room has nothing to report.");
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    [Test]
    public void ExternalGasProvider_ProtectsMetabolizerFromKethaAtmosphere()
    {
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            var metabolizer = new StubMetabolizer(position: 2, region: grid.SentinelRegionIndex);
            manager.Metabolism.AddMetabolizer(metabolizer, humanDef);
            var batch = (MetabolismBatch)metabolizer.BatchReference!;

            // Subscribe to H3N lung (>= 0.005) and H2S plasma (>= 0.0005), matching RaceGasReactions.xml.
            batch.SetSubscriptions(
                gasIds: new[] { GasH3N, GasH2S },
                thresholds: new[] { 0.005f, 0.0005f },
                hystereses: new[] { 0.002f, 0.0002f },
                isExcess: new[] { true, true },
                isPlasma: new[] { false, true });

            // Initialize hemoglobin with O2 and attach a filled O2 canister BEFORE the first Tick().
            batch.GlobinLevels[batch.GetGlobinIndex(metabolizer.BatchIndex, 0)] = new GlobinState
            {
                OccupantGasId = GasO2,
                OccupiedUMol = batch.GlobinCapacities[0]
            };
            var canister = new StubO2Canister(grid.GasCount, GasO2, 610_000_000L);
            batch.RegisterProvider(metabolizer.BatchIndex, canister);

            for (int t = 0; t < 100; t++)
                manager.Tick(1f / 15f, 4);

            long lungH3N = batch.LungStorage[batch.GetGasIndex(metabolizer.BatchIndex, GasH3N)];
            long lungH2S = batch.LungStorage[batch.GetGasIndex(metabolizer.BatchIndex, GasH2S)];
            long plasmaH2S = batch.PlasmaStorage[batch.GetGasIndex(metabolizer.BatchIndex, GasH2S)];

            Assert.Multiple(() =>
            {
                Assert.That(lungH3N, Is.EqualTo(0L), "Active O2 canister must prevent any H3N from entering lungs.");
                Assert.That(lungH2S, Is.EqualTo(0L), "Active O2 canister must prevent any H2S from entering lungs.");
                Assert.That(plasmaH2S, Is.EqualTo(0L), "Active O2 canister must prevent any H2S from entering blood plasma.");
                Assert.That(metabolizer.TriggeredStages, Is.Empty, "No toxic gas threshold stages should trigger while breathing from an active O2 canister.");
                Assert.That(canister.RemainingO2, Is.LessThan(610_000_000L), "O2 canister must actually be consumed while active.");
            });
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    [Test]
    public void StageRows_SurviveReRegistrationAndFollowSwapRemove()
    {
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            int[] ids = { GasH3N, GasH2S };
            float[] th = { 0.005f, 0.0005f };
            float[] hy = { 0.002f, 0.0002f };
            bool[] ex = { true, true };
            bool[] pl = { false, true };

            var a = new StubMetabolizer(position: 0, region: 0);
            var b = new StubMetabolizer(position: 0, region: 0);
            var c = new StubMetabolizer(position: 0, region: 0);
            manager.Metabolism.AddMetabolizer(a, humanDef);
            var batch = (MetabolismBatch)a.BatchReference!;
            batch.SetSubscriptions(ids, th, hy, ex, pl);
            manager.Metabolism.AddMetabolizer(b, humanDef);
            batch.SetSubscriptions(ids, th, hy, ex, pl);
            manager.Metabolism.AddMetabolizer(c, humanDef);
            batch.SetSubscriptions(ids, th, hy, ex, pl);

            // B and C have an active stage on subscription 1 (H2S).
            batch.StageActive[b.BatchIndex * 2 + 1] = true;
            batch.StageActive[c.BatchIndex * 2 + 1] = true;

            // Another registration re-sends identical subscriptions: existing rows must survive.
            var d = new StubMetabolizer(position: 0, region: 0);
            manager.Metabolism.AddMetabolizer(d, humanDef);
            batch.SetSubscriptions(ids, th, hy, ex, pl);
            Assert.That(batch.StageActive[b.BatchIndex * 2 + 1], Is.True, "Re-registration must not clear B's active stage.");
            Assert.That(batch.StageActive[d.BatchIndex * 2 + 1], Is.False, "Newly added entity starts with no active stage.");

            // Removing A swaps the last entity (D) into slot 0; then remove D so C moves.
            manager.Metabolism.RemoveMetabolizer(a, humanDef);
            manager.Metabolism.RemoveMetabolizer(d, humanDef);
            Assert.Multiple(() =>
            {
                Assert.That(batch.StageActive[b.BatchIndex * 2 + 1], Is.True, "B's stage row must follow B.");
                Assert.That(batch.StageActive[c.BatchIndex * 2 + 1], Is.True, "C's stage row must follow C after swap-remove.");
                Assert.That(batch.Count, Is.EqualTo(2));
            });
            for (int i = batch.Count * 2; i < batch.Capacity * 2; i++)
                Assert.That(batch.StageActive[i], Is.False, $"Vacated stage slot {i} must be cleared.");
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    [Test]
    public void CellDanger_ClearsCellsWhoseRegionGoesInactive()
    {
        // The step clears only the part of the cell danger buffer it wrote last time. A cell whose
        // region drops out of the active set must still read zero, as it did when every step
        // cleared the whole buffer.
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            var metabolizer = new StubMetabolizer(position: 2, region: grid.SentinelRegionIndex);
            manager.Metabolism.AddMetabolizer(metabolizer, humanDef);
            var met = manager.Metabolism;

            manager.Tick(1f / 15f, 4);
            int stride = met.CurrentCellStride;
            Assert.That(met.CellDangerLevels[0 * stride + 0], Is.GreaterThan(0.5f),
                "Sanity check: the Ketha room's cell reports danger while its region is active.");

            // A region with no volume is inactive, so its cell leaves the active cell list.
            grid.RegionPhysicsBuffer.RegionVolumes[0] = 0f;
            manager.Tick(1f / 15f, 4);

            for (int i = 0; i < met.CellDangerLevels.Length; i++)
            {
                if (i == 1 || i == grid.SentinelCellIndex) continue; // active room cell and the sentinel slot
                Assert.That(met.CellDangerLevels[i], Is.EqualTo(0f), $"Cell danger slot {i} must be cleared.");
            }
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    [Test]
    public void CellDanger_MatchesRegionDanger_InEveryCell_AsRegionsComeAndGo()
    {
        var (manager, grid, humanDef) = CreateKethaSim();
        try
        {
            manager.Metabolism.AddMetabolizer(new StubMetabolizer(position: 2, region: grid.SentinelRegionIndex), humanDef);
            var met = manager.Metabolism;
            float volume = grid.RegionPhysicsBuffer.RegionVolumes[0];
            bool sawDanger = false;

            for (int step = 0; step < 24; step++)
            {
                // Region 0 drops out of the active set and comes back; on step 16 both do.
                grid.RegionPhysicsBuffer.RegionVolumes[0] = step % 6 < 3 && step != 16 ? volume : 0f;
                grid.RegionPhysicsBuffer.RegionVolumes[1] = step != 16 ? volume : 0f;
                manager.Tick(1f / 15f, 4);

                int stride = grid.Stride, regions = grid.RegionStride, outdoors = grid.SentinelRegionIndex;
                int RegionOf(int sim)
                {
                    int world = grid.GridLookups.SimToWorldIndex[sim];
                    int r = world >= 0 ? grid.GridLookups.WorldToRegionIndex[world] : -1;
                    return r >= 0 && r != outdoors && grid.RegionStates.IsActive[r] ? r : -1;
                }
                bool anyActive = false;
                for (int sim = 0; sim < stride; sim++) anyActive |= RegionOf(sim) >= 0;

                for (int sim = 0; sim < stride; sim++)
                {
                    int r = RegionOf(sim);
                    if (r < 0 && sim == grid.SentinelCellIndex && anyActive) r = outdoors;
                    float danger = r >= 0 ? met.DangerLevels[r] : 0f;
                    Assert.That(met.CellDangerLevels[sim], Is.EqualTo(danger), $"step {step} cell {sim} danger");
                    sawDanger |= danger > 0f;
                    for (int h = 0; h < MetabolismState.PhysicalHazardCount; h++)
                        Assert.That(met.CellPhysicalHazardLevels[h * stride + sim],
                            Is.EqualTo(r >= 0 ? met.PhysicalHazardLevels[h * regions + r] : 0f), $"step {step} cell {sim} hazard {h}");
                }
                for (int i = stride; i < met.CellDangerLevels.Length; i++)
                    Assert.That(met.CellDangerLevels[i], Is.EqualTo(0f), $"step {step} unused slot {i}");
            }
            Assert.That(sawDanger, "Control: some cell reported danger");
        }
        finally
        {
            grid.AmbientEnvironment.Dispose();
            grid.Dispose();
            manager.ExchangerBuffer.Dispose();
            manager.Metabolism.Dispose();
            manager.Dispose();
        }
    }

    private sealed class StubMetabolizer : IMetabolizer
    {
        public int Position { get; }
        public int Region { get; }
        public bool IsActive => true;
        public int Id { get; set; }
        public int BatchIndex { get; set; }
        public IMetabolismBatch? BatchReference { get; set; }
        public float BreathStrength => 1.0f;
        public List<int> TriggeredStages { get; } = new();

        public StubMetabolizer(int position, int region)
        {
            Position = position;
            Region = region;
        }

        public void OnStageTriggered(int subscriptionIndex) => TriggeredStages.Add(subscriptionIndex);
        public void OnStageReset(int subscriptionIndex) { }
    }

    private sealed class StubO2Canister : SolarWeb.Pneuma.Metabolism.IGasProvider
    {
        private readonly long[] gases;
        private readonly int o2Id;

        public string ProviderLabel => "Test O2 Canister";
        public int Priority => 10;
        public bool IsValid => true;
        public long RemainingO2 => gases[o2Id];

        public StubO2Canister(int gasCount, int o2Id, long initialO2UMol)
        {
            gases = new long[gasCount];
            this.o2Id = o2Id;
            gases[o2Id] = initialO2UMol;
        }

        public long GetAvailableUMoles(int gasId) => (gasId >= 0 && gasId < gases.Length) ? gases[gasId] : 0L;

        public bool GetAllAvailableUMoles(long[] buffer, int gasCount)
        {
            long total = 0;
            for (int g = 0; g < gasCount; g++)
            {
                long v = g < gases.Length ? gases[g] : 0L;
                buffer[g] = v;
                total += v;
            }
            return total > 0;
        }

        public float ExtractGas(int gasId, float amountRequested)
        {
            if (gasId < 0 || gasId >= gases.Length || amountRequested <= 0) return 0f;
            long req = (long)Math.Ceiling(amountRequested);
            long taken = Math.Min(gases[gasId], req);
            gases[gasId] -= taken;
            return taken;
        }

        public void InjectGas(int gasId, float amountToInject)
        {
            if (gasId < 0 || gasId >= gases.Length || amountToInject <= 0) return;
            gases[gasId] += (long)Math.Floor(amountToInject);
        }
    }
}
