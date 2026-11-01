namespace SolarWeb.Pneuma.Constants
{
  /// <summary>
  /// Sentinel values for a plant group's root region index, which normally names the pipe network
  /// its roots draw from. Both are negative and so are never valid region indices; the distinction
  /// between them is that one means "needs met elsewhere" and the other means "needs not met".
  /// </summary>
  public static class PlantRootRegions
  {
    /// <summary>
    /// The plant grows in ordinary ground. Soil nutrients are outside this simulation's scope, so
    /// root requirements are taken as satisfied.
    /// </summary>
    public const int Soil = -1;

    /// <summary>
    /// The plant grows in a gas-fed grower whose input port reaches no network at all. It can draw
    /// nothing, so root requirements fail outright. Collapsing this into <see cref="Soil"/> — as
    /// the root checks originally did by testing only for a negative index — let an entirely
    /// unpiped hydroponics basin grow at full speed.
    /// </summary>
    public const int NoSupply = -2;
  }
}
