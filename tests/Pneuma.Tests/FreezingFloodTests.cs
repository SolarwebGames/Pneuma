using NUnit.Framework;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simulation;
using Unity.Mathematics;
using static SolarWeb.Pneuma.Tests.FloodingTests;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Floodwater that freezes. Ice stays in the room as part of its contents: it takes its own
  /// (larger) volume from the gas, raises the surface, weighs on the floor like the water it came
  /// from, and never flows. Before ice had a volume, a frozen room read as empty: its air expanded
  /// into the room, and a breach or open door kept pouring in water that froze in turn.
  /// </summary>
  [TestFixture]
  public class FreezingFloodTests
  {
    private const float Fusion = 6010f;
    private const float IceMolarVolume = 1.965e-5f;
    private const float MeltK = 273.15f;
    private const float ColdK = 263.15f;

    private static long Ice(AtmosphereGrid g, int r) => g.SolidComposition.uMoles[Idx(g, H2O, r)];
    private static void Ice(AtmosphereGrid g, int r, long v) => g.SolidComposition.uMoles[Idx(g, H2O, r)] = v;

    private static float Level(AtmosphereGrid g, int r) =>
        LiquidMath.CondensedLevel(g.RegionPhysicsBuffer.LiquidVolumeM3[r], g.RegionPhysicsBuffer.SolidVolumeM3[r],
            g.RegionPhysicsBuffer.RegionVolumes[r]);

    private static AtmosphereManager Sim(out AtmosphereGrid grid, bool submerged = false, int sentinelFaces = 0,
        bool roomFace = false, float tempK = 283.15f) =>
        CreateSim(out grid, submerged, sentinelFaces, roomFace: roomFace, tempK: tempK,
            waterFusionJmol: Fusion, iceMolarVolume: IceMolarVolume);

    /// <summary>Runs with a chiller holding region <paramref name="r"/> at <paramref name="holdK"/>.</summary>
    private static void RunHeld(AtmosphereManager manager, AtmosphereGrid grid, int r, float holdK, float seconds)
    {
      int ticks = (int)math.round(seconds / TickSeconds);
      for (int i = 0; i < ticks; i++)
      {
        grid.RegionPhysicsBuffer.TemperatureK[r] = holdK;
        manager.Tick(TickSeconds);
      }
    }

    [Test]
    public void FloodedRoom_Freezes_ConservingWater_AndTheIceRises()
    {
      using var manager = Sim(out var grid);
      Water(grid, A, VolumeToUMol(10f));
      long total = Water(grid, A);
      Run(manager, 0.2f);
      float levelBefore = Level(grid, A);

      RunHeld(manager, grid, A, ColdK, 900f);

      Assert.Greater(Ice(grid, A), total * 0.95, $"The pool freezes. Ice {Ice(grid, A)} of {total}");
      Assert.AreEqual(total, Water(grid, A) + Ice(grid, A), "Not a micromole made or lost by freezing");
      float expected = levelBefore * IceMolarVolume / WaterMolarVolume;
      Assert.AreEqual(expected, Level(grid, A), 0.02f,
          $"Ice is 9% bigger than its water: level {levelBefore:F3} m -> {Level(grid, A):F3} m");
    }

    [Test]
    public void FrozenRoom_OnABreach_DoesNotDrawWaterWithoutLimit()
    {
      using var manager = Sim(out var grid, submerged: true, sentinelFaces: 1);
      RunHeld(manager, grid, A, ColdK, 600f);
      long at600 = Water(grid, A) + Ice(grid, A);
      RunHeld(manager, grid, A, ColdK, 300f);
      long at900 = Water(grid, A) + Ice(grid, A);

      float condensed = grid.RegionPhysicsBuffer.LiquidVolumeM3[A] + grid.RegionPhysicsBuffer.SolidVolumeM3[A];
      Assert.Greater(Ice(grid, A), 0L, "Sea water that comes in freezes");
      Assert.LessOrEqual(condensed, RoomVolume * 1.03f, $"The room holds no more than it can: {condensed:F2} m3");
      Assert.AreEqual(at600, at900, at600 * 0.01, "Once full of ice it stops taking water in");
    }

    [Test]
    public void SealedRoom_Freezing_SqueezesItsAir()
    {
      using var manager = Sim(out var grid);
      Water(grid, A, VolumeToUMol(18f)); // 72% full: 7 m3 of air
      Run(manager, 0.2f);
      float before = grid.RegionGasComposition.PressureKpa[A];

      RunHeld(manager, grid, A, ColdK, 900f);

      // Ice of 18 m3 of water is 19.6 m3, leaving 5.4 m3 of air: about 1.3x the pressure, less the
      // cooling from 283 K to 263 K.
      float after = grid.RegionGasComposition.PressureKpa[A];
      Assert.Greater(after, before * 1.15f, $"Expanding ice compresses the trapped air: {before:F1} -> {after:F1} kPa");
    }

    [Test]
    public void FrozenRoom_Warmed_MeltsAtTheMeltingPoint_AndTheLevelReturns()
    {
      using var manager = Sim(out var grid);
      Water(grid, A, VolumeToUMol(10f));
      long total = Water(grid, A);
      Run(manager, 0.2f);
      float liquidLevel = Level(grid, A);
      RunHeld(manager, grid, A, ColdK, 900f);
      Assert.Greater(Ice(grid, A), total / 2, "Precondition: mostly frozen");

      // A heater's pulse: the region starts well above freezing, and the ice drinks its heat.
      grid.RegionPhysicsBuffer.TemperatureK[A] = 290f;
      Run(manager, 5f);
      Assert.Greater(Ice(grid, A), 0L, "One pulse cannot melt it all");
      Assert.AreEqual(MeltK, grid.RegionPhysicsBuffer.TemperatureK[A], 1.0f,
          "While ice and water are both present the room sits at the melting point");

      RunHeld(manager, grid, A, 290f, 900f);
      Assert.AreEqual(0L, Ice(grid, A), "Kept warm, it melts completely");
      Assert.AreEqual(total, Water(grid, A), "and all the water is back");
      Assert.AreEqual(liquidLevel, Level(grid, A), 0.01f, "at the level it started");
    }

    [Test]
    public void IceFloatingInARoom_LevelsWithItsNeighbour_ByWeight()
    {
      using var manager = Sim(out var grid, roomFace: true, tempK: MeltK);
      long total = VolumeToUMol(10f);
      long ice = (long)(total * 0.4);
      Water(grid, A, total - ice);
      Ice(grid, A, ice);

      RunHeld(manager, grid, A, MeltK, 300f); // held at the melting point: nothing changes phase

      // Within a tick the room drifts a hair either side of the melting point, so a trace may change
      // phase; none of it may leave the room.
      Assert.AreEqual(ice, Ice(grid, A), total * 0.002, "Ice does not flow");
      Assert.AreEqual(0L, Ice(grid, B), "None reaches B");
      long massA = Water(grid, A) + Ice(grid, A);
      long massB = Water(grid, B) + Ice(grid, B);
      Assert.AreEqual(massA, massB, total * 0.03,
          $"Floors balance by weight: A holds {massA}, B {massB} micromoles of water and ice");
      Assert.Greater(Level(grid, A), Level(grid, B), "so A's surface stands higher, the ice being lighter than water");
    }
  }
}
