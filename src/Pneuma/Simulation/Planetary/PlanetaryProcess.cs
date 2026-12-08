using System;
using System.Collections.Generic;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>
  /// A planet-scale gas conversion run by a terraforming engine. The rate follows
  /// Michaelis–Menten kinetics on the limiting gas fraction, Vmax · x / (x + Km), so drawdown is
  /// near-linear until the gas becomes scarce and then tails off, rather than decaying
  /// exponentially the way a plain air intake would.
  /// </summary>
  public sealed class PlanetaryProcess
  {
    public string Name = string.Empty;
    /// <summary>Gas consumed (formula → mol per unit of reaction extent).</summary>
    public List<(string formula, double coeff)> Inputs = new();
    /// <summary>Gas produced (formula → mol per unit of reaction extent). Solids are not listed.</summary>
    public List<(string formula, double coeff)> Outputs = new();
    /// <summary>Gas whose planetary fraction governs the rate.</summary>
    public string LimitingFormula = string.Empty;
    /// <summary>Half-saturation fraction of the limiting gas.</summary>
    public double Km = 0.003;

    /// <summary>Michaelis–Menten saturation factor (0..1) at the current planetary composition.</summary>
    public double Saturation(PlanetaryAtmosphere planet)
    {
      double x = planet.Fraction(LimitingFormula);
      return x <= 0 ? 0 : x / (x + Math.Max(1e-9, Km));
    }

    /// <summary>
    /// Reaction extent (mol of limiting gas, per its coefficient) over <paramref name="dtSeconds"/>
    /// at <paramref name="vmaxMolPerSec"/> scaled by <paramref name="efficiency"/>, limited by every input's stock.
    /// </summary>
    public double ComputeExtent(PlanetaryAtmosphere planet, double vmaxMolPerSec, double efficiency, double dtSeconds)
    {
      if (vmaxMolPerSec <= 0 || efficiency <= 0 || dtSeconds <= 0) return 0;
      double extent = vmaxMolPerSec * efficiency * Saturation(planet) * dtSeconds;
      foreach (var (formula, coeff) in Inputs)
        if (coeff > 0) extent = Math.Min(extent, planet.MolesOf(formula) / coeff);
      return Math.Max(0, extent);
    }

    /// <summary>Applies an extent to the planet. Returns the per-formula deltas applied.</summary>
    public Dictionary<string, double> Apply(PlanetaryAtmosphere planet, double extent, string ledgerCategory = PlanetaryAtmosphere.LedgerEngines)
    {
      var deltas = new Dictionary<string, double>();
      if (extent <= 0) return deltas;
      foreach (var (formula, coeff) in Inputs)
        deltas[formula] = planet.ApplyDelta(formula, -extent * coeff, ledgerCategory);
      foreach (var (formula, coeff) in Outputs)
      {
        double applied = planet.ApplyDelta(formula, extent * coeff, ledgerCategory);
        deltas[formula] = deltas.TryGetValue(formula, out double prev) ? prev + applied : applied;
      }
      return deltas;
    }

    /// <summary>Convenience: compute and apply in one call. Returns the extent.</summary>
    public double Run(PlanetaryAtmosphere planet, double vmaxMolPerSec, double efficiency, double dtSeconds)
    {
      double extent = ComputeExtent(planet, vmaxMolPerSec, efficiency, dtSeconds);
      Apply(planet, extent);
      return extent;
    }
  }
}
