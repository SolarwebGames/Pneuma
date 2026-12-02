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
  /// Regression tests for three flow-integrity defects:
  /// 1. Mass conservation across active↔inactive region faces (flux deltas used to be
  ///    applied only for active regions while the other side's delta was discarded).
  /// 2. Check-valve faces passing composition diffusion against the pressure gradient
  ///    (a closed valve must pass nothing).
  /// 3. Pump work charging a ln(1.05) heat floor even for level/downhill pumping,
  ///    turning any circulating loop into a perpetual heater.
  /// </summary>
  [TestFixture]
  public class FlowIntegrityTests
  {
    private const int N2 = 0;
    private const int O2 = 1;

    private const int RegionA = 0;
    private const int RegionB = 1;

    private const float StartTempK = 293.15f;
    private const float GameTickSeconds = 4f / 60f;

    [Test]
    public void Diffusion_SourceRegionAsleep_ConservesTotalMass()
    {
      // A huge region drains into a small one through a tiny orifice. The per-tick
      // pressure change on the big side is below the activity dirty-threshold, so it
      // goes to sleep while the small side keeps receiving — the exact configuration
      // that used to create gas out of nothing when delta application was active-gated.
      var face = new RegionFaceLink
      {
        RegionA = RegionA,
        RegionB = RegionB,
        // FaceType 0 = wall. Not 1: roof/floor faces couple a region to the sentinel and have
        // their permeability and conductance re-derived from the per-cell CellTop*/CellBottom*
        // arrays by RecomputeDirtyFaceMetrics, which silently discards TotalPermeability and
        // TotalConductance set here. This face joins two interior regions, so it is a wall.
        FaceType = 0,
        TotalPermeability = 0.001f,
        TotalConductance = 0f,
        TotalSurfaceArea = 1f,
        FlowDirection = 0,
        MinCollisionDiameter = 0f,
        MaxCollisionDiameter = float.MaxValue
      };

      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, face, volumeA: 250f, volumeB: 6.1f))
      {
        const long bigN2 = 20_000_000_000L;   // ~195 kPa in 250 m³
        const long smallN2 = 250_000_000L;    // ~100 kPa in 6.1 m³
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)] = bigN2;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)] = smallN2;
        grid.RecalculateRegionPressure(RegionA);
        grid.RecalculateRegionPressure(RegionB);

        Run(manager, seconds: 100f);

        long a = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)];
        long b = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)];

        Assert.Greater(b, smallN2, "Gas should flow into the low-pressure region");
        Assert.AreEqual(bigN2 + smallN2, a + b,
            $"Total mass must be conserved exactly. A: {a}, B: {b}");
      }
    }

    [Test]
    public void CheckValve_AdversePressureGradient_PassesNothing()
    {
      // One-way face allowing only B→A (a tank's input port), but the tank (A) sits at
      // twice the pipe's pressure — the valve is shut. Composition diffusion used to
      // ignore the pressure gradient and ratchet B's oxygen into the pressurized tank.
      var face = new RegionFaceLink
      {
        RegionA = RegionA,
        RegionB = RegionB,
        // FaceType 0 = wall. Not 1: roof/floor faces couple a region to the sentinel and have
        // their permeability and conductance re-derived from the per-cell CellTop*/CellBottom*
        // arrays by RecomputeDirtyFaceMetrics, which silently discards TotalPermeability and
        // TotalConductance set here. This face joins two interior regions, so it is a wall.
        FaceType = 0,
        TotalPermeability = 0.5f,
        TotalConductance = 0f,
        TotalSurfaceArea = 1f,
        FlowDirection = -1, // B → A only
        MinCollisionDiameter = 0f,
        MaxCollisionDiameter = float.MaxValue
      };

      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, face, volumeA: 6.1f, volumeB: 6.1f))
      {
        const long tankN2 = 500_000_000L;   // ~200 kPa pure N2
        const long pipeO2 = 250_000_000L;   // ~100 kPa pure O2
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)] = tankN2;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, RegionB)] = pipeO2;
        grid.RecalculateRegionPressure(RegionA);
        grid.RecalculateRegionPressure(RegionB);

        Run(manager, seconds: 100f);

        long tankO2 = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, RegionA)];
        long tankN2After = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)];
        long pipeO2After = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, RegionB)];

        Assert.AreEqual(0L, tankO2, "No gas may diffuse through a closed check valve");
        Assert.AreEqual(tankN2, tankN2After, "The pressurized tank must not leak backwards either");
        Assert.AreEqual(pipeO2, pipeO2After, "The pipe side must be untouched");
      }
    }

    [Test]
    public void InputValve_BackPressureRegulator_StopsFillAtSetpoint()
    {
      // A one-way input face with a regulator acts as a back-pressure valve: the tank
      // fills from the pressurized source only until it reaches the setpoint, then the
      // valve shuts. This is the contract Kalyphos' holder input ports rely on.
      var face = new RegionFaceLink
      {
        RegionA = RegionA, // tank
        RegionB = RegionB, // pressurized source
        // FaceType 0 = wall. Not 1: roof/floor faces couple a region to the sentinel and have
        // their permeability and conductance re-derived from the per-cell CellTop*/CellBottom*
        // arrays by RecomputeDirtyFaceMetrics, which silently discards TotalPermeability and
        // TotalConductance set here. This face joins two interior regions, so it is a wall.
        FaceType = 0,
        TotalPermeability = 0.5f,
        TotalConductance = 0f,
        TotalSurfaceArea = 1f,
        FlowDirection = -1, // B → A only
        RegulatorKpa = 300f,
        MinCollisionDiameter = 0f,
        MaxCollisionDiameter = float.MaxValue
      };

      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, face, volumeA: 6.1f, volumeB: 250f))
      {
        const long tankN2 = 250_000_000L;      // ~100 kPa in 6.1 m³
        const long sourceN2 = 50_000_000_000L; // ~490 kPa in 250 m³
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)] = tankN2;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)] = sourceN2;
        grid.RecalculateRegionPressure(RegionA);
        grid.RecalculateRegionPressure(RegionB);

        Run(manager, seconds: 100f);

        float tankPressure = grid.RegionGasComposition.PressureKpa[RegionA];
        long a = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)];
        long b = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)];

        Assert.Greater(tankPressure, 290f,
            $"Tank should fill up to the regulator setpoint. Pressure: {tankPressure} kPa");
        Assert.LessOrEqual(tankPressure, 302f,
            $"Tank must not fill past the regulator setpoint. Pressure: {tankPressure} kPa");
        Assert.AreEqual(tankN2 + sourceN2, a + b,
            $"Total mass must be conserved exactly. A: {a}, B: {b}");
      }
    }

    [Test]
    public void ReliefValve_HoldSource_DrainsInletDownToSetpointOnly()
    {
      // A one-way face whose regulator holds its source side (RegulatorModes.HoldSource) is a relief /
      // back-pressure valve: an over-pressured inlet spills into the outlet until it is back at the
      // setpoint, and never below it, however low the outlet sits.
      var face = ReliefFace(setpointKpa: 300f);
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, face, volumeA: 6.1f, volumeB: 250f))
      {
        const long inletN2 = 1_000_000_000L;   // ~400 kPa in 6.1 m3
        const long outletN2 = 10_000_000_000L; // ~100 kPa in 250 m3
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)] = inletN2;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)] = outletN2;
        grid.RecalculateRegionPressure(RegionA);
        grid.RecalculateRegionPressure(RegionB);

        Run(manager, seconds: 100f);

        float inletKpa = grid.RegionGasComposition.PressureKpa[RegionA];
        long a = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)];
        long b = grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)];

        Assert.Less(inletKpa, 310f, $"The relief valve should bleed the inlet down to its setpoint. Inlet: {inletKpa} kPa");
        Assert.GreaterOrEqual(inletKpa, 298f, $"The relief valve must not drain the inlet below its setpoint. Inlet: {inletKpa} kPa");
        Assert.AreEqual(inletN2 + outletN2, a + b, "Total mass must be conserved exactly.");
      }
    }

    [Test]
    public void ReliefValve_HoldSource_StaysShutBelowSetpoint()
    {
      var face = ReliefFace(setpointKpa: 300f);
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, face, volumeA: 6.1f, volumeB: 250f))
      {
        const long inletN2 = 625_000_000L;     // ~250 kPa in 6.1 m3: below the setpoint
        const long outletN2 = 10_000_000_000L; // ~100 kPa in 250 m3
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)] = inletN2;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionB)] = outletN2;
        grid.RecalculateRegionPressure(RegionA);
        grid.RecalculateRegionPressure(RegionB);

        Run(manager, seconds: 100f);

        Assert.AreEqual(inletN2, grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, RegionA)],
            "Below its setpoint a relief valve passes nothing, even with a far lower outlet.");
      }
    }

    private static RegionFaceLink ReliefFace(float setpointKpa) => new RegionFaceLink
    {
      RegionA = RegionA, // inlet
      RegionB = RegionB, // outlet
      FaceType = 0,      // wall: see InputValve_BackPressureRegulator_StopsFillAtSetpoint
      TotalPermeability = 0.5f,
      TotalConductance = 0f,
      TotalSurfaceArea = 1f,
      FlowDirection = 1, // A -> B only
      RegulatorKpa = setpointKpa,
      RegulatorMode = RegulatorModes.HoldSource,
      MinCollisionDiameter = 0f,
      MaxCollisionDiameter = float.MaxValue
    };

    [Test]
    public void PumpWork_LevelOrDownhill_GeneratesNoHeat()
    {
      // maxPumpPressure must be a real pump head: CalculatePumpWorkJ returns 0 outright when it is
      // <= 0, which is how "this face has no pump" is expressed. Passing 0 here made the two
      // zero-work assertions below pass for the wrong reason and made the uphill one unsatisfiable.
      const float PumpHeadKpa = 200f;

      // Level pumping: no compression, no heat.
      Assert.AreEqual(0f, ThermalMath.CalculatePumpWorkJ(
          pDest: 100f, pSrc: 100f, tSrc: StartTempK,
          inflowUMoles: 1_000_000f, pumpRate: 1_000_000f, timeStep: 1f, maxPumpPressure: PumpHeadKpa));

      // Downhill pumping: destination below source, no compression work.
      Assert.AreEqual(0f, ThermalMath.CalculatePumpWorkJ(
          pDest: 100f, pSrc: 200f, tSrc: StartTempK,
          inflowUMoles: 1_000_000f, pumpRate: 1_000_000f, timeStep: 1f, maxPumpPressure: PumpHeadKpa));

      // Uphill pumping still charges real compression work.
      Assert.Greater(ThermalMath.CalculatePumpWorkJ(
          pDest: 200f, pSrc: 100f, tSrc: StartTempK,
          inflowUMoles: 1_000_000f, pumpRate: 1_000_000f, timeStep: 1f, maxPumpPressure: PumpHeadKpa), 0f);
    }

    private static void Run(AtmosphereManager manager, float seconds)
    {
      int ticks = (int)(seconds / GameTickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        manager.Tick(GameTickSeconds);
      }
    }

    private static AtmosphereManager CreateSim(out AtmosphereGrid grid, RegionFaceLink face, float volumeA, float volumeB)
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
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = RegionA, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 1, WorldPos = new WorldPos(1, 0), RegionIndex = RegionB, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = RegionA, RoomID = 1, TemperatureK = StartTempK, RegionCells = new List<int> { 0 } },
          new RegionInitializationData { SimIndex = RegionB, RoomID = 2, TemperatureK = StartTempK, RegionCells = new List<int> { 1 } }
        },
        RegionFaces = new List<RegionFaceLink> { face },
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

      grid.RegionPhysicsBuffer.RegionVolumes[RegionA] = volumeA;
      grid.RegionPhysicsBuffer.RegionVolumes[RegionB] = volumeB;

      // Start both regions empty of the builder's ambient seed; tests set compositions.
      for (int g = 0; g < grid.GasCount; g++)
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, RegionA)] = 0;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, RegionB)] = 0;
      }

      return manager;
    }
  }
}
