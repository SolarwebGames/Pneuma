namespace SolarWeb.Pneuma.Metabolism
{
  /// <summary>
  /// Defines a danger threshold for a specific gas in a metabolism.
  /// </summary>
  public struct GasDangerThreshold
  {
    // If current < MinFraction, danger starts increasing.
    // If current <= MinFullDangerFraction, danger is 1.0.
    public float MinFraction;
    public float MinFullDangerFraction;

    // If current > MaxFraction, danger starts increasing.
    // If current >= MaxFullDangerFraction, danger is 1.0.
    public float MaxFraction;
    public float MaxFullDangerFraction;

    /// <summary>
    /// Danger (0..1) from this gas at molar fraction <paramref name="frac"/>: ramps from the safe limit
    /// to the full-danger limit on whichever side is breached. Shared by ComputeMetabolismDanger and
    /// the UI breakdown so the two never disagree.
    /// </summary>
    public readonly float Evaluate(float frac)
    {
      if (frac < MinFraction)
        return Saturate((MinFraction - frac) / Max(0.0001f, MinFraction - MinFullDangerFraction));
      if (frac > MaxFraction)
        return Saturate((frac - MaxFraction) / Max(0.0001f, MaxFullDangerFraction - MaxFraction));
      return 0f;
    }

    /// <summary>True when <paramref name="frac"/> is below the safe minimum (a deficit rather than an excess).</summary>
    public readonly bool IsDeficit(float frac) => frac < MinFraction;

    private static float Saturate(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
    private static float Max(float a, float b) => a > b ? a : b;

    public static GasDangerThreshold Safe() => new()
    {
      MinFraction = -1f,
      MinFullDangerFraction = -1f,
      MaxFraction = 2f, // Above 100%
      MaxFullDangerFraction = 2f
    };
  }
}
