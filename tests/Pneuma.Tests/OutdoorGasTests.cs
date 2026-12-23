using System;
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
  /// Gas released outdoors: it drifts with the wind, spreads, thins out at a rate the conditions set,
  /// and every micromole of it can be accounted for.
  /// </summary>
  [TestFixture]
  public class OutdoorGasTests
  {
    private const int N2 = 0, O2 = 1, CO2 = 2, He = 3;
    private const int Size = 61;
    private const float Dt = 4f / 60f;
    private const int Barrier = 1, Simulated = 8, Outdoors = 32;

    private static readonly int Center = Cell(Size / 2, Size / 2);
    private static int Cell(int x, int z) => z * Size + x;

    /// <summary>
    /// Open ground with a one-cell room at <see cref="Center"/> whose only opening is the cell to its
    /// east, and optional extra solid cells.
    /// </summary>
    private sealed class Field : IDisposable
    {
      public readonly AtmosphereManager Manager;
      private readonly List<GasDefinition> gases;
      private readonly float ambientKpa;
      private readonly Func<int, bool> solid;
      public AtmosphereGrid Grid => Manager.State;
      public OutdoorGasSimulator Outdoor => Manager.OutdoorGas;

      public Field(float ambientKpa = 101.325f, float windX = 0f, Func<int, bool>? solid = null, Func<int, bool>? roofed = null, bool enabled = true)
      {
        this.ambientKpa = ambientKpa;
        this.solid = solid ?? (_ => false);
        var atoms = new List<AtomDefinition>
        {
          new() { Name = "Oxygen", Symbol = "O", AtomicNumber = 8, Properties = new AtomicProperties { AtomicMass_u = 15.999f } },
          new() { Name = "Nitrogen", Symbol = "N", AtomicNumber = 7, Properties = new AtomicProperties { AtomicMass_u = 14.007f } },
          new() { Name = "Carbon", Symbol = "C", AtomicNumber = 6, Properties = new AtomicProperties { AtomicMass_u = 12.011f } },
          new() { Name = "Helium", Symbol = "He", AtomicNumber = 2, Properties = new AtomicProperties { AtomicMass_u = 4.0026f } },
        };
        gases = new List<GasDefinition>
        {
          Gas(N2, "N2", 28.014f, 3.798f, 29.1f), Gas(O2, "O2", 31.999f, 3.467f, 29.4f),
          Gas(CO2, "CO2", 44.01f, 3.941f, 37.1f), Gas(He, "He", 4.0026f, 2.551f, 20.8f),
        };
        var registry = new GasRegistry();
        var atomRegistry = new AtomicRegistry();
        atomRegistry.Initialize(atoms);
        var stoichiometry = new GasStoichiometry();
        stoichiometry.Initialize(gases.Count, atomRegistry.TotalAtomCount);
        registry.Initialize(gases, atomRegistry, stoichiometry);

        Manager = new AtmosphereManager(AtmosphereGridBuilder.RebuildSimulation(Config(), registry));
        Manager.Initialize(atoms, gases);
        Outdoor.Enabled = enabled;
        Manager.WindVelocity = new float2(windX, 0f);
        for (int w = 0; w < Size * Size; w++)
        {
          Manager.WindMap.IsRoofed[w] = (byte)(w == Center || (roofed?.Invoke(w) ?? false) ? 1 : 0);
          Manager.WindMap.BlocksWind[w] = (byte)(this.solid(w) ? 1 : 0);
        }
        Manager.WindMap.MarkDirty();
      }

      private static GasDefinition Gas(int id, string formula, float mass, float diameter, float cp) => new()
      {
        Id = id, Name = formula, ChemicalFormula = formula,
        Properties = new GasProperties
        {
          MolarMass = mass, CollisionDiameterAngstroms = diameter, LJWellDepth_K = 100f, DiffusionConstant = 1f,
          MolarHeatCapacityCp = cp, MolarHeatCapacityCv = cp - 8.314f
        }
      };

      private SimulationConfig Config(bool withRoom = true)
      {
        int n = Size * Size;
        float[] F(float v) { var a = new float[n]; Array.Fill(a, v); return a; }
        var flags = new byte[n];
        var perm = F(1f);
        for (int w = 0; w < n; w++)
        {
          flags[w] = Outdoors;
          if (solid(w)) { flags[w] = Barrier; perm[w] = 0f; }
        }
        flags[Center] = Simulated;
        return new SimulationConfig
        {
          MapWidth = Size, MapHeight = Size, Gases = gases.ToArray(),
          Ambient = new ExternalEnvironment
          {
            TemperatureK = 293.15f, TotalPressureKpa = ambientKpa,
            GasProportions = new List<ExternalEnvironment.GasProportion> { new("N2") { Proportion = 0.79f }, new("O2") { Proportion = 0.21f } }
          },
          CellData = new List<CellInitializationData> { new() { WorldIndex = Center, WorldPos = new WorldPos(Size / 2, Size / 2), RegionIndex = 0, CellProperties = StructuralProperties.Empty } },
          RegionData = new List<RegionInitializationData> { new() { SimIndex = 0, RoomID = 1, TemperatureK = 293.15f, RegionCells = new List<int> { Center } } },
          RegionFaces = new List<RegionFaceLink> { new() { RegionA = 0, RegionB = 1 + AtmosphereGrid.MaxDynRegions, FaceType = 0, TotalPermeability = 2.5f, TotalSurfaceArea = 2.5f, OutdoorWorldIndex = Center + 1 } },
          RegionFaceCellPairOffsets = new List<int> { 0 }, RegionFaceCellPairCounts = new List<int> { 1 },
          RegionFaceCellSimA = new List<int> { 0 }, RegionFaceCellSimB = new List<int> { 1 },
          CellThermalConductivity = F(0f), CellThermalCapacity = F(0f), CellStructuralConductance = F(0f),
          CellGasPermeability = perm, CellFlowArea = F(2.5f), CellMaxPressureDeltaKpa = F(1000f),
          CellMinColDia = F(0f), CellMaxColDia = F(float.MaxValue), CellPumpRate = F(0f),
          CellFlowDirX = new sbyte[n], CellFlowDirZ = new sbyte[n], CellFlags = flags,
          CellTopPermeability = F(0f), CellTopConductivity = F(0f), CellBottomPermeability = F(0f), CellBottomConductivity = F(0f),
          CellTopRadiativeConductivity = F(0f), CellBottomRadiativeConductivity = F(0f),
          CellTopCapacity = F(0f), CellBottomCapacity = F(0f), CellRadiativeConductivity = F(0f),
          CellFaces = new List<FaceLink>(), LinkOffsets = new int[1], LinkCounts = new int[1],
          LinkStartWorldIndices = new int[0], LinkDirections = new int3[0]
        };
      }

      /// <summary>Replaces the grid as a topology change does.</summary>
      public void Rebuild()
      {
        Manager.AbsorbAllDynamicRegions(discardPendingSplits: true);
        var old = Manager.State;
        Manager.State = AtmosphereGridBuilder.RebuildSimulation(Config(), Manager.GasRegistry);
        old.Dispose();
        Manager.WindMap.OnGridRebuilt(Manager.State.RegionFaceBuffer.TotalFaceCount);
        Manager.Metabolism.InitializeDangerBuffers(Manager.State.RegionStride, Manager.State.Stride);
      }

      public void Seal() => Grid.RegionFaceBuffer.FaceGasPermeability[0] = 0f;

      public void Tick(int steps, int gas = -1, long uMolPerStep = 0, int at = -1)
      {
        for (int i = 0; i < steps; i++)
        {
          if (gas >= 0) Outdoor.Emit(at < 0 ? Center + 5 : at, gas, uMolPerStep, 293.15f);
          Manager.Tick(Dt);
        }
      }

      public int Region(int cell) => Grid.GridLookups.WorldToRegionIndex[cell];
      public bool HasPlume(int cell) => Grid.IsOutdoorRegion(Region(cell));
      public long UMol(int gas, int region) => Grid.RegionGasComposition.uMoles[Grid.GetRegionUMoleIndex(gas, region)];
      public double Fraction(int gas, int cell)
      {
        int r = Region(cell);
        double total = 0;
        for (int g = 0; g < Grid.GasCount; g++) total += UMol(g, r);
        return UMol(gas, r) / total;
      }

      public double Plume(int gas)
      {
        double sum = 0;
        for (int w = 0; w < Size * Size; w++) if (HasPlume(w)) sum += UMol(gas, Region(w));
        return sum;
      }

      public double MeanX(int gas)
      {
        double sum = 0, weight = 0;
        for (int w = 0; w < Size * Size; w++)
          if (HasPlume(w)) { sum += UMol(gas, Region(w)) * (double)(w % Size); weight += UMol(gas, Region(w)); }
        return sum / weight;
      }

      public void Dispose() => Manager.Dispose();
    }

    private const long Mol = 1_000_000L;

    [Test]
    public void SwitchedOff_ReleasedGasIsGone()
    {
      using var f = new Field(enabled: false);
      f.Seal();
      f.Tick(10, CO2, 20 * Mol);
      Assert.That(f.Outdoor.CellCount, Is.Zero);
      Assert.That(f.Grid.DynRegionCount, Is.Zero);
    }

    [Test]
    public void Release_StaysOutside_ThenDispersesCompletely()
    {
      using var f = new Field();
      f.Seal();
      f.Tick(30, CO2, 20 * Mol);
      Assert.That(f.Fraction(CO2, Center + 5), Is.GreaterThan(0.2), "The air at the leak must be thick with it.");
      Assert.That(f.HasPlume(Center + 7), "It must have spread past the leak.");
      double held = f.Plume(CO2);

      f.Tick(150);
      Assert.That(f.Plume(CO2), Is.GreaterThan(0).And.LessThan(held), "Ten seconds later some of it is still about.");

      f.Tick(4000);
      Assert.That(f.Outdoor.CellCount, Is.Zero, "In the end it is all gone,");
      Assert.That(f.Grid.DynRegionCount, Is.Zero, "and so are its regions.");
      Assert.That(f.Region(Center + 5), Is.EqualTo(f.Grid.SentinelRegionIndex));
    }

    [Test]
    public void EveryMicromoleIsInAPlumeOrInTheOpenAir()
    {
      using var f = new Field(windX: 8f);
      f.Seal();
      const int steps = 200;
      f.Tick(steps, CO2, 5 * Mol);
      double released = steps * 5.0 * Mol;
      Assert.That(f.Plume(CO2) + f.Outdoor.DispersedUMol[CO2], Is.EqualTo(released).Within(released * 1e-9));
      // Air that filled in from around is negative dispersal, so nitrogen balances too.
      Assert.That(f.Plume(N2) + f.Outdoor.DispersedUMol[N2], Is.EqualTo(0).Within(released * 1e-9));
    }

    [Test]
    public void EmissionIsBookedOnce_HoweverLongThePlumeLives()
    {
      using var f = new Field(windX: 4f);
      f.Seal();
      f.Tick(50, CO2, 10 * Mol);
      f.Tick(3000);
      var booked = new long[f.Grid.GasCount];
      f.Manager.DrainOutdoorFlux(booked);
      Assert.That(booked[CO2], Is.EqualTo(500 * Mol));
      Assert.That(booked[N2], Is.Zero, "Ambient air mixing through a plume is not the colony's emission.");
      Assert.That(booked[O2], Is.Zero);
    }

    [Test]
    public void Wind_CarriesThePlumeDownwind_AndClearsItSooner()
    {
      using var calm = new Field();
      using var windy = new Field(windX: 15f);
      foreach (var f in new[] { calm, windy }) { f.Seal(); f.Tick(60, CO2, 20 * Mol, Center - 10); }
      double source = (Center - 10) % Size;
      Assert.That(calm.MeanX(CO2), Is.EqualTo(source).Within(0.2), "No wind, no drift.");
      Assert.That(windy.MeanX(CO2), Is.GreaterThan(source + 2));
      Assert.That(windy.HasPlume(Center - 19), Is.False, "Nothing goes far upwind.");
      Assert.That(windy.Plume(CO2), Is.LessThan(calm.Plume(CO2) * 0.7));
    }

    [Test]
    public void HeavyGasHangsAbout_LightGasGoesUp()
    {
      double Left(int gas)
      {
        using var f = new Field();
        f.Seal();
        f.Tick(30, gas, 20 * Mol);
        f.Tick(75);
        return f.Plume(gas);
      }
      Assert.That(Left(CO2), Is.GreaterThan(Left(He) * 5));
    }

    [Test]
    public void ARoofOverheadHoldsGasIn()
    {
      double Left(bool roof)
      {
        // Under a 9x9 awning, walled on three sides.
        bool Wall(int w)
        {
          int dx = w % Size - (Size / 2 + 5), dz = Math.Abs(w / Size - Size / 2);
          return (dx == 5 && dz <= 5) || (dz == 5 && Math.Abs(dx) <= 5);
        }
        using var f = new Field(solid: Wall, roofed: w => roof && Math.Abs(w % Size - (Size / 2 + 5)) < 5 && Math.Abs(w / Size - Size / 2) < 5);
        f.Seal();
        f.Tick(30, He, 10 * Mol);
        f.Tick(150);
        return f.Plume(He);
      }
      Assert.That(Left(true), Is.GreaterThan(Left(false) * 1.3));
    }

    [Test]
    public void WallsStopIt()
    {
      using var f = new Field(windX: 10f, solid: w => w % Size == Size / 2 + 8);
      f.Seal();
      f.Tick(300, CO2, 30 * Mol);
      for (int z = 0; z < Size; z++)
        for (int x = Size / 2 + 8; x < Size; x++)
          Assert.That(f.HasPlume(Cell(x, z)), Is.False, $"({x},{z}) is behind the wall.");
    }

    [Test]
    public void BreathIsNotAPlume()
    {
      using var f = new Field();
      f.Seal();
      f.Tick(200, CO2, 17); // 0.25 mmol/s, a person
      Assert.That(f.Outdoor.CellCount, Is.Zero);
      var booked = new long[f.Grid.GasCount];
      f.Manager.DrainOutdoorFlux(booked);
      Assert.That(booked[CO2], Is.EqualTo(200 * 17), "Too thin to see still counts as emitted.");
    }

    [Test]
    public void InVacuum_NothingLingers()
    {
      using var f = new Field(ambientKpa: 0.001f);
      f.Seal();
      f.Tick(20, CO2, 50 * Mol);
      Assert.That(f.Outdoor.CellCount, Is.Zero);
    }

    [Test]
    public void ABurstTank_BlowsDown_WithoutRunawayPressure()
    {
      using var f = new Field();
      f.Seal();
      f.Outdoor.Emit(Center + 5, CO2, 20_000 * Mol, 293.15f);
      float peak = 0f;
      for (int i = 0; i < 60; i++)
      {
        f.Tick(1);
        for (int w = 0; w < Size * Size; w++)
          if (f.HasPlume(w)) peak = Math.Max(peak, f.Grid.RegionGasComposition.PressureKpa[f.Region(w)]);
      }
      Assert.That(peak, Is.LessThan(101.325f * 2f));
      Assert.That(f.Outdoor.CellCount, Is.GreaterThan(64));
      Assert.That(f.Plume(CO2), Is.GreaterThan(1000.0 * Mol));
    }

    [Test]
    public void TheCellLimitHolds()
    {
      using var f = new Field(windX: 3f);
      f.Seal();
      f.Outdoor.MaxCells = 60;
      f.Tick(400, CO2, 60 * Mol);
      Assert.That(f.Outdoor.CellCount, Is.InRange(20, 60));
      f.Tick(4000);
      Assert.That(f.Grid.DynRegionCount, Is.Zero);
    }

    [Test]
    public void ARoomLeak_BecomesThePlumeOutsideItsOpening()
    {
      using var f = new Field();
      int idx = f.Grid.GetRegionUMoleIndex(CO2, 0);
      f.Grid.RegionGasComposition.uMoles[idx] = 400 * Mol;
      f.Grid.RecalculateRegionPressure(0);
      f.Tick(10);
      Assert.That(f.HasPlume(Center + 1));
      Assert.That(f.Fraction(CO2, Center + 1), Is.GreaterThan(0.05));
      Assert.That(f.HasPlume(Center - 3), Is.False, "It comes out where the room is open, not through its walls.");
    }

    [Test]
    public void ACloudAtAnOpenDoor_DriftsIn_AndTheBooksBalance()
    {
      using var f = new Field();
      const int steps = 150;
      f.Tick(steps, CO2, 10 * Mol, Center + 1);
      Assert.That(f.Fraction(CO2, Center), Is.GreaterThan(f.Fraction(CO2, Center + 1) * 0.4), "The room breathes what stands outside it,");
      Assert.That(f.Fraction(CO2, Center), Is.LessThan(f.Fraction(CO2, Center + 1)), "and never more than that.");

      double inRoom = f.UMol(CO2, 0);
      double total = inRoom + f.Plume(CO2) + f.Outdoor.DispersedUMol[CO2];
      Assert.That(total, Is.EqualTo(steps * 10.0 * Mol).Within(steps * 50), "Float fluxes round by a few µmol a step at most.");

      var booked = new long[f.Grid.GasCount];
      f.Manager.DrainOutdoorFlux(booked);
      Assert.That(booked[CO2] + inRoom, Is.EqualTo(steps * 10.0 * Mol).Within(steps * 50));
    }

    [Test]
    public void ARebuildKeepsThePlume()
    {
      using var f = new Field(windX: 4f);
      f.Seal();
      f.Tick(60, CO2, 20 * Mol);
      double before = f.Plume(CO2);
      int cells = f.Outdoor.CellCount;
      f.Rebuild();
      f.Seal();
      f.Manager.OutdoorGas.RestorePending();
      Assert.That(f.Plume(CO2), Is.EqualTo(before));
      Assert.That(f.Grid.DynRegionCount, Is.EqualTo(cells));

      f.Tick(4000);
      var booked = new long[f.Grid.GasCount];
      f.Manager.DrainOutdoorFlux(booked);
      Assert.That(booked[CO2], Is.EqualTo(1200 * Mol), "Carrying it over is not emitting it again.");
      Assert.That(f.Grid.DynRegionCount, Is.Zero);
    }

    [Test]
    public void ARoomThatLosesItsRoof_ReleasesItsAirAsAPlume_AndIsBooked()
    {
      using var f = new Field();
      f.Seal();
      f.Outdoor.QueueRestore(new[] { new OutdoorGasRecord
      {
        WorldIndex = Center + 5, TemperatureK = 300f, GasUMoles = new[] { 60 * Mol, 20 * Mol, 20 * Mol, 0L }, IsNewRelease = true
      } });
      f.Tick(1);
      Assert.That(f.Fraction(CO2, Center + 5), Is.GreaterThan(0.1));
      f.Tick(4000);
      var booked = new long[f.Grid.GasCount];
      f.Manager.DrainOutdoorFlux(booked);
      Assert.That(booked, Is.EqualTo(new[] { 60 * Mol, 20 * Mol, 20 * Mol, 0L }));
      Assert.That(f.Grid.DynRegionCount, Is.Zero);
    }

    [Test]
    public void WallsClosingRoundAPlume_LeaveItInTheNewRoom()
    {
      using var f = new Field();
      f.Seal();
      long roomBefore = f.UMol(CO2, 0);
      f.Outdoor.QueueRestore(new[] { new OutdoorGasRecord
      {
        WorldIndex = Center, TemperatureK = 293.15f, GasUMoles = new[] { 60 * Mol, 20 * Mol, 24 * Mol, 0L }
      } });
      f.Outdoor.RestorePending();
      Assert.That(f.UMol(CO2, 0) - roomBefore, Is.EqualTo(24 * Mol));
      Assert.That(f.Region(Center), Is.Zero, "The cell stays the room's.");
    }

    [Test]
    public void ASaveCapturesThePlume_AndLeavesItAlone()
    {
      using var f = new Field();
      f.Seal();
      f.Tick(60, CO2, 20 * Mol);
      double before = f.Plume(CO2);
      f.Manager.AbsorbAllDynamicRegions();
      var saved = f.Outdoor.Capture();
      Assert.That(f.Plume(CO2), Is.EqualTo(before));

      using var loaded = new Field();
      loaded.Seal();
      loaded.Outdoor.QueueRestore(saved);
      Assert.That(loaded.Outdoor.Capture(), Has.Count.EqualTo(saved.Count), "Saving again before the first tick loses nothing.");
      loaded.Outdoor.RestorePending();
      Assert.That(loaded.Plume(CO2), Is.EqualTo(before));
    }

    [Test]
    public void ADoorwayOpeningInAPlume_TakesTheCell()
    {
      using var f = new Field();
      f.Seal();
      f.Tick(30, CO2, 20 * Mol, Center + 1);
      Assert.That(f.HasPlume(Center + 1));
      using var faces = new NativeArray<DynamicFaceRequest>(new[]
      {
        new DynamicFaceRequest { NeighborRegion = 0, Permeability = 2.5f, SurfaceArea = 2.5f }
      }, Allocator.Temp);
      int door = f.Manager.SplitDetachedRegion(Center + 1, 0, 1f, faces);
      Assert.That(door, Is.GreaterThanOrEqualTo(0));
      Assert.That(f.Region(Center + 1), Is.EqualTo(door));
      Assert.That(f.HasPlume(Center + 1), Is.False);
      f.Tick(20, CO2, 20 * Mol, Center + 2);
      Assert.That(f.Region(Center + 1), Is.EqualTo(door), "The plume flows around it.");
    }

    [Test]
    public void AnInjectionOutdoors_IsNotDropped()
    {
      using var f = new Field();
      f.Seal();
      f.Grid.Events.PendingInjections.Enqueue(new InjectionRequest { WorldIdx = Center + 5, GasId = CO2, AmountUMol = 30 * Mol, TemperatureK = 293.15f });
      f.Tick(1);
      Assert.That(f.HasPlume(Center + 5));
    }
  }
}
