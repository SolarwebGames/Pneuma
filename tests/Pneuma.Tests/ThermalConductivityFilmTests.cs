using NUnit.Framework;
using SolarWeb.Pneuma.Jobs.Thermal;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simd;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  [TestFixture]
  public class ThermalConductivityFilmTests
  {
    private const float OneAtmKpa = 101.325f;
    private const float AirCp = ThermalMath.StandardAirMolarCp;
    private const float AirK = ThermalMath.StandardAirThermalConductivity;

    [Test]
    public void FilmGasFactor_MatchesAirAtStandardProperties()
    {
      float pOnly = ThermalMath.FilmPressureFactor(OneAtmKpa);
      float withAir = ThermalMath.FilmGasFactor(OneAtmKpa, AirCp, AirK);
      Assert.That(withAir, Is.EqualTo(pOnly).Within(1e-4f));
    }

    [Test]
    public void FilmGasFactor_HeliumBoosts_AndHeavyNoblesInsulate()
    {
      float air = ThermalMath.FilmGasFactor(OneAtmKpa, AirCp, AirK);
      float he = ThermalMath.FilmGasFactor(OneAtmKpa, 20.79f, 0.145f);
      float ar = ThermalMath.FilmGasFactor(OneAtmKpa, 20.79f, 0.016f);
      float kr = ThermalMath.FilmGasFactor(OneAtmKpa, 20.79f, 0.0088f);
      float xe = ThermalMath.FilmGasFactor(OneAtmKpa, 20.79f, 0.0052f);

      Assert.That(he, Is.GreaterThan(air * 3.0f), "Helium should boost surface-film transfer >3x over air.");
      Assert.That(ar, Is.LessThan(air), "Argon should insulate relative to air.");
      Assert.That(kr, Is.LessThan(ar), "Krypton should insulate more strongly than Argon.");
      Assert.That(xe, Is.LessThan(kr), "Xenon should insulate more strongly than Krypton.");
      Assert.That(xe, Is.LessThan(air * 0.35f), "Xenon film factor should be <35% of air.");
      Assert.That(ThermalMath.FilmGasFactor(0f, 20.79f, 0.145f), Is.EqualTo(0f), "Vacuum must always have zero film factor.");
    }

    [Test]
    public void ProcessStructureExchange_ScalesFluxWithMixtureThermalConductivity()
    {
      float Run(float cp, float k)
      {
        using var pressure = Arr(OneAtmKpa);
        using var eCond = Arr(50f);
        using var iCond = Arr(0f);
        using var mixCp = Arr(cp);
        using var mixK = Arr(k);
        using var totals = ArrLong(100_000_000L);
        using var eCap = Arr(1e6f);
        using var iCap = Arr(0f);
        using var vol = Arr(2.5f);
        using var temp = Arr(300f);
        using var eTemp = Arr(350f);
        using var iTemp = Arr(300f);
        using var eFlux = Arr(0f);
        using var iFlux = Arr(0f);
        using var active = ArrInt(0);

        var job = new ProcessStructureAndMassGasThermalExchange
        {
          PressureKpa = pressure,
          EnclosingThermalConductance = eCond,
          InternalMassThermalConductance = iCond,
          MixtureMolarCp = mixCp,
          MixtureThermalConductivity = mixK,
          TotalUMoles = totals,
          EnclosingThermalCapacity = eCap,
          InternalMassThermalCapacity = iCap,
          RegionVolumes = vol,
          TemperatureK = temp,
          EnclosingTemperatureK = eTemp,
          InternalMassTemperatureK = iTemp,
          EnclosingGasHeatFlux = eFlux,
          InternalMassGasHeatFlux = iFlux,
          ActiveRegionIndices = active,
          TimeStep = 4f / 60f,
          SentinelIndex = 99,
        };
        job.Execute(0);
        return eFlux[0];
      }

      float fluxAir = Run(AirCp, AirK);
      float fluxHe = Run(20.79f, 0.145f);
      float fluxAr = Run(20.79f, 0.016f);
      float fluxKr = Run(20.79f, 0.0088f);
      float fluxXe = Run(20.79f, 0.0052f);

      Assert.That(fluxHe, Is.GreaterThan(fluxAir * 3.0f));
      Assert.That(fluxAir, Is.GreaterThan(fluxAr));
      Assert.That(fluxAr, Is.GreaterThan(fluxKr));
      Assert.That(fluxKr, Is.GreaterThan(fluxXe));
    }

    [Test]
    public unsafe void FluxKernels_MolarFractionsHeatAndConductivity_SimdMatchesScalar()
    {
      const int n = 37;
      long[] rows = new long[n];
      float[] inv = new float[n];
      for (int i = 0; i < n; i++)
      {
        rows[i] = (i + 1) * 1_234_567L;
        inv[i] = 1f / (rows[i] * 2f);
      }

      float[] fracScalar = new float[n], cpScalar = new float[n], cvScalar = new float[n], kScalar = new float[n];
      float[] fracVec = new float[n], cpVec = new float[n], cvVec = new float[n], kVec = new float[n];

      bool prev = FluxKernels.UseVector;
      try
      {
        fixed (long* pr = rows)
        fixed (float* pi = inv, pfs = fracScalar, pcs = cpScalar, pvs = cvScalar, pks = kScalar,
               pfv = fracVec, pcv = cpVec, pvv = cvVec, pkv = kVec)
        {
          FluxKernels.UseVector = false;
          FluxKernels.MolarFractionsHeatAndConductivity(pr, pfs, pi, pcs, pvs, pks, 20.79f, 12.47f, 0.145f, n);

          FluxKernels.UseVector = true;
          FluxKernels.MolarFractionsHeatAndConductivity(pr, pfv, pi, pcv, pvv, pkv, 20.79f, 12.47f, 0.145f, n);
        }
      }
      finally
      {
        FluxKernels.UseVector = prev;
      }

      for (int i = 0; i < n; i++)
      {
        Assert.That(fracVec[i], Is.EqualTo(fracScalar[i]));
        Assert.That(cpVec[i], Is.EqualTo(cpScalar[i]));
        Assert.That(cvVec[i], Is.EqualTo(cvScalar[i]));
        Assert.That(kVec[i], Is.EqualTo(kScalar[i]));
      }
    }

    private static NativeArray<float> Arr(params float[] v)
    {
      var a = new NativeArray<float>(v.Length, Allocator.Temp);
      for (int i = 0; i < v.Length; i++) a[i] = v[i];
      return a;
    }

    private static NativeArray<long> ArrLong(params long[] v)
    {
      var a = new NativeArray<long>(v.Length, Allocator.Temp);
      for (int i = 0; i < v.Length; i++) a[i] = v[i];
      return a;
    }

    private static NativeArray<int> ArrInt(params int[] v)
    {
      var a = new NativeArray<int>(v.Length, Allocator.Temp);
      for (int i = 0; i < v.Length; i++) a[i] = v[i];
      return a;
    }
  }
}
