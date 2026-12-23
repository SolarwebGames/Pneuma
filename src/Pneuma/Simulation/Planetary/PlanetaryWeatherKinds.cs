using System;
using System.Collections.Generic;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Latitude band a newly spawned system of a given kind is drawn from.</summary>
  public enum PlanetaryWeatherLatitudeBand
  {
    /// <summary>Anywhere between ±1.2 rad.</summary>
    Any = 0,
    /// <summary>Tropics and mid-latitudes, ±1.05 rad.</summary>
    Tropical = 1,
    /// <summary>Either hemisphere, 0.75..1.35 rad from the equator.</summary>
    Polar = 2,
  }

  /// <summary>Grid conditions a weather kind prefers to form in.</summary>
  [Flags]
  public enum PlanetaryGridAffinity
  {
    None = 0,
    /// <summary>Strong neighbouring temperature contrast (baroclinic zones): fronts.</summary>
    TemperatureContrast = 1,
    /// <summary>Moist, cloudy air: cyclones and cloud belts.</summary>
    Moisture = 2,
  }

  /// <summary>Gas fraction a system adds (per unit influence) to a local sample or a grid cell.</summary>
  public readonly struct PlanetaryWeatherGasEffect
  {
    public readonly string Formula;
    public readonly float PerInfluence;

    public PlanetaryWeatherGasEffect(string formula, float perInfluence)
    {
      Formula = formula;
      PerInfluence = perInfluence;
    }
  }

  /// <summary>Feedback a weather system applies to the planet's gases (and the ground below it) each step.</summary>
  public delegate void PlanetaryWeatherFeedback(PlanetaryWeatherFeedbackContext ctx);

  /// <summary>
  /// Everything the simulation needs to know about one <see cref="PlanetaryWeatherKind"/>: when chemistry
  /// supports it, how it spawns, what it does to a local sample and to the grid, and its feedback on the
  /// planet's gases. Adding a weather kind means adding one profile to <see cref="PlanetaryWeatherKinds"/>.
  /// </summary>
  public sealed class PlanetaryWeatherKindProfile
  {
    public PlanetaryWeatherKind Kind;

    /// <summary>Chemical support (0..1) for this kind under the current indices.</summary>
    public Func<PlanetaryWeatherIndices, float> Support = _ => 0f;

    /// <summary>Spawn weight under the current indices (weights at or below 0.02 never spawn).</summary>
    public Func<PlanetaryWeatherIndices, float> SpawnWeight = _ => 0f;

    public PlanetaryWeatherLatitudeBand LatitudeBand = PlanetaryWeatherLatitudeBand.Any;

    /// <summary>Front type picked from a uniform roll in [0, 1).</summary>
    public Func<float, PlanetaryFrontType> FrontTypeFor = _ => PlanetaryFrontType.None;

    /// <summary>Centre pressure anomaly (kPa) per unit intensity. Negative for lows.</summary>
    public float PressureAnomalyPerIntensity;

    /// <summary>Temperature anomaly per unit intensity for a squall line of this kind.</summary>
    public float SquallTempAnomalyC = 4.5f;

    /// <summary>Temperature anomaly per unit intensity when the system carries no front.</summary>
    public float FrontlessTempAnomalyC;

    /// <summary>Dominant condensing or aerosol formula.</summary>
    public string PrimaryFormula = "N2";

    /// <summary>
    /// True for calm high-pressure systems: they are not starved when chemistry is missing and are not
    /// drawn as storms.
    /// </summary>
    public bool IsCalm;

    /// <summary>True for violent storms that drive barometric microbursts on the map.</summary>
    public bool IsStorm;

    /// <summary>True for weather dangerous enough to warn the player before it arrives.</summary>
    public bool IsHazard;

    // ── Geography and sunlight ─────────────────────────────────────────────────
    /// <summary>Surface this kind forms over and strengthens above (needs a <see cref="PlanetarySurfaceMask"/>).</summary>
    public PlanetarySurfaceAffinity SurfaceAffinity;
    /// <summary>
    /// How strongly the surface matters (0..1). Support is scaled by (1 - s) + 1.5·s·fraction, so at
    /// s = 0.45 a system runs at 0.55x over the wrong surface and ~1.2x over the right one.
    /// </summary>
    public float SurfaceAffinityStrength;
    /// <summary>Forms and strengthens where days are short (winter hemisphere, polar night).</summary>
    public bool FavorsWinter;
    /// <summary>Grid conditions this kind prefers to form in (weights spawn sites only).</summary>
    public PlanetaryGridAffinity GridAffinity;
    /// <summary>Overlapping systems of this kind merge (same front type: one stronger system; cold + warm: occlusion).</summary>
    public bool Mergeable = true;
    /// <summary>
    /// Driven by sunlight: local effects (haze, gas feedback) fade on the night side, while the system
    /// itself persists so it rebuilds at dawn.
    /// </summary>
    public bool NeedsSunlight;

    /// <summary>World-map display colour (RGBA, 0..1).</summary>
    public (float r, float g, float b, float a) DisplayColor = (0.92f, 0.96f, 1.0f, 0.30f);

    // ── Local sample effects (per unit influence) ──────────────────────────────
    public float SampleCloud;
    public float SamplePrecipitation;
    public float SampleWind;
    public float SampleAcid;
    public float SampleLightning;
    /// <summary>Lightning per influence when the local air is at or below 275 K; null = same as <see cref="SampleLightning"/>.</summary>
    public float? SampleLightningCold;
    public PlanetaryWeatherGasEffect[] SampleGases = Array.Empty<PlanetaryWeatherGasEffect>();

    // ── Grid forcing (per unit influence) ───────────────────────────────────────
    /// <summary>Cloud density the system pushes grid cells toward.</summary>
    public float GridCloudPush;
    /// <summary>Fraction of cloud a full-influence system clears from a cell each forcing step.</summary>
    public float GridCloudClear;
    public PlanetaryWeatherGasEffect[] GridGases = Array.Empty<PlanetaryWeatherGasEffect>();

    /// <summary>Two-way feedback on the planet's gases, or null for none.</summary>
    public PlanetaryWeatherFeedback? Feedback;
  }

  /// <summary>Registry of every <see cref="PlanetaryWeatherKindProfile"/>, in enum order.</summary>
  public static class PlanetaryWeatherKinds
  {
    private static readonly PlanetaryWeatherKindProfile[] profiles = Build();

    /// <summary>All profiles in <see cref="PlanetaryWeatherKind"/> order (spawn rolls depend on this order).</summary>
    public static IReadOnlyList<PlanetaryWeatherKindProfile> All => profiles;

    public static PlanetaryWeatherKindProfile Get(PlanetaryWeatherKind kind)
    {
      int i = (int)kind;
      return i >= 0 && i < profiles.Length ? profiles[i] : profiles[0];
    }

    private static PlanetaryWeatherKindProfile[] Build()
    {
      var list = new List<PlanetaryWeatherKindProfile>
      {
        new()
        {
          Kind = PlanetaryWeatherKind.ClearHigh,
          Support = idx => idx.DynamicEnergy > 0.05f ? 0.35f : 0f,
          SpawnWeight = _ => 0.30f,
          PressureAnomalyPerIntensity = 6.5f,
          FrontlessTempAnomalyC = 3.0f,
          IsCalm = true,
          // High-pressure ridge suppresses cloud cover.
          SampleCloud = -0.35f,
          GridCloudClear = 0.35f,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.WaterCyclone,
          Support = idx => idx.WaterCycle,
          SpawnWeight = idx => idx.WaterCycle * 1.4f,
          LatitudeBand = PlanetaryWeatherLatitudeBand.Tropical,
          FrontTypeFor = roll => roll < 0.45f ? PlanetaryFrontType.ColdFront : roll < 0.8f ? PlanetaryFrontType.WarmFront : PlanetaryFrontType.OccludedFront,
          PressureAnomalyPerIntensity = -10.5f,
          PrimaryFormula = "H2O",
          IsStorm = true,
          SurfaceAffinity = PlanetarySurfaceAffinity.Ocean,
          GridAffinity = PlanetaryGridAffinity.TemperatureContrast | PlanetaryGridAffinity.Moisture,
          SurfaceAffinityStrength = 0.45f,
          DisplayColor = (0.86f, 0.94f, 1.0f, 0.50f),
          SampleCloud = 0.9f,
          SamplePrecipitation = 0.85f,
          SampleWind = 0.6f,
          SampleLightning = 0.4f,
          SampleLightningCold = 0.05f,
          SampleGases = new[] { new PlanetaryWeatherGasEffect("H2O", 0.008f) },
          GridCloudPush = 0.92f,
          GridGases = new[] { new PlanetaryWeatherGasEffect("H2O", 0.008f) },
          Feedback = WaterCycloneFeedback,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.AcidRainFront,
          Support = idx => idx.AcidRainPotential,
          SpawnWeight = idx => idx.AcidRainPotential * 1.8f,
          FrontTypeFor = roll => roll < 0.5f ? PlanetaryFrontType.ColdFront : PlanetaryFrontType.OccludedFront,
          PressureAnomalyPerIntensity = -8.0f,
          PrimaryFormula = "O2S",
          IsStorm = true,
          IsHazard = true,
          GridAffinity = PlanetaryGridAffinity.TemperatureContrast,
          DisplayColor = (0.76f, 0.90f, 0.34f, 0.54f),
          SampleCloud = 0.85f,
          SamplePrecipitation = 0.8f,
          SampleAcid = 0.95f,
          SampleWind = 0.45f,
          SampleGases = new[] { new PlanetaryWeatherGasEffect("O2S", 0.004f), new PlanetaryWeatherGasEffect("H2O", 0.005f) },
          GridCloudPush = 0.88f,
          GridGases = new[] { new PlanetaryWeatherGasEffect("O2S", 0.006f), new PlanetaryWeatherGasEffect("H2O", 0.005f) },
          Feedback = AcidRainFeedback,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.SulfurHazeBank,
          Support = idx => idx.SulfurAerosol,
          SpawnWeight = idx => idx.SulfurAerosol * 1.1f,
          PressureAnomalyPerIntensity = -2.5f,
          PrimaryFormula = "H2S",
          DisplayColor = (0.94f, 0.80f, 0.34f, 0.44f),
          SampleCloud = 0.55f,
          SampleGases = new[] { new PlanetaryWeatherGasEffect("H2S", 0.003f) },
          GridCloudPush = 0.72f,
          GridGases = new[] { new PlanetaryWeatherGasEffect("H2S", 0.006f) },
        },
        new()
        {
          Kind = PlanetaryWeatherKind.AmmoniaCloudBelt,
          Support = idx => idx.AmmoniaCloud,
          SpawnWeight = idx => idx.AmmoniaCloud * 1.0f,
          FrontTypeFor = _ => PlanetaryFrontType.WarmFront,
          PressureAnomalyPerIntensity = -4.5f,
          PrimaryFormula = "H3N",
          GridAffinity = PlanetaryGridAffinity.Moisture,
          DisplayColor = (0.76f, 0.82f, 0.66f, 0.46f),
          SampleCloud = 0.8f,
          SampleAcid = 0.25f,
          SampleGases = new[] { new PlanetaryWeatherGasEffect("H3N", 0.004f) },
          GridCloudPush = 0.86f,
          GridGases = new[] { new PlanetaryWeatherGasEffect("H3N", 0.006f) },
        },
        new()
        {
          Kind = PlanetaryWeatherKind.SulfideDustFront,
          Support = idx => idx.DustPotential * idx.SulfurAerosol,
          SpawnWeight = idx => idx.DustPotential * idx.SulfurAerosol * 1.3f,
          FrontTypeFor = roll => roll < 0.5f ? PlanetaryFrontType.WarmFront : PlanetaryFrontType.SquallLine,
          PressureAnomalyPerIntensity = -12.0f,
          PrimaryFormula = "H2S",
          IsStorm = true,
          IsHazard = true,
          SurfaceAffinity = PlanetarySurfaceAffinity.Dry,
          GridAffinity = PlanetaryGridAffinity.TemperatureContrast,
          SurfaceAffinityStrength = 0.5f,
          DisplayColor = (0.88f, 0.56f, 0.24f, 0.54f),
          SampleCloud = 0.9f,
          SampleWind = 1.4f,
          SampleLightning = 0.65f,
          SampleGases = new[] { new PlanetaryWeatherGasEffect("H2S", 0.008f) },
          GridCloudPush = 0.72f,
          GridGases = new[] { new PlanetaryWeatherGasEffect("H2S", 0.006f) },
          Feedback = SulfideDustFeedback,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.SkyfireSquall,
          Support = idx => idx.FlammableStormPotential,
          SpawnWeight = idx => idx.FlammableStormPotential * 2.0f,
          FrontTypeFor = _ => PlanetaryFrontType.SquallLine,
          PressureAnomalyPerIntensity = -14.0f,
          SquallTempAnomalyC = 9.0f,
          PrimaryFormula = "CH4",
          IsStorm = true,
          IsHazard = true,
          DisplayColor = (1.0f, 0.40f, 0.14f, 0.60f),
          SampleCloud = 0.7f,
          SampleWind = 1.1f,
          SampleLightning = 0.95f,
          GridCloudPush = 0.65f,
          // Combustion products drift downwind.
          GridGases = new[] { new PlanetaryWeatherGasEffect("O2S", 0.004f), new PlanetaryWeatherGasEffect("CO2", 0.004f) },
          Feedback = SkyfireFeedback,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.CryoFrostFront,
          Support = idx => idx.CryoFrostPotential,
          SpawnWeight = idx => idx.CryoFrostPotential * 0.9f,
          LatitudeBand = PlanetaryWeatherLatitudeBand.Polar,
          FrontTypeFor = _ => PlanetaryFrontType.ColdFront,
          PressureAnomalyPerIntensity = 4.0f,
          PrimaryFormula = "H2O",
          SurfaceAffinity = PlanetarySurfaceAffinity.Ice,
          GridAffinity = PlanetaryGridAffinity.TemperatureContrast,
          SurfaceAffinityStrength = 0.35f,
          FavorsWinter = true,
          DisplayColor = (0.82f, 0.92f, 1.0f, 0.46f),
          SampleCloud = 0.6f,
          SamplePrecipitation = 0.55f,
          SampleWind = 0.35f,
          GridCloudPush = 0.70f,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.TholinSmog,
          Support = idx => idx.TholinSmogPotential,
          SpawnWeight = idx => idx.TholinSmogPotential * 0.8f,
          PressureAnomalyPerIntensity = -1.5f,
          PrimaryFormula = "CH4",
          NeedsSunlight = true,
          DisplayColor = (0.84f, 0.52f, 0.22f, 0.48f),
          SampleCloud = 0.6f,
          GridCloudPush = 0.62f,
          // Photolysis thins CH4 and releases H2 under the smog.
          GridGases = new[] { new PlanetaryWeatherGasEffect("CH4", -0.003f), new PlanetaryWeatherGasEffect("H2", 0.002f) },
          Feedback = TholinSmogFeedback,
        },
        new()
        {
          Kind = PlanetaryWeatherKind.ChlorineFogBank,
          Support = idx => idx.ChlorineFogPotential,
          SpawnWeight = idx => idx.ChlorineFogPotential * 1.2f,
          // Dense fog banks settle under stagnant highs.
          PressureAnomalyPerIntensity = 2.5f,
          PrimaryFormula = "Cl2",
          IsHazard = true,
          DisplayColor = (0.72f, 0.92f, 0.20f, 0.52f),
          SampleCloud = 0.35f,
          SampleAcid = 0.6f,
          // No fixed Cl2 perturbation: the map-side WeatherDef concentrates the planet's own Cl2
          // (enrichment), so fog never adds chlorine a planet doesn't have.
          GridCloudPush = 0.40f,
          Feedback = ChlorineFogFeedback,
        },
      };

      var byKind = new PlanetaryWeatherKindProfile[Enum.GetValues(typeof(PlanetaryWeatherKind)).Length];
      foreach (var p in list)
      {
        int i = (int)p.Kind;
        if (i < 0 || i >= byKind.Length || byKind[i] != null)
          throw new InvalidOperationException($"Bad or duplicate weather kind profile: {p.Kind}");
        byKind[i] = p;
      }
      for (int i = 0; i < byKind.Length; i++)
        if (byKind[i] == null)
          throw new InvalidOperationException($"No weather kind profile for {(PlanetaryWeatherKind)i}");
      return byKind;
    }

    // ── Feedback ─────────────────────────────────────────────────────────────────
    // Gases removed from the air land on the ground under the system as deposits (see PlanetaryDepositMaterials).

    private static void AcidRainFeedback(PlanetaryWeatherFeedbackContext c)
    {
      // Wet deposition scrubs SO2 (O2S), Cl2, and H2O out of the sky.
      var planet = c.Planet; var p = c.Params; double k = c.AreaScale * c.DtSeconds;
      c.RainOut("O2S", PlanetaryDepositMaterials.Sulfate, Math.Min(planet.MolesOf("O2S") * 0.25, p.AcidRainSO2ScrubMolPerSec * k));
      c.RainOut("Cl2", PlanetaryDepositMaterials.Chloride, Math.Min(planet.MolesOf("Cl2") * 0.25, p.AcidRainCl2ScrubMolPerSec * k));
      c.RainOut("H2O", PlanetaryDepositMaterials.Water, Math.Min(planet.MolesOf("H2O") * 0.1, p.AcidRainH2OScrubMolPerSec * k));
    }

    private static void WaterCycloneFeedback(PlanetaryWeatherFeedbackContext c)
    {
      // Condenses excess H2O above canonical equilibrium and washes out trace SO2.
      var planet = c.Planet; var p = c.Params; double k = c.AreaScale * c.DtSeconds;
      double h2oCanon = planet.CanonicalFraction("H2O");
      double h2oFrac = planet.Fraction("H2O");
      if (h2oFrac > h2oCanon + 0.002 && planet.MolesOf("H2O") > 0)
      {
        double excess = (h2oFrac - h2oCanon) * planet.TotalMol;
        c.RainOut("H2O", PlanetaryDepositMaterials.Water, Math.Min(excess * 0.25, p.WaterCycloneCondenseMolPerSec * k));
      }
      c.RainOut("O2S", PlanetaryDepositMaterials.Sulfate, Math.Min(planet.MolesOf("O2S") * 0.1, p.WaterCycloneWashoutMolPerSec * k));
    }

    private static void SulfideDustFeedback(PlanetaryWeatherFeedbackContext c)
    {
      // Dust storms stir surface sulfide volatiles slightly when H2S is below canonical level.
      var planet = c.Planet;
      double h2sCanon = planet.CanonicalFraction("H2S");
      if (h2sCanon > 0 && planet.Fraction("H2S") < h2sCanon)
      {
        double deficit = Math.Clamp(1.0 - planet.Fraction("H2S") / h2sCanon, 0.0, 1.0);
        double emit = c.Params.DustH2SEmissionMolPerSec * deficit * c.AreaScale * c.DtSeconds;
        if (emit > 0) planet.ApplyDelta("H2S", emit, PlanetaryAtmosphere.LedgerWeather);
      }
    }

    private static void SkyfireFeedback(PlanetaryWeatherFeedbackContext c)
    {
      // Dry lightning in a flammable atmosphere burns fuel + O2 into CO2/O2S/H2O.
      var planet = c.Planet;
      float risk = planet.FlammabilityRisk();
      if (risk <= 0.15f) return;
      double fuelTotal = 0;
      foreach (var f in PlanetaryAtmosphere.Combustion.Keys) fuelTotal += planet.Fraction(f);
      if (fuelTotal <= 0) return;
      double burnTotal = c.Params.SkyfireSquallBurnMolPerSec * risk * c.AreaScale * c.DtSeconds;
      foreach (var fuel in PlanetaryAtmosphere.Combustion.Keys)
      {
        double share = planet.Fraction(fuel) / fuelTotal;
        if (share > 0) planet.ApplyCombustion(fuel, burnTotal * share, PlanetaryAtmosphere.LedgerWeather);
      }
    }

    private static void TholinSmogFeedback(PlanetaryWeatherFeedbackContext c)
    {
      // CH4 photolysis: carbon settles out as tholin, hydrogen is released (and escapes).
      var planet = c.Planet;
      if (planet.MolesOf("CH4") <= 0) return;
      double used = c.RainOut("CH4", PlanetaryDepositMaterials.Tholin,
        Math.Min(planet.MolesOf("CH4") * 0.05, c.Params.TholinCH4PhotolysisMolPerSec * c.AreaScale * c.DtSeconds));
      if (used > 0) planet.ApplyDelta("H2", used * c.Params.TholinH2PerCH4, PlanetaryAtmosphere.LedgerWeather);
    }

    private static void ChlorineFogFeedback(PlanetaryWeatherFeedbackContext c)
    {
      // Ground-hugging Cl2 reacts with surface minerals and is deposited as chloride salts.
      c.RainOut("Cl2", PlanetaryDepositMaterials.Chloride,
        Math.Min(c.Planet.MolesOf("Cl2") * 0.25, c.Params.ChlorineFogDepositionMolPerSec * c.AreaScale * c.DtSeconds));
    }
  }
}
