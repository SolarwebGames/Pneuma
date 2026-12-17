using System;

namespace SolarWeb.Pneuma.MathA
{
  /// <summary>
  /// The temperature of the sky a body in space radiates to.
  ///
  /// A surface in orbit sees the planet over part of its sky and deep space over the rest. Radiation
  /// exchanged with each goes as T⁴, so the single sink temperature that gives the same net exchange is
  /// the fourth-power mean, weighted by how much of the view each occupies:
  ///
  ///   T_sky⁴ = F·T_planet⁴ + (1 − F)·T_background⁴
  ///
  /// F is the planet's view factor averaged over every orientation — a map's roofs, walls and radiator
  /// panels face every way, so no single panel's view applies. For a sphere of radius R seen from
  /// altitude h, its disc subtends a half-angle θ with sin θ = R / (R + h), and the orientation-averaged
  /// view factor is the solid-angle fraction (1 − cos θ) / 2. Low orbit around an Earth-sized world
  /// (h/R ≈ 0.06) gives F ≈ 0.33 and, with the planet's ~255 K infrared, a sky near 194 K.
  /// </summary>
  public static class SkyRadiation
  {
    /// <summary>Cosmic microwave background, K: the sky with no planet in view.</summary>
    public const float DeepSpaceK = 2.7f;

    /// <summary>
    /// Orientation-averaged view factor of a planet from <paramref name="altitudeOverRadius"/> (h/R)
    /// above its surface. 0.5 at the surface (half the sky is ground), falling towards 0 far away.
    /// </summary>
    public static float PlanetViewFactor(float altitudeOverRadius)
    {
      if (float.IsNaN(altitudeOverRadius) || altitudeOverRadius <= 0f) return 0.5f;
      double sinTheta = 1.0 / (1.0 + altitudeOverRadius);
      double cosTheta = Math.Sqrt(Math.Max(0.0, 1.0 - sinTheta * sinTheta));
      return (float)((1.0 - cosTheta) / 2.0);
    }

    /// <summary>
    /// The single sink temperature equivalent to seeing a planet at <paramref name="planetInfraredK"/>
    /// over <paramref name="planetViewFactor"/> of the sky and <paramref name="backgroundK"/> elsewhere.
    /// </summary>
    public static float EffectiveSkyTemperatureK(float planetViewFactor, float planetInfraredK, float backgroundK = DeepSpaceK)
    {
      double f = Math.Clamp(planetViewFactor, 0f, 1f);
      double tp = Math.Max(0f, planetInfraredK);
      double tb = Math.Max(0f, backgroundK);
      double t4 = f * tp * tp * tp * tp + (1.0 - f) * tb * tb * tb * tb;
      return (float)Math.Pow(t4, 0.25);
    }
  }
}
