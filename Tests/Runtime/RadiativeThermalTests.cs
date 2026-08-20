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

    [Test]
    public void RadiativeThermalExchange_OperatesAgainstVacuumWithoutPressureThrottling()
    {
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 400f, pressureKpa: VacuumKpa))
      {
        // Set region 0 to hot (400 K) with low/zero gas pressure (or vacuum).
        // Set region 1 as sentinel (-1) or vacuum region at 0 K / 300 K.
        int regA = 0;
        int sentinel = grid.SentinelRegionIndex;

        // Configure face 0 to connect regA to sentinel (vacuum/outdoor environment).
        grid.RegionFaceBuffer.FaceRegionA[0] = regA;
        grid.RegionFaceBuffer.FaceRegionB[0] = sentinel;
        grid.RegionFaceBuffer.FaceType[0] = 3; // Topology/Holder face
        grid.RegionFaceBuffer.FaceThermalConductivity[0] = 0f; // No conduction
        grid.RegionFaceBuffer.FaceRadiativeConductivity[0] = 1.0f; // Emissivity epsilon = 1.0
        grid.RegionFaceBuffer.FaceSurfaceArea[0] = 4.0f; // 4 m^2 surface area

        grid.RegionPhysicsBuffer.TemperatureK[regA] = 400f;
        grid.RegionGasComposition.PressureKpa[regA] = 0.01f; // Near vacuum pressure inside radiator loop

        // Execute one step of thermal flux.
        manager.RegionDiffusion.DoThermalFlux(0.0666667f).Complete();

        float radFlux = grid.RegionFaceBuffer.FaceRadiativeFlux[0];
        float condFlux = grid.RegionFaceBuffer.FaceThermalFlux[0];

        // Stefan-Boltzmann: P = epsilon * sigma * A * (T_A^4 - T_B^4) * TimeStep
        // T_A = 400 K, T_B (sentinel) = 0 K or whatever sentinel temp is (0 if sentinel index has no temp or 0 in buffer).
        // With epsilon=1, A=4, T_A=400, sigma=5.670374419e-8, T_A^4 = 2.56e10.
        // Expected flux ~ 1 * 5.67e-8 * 4 * 2.56e10 * 0.0666667 ≈ 387.098 J per tick.
        Assert.Greater(radFlux, 300f, "Radiative flux should be positive and substantial against vacuum.");
        Assert.AreEqual(0f, condFlux, "Conductive flux should be zero when FaceThermalConductivity is zero.");

        float newTemp = grid.RegionPhysicsBuffer.TemperatureK[regA];
        Assert.Less(newTemp, 400f, "Radiator temperature should cool down after radiating heat to vacuum.");
      }
    }

    [Test]
    public void ConductiveThermalExchange_ThrottledByPressureEfficiencyAgainstVacuum()
    {
      AtmosphereGrid grid;
      using (var manager = TestSimulationHelper.CreateTwoRegionSim(out grid, tempK: 400f, pressureKpa: VacuumKpa))
      {
        int regA = 0;
        int sentinel = grid.SentinelRegionIndex;

        grid.RegionFaceBuffer.FaceRegionA[0] = regA;
        grid.RegionFaceBuffer.FaceRegionB[0] = sentinel;
        grid.RegionFaceBuffer.FaceType[0] = 3;
        grid.RegionFaceBuffer.FaceThermalConductivity[0] = 100f; // High thermal conductance
        grid.RegionFaceBuffer.FaceRadiativeConductivity[0] = 0f; // No radiation
        grid.RegionFaceBuffer.FaceSurfaceArea[0] = 4.0f;

        grid.RegionPhysicsBuffer.TemperatureK[regA] = 400f;
        grid.RegionGasComposition.PressureKpa[regA] = 0.01f; // Near vacuum

        manager.RegionDiffusion.DoThermalFlux(0.0666667f).Complete();

        float condFlux = grid.RegionFaceBuffer.FaceThermalFlux[0];
        // Conduction: K * (tA - tB) * dt * efficiency.
        // Because avgPressure is near zero, efficiency drops to floor (0.01).
        // 100 * 400 * 0.0666667 * 0.01 ≈ 26.66 J.
        Assert.Less(condFlux, 30f, "Conductive flux should be throttled down to the 1% efficiency floor when facing vacuum at low pressure.");
      }
    }
  }
}
