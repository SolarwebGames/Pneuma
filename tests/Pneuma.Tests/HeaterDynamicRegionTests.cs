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
  [TestFixture]
  public class HeaterDynamicRegionTests
  {
    private const float GameTickSeconds = 4f / 60f;
    private const float StartTempK = 285.15f;
    private const float StartPressureKpa = 101.325f;

    [Test]
    public void SealedRoom_WithHeaterAndDynamicBloom_ConservesMolesVolumeAndPressure()
    {
      using var manager = CreateSingleRoomSim(width: 5, height: 5, lowVolCellIdx: 13, out var grid);

      manager.HeatInjector = (_, regIdx, energyGameTicks, _) =>
      {
        float joules = energyGameTicks * 3000f;
        float t = grid.RegionPhysicsBuffer.TemperatureK[regIdx];
        ThermalMath.ApplyHeat(ref t,
          (float)grid.RegionGasComposition.TotalUMoles[regIdx],
          grid.RegionPhysicsBuffer.RegionVolumes[regIdx],
          grid.RegionPhysicsBuffer.MixtureMolarCp[regIdx],
          joules);
        grid.RegionPhysicsBuffer.TemperatureK[regIdx] = t;
      };

      long initialMoles = SumLiveMoles(grid);
      float initialVolume = SumLiveVolume(grid);

      // Center cell (2,2) = index 12, adjacent to low-volume cell (3,2) = index 13.
      int heaterCell = 12;
      for (int i = 0; i < 300; i++)
      {
        if (i % 60 == 0)
        {
          manager.EnqueueSplit(heaterCell);
          manager.SetHeatSource(
            heaterCell, heaterCell,
            energyPerGameTick: 21f / 60f,
            targetTempK: 310.15f,
            runWhileBelowTarget: true,
            source: "Building_Heater",
            ttlSimTicks: 80,
            injectCutoffTempK: 393.15f,
            advectionRate: 21f * 2_600_000f);
        }

        manager.Tick(GameTickSeconds, elapsedTicks: 4);
        AssertNoDanglingDynamicFaces(grid);
      }

      Assert.AreEqual(initialMoles, SumLiveMoles(grid), "Moles must be conserved during heating & bloom.");
      Assert.AreEqual(initialVolume, SumLiveVolume(grid), 1e-3f, "Volume must be conserved during heating & bloom.");

      // Turn off the heater and let dynamic regions cool and re-absorb.
      manager.ClearHeatSource(heaterCell);
      for (int i = 0; i < 400; i++)
      {
        manager.Tick(GameTickSeconds, elapsedTicks: 4);
        AssertNoDanglingDynamicFaces(grid);
      }

      Assert.AreEqual(initialMoles, SumLiveMoles(grid), "Moles must be conserved after cooling & absorption.");
      Assert.AreEqual(initialVolume, SumLiveVolume(grid), 1e-3f, "Volume must be conserved after cooling & absorption.");
    }

    /// <summary>
    /// A split cell takes its share of the room's liquid, and absorbing it hands that liquid back:
    /// region-graph changes used to move only gas, so a flood lost its water at every absorbed cell.
    /// </summary>
    [Test]
    public void SplitAndAbsorb_ConserveLiquid()
    {
      using var manager = CreateSingleRoomSim(width: 4, height: 4, lowVolCellIdx: -1, out var grid);
      const long poured = 400_000_000L; // 400 mol, liquid row of gas 0
      grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(0, 0)] = poured;

      // This fixture leaves per-cell volumes unset; a split takes the cell's share by volume.
      grid.WorldPhysicsBuffer.CellVolumes[5] = 2.5f;
      grid.WorldPhysicsBuffer.CellVolumes[6] = 2.5f;
      manager.EnqueueSplit(5);
      manager.EnqueueSplit(6);
      manager.RegionGraphMutator.ProcessQueue();

      int dyn = grid.GridLookups.WorldToRegionIndex[5];
      Assert.GreaterOrEqual(dyn, grid.DynamicRegionPoolStart, "Precondition: the cell split off");
      Assert.Greater(grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(0, dyn)], 0L,
          "The split cell carries its share of the liquid");
      Assert.AreEqual(poured, SumLiveLiquid(grid), "Splitting moves liquid, never makes or loses it");

      manager.AbsorbAllDynamicRegions();
      Assert.AreEqual(poured, grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(0, 0)],
          "Absorbing hands every micromole back to the room");
      for (int r = grid.DynamicRegionPoolStart; r < grid.SentinelRegionIndex; r++)
        Assert.AreEqual(0L, grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(0, r)], $"Freed slot {r} must be dry");
    }

    /// <summary>
    /// Gas crossing dynamic faces moves energy but never makes it. A sealed room with three split
    /// cells, one hot and one over-pressured, sloshes gas and heat between them and the room; the
    /// room's total internal energy must not change. Dynamic faces used to apply each face's heat
    /// on its own capacity (the snapshot plus that face's flow), none of them the gas the cell ends
    /// the tick with, and never re-priced the heat convection had already put in.
    /// </summary>
    [Test]
    public void DynamicFaces_ConserveEnergy()
    {
      using var manager = CreateSingleRoomSim(width: 5, height: 5, lowVolCellIdx: -1, out var grid);
      // This fixture leaves per-cell volumes unset; every cell that splits needs its own.
      for (int c = 0; c < 25; c++) grid.WorldPhysicsBuffer.CellVolumes[c] = 2.5f;
      foreach (int c in new[] { 6, 7, 8 })
        manager.EnqueueSplit(c);
      manager.RegionGraphMutator.ProcessQueue();

      int hot = grid.GridLookups.WorldToRegionIndex[6];
      int dense = grid.GridLookups.WorldToRegionIndex[8];
      Assert.GreaterOrEqual(hot, grid.DynamicRegionPoolStart, "Precondition: the cells split off");
      Assert.GreaterOrEqual(dense, grid.DynamicRegionPoolStart, "Precondition: the cells split off");

      grid.RegionPhysicsBuffer.TemperatureK[hot] += 60f;
      for (int g = 0; g < grid.GasCount; g++)
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, dense)] *= 3;
      for (int r = 0; r < grid.LiveRegionEnd; r++) grid.RecalculateRegionPressure(r);

      double before = LiveEnergy(grid);
      for (int i = 0; i < 120; i++)
        manager.Tick(GameTickSeconds, elapsedTicks: 4);
      double drift = LiveEnergy(grid) - before;

      Assert.Less(System.Math.Abs(drift), 200.0,
          $"A sealed room's energy must not change as gas crosses its dynamic faces; it drifted {drift:F0} J " +
          $"(the hot cell's excess alone is ~{60.0 * 2.5 / 0.0224 * 20.9 / 1000:F0} kJ).");
    }


    /// <summary>Internal energy of every live region: gas (per-species Cv), the vacuum floor, shell and internal mass.</summary>
    /// <summary>
    /// A heater filling its own tile leaves ~0.4 mol of air in a 0.01 m³ cell, so each pulse of rated
    /// power lifts that air tens of thousands of kelvin, where the capacity factor is ~100. Heat put in
    /// at the cold air's capacity and drained into the heater's body at the hot air's capacity used to
    /// hand the body ~140x what the air was given: a 21 °C thermostat ran a room past 800 °C. Along the
    /// integrated capacity curve the room holds exactly what the heater delivered.
    /// </summary>
    [Test]
    public void HeaterInNearlyFullCell_DeliversOnlyItsRatedEnergy()
    {
      const int heaterCell = 12;
      using var manager = CreateSingleRoomSim(width: 5, height: 5, lowVolCellIdx: heaterCell, out var grid,
          lowVolCellCapacityJK: 450_000f, lowVolCellConductanceWK: 500f);
      for (int c = 0; c < 25; c++) grid.WorldPhysicsBuffer.CellVolumes[c] = c == heaterCell ? 0.01f : 2.5f;

      double injected = 0;
      manager.HeatSourceInjector = (_, regIdx, joules, _) =>
      {
        var p = grid.RegionPhysicsBuffer;
        float baseCap = ThermalMath.GetRegionBaseThermalCapacity(grid.RegionGasComposition.TotalUMoles[regIdx],
            p.RegionVolumes[regIdx], p.MixtureMolarCp[regIdx], p.CondensedHeatCapacity[regIdx]);
        float before = p.TemperatureK[regIdx];
        p.TemperatureK[regIdx] = ThermalMath.AddEnergy(before, baseCap, joules);
        injected += ThermalMath.EnergyBetween(baseCap, before, p.TemperatureK[regIdx]);
      };

      // One tick first, as in a running game, so every region has its derived physics (mixture Cp).
      manager.Tick(GameTickSeconds, elapsedTicks: 4);
      manager.EnqueueSplit(heaterCell);
      manager.RegionGraphMutator.ProcessQueue();
      Assert.GreaterOrEqual(grid.GridLookups.WorldToRegionIndex[heaterCell], grid.DynamicRegionPoolStart,
          "Precondition: the heater's cell split off");

      double before = LiveEnergyIntegrated(grid);
      for (int i = 0; i < 60; i++)
      {
        // ~272 kJ a game tick, the Kalyphos heater's rated output, as one pulse per sim tick.
        manager.SetHeatSource(heaterCell, heaterCell, energyPerGameTick: 272_000f, targetTempK: 10_000f,
            runWhileBelowTarget: true, source: "Building_Heater", ttlSimTicks: 80);
        manager.Tick(GameTickSeconds, elapsedTicks: 4);
      }
      double gained = LiveEnergyIntegrated(grid) - before;
      TestContext.Progress.WriteLine($"Heater delivered {injected / 1e6:F2} MJ; the room gained {gained / 1e6:F2} MJ");

      Assert.Greater(injected, 1e6, "Precondition: the heater ran");
      Assert.LessOrEqual(gained, injected * 1.01,
          $"The room must not gain more than the heater put in (gained {gained / 1e6:F2} MJ of {injected / 1e6:F2} MJ)");
      Assert.GreaterOrEqual(gained, injected * 0.95,
          $"Nor may the heat vanish (gained {gained / 1e6:F2} MJ of {injected / 1e6:F2} MJ)");
    }

    /// <summary>
    /// A cell flashed to ~15 000 K both convects into the room and vents half its gas in the same
    /// tick. Convection runs first and cools all of it; the vented gas must then leave at that cooled
    /// temperature. Priced at the pre-tick snapshot it carried its heat out a second time, and the
    /// room gained ~1.5x the energy the cell held.
    /// </summary>
    [Test]
    public void FlashedCell_ThatConvectsAndVents_ConservesEnergy()
    {
      const int hotCell = 12;
      using var manager = CreateSingleRoomSim(width: 5, height: 5, lowVolCellIdx: hotCell, out var grid);
      for (int c = 0; c < 25; c++) grid.WorldPhysicsBuffer.CellVolumes[c] = c == hotCell ? 0.01f : 2.5f;
      manager.Tick(GameTickSeconds, elapsedTicks: 4); // derived physics (mixture Cp) everywhere
      manager.EnqueueSplit(hotCell);
      manager.RegionGraphMutator.ProcessQueue();
      int h = grid.GridLookups.WorldToRegionIndex[hotCell];
      Assert.GreaterOrEqual(h, grid.DynamicRegionPoolStart, "Precondition: the cell split off");

      var p = grid.RegionPhysicsBuffer;
      float baseCap = ThermalMath.GetRegionBaseThermalCapacity(grid.RegionGasComposition.TotalUMoles[h],
          p.RegionVolumes[h], p.MixtureMolarCp[h], p.CondensedHeatCapacity[h]);
      p.TemperatureK[h] = ThermalMath.AddEnergy(p.TemperatureK[h], baseCap, 1.088e6f);
      grid.RecalculateRegionPressure(h);
      Assert.Greater(p.TemperatureK[h], 10_000f, "Precondition: the cell flashed");

      double before = LiveEnergyIntegrated(grid);
      for (int i = 0; i < 3; i++)
        manager.Tick(GameTickSeconds, elapsedTicks: 4);
      double drift = LiveEnergyIntegrated(grid) - before;

      Assert.Less(System.Math.Abs(drift), 0.02 * 1.088e6,
          $"Energy drifted {drift / 1e3:F1} kJ against the 1088 kJ the cell was given");
    }

    /// <summary><see cref="LiveEnergy"/> along the integrated capacity curve (AtmosphereCalc.SpecificEnergyK).</summary>
    private static double LiveEnergyIntegrated(AtmosphereGrid grid)
    {
      double[] cv = { 20.8, 21.1 };
      var p = grid.RegionPhysicsBuffer;
      double e = 0;
      for (int r = 0; r < grid.LiveRegionEnd; r++)
      {
        if (r >= grid.DynamicRegionPoolStart && grid.DynamicRegions.Parent[r - grid.DynamicRegionPoolStart] < 0)
          continue;
        double cap = p.RegionVolumes[r] / 2.5 * ThermalMath.VacuumCapacityPerCellJK;
        for (int g = 0; g < grid.GasCount; g++)
          cap += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] * 1e-6 * cv[g];
        e += cap * AtmosphereCalc.SpecificEnergyK(p.TemperatureK[r]);
        e += p.EnclosingThermalCapacity[r] * AtmosphereCalc.SpecificEnergyK(p.EnclosingTemperatureK[r]);
        e += p.InternalMassThermalCapacity[r] * AtmosphereCalc.SpecificEnergyK(p.InternalMassTemperatureK[r]);
      }
      return e;
    }

    private static double LiveEnergy(AtmosphereGrid grid)
    {
      double[] cv = { 20.8, 21.1 };
      var p = grid.RegionPhysicsBuffer;
      double e = 0;
      for (int r = 0; r < grid.LiveRegionEnd; r++)
      {
        if (r >= grid.DynamicRegionPoolStart && grid.DynamicRegions.Parent[r - grid.DynamicRegionPoolStart] < 0)
          continue;
        double cap = p.RegionVolumes[r] / 2.5 * ThermalMath.VacuumCapacityPerCellJK;
        for (int g = 0; g < grid.GasCount; g++)
          cap += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)] * 1e-6 * cv[g];
        e += cap * p.TemperatureK[r];
        e += p.EnclosingThermalCapacity[r] * p.EnclosingTemperatureK[r];
        e += p.InternalMassThermalCapacity[r] * p.InternalMassTemperatureK[r];
      }
      return e;
    }

    private static long SumLiveLiquid(AtmosphereGrid grid)
    {
      long sum = 0;
      for (int r = 0; r < grid.LiveRegionEnd; r++)
        sum += grid.LiquidComposition.uMoles[grid.GetRegionUMoleIndex(0, r)];
      return sum;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AbsorbRegion_RestoresSiblingFaceToParent(bool splitAFirst)
    {
      using var manager = CreateSingleRoomSim(width: 4, height: 4, lowVolCellIdx: -1, out var grid);

      int cellA = 5; // (1,1)
      int cellB = 6; // (2,1) — adjacent to cellA

      if (splitAFirst)
      {
        manager.EnqueueSplit(cellA);
        manager.RegionGraphMutator.ProcessQueue();
        manager.EnqueueSplit(cellB);
        manager.RegionGraphMutator.ProcessQueue();
      }
      else
      {
        manager.EnqueueSplit(cellB);
        manager.RegionGraphMutator.ProcessQueue();
        manager.EnqueueSplit(cellA);
        manager.RegionGraphMutator.ProcessQueue();
      }

      int regA = grid.GridLookups.WorldToRegionIndex[cellA];
      int regB = grid.GridLookups.WorldToRegionIndex[cellB];
      Assert.GreaterOrEqual(regA, grid.DynamicRegionPoolStart);
      Assert.GreaterOrEqual(regB, grid.DynamicRegionPoolStart);

      // Absorb B while A stays split.
      manager.RegionGraphMutator.EnqueueMerge(regB);
      manager.RegionGraphMutator.AbsorbEquilibrated();

      Assert.AreEqual(0, grid.GridLookups.WorldToRegionIndex[cellB]);
      Assert.AreEqual(regA, grid.GridLookups.WorldToRegionIndex[cellA]);

      // Verify regA has 4 active horizontal faces, all pointing to parent (0), and none pointing to dead regB.
      int slotA = regA - grid.DynamicRegionPoolStart;
      int start = grid.DynamicRegions.FaceStart[slotA];
      int count = grid.DynamicRegions.FaceCount[slotA];

      int activeHorizToParent = 0;
      for (int i = start; i < start + count; i++)
      {
        int fA = grid.DynamicFaces.RegionA[i];
        int fB = grid.DynamicFaces.RegionB[i];
        Assert.AreNotEqual(regB, fA, "Sibling face must not reference absorbed region B.");
        Assert.AreNotEqual(regB, fB, "Sibling face must not reference absorbed region B.");

        if (grid.DynamicFaces.Type[i] == 0 &&
            ((fA == regA && fB == 0) || (fB == regA && fA == 0)))
        {
          activeHorizToParent++;
        }
      }

      Assert.AreEqual(4, activeHorizToParent,
        "Cell A must retain all 4 horizontal faces to parent after adjacent cell B is absorbed.");
    }

    private static long SumLiveMoles(AtmosphereGrid grid)
    {
      long total = 0;
      for (int r = 0; r < grid.LiveRegionEnd; r++)
      {
        if (r >= grid.DynamicRegionPoolStart &&
            grid.DynamicRegions.Parent[r - grid.DynamicRegionPoolStart] < 0)
          continue;

        for (int g = 0; g < grid.GasCount; g++)
          total += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, r)];
      }
      return total;
    }

    private static float SumLiveVolume(AtmosphereGrid grid)
    {
      float total = 0f;
      for (int r = 0; r < grid.LiveRegionEnd; r++)
      {
        if (r >= grid.DynamicRegionPoolStart &&
            grid.DynamicRegions.Parent[r - grid.DynamicRegionPoolStart] < 0)
          continue;

        total += grid.RegionPhysicsBuffer.RegionVolumes[r];
      }
      return total;
    }

    private static void AssertNoDanglingDynamicFaces(AtmosphereGrid grid)
    {
      int len = grid.DynamicFaces.RegionA.Length;
      for (int i = 0; i < len; i++)
      {
        int a = grid.DynamicFaces.RegionA[i];
        int b = grid.DynamicFaces.RegionB[i];
        if (a == grid.SentinelRegionIndex && b == grid.SentinelRegionIndex) continue;

        if (a >= grid.DynamicRegionPoolStart && a < grid.SentinelRegionIndex)
          Assert.GreaterOrEqual(grid.DynamicRegions.Parent[a - grid.DynamicRegionPoolStart], 0,
            $"Dynamic face {i} references freed RegionA={a}");

        if (b >= grid.DynamicRegionPoolStart && b < grid.SentinelRegionIndex)
          Assert.GreaterOrEqual(grid.DynamicRegions.Parent[b - grid.DynamicRegionPoolStart], 0,
            $"Dynamic face {i} references freed RegionB={b}");
      }
    }

    private static AtmosphereManager CreateSingleRoomSim(int width, int height, int lowVolCellIdx, out AtmosphereGrid grid,
                                                         float lowVolCellCapacityJK = 1000f, float lowVolCellConductanceWK = 0.1f)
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
          Id = 0,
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
          Id = 1,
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
        }
      };

      int cellCount = width * height;
      var cells = new List<CellInitializationData>(cellCount);
      var regionCells = new List<int>(cellCount);
      var cellFaces = new List<FaceLink>();

      var cellThermalCond = new float[cellCount];
      var cellThermalCap = new float[cellCount];
      var cellStructCond = new float[cellCount];
      var cellGasPerm = new float[cellCount];
      var cellFlowArea = new float[cellCount];
      var cellMaxP = new float[cellCount];
      var cellMaxDia = new float[cellCount];
      var cellFlags = new byte[cellCount];

      for (int z = 0; z < height; z++)
      {
        for (int x = 0; x < width; x++)
        {
          int idx = z * width + x;
          var props = StructuralProperties.Empty;
          if (idx == lowVolCellIdx)
            props.Volume = 0.01f;

          cells.Add(new CellInitializationData
          {
            WorldIndex = idx,
            WorldPos = new WorldPos(x, z),
            RegionIndex = 0,
            CellProperties = props
          });
          regionCells.Add(idx);

          cellThermalCond[idx] = 0.1f;
          cellThermalCap[idx] = idx == lowVolCellIdx ? lowVolCellCapacityJK : 1000f;
          cellStructCond[idx] = idx == lowVolCellIdx ? lowVolCellConductanceWK : 0.1f;
          cellGasPerm[idx] = 1.0f;
          cellFlowArea[idx] = 2.5f;
          cellMaxP[idx] = 1000f;
          cellMaxDia[idx] = 10f;
          cellFlags[idx] = 0x08; // isSimulated

          if (x + 1 < width)
          {
            cellFaces.Add(new FaceLink
            {
              CellA = idx,
              CellB = idx + 1,
              FaceType = 0,
              Props = StructuralProperties.Empty,
              SurfaceArea = 2.5f,
              MaxCollisionDiameter = 10f,
              Direction = new int3(1, 0, 0)
            });
          }
          if (z + 1 < height)
          {
            cellFaces.Add(new FaceLink
            {
              CellA = idx,
              CellB = idx + width,
              FaceType = 0,
              Props = StructuralProperties.Empty,
              SurfaceArea = 2.5f,
              MaxCollisionDiameter = 10f,
              Direction = new int3(0, 0, 1)
            });
          }
        }
      }

      var config = new SimulationConfig
      {
        MapWidth = width,
        MapHeight = height,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = StartTempK,
          TotalPressureKpa = StartPressureKpa,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = cells,
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData
          {
            SimIndex = 0,
            RoomID = 1,
            TemperatureK = StartTempK,
            RegionCells = regionCells
          }
        },
        RegionFaces = new List<RegionFaceLink>(),
        RegionFaceCellPairOffsets = new List<int>(),
        RegionFaceCellPairCounts = new List<int>(),
        RegionFaceCellSimA = new List<int>(),
        RegionFaceCellSimB = new List<int>(),
        CellThermalConductivity = cellThermalCond,
        CellThermalCapacity = cellThermalCap,
        CellStructuralConductance = cellStructCond,
        CellGasPermeability = cellGasPerm,
        CellFlowArea = cellFlowArea,
        CellMaxPressureDeltaKpa = cellMaxP,
        CellMinColDia = new float[cellCount],
        CellMaxColDia = cellMaxDia,
        CellPumpRate = new float[cellCount],
        CellFlowDirX = new sbyte[cellCount],
        CellFlowDirZ = new sbyte[cellCount],
        CellTopRadiativeConductivity = new float[cellCount],
        CellBottomRadiativeConductivity = new float[cellCount],
        CellTopCapacity = new float[cellCount],
        CellBottomCapacity = new float[cellCount],
        CellRadiativeConductivity = new float[cellCount],
        CellFlags = cellFlags,
        CellTopPermeability = new float[cellCount],
        CellTopConductivity = new float[cellCount],
        CellBottomPermeability = new float[cellCount],
        CellBottomConductivity = new float[cellCount],
        CellFaces = cellFaces,
        LinkOffsets = new int[0],
        LinkCounts = new int[0],
        LinkStartWorldIndices = new int[0],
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
      AtmosphereManager.SequentialMode = true;
      return manager;
    }
  }
}
