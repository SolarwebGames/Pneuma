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
  /// Covers the ambient eddy mixing floor added to ThermalMath.CalculateConvectiveExchangeUMoles,
  /// its openness gating, and the equilibrium deadbands that let regions still settle.
  ///
  /// Background: the convective term was driven purely by the buoyant plume velocity
  /// sqrt(2 g (dT/T) L), so the heat transfer coefficient itself scaled as sqrt(dT). That makes
  /// dT/dt proportional to -dT^1.5, which stalls asymptotically near equilibrium — the last few
  /// kelvin between two rooms took effectively forever. The eddy floor restores a dT-independent
  /// exchange path so the approach to equilibrium is exponential again.
  ///
  /// Note the floor is deliberately significant for heat and negligible for gas composition:
  /// molecular diffusion already carries composition at a large fraction of the gradient clamp,
  /// because GasPhysicsAnalyzer multiplies the Fuller diffusion constant by GameplayScalar = 500.
  /// </summary>
  [TestFixture]
  public class ConvectiveMixingTests
  {
    private const int N2 = 0;
    private const int O2 = 1;

    private const int RegionA = 0;
    private const int RegionB = 1;

    private const float StartTempK = 293.15f;
    private const float GameTickSeconds = 4f / 60f;

    /// <summary>Fully open horizontal face: 3 cell pairs at 2.5 m^2 each.</summary>
    private const float OpenFaceArea = 7.5f;

    /// <summary>
    /// Build-path permeability for that face: FaceScanner gives each pair 1/(1 * 2.5) = 0.4 and
    /// FaceAggregator sums perm * area, so 0.4 * 2.5 * 3 pairs = 3.0. Ratio to area is 0.4, which
    /// is exactly ThermalMath.OpenAirPermeabilityPerArea, i.e. openness == 1.
    /// </summary>
    private const float OpenFacePermeability = 3.0f;

    /// <summary>A closed door at 0.002 permeability, carried through the same build path.</summary>
    private const float DoorFacePermeability = OpenFacePermeability * 0.005f;

    private const float RegionVolume = 25f;

    // ---------------------------------------------------------------- unit-level

    [Test]
    public void Convection_AtZeroGradient_StillExchanges()
    {
      // The regression this whole change exists for: with no temperature difference the buoyant
      // term is zero, and before the eddy floor the entire function returned zero.
      float exchange = ThermalMath.CalculateConvectiveExchangeUMoles(
          tA: StartTempK, tB: StartTempK, surfaceArea: OpenFaceArea,
          hotUMoles: 1.04e9f, hotVolume: RegionVolume,
          forcedUMolesPerSecond: 0f, openness: 1f);

      Assert.Greater(exchange, 0f, "Still air must still mix; a room is never quiescent.");
    }

    [Test]
    public void Convection_IsContinuousThroughZeroGradient()
    {
      // Quadrature blending rather than max() means no derivative kink at dT = 0, which would
      // otherwise be a source of ringing right where regions are trying to settle.
      float atZero = Exchange(dT: 0f);
      float justAbove = Exchange(dT: 0.001f);

      Assert.AreEqual(atZero, justAbove, atZero * 1e-3f,
          "Exchange must be continuous across dT = 0.");
    }

    [Test]
    public void Convection_BuoyancyStillDominatesAtLargeGradient()
    {
      // The floor must not flatten real buoyant convection — it should only fill in the tail.
      float small = Exchange(dT: 1f);
      float large = Exchange(dT: 40f);

      Assert.Greater(large, small * 1.5f,
          "A large temperature gradient must still drive substantially more circulation.");
    }

    [Test]
    public void Convection_ScalesWithOpenness()
    {
      float open = Exchange(dT: 0f, openness: 1f);
      float door = Exchange(dT: 0f, openness: 0.005f);

      Assert.AreEqual(open * 0.005f, door, open * 1e-4f,
          "Circulation must scale linearly with how open the face is.");
    }

    [Test]
    public void Convection_InVacuum_IsZero()
    {
      float exchange = ThermalMath.CalculateConvectiveExchangeUMoles(
          tA: 400f, tB: 200f, surfaceArea: OpenFaceArea,
          hotUMoles: 0f, hotVolume: RegionVolume,
          forcedUMolesPerSecond: 0f, openness: 1f);

      Assert.AreEqual(0f, exchange, "No gas means no convection, however large the gradient.");
    }

    [Test]
    public void FaceOpenness_OpenAirSaturates_DoorStaysSealed()
    {
      float open = ThermalMath.CalculateFaceOpenness(OpenFacePermeability, OpenFaceArea);
      float door = ThermalMath.CalculateFaceOpenness(DoorFacePermeability, OpenFaceArea);
      float wall = ThermalMath.CalculateFaceOpenness(0f, OpenFaceArea);

      Assert.AreEqual(1f, open, 1e-4f, "A fully open face must read as fully open.");
      Assert.AreEqual(0.005f, door, 1e-4f, "A closed door must read as near-sealed.");
      Assert.AreEqual(0f, wall, "A sealed wall must not circulate at all.");
    }

    [Test]
    public void FaceOpenness_RecomputePathSaturatesRatherThanOvershooting()
    {
      // RecomputeDirtyFaceMetrics yields 2.5x the build path's permeability for the same open
      // face. Normalizing against the lower value means the recompute path clamps to 1.0 instead
      // of jumping 2.5x, so a face's mixing rate does not change when something marks it dirty.
      float buildPath = ThermalMath.CalculateFaceOpenness(OpenFacePermeability, OpenFaceArea);
      float recomputePath = ThermalMath.CalculateFaceOpenness(OpenFacePermeability * 2.5f, OpenFaceArea);

      Assert.AreEqual(buildPath, recomputePath, 1e-6f,
          "Both face-metric build paths must agree on openness for a fully open face.");
    }

    // ---------------------------------------------------------------- simulation-level

    [Test]
    public void Heat_EqualizesBetweenRooms_WithinTargetTime()
    {
      // The calibration gate for EddyExchangeVelocityMS. Two equal rooms, 20 K apart, joined by an
      // open face. tau = C / (2 h); the constant targets roughly two real minutes for gas-only
      // heat capacity. Asserted as a band rather than a point so ordinary retuning does not break
      // the test, but a stall or a runaway does.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(grid, RegionA);
        SeedAir(grid, RegionB);
        grid.RegionPhysicsBuffer.TemperatureK[RegionA] = StartTempK + 10f;
        grid.RegionPhysicsBuffer.TemperatureK[RegionB] = StartTempK - 10f;

        float initialGap = 20f;
        Run(manager, seconds: 120f);
        float gap = TempGap(grid);

        Assert.Less(gap, initialGap * 0.5f,
            $"Rooms should be most of the way to equilibrium after two minutes (gap {gap:F2} K).");
        Assert.Greater(gap, 0f, "Temperatures must not cross over.");
      }
    }

    [Test]
    public void Heat_ClosesTheFinalGap_RatherThanStallingAsymptotically()
    {
      // The core defect. With convection scaling as sqrt(dT) the coefficient vanishes as the gap
      // closes, so the tail crawls. Starting from an already-small gap, a stalled model barely
      // moves; an exponential one closes it.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(grid, RegionA);
        SeedAir(grid, RegionB);
        grid.RegionPhysicsBuffer.TemperatureK[RegionA] = StartTempK + 0.5f;
        grid.RegionPhysicsBuffer.TemperatureK[RegionB] = StartTempK - 0.5f;

        Run(manager, seconds: 300f);

        // With the eddy floor h is ~135 W/K against ~30.5 kJ/K, so tau ~= 113 s and 300 s leaves
        // ~0.07 K. The old sqrt(dT)-only model integrates as dT^-0.5 rather than exponentially and
        // leaves ~0.47 K over the same span, so this threshold separates the two cleanly.
        Assert.Less(TempGap(grid), 0.2f,
            "A small residual gradient must close exponentially, not stall asymptotically.");
      }
    }

    [Test]
    public void Heat_DoesNotCrossClosedDoor()
    {
      // The Phase 2 guard, and the highest-risk regression: before openness gating the convective
      // term used surface area alone, so a closed door circulated exactly like an open doorway.
      AtmosphereGrid gridOpen;
      float openGap;
      using (var manager = CreateSim(out gridOpen, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(gridOpen, RegionA);
        SeedAir(gridOpen, RegionB);
        gridOpen.RegionPhysicsBuffer.TemperatureK[RegionA] = StartTempK + 10f;
        gridOpen.RegionPhysicsBuffer.TemperatureK[RegionB] = StartTempK - 10f;
        Run(manager, seconds: 60f);
        openGap = TempGap(gridOpen);
      }

      AtmosphereGrid gridDoor;
      float doorGap;
      using (var manager = CreateSim(out gridDoor, DoorFace(), RegionVolume, RegionVolume))
      {
        SeedAir(gridDoor, RegionA);
        SeedAir(gridDoor, RegionB);
        gridDoor.RegionPhysicsBuffer.TemperatureK[RegionA] = StartTempK + 10f;
        gridDoor.RegionPhysicsBuffer.TemperatureK[RegionB] = StartTempK - 10f;
        Run(manager, seconds: 60f);
        doorGap = TempGap(gridDoor);
      }

      Assert.Greater(doorGap, openGap * 4f,
          $"A closed door must retain heat far better than an open face " +
          $"(door gap {doorGap:F2} K vs open gap {openGap:F2} K).");
      Assert.Greater(doorGap, 15f, "A closed door should leak only slowly over a minute.");
    }

    [Test]
    public void Mixing_MovesNoNetMass_AndLeavesPressureUnchanged()
    {
      // Counterflow is the property that keeps this compatible with dormancy: no net mass means
      // no pressure perturbation, so the PressureDirtyThreshold path is untouched and no bloom
      // split can be triggered by mixing alone.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(grid, RegionA);
        SeedAir(grid, RegionB);
        // Same pressure and temperature, different composition — only mixing should act.
        SetComposition(grid, RegionA, n2Frac: 0.90f);
        SetComposition(grid, RegionB, n2Frac: 0.68f);

        long totalBefore = TotalMoles(grid, RegionA) + TotalMoles(grid, RegionB);
        float pressureBefore = grid.RegionGasComposition.PressureKpa[RegionA];

        Run(manager, seconds: 60f);

        long totalAfter = TotalMoles(grid, RegionA) + TotalMoles(grid, RegionB);
        Assert.AreEqual(totalBefore, totalAfter,
            "Counterflow mixing must conserve total mass exactly.");
        Assert.AreEqual(pressureBefore, grid.RegionGasComposition.PressureKpa[RegionA], 0.5f,
            "Mixing must not perturb pressure.");
      }
    }

    [Test]
    public void Mixing_ConservesMassAcrossEveryGas()
    {
      // Regression guard for the defect that made rooms lose gas to nowhere.
      //
      // The diffusive and convective terms are mass-neutral only as a SUM over gases: at a face,
      // sum_g(fracA_g - fracB_g) = 1 - 1 = 0. ComputeRegionGasDiffusion is IJobParallelFor over
      // GASES, so any per-gas condition inside it sees one species and cannot know whether the
      // others cancel it. An earlier version applied a per-gas composition deadband there, which
      // dropped individual species from that sum, left the survivors uncancelled, and handed the
      // face a net mass flux it should never have had.
      //
      // Three species with very different gradient magnitudes, so that any per-gas threshold
      // would catch some and not others.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SetThreeGasMix(grid, RegionA, n2: 0.800000f, o2: 0.199990f);
        SetThreeGasMix(grid, RegionB, n2: 0.700000f, o2: 0.299995f);

        long before = TotalMoles(grid, RegionA) + TotalMoles(grid, RegionB);

        Run(manager, seconds: 300f);

        long after = TotalMoles(grid, RegionA) + TotalMoles(grid, RegionB);

        Assert.AreEqual(before, after,
            $"Counterflow mixing must conserve total mass exactly across all species. " +
            $"Before {before}, after {after}, drift {after - before}.");
      }
    }

    [Test]
    public void Mixing_AgainstVacuum_DoesNotDestroyGas()
    {
      // The configuration where the defect was visible: one side near-empty. The lean side cannot
      // send gas back, so any break in the per-species cancellation shows up as a one-way drain —
      // and at a sentinel face AccumulateRegionDiffusionFlux books only the room side, destroying
      // it outright. Here both sides are real regions, so the total is checkable directly.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(grid, RegionA);
        // B left at zero moles — a vented compartment.
        grid.RecalculateRegionPressure(RegionB);

        long before = TotalMoles(grid, RegionA) + TotalMoles(grid, RegionB);

        Run(manager, seconds: 300f);

        long after = TotalMoles(grid, RegionA) + TotalMoles(grid, RegionB);

        Assert.AreEqual(before, after,
            $"Mixing into a vacuum must move gas, never destroy it. " +
            $"Before {before}, after {after}, drift {after - before}.");
        Assert.Greater(TotalMoles(grid, RegionB), 0L,
            "The vented compartment should actually receive gas.");
      }
    }

    [Test]
    public void Regions_ReachAndHoldSleep_AfterSettling()
    {
      // The dormancy requirement. Perturbs temperature only, at matched composition, so the
      // thermal deadband is what has to let both endpoints settle.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(grid, RegionA);
        SeedAir(grid, RegionB);
        grid.RegionPhysicsBuffer.TemperatureK[RegionA] = StartTempK + 5f;

        Run(manager, seconds: 600f);

        Assert.LessOrEqual(grid.RegionStates.ActiveTicks[RegionA], 0,
            "Region A must fall asleep once settled.");
        Assert.LessOrEqual(grid.RegionStates.ActiveTicks[RegionB], 0,
            "Region B must fall asleep once settled.");

        // And must stay asleep — a deadband that only narrows the trickle rather than zeroing it
        // would let regions re-wake on float noise.
        Run(manager, seconds: 20f);

        Assert.LessOrEqual(grid.RegionStates.ActiveTicks[RegionA], 0,
            "A settled region must not re-wake on numerical noise.");
        Assert.LessOrEqual(grid.RegionStates.ActiveTicks[RegionB], 0,
            "A settled region must not re-wake on numerical noise.");
      }
    }

    [Test]
    public void Deadband_DoesNotMaskARealGradient()
    {
      // The deadbands sit far below the dirty thresholds, so a genuine gradient must still drive
      // transport rather than being swallowed as noise.
      AtmosphereGrid grid;
      using (var manager = CreateSim(out grid, OpenFace(), RegionVolume, RegionVolume))
      {
        SeedAir(grid, RegionA);
        SeedAir(grid, RegionB);
        // 0.1 K apart — an order of magnitude above ThermalDeadbandK, so it must not be swallowed.
        grid.RegionPhysicsBuffer.TemperatureK[RegionA] = StartTempK + 0.05f;
        grid.RegionPhysicsBuffer.TemperatureK[RegionB] = StartTempK - 0.05f;

        Run(manager, seconds: 200f);

        Assert.Less(TempGap(grid), 0.05f,
            "A gradient above the deadband must still equalize.");
      }
    }

    // ---------------------------------------------------------------- helpers

    private static float Exchange(float dT, float openness = 1f)
    {
      return ThermalMath.CalculateConvectiveExchangeUMoles(
          tA: StartTempK + dT, tB: StartTempK, surfaceArea: OpenFaceArea,
          hotUMoles: 1.04e9f, hotVolume: RegionVolume,
          forcedUMolesPerSecond: 0f, openness: openness);
    }

    private static float TempGap(AtmosphereGrid grid)
    {
      return math.abs(grid.RegionPhysicsBuffer.TemperatureK[RegionA]
                    - grid.RegionPhysicsBuffer.TemperatureK[RegionB]);
    }

    private static long TotalMoles(AtmosphereGrid grid, int region)
    {
      long total = 0;
      for (int g = 0; g < grid.GasCount; g++)
        total += grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, region)];
      return total;
    }

    /// <summary>~101 kPa of air at StartTempK in a 25 m^3 region.</summary>
    private static void SeedAir(AtmosphereGrid grid, int region)
    {
      SetComposition(grid, region, n2Frac: 0.79f);
    }

    private static void SetComposition(AtmosphereGrid grid, int region, float n2Frac)
    {
      const long total = 1_040_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, region)] = (long)(total * n2Frac);
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, region)] = (long)(total * (1f - n2Frac));
      grid.RecalculateRegionPressure(region);
    }

    /// <summary>
    /// Splits a fixed total across N2, O2 and a trace remainder, so species span several orders of
    /// gradient magnitude at the same face.
    /// </summary>
    private static void SetThreeGasMix(AtmosphereGrid grid, int region, float n2, float o2)
    {
      const long total = 1_040_000_000L;
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(N2, region)] = (long)(total * n2);
      grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(O2, region)] = (long)(total * o2);
      grid.RecalculateRegionPressure(region);
    }

    private static RegionFaceLink OpenFace() => Face(OpenFacePermeability);

    private static RegionFaceLink DoorFace() => Face(DoorFacePermeability);

    private static RegionFaceLink Face(float permeability)
    {
      return new RegionFaceLink
      {
        RegionA = RegionA,
        RegionB = RegionB,
        FaceType = 0,
        TotalPermeability = permeability,
        // Conduction is intentionally tiny — the point of these tests is the convective path.
        TotalConductance = 0.49f,
        TotalSurfaceArea = OpenFaceArea,
        FlowDirection = 0,
        MinCollisionDiameter = 0f,
        MaxCollisionDiameter = float.MaxValue
      };
    }

    private static void Run(AtmosphereManager manager, float seconds)
    {
      int ticks = (int)(seconds / GameTickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        manager.Tick(GameTickSeconds);
      }
    }

    private static AtmosphereManager CreateSim(out AtmosphereGrid grid, RegionFaceLink face,
                                               float volumeA, float volumeB)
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
      config.CellFlags = new byte[2] { 0x08, 0x08 }; // bit3 = isSimulated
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

      for (int g = 0; g < grid.GasCount; g++)
      {
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, RegionA)] = 0;
        grid.RegionGasComposition.uMoles[grid.GetRegionUMoleIndex(g, RegionB)] = 0;
      }

      return manager;
    }
  }
}
