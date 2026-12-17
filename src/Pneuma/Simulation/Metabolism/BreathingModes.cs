namespace SolarWeb.Pneuma.Metabolism
{
  /// <summary>How an entity breathes on a given tick. See MetabolismBatch.BreathingMode.</summary>
  public static class BreathingModes
  {
    /// <summary>Ventilates the gas of its region (or its external supply). The default.</summary>
    public const byte Air = 0;

    /// <summary>
    /// Holding its breath: an air-breather whose head is under liquid, or a water-breather out of it.
    /// Nothing is ventilated, so the lungs and blood run down on what they hold.
    /// </summary>
    public const byte BreathHold = 1;

    /// <summary>
    /// Ventilates the region's liquid through gills: draws the gases dissolved in it, at the partial
    /// pressures they would hold over the liquid (Henry's law), and returns what it exhales to the
    /// liquid. An external supply still takes precedence.
    /// </summary>
    public const byte Water = 2;
  }
}
