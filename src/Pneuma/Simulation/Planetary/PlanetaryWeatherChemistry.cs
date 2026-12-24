using System;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Macro-scale planet-wide weather system categories driven by atmospheric chemistry.</summary>
  public enum PlanetaryWeatherKind
  {
    ClearHigh = 0,
    WaterCyclone = 1,
    AcidRainFront = 2,
    SulfurHazeBank = 3,
    AmmoniaCloudBelt = 4,
    SulfideDustFront = 5,
    SkyfireSquall = 6,
    CryoFrostFront = 7,
    TholinSmog = 8,
    ChlorineFogBank = 9,
  }

  /// <summary>
  /// Dimensionless weather-regime drivers (0..1, except DynamicEnergy which can exceed 1 on dense worlds)
  /// derived from a planet's current atmospheric composition, pressure, temperature, and flammability.
  /// </summary>
  public struct PlanetaryWeatherIndices
  {
    /// <summary>Baroclinic/convective energy scaling with surface pressure. 0 in vacuum (&lt;5 kPa), ~1 at 101 kPa.</summary>
    public float DynamicEnergy;
    /// <summary>Condensable water-vapor availability for Earth-like rain, snow, and cyclones.</summary>
    public float WaterCycle;
    /// <summary>Sulfur aerosol loading from H2S and SO2 (O2S).</summary>
    public float SulfurAerosol;
    /// <summary>Ammonia / ammonium-hydrosulfide cloud-deck potential from H3N.</summary>
    public float AmmoniaCloud;
    /// <summary>Acid precipitation potential from SO2 (O2S) or Cl2 with moisture (or dense SO2 mist).</summary>
    public float AcidRainPotential;
    /// <summary>Atmospheric ignition / skyfire storm potential from fuel + oxidizer flammability risk.</summary>
    public float FlammableStormPotential;
    /// <summary>Aeolian dust-storm potential (dense, dry air).</summary>
    public float DustPotential;
    /// <summary>Cold-surface frost and ice-crystal precipitation potential.</summary>
    public float CryoFrostPotential;
    /// <summary>
    /// Photochemical tholin smog potential: UV photolysis of CH4 (with N2) into orange organic haze.
    /// Free O2 quenches the pathway (radicals oxidize to CO/CO2 instead), so oxygenation clears it.
    /// </summary>
    public float TholinSmogPotential;
    /// <summary>Dense, ground-hugging Cl2 fog potential.</summary>
    public float ChlorineFogPotential;
  }

  /// <summary>
  /// Optical sky-tint profile derived from atmospheric chemistry. Allows a planet's sky and aurora
  /// to evolve smoothly as its atmosphere is terraformed.
  /// </summary>
  public struct PlanetarySkyTint
  {
    public float SkyR;
    public float SkyG;
    public float SkyB;
    /// <summary>0 = clear Rayleigh sky (Earth-like N2/O2), 1 = thick chemical haze (Titan/Ketha/SO2/Cl2).</summary>
    public float HazeStrength;
    /// <summary>0 = oxygen-free N2/H2 violet-rose aurora, 1 = Earth-like O2 green-red aurora.</summary>
    public float OxygenAuroraWeight;
  }

  /// <summary>
  /// Pure, deterministic chemistry-to-weather evaluator for <see cref="PlanetaryAtmosphere"/>.
  /// </summary>
  public static class PlanetaryWeatherChemistry
  {
    /// <summary>Minimum surface pressure (kPa) required to sustain planetary weather systems.</summary>
    public const float VacuumCutoffKpa = 5f;

    public static (PlanetaryWeatherIndices indices, PlanetarySkyTint skyTint) Evaluate(PlanetaryAtmosphere planet)
    {
      if (planet == null)
        return (default, DefaultClearSky());

      float pressureKpa = planet.PressureKpa;
      float tempK = planet.TemperatureK;

      float h2o = (float)planet.Fraction("H2O");
      float h2s = (float)planet.Fraction("H2S");
      float ch4 = (float)planet.Fraction("CH4");
      float h3n = (float)planet.Fraction("H3N");
      float so2 = (float)planet.Fraction("O2S");
      float cl2 = (float)planet.Fraction("Cl2");
      float o2 = (float)planet.Fraction("O2");
      float co2 = (float)planet.Fraction("CO2");
      float flammability = planet.FlammabilityRisk();

      // 1. Dynamic energy: 0 below 5 kPa, ~1.0 at 101 kPa, up to ~1.5 on thick atmospheres.
      float pressureGate = SmoothStep(VacuumCutoffKpa, 35f, pressureKpa);
      float dynamicEnergy = pressureGate * MathF.Min(1.5f, MathF.Pow(MathF.Max(0f, pressureKpa) / 101.325f, 0.45f));

      // 2. Water cycle: compare H2O partial pressure against approximate saturation vapor pressure.
      // Buck/Magnus approximation (kPa) valid across ~240..330 K.
      float tempC = Math.Clamp(tempK - 273.15f, -50f, 60f);
      float satVaporKpa = 0.61078f * MathF.Exp(17.27f * tempC / (tempC + 237.3f));
      float h2oPartialKpa = h2o * pressureKpa;
      float relHumidity = satVaporKpa > 1e-4f ? h2oPartialKpa / satVaporKpa : 0f;
      // Earth's ~1% H2O at 101 kPa (~1.01 kPa vs ~2.3 kPa sat at 20C -> RH ~0.44) gives strong water cycle (~0.75).
      float waterCycle = pressureGate * SmoothStep(0.05f, 0.55f, relHumidity);

      // 3. Sulfur aerosol (H2S photochemical haze + SO2 volcanic/skyfire haze).
      float sulfurAerosol = pressureGate * Clamp01(
        SmoothStep(0.005f, 0.10f, h2s) * 0.9f +
        SmoothStep(0.0005f, 0.015f, so2) * 0.9f);

      // 4. Ammonia cloud deck (NH3 / NH4HS clouds).
      float nh3Boost = 1f + 0.35f * SmoothStep(0.01f, 0.08f, h2s);
      float ammoniaCloud = pressureGate * Clamp01(SmoothStep(0.004f, 0.035f, h3n) * nh3Boost);

      // 5. Acid rain potential: SO2 (O2S) or Cl2 with water vapor (or dense SO2 aerosol mist).
      float acidPrecursor = SmoothStep(0.0002f, 0.006f, so2 + 2.5f * cl2);
      float acidMoisture = MathF.Max(SmoothStep(0.001f, 0.008f, h2o), 0.35f * SmoothStep(0.003f, 0.015f, so2));
      float acidRain = pressureGate * Clamp01(acidPrecursor * acidMoisture);

      // 6. Flammable storm potential (skyfire squalls).
      float flammableStorm = pressureGate * SmoothStep(0.12f, 0.65f, flammability);

      // 7. Dust potential: dry, dense atmospheres lift surface dust (especially sulfide dust on Ketha).
      float dryness = 1f - SmoothStep(0.15f, 0.65f, waterCycle);
      float dustPotential = pressureGate * Clamp01(dryness * MathF.Min(1.2f, dynamicEnergy) * (0.45f + 0.55f * sulfurAerosol + 0.25f * SmoothStep(0.05f, 0.25f, co2)));

      // 8. Cryo frost potential: cold atmospheres with condensable H2O or sulfur-rimmed frost.
      // Falls from 1 at 272 K to 0 at 302 K. Uses the planet's mean temperature, so temperate worlds
      // keep some (polar) frost: Earth at 290 K ≈ 0.35, Ketha at 285 K ≈ 0.6.
      float coldFactor = SmoothStep(302f, 272f, tempK);
      float condensables = MathF.Max(waterCycle, sulfurAerosol * 0.7f);
      float cryoFrost = pressureGate * Clamp01(coldFactor * (0.35f + 0.65f * condensables));

      // 9. Tholin smog: CH4 photolysis needs a reducing sky; O2 above ~1% quenches it, N2 helps (nitrile tholins).
      float n2 = (float)planet.Fraction("N2");
      float oxicQuench = 1f - SmoothStep(0.005f, 0.04f, o2);
      float tholinSmog = pressureGate * Clamp01(SmoothStep(0.01f, 0.08f, ch4) * oxicQuench * (0.7f + 0.3f * SmoothStep(0.1f, 0.5f, n2)));

      // 10. Chlorine fog: Cl2 is ~2.4x denser than air and pools as a yellow-green ground fog.
      // Forms from ~0.1% background Cl2, while native life can still ride out a passing fog.
      float chlorineFog = pressureGate * SmoothStep(0.0003f, 0.003f, cl2);

      var indices = new PlanetaryWeatherIndices
      {
        DynamicEnergy = dynamicEnergy,
        WaterCycle = waterCycle,
        SulfurAerosol = sulfurAerosol,
        AmmoniaCloud = ammoniaCloud,
        AcidRainPotential = acidRain,
        FlammableStormPotential = flammableStorm,
        DustPotential = dustPotential,
        CryoFrostPotential = cryoFrost,
        TholinSmogPotential = tholinSmog,
        ChlorineFogPotential = chlorineFog,
      };

      // Sky tint calculation:
      // Clear N2/O2 sky is neutral white (1, 1, 1) with HazeStrength = 0 so vanilla Earth weather colors pass through untouched.
      // Ketha's CH4 + H2S + H3N haze tints olive-amber (1.0, 0.86, 0.62); SO2 shifts sickly yellow-grey; Cl2 shifts yellow-green.
      float kethaHaze = Clamp01(
        0.55f * SmoothStep(0.005f, 0.09f, h2s) +
        0.35f * SmoothStep(0.008f, 0.08f, ch4) +
        0.20f * SmoothStep(0.004f, 0.035f, h3n));
      float so2Haze = SmoothStep(0.0004f, 0.012f, so2);
      float cl2Haze = SmoothStep(0.0005f, 0.01f, cl2);

      float totalHaze = pressureGate * Clamp01(MathF.Max(kethaHaze, MathF.Max(so2Haze * 0.9f, cl2Haze * 0.9f)));

      float r = 1f, g = 1f, b = 1f;
      if (totalHaze > 1e-4f)
      {
        float wKetha = kethaHaze + 1e-5f;
        float wSo2 = so2Haze * 1.1f;
        float wCl2 = cl2Haze * 1.3f;
        float wSum = wKetha + wSo2 + wCl2;

        float hr = (wKetha * 1.00f + wSo2 * 0.92f + wCl2 * 0.78f) / wSum;
        float hg = (wKetha * 0.86f + wSo2 * 0.88f + wCl2 * 0.96f) / wSum;
        float hb = (wKetha * 0.62f + wSo2 * 0.56f + wCl2 * 0.52f) / wSum;

        r = Lerp(1f, hr, totalHaze);
        g = Lerp(1f, hg, totalHaze);
        b = Lerp(1f, hb, totalHaze);
      }

      var skyTint = new PlanetarySkyTint
      {
        SkyR = r,
        SkyG = g,
        SkyB = b,
        HazeStrength = totalHaze,
        OxygenAuroraWeight = SmoothStep(0.02f, 0.16f, o2),
      };

      return (indices, skyTint);
    }

    /// <summary>Returns the chemical support (0..1) for a given weather kind under the current indices.</summary>
    public static float SupportFor(PlanetaryWeatherKind kind, in PlanetaryWeatherIndices idx) =>
      PlanetaryWeatherKinds.Get(kind).Support(idx);

    private static PlanetarySkyTint DefaultClearSky() => new()
    {
      SkyR = 1f,
      SkyG = 1f,
      SkyB = 1f,
      HazeStrength = 0f,
      OxygenAuroraWeight = 1f,
    };

    private static float SmoothStep(float edge0, float edge1, float x) => PlanetaryAtmosphere.SmoothStep(edge0, edge1, x);
    private static float Clamp01(float v) => v < 0f ? 0f : v > 1f ? 1f : v;
    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
  }
}
