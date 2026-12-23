using System.Collections.Generic;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Limits a planetary atmosphere must meet to count as breathable for an unsuited human.</summary>
  public sealed class BreathabilityCriteria
  {
    public float MinO2Fraction = 0.18f;
    public float MaxO2Fraction = 0.30f;
    public float MinO2PartialKpa = 16f;
    public float MinPressureKpa = 70f;
    public float MaxPressureKpa = 130f;

    /// <summary>Maximum fraction per trace gas (formula → fraction).</summary>
    public Dictionary<string, float> MaxTraceFractions = new()
    {
      ["CO2"] = 0.01f,
      ["CO"] = 0.0002f,
      ["O2S"] = 0.00005f,
      ["H2S"] = 0.00002f, // 20 ppm, OSHA ceiling (Kalyphos BreathableAirLimits)
      ["H3N"] = 0.00005f, // 50 ppm, OSHA PEL
      ["CH4"] = 0.005f,
    };

    public bool IsBreathable(PlanetaryAtmosphere planet) => Failures(planet).Count == 0;

    /// <summary>Human-readable reasons the planet is not yet breathable (empty when it is).</summary>
    public List<string> Failures(PlanetaryAtmosphere planet)
    {
      var failures = new List<string>();
      float p = planet.PressureKpa;
      double o2 = planet.Fraction("O2");
      if (p < MinPressureKpa || p > MaxPressureKpa) failures.Add("pressure");
      if (o2 < MinO2Fraction || o2 > MaxO2Fraction) failures.Add("O2");
      if (o2 * p < MinO2PartialKpa) failures.Add("pO2");
      foreach (var kvp in MaxTraceFractions)
        if (planet.Fraction(kvp.Key) >= kvp.Value) failures.Add(kvp.Key);
      return failures;
    }

    /// <summary>
    /// Terraforming progress 0..1: 30% detox (H2S, NH3), 20% methane, 40% oxygen, 10% polish (CO2 and
    /// trace by-products). Trace gases are scored on a log scale between canonical and limit.
    /// </summary>
    public float Progress(PlanetaryAtmosphere planet)
    {
      float detox = 0.5f * LogProgress(planet, "H2S") + 0.5f * LogProgress(planet, "H3N");
      float methane = LogProgress(planet, "CH4");
      float oxygen = (float)System.Math.Min(1.0, planet.Fraction("O2") / MinO2Fraction);
      float polish = 0.5f * LogProgress(planet, "CO2")
        + 0.25f * (planet.Fraction("CO") < MaxTraceFractions["CO"] ? 1f : 0f)
        + 0.25f * (planet.Fraction("O2S") < MaxTraceFractions["O2S"] ? 1f : 0f);
      return 0.30f * detox + 0.20f * methane + 0.40f * oxygen + 0.10f * polish;
    }

    private float LogProgress(PlanetaryAtmosphere planet, string formula)
    {
      if (!MaxTraceFractions.TryGetValue(formula, out float limit)) return 1f;
      double start = System.Math.Max(planet.CanonicalFraction(formula), limit * 1.0001);
      double now = planet.Fraction(formula);
      if (now <= limit) return 1f;
      if (now >= start) return 0f;
      return (float)(System.Math.Log(start / now) / System.Math.Log(start / limit));
    }
  }
}
