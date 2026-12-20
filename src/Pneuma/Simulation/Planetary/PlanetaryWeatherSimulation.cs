using System;
using System.Collections.Generic;
using System.Linq;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Tunable parameters for <see cref="PlanetaryWeatherSimulation"/>.</summary>
  public sealed class PlanetaryWeatherParams
  {
    /// <summary>Base number of concurrent globe-spanning weather systems at DynamicEnergy = 1.</summary>
    public int BaseSystemCount = 6;
    public int MaxSystemCount = 10;

    /// <summary>Mean interval (simulation days) between new system spawns when below target count.</summary>
    public double SpawnTauDays = 0.45;

    // Two-way atmospheric feedback rates (mol/s per unit of full-intensity system).
    public double AcidRainSO2ScrubMolPerSec = 45.0;
    public double AcidRainH2OScrubMolPerSec = 45.0;
    public double AcidRainCl2ScrubMolPerSec = 25.0;
    public double WaterCycloneCondenseMolPerSec = 60.0;
    public double WaterCycloneWashoutMolPerSec = 10.0;
    public double DustH2SEmissionMolPerSec = 4.0;
    public double SkyfireSquallBurnMolPerSec = 90.0;
    /// <summary>CH4 photolysed into tholin aerosol (falls out as solid organics) per full-intensity smog system.</summary>
    public double TholinCH4PhotolysisMolPerSec = 6.0;
    /// <summary>H2 released per mol CH4 photolysed (CH4 -> (CH)n tholin + 1.5 H2).</summary>
    public double TholinH2PerCH4 = 1.5;
    /// <summary>Cl2 lost to surface chlorination (regolith salts) per full-intensity chlorine fog system.</summary>
    public double ChlorineFogDepositionMolPerSec = 8.0;

    /// <summary>Axial tilt (radians) driving seasonal sun declination. ~23.4° by default.</summary>
    public float AxialTiltRad = 0.41f;
    /// <summary>Days per year (RimWorld: 60).</summary>
    public double YearDays = 60.0;
    /// <summary>Candidate sites drawn when a new system prefers a surface or season (the best-suited is likely picked).</summary>
    public int SpawnSiteCandidates = 4;

    /// <summary>
    /// Surface water evaporation time scale (days) under a sun straight overhead; slower at low sun,
    /// in cold air, and not at all on ice or at night.
    /// </summary>
    public double SurfaceWaterEvaporationTauDays = 4.0;

    /// <summary>Two systems merge when their centres are closer than this fraction of their summed radii.</summary>
    public float MergeOverlapFraction = 0.5f;
  }

  /// <summary>Local weather state sampled at a specific planet coordinate (lat, lon).</summary>
  public sealed class LocalWeatherSample
  {
    public PlanetaryWeatherKind DominantKind = PlanetaryWeatherKind.ClearHigh;
    public PlanetaryFrontType DominantFrontType = PlanetaryFrontType.None;
    public int DominantSystemId = -1;
    public float SystemInfluence;
    public float PressureAnomalyKpa;
    public float TemperatureAnomalyC;
    public float WindBonus;
    public float CloudCover;
    public float GridCloudCover;
    public float ConvectiveCloud;
    public float Moisture;
    public float VerticalVelocity;
    public float WindLonRadPerSec;
    public float WindLatRadPerSec;
    public float PrecipitationRate;
    public float AcidIntensity;
    public float LightningRisk;
    public Dictionary<string, float> GasPerturbations { get; } = new();
  }

  /// <summary>Predicted arrival of an approaching planetary weather system.</summary>
  public readonly struct WeatherForecastEntry
  {
    public readonly int SystemId;
    public readonly PlanetaryWeatherKind Kind;
    public readonly float EtaDays;
    public readonly float PeakInfluence;
    public readonly float PressureDeltaKpa;

    public WeatherForecastEntry(int systemId, PlanetaryWeatherKind kind, float etaDays, float peakInfluence, float pressureDeltaKpa)
    {
      SystemId = systemId;
      Kind = kind;
      EtaDays = etaDays;
      PeakInfluence = peakInfluence;
      PressureDeltaKpa = pressureDeltaKpa;
    }
  }

  /// <summary>Serializable snapshot of <see cref="PlanetaryWeatherSimulation"/>.</summary>
  public sealed class PlanetaryWeatherState
  {
    public ulong RngState;
    /// <summary>Base seed of the grid's disturbance noise (0 in older saves: keep the constructor's).</summary>
    public ulong NoiseSeed;
    public int NextSystemId;
    public List<PlanetaryWeatherSystem> Systems = new();
    public PlanetaryAtmosphereGridState? GridState;
    public double SolarClockSeconds;
    public PlanetarySurfaceDepositsState? Deposits;
  }

  /// <summary>
  /// Globe-spanning planetary weather simulation coupled to a <see cref="PlanetaryAtmosphere"/>.
  /// Tracks moving storm systems, fronts, and pressure ridges on the unit sphere, evaluates local
  /// conditions and multi-day forecasts at any coordinate, and feeds chemical rainout/dust/combustion
  /// back into the planet's gas inventory.
  /// </summary>
  public sealed class PlanetaryWeatherSimulation
  {
    private readonly List<PlanetaryWeatherSystem> systems = new();
    private readonly List<(string formula, float delta)> gridGasScratch = new();
    private ulong rngState;
    private ulong noiseBaseSeed;
    private int nextSystemId = 1;

    public PlanetaryWeatherParams Params { get; set; } = new();
    public PlanetaryAtmosphereGrid Grid { get; } = new();

    /// <summary>Wind-advected texture reference map for renderers (visual only, not saved).</summary>
    public PlanetaryCloudFlowMap CloudFlow { get; } = new();

    /// <summary>What weather has deposited on the ground (sulfate, chloride, tholin, surface water), per grid cell.</summary>
    public PlanetarySurfaceDeposits Deposits { get; } = new();

    private readonly PlanetaryWeatherFeedbackContext feedbackContext = new();
    public PlanetaryWeatherIndices CurrentIndices { get; private set; }
    public PlanetarySkyTint CurrentSkyTint { get; private set; } = new()
    {
      SkyR = 1f,
      SkyG = 1f,
      SkyB = 1f,
      HazeStrength = 0f,
      OxygenAuroraWeight = 1f,
    };

    public IReadOnlyList<PlanetaryWeatherSystem> Systems => systems;

    /// <summary>Surface makeup used for geography-aware spawning and strength. Null = no geography.</summary>
    public PlanetarySurfaceMask? Surface { get; set; }

    /// <summary>Simulation time (seconds) driving the sun. Advances with <see cref="Step"/>; hosts may set it to match their clock.</summary>
    public double SolarClockSeconds { get; private set; }

    /// <summary>Sets the solar clock (e.g. RimWorld TicksAbs / 60) so the simulated sun matches the host's.</summary>
    public void SetSolarClock(double seconds) => SolarClockSeconds = seconds;

    /// <summary>Current sub-solar point (radians).</summary>
    public (float latRad, float lonRad) SubSolarPoint => PlanetarySun.SubSolarPoint(SolarClockSeconds, Params.AxialTiltRad, Params.YearDays);

    /// <summary>Instantaneous insolation (0 at night, 1 with the sun overhead) at a point.</summary>
    public float InsolationAt(float latRad, float lonRad)
    {
      var (subLat, subLon) = SubSolarPoint;
      return PlanetarySun.Insolation(latRad, lonRad, subLat, subLon);
    }

    /// <summary>
    /// Multiplier on a kind's chemical support at a site, from the surface below it and the season
    /// (1 when the kind has no surface or season preference).
    /// </summary>
    public float SiteFactor(PlanetaryWeatherKindProfile profile, float latRad, float lonRad)
    {
      float factor = 1f;
      if (Surface != null && profile.SurfaceAffinity != PlanetarySurfaceAffinity.None && profile.SurfaceAffinityStrength > 0f)
      {
        float s = profile.SurfaceAffinityStrength;
        factor *= (1f - s) + 1.5f * s * Surface.FractionAt(profile.SurfaceAffinity, latRad, lonRad);
      }
      if (profile.FavorsWinter)
      {
        float decl = SubSolarPoint.latRad;
        float daylight = Math.Clamp(PlanetarySun.DailyMeanInsolation(latRad, decl), 0f, 1f);
        factor *= 1.3f - 0.6f * daylight; // polar night 1.3x, equatorial sun 0.7x
      }
      return factor;
    }

    /// <summary>Fraction of a sunlight-driven kind's effect that applies at a point (residual haze at night).</summary>
    private float SunlightGate(PlanetaryWeatherKindProfile profile, float latRad, float lonRad)
    {
      if (!profile.NeedsSunlight) return 1f;
      float sun = InsolationAt(latRad, lonRad);
      return 0.2f + 0.8f * PlanetaryAtmosphere.SmoothStep(0f, 0.25f, sun);
    }

    public PlanetaryWeatherSimulation(ulong seed = 0x5EED_CAFE_1234_5678UL, PlanetaryWeatherParams? parameters = null)
    {
      rngState = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
      noiseBaseSeed = rngState ^ 0xD15C_0B0B_5EED_7A1EUL;
      if (parameters != null) Params = parameters;
    }

    /// <summary>Seeds an initial set of weather systems appropriate for the planet's starting chemistry.</summary>
    public void SeedInitialSystems(PlanetaryAtmosphere planet)
    {
      RefreshChemistry(planet);
      systems.Clear();
      int target = TargetSystemCount(CurrentIndices);
      for (int i = 0; i < target; i++)
      {
        var sys = CreateSystemForChemistry(planet, CurrentIndices, initial: true);
        if (sys != null) systems.Add(sys);
      }
      Grid.SeedFromChemistry(CurrentIndices, systems, Surface, SolarClockSeconds);
      CloudFlow.Reset();
    }

    /// <summary>Refreshes chemistry indices and sky tint without advancing time.</summary>
    public void RefreshChemistry(PlanetaryAtmosphere planet)
    {
      var (indices, tint) = PlanetaryWeatherChemistry.Evaluate(planet);
      CurrentIndices = indices;
      CurrentSkyTint = tint;
    }

    /// <summary>
    /// Recomputes derived grid fields (wind, vertical velocity, precipitation) from the current
    /// chemistry, systems, surface, and solar clock without advancing time.
    /// </summary>
    public void RefreshGridDerivedFields() =>
      Grid.RefreshDerivedFields(systems, CurrentIndices, Surface, SolarClockSeconds);

    /// <summary>Advances all planetary weather systems and applies two-way chemical feedback.</summary>
    public void Step(PlanetaryAtmosphere planet, double dtSeconds)
    {
      if (planet == null || dtSeconds <= 0) return;

      RefreshChemistry(planet);
      var idx = CurrentIndices;
      SolarClockSeconds += dtSeconds;

      // 1. Advance existing systems and remove expired ones.
      for (int i = systems.Count - 1; i >= 0; i--)
      {
        var s = systems[i];
        var profile = PlanetaryWeatherKinds.Get(s.Kind);
        float support = PlanetaryWeatherChemistry.SupportFor(s.Kind, idx) * SiteFactor(profile, s.LatitudeRad, s.LongitudeRad);
        // Grid-coupled cyclogenesis/cyclolysis: moisture-driven storms strengthen over moist air and weaken over dry interiors/high terrain.
        if (!profile.IsCalm && (profile.GridAffinity & PlanetaryGridAffinity.Moisture) != 0)
        {
          var gs = Grid.SampleBilinear(s.LatitudeRad, s.LongitudeRad);
          float moistMod = Math.Clamp(0.75f + 0.55f * gs.Moisture, 0.70f, 1.25f);
          float elevDrag = Surface != null ? (1f - 0.25f * Surface.Elevation[PlanetarySurfaceMask.CellAt(s.LatitudeRad, s.LongitudeRad)]) : 1f;
          support *= moistMod * elevDrag;
        }
        s.Advance(dtSeconds, idx.DynamicEnergy, support);
        if (s.IsExpired || idx.DynamicEnergy <= 0.01f)
          systems.RemoveAt(i);
      }

      // 1b. Overlapping systems merge (same front: one stronger system; cold + warm: occlusion).
      MergeOverlappingSystems();

      // 2. Apply two-way atmospheric chemistry feedback.
      ApplyAtmosphericFeedback(planet, dtSeconds);

      // 3. Step the global wind, vertical motion, moisture, temperature, cloud, and gas advection grid.
      Grid.Step(planet, systems, idx, dtSeconds, Surface, SolarClockSeconds, GridNoiseSeed());
      CloudFlow.Advance(Grid);

      // 4. Spawn new systems when below target count.
      int target = TargetSystemCount(idx);
      if (target > 0 && systems.Count < target)
      {
        double dtDays = dtSeconds / PlanetaryParams.SecondsPerDay;
        double spawnProb = 1.0 - Math.Exp(-dtDays / Math.Max(0.05, Params.SpawnTauDays));
        int missing = target - systems.Count;
        for (int i = 0; i < missing; i++)
        {
          if (NextFloat() < spawnProb)
          {
            var spawned = CreateSystemForChemistry(planet, idx, initial: false);
            if (spawned != null) systems.Add(spawned);
          }
        }
      }
    }

    /// <summary>Removes every active weather system (debug actions, tests). The grid keeps its state.</summary>
    public void ClearSystems() => systems.Clear();

    /// <summary>Spawns one new system chosen and placed by the current chemistry, geography and grid (as a natural spawn would).</summary>
    public PlanetaryWeatherSystem? SpawnNaturalSystem(PlanetaryAtmosphere planet)
    {
      RefreshChemistry(planet);
      var sys = CreateSystemForChemistry(planet, CurrentIndices, initial: false);
      if (sys != null) systems.Add(sys);
      return sys;
    }

    /// <summary>
    /// Merges overlapping systems of the same kind. A cold front meeting a warm front occludes; two
    /// systems with the same front type combine into one stronger, larger system. The stronger system
    /// survives and absorbs the other.
    /// </summary>
    private void MergeOverlappingSystems()
    {
      for (int i = 0; i < systems.Count; i++)
      {
        var a = systems[i];
        if (!PlanetaryWeatherKinds.Get(a.Kind).Mergeable) continue;
        for (int j = systems.Count - 1; j > i; j--)
        {
          var b = systems[j];
          if (b.Kind != a.Kind) continue;
          float dist = PlanetaryWeatherSystem.AngularDistanceRad(a.LatitudeRad, a.LongitudeRad, b.LatitudeRad, b.LongitudeRad);
          if (dist >= Params.MergeOverlapFraction * (a.AngularRadiusRad + b.AngularRadiusRad)) continue;

          bool occlusion = (a.FrontType == PlanetaryFrontType.ColdFront && b.FrontType == PlanetaryFrontType.WarmFront)
                        || (a.FrontType == PlanetaryFrontType.WarmFront && b.FrontType == PlanetaryFrontType.ColdFront);
          if (!occlusion && a.FrontType != b.FrontType) continue;

          var (keep, absorb) = a.Intensity >= b.Intensity ? (a, b) : (b, a);
          MergeInto(keep, absorb, occlusion);
          systems.Remove(absorb);
          if (absorb == a)
          {
            // The outer system was absorbed: restart the inner scan for the survivor at this index.
            a = keep;
            i = systems.IndexOf(keep);
            j = systems.Count;
          }
        }
      }
    }

    private static void MergeInto(PlanetaryWeatherSystem keep, PlanetaryWeatherSystem absorb, bool occlusion)
    {
      float wk = MathF.Max(0.01f, keep.Intensity), wa = MathF.Max(0.01f, absorb.Intensity);
      float total = wk + wa;

      // Intensity-weighted centre (longitude via the shorter way round).
      float dLon = PlanetaryWeatherSystem.WrapLongitude(absorb.LongitudeRad - keep.LongitudeRad);
      keep.LatitudeRad += (absorb.LatitudeRad - keep.LatitudeRad) * (wa / total);
      keep.LongitudeRad = PlanetaryWeatherSystem.WrapLongitude(keep.LongitudeRad + dLon * (wa / total));

      keep.AngularRadiusRad = Math.Clamp(MathF.Sqrt(keep.AngularRadiusRad * keep.AngularRadiusRad + absorb.AngularRadiusRad * absorb.AngularRadiusRad), 0.12f, 0.7f);
      keep.TemperatureAnomalyC = (keep.TemperatureAnomalyC * wk + absorb.TemperatureAnomalyC * wa) / total;
      keep.PressureAnomalyKpa = (keep.PressureAnomalyKpa * wk + absorb.PressureAnomalyKpa * wa) / total
                              + 0.3f * MathF.Min(keep.PressureAnomalyKpa, absorb.PressureAnomalyKpa) * (wa / total);
      keep.Intensity = MathF.Min(1f, keep.Intensity + 0.5f * absorb.Intensity);
      keep.PeakIntensity = MathF.Min(1f, MathF.Max(keep.PeakIntensity, absorb.PeakIntensity) + 0.15f * absorb.PeakIntensity);

      // Keep the longer remaining life.
      float keepLeft = keep.LifetimeSeconds - keep.AgeSeconds, absorbLeft = absorb.LifetimeSeconds - absorb.AgeSeconds;
      if (absorbLeft > keepLeft) keep.LifetimeSeconds = keep.AgeSeconds + absorbLeft;

      if (occlusion)
      {
        keep.FrontType = PlanetaryFrontType.OccludedFront;
        keep.AspectRatio = DefaultAspectRatio(PlanetaryFrontType.OccludedFront);
      }
    }

    /// <summary>Spawns a specific weather system at a chosen coordinate (debug actions, tests, incidents).</summary>
    public PlanetaryWeatherSystem SpawnSystemAt(
      PlanetaryWeatherKind kind,
      float latRad,
      float lonRad,
      float intensity = 0.85f,
      float radiusRad = 0.34f,
      float lifetimeDays = 3.5f,
      PlanetaryFrontType? frontType = null,
      float? tempAnomalyC = null)
    {
      var resolvedFront = frontType ?? DefaultFrontType(kind, latRad);
      float resolvedTemp = tempAnomalyC ?? DefaultTempAnomalyC(kind, resolvedFront, intensity);
      var sys = new PlanetaryWeatherSystem
      {
        Id = nextSystemId++,
        Kind = kind,
        FrontType = resolvedFront,
        LatitudeRad = Math.Clamp(latRad, -PlanetaryWeatherSystem.HalfPi + 0.12f, PlanetaryWeatherSystem.HalfPi - 0.12f),
        LongitudeRad = PlanetaryWeatherSystem.WrapLongitude(lonRad),
        AngularRadiusRad = Math.Clamp(radiusRad, 0.12f, 0.7f),
        AspectRatio = DefaultAspectRatio(resolvedFront),
        OrientationRad = DefaultOrientationRad(latRad),
        TemperatureAnomalyC = resolvedTemp,
        Intensity = Math.Clamp(intensity, 0.1f, 1f),
        PeakIntensity = Math.Clamp(intensity, 0.25f, 1f),
        PressureAnomalyKpa = DefaultPressureAnomaly(kind, intensity),
        AgeSeconds = (float)(lifetimeDays * PlanetaryParams.SecondsPerDay * 0.2),
        LifetimeSeconds = (float)(lifetimeDays * PlanetaryParams.SecondsPerDay),
        VelocityLatRadPerSec = 0f,
        VelocityLonRadPerSec = 0f,
        PrimaryFormula = PrimaryFormulaFor(kind),
      };
      systems.Add(sys);
      return sys;
    }

    /// <summary>
    /// Samples combined planetary weather influence (fronts + global advection grid) at a surface
    /// coordinate. With <paramref name="planet"/>, each gas perturbation is held within the planet's
    /// own share of that gas (see <see cref="LimitToPlanet"/>).
    /// </summary>
    public LocalWeatherSample SampleAt(float latRad, float lonRad, float localTempK = 288f, PlanetaryAtmosphere? planet = null)
    {
      var sample = SampleUnlimited(latRad, lonRad, localTempK);
      if (planet != null) LimitToPlanet(sample, planet);
      return sample;
    }

    /// <summary>
    /// Weather moves and concentrates the gases a planet has; it does not make them. A front's
    /// gas effects and the grid's advected anomalies are absolute shares (a sulfide front adds 0.8%
    /// H2S), so once terraforming had stripped the planet of hydrogen sulfide and methane, passing
    /// fronts and stale anomalies still put a quarter of a percent of each back into the sky. Each
    /// perturbation is held to ±(the planet's own share): weather can at most double a gas locally
    /// or clear it, and adds nothing the planet lacks. On a native world the shares dwarf the
    /// effects (12% H2S against 0.8%), so nothing changes there.
    /// </summary>
    public static void LimitToPlanet(LocalWeatherSample sample, PlanetaryAtmosphere planet)
    {
      if (sample.GasPerturbations.Count == 0) return;
      var keys = new List<string>(sample.GasPerturbations.Keys);
      foreach (string formula in keys)
      {
        float share = (float)planet.Fraction(formula);
        float delta = sample.GasPerturbations[formula];
        sample.GasPerturbations[formula] = Math.Clamp(delta, -share, share);
      }
    }

    private LocalWeatherSample SampleUnlimited(float latRad, float lonRad, float localTempK)
    {
      var sample = new LocalWeatherSample();
      float bestInf = 0f;
      float frontTempSum = 0f;

      var gridSample = Grid.SampleBilinear(latRad, lonRad);
      sample.GridCloudCover = gridSample.CloudDensity;
      sample.CloudCover = gridSample.CloudDensity;
      sample.ConvectiveCloud = gridSample.ConvectiveCloud;
      sample.Moisture = gridSample.Moisture;
      sample.VerticalVelocity = gridSample.VerticalVelocity;
      sample.WindLonRadPerSec = gridSample.WindLonRadPerSec;
      sample.WindLatRadPerSec = gridSample.WindLatRadPerSec;
      sample.PrecipitationRate = gridSample.PrecipitationRate * 0.45f;

      Grid.SampleGases(latRad, lonRad, gridGasScratch);
      foreach (var (formula, delta) in gridGasScratch)
        if (MathF.Abs(delta) > 1e-4f) AddPerturbation(sample.GasPerturbations, formula, delta);

      foreach (var s in systems)
      {
        var profile = PlanetaryWeatherKinds.Get(s.Kind);
        float inf = s.InfluenceAt(latRad, lonRad) * SunlightGate(profile, latRad, lonRad);
        if (inf <= 0.001f) continue;

        sample.PressureAnomalyKpa += s.PressureAnomalyKpa * inf;
        frontTempSum += s.TemperatureAnomalyC * inf;

        if (inf > bestInf)
        {
          bestInf = inf;
          sample.DominantKind = s.Kind;
          sample.DominantFrontType = s.FrontType;
          sample.DominantSystemId = s.Id;
          sample.SystemInfluence = inf;
        }

        sample.CloudCover = Math.Clamp(sample.CloudCover + profile.SampleCloud * inf, 0f, 1f);
        sample.PrecipitationRate = MathF.Min(1f, sample.PrecipitationRate + profile.SamplePrecipitation * inf);
        sample.AcidIntensity = MathF.Min(1f, sample.AcidIntensity + profile.SampleAcid * inf);
        sample.WindBonus += profile.SampleWind * inf;
        float lightning = localTempK > 275f ? profile.SampleLightning : profile.SampleLightningCold ?? profile.SampleLightning;
        sample.LightningRisk = MathF.Min(1f, sample.LightningRisk + lightning * inf);
        foreach (var g in profile.SampleGases)
          AddPerturbation(sample.GasPerturbations, g.Formula, g.PerInfluence * inf);
      }

      sample.TemperatureAnomalyC = Math.Clamp(gridSample.TempAnomalyC * 0.6f + frontTempSum * 0.85f, -14f, 14f);
      return sample;
    }

    /// <summary>
    /// Projects current systems forward up to <paramref name="horizonDays"/> (in 0.25-day steps)
    /// to predict approaching fronts at (<paramref name="latRad"/>, <paramref name="lonRad"/>).
    /// </summary>
    public List<WeatherForecastEntry> ForecastAt(float latRad, float lonRad, float horizonDays = 3f)
    {
      var results = new List<WeatherForecastEntry>();
      if (systems.Count == 0 || horizonDays <= 0f) return results;

      const float stepDays = 0.25f;
      double stepSec = stepDays * PlanetaryParams.SecondsPerDay;
      int steps = Math.Max(1, (int)MathF.Ceiling(horizonDays / stepDays));

      var clones = systems.Select(s => s.Clone()).ToList();
      var bestBySystem = new Dictionary<int, (PlanetaryWeatherKind kind, float firstEta, float peakInf, float pressure)>();

      // Record systems not currently dominant at t=0, or track their future peaks.
      var nowIds = new HashSet<int>();
      foreach (var s in systems)
        if (s.InfluenceAt(latRad, lonRad) > 0.25f) nowIds.Add(s.Id);

      for (int step = 1; step <= steps; step++)
      {
        float etaDays = step * stepDays;
        foreach (var c in clones)
        {
          float support = PlanetaryWeatherChemistry.SupportFor(c.Kind, CurrentIndices) * SiteFactor(PlanetaryWeatherKinds.Get(c.Kind), c.LatitudeRad, c.LongitudeRad);
          c.Advance(stepSec, CurrentIndices.DynamicEnergy, support);
          if (c.IsExpired || nowIds.Contains(c.Id)) continue;

          float inf = c.InfluenceAt(latRad, lonRad);
          if (inf < 0.15f) continue;

          if (!bestBySystem.TryGetValue(c.Id, out var prev))
          {
            bestBySystem[c.Id] = (c.Kind, etaDays, inf, c.PressureAnomalyKpa * inf);
          }
          else if (inf > prev.peakInf)
          {
            bestBySystem[c.Id] = (c.Kind, prev.firstEta, inf, c.PressureAnomalyKpa * inf);
          }
        }
      }

      foreach (var kv in bestBySystem.OrderBy(k => k.Value.firstEta))
      {
        results.Add(new WeatherForecastEntry(kv.Key, kv.Value.kind, kv.Value.firstEta, kv.Value.peakInf, kv.Value.pressure));
      }
      return results;
    }

    public PlanetaryWeatherState ExportState() => new()
    {
      RngState = rngState,
      NoiseSeed = noiseBaseSeed,
      SolarClockSeconds = SolarClockSeconds,
      NextSystemId = nextSystemId,
      Systems = systems.Select(s => s.Clone()).ToList(),
      GridState = Grid.ExportState(),
      Deposits = Deposits.ExportState(),
    };

    public void Restore(PlanetaryWeatherState state)
    {
      if (state == null) return;
      rngState = state.RngState == 0 ? 0x9E3779B97F4A7C15UL : state.RngState;
      if (state.NoiseSeed != 0) noiseBaseSeed = state.NoiseSeed;
      nextSystemId = Math.Max(1, state.NextSystemId);
      SolarClockSeconds = state.SolarClockSeconds;
      systems.Clear();
      if (state.Systems != null)
      {
        foreach (var s in state.Systems)
          if (s != null) systems.Add(s.Clone());
      }
      if (state.GridState != null)
        Grid.Restore(state.GridState);
      Deposits.Restore(state.Deposits);
      CloudFlow.Reset();
    }

    // ── Internal helpers ────────────────────────────────────────────────────────

    private int TargetSystemCount(in PlanetaryWeatherIndices idx)
    {
      if (idx.DynamicEnergy <= 0.05f) return 0;
      int raw = (int)MathF.Round(Params.BaseSystemCount * idx.DynamicEnergy);
      return Math.Clamp(raw, 1, Params.MaxSystemCount);
    }

    private void ApplyAtmosphericFeedback(PlanetaryAtmosphere planet, double dtSeconds)
    {
      EvaporateSurfaceWater(planet, dtSeconds);
      if (systems.Count == 0) return;

      var ctx = feedbackContext;
      ctx.Planet = planet;
      ctx.Params = Params;
      ctx.DtSeconds = dtSeconds;
      ctx.Deposits = Deposits;
      foreach (var s in systems)
      {
        if (s.Intensity <= 0.05f) continue;
        // Weight by system's fractional area on the sphere (normalized around a reference radius of 0.35 rad).
        float areaScale = MathF.Pow(s.AngularRadiusRad / 0.35f, 2f) * s.Intensity;
        var profile = PlanetaryWeatherKinds.Get(s.Kind);
        // Sunlight-driven chemistry (photolysis) only runs on the day side.
        if (profile.NeedsSunlight) areaScale *= InsolationAt(s.LatitudeRad, s.LongitudeRad);

        if (profile.Feedback == null) continue;
        ctx.System = s;
        ctx.AreaScale = areaScale;
        profile.Feedback(ctx);
      }
    }

    /// <summary>
    /// Returns surface water to the air as H2O on the day side: faster under a high sun and in warm air
    /// (grid temperature anomaly), not at all at night or on ice.
    /// </summary>
    private void EvaporateSurfaceWater(PlanetaryAtmosphere planet, double dtSeconds)
    {
      if (Params.SurfaceWaterEvaporationTauDays <= 0 || Deposits.Total(PlanetaryDepositMaterials.Water) <= 0) return;
      var (subLat, subLon) = SubSolarPoint;
      double perSec = 1.0 / (Params.SurfaceWaterEvaporationTauDays * PlanetaryParams.SecondsPerDay);
      var temps = Grid.TempAnomalyC;
      double returned = 0;

      for (int iLat = 0; iLat < PlanetaryAtmosphereGrid.LatCount; iLat++)
      {
        float lat = PlanetaryAtmosphereGrid.CellLatRad(iLat);
        for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
        {
          int c = PlanetaryAtmosphereGrid.CellIndex(iLat, iLon);
          double water = Deposits.At(PlanetaryDepositMaterials.Water, c);
          if (water <= 0) continue;
          float sun = PlanetarySun.Insolation(lat, PlanetaryAtmosphereGrid.CellLonRad(iLon), subLat, subLon);
          if (sun <= 0f) continue;
          float warmth = Math.Clamp(1f + temps[c] / 15f, 0.3f, 2f);
          float dryGround = 1f - (Surface?.Ice[c] ?? 0f);
          double rate = Math.Min(1.0, sun * warmth * dryGround * perSec * dtSeconds);
          returned += Deposits.Remove(PlanetaryDepositMaterials.Water, c, water * rate);
        }
      }
      if (returned > 0) planet.ApplyDelta("H2O", returned, PlanetaryAtmosphere.LedgerWeather);
    }

    private PlanetaryWeatherSystem? CreateSystemForChemistry(PlanetaryAtmosphere planet, in PlanetaryWeatherIndices idx, bool initial)
    {
      if (idx.DynamicEnergy <= 0.05f) return null;

      // Weight each weather kind by its chemical index.
      var profiles = PlanetaryWeatherKinds.All;
      float totalWeight = 0f;
      for (int i = 0; i < profiles.Count; i++)
      {
        float w = profiles[i].SpawnWeight(idx);
        if (w > 0.02f) totalWeight += w;
      }

      if (totalWeight <= 0f) return null;

      float roll = NextFloat() * totalWeight;
      PlanetaryWeatherKind chosen = PlanetaryWeatherKind.ClearHigh;
      float acc = 0f;
      for (int i = 0; i < profiles.Count; i++)
      {
        float w = profiles[i].SpawnWeight(idx);
        if (w <= 0.02f) continue;
        acc += w;
        if (roll <= acc)
        {
          chosen = profiles[i].Kind;
          break;
        }
      }

      var (latRad, lonRad) = PickSpawnSite(PlanetaryWeatherKinds.Get(chosen));

      float peakIntensity = Lerp(0.45f, 0.95f, NextFloat()) * Math.Clamp(0.6f + 0.4f * idx.DynamicEnergy, 0.4f, 1.15f);
      peakIntensity = Math.Clamp(peakIntensity, 0.35f, 1f);
      float radiusRad = Lerp(0.22f, 0.48f, NextFloat());
      float lifetimeDays = Lerp(2.0f, 5.5f, NextFloat());
      float lifetimeSec = lifetimeDays * (float)PlanetaryParams.SecondsPerDay;
      float ageSec = initial ? Lerp(0.15f, 0.65f, NextFloat()) * lifetimeSec : 0f;

      var frontType = DefaultFrontType(chosen, latRad, NextFloat());
      float aspect = DefaultAspectRatio(frontType) * Lerp(0.85f, 1.15f, NextFloat());
      float orient = DefaultOrientationRad(latRad) + Lerp(-0.35f, 0.35f, NextFloat());
      float tempAnom = DefaultTempAnomalyC(chosen, frontType, peakIntensity);

      // Realistic meridional front push: cold fronts push equatorward, warm fronts advance poleward.
      float hemi = latRad >= 0f ? 1f : -1f;
      float latBias = frontType switch
      {
        PlanetaryFrontType.ColdFront => -0.055f * hemi,
        PlanetaryFrontType.WarmFront => 0.045f * hemi,
        _ => 0f,
      };

      return new PlanetaryWeatherSystem
      {
        Id = nextSystemId++,
        Kind = chosen,
        FrontType = frontType,
        LatitudeRad = latRad,
        LongitudeRad = lonRad,
        AngularRadiusRad = radiusRad,
        AspectRatio = Math.Clamp(aspect, 1f, 3.2f),
        OrientationRad = orient,
        TemperatureAnomalyC = tempAnom,
        Intensity = initial ? peakIntensity * 0.85f : 0.05f,
        PeakIntensity = peakIntensity,
        PressureAnomalyKpa = DefaultPressureAnomaly(chosen, peakIntensity) * MathF.Min(1.4f, idx.DynamicEnergy),
        AgeSeconds = ageSec,
        LifetimeSeconds = lifetimeSec,
        VelocityLatRadPerSec = (latBias + Lerp(-0.045f, 0.045f, NextFloat())) / (float)PlanetaryParams.SecondsPerDay,
        VelocityLonRadPerSec = Lerp(-0.05f, 0.05f, NextFloat()) / (float)PlanetaryParams.SecondsPerDay,
        PrimaryFormula = PrimaryFormulaFor(chosen),
      };
    }

    /// <summary>
    /// Picks where a new system forms. Kinds with a surface or season preference draw several candidate
    /// sites in their latitude band and pick one weighted by <see cref="SiteFactor"/>; others draw one site.
    /// </summary>
    private (float latRad, float lonRad) PickSpawnSite(PlanetaryWeatherKindProfile profile)
    {
      bool weighted = profile.FavorsWinter
        || profile.GridAffinity != PlanetaryGridAffinity.None
        || (Surface != null && profile.SurfaceAffinity != PlanetarySurfaceAffinity.None && profile.SurfaceAffinityStrength > 0f);
      if (!weighted || Params.SpawnSiteCandidates <= 1)
        return DrawSite(profile.LatitudeBand);

      int n = Params.SpawnSiteCandidates;
      Span<(float lat, float lon, float w)> sites = stackalloc (float, float, float)[n];
      float total = 0f;
      for (int i = 0; i < n; i++)
      {
        var (lat, lon) = DrawSite(profile.LatitudeBand);
        float w = MathF.Max(0.01f, SiteFactor(profile, lat, lon) * GridSiteFactor(profile, lat, lon));
        // Square the factor so suitable sites clearly win without excluding the rest.
        w *= w;
        sites[i] = (lat, lon, w);
        total += w;
      }
      float roll = NextFloat() * total;
      for (int i = 0; i < n; i++)
      {
        roll -= sites[i].w;
        if (roll <= 0f) return (sites[i].lat, sites[i].lon);
      }
      return (sites[n - 1].lat, sites[n - 1].lon);
    }

    /// <summary>
    /// How well the grid's current state suits a new system of this kind at a site: fronts favour strong
    /// temperature contrast (up to 1.8x at 4 °C across a cell), cyclones and cloud belts favour cloudy air
    /// (0.6x clear to 1.4x overcast). Used to weight spawn sites only.
    /// </summary>
    public float GridSiteFactor(PlanetaryWeatherKindProfile profile, float latRad, float lonRad)
    {
      float factor = 1f;
      if ((profile.GridAffinity & PlanetaryGridAffinity.TemperatureContrast) != 0)
        factor *= 1f + 0.8f * Math.Clamp(Grid.TemperatureContrastAt(latRad, lonRad) / 4f, 0f, 1f);
      if ((profile.GridAffinity & PlanetaryGridAffinity.Moisture) != 0)
        factor *= 0.6f + 0.8f * Math.Clamp(Grid.SampleBilinear(latRad, lonRad).CloudDensity, 0f, 1f);
      return factor;
    }

    private (float latRad, float lonRad) DrawSite(PlanetaryWeatherLatitudeBand band)
    {
      // Latitude biased by weather kind (frost toward poles, cyclones in tropics/mid-latitudes).
      float latRad = band switch
      {
        PlanetaryWeatherLatitudeBand.Polar => (NextFloat() < 0.5f ? 1f : -1f) * Lerp(0.75f, 1.35f, NextFloat()),
        PlanetaryWeatherLatitudeBand.Tropical => Lerp(-1.05f, 1.05f, NextFloat()),
        _ => Lerp(-1.2f, 1.2f, NextFloat()),
      };
      float lonRad = Lerp(-MathF.PI, MathF.PI, NextFloat());
      return (latRad, lonRad);
    }

    private static PlanetaryFrontType DefaultFrontType(PlanetaryWeatherKind kind, float latRad, float roll = 0.5f) =>
      PlanetaryWeatherKinds.Get(kind).FrontTypeFor(roll);

    private static float DefaultAspectRatio(PlanetaryFrontType front) => front switch
    {
      PlanetaryFrontType.ColdFront => 2.2f,
      PlanetaryFrontType.WarmFront => 2.0f,
      PlanetaryFrontType.OccludedFront => 1.8f,
      PlanetaryFrontType.SquallLine => 2.6f,
      _ => 1.15f,
    };

    private static float DefaultOrientationRad(float latRad) =>
      // Mid-latitude baroclinic fronts tilt NE-SW in NH and NW-SE in SH.
      latRad >= 0f ? 0.65f : -0.65f;

    private static float DefaultTempAnomalyC(PlanetaryWeatherKind kind, PlanetaryFrontType front, float intensity) => front switch
    {
      PlanetaryFrontType.ColdFront => -9.5f * intensity,
      PlanetaryFrontType.WarmFront => 7.5f * intensity,
      PlanetaryFrontType.OccludedFront => -4.5f * intensity,
      PlanetaryFrontType.SquallLine => PlanetaryWeatherKinds.Get(kind).SquallTempAnomalyC * intensity,
      _ => PlanetaryWeatherKinds.Get(kind).FrontlessTempAnomalyC * intensity,
    };

    private static float DefaultPressureAnomaly(PlanetaryWeatherKind kind, float intensity) =>
      PlanetaryWeatherKinds.Get(kind).PressureAnomalyPerIntensity * intensity;

    private static string PrimaryFormulaFor(PlanetaryWeatherKind kind) => PlanetaryWeatherKinds.Get(kind).PrimaryFormula;

    private static void AddPerturbation(Dictionary<string, float> dict, string formula, float delta)
    {
      dict.TryGetValue(formula, out float prev);
      dict[formula] = prev + delta;
    }

    /// <summary>
    /// Non-zero per-step seed for the grid's counter-based noise, from the construction seed and the
    /// solar clock (ms). Deterministic and stable across save/load (hosts drive the clock from game
    /// time and rebuild with the same seed) without drawing on <see cref="rngState"/>, so system
    /// spawning follows the same random sequence as before the grid noise existed.
    /// </summary>
    private ulong GridNoiseSeed()
    {
      ulong z = noiseBaseSeed + (ulong)(long)Math.Round(SolarClockSeconds * 1000.0) * 0x9E3779B97F4A7C15UL;
      z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
      z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
      z ^= z >> 31;
      return z == 0 ? 1UL : z;
    }

    private float NextFloat()
    {
      // SplitMix64 deterministic PRNG (zero allocations, serializable).
      rngState += 0x9E3779B97F4A7C15UL;
      ulong z = rngState;
      z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
      z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
      z ^= z >> 31;
      return (z >> 40) * (1f / (1UL << 24));
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
  }
}
