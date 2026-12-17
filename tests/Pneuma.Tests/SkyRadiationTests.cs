using System;
using NUnit.Framework;
using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>The sky an orbiting body radiates to: view-factor geometry and the fourth-power mix.</summary>
  [TestFixture]
  public class SkyRadiationTests
  {
    [Test]
    public void ViewFactor_AtTheSurface_IsHalfTheSky()
    {
      Assert.AreEqual(0.5f, SkyRadiation.PlanetViewFactor(0f), 1e-6f);
    }

    [Test]
    public void ViewFactor_FallsWithAltitude_TowardsZero()
    {
      float previous = SkyRadiation.PlanetViewFactor(0f);
      foreach (float h in new[] { 0.01f, 0.06f, 0.3f, 1f, 5f, 100f })
      {
        float f = SkyRadiation.PlanetViewFactor(h);
        Assert.Less(f, previous, $"The planet must fill less of the sky at h/R = {h} than below it.");
        previous = f;
      }
      Assert.Less(SkyRadiation.PlanetViewFactor(1000f), 1e-6f, "Far enough away the planet is a point.");
    }

    [Test]
    public void ViewFactor_LowOrbit_MatchesGeometry()
    {
      // 400 km above a 6,371 km world: sin θ = 1/1.06, F = (1 − cos θ)/2.
      double cos = Math.Sqrt(1 - Math.Pow(1 / 1.06, 2));
      Assert.AreEqual((1 - cos) / 2, SkyRadiation.PlanetViewFactor(0.06f), 1e-4);
      Assert.AreEqual(0.334, SkyRadiation.PlanetViewFactor(0.06f), 0.001);
    }

    [Test]
    public void EffectiveSky_Limits()
    {
      Assert.AreEqual(2.7f, SkyRadiation.EffectiveSkyTemperatureK(0f, 255f), 1e-4f, "No planet in view: deep space.");
      Assert.AreEqual(255f, SkyRadiation.EffectiveSkyTemperatureK(1f, 255f), 1e-3f, "All planet: the planet's temperature.");
    }

    [Test]
    public void EffectiveSky_LowOrbit_IsNear194K()
    {
      float f = SkyRadiation.PlanetViewFactor(0.06f);
      Assert.AreEqual(193.9f, SkyRadiation.EffectiveSkyTemperatureK(f, 255f), 0.3f);
    }

    [Test]
    public void EffectiveSky_ConservesRadiatedPower()
    {
      // A black surface at T loses σ·(T⁴ − T_sky⁴): the same as F·σ·(T⁴ − Tp⁴) + (1−F)·σ·(T⁴ − Tb⁴).
      const float f = 0.3f, tp = 250f, tb = 2.7f, t = 290f;
      double sky = SkyRadiation.EffectiveSkyTemperatureK(f, tp, tb);
      double direct = f * (Math.Pow(t, 4) - Math.Pow(tp, 4)) + (1 - f) * (Math.Pow(t, 4) - Math.Pow(tb, 4));
      Assert.AreEqual(direct, Math.Pow(t, 4) - Math.Pow(sky, 4), direct * 1e-5);
    }

    [Test]
    public void EffectiveSky_StaysBetweenBackgroundAndPlanet()
    {
      for (float f = 0f; f <= 1f; f += 0.05f)
      {
        float sky = SkyRadiation.EffectiveSkyTemperatureK(f, 255f);
        Assert.That(sky, Is.InRange(2.7f - 1e-4f, 255f + 1e-3f), $"F = {f}");
      }
    }
  }
}
