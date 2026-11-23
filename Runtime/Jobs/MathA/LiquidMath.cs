using Unity.Mathematics;
using SolarWeb.Pneuma.Compiler;

namespace SolarWeb.Pneuma.MathA
{
  /// <summary>
  /// Rules for liquid held in a region: the volume it takes from the gas, which ports it covers, and
  /// how readily it flows through a face. Shared by the sync, gas-transport and liquid-transport jobs
  /// so they agree on where the liquid surface is.
  /// </summary>
  [BurstCompile]
  public static class LiquidMath
  {
    /// <summary>
    /// The gas always keeps at least this share of a region's volume. Liquid transport stops filling a
    /// region at <see cref="MaxLiquidFillFraction"/>, so this floor only guards the pressure division
    /// against a region overfilled some other way (a save, a host writing liquid directly).
    /// </summary>
    public const float MinGasVolumeFraction = 0.05f;

    /// <summary>Liquid transport will not fill a region past this share of its volume.</summary>
    public const float MaxLiquidFillFraction = 0.9f;

    /// <summary>
    /// Depth of liquid over a port's height, as a share of the vessel's height, at which the port is
    /// fully submerged. A short ramp rather than a step, so a level sitting exactly at a port does not
    /// flip it between gas and liquid every tick.
    /// </summary>
    public const float SubmergenceBand = 0.01f;

    /// <summary>
    /// Liquid volume flow (m^3/s) per kPa of pressure difference per unit of face permeability. A tank
    /// valve (permeability 0.5) passes about 0.5 L/s at 10 kPa, the order of a small plumbing valve.
    /// </summary>
    public const float LiquidConductanceM3PerSecPerKpa = 1e-4f;

    /// <summary>Volume left to the gas in a region holding <paramref name="liquidVolume"/> of liquid.</summary>
    public static float GasVolume(float volume, float liquidVolume)
    {
      return math.max(volume - math.max(0f, liquidVolume), volume * MinGasVolumeFraction);
    }

    /// <summary>Liquid molar volume (m^3/mol) to use for a species: its own, else water-like density.</summary>
    public static float LiquidMolarVolume(float declared, float molarMassGPerMol)
    {
      if (declared > 0f) return declared;
      // 1 g/cm^3: exact for water, and within a factor of two for most common liquids.
      return math.max(1f, molarMassGPerMol) * 1e-6f;
    }

    /// <summary>
    /// How far a port is under the liquid, 0 (in the gas space) to 1 (fully submerged). Liquid in a
    /// pooled vessel settles at the bottom, so its level is the share of the volume it fills, and a
    /// port at height h (0 bottom, 1 top) is covered once the level rises past h.
    /// <paramref name="portDepth"/> is 1 - h, so that the default of 0 is a port at the top.
    /// </summary>
    public static float Submergence(float liquidVolume, float volume, float portDepth)
    {
      if (volume <= 1e-6f || liquidVolume <= 0f) return 0f;
      float level = liquidVolume / volume;
      float height = 1f - math.saturate(portDepth);
      return math.saturate((level - height) / SubmergenceBand);
    }
  }
}
