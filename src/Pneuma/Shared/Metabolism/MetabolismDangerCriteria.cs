namespace SolarWeb.Pneuma.Metabolism
{
  /// <summary>
  /// Atmospheric danger criteria for a metabolism batch (non-gas factors).
  /// </summary>
  public struct MetabolismDangerCriteria
  {
    public float MinTemp, MaxTemp;
    public float MinTempFullDanger, MaxTempFullDanger;

    public float MinPressure, MaxPressure;
    public float MinPressureFullDanger, MaxPressureFullDanger;

    public float RadiationResistance; // 0 = standard, 1 = immune
    public float EnthalpySensitivity; // 1 = standard human-like steam sensitivity

    public float ReferenceBodyTempK;
    public float CausticResistance;
    public float RadiationSensitivity;
    public float CausticSensitivity;

    // Shared by ComputeMetabolismDanger and the UI breakdown so the two never disagree.

    /// <summary>Danger (0..1) from total pressure, with a 1 kPa deadband outside each limit.</summary>
    public readonly float EvaluatePressure(float kpa)
    {
      if (kpa < MinPressure - 1.0f)
        return Saturate((MinPressure - kpa) / Max(1.0f, MinPressure - MinPressureFullDanger));
      if (kpa > MaxPressure + 1.0f)
        return Saturate((kpa - MaxPressure) / Max(1.0f, MaxPressureFullDanger - MaxPressure));
      return 0f;
    }

    /// <summary>Danger from the mixture's summed radioactivity, after this metabolism's resistance and sensitivity.</summary>
    public readonly float EvaluateRadiation(float totalRadioactivity) =>
      totalRadioactivity * (1.0f - RadiationResistance) * RadiationSensitivity;

    /// <summary>Danger from the region's caustic hazard (0..1), after this metabolism's resistance and sensitivity.</summary>
    public readonly float EvaluateCaustic(float causticHazard) =>
      causticHazard * (1.0f - CausticResistance) * CausticSensitivity;

    private static float Saturate(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
    private static float Max(float a, float b) => a > b ? a : b;

    public static MetabolismDangerCriteria Default() => new MetabolismDangerCriteria
    {
      MinTemp = 0,
      MaxTemp = 1000,
      MinTempFullDanger = 0,
      MaxTempFullDanger = 1000,
      MinPressure = 0,
      MaxPressure = 1000,
      MinPressureFullDanger = 0,
      MaxPressureFullDanger = 1000,
      RadiationResistance = 0,
      EnthalpySensitivity = 1.0f,
      ReferenceBodyTempK = 310.15f,
      CausticResistance = 0,
      RadiationSensitivity = 2.0f,
      CausticSensitivity = 1.0f
    };
  }
}
