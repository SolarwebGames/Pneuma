using NUnit.Framework;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simulation;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class RadiativeThermalTests
  {
    /// <summary>
    /// Near-vacuum rather than exactly zero. ExternalEnvironment.Bake throws on a zero total
    /// pressure and AtmosphereGridBuilder.RebuildSimulation calls it unconditionally, so
    /// `pressureKpa: 0f` made both tests below error during setup instead of running. This value
    /// matches the Space environment def, which is the case these tests are actually about.
    /// </summary>
    private const float VacuumKpa = 0.0001f;
    // Heat flows on the game clock: expected joules carry ThermalMath.PhysicalSecondsPerSimSecond.
    private const float TimeStep = 0.0666667f;
    private const float StefanBoltzmann = 5.670374419e-8f;

    [Test]
    public void Radiation_LeavesFromShellTemperature_NotGas()
    {
      // Radiation leaves from surfaces. A hot shell with cold air radiates at the shell's temperature,
      // and the air is untouched until its film carries heat.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 2.7f, pressureKpa: VacuumKpa))
      {
        int regA = 0;
        int sentinel = grid.SentinelRegionIndex;
        RadiatingFace(grid, regA, sentinel, emissivity: 1f, area: 4f);

        TestSimulationHelper.PrimeRegionActivity(manager);

        var phys = grid.RegionPhysicsBuffer;
        phys.EnclosingThermalCapacity[regA] = 1e7f;
        phys.EnclosingTemperatureK[regA] = 400f;
        phys.TemperatureK[regA] = 250f;
        phys.TemperatureK[sentinel] = 2.7f;

        manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

        float radFlux = grid.RegionFaceBuffer.FaceRadiativeFlux[0];
        float expected = StefanBoltzmann * 4f * (Pow4(400f) - Pow4(2.7f)) * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;

        Assert.AreEqual(expected, radFlux, expected * 0.01f, "Radiative flux must follow the shell temperature.");
        Assert.AreEqual(250f, phys.TemperatureK[regA], "Radiation must not touch the gas while the region has a shell.");
        Assert.Less(phys.EnclosingTemperatureK[regA], 400f, "The shell must cool as it radiates.");
      }
    }

    [Test]
    public void Radiation_WithoutShell_FallsBackToGas()
    {
      // A region with no structure to speak of still has to put the heat somewhere: its gas.
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 400f, pressureKpa: VacuumKpa))
      {
        int regA = 0;
        int sentinel = grid.SentinelRegionIndex;
        RadiatingFace(grid, regA, sentinel, emissivity: 1f, area: 4f);

        TestSimulationHelper.PrimeRegionActivity(manager);

        var phys = grid.RegionPhysicsBuffer;
        phys.EnclosingThermalCapacity[regA] = 0f;
        phys.TemperatureK[regA] = 400f;
        // The sim is built at 400 K, which puts the sentinel at 400 K as well - radiating against a
        // sink at your own temperature is correctly zero. Space is the cold sink this test means.
        phys.TemperatureK[sentinel] = 2.7f;
        grid.RegionGasComposition.PressureKpa[regA] = 0.01f;

        manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

        Assert.Greater(grid.RegionFaceBuffer.FaceRadiativeFlux[0], 300f,
            "Radiative flux should be positive and substantial against vacuum.");
        Assert.Less(phys.TemperatureK[regA], 400f, "With no shell, the gas radiates and cools.");
      }
    }

    [Test]
    public void SolidConduction_RoofAgainstVacuum_IsZero()
    {
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 400f, pressureKpa: VacuumKpa))
      {
        int regA = 0;
        int sentinel = grid.SentinelRegionIndex;
        RadiatingFace(grid, regA, sentinel, emissivity: 0f, area: 4f);
        grid.RegionFaceBuffer.FaceThermalConductivity[0] = 100f;

        grid.RegionPhysicsBuffer.TemperatureK[regA] = 400f;
        grid.RegionGasComposition.PressureKpa[regA] = 0.01f;

        manager.RegionDiffusion.DoSolidThermalFlux(TimeStep).Complete();

        float condFlux = grid.RegionFaceBuffer.EnclosingFaceThermalFlux[0];
        Assert.Less(System.Math.Abs(condFlux), 0.1f,
            $"A roof has no gas outside it to conduct into against vacuum. Observed {condFlux} J.");
      }
    }

    private static void RadiatingFace(AtmosphereGrid grid, int regionA, int regionB, float emissivity, float area)
    {
      var faces = grid.RegionFaceBuffer;
      faces.FaceRegionA[0] = regionA;
      faces.FaceRegionB[0] = regionB;
      faces.FaceType[0] = ThermalMath.RoofFaceType;
      faces.FaceThermalConductivity[0] = 0f;
      faces.FaceRadiativeConductivity[0] = emissivity;
      faces.FaceSurfaceArea[0] = area;
      faces.FaceGasPermeability[0] = 0f;
    }

    private static float Pow4(float t) => t * t * t * t;
  }
}
