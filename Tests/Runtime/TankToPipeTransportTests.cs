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
  /// Regression tests for the "regulated tank never fills its pipe network" bug.
  ///
  /// Two independent failures kept the Kalyphos hydroponics loop at 0 kPa forever:
  ///
  /// 1. ComputeRegionGasDiffusion's inventory clamp used LimitingMoles (the min of both
  ///    sides) as its scale, so a destination region holding exactly 0 umol drove the limit
  ///    to 0 and every flux was clamped away. A finite source could never fill an empty
  ///    finite neighbour, no matter how large the pressure gap. Rooms were unaffected only
  ///    because they border the sentinel, which takes a separate branch.
  /// 2. Nothing ever wrote a nonzero PendingSolidDelta, so a condensed-phase payload
  ///    (KCl, melting point 1043 K, hence solid at station temperature) was permanently
  ///    immobile inside whichever region it froze in.
  ///
  /// The topology mirrors PipeNetworkMapper.CreateHolderFaces: a holder virtual region
  /// joined to a pipe virtual region by a valve face carrying the holder's ValvePermeability
  /// and its regulator setpoint, with RegionA = holder and RegionB = pipe.
  /// </summary>
  [TestFixture]
  public class TankToPipeTransportTests
  {
    private const int N2 = 0;
    private const int Salt = 1;

    private const int TankRegion = 0;
    private const int PipeRegion = 1;

    private const float TankVolumeM3 = 6.1f;    // NutrientStorage PhysicalVolumeM3
    private const float PipeVolumeM3 = 0.5f;    // roughly the hydroponics loop's pipe volume
    private const float StartTempK = 293.15f;
    private const float SetpointKpa = 120f;     // NutrientStorage defaultPressureKpa
    private const float ValvePermeability = 0.5f;
    private const float GameTickSeconds = 4f / 60f;

    private const long TankN2UMoles = 25_000_000_000L;   // FillNutrientHolder's nitrogen charge
    private const long TankSaltUMoles = 5_000_000_000L;  // its KCl charge

    [Test]
    public void EmptyPipeRegion_FillsFromPressurizedTank()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankPipeSim(out grid))
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = TankN2UMoles;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(PipeRegion);

        Assert.AreEqual(0L, grid.RegionGasComposition.TotalUMoles[PipeRegion],
            "Precondition: the pipe starts at exactly zero moles");

        Run(manager, seconds: 100f);

        long pipeMoles = grid.RegionGasComposition.TotalUMoles[PipeRegion];
        float pipeKpa = grid.RegionGasComposition.PressureKpa[PipeRegion];

        Assert.Greater(pipeMoles, 0L,
            "A pipe region at exactly zero moles must still be fillable from a pressurized tank");
        Assert.Greater(pipeKpa, SetpointKpa * 0.9f,
            $"The pipe should converge on the regulator setpoint. Pressure: {pipeKpa} kPa");
      }
    }

    [Test]
    public void FilledPipe_DoesNotExceedRegulatorSetpoint()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankPipeSim(out grid))
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = TankN2UMoles;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(PipeRegion);

        Run(manager, seconds: 400f);

        float pipeKpa = grid.RegionGasComposition.PressureKpa[PipeRegion];

        // The tank sits near 10,000 kPa; without the regulator gate the pipe would follow it
        // there and rupture. Unblocking the vacuum fill must not open that path.
        Assert.Less(pipeKpa, SetpointKpa * 1.1f,
            $"The regulator must still cap the pipe at its setpoint. Pressure: {pipeKpa} kPa");
      }
    }

    [Test]
    public void SolidPhaseNutrient_IsEntrainedIntoPipe()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankPipeSim(out grid))
      {
        int tankSalt = grid.GetRegionUMoleIndex(Salt, TankRegion);
        int pipeSalt = grid.GetRegionUMoleIndex(Salt, PipeRegion);

        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = TankN2UMoles;
        grid.SolidComposition.uMoles[tankSalt] = TankSaltUMoles;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(PipeRegion);

        Run(manager, seconds: 200f);

        long tankSolid = grid.SolidComposition.uMoles[tankSalt];
        long pipeSolid = grid.SolidComposition.uMoles[pipeSalt];

        Assert.Greater(pipeSolid, 0L,
            "Solids must be carried by bulk gas flow the way liquids already are");
        Assert.Less(tankSolid, TankSaltUMoles,
            "The tank must lose what the pipe gains");

        // Melting point 1043 K keeps the salt solid at 293 K, so nothing may leak into the
        // other phases and the pair must sum to the original charge.
        long totalSolid = tankSolid + pipeSolid;
        Assert.AreEqual(TankSaltUMoles, totalSolid, TankSaltUMoles / 1000L,
            $"Solid transport must conserve mass. {TankSaltUMoles} -> {totalSolid}");
      }
    }

    [Test]
    public void SealedValve_MovesNoSolid()
    {
      AtmosphereGrid grid;
      using (var manager = CreateTankPipeSim(out grid, permeability: 0f))
      {
        int tankSalt = grid.GetRegionUMoleIndex(Salt, TankRegion);
        int pipeSalt = grid.GetRegionUMoleIndex(Salt, PipeRegion);

        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, TankRegion)] = TankN2UMoles;
        grid.SolidComposition.uMoles[tankSalt] = TankSaltUMoles;
        grid.RecalculateRegionPressure(TankRegion);
        grid.RecalculateRegionPressure(PipeRegion);

        Run(manager, seconds: 200f);

        // Entrainment rides bulk flow, so a closed valve must carry nothing at all.
        Assert.AreEqual(TankSaltUMoles, grid.SolidComposition.uMoles[tankSalt],
            "A sealed face must not move solids");
        Assert.AreEqual(0L, grid.SolidComposition.uMoles[pipeSalt],
            "A sealed face must not move solids");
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
    /// A holder virtual region joined to a pipe virtual region by a valve face, mirroring
    /// PipeNetworkMapper.CreateHolderFaces for a tank output port: bidirectional flow, no
    /// pump, permeability from ValvePermeability, and the holder's regulator setpoint.
    /// Both regions start empty of gas; tests seed compositions directly.
    /// </summary>
    private static AtmosphereManager CreateTankPipeSim(out AtmosphereGrid grid,
                                                       float permeability = ValvePermeability)
    {
      var atoms = new List<AtomDefinition>
      {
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
          // Stands in for the nutrient tank's potassium chloride: the formula only has to
          // parse against the atom table above, while the phase points are KCl's real ones.
          // Melting point 1043 K keeps it solid at station temperature, which is exactly the
          // condition that made it immobile before solids could be entrained.
          Id = Salt,
          Name = "NutrientSalt",
          ChemicalFormula = "NO2",
          Properties = new GasProperties
          {
            MolarMass = 74.55f,
            CollisionDiameterAngstroms = 3.0f,
            DiffusionConstant = 1.0f,
            MolarHeatCapacityCp = 51.3f,
            MolarHeatCapacityCv = 43.0f,
            BoilingPoint_K = 1693f,
            MeltingPoint_K = 1043f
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
            new ExternalEnvironment.GasProportion("N2") { Proportion = 1.0f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = TankRegion, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = PipeRegion, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = TankRegion, RoomID = -1, TemperatureK = StartTempK, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = PipeRegion, RoomID = -1, TemperatureK = StartTempK, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = new List<RegionFaceLink>
        {
          // PipeNetworkMapper.CreateHolderFaces, output-port branch: RegionA is the holder,
          // RegionB the pipe network, flow bidirectional with one-way behaviour enforced by
          // the regulator rather than a check valve.
          new RegionFaceLink
          {
            RegionA = TankRegion,
            RegionB = PipeRegion,
            TotalPermeability = permeability,
            TotalConductance = 0.01f,
            TotalSurfaceArea = 1f,
            FlowDirection = 0,
            ActivePumpRate = 0f,
            RegulatorKpa = SetpointKpa,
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
      config.CellMaxPressureDeltaKpa = new float[2] { 100000f, 100000f };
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

      // Virtual regions take their volume from the building, not the cell count
      // (PipeNetworkMapper.ApplyPipeNetworkPostBuild).
      grid.RegionPhysicsBuffer.RegionVolumes[TankRegion] = TankVolumeM3;
      grid.RegionPhysicsBuffer.RegionVolumes[PipeRegion] = PipeVolumeM3;

      // Clear the builder's ambient seed; the pipe in particular must start at true zero,
      // which is the condition under test.
      for (int g = 0; g < grid.GasCount; g++)
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, TankRegion)] = 0;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, PipeRegion)] = 0;
      }

      return manager;
    }
  }
}
