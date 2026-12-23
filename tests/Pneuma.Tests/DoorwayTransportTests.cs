using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.Simulation;
using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// An open door: the host carves the door cell into a detached dynamic region with an open-air face
  /// to each room. Gas must cross that doorway into the far room about as readily as it would through
  /// the same opening modelled as one static face.
  /// </summary>
  [TestFixture]
  public class DoorwayTransportTests
  {
    private const int N2 = 0, O2 = 1;
    private const int A = 0, B = 1;
    private const int DoorCell = 1;
    private const float TickSeconds = 4f / 60f;
    private const float RoomVolume = 25f;
    private const float TempK = 293.15f;

    /// <summary>Two half-cells of open air in series, as DoorwayRegionHandler emits.</summary>
    private const float OpenAirPermeability = 2.5f;
    private const float FaceArea = 2.5f;

    [Test]
    public void PressureDifference_EqualisesThroughDoorway_LikeAStaticOpening()
    {
      float viaStatic = PressureGapAfter(doorway: false, seconds: 5f);
      float viaDoorway = PressureGapAfter(doorway: true, seconds: 5f);
      TestContext.WriteLine($"Gap after 5 s: static {viaStatic:F3} kPa, doorway {viaDoorway:F3} kPa (start 20 kPa)");

      Assert.Less(viaStatic, 10f, "Control: a doorway-sized opening equalises two rooms within seconds");
      Assert.Less(viaDoorway, 10f, "The doorway region passes the flow on to the far room");
    }

    [Test]
    public void Tracer_DiffusesThroughDoorway_LikeAStaticOpening()
    {
      float viaStatic = TracerShareInBAfter(doorway: false, seconds: 120f);
      float viaDoorway = TracerShareInBAfter(doorway: true, seconds: 120f);
      TestContext.WriteLine($"O2 share reaching B after 120 s: static {viaStatic:P2}, doorway {viaDoorway:P2}");

      Assert.Greater(viaStatic, 0.01f, "Control: some oxygen diffuses through a static opening");
      Assert.Greater(viaDoorway, viaStatic * 0.5f, "and at least half as much through the doorway region");
    }

    /// <summary>Skipping gases absent from the map must not change a single bit of a doorway's transport.</summary>
    [TestCase(0f)]
    [TestCase(0.2f)]
    public void AbsentGasSkip_IsBitIdentical_ThroughDoorway(float o2InA)
    {
      var with = StateAfterDoorwayRun(useMask: true, o2InA);
      var without = StateAfterDoorwayRun(useMask: false, o2InA);
      Assert.That(with.moles, Is.EqualTo(without.moles));
      Assert.That(with.tempBits, Is.EqualTo(without.tempBits));
      Assert.That(with.moles, Has.Some.Not.EqualTo(with.start), "Control: gas moved during the run");
    }

    private static (long[] moles, int[] tempBits, long start) StateAfterDoorwayRun(bool useMask, float o2InA)
    {
      bool prev = RegionPhysics.UseGasPresentMask;
      RegionPhysics.UseGasPresentMask = useMask;
      try
      {
        using var manager = CreateSim(out var grid, doorway: true, pressureA: 121.325f, pressureB: 101.325f, o2InA: o2InA);
        long start = Gas(grid, N2, A);
        Run(manager, grid, OpenDoor(manager, grid), 10f);
        var temps = grid.RegionPhysicsBuffer.TemperatureK.ToArray();
        return (grid.RegionGasComposition.uMoles.ToArray(), System.Array.ConvertAll(temps, System.BitConverter.SingleToInt32Bits), start);
      }
      finally { RegionPhysics.UseGasPresentMask = prev; }
    }

    private static float PressureGapAfter(bool doorway, float seconds, int sealedWalls = 0)
    {
      using var manager = CreateSim(out var grid, doorway, pressureA: 121.325f, pressureB: 101.325f, o2InA: 0f,
          sealedWalls: sealedWalls);
      int dyn = doorway ? OpenDoor(manager, grid) : -1;
      Run(manager, grid, dyn, seconds);
      return grid.RegionGasComposition.PressureKpa[A] - grid.RegionGasComposition.PressureKpa[B];
    }

    private static float TracerShareInBAfter(bool doorway, float seconds, int sealedWalls = 0)
    {
      using var manager = CreateSim(out var grid, doorway, pressureA: 101.325f, pressureB: 101.325f, o2InA: 0.2f,
          sealedWalls: sealedWalls);
      long o2Total = Gas(grid, O2, A);
      int dyn = doorway ? OpenDoor(manager, grid) : -1;
      Run(manager, grid, dyn, seconds);
      return Gas(grid, O2, B) / (float)o2Total;
    }

    /// <summary>
    /// The rooms' walls, roof and floor pass no gas, so they must not dilute the flow budget of the
    /// one opening that does. Each sealed face used to count as an inflow sharing the destination's
    /// budget, so a doorway into an ordinary room (six to ten faces) ran several times slower than
    /// into a bare test region.
    /// </summary>
    [Test]
    public void SealedWalls_DoNotThrottleTheDoorway()
    {
      float bare = PressureGapAfter(doorway: true, seconds: 5f);
      float walled = PressureGapAfter(doorway: true, seconds: 5f, sealedWalls: 8);
      float bareTracer = TracerShareInBAfter(doorway: true, seconds: 60f);
      float walledTracer = TracerShareInBAfter(doorway: true, seconds: 60f, sealedWalls: 8);
      TestContext.WriteLine($"Gap after 5 s: bare {bare:F3} kPa, walled {walled:F3} kPa; tracer after 60 s: bare {bareTracer:P1}, walled {walledTracer:P1}");

      Assert.AreEqual(bare, walled, 0.5f, "Sealed walls leave the doorway's pressure-driven flow alone");
      Assert.AreEqual(bareTracer, walledTracer, 0.03f, "and its diffusion");
    }

    private static int OpenDoor(AtmosphereManager manager, AtmosphereGrid grid)
    {
      var faces = new NativeArray<DynamicFaceRequest>(2, Allocator.Temp);
      faces[0] = new DynamicFaceRequest { NeighborRegion = A, Permeability = OpenAirPermeability, SurfaceArea = FaceArea };
      faces[1] = new DynamicFaceRequest { NeighborRegion = B, Permeability = OpenAirPermeability, SurfaceArea = FaceArea };
      int dyn = manager.SplitDetachedRegion(DoorCell, A, 2.5f, faces);
      faces.Dispose();
      Assert.GreaterOrEqual(dyn, grid.DynamicRegionPoolStart, "The doorway region was created");
      return dyn;
    }

    private static void Run(AtmosphereManager manager, AtmosphereGrid grid, int dyn, float seconds)
    {
      int ticks = (int)math.round(seconds / TickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        // DoorwayRegionHandler refreshes this every tick so the open doorway is not merged away.
        if (dyn >= 0) grid.RegionStates.ActiveTicks[dyn] = 10;
        manager.Tick(TickSeconds);
      }
    }

    private static int Idx(AtmosphereGrid g, int gas, int r) => g.GetRegionUMoleIndex(gas, r);
    private static long Gas(AtmosphereGrid g, int gas, int r) => g.RegionGasComposition.uMoles[Idx(g, gas, r)];

    /// <summary>
    /// Cells 0 | 1 | 2: room A, the door cell (in no region while shut), room B. Without a doorway the
    /// rooms are joined by one static face with the doorway's series permeability.
    /// </summary>
    private static AtmosphereManager CreateSim(out AtmosphereGrid grid, bool doorway,
        float pressureA, float pressureB, float o2InA, int sealedWalls = 0)
    {
      var atoms = new List<AtomDefinition>
      {
        new AtomDefinition { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
        new AtomDefinition { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } }
      };
      var gases = new List<GasDefinition>
      {
        new GasDefinition { Id = N2, Name = "N2", ChemicalFormula = "N2", Properties = new GasProperties
          { MolarMass = 28.014f, CollisionDiameterAngstroms = 3.64f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.1f, MolarHeatCapacityCv = 29.1f - 8.314f } },
        new GasDefinition { Id = O2, Name = "O2", ChemicalFormula = "O2", Properties = new GasProperties
          { MolarMass = 31.999f, CollisionDiameterAngstroms = 3.46f, DiffusionConstant = 1f, MolarHeatCapacityCp = 29.4f, MolarHeatCapacityCv = 29.4f - 8.314f } }
      };

      const int cells = 3;
      var faces = new List<RegionFaceLink>();
      if (!doorway)
        faces.Add(new RegionFaceLink
        {
          RegionA = A, RegionB = B, FaceType = 0,
          TotalPermeability = OpenAirPermeability / 2f, TotalSurfaceArea = FaceArea, RegulatorKpa = -1f
        });

      var config = new SimulationConfig
      {
        MapWidth = cells, MapHeight = 1,
        Gases = gases.ToArray(),
        Ambient = new ExternalEnvironment
        {
          TemperatureK = TempK, TotalPressureKpa = 101.325f,
          GasProportions = new List<ExternalEnvironment.GasProportion>
          {
            new ExternalEnvironment.GasProportion("N2") { Proportion = 0.79f },
            new ExternalEnvironment.GasProportion("O2") { Proportion = 0.21f }
          }
        },
        CellData = new List<CellInitializationData>
        {
          new CellInitializationData { WorldIndex = 0, WorldPos = new WorldPos(0, 0), RegionIndex = A, CellProperties = StructuralProperties.Empty },
          new CellInitializationData { WorldIndex = 2, WorldPos = new WorldPos(2, 0), RegionIndex = B, CellProperties = StructuralProperties.Empty }
        },
        RegionData = new List<RegionInitializationData>
        {
          new RegionInitializationData { SimIndex = A, RoomID = 1, TemperatureK = TempK, RegionCells = new List<int> { 0 }, SettledCondensate = true, Floodable = true },
          new RegionInitializationData { SimIndex = B, RoomID = 2, TemperatureK = TempK, RegionCells = new List<int> { 2 }, SettledCondensate = true, Floodable = true }
        },
        RegionFaces = faces,
        RegionFaceCellPairOffsets = new List<int>(), RegionFaceCellPairCounts = new List<int>(),
        RegionFaceCellSimA = new List<int>(), RegionFaceCellSimB = new List<int>(),
        CellThermalConductivity = new float[cells],
        CellThermalCapacity = new float[cells],
        CellStructuralConductance = new float[cells],
        CellGasPermeability = new float[cells] { 1f, 1f, 1f },
        CellFlowArea = new float[cells] { 1f, 1f, 1f },
        CellMaxPressureDeltaKpa = new float[cells] { 100000f, 100000f, 100000f },
        CellMinColDia = new float[cells],
        CellMaxColDia = new float[cells] { 10f, 10f, 10f },
        CellPumpRate = new float[cells],
        CellFlowDirX = new sbyte[cells], CellFlowDirZ = new sbyte[cells],
        CellTopPermeability = new float[cells], CellTopConductivity = new float[cells],
        CellBottomPermeability = new float[cells], CellBottomConductivity = new float[cells],
        CellTopRadiativeConductivity = new float[cells], CellBottomRadiativeConductivity = new float[cells],
        CellTopCapacity = new float[cells], CellBottomCapacity = new float[cells],
        CellRadiativeConductivity = new float[cells],
        CellFlags = new byte[cells] { 0x08, 0x08, 0x08 },
        CellFaces = new List<FaceLink>(),
        LinkOffsets = new int[0], LinkCounts = new int[0], LinkStartWorldIndices = new int[0],
        LinkDirections = new int3[0]
      };
      // A real room is bounded by walls, a roof and a floor: faces to the outdoors that pass no gas.
      int sentinel = 2 + AtmosphereGrid.MaxDynRegions;
      for (int w = 0; w < sealedWalls; w++)
        foreach (int r in new[] { A, B })
          faces.Add(new RegionFaceLink
          {
            RegionA = r, RegionB = sentinel, FaceType = (byte)(w % 3),
            TotalPermeability = 0f, TotalSurfaceArea = 2.5f, RegulatorKpa = -1f
          });
      foreach (var face in faces)
      {
        config.RegionFaceCellPairOffsets.Add(config.RegionFaceCellSimA.Count);
        bool toSentinel = face.RegionB == sentinel;
        config.RegionFaceCellPairCounts.Add(toSentinel ? 0 : 1);
        if (toSentinel) continue;
        config.RegionFaceCellSimA.Add(face.RegionA);
        config.RegionFaceCellSimB.Add(face.RegionB);
      }

      var gasRegistry = new GasRegistry();
      var atomicRegistry = new AtomicRegistry();
      atomicRegistry.Initialize(atoms);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atomicRegistry.TotalAtomCount);
      gasRegistry.Initialize(gases, atomicRegistry, stoichiometry);

      grid = AtmosphereGridBuilder.RebuildSimulation(config, gasRegistry);
      var manager = new AtmosphereManager(grid);
      manager.Initialize(atoms, gases);

      for (int f = 0; f < faces.Count; f++)
        grid.RegionFaceBuffer.FaceGasPermeability[f] = faces[f].TotalPermeability;

      double perKpa = RoomVolume * 1000 / (8.314462618 * TempK) * 1e6; // µmol per kPa
      foreach (var (r, p) in new[] { (A, pressureA), (B, pressureB) })
      {
        grid.RegionPhysicsBuffer.RegionVolumes[r] = RoomVolume;
        for (int g = 0; g < grid.GasCount; g++)
          grid.RegionGasComposition.uMoles[Idx(grid, g, r)] = 0;
        long total = (long)(p * perKpa);
        long o2 = r == A ? (long)(total * o2InA) : 0;
        grid.RegionGasComposition.uMoles[Idx(grid, O2, r)] = o2;
        grid.RegionGasComposition.uMoles[Idx(grid, N2, r)] = total - o2;
        grid.RegionGasComposition.TotalUMoles[r] = total;
        grid.RecalculateRegionPressure(r);
        grid.RegionStates.ActiveTicks[r] = r == A ? 60 : 0;
        grid.RegionStates.IsActive[r] = r == A;
      }
      return manager;
    }
  }
}
