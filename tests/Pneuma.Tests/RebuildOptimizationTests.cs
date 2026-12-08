using System.Collections.Generic;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;
using NUnit.Framework;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class RebuildOptimizationTests
  {
    private static SimulationConfig CreateConfigWithTopologyArrays(int width, int height)
    {
      int cellCount = width * height;
      var gases = new[]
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
        }
      };

      var cellData = new List<CellInitializationData>(cellCount);
      var regionCells = new List<int>(cellCount);
      for (int i = 0; i < cellCount; i++)
      {
        cellData.Add(new CellInitializationData
        {
          WorldIndex = i,
          WorldPos = new WorldPos(i % width, i / width),
          RegionIndex = 0,
          CellProperties = StructuralProperties.Empty
        });
        regionCells.Add(i);
      }

      int sentinelReg = 1 + AtmosphereGrid.MaxDynRegions;
      var config = new SimulationConfig
      {
        MapWidth = width,
        MapHeight = height,
        Gases = gases,
        Ambient = new ExternalEnvironment
        {
          TemperatureK = 293.15f,
          TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new("N2") { Proportion = 1f }
          }
        },
        CellData = cellData,
        CellFaces = new List<FaceLink>(),
        RegionData = new List<RegionInitializationData>
        {
          new() { SimIndex = 0, RoomID = 1, TemperatureK = 293.15f, RegionCells = regionCells }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          new()
          {
            RegionA = 0,
            RegionB = sentinelReg,
            FaceType = 0,
            TotalPermeability = 0.5f,
            TotalConductance = 1.0f,
            TotalSurfaceArea = 2.5f,
            Direction = new int3(1, 0, 0),
            MaxPressureDeltaKpa = 500f
          }
        },
        RegionFaceCellPairOffsets = new List<int> { 0 },
        RegionFaceCellPairCounts = new List<int> { 1 },
        RegionFaceCellSimA = new List<int> { 0 },
        RegionFaceCellSimB = new List<int> { cellCount },
        LinkOffsets = new List<int> { 0 },
        LinkCounts = new List<int> { 0 },
        LinkStartWorldIndices = new List<int>(),
        LinkDirections = new List<int3>(),
        CellThermalConductivity = new float[cellCount],
        CellThermalCapacity = new float[cellCount],
        CellStructuralConductance = new float[cellCount],
        CellGasPermeability = new float[cellCount],
        CellFlowArea = new float[cellCount],
        CellMaxPressureDeltaKpa = new float[cellCount],
        CellMinColDia = new float[cellCount],
        CellMaxColDia = new float[cellCount],
        CellPumpRate = new float[cellCount],
        CellFlowDirX = new sbyte[cellCount],
        CellFlowDirZ = new sbyte[cellCount],
        CellFlags = new byte[cellCount],
        CellTopPermeability = new float[cellCount],
        CellTopConductivity = new float[cellCount],
        CellBottomPermeability = new float[cellCount],
        CellBottomConductivity = new float[cellCount],
        CellTopRadiativeConductivity = new float[cellCount],
        CellBottomRadiativeConductivity = new float[cellCount],
        CellTopMaxPressureDeltaKpa = new float[cellCount],
        CellBottomMaxPressureDeltaKpa = new float[cellCount],
        CellTopCapacity = new float[cellCount],
        CellBottomCapacity = new float[cellCount],
        CellRadiativeConductivity = new float[cellCount]
      };

      for (int i = 0; i < cellCount; i++)
      {
        config.CellThermalConductivity[i] = 1f + i * 0.1f;
        config.CellThermalCapacity[i] = 100f + i;
        config.CellStructuralConductance[i] = 2f + i * 0.2f;
        config.CellGasPermeability[i] = 0.05f * (i + 1);
        config.CellFlowArea[i] = 2.5f;
        config.CellMaxPressureDeltaKpa[i] = 200f + i;
        config.CellMinColDia[i] = 0.1f * i;
        config.CellMaxColDia[i] = 10f + i;
        config.CellPumpRate[i] = 0.5f * i;
        config.CellFlowDirX[i] = (sbyte)(i % 3 - 1);
        config.CellFlowDirZ[i] = (sbyte)((i + 1) % 3 - 1);
        config.CellFlags[i] = (byte)(i & 0x3F);
        config.CellTopPermeability[i] = 0.01f * i;
        config.CellTopConductivity[i] = 3f + i;
        config.CellBottomPermeability[i] = 0.02f * i;
        config.CellBottomConductivity[i] = 4f + i;
        config.CellTopRadiativeConductivity[i] = 0.3f;
        config.CellBottomRadiativeConductivity[i] = 0.4f;
        config.CellTopMaxPressureDeltaKpa[i] = 300f + i;
        config.CellBottomMaxPressureDeltaKpa[i] = 400f + i;
        config.CellTopCapacity[i] = 500f + i;
        config.CellBottomCapacity[i] = 600f + i;
        config.CellRadiativeConductivity[i] = 0.5f;
      }

      return config;
    }

    [Test]
    public void RebuildSimulation_CopiesAllTopologyBuffersViaBulkCopy()
    {
      var config = CreateConfigWithTopologyArrays(4, 3);
      var atoms = new List<AtomDefinition>
      {
        new() { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } }
      };
      using var manager = new AtmosphereManager(new AtmosphereGrid());
      manager.Initialize(atoms, new List<GasDefinition>(config.Gases));

      using var grid = AtmosphereGridBuilder.RebuildSimulation(config, manager.GasRegistry);
      var topo = grid.TopologyBuffer;

      for (int i = 0; i < grid.WorldCellCount; i++)
      {
        Assert.That(topo.CellThermalConductivity[i], Is.EqualTo(config.CellThermalConductivity[i]));
        Assert.That(topo.CellThermalCapacity[i], Is.EqualTo(config.CellThermalCapacity[i]));
        Assert.That(topo.CellStructuralConductance[i], Is.EqualTo(config.CellStructuralConductance[i]));
        Assert.That(topo.CellGasPermeability[i], Is.EqualTo(config.CellGasPermeability[i]));
        Assert.That(topo.CellFlowArea[i], Is.EqualTo(config.CellFlowArea[i]));
        Assert.That(topo.CellMaxPressureDeltaKpa[i], Is.EqualTo(config.CellMaxPressureDeltaKpa[i]));
        Assert.That(topo.CellMinColDia[i], Is.EqualTo(config.CellMinColDia[i]));
        Assert.That(topo.CellMaxColDia[i], Is.EqualTo(config.CellMaxColDia[i]));
        Assert.That(topo.CellPumpRate[i], Is.EqualTo(config.CellPumpRate[i]));
        Assert.That(topo.CellFlowDirX[i], Is.EqualTo(config.CellFlowDirX[i]));
        Assert.That(topo.CellFlowDirZ[i], Is.EqualTo(config.CellFlowDirZ[i]));
        Assert.That(topo.CellFlags[i], Is.EqualTo(config.CellFlags[i]));
        Assert.That(topo.CellTopPermeability[i], Is.EqualTo(config.CellTopPermeability[i]));
        Assert.That(topo.CellTopConductivity[i], Is.EqualTo(config.CellTopConductivity[i]));
        Assert.That(topo.CellBottomPermeability[i], Is.EqualTo(config.CellBottomPermeability[i]));
        Assert.That(topo.CellBottomConductivity[i], Is.EqualTo(config.CellBottomConductivity[i]));
        Assert.That(topo.CellTopRadiativeConductivity[i], Is.EqualTo(config.CellTopRadiativeConductivity[i]));
        Assert.That(topo.CellBottomRadiativeConductivity[i], Is.EqualTo(config.CellBottomRadiativeConductivity[i]));
        Assert.That(topo.CellTopMaxPressureDeltaKpa[i], Is.EqualTo(config.CellTopMaxPressureDeltaKpa[i]));
        Assert.That(topo.CellBottomMaxPressureDeltaKpa[i], Is.EqualTo(config.CellBottomMaxPressureDeltaKpa[i]));
        Assert.That(topo.CellTopCapacity[i], Is.EqualTo(config.CellTopCapacity[i]));
        Assert.That(topo.CellBottomCapacity[i], Is.EqualTo(config.CellBottomCapacity[i]));
        Assert.That(topo.CellRadiativeConductivity[i], Is.EqualTo(config.CellRadiativeConductivity[i]));
      }
    }

    [Test]
    public void WindMapManager_OnGridRebuilt_PreservesCellWindExposureAndRefreshesFaces()
    {
      var config = CreateConfigWithTopologyArrays(4, 3);
      var atoms = new List<AtomDefinition>
      {
        new() { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } }
      };

      var manager = new AtmosphereManager(new AtmosphereGrid());
      manager.Initialize(atoms, new List<GasDefinition>(config.Gases));
      manager.State = AtmosphereGridBuilder.RebuildSimulation(config, manager.GasRegistry);

      manager.WindMap.Initialize();
      manager.WindMap.UpdateWindExposure(default).Complete();

      // Stamp a known CellWindExposure value so we can verify OnGridRebuilt preserves it
      // rather than running a full UpdateCellWindExposure pass over all cells.
      manager.WindMap.CellWindExposure[0] = 0.75f;
      manager.State.RegionFaceBuffer.FaceWindExposureX[0] = 0f;

      bool preserved = manager.WindMap.OnGridRebuilt(manager.State.RegionFaceBuffer.TotalFaceCount);
      Assert.That(preserved, Is.True);

      manager.WindMap.UpdateWindExposure(default).Complete();

      Assert.That(manager.WindMap.CellWindExposure[0], Is.EqualTo(0.75f));
      // Face 0 has Direction=(1,0,0), SurfaceArea=2.5, SimA=0 -> expected X exposure = 1 * 0.75 * 2.5 = 1.875
      Assert.That(manager.State.RegionFaceBuffer.FaceWindExposureX[0], Is.EqualTo(1.875f).Within(1e-4f));

      manager.State.Dispose();
      manager.WindMap.Dispose();
      manager.ExchangerBuffer.Dispose();
      manager.Metabolism.Dispose();
      manager.GasRegistry.Dispose();
    }
  }
}
