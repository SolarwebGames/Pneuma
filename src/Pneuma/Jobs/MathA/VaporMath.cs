using SolarWeb.Pneuma.Gas;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.MathA
{
  /// <summary>
  /// A species' liquid vapour pressure and heat of vaporization, from its own data, as
  /// ComputePhaseTransitions uses them: the Antoine curve (declared, or derived from the boiling point
  /// by Clausius-Clapeyron, see GasPhysicsAnalyzer.DerivePhaseCurves), with the latent heat B·R·ln10
  /// at the species' reference temperature carried to others by Kirchhoff's law.
  /// </summary>
  public static class VaporMath
  {
    private const float R = 8.314462618f;
    private const float Ln10 = 2.302585093f;

    /// <summary>Whether the species has a vapour-pressure curve at all.</summary>
    public static bool HasCurve(in GasDataBuffer data, int gas) =>
        gas >= 0 && gas < data.AntoineA.Length && data.AntoineA[gas] != 0f;

    /// <summary>Whether the species is past its critical temperature, where it cannot be liquid.</summary>
    public static bool Supercritical(in GasDataBuffer data, int gas, float tempK) =>
        data.CriticalTemperatureK.IsCreated && gas < data.CriticalTemperatureK.Length
        && data.CriticalTemperatureK[gas] > 0f && tempK >= data.CriticalTemperatureK[gas];

    /// <summary>
    /// Saturation pressure over the pure liquid, kPa; 0 without a curve, infinity past the critical
    /// temperature (no pressure condenses it).
    /// </summary>
    public static float SaturationPressureKpa(in GasDataBuffer data, int gas, float tempK)
    {
      if (!HasCurve(data, gas)) return 0f;
      if (Supercritical(data, gas, tempK)) return float.PositiveInfinity;
      float denom = data.AntoineC[gas] + math.max(tempK, 1f);
      if (denom <= 1e-3f) return 0f;
      return math.pow(10f, data.AntoineA[gas] - data.AntoineB[gas] / denom) * 100f;
    }

    /// <summary>
    /// The temperature at which the species' saturation pressure is <paramref name="partialKpa"/>:
    /// its dew point at that partial pressure (its boiling point at that total). 0 without a curve.
    /// </summary>
    public static float DewPointK(in GasDataBuffer data, int gas, float partialKpa)
    {
      if (!HasCurve(data, gas) || partialKpa <= 0f) return 0f;
      float logBar = math.log10(partialKpa / 100f);
      float span = data.AntoineA[gas] - logBar;
      if (span <= 1e-6f) return 0f;
      return data.AntoineB[gas] / span - data.AntoineC[gas];
    }

    /// <summary>Heat of vaporization at <paramref name="tempK"/>, J/mol; 0 without a curve.</summary>
    public static float LatentHeatJmol(in GasDataBuffer data, int gas, float tempK)
    {
      if (!HasCurve(data, gas)) return 0f;
      float b = data.AntoineB[gas] * R * Ln10;
      float cVapor = data.MolarHeatCapacityCv.IsCreated ? data.MolarHeatCapacityCv[gas] : 0f;
      float cLiquid = data.CondensedMolarHeatCapacity.IsCreated ? data.CondensedMolarHeatCapacity[gas] : cVapor;
      float tRef = data.VaporLatentReferenceK.IsCreated && data.VaporLatentReferenceK[gas] > 0f
          ? data.VaporLatentReferenceK[gas] : 298.15f;
      return math.max(0.1f * b, b + (cVapor - cLiquid) * (math.max(tempK, 1f) - tRef));
    }
  }
}
