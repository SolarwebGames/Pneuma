using System;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Frontal boundary structure carried by a moving planetary weather system.</summary>
  public enum PlanetaryFrontType
  {
    None = 0,
    ColdFront = 1,
    WarmFront = 2,
    OccludedFront = 3,
    SquallLine = 4,
  }

  /// <summary>
  /// One tracked macro-scale weather system (cyclone, warm/cold front, dust storm, haze bank, or high-pressure ridge)
  /// moving across the planet's unit sphere in spherical coordinates (radians).
  /// </summary>
  public sealed class PlanetaryWeatherSystem
  {
    public const float HalfPi = MathF.PI * 0.5f;
    public const float TwoPi = MathF.PI * 2f;

    public int Id;
    public PlanetaryWeatherKind Kind;
    public PlanetaryFrontType FrontType;
    /// <summary>Latitude in radians [-π/2, π/2].</summary>
    public float LatitudeRad;
    /// <summary>Longitude in radians [-π, π).</summary>
    public float LongitudeRad;
    /// <summary>Angular radius of the system on the sphere (radians, typically 0.18..0.55).</summary>
    public float AngularRadiusRad;
    /// <summary>Elongation ratio along <see cref="OrientationRad"/> (1.0 = circular, 1.8..3.0 = elongated front band).</summary>
    public float AspectRatio = 1f;
    /// <summary>Orientation of the elongated frontal axis on the local tangent plane (radians from east).</summary>
    public float OrientationRad;
    /// <summary>Temperature anomaly carried by this front in °C (negative for cold fronts, positive for warm fronts).</summary>
    public float TemperatureAnomalyC;
    /// <summary>Current normalized strength (0..1), ramping up on cyclogenesis and decaying on dissipation.</summary>
    public float Intensity;
    /// <summary>Peak strength (0.35..1.0) reached during the mature phase.</summary>
    public float PeakIntensity;
    /// <summary>Center surface pressure anomaly in kPa (negative for low-pressure storms, positive for highs).</summary>
    public float PressureAnomalyKpa;
    /// <summary>Elapsed lifetime in simulation seconds (1 day = 1000 s).</summary>
    public float AgeSeconds;
    /// <summary>Total expected lifetime in simulation seconds.</summary>
    public float LifetimeSeconds;
    /// <summary>Intrinsic meridional drift (rad/s) added to planetary circulation.</summary>
    public float VelocityLatRadPerSec;
    /// <summary>Intrinsic zonal drift offset (rad/s) added to planetary circulation.</summary>
    public float VelocityLonRadPerSec;
    /// <summary>Dominant condensing or aerosol chemical formula (e.g. "H2O", "H2S", "OS2", "H3N", "CH4").</summary>
    public string PrimaryFormula = string.Empty;

    public bool IsExpired => AgeSeconds >= LifetimeSeconds || (AgeSeconds > LifetimeSeconds * 0.15f && Intensity <= 0.005f);

    /// <summary>Great-circle angular distance (radians) between two points on the unit sphere.</summary>
    public static float AngularDistanceRad(float latA, float lonA, float latB, float lonB)
    {
      float sinA = MathF.Sin(latA), cosA = MathF.Cos(latA);
      float sinB = MathF.Sin(latB), cosB = MathF.Cos(latB);
      float cosD = sinA * sinB + cosA * cosB * MathF.Cos(lonA - lonB);
      return MathF.Acos(Math.Clamp(cosD, -1f, 1f));
    }

    /// <summary>
    /// Smooth radial/anisotropic influence (0..1) of this system at a given latitude/longitude.
    /// Elongated fronts (<see cref="AspectRatio"/> &gt; 1) stretch along <see cref="OrientationRad"/>.
    /// </summary>
    public float InfluenceAt(float latRad, float lonRad)
    {
      if (Intensity <= 0f || AngularRadiusRad <= 1e-4f) return 0f;
      float aspect = AspectRatio < 1f ? 1f : AspectRatio;
      float maxReach = AngularRadiusRad * aspect;
      // Great-circle distance is never less than the latitude difference, so a point that far off in
      // latitude alone is out of reach. The 2e-3 rad margin covers acos's float error at these
      // distances, so this returns 0 only where the full test below would too (it saves the trig on
      // most of the planet for callers that scan every cell).
      if (MathF.Abs(latRad - LatitudeRad) > maxReach + 2e-3f) return 0f;
      float dist = AngularDistanceRad(LatitudeRad, LongitudeRad, latRad, lonRad);
      if (dist >= maxReach) return 0f;

      float normDist;
      if (aspect <= 1.05f)
      {
        normDist = dist / AngularRadiusRad;
      }
      else
      {
        // Project local offset onto front's (along, across) tangent axes.
        float dLat = latRad - LatitudeRad;
        float dLon = WrapLongitude(lonRad - LongitudeRad) * MathF.Max(0.2f, MathF.Cos(LatitudeRad));
        float cosO = MathF.Cos(OrientationRad);
        float sinO = MathF.Sin(OrientationRad);
        float along = dLon * cosO + dLat * sinO;
        float across = -dLon * sinO + dLat * cosO;

        float rAlong = AngularRadiusRad * aspect;
        float rAcross = AngularRadiusRad / MathF.Pow(aspect, 0.35f);
        normDist = MathF.Sqrt((along * along) / (rAlong * rAlong) + (across * across) / (rAcross * rAcross));
      }

      if (normDist >= 1f) return 0f;
      float t = 1f - normDist;
      float radial = t * t * (3f - 2f * t);
      return radial * Intensity;
    }

    /// <summary>
    /// Computes the zonal (east-west) angular velocity in rad/s from a 3-cell planetary circulation:
    /// Hadley trade winds (|lat| &lt; 30°: westward), Ferrel westerlies (30°..60°: eastward),
    /// Polar easterlies (|lat| &gt; 60°: westward).
    /// </summary>
    public static float ZonalCirculationRadPerSec(float latRad, float dynamicEnergy)
    {
      float absDeg = MathF.Abs(latRad) * (180f / MathF.PI);
      // Base speed ~0.35 rad/day (~20° longitude per day) scaled by dynamic energy.
      float baseSpeed = (0.35f / (float)PlanetaryParams.SecondsPerDay) * MathF.Max(0.25f, dynamicEnergy);

      float band;
      if (absDeg < 30f)
      {
        // Tropical trade winds: westward (-), tapering near 30° subtropical ridge.
        band = -MathF.Cos((absDeg / 30f) * HalfPi) * 0.9f - 0.15f;
      }
      else if (absDeg < 60f)
      {
        // Mid-latitude westerlies: eastward (+), peaking around 45°.
        float u = (absDeg - 30f) / 30f;
        band = MathF.Sin(u * MathF.PI) * 1.15f + 0.15f;
      }
      else
      {
        // Polar easterlies: westward (-).
        float u = Math.Clamp((absDeg - 60f) / 30f, 0f, 1f);
        band = -MathF.Sin(u * HalfPi) * 0.7f - 0.1f;
      }

      // Guard against division near poles; cap angular speed.
      float cosLat = MathF.Max(0.25f, MathF.Cos(latRad));
      return Math.Clamp(baseSpeed * band / cosLat, -0.0025f, 0.0025f);
    }

    /// <summary>
    /// Realistic baroclinic propagation speed factor: dense cold fronts and squall lines advance faster
    /// (~1.25–1.35×) than overrunning warm fronts (~0.75×).
    /// </summary>
    public static float FrontSpeedMultiplier(PlanetaryFrontType front) => front switch
    {
      PlanetaryFrontType.ColdFront => 1.25f,
      PlanetaryFrontType.SquallLine => 1.35f,
      PlanetaryFrontType.WarmFront => 0.75f,
      PlanetaryFrontType.OccludedFront => 0.95f,
      _ => 1.0f,
    };

    /// <summary>Advances position, age, and intensity by <paramref name="dtSeconds"/>.</summary>
    public void Advance(double dtSeconds, float dynamicEnergy, float chemicalSupport)
    {
      if (dtSeconds <= 0) return;
      float dt = (float)dtSeconds;
      AgeSeconds += dt;

      // Advect on sphere (scaled by realistic front propagation speed).
      float speedMult = FrontSpeedMultiplier(FrontType);
      float dLon = (ZonalCirculationRadPerSec(LatitudeRad, dynamicEnergy) * speedMult + VelocityLonRadPerSec) * dt;
      float dLat = VelocityLatRadPerSec * dt;

      LongitudeRad = WrapLongitude(LongitudeRad + dLon);
      LatitudeRad += dLat;

      // Reflect gently away from poles so storms don't pile up at ±90°.
      const float maxLat = HalfPi - 0.12f;
      if (LatitudeRad > maxLat)
      {
        LatitudeRad = maxLat - (LatitudeRad - maxLat);
        VelocityLatRadPerSec = -MathF.Abs(VelocityLatRadPerSec);
      }
      else if (LatitudeRad < -maxLat)
      {
        LatitudeRad = -maxLat - (LatitudeRad + maxLat);
        VelocityLatRadPerSec = MathF.Abs(VelocityLatRadPerSec);
      }

      // Lifecycle envelope: 18% ramp-up, mature plateau, 25% decay.
      float lifeFrac = LifetimeSeconds > 1f ? AgeSeconds / LifetimeSeconds : 1f;
      float envelope;
      if (lifeFrac < 0.18f)
        envelope = lifeFrac / 0.18f;
      else if (lifeFrac > 0.75f)
        envelope = MathF.Max(0f, (1f - lifeFrac) / 0.25f);
      else
        envelope = 1f;

      // If supporting chemistry drops away (e.g. SO2 scrubbed or terraforming removed H2S), starve the front faster.
      if (!PlanetaryWeatherKinds.Get(Kind).IsCalm && chemicalSupport < 0.12f)
      {
        float starveRate = (0.12f - chemicalSupport) / 0.12f;
        AgeSeconds += dt * (1.5f * starveRate);
      }

      float targetIntensity = PeakIntensity * envelope * Math.Clamp(0.35f + 0.65f * chemicalSupport, 0f, 1f);
      float k = 1f - MathF.Exp(-dt / 120f);
      Intensity = Math.Clamp(Intensity + (targetIntensity - Intensity) * k, 0f, 1f);
    }

    public PlanetaryWeatherSystem Clone() => new()
    {
      Id = Id,
      Kind = Kind,
      FrontType = FrontType,
      LatitudeRad = LatitudeRad,
      LongitudeRad = LongitudeRad,
      AngularRadiusRad = AngularRadiusRad,
      AspectRatio = AspectRatio,
      OrientationRad = OrientationRad,
      TemperatureAnomalyC = TemperatureAnomalyC,
      Intensity = Intensity,
      PeakIntensity = PeakIntensity,
      PressureAnomalyKpa = PressureAnomalyKpa,
      AgeSeconds = AgeSeconds,
      LifetimeSeconds = LifetimeSeconds,
      VelocityLatRadPerSec = VelocityLatRadPerSec,
      VelocityLonRadPerSec = VelocityLonRadPerSec,
      PrimaryFormula = PrimaryFormula,
    };

    public static float WrapLongitude(float lonRad)
    {
      float wrapped = (lonRad + MathF.PI) % TwoPi;
      if (wrapped < 0f) wrapped += TwoPi;
      return wrapped - MathF.PI;
    }
  }
}
