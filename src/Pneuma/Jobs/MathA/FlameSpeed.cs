using Unity.Mathematics;

namespace SolarWeb.Pneuma.MathA
{
  /// <summary>
  /// How fast a flame crosses a premixed gas. A fuel's measured burning velocity in stoichiometric air
  /// is scaled to any other mixture by the temperature its flame would reach, exp(-B (1/T - 1/Tref)),
  /// so dilution slows it and extra oxygen speeds it up. Mixtures with more fuel than their oxidizer can
  /// burn slow down further towards the rich flammability limit.
  ///
  /// The dependence on pressure and on turbulence is left out: turbulence makes real rooms burn faster
  /// than this.
  /// </summary>
  public static class FlameSpeed
  {
    /// <summary>Burning velocity [m/s] at the flammability limits; measured limits average 3.6 cm/s.</summary>
    public const float LimitVelocity_ms = 0.036f;

    public const float MinVelocity_ms = 0.02f;
    public const float MaxVelocity_ms = 40f;

    /// <summary>Unburned gas temperature. The region's own average is no use: it includes burned gas.</summary>
    public const float UnburnedK = 298.15f;

    /// <summary>Stands in for dissociation, which the heat capacity curve does not model.</summary>
    public const float MaxFlameTemperatureK = 4500f;

    /// <summary>Constant-pressure flame temperature of a mixture releasing <paramref name="heatPerMole"/> J per mole of itself.</summary>
    public static float FlameTemperatureK(float molarCp, float heatPerMole) =>
      math.clamp(ThermalMath.AddEnergy(UnburnedK, math.max(1f, molarCp), heatPerMole), UnburnedK, MaxFlameTemperatureK);

    public static float BurningVelocity(float reference_ms, float referenceK, float activationK,
      float richLimitEquivalence, float richLimitLogFactor, float flameK, float equivalence)
    {
      float exponent = -activationK * (1f / flameK - 1f / referenceK);
      if (richLimitEquivalence > 1f)
        exponent += richLimitLogFactor * math.clamp((equivalence - 1f) / (richLimitEquivalence - 1f), 0f, 1f);
      return math.clamp(reference_ms * System.MathF.Exp(math.min(exponent, 20f)), MinVelocity_ms, MaxVelocity_ms);
    }

    /// <summary>Speed of the front through the room [m/s]: the hot gas behind it expands and pushes it along.</summary>
    public static float FrontSpeed(float burningVelocity_ms, float flameK) => burningVelocity_ms * flameK / UnburnedK;

    /// <summary>
    /// Share of a region's charge burned in <paramref name="seconds"/>, such that 90% has burned by the
    /// time the front has crossed the region. Cells are 1 m² and 2.5 m³.
    /// </summary>
    public static float BurnedFraction(float frontSpeed_ms, float volume_m3, float seconds)
    {
      float length = math.sqrt(math.max(1f, volume_m3 / 2.5f));
      return 1f - System.MathF.Exp(-2.303f * frontSpeed_ms * seconds / length);
    }
  }
}
