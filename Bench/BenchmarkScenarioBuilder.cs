using System;
using System.Collections.Generic;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Bench
{
  public enum ScenarioPreset
  {
    Small,
    Medium,
    Large,
    StressDyn
  }

  public readonly struct ScenarioSpec
  {
    public readonly string Name;
    public readonly int MapWidth;
    public readonly int MapHeight;
    public readonly int RegionCols;
    public readonly int RegionRows;
    public readonly int GasCount;
    public readonly int PlantGroups;
    public readonly int TargetDynRegions;

    public ScenarioSpec(string name, int mapWidth, int mapHeight, int regionCols, int regionRows,
                        int gasCount, int plantGroups, int targetDynRegions)
    {
      Name = name;
      MapWidth = mapWidth;
      MapHeight = mapHeight;
      RegionCols = regionCols;
      RegionRows = regionRows;
      GasCount = gasCount;
      PlantGroups = plantGroups;
      TargetDynRegions = targetDynRegions;
    }

    public static ScenarioSpec FromPreset(ScenarioPreset preset) => preset switch
    {
      ScenarioPreset.Small => new ScenarioSpec("Small", 12, 12, 4, 4, 10, 4, 0),
      ScenarioPreset.Medium => new ScenarioSpec("Medium", 50, 50, 16, 16, 29, 40, 0),
      ScenarioPreset.Large => new ScenarioSpec("Large", 100, 100, 32, 32, 29, 150, 0),
      ScenarioPreset.StressDyn => new ScenarioSpec("StressDyn", 80, 80, 35, 34, 29, 80, 400),
      _ => throw new ArgumentOutOfRangeException(nameof(preset), preset, null)
    };
  }

  /// <summary>
  /// Builds deterministic, non-equilibrium <see cref="AtmosphereManager"/> grids at realistic
  /// colony/station scales without requiring a RimWorld host.
  /// </summary>
  public static class BenchmarkScenarioBuilder
  {
    public static AtmosphereManager Create(ScenarioSpec spec)
    {
      var atoms = BuildAtoms();
      var gases = BuildGases(spec.GasCount);

      int mapW = spec.MapWidth;
      int mapH = spec.MapHeight;
      int cellCount = mapW * mapH;
      int regCols = spec.RegionCols;
      int regRows = spec.RegionRows;
      int regionCount = regCols * regRows;

      var cellData = new List<CellInitializationData>(cellCount);
      var regionData = new List<RegionInitializationData>(regionCount);
      for (int r = 0; r < regionCount; r++)
      {
        // Alternate temperatures (260 K to 330 K) so thermal conduction & advection do real work.
        float tempK = 260f + ((r * 17) % 70);
        regionData.Add(new RegionInitializationData
        {
          SimIndex = r,
          RoomID = (r / 4) + 1,
          TemperatureK = tempK,
          RegionCells = new List<int>()
        });
      }

      for (int z = 0; z < mapH; z++)
      {
        int rRow = Math.Min(regRows - 1, (z * regRows) / mapH);
        for (int x = 0; x < mapW; x++)
        {
          int rCol = Math.Min(regCols - 1, (x * regCols) / mapW);
          int regIdx = rRow * regCols + rCol;
          int worldIdx = z * mapW + x;
          cellData.Add(new CellInitializationData
          {
            WorldIndex = worldIdx,
            WorldPos = new WorldPos(x, z),
            RegionIndex = regIdx,
            CellProperties = StructuralProperties.Empty
          });
          regionData[regIdx].RegionCells.Add(worldIdx);
        }
      }

      var regionFaces = new List<RegionFaceLink>(regionCount * 2);
      var pairOffsets = new List<int>(regionCount * 2);
      var pairCounts = new List<int>(regionCount * 2);
      var pairSimA = new List<int>(regionCount * 2);
      var pairSimB = new List<int>(regionCount * 2);

      void AddWallFace(int a, int b, float perm, float cond)
      {
        int cellA = regionData[a].RegionCells.Count > 0 ? regionData[a].RegionCells[0] : 0;
        int cellB = (b < regionCount && regionData[b].RegionCells.Count > 0) ? regionData[b].RegionCells[0] : cellA;
        pairOffsets.Add(pairSimA.Count);
        pairCounts.Add(1);
        pairSimA.Add(cellA);
        pairSimB.Add(cellB);
        regionFaces.Add(new RegionFaceLink
        {
          RegionA = a,
          RegionB = b,
          FaceType = 0,
          TotalPermeability = perm,
          TotalConductance = cond,
          TotalRadiativeConductance = cond * 0.1f,
          TotalSurfaceArea = 2.5f,
          MaxPressureDeltaKpa = 1000f,
          MinCollisionDiameter = 0f,
          MaxCollisionDiameter = float.MaxValue
        });
      }

      for (int r = 0; r < regRows; r++)
      {
        for (int c = 0; c < regCols; c++)
        {
          int idx = r * regCols + c;
          if (c + 1 < regCols) AddWallFace(idx, idx + 1, 0.8f, 0.5f);
          if (r + 1 < regRows) AddWallFace(idx, idx + regCols, 0.8f, 0.5f);
        }
      }

      // Couple perimeter regions to the sentinel so boundary flux & leaks are exercised.
      int sentinel = regionCount + AtmosphereGrid.MaxDynRegions;
      for (int c = 0; c < regCols; c++)
        AddWallFace(c, sentinel, 0.05f, 0.2f);

      var config = new SimulationConfig
      {
        MapWidth = mapW,
        MapHeight = mapH,
        PlantProfileCount = spec.PlantGroups > 0 ? 1 : 0,
        TotalAtomCount = 18,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          Name = "BenchAmbient",
          TemperatureK = 293.15f,
          TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.78f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f },
            new ExternalEnvironment.GasProportion("CO2") { Proportion = 0.01f },
          }
        },
        CellData = cellData,
        CellFaces = new List<FaceLink>(),
        RegionData = regionData,
        RegionFaces = regionFaces,
        RegionFaceCellPairOffsets = pairOffsets,
        RegionFaceCellPairCounts = pairCounts,
        RegionFaceCellSimA = pairSimA,
        RegionFaceCellSimB = pairSimB,
        CellThermalConductivity = FillArray(cellCount, 0.2f),
        CellThermalCapacity = FillArray(cellCount, 1000f),
        CellStructuralConductance = FillArray(cellCount, 0.1f),
        CellGasPermeability = FillArray(cellCount, 1.0f),
        CellFlowArea = FillArray(cellCount, 1.0f),
        CellMaxPressureDeltaKpa = FillArray(cellCount, 1000f),
        CellMinColDia = new float[cellCount],
        CellMaxColDia = FillArray(cellCount, 10f),
        CellPumpRate = new float[cellCount],
        CellFlowDirX = new sbyte[cellCount],
        CellFlowDirZ = new sbyte[cellCount],
        CellFlags = FillArray<byte>(cellCount, 0x08),
        CellTopPermeability = new float[cellCount],
        CellTopConductivity = new float[cellCount],
        CellBottomPermeability = new float[cellCount],
        CellBottomConductivity = new float[cellCount],
        CellTopRadiativeConductivity = new float[cellCount],
        CellBottomRadiativeConductivity = new float[cellCount],
        CellTopCapacity = new float[cellCount],
        CellBottomCapacity = new float[cellCount],
        CellRadiativeConductivity = FillArray(cellCount, 0.05f),
        LinkOffsets = Array.Empty<int>(),
        LinkCounts = Array.Empty<int>(),
        LinkStartWorldIndices = Array.Empty<int>(),
        LinkDirections = Array.Empty<int3>()
      };

      var atomicRegistry = new AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
      var gasRegistry = new GasRegistry();
      gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

      var grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);

      // Seed non-uniform gas pressures so diffusion & flux kernels run on non-zero deltas.
      for (int r = 0; r < regionCount; r++)
      {
        float factor = 0.6f + 0.8f * ((r % 7) / 6f);
        for (int g = 0; g < grid.GasCount; g++)
        {
          int idx = grid.GetRegionUMoleIndex(g, r);
          grid.RegionGasComposition.uMoles[idx] = (long)(grid.RegionGasComposition.uMoles[idx] * factor) + (g == 0 ? 50_000L : 5_000L);
        }
        grid.RecalculateRegionPressure(r);
      }

      if (spec.PlantGroups > 0)
        PopulatePlants(grid, regionCount, spec.PlantGroups);

      if (spec.TargetDynRegions > 0)
        PopulateDynamicRegions(manager, grid, regionCount, spec.TargetDynRegions);

      return manager;
    }

    private static void PopulatePlants(AtmosphereGrid grid, int regionCount, int groupCount)
    {
      var reg = grid.PlantMetabolismRegistry;
      reg.InputGasIds[0] = 2; // CO2
      reg.InputMolarRatios[0] = 1f;
      reg.InputMinPressuresPa[0] = 20f;
      reg.InputCounts[0] = 1;
      reg.OutputGasIds[0] = 1; // O2
      reg.OutputMolarRatios[0] = 1f;
      reg.OutputCounts[0] = 1;
      reg.RadiationAffinity[0] = -1f;
      reg.ReactionRateUMolPerSecond[0] = 5000f;
      reg.RespirationFraction[0] = 0.15f;
      reg.StarvationThreshold[0] = 0.25f;
      reg.GasCount = grid.GasCount;
      reg.EffectiveCorrosiveness = new NativeArray<float>(grid.GasCount, Allocator.Persistent);
      reg.EffectiveBioInterference = new NativeArray<float>(grid.GasCount, Allocator.Persistent);

      var pop = grid.RegionPlantPopulation;
      var st = grid.RegionPlantStates;
      for (int i = 0; i < groupCount; i++)
      {
        int r = i % regionCount;
        pop.ProfileIdx.Add(0);
        pop.LeafRegionIdx.Add(r);
        pop.RootInRegionIdx.Add(r);
        pop.RootOutRegionIdx.Add(r);
        pop.CountMature.Add(16);
        pop.CountGrowing.Add(8);
        pop.CountSowing.Add(0);
        pop.SumGrowthRate.Add(32f);
        pop.SumBiomass.Add(24f);
        pop.SumGrowthFertile.Add(24f);
        pop.SumGrowthFixed.Add(8f);
        st.Efficiency.Add(1f);
        st.ChemicalStress.Add(0f);
        st.RadiologicalStress.Add(0f);
      }
    }

    private static void PopulateDynamicRegions(AtmosphereManager manager, AtmosphereGrid grid, int staticRegions, int targetDyn)
    {
      int count = Math.Min(targetDyn, Math.Min(AtmosphereGrid.MaxDynRegions, grid.SimCellCount));
      for (int i = 0; i < count; i++)
      {
        int worldIdx = i * Math.Max(1, grid.WorldCellCount / count);
        if (worldIdx >= grid.WorldCellCount) break;
        int donor = grid.GridLookups.WorldToRegionIndex[worldIdx];
        if (donor < 0 || donor >= staticRegions) continue;
        manager.SplitDetachedRegion(worldIdx, donor, AtmosphereGrid.DefaultCellVolume, default);
      }
      manager.RegionGraphMutator.ProcessQueue();
    }

    private static T[] FillArray<T>(int length, T value)
    {
      var arr = new T[length];
      Array.Fill(arr, value);
      return arr;
    }

    private static List<AtomDefinition> BuildAtoms() => new()
    {
      new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
      new AtomDefinition { Name = "Helium", Symbol = "He", AtomicNumber = 2, Properties = new AtomicProperties { AtomicMass_u = 4.0026f } },
      new AtomDefinition { Name = "Carbon", Symbol = "C", AtomicNumber = 6, Properties = new AtomicProperties { AtomicMass_u = 12.011f } },
      new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
      new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
      new AtomDefinition { Name = "Neon", Symbol = "Ne", AtomicNumber = 10, Properties = new AtomicProperties { AtomicMass_u = 20.180f } },
      new AtomDefinition { Name = "Sulfur", Symbol = "S", AtomicNumber = 16, Properties = new AtomicProperties { AtomicMass_u = 32.06f } },
      new AtomDefinition { Name = "Argon", Symbol = "Ar", AtomicNumber = 18, Properties = new AtomicProperties { AtomicMass_u = 39.948f } }
    };

    private static List<GasDefinition> BuildGases(int count)
    {
      var catalog = new (string Name, string Formula, float MM, float Cp, float Dia)[]
      {
        ("N2", "N2", 28.014f, 29.1f, 3.64f),
        ("O2", "O2", 31.999f, 29.4f, 3.46f),
        ("CO2", "CO2", 44.010f, 37.1f, 3.94f),
        ("H2O", "H2O", 18.015f, 33.6f, 2.64f),
        ("Ar", "Ar", 39.948f, 20.8f, 3.54f),
        ("He", "He", 4.003f, 20.8f, 2.55f),
        ("Ne", "Ne", 20.180f, 20.8f, 2.82f),
        ("H2", "H2", 2.016f, 28.8f, 2.89f),
        ("CH4", "CH4", 16.043f, 35.7f, 3.76f),
        ("CO", "CO", 28.010f, 29.1f, 3.69f),
        ("NH3", "NH3", 17.031f, 35.1f, 2.90f),
        ("NO", "NO", 30.006f, 29.8f, 3.49f),
        ("NO2", "NO2", 46.006f, 37.2f, 3.80f),
        ("N2O", "N2O", 44.013f, 38.6f, 3.83f),
        ("SO2", "SO2", 64.066f, 39.9f, 4.11f),
        ("SO3", "SO3", 80.066f, 50.7f, 4.30f),
        ("H2S", "H2S", 34.082f, 34.2f, 3.62f),
        ("C2H2", "C2H2", 26.038f, 43.9f, 4.03f),
        ("C2H4", "C2H4", 28.054f, 42.9f, 4.16f),
        ("C2H6", "C2H6", 30.070f, 52.5f, 4.44f),
        ("C3H8", "C3H8", 44.097f, 73.6f, 5.12f),
        ("O3", "O3", 47.998f, 39.2f, 3.85f),
        ("HCN", "HCN", 27.026f, 35.9f, 3.63f),
        ("CS2", "CS2", 76.140f, 45.4f, 4.48f),
        ("COS", "COS", 60.075f, 41.5f, 4.13f),
        ("CH3OH", "CH4O", 32.042f, 44.1f, 3.63f),
        ("C2H5OH", "C2H6O", 46.069f, 65.6f, 4.53f),
        ("HCOOH", "CH2O2", 46.025f, 45.2f, 4.10f),
        ("N2H4", "N2H4", 32.045f, 49.6f, 4.00f),
      };

      int n = Math.Clamp(count, 3, catalog.Length);
      var list = new List<GasDefinition>(n);
      for (int i = 0; i < n; i++)
      {
        var c = catalog[i];
        var props = new GasProperties
        {
          MolarMass = c.MM,
          CollisionDiameterAngstroms = c.Dia,
          DiffusionConstant = 1.0f,
          MolarHeatCapacityCp = c.Cp,
          MolarHeatCapacityCv = Math.Max(12.0f, c.Cp - 8.314f),
          BoilingPoint_K = c.Name == "H2O" ? 373.15f : 120f,
          MeltingPoint_K = c.Name == "H2O" ? 273.15f : 80f,
          LiquidMolarVolume_m3 = 2.0e-5f
        };
        if (c.Name == "H2O")
        {
          props.AntoineA = 5.40221f;
          props.AntoineB = 1838.675f;
          props.AntoineC = -31.737f;
          props.LiquidMolarVolume_m3 = 1.807e-5f;
        }

        list.Add(new GasDefinition
        {
          Id = i,
          Name = c.Name,
          ChemicalFormula = c.Formula,
          Properties = props
        });
      }
      return list;
    }
  }
}
