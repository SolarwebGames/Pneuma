using NUnit.Framework;
using SolarWeb.Pneuma.Jobs.Thermal;
using SolarWeb.Pneuma.MathA;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Operative temperature: what an occupant feels, the air and the surrounding surfaces weighted by
  /// convective against radiative coupling. In vacuum it is the surfaces, so a few residual moles
  /// flashed hot read as nothing; with no surfaces it is the air.
  /// </summary>
  [TestFixture]
  public class OperativeTemperatureTests
  {
    private const float AirCp = ThermalMath.StandardAirMolarCp;
    private const float OneAtmKpa = 101.325f;

    [Test]
    public void ConvectiveShare_IsZeroInVacuum_AboutHalfAtOneAtmosphere_AndRisesWithPressure()
    {
      Assert.That(ThermalMath.ConvectiveShare(0f, AirCp), Is.EqualTo(0f));
      Assert.That(ThermalMath.ConvectiveShare(OneAtmKpa, AirCp), Is.EqualTo(0.5f).Within(0.01f),
          "Indoor film 5 W/m²K against radiation 5 W/m²K.");

      float previous = -1f;
      foreach (float p in new[] { 0.001f, 0.1f, 1f, 6f, 30f, 101.325f, 300f })
      {
        float share = ThermalMath.ConvectiveShare(p, AirCp);
        Assert.That(share, Is.GreaterThan(previous), $"Share must rise with pressure ({p} kPa).");
        Assert.That(share, Is.InRange(0f, 1f));
        previous = share;
      }
    }

    [Test]
    public void Operative_InVacuum_IsTheSurfaces()
    {
      float mrt = ThermalMath.MeanRadiantTemperatureK(290f, 1e5f, 10f, 290f, 1e4f, 50f);
      Assert.That(ThermalMath.OperativeTemperatureK(650f, 0f, AirCp, mrt), Is.EqualTo(290f).Within(1e-3f),
          "Residual gas flashed hot in a vented chamber is not what an occupant feels.");
    }

    [Test]
    public void Operative_WithNoSurfaces_IsTheAir()
    {
      float mrt = ThermalMath.MeanRadiantTemperatureK(200f, 0f, 10f, 200f, 0.5f, 50f);
      Assert.That(float.IsNaN(mrt), Is.True, "Nodes lighter than MinShellCapacityJK are no surface.");
      Assert.That(ThermalMath.OperativeTemperatureK(300f, OneAtmKpa, AirCp, mrt), Is.EqualTo(300f));
    }

    [Test]
    public void Operative_AtOneAtmosphere_IsMidwayBetweenAirAndSurfaces()
    {
      float mrt = ThermalMath.MeanRadiantTemperatureK(280f, 1e5f, 1f, 280f, 1e5f, 1f);
      Assert.That(ThermalMath.OperativeTemperatureK(300f, OneAtmKpa, AirCp, mrt), Is.EqualTo(290f).Within(0.2f));
    }

    [Test]
    public void MeanRadiant_WeightsSurfacesByConductance()
    {
      // Shell 3x the exposed area of the furnishings.
      float mrt = ThermalMath.MeanRadiantTemperatureK(280f, 1e5f, 30f, 300f, 1e5f, 10f);
      Assert.That(mrt, Is.EqualTo(285f).Within(1e-3f));
    }

    [Test]
    public void Job_FillsEverySlot_AndLeavesTheSentinelAtAmbient()
    {
      const int n = 3;     // 0: vented chamber, 1: room at 1 atm, 2: sentinel
      using var t = Arr(650f, 300f, 200f);
      using var p = Arr(0f, OneAtmKpa, 0f);
      using var cp = Arr(AirCp, AirCp, AirCp);
      using var shellT = Arr(290f, 280f, 999f);
      using var shellC = Arr(1e5f, 1e5f, 1e5f);
      using var shellG = Arr(10f, 1f, 10f);
      using var massT = Arr(290f, 280f, 999f);
      using var massC = Arr(1e4f, 1e5f, 1e5f);
      using var massG = Arr(50f, 1f, 10f);
      using var op = new NativeArray<float>(n, Allocator.Temp);

      var job = new ComputeOperativeTemperature
      {
        TemperatureK = t, PressureKpa = p, MixtureMolarCp = cp,
        EnclosingTemperatureK = shellT, EnclosingThermalCapacity = shellC, EnclosingThermalConductance = shellG,
        InternalMassTemperatureK = massT, InternalMassThermalCapacity = massC, InternalMassThermalConductance = massG,
        SentinelIndex = 2, OperativeTemperatureK = op,
      };
      for (int i = 0; i < n; i++) job.Execute(i);

      Assert.That(op[0], Is.EqualTo(290f).Within(1e-3f), "Vented chamber reads its walls.");
      Assert.That(op[1], Is.EqualTo(290f).Within(0.2f), "One atmosphere: midway.");
      Assert.That(op[2], Is.EqualTo(200f), "The sentinel is the outdoors at ambient.");
    }

    private static NativeArray<float> Arr(params float[] v)
    {
      var a = new NativeArray<float>(v.Length, Allocator.Temp);
      for (int i = 0; i < v.Length; i++) a[i] = v[i];
      return a;
    }
  }
}
