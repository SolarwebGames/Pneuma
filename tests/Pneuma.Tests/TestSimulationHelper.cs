using System.Collections.Generic;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  public static class TestSimulationHelper
  {
    /// <summary>
    /// Runs the Phase 1 preamble that <see cref="AtmosphereManager.Tick"/> always performs before any
    /// thermal or diffusion step: sync region physics, then gather the active-region list.
    ///
    /// Tests that drive a single sub-step directly (rather than calling Tick) must do this, for two
    /// reasons. SyncAndPrecomputeRegions is what sets RegionStates.IsActive (from the region's
    /// volume), and the "apply" half of every thermal pass iterates ActiveIndices - so without it the
    /// list holds only the sentinel and no real region is ever written to. The compute halves run
    /// over the face list and do produce flux, which is why a flux assertion can pass in the same
    /// test where a temperature assertion fails.
    /// </summary>
    public static void PrimeRegionActivity(AtmosphereManager manager)
    {
      manager.RegionPhysics.DoSync().Complete();
      manager.RegionPhysics.DoGatherActiveRegions().Complete();
    }

    public static AtmosphereManager CreateTwoRegionSim(out AtmosphereGrid grid, float tempK = 293.15f,
        float pressureKpa = 101.325f, int extraSealedFacesOnRegion1 = 0)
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
                        CollisionDiameterAngstroms = 3.798f,
                        LJWellDepth_K = 71.4f,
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
                        CollisionDiameterAngstroms = 3.467f,
                        LJWellDepth_K = 106.7f,
                        DiffusionConstant = 1.0f,
                        MolarHeatCapacityCp = 29.4f,
                        MolarHeatCapacityCv = 21.1f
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
          TemperatureK = tempK,
          TotalPressureKpa = pressureKpa,
          GasProportions = new List<ExternalEnvironment.GasProportion>
                    {
                        new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
                        new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
                    }
        },
        CellData = new List<CellInitializationData>
                {
                    new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = 0, CellProperties = StructuralProperties.Empty },
                    new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = 1, CellProperties = StructuralProperties.Empty }
                },
        RegionData = new List<RegionInitializationData>
                {
                    new RegionInitializationData { SimIndex = 0, RoomID = 1, TemperatureK = tempK, RegionCells = new List<int> { 0 } },
                    new RegionInitializationData { SimIndex = 1, RoomID = 1, TemperatureK = tempK, RegionCells = new List<int> { 1 } }
                },
        RegionFaces = new List<RegionFaceLink>
                {
                    // FaceType 0 = wall. Not 1: roof and floor faces couple a region to the
                    // sentinel, and RecomputeDirtyFaceMetrics re-derives their permeability and
                    // conductance from the per-cell CellTop*/CellBottom* arrays, silently
                    // discarding the TotalPermeability and TotalConductance set here. This face
                    // joins two interior regions, so it is a wall.
                    new RegionFaceLink { RegionA = 0, RegionB = 1, FaceType = 0, TotalPermeability = 1.0f, TotalSurfaceArea = 1.0f }
                },
        RegionFaceCellPairOffsets = new List<int> { 0 },
        RegionFaceCellPairCounts = new List<int> { 1 },
        RegionFaceCellSimA = new List<int> { 0 },
        RegionFaceCellSimB = new List<int> { 1 }
      };

      // Give region 1 additional faces so the two regions genuinely differ in face count.
      //
      // Callers used to do this by writing RegionFaceCounts[1] directly on the built grid, but that
      // is a lie the allocation cannot back: RegionFaceIndices is sized from the real face count, so
      // jobs walking region 1's face list read past the end of it. Burst with safety off tolerated
      // the over-read; managed execution faults. Adding real faces keeps the builder's offsets,
      // counts and indices consistent.
      //
      // They face the sentinel and are fully sealed - zero permeability, conductance and radiative
      // conductance - so they add to the face count without moving mass or heat, which is what the
      // face-count asymmetry tests need.
      if (extraSealedFacesOnRegion1 > 0)
      {
        int sentinel = config.RegionCount + AtmosphereGrid.MaxDynRegions;
        for (int i = 0; i < extraSealedFacesOnRegion1; i++)
        {
          config.RegionFaces.Add(new RegionFaceLink
          {
            RegionA = 1,
            RegionB = sentinel,
            FaceType = 0,
            TotalPermeability = 0f,
            TotalConductance = 0f,
            TotalRadiativeConductance = 0f,
            TotalSurfaceArea = 1.0f
          });
          // Parallel to RegionFaces; these faces aggregate no cell pairs.
          config.RegionFaceCellPairOffsets.Add(config.RegionFaceCellSimA.Count);
          config.RegionFaceCellPairCounts.Add(0);
        }
      }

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
      config.CellTopRadiativeConductivity = new float[2];
      config.CellBottomRadiativeConductivity = new float[2];
      config.CellTopCapacity = new float[2];
      config.CellBottomCapacity = new float[2];
      config.CellRadiativeConductivity = new float[2];
      config.CellFlags = new byte[2] { 0x08, 0x08 }; // bit3 = isSimulated
      // The builder copies these unconditionally once CellThermalConductivity is set.
      config.CellTopPermeability = new float[2];
      config.CellTopConductivity = new float[2];
      config.CellBottomPermeability = new float[2];
      config.CellBottomConductivity = new float[2];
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
