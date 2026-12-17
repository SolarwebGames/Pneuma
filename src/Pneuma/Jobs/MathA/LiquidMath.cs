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
    /// vessel at <see cref="MaxLiquidFillFraction"/> and a floodable room at
    /// <see cref="MaxFloodFillFraction"/>, so this floor only guards the pressure division against a
    /// region overfilled some other way (a save, a host writing liquid directly).
    /// </summary>
    public const float MinGasVolumeFraction = 0.05f;

    /// <summary>Liquid transport will not fill a vessel past this share of its volume.</summary>
    public const float MaxLiquidFillFraction = 0.9f;

    /// <summary>
    /// Flooding will not fill a floodable region past this share of its volume. The rest is the gas
    /// left trapped against the ceiling, held at whatever pressure the liquid outside imposes.
    /// </summary>
    public const float MaxFloodFillFraction = 0.94f;

    /// <summary>Height (m) of one map cell's air column: DefaultCellVolume over a 1 m^2 tile.</summary>
    public const float CellHeightM = 2.5f;

    /// <summary>Standard gravity, m/s^2.</summary>
    public const float GravityMS2 = 9.80665f;

    /// <summary>
    /// Discharge coefficient of an opening between flooding regions: the share of the ideal
    /// Torricelli flow a sharp-edged doorway or breach actually passes.
    /// </summary>
    public const float DischargeCoefficient = 0.6f;

    /// <summary>
    /// Liquid shallower than this (m) lies as puddles and does not flow between floodable regions.
    /// 5 mm over a 10-tile room is ~50 L, well above what the host's puddle things hold, so spills
    /// stay puddles and only real flooding moves.
    /// </summary>
    public const float MinFloodFlowDepthM = 0.005f;

    /// <summary>Density (kg/m^3) assumed for a region holding no liquid: water.</summary>
    public const float DefaultLiquidDensityKgM3 = 1000f;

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

    /// <summary>
    /// Volume left to the gas in a region holding <paramref name="liquidVolume"/> of condensed matter
    /// (pass liquid plus solid: ice takes room from the gas just as water does).
    /// </summary>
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
    /// How far dissolved matter lowers a solvent's freezing point, K: ΔT = Kf·m, with the cryoscopic
    /// constant Kf = R·Tm²·M / ΔHfus from the solvent's own melting point, molar mass and heat of
    /// fusion (water: 1.86 K·kg/mol) and m the molality of everything dissolved in it, counted as
    /// undissociated particles. Capped at half the melting point.
    /// </summary>
    public static float FreezingPointDepressionK(float meltingPointK, float fusionJmol, float solventMolarMassGPerMol,
        float molality)
    {
      if (meltingPointK <= 0f || fusionJmol <= 0f || molality <= 0f) return 0f;
      float kf = 8.314462618f * meltingPointK * meltingPointK * (solventMolarMassGPerMol * 1e-3f) / fusionJmol;
      return math.min(kf * molality, 0.5f * meltingPointK);
    }

    /// <summary>Solid molar volume (m^3/mol) to use for a species: its own, else its liquid's.</summary>
    public static float SolidMolarVolume(float declared, float liquidMolarVolume)
    {
      return declared > 0f ? declared : liquidMolarVolume;
    }

    /// <summary>
    /// Height (m) of the top of a region's condensed contents: liquid with any ice floating in it or
    /// lying on the floor. What a port, a pawn's head or the overlay sees as the surface.
    /// </summary>
    public static float CondensedLevel(float liquidVolume, float solidVolume, float volume)
    {
      return LiquidHeight(math.max(0f, liquidVolume) + math.max(0f, solidVolume), volume);
    }

    /// <summary>
    /// Pressure (kPa) a region's condensed contents put on its floor: their whole weight over the
    /// floor area. Ice floats, so it bears on the floor through the water exactly as the water it
    /// displaces would; summing masses keeps levelling between rooms right whatever has frozen.
    /// </summary>
    public static float FloorHeadKpa(float condensedMassKg, float volume)
    {
      float area = math.max(1e-6f, volume / CellHeightM);
      return condensedMassKg * GravityMS2 / area * 1e-3f;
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

    /// <summary>Share of a region's volume its liquid fills, 0..1.</summary>
    public static float FillFraction(float liquidVolume, float volume)
    {
      if (volume <= 1e-6f || liquidVolume <= 0f) return 0f;
      return math.saturate(liquidVolume / volume);
    }

    /// <summary>
    /// Depth (m) of the liquid standing on a region's floor. Map regions are one cell tall, so the
    /// level is the fill fraction of the cell height.
    /// </summary>
    public static float LiquidHeight(float liquidVolume, float volume)
    {
      return FillFraction(liquidVolume, volume) * CellHeightM;
    }

    /// <summary>Hydrostatic pressure (kPa) of a liquid column <paramref name="heightM"/> tall.</summary>
    public static float HeadKpa(float densityKgM3, float heightM)
    {
      return densityKgM3 * GravityMS2 * heightM * 1e-3f;
    }

    /// <summary>
    /// Volume (m^3) of liquid an opening passes in <paramref name="timeStep"/> seconds, driven by a
    /// pressure difference across it: Q = Cd * A * sqrt(2 dP / rho). <paramref name="areaM2"/> is the
    /// opening's effective (wetted, permeable) area.
    /// </summary>
    public static float OrificeVolume(float areaM2, float deltaPKpa, float densityKgM3, float timeStep)
    {
      if (areaM2 <= 0f || deltaPKpa <= 0f) return 0f;
      float rho = math.max(1f, densityKgM3);
      float velocity = math.sqrt(2f * deltaPKpa * 1000f / rho);
      return DischargeCoefficient * areaM2 * velocity * timeStep;
    }
  }
}
