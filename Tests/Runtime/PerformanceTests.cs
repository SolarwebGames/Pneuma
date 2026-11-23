using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Logging;
using SolarWeb.Pneuma.Simulation;
using SolarWeb.Pneuma.Simulation.Data;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Speed, allocation, profiling, and snapshot round-trip tests.
  /// Run in Release mode for representative timings:
  ///   dotnet test Pneuma/Tests/PneumaTests.dotnet.csproj -c Release --filter TestCategory=Performance
  /// </summary>
  [TestFixture, Category("Performance")]
  public class PerformanceTests
  {
    private const float GameTickSeconds = 4f / 60f;

    [Test]
    public void TickProfiler_Enabled_CapturesAllStages()
    {
      using var manager = CreateMultiRegionSim(regionCols: 8, regionRows: 8, gasCount: 6);
      bool prevSeq = AtmosphereManager.SequentialMode;
      bool prevProf = TickProfiler.Enabled;
      try
      {
        AtmosphereManager.SequentialMode = true;
        TickProfiler.Reset();
        TickProfiler.Enabled = true;

        const int ticks = 10;
        for (int i = 0; i < ticks; i++)
          manager.Tick(GameTickSeconds);

        var stages = TickProfiler.GetReport(out var total);
        Assert.AreEqual(ticks, total.Count, "TotalTick should be recorded once per Tick()");
        Assert.Greater(total.TotalMs, 0.0, "TotalTick duration should be positive");
        Assert.Greater(stages.Length, 10, "Per-stage breakdown should capture simulation stages");

        bool sawRegionSync = false;
        bool sawGasDiffusion = false;
        foreach (var s in stages)
        {
          if (s.Stage == TickStage.RegionSync) sawRegionSync = true;
          if (s.Stage == TickStage.RegionGasDiffusion) sawGasDiffusion = true;
        }
        Assert.IsTrue(sawRegionSync, "RegionSync stage should be recorded");
        Assert.IsTrue(sawGasDiffusion, "RegionGasDiffusion stage should be recorded");
      }
      finally
      {
        TickProfiler.Enabled = prevProf;
        AtmosphereManager.SequentialMode = prevSeq;
        TickProfiler.Reset();
      }
    }

    [Test]
    public void TickProfiler_Disabled_RecordsNothing()
    {
      using var manager = CreateMultiRegionSim(regionCols: 4, regionRows: 4, gasCount: 4);
      bool prevProf = TickProfiler.Enabled;
      try
      {
        TickProfiler.Reset();
        TickProfiler.Enabled = false;

        for (int i = 0; i < 5; i++)
          manager.Tick(GameTickSeconds);

        var stages = TickProfiler.GetReport(out var total);
        Assert.AreEqual(0, total.Count);
        Assert.AreEqual(0, stages.Length);
      }
      finally
      {
        TickProfiler.Enabled = prevProf;
      }
    }

    [Test]
    public void Tick_SteadyState_BoundedManagedAllocations()
    {
      using var manager = CreateMultiRegionSim(regionCols: 8, regionRows: 8, gasCount: 6);
      bool prevSeq = AtmosphereManager.SequentialMode;
      bool prevProf = TickProfiler.Enabled;
      try
      {
        AtmosphereManager.SequentialMode = false;
        TickProfiler.Enabled = false;

        // Warmup JIT & internal pools.
        for (int i = 0; i < 20; i++)
          manager.Tick(GameTickSeconds);

        const int measuredTicks = 50;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < measuredTicks; i++)
          manager.Tick(GameTickSeconds);
        long after = GC.GetAllocatedBytesForCurrentThread();

        long bytesPerTick = Math.Max(0L, (after - before) / measuredTicks);
        TestContext.Progress.WriteLine($"Steady-state managed allocation: {bytesPerTick} B/tick");
        // Waylith job scheduling may allocate small per-tick task state; flag unexpected heap churn (>16 KB/tick).
        Assert.Less(bytesPerTick, 16 * 1024,
            $"Unexpected managed allocation spike on steady-state Tick(): {bytesPerTick} B/tick");
      }
      finally
      {
        TickProfiler.Enabled = prevProf;
        AtmosphereManager.SequentialMode = prevSeq;
      }
    }

    [Test]
    public void BenchmarkSnapshotIO_RoundTrip_PreservesGridAndTicksCleanly()
    {
      string tempPath = Path.Combine(Path.GetTempPath(), $"pneuma_snap_{Guid.NewGuid():N}.pnsnap");
      try
      {
        int origCells, origRegions, origFaces, origGases;
        using (var manager = CreateMultiRegionSim(regionCols: 6, regionRows: 6, gasCount: 6))
        {
          manager.Tick(GameTickSeconds);
          origCells = manager.State.SimCellCount;
          origRegions = manager.State.SimRegionCount;
          origFaces = manager.State.RegionFaceBuffer.TotalFaceCount;
          origGases = manager.State.GasCount;
          BenchmarkSnapshotIO.Export(manager, tempPath);
        }

        Assert.IsTrue(File.Exists(tempPath), "Snapshot file should be written");
        using var imported = BenchmarkSnapshotIO.Import(tempPath);

        Assert.AreEqual(origCells, imported.State.SimCellCount);
        Assert.AreEqual(origRegions, imported.State.SimRegionCount);
        Assert.AreEqual(origFaces, imported.State.RegionFaceBuffer.TotalFaceCount);
        Assert.AreEqual(origGases, imported.State.GasCount);

        Assert.DoesNotThrow(() =>
        {
          for (int i = 0; i < 5; i++) imported.Tick(GameTickSeconds);
        });
      }
      finally
      {
        if (File.Exists(tempPath)) File.Delete(tempPath);
      }
    }

    [Test]
    public void Tick_ReleaseSpeedBudget_MultiRegionGrid()
    {
      using var manager = CreateMultiRegionSim(regionCols: 16, regionRows: 16, gasCount: 10);
      bool prevSeq = AtmosphereManager.SequentialMode;
      bool prevProf = TickProfiler.Enabled;
      try
      {
        AtmosphereManager.SequentialMode = false;
        TickProfiler.Enabled = false;

        for (int i = 0; i < 30; i++)
          manager.Tick(GameTickSeconds);

        const int ticks = 100;
        var samples = new double[ticks];
        for (int i = 0; i < ticks; i++)
        {
          var sw = Stopwatch.StartNew();
          manager.Tick(GameTickSeconds);
          sw.Stop();
          samples[i] = sw.Elapsed.TotalMilliseconds;
        }

        Array.Sort(samples);
        double minMs = samples[0];
        double medianMs = samples[ticks / 2];
        double p95Ms = samples[(int)(ticks * 0.95)];
        TestContext.Progress.WriteLine(
            $"256-region 10-gas parallel tick: min={minMs:F3} ms, median={medianMs:F3} ms, p95={p95Ms:F3} ms");

#if !DEBUG
        Assert.Less(medianMs, 16.6,
            $"256-region 10-gas tick exceeded 60 Hz frame budget (median {medianMs:F3} ms)");
#endif
      }
      finally
      {
        TickProfiler.Enabled = prevProf;
        AtmosphereManager.SequentialMode = prevSeq;
      }
    }

    private static AtmosphereManager CreateMultiRegionSim(int regionCols, int regionRows, int gasCount)
    {
      int mapW = regionCols * 3;
      int mapH = regionRows * 3;
      int cellCount = mapW * mapH;
      int regionCount = regionCols * regionRows;

      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Hydrogen", Symbol = "H", AtomicNumber = 1, Properties = new AtomicProperties { AtomicMass_u = 1.008f } },
        new AtomDefinition { Name = "Carbon", Symbol = "C", AtomicNumber = 6, Properties = new AtomicProperties { AtomicMass_u = 12.011f } },
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
        new AtomDefinition { Name = "Argon", Symbol = "Ar", AtomicNumber = 18, Properties = new AtomicProperties { AtomicMass_u = 39.948f } }
      };

      var formulas = new (string Name, string Formula, float MM, float Cp, float Dia)[]
      {
        ("N2", "N2", 28.014f, 29.1f, 3.64f),
        ("O2", "O2", 31.999f, 29.4f, 3.46f),
        ("CO2", "CO2", 44.01f, 37.1f, 3.94f),
        ("H2O", "H2O", 18.015f, 33.6f, 2.64f),
        ("Ar", "Ar", 39.948f, 20.8f, 3.54f),
        ("H2", "H2", 2.016f, 28.8f, 2.89f),
        ("CH4", "CH4", 16.043f, 35.7f, 3.76f),
        ("CO", "CO", 28.01f, 29.1f, 3.69f),
        ("NH3", "NH3", 17.031f, 35.1f, 2.90f),
        ("N2O", "N2O", 44.013f, 38.6f, 3.83f),
      };

      var gases = new List<GasDefinition>(gasCount);
      for (int i = 0; i < gasCount; i++)
      {
        var f = formulas[i % formulas.Length];
        gases.Add(new GasDefinition
        {
          Id = i,
          Name = f.Name,
          ChemicalFormula = f.Formula,
          Properties = new GasProperties
          {
            MolarMass = f.MM,
            CollisionDiameterAngstroms = f.Dia,
            DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = f.Cp,
            MolarHeatCapacityCv = Math.Max(12f, f.Cp - 8.314f),
            BoilingPoint_K = 120f,
            MeltingPoint_K = 80f,
            LiquidMolarVolume_m3 = 2.0e-5f
          }
        });
      }

      var cellData = new List<CellInitializationData>(cellCount);
      var regionData = new List<RegionInitializationData>(regionCount);
      for (int r = 0; r < regionCount; r++)
      {
        regionData.Add(new RegionInitializationData
        {
          SimIndex = r,
          RoomID = (r / 4) + 1,
          TemperatureK = 280f + (r % 25),
          RegionCells = new List<int>()
        });
      }

      for (int z = 0; z < mapH; z++)
      {
        int rr = Math.Min(regionRows - 1, (z * regionRows) / mapH);
        for (int x = 0; x < mapW; x++)
        {
          int rc = Math.Min(regionCols - 1, (x * regionCols) / mapW);
          int reg = rr * regionCols + rc;
          int wIdx = z * mapW + x;
          cellData.Add(new CellInitializationData
          {
            WorldIndex = wIdx,
            WorldPos = new WorldPos(x, z),
            RegionIndex = reg,
            CellProperties = StructuralProperties.Empty
          });
          regionData[reg].RegionCells.Add(wIdx);
        }
      }

      var faces = new List<RegionFaceLink>();
      var pOff = new List<int>();
      var pCnt = new List<int>();
      var pA = new List<int>();
      var pB = new List<int>();
      for (int r = 0; r < regionRows; r++)
      {
        for (int c = 0; c < regionCols; c++)
        {
          int idx = r * regionCols + c;
          if (c + 1 < regionCols) AddFace(idx, idx + 1);
          if (r + 1 < regionRows) AddFace(idx, idx + regionCols);
        }
      }

      void AddFace(int a, int b)
      {
        pOff.Add(pA.Count);
        pCnt.Add(1);
        pA.Add(regionData[a].RegionCells[0]);
        pB.Add(regionData[b].RegionCells[0]);
        faces.Add(new RegionFaceLink
        {
          RegionA = a,
          RegionB = b,
          FaceType = 0,
          TotalPermeability = 0.8f,
          TotalConductance = 0.5f,
          TotalSurfaceArea = 2.5f,
          MaxPressureDeltaKpa = 1000f,
          MaxCollisionDiameter = float.MaxValue
        });
      }

      T[] Fill<T>(int n, T v) { var a = new T[n]; Array.Fill(a, v); return a; }

      var config = new SimulationConfig
      {
        MapWidth = mapW,
        MapHeight = mapH,
        TotalAtomCount = 18,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          Name = "TestAmbient",
          TemperatureK = 293.15f,
          TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = cellData,
        CellFaces = new List<FaceLink>(),
        RegionData = regionData,
        RegionFaces = faces,
        RegionFaceCellPairOffsets = pOff,
        RegionFaceCellPairCounts = pCnt,
        RegionFaceCellSimA = pA,
        RegionFaceCellSimB = pB,
        CellThermalConductivity = Fill(cellCount, 0.2f),
        CellThermalCapacity = Fill(cellCount, 1000f),
        CellStructuralConductance = Fill(cellCount, 0.1f),
        CellGasPermeability = Fill(cellCount, 1.0f),
        CellFlowArea = Fill(cellCount, 1.0f),
        CellMaxPressureDeltaKpa = Fill(cellCount, 1000f),
        CellMinColDia = new float[cellCount],
        CellMaxColDia = Fill(cellCount, 10f),
        CellPumpRate = new float[cellCount],
        CellFlowDirX = new sbyte[cellCount],
        CellFlowDirZ = new sbyte[cellCount],
        CellFlags = Fill<byte>(cellCount, 0x08),
        CellTopPermeability = new float[cellCount],
        CellTopConductivity = new float[cellCount],
        CellBottomPermeability = new float[cellCount],
        CellBottomConductivity = new float[cellCount],
        CellTopRadiativeConductivity = new float[cellCount],
        CellBottomRadiativeConductivity = new float[cellCount],
        CellTopCapacity = new float[cellCount],
        CellBottomCapacity = new float[cellCount],
        CellRadiativeConductivity = Fill(cellCount, 0.05f),
        LinkOffsets = Array.Empty<int>(),
        LinkCounts = Array.Empty<int>(),
        LinkStartWorldIndices = Array.Empty<int>(),
        LinkDirections = Array.Empty<int3>()
      };

      var atomicRegistry = new AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoich = new GasStoichiometry();
      stoich.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
      var gasRegistry = new GasRegistry();
      gasRegistry.Initialize(gases, atomicRegistry, stoich);

      var grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);
      return manager;
    }
  }
}
