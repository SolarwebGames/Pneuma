using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Bilinearly interpolated local atmospheric grid sample at (lat, lon).</summary>
  public struct GridWeatherSample
  {
    public float TempAnomalyC;
    public float CloudDensity;
    public float ConvectiveCloud;
    public float Moisture;
    public float VerticalVelocity;
    public float WindLonRadPerSec;
    public float WindLatRadPerSec;
    public float PrecipitationRate;
    /// <summary>Slot of the gas with the largest absolute anomaly here, or -1 if none.</summary>
    public int DominantGasIndex;
    public float DominantGasDelta;
    /// <summary>Formula of the dominant gas, or empty if none.</summary>
    public string DominantFormula;
  }

  /// <summary>Serializable snapshot of <see cref="PlanetaryAtmosphereGrid"/>.</summary>
  public sealed class PlanetaryAtmosphereGridState
  {
    /// <summary>Grid dimensions at save time (0 = infer from array length for legacy saves).</summary>
    public int LatCount;
    public int LonCount;
    public float[] TempAnomalyC = Array.Empty<float>();
    public float[] CloudDensity = Array.Empty<float>();
    public float[] Moisture = Array.Empty<float>();
    public float[] ConvectiveCloud = Array.Empty<float>();
    /// <summary>Advected uplift disturbance field (empty in older saves: starts calm).</summary>
    public float[] Disturbance = Array.Empty<float>();
    /// <summary>Formula of each gas block in <see cref="GasAnomalies"/>.</summary>
    public string[] GasFormulas = Array.Empty<string>();
    /// <summary>Gas-major anomalies: block g (of <see cref="PlanetaryAtmosphereGrid.CellCount"/> cells) belongs to <see cref="GasFormulas"/>[g].</summary>
    public float[] GasAnomalies = Array.Empty<float>();
  }

  /// <summary>
  /// High-resolution 48×96 (3.75°) spherical lat/lon atmospheric fluid grid modeling planet-wide
  /// 2D geostrophic/Rossby winds, vertical uplift/subsidence (convergence + orographic lift + ITCZ/Hadley
  /// overturning + diurnal convection), moisture evaporation, Clausius-Clapeyron cloud condensation,
  /// evaporative breakup, autoconversion rainout, temperature anomalies, and downwind gas plume transport
  /// via RK2 semi-Lagrangian advection and spherical eddy diffusion. Zero Unity/RimWorld dependencies.
  ///
  /// Gases are keyed by chemical formula and tracked on demand: any gas the simulation injects
  /// (colony plumes, weather system signatures, or <see cref="TrackGas"/> from a gas registry) gets
  /// its own anomaly field the first time it appears. Storage is gas-major, so adding a gas appends a block.
  /// </summary>
  public sealed class PlanetaryAtmosphereGrid
  {
    public const int LatCount = 48;
    public const int LonCount = 96;
    public const int CellCount = LatCount * LonCount;

    /// <summary>Maximum encoded zonal angular wind speed (rad/s) for normalization/clamping.</summary>
    public const float MaxWindLonRadPerSec = 0.0040f;
    /// <summary>Maximum encoded meridional angular wind speed (rad/s) for normalization/clamping.</summary>
    public const float MaxWindLatRadPerSec = 0.0020f;

    private const float MaxGasAnomaly = 0.04f;
    private const float DLat = MathF.PI / LatCount;
    private const float DLon = PlanetaryWeatherSystem.TwoPi / LonCount;

    private static readonly float[] LatRadTable = BuildLatTable();
    private static readonly float[] SinLatTable = BuildSinLatTable();
    private static readonly float[] CosLatTable = BuildCosLatTable();
    private static readonly float[] LonRadTable = BuildLonTable();
    private static readonly float[] SinLonTable = BuildSinLonTable();
    private static readonly float[] CosLonTable = BuildCosLonTable();

    private readonly float[] tempAnomalyC = new float[CellCount];
    private readonly float[] cloudDensity = new float[CellCount];
    private readonly float[] convectiveCloud = new float[CellCount];
    private readonly float[] moisture = new float[CellCount];
    private readonly float[] verticalVelocity = new float[CellCount];
    private readonly float[] windLon = new float[CellCount];
    private readonly float[] windLat = new float[CellCount];
    private readonly float[] precipitationRate = new float[CellCount];
    /// <summary>
    /// Advected uplift perturbation (signed, -1..1): convective clusters and baroclinic eddies that form,
    /// drift with the wind and decay, so cloud grows and dies in travelling patches instead of sitting
    /// on the fixed forcing pattern.
    /// </summary>
    private readonly float[] disturbance = new float[CellCount];
    private readonly float[] departureLat = new float[CellCount];
    private readonly float[] departureLon = new float[CellCount];

    private readonly float[] scratchTemp = new float[CellCount];
    private readonly float[] scratchCloud = new float[CellCount];
    private readonly float[] scratchConvective = new float[CellCount];
    private readonly float[] scratchMoisture = new float[CellCount];
    private readonly float[] scratchDisturbance = new float[CellCount];

    /// <summary>Saturation threshold as a multiple of the planet's condensable supply (balances Earth-like cloud cover with clear gaps across compositions and surface masks).</summary>
    private const float SatHeadroom = 0.69f;
    /// <summary>Disturbance decay time scale (days).</summary>
    private const double DisturbanceTauDays = 0.8;
    /// <summary>Disturbance blobs seeded per day at DynamicEnergy = 1.</summary>
    private const float DisturbancesPerDay = 36f;

    private readonly List<string> formulas = new();
    private readonly Dictionary<string, int> slotByFormula = new();
    private float[] gasAnomalies = Array.Empty<float>();
    private float[] scratchGas = Array.Empty<float>();

    public ReadOnlySpan<float> TempAnomalyC => tempAnomalyC;
    public ReadOnlySpan<float> CloudDensity => cloudDensity;
    public ReadOnlySpan<float> ConvectiveCloud => convectiveCloud;
    public ReadOnlySpan<float> Moisture => moisture;
    public ReadOnlySpan<float> VerticalVelocity => verticalVelocity;
    public ReadOnlySpan<float> WindLon => windLon;
    public ReadOnlySpan<float> WindLat => windLat;
    public ReadOnlySpan<float> PrecipitationRate => precipitationRate;
    public ReadOnlySpan<float> Disturbance => disturbance;
    /// <summary>Latitude (rad) each cell's air came from during the last <see cref="Step"/> (RK2 departure point).</summary>
    public ReadOnlySpan<float> DepartureLat => departureLat;
    /// <summary>Longitude (rad) each cell's air came from during the last <see cref="Step"/>.</summary>
    public ReadOnlySpan<float> DepartureLon => departureLon;
    /// <summary>Length (s) of the last <see cref="Step"/>, matching <see cref="DepartureLat"/>/<see cref="DepartureLon"/>.</summary>
    public double LastStepSeconds { get; private set; }

    /// <summary>Formulas of the gases the grid currently tracks, in slot order.</summary>
    public IReadOnlyList<string> TrackedFormulas => formulas;
    public int TrackedGasCount => formulas.Count;

    public static int CellIndex(int iLat, int iLon) => iLat * LonCount + iLon;

    public static float CellLatRad(int iLat) =>
      iLat >= 0 && iLat < LatCount ? LatRadTable[iLat] : -PlanetaryWeatherSystem.HalfPi + ((iLat + 0.5f) / LatCount) * MathF.PI;

    public static float CellLonRad(int iLon) =>
      iLon >= 0 && iLon < LonCount ? LonRadTable[iLon] : -MathF.PI + ((iLon + 0.5f) / LonCount) * PlanetaryWeatherSystem.TwoPi;

    /// <summary>Infers (latCount, lonCount) for a 1:2 equirectangular cell count (e.g. 288 -> 12×24, 4608 -> 48×96).</summary>
    public static bool TryInferDimensions(int cellCount, out int latCount, out int lonCount)
    {
      if (cellCount == CellCount)
      {
        latCount = LatCount;
        lonCount = LonCount;
        return true;
      }
      if (cellCount > 0 && cellCount % 2 == 0)
      {
        int half = cellCount / 2;
        int root = (int)MathF.Round(MathF.Sqrt(half));
        if (root > 0 && root * root * 2 == cellCount)
        {
          latCount = root;
          lonCount = root * 2;
          return true;
        }
      }
      latCount = 0;
      lonCount = 0;
      return false;
    }

    /// <summary>Slot of a tracked gas, or -1 if the grid has never seen it.</summary>
    public int FindGasIndex(string formula) =>
      !string.IsNullOrEmpty(formula) && slotByFormula.TryGetValue(formula, out int slot) ? slot : -1;

    /// <summary>Returns the slot for <paramref name="formula"/>, adding an empty field for it if it is new.</summary>
    public int TrackGas(string formula)
    {
      if (string.IsNullOrEmpty(formula)) throw new ArgumentException("Gas formula is required.", nameof(formula));
      if (slotByFormula.TryGetValue(formula, out int slot)) return slot;

      slot = formulas.Count;
      formulas.Add(formula);
      slotByFormula[formula] = slot;
      Array.Resize(ref gasAnomalies, formulas.Count * CellCount);
      Array.Resize(ref scratchGas, formulas.Count * CellCount);
      return slot;
    }

    /// <summary>Tracks every formula in <paramref name="all"/> (e.g. all gases registered with the simulation).</summary>
    public void TrackGases(IEnumerable<string> all)
    {
      foreach (var f in all)
        if (!string.IsNullOrEmpty(f)) TrackGas(f);
    }

    public float GetGasAnomaly(int cellIdx, int gasIdx) => gasAnomalies[gasIdx * CellCount + cellIdx];

    /// <summary>Anomaly field of one gas (one value per cell), or empty if the gas is not tracked.</summary>
    public ReadOnlySpan<float> GasField(int gasIdx) =>
      gasIdx >= 0 && gasIdx < formulas.Count ? gasAnomalies.AsSpan(gasIdx * CellCount, CellCount) : ReadOnlySpan<float>.Empty;

    /// <summary>Seeds an initial realistic cloud, moisture, wind, and gentle thermal pattern from the current chemistry.</summary>
    public void SeedFromChemistry(
      in PlanetaryWeatherIndices idx,
      IReadOnlyList<PlanetaryWeatherSystem> systems,
      PlanetarySurfaceMask? surface = null,
      double solarClockSeconds = 0.0)
    {
      Array.Clear(tempAnomalyC);
      Array.Clear(cloudDensity);
      Array.Clear(convectiveCloud);
      Array.Clear(moisture);
      Array.Clear(verticalVelocity);
      Array.Clear(windLon);
      Array.Clear(windLat);
      Array.Clear(precipitationRate);
      Array.Clear(disturbance);
      Array.Clear(gasAnomalies);

      if (idx.DynamicEnergy <= 0.05f) return;

      float baseCondensable = BaseCondensable(idx);
      for (int iLat = 0; iLat < LatCount; iLat++)
      {
        float lat = LatRadTable[iLat];
        // ITCZ near equator, clearer subtropics (~28°), moist mid-latitude storm tracks (~50°).
        float absLat = MathF.Abs(lat);
        float itcz = 0.25f * MathF.Exp(-MathF.Pow(absLat / 0.22f, 2f));
        float subtropDry = -0.22f * MathF.Exp(-MathF.Pow((absLat - 0.50f) / 0.18f, 2f));
        float stormTrack = 0.20f * MathF.Exp(-MathF.Pow((absLat - 0.85f) / 0.26f, 2f));
        float latBand = Math.Clamp(0.78f + itcz + subtropDry + stormTrack, 0.25f, 1.15f);

        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = LonRadTable[iLon];
          int ci = CellIndex(iLat, iLon);
          float wave = 0.5f + 0.32f * MathF.Sin(lon * 2f + lat * 1.5f) + 0.18f * MathF.Cos(lon * 5f - lat * 3f);
          float surfaceWet = surface != null
            ? Math.Clamp(0.74f + 0.30f * surface.Ocean[ci] - 0.40f * surface.Dry[ci] - 0.24f * surface.Ice[ci], 0.22f, 1.10f)
            : 0.88f;

          tempAnomalyC[ci] = MathF.Sin(lon * 3f - lat * 2f) * 2.2f * MathF.Min(1.2f, idx.DynamicEnergy);
          moisture[ci] = Math.Clamp(baseCondensable * latBand * surfaceWet * (0.65f + 0.45f * wave), 0f, 1.35f);
          cloudDensity[ci] = Math.Clamp(baseCondensable * latBand * surfaceWet * (0.35f + 0.65f * wave), 0f, 0.90f);
          convectiveCloud[ci] = Math.Clamp((cloudDensity[ci] - 0.58f) * 0.9f, 0f, 0.55f);
        }
      }

      ComputeWindField(systems, idx, solarClockSeconds);
      ComputeVerticalVelocity(systems, idx, surface, solarClockSeconds);

      if (systems != null)
        ApplyFrontalForcing(systems, idx, dtSeconds: 400.0);
    }

    /// <summary>
    /// Advances the global wind, vertical motion, temperature, moisture, cloud, and gas plume fields
    /// by <paramref name="dtSeconds"/>.
    /// </summary>
    public void Step(
      PlanetaryAtmosphere planet,
      IReadOnlyList<PlanetaryWeatherSystem> systems,
      in PlanetaryWeatherIndices idx,
      double dtSeconds,
      PlanetarySurfaceMask? surface = null,
      double solarClockSeconds = 0.0,
      ulong noiseSeed = 0)
    {
      if (planet == null || dtSeconds <= 0) return;
      LastStepSeconds = 0;

      if (idx.DynamicEnergy <= 0.05f)
      {
        Array.Clear(tempAnomalyC);
        Array.Clear(cloudDensity);
        Array.Clear(convectiveCloud);
        Array.Clear(moisture);
        Array.Clear(verticalVelocity);
        Array.Clear(windLon);
        Array.Clear(windLat);
        Array.Clear(precipitationRate);
        Array.Clear(disturbance);
        Array.Clear(gasAnomalies);
        return;
      }

      float dt = (float)dtSeconds;
      double dtDays = dtSeconds / PlanetaryParams.SecondsPerDay;
      int gasCount = formulas.Count;
      LastStepSeconds = dtSeconds;

      // 0. Seed new convective clusters / baroclinic eddies into the advected disturbance field.
      SeedDisturbances(idx, dtDays, surface, solarClockSeconds, noiseSeed);

      // 1. Compute 2D dynamic wind field (3-cell zonal + traveling Rossby waves + geostrophic/Ekman cyclone swirl + thermal wind).
      ComputeWindField(systems, idx, solarClockSeconds);

      // 2. Compute vertical velocity (wind convergence, orographic lift/rain-shadow, ITCZ/Hadley overturning, diurnal convection).
      ComputeVerticalVelocity(systems, idx, surface, solarClockSeconds);

      // Gas fields that are +0.0 everywhere stay exactly +0.0 through advection, diffusion and decay
      // (bilinear weights are non-negative), so skip them; most species never get an anomaly.
      MarkLiveGasFields(gasCount);
      var live = liveGasSlots;
      int liveCount = liveGasCount;

      // 3. RK2 midpoint semi-Lagrangian advection along the live 2D wind field. Rows are independent
      // (each cell writes only its own scratch slot from the previous state), so they run in parallel
      // with bit-identical results.
      Parallel.For(0, LatCount, RowParallelOptions, iLat =>
      {
        float lat = LatRadTable[iLat];
        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = LonRadTable[iLon];
          int ci = CellIndex(iLat, iLon);

          float vLon0 = windLon[ci];
          float vLat0 = windLat[ci];

          float midLat = Math.Clamp(lat - 0.5f * vLat0 * dt, -PlanetaryWeatherSystem.HalfPi + 0.04f, PlanetaryWeatherSystem.HalfPi - 0.04f);
          float midLon = PlanetaryWeatherSystem.WrapLongitude(lon - 0.5f * vLon0 * dt);
          var wMid = Weights(midLat, midLon);
          float vLonMid = wMid.Apply(windLon, 0);
          float vLatMid = wMid.Apply(windLat, 0);

          float srcLat = Math.Clamp(lat - vLatMid * dt, -PlanetaryWeatherSystem.HalfPi + 0.04f, PlanetaryWeatherSystem.HalfPi - 0.04f);
          float srcLon = PlanetaryWeatherSystem.WrapLongitude(lon - vLonMid * dt);

          departureLat[ci] = srcLat;
          departureLon[ci] = srcLon;

          // Monotone bicubic for the weather fields: bilinear at Courant ~0.02 per step smears a cloud
          // mass by ~2 cells a day, which erased features faster than the wind could carry them.
          var cubic = CubicStencil.At(srcLat, srcLon);
          scratchTemp[ci] = cubic.Apply(tempAnomalyC);
          scratchCloud[ci] = cubic.Apply(cloudDensity);
          scratchConvective[ci] = cubic.Apply(convectiveCloud);
          scratchMoisture[ci] = cubic.Apply(moisture);
          scratchDisturbance[ci] = cubic.Apply(disturbance);

          var w = Weights(srcLat, srcLon);
          for (int k = 0; k < liveCount; k++)
          {
            int g = live[k];
            scratchGas[g * CellCount + ci] = w.Apply(gasAnomalies, g * CellCount);
          }
        }
      });

      // 4. Low-dissipation spherical eddy diffusion + radiative relaxation.
      float diffK = Math.Clamp((float)(0.10 * dtDays), 0f, 0.14f);
      float tempDecay = MathF.Exp((float)(-dtDays / 2.6));
      float gasDecay = MathF.Exp((float)(-dtDays / 3.2));
      float disturbanceDecay = MathF.Exp((float)(-dtDays / DisturbanceTauDays));

      Parallel.For(0, LatCount, RowParallelOptions, iLat =>
      {
        int iNorth = Math.Min(LatCount - 1, iLat + 1);
        int iSouth = Math.Max(0, iLat - 1);
        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          int iEast = (iLon + 1) % LonCount;
          int iWest = (iLon - 1 + LonCount) % LonCount;
          int ci = CellIndex(iLat, iLon);
          int cN = CellIndex(iNorth, iLon);
          int cS = CellIndex(iSouth, iLon);
          int cE = CellIndex(iLat, iEast);
          int cW = CellIndex(iLat, iWest);

          float avgT = 0.25f * (scratchTemp[cN] + scratchTemp[cS] + scratchTemp[cE] + scratchTemp[cW]);
          tempAnomalyC[ci] = Math.Clamp((scratchTemp[ci] + diffK * (avgT - scratchTemp[ci])) * tempDecay, -14f, 14f);

          float avgC = 0.25f * (scratchCloud[cN] + scratchCloud[cS] + scratchCloud[cE] + scratchCloud[cW]);
          cloudDensity[ci] = Math.Clamp(scratchCloud[ci] + diffK * (avgC - scratchCloud[ci]), 0f, 1f);

          float avgCv = 0.25f * (scratchConvective[cN] + scratchConvective[cS] + scratchConvective[cE] + scratchConvective[cW]);
          convectiveCloud[ci] = Math.Clamp(scratchConvective[ci] + diffK * 0.75f * (avgCv - scratchConvective[ci]), 0f, 1f);

          float avgM = 0.25f * (scratchMoisture[cN] + scratchMoisture[cS] + scratchMoisture[cE] + scratchMoisture[cW]);
          moisture[ci] = Math.Clamp(scratchMoisture[ci] + diffK * (avgM - scratchMoisture[ci]), 0f, 1.5f);

          float avgD = 0.25f * (scratchDisturbance[cN] + scratchDisturbance[cS] + scratchDisturbance[cE] + scratchDisturbance[cW]);
          disturbance[ci] = Math.Clamp((scratchDisturbance[ci] + diffK * (avgD - scratchDisturbance[ci])) * disturbanceDecay, -1f, 1f);

          for (int k = 0; k < liveCount; k++)
          {
            int b = live[k] * CellCount;
            float cur = scratchGas[b + ci];
            float avgG = 0.25f * (scratchGas[b + cN] + scratchGas[b + cS] + scratchGas[b + cE] + scratchGas[b + cW]);
            gasAnomalies[b + ci] = Math.Clamp((cur + diffK * (avgG - cur)) * gasDecay, -MaxGasAnomaly, MaxGasAnomaly);
          }
        }
      });

      // 5. Frontal forcing (warm/cold air masses, frontal moisture/uplift signatures, storm gas plumes).
      if (systems != null)
        ApplyFrontalForcing(systems, idx, dtSeconds);

      // 6. Moisture recharge (evaporation), Clausius-Clapeyron condensation, subsidence breakup, and autoconversion rainout.
      StepCloudMicrophysics(idx, dtDays, surface, solarClockSeconds);
    }

    /// <summary>
    /// Recomputes derived diagnostic fields (2D wind field, vertical velocity, and precipitation rate)
    /// from the current primary grid state, active systems, surface mask, and solar clock without
    /// advancing simulation time. Call after <see cref="Restore"/> so wind-driven shaders and local
    /// weather samples match the live simulation immediately on load.
    /// </summary>
    public void RefreshDerivedFields(
      IReadOnlyList<PlanetaryWeatherSystem>? systems,
      in PlanetaryWeatherIndices idx,
      PlanetarySurfaceMask? surface = null,
      double solarClockSeconds = 0.0)
    {
      if (idx.DynamicEnergy <= 0.05f)
      {
        Array.Clear(windLon);
        Array.Clear(windLat);
        Array.Clear(verticalVelocity);
        Array.Clear(precipitationRate);
        Array.Clear(disturbance);
        return;
      }

      ComputeWindField(systems, idx, solarClockSeconds);
      ComputeVerticalVelocity(systems, idx, surface, solarClockSeconds);

      const float precipThreshold = 0.60f;
      for (int i = 0; i < CellCount; i++)
      {
        float totalCloud = cloudDensity[i] + 0.45f * convectiveCloud[i];
        precipitationRate[i] = totalCloud > precipThreshold
          ? Math.Clamp((totalCloud - precipThreshold) * 1.75f, 0f, 1f)
          : 0f;
      }
    }

    private void ComputeWindField(IReadOnlyList<PlanetaryWeatherSystem>? systems, in PlanetaryWeatherIndices idx, double solarClockSeconds)
    {
      float energy = idx.DynamicEnergy;
      float rossbyPhase = (float)(solarClockSeconds / PlanetaryParams.SecondsPerDay) * 1.35f; // wavenumber 3 drifts east ~0.45 rad/day, ~60% of the 45° westerly (synoptic waves lag the jet)
      float rossbyAmp = (0.14f / (float)PlanetaryParams.SecondsPerDay) * energy;

      // Pass 1: 3-cell background zonal circulation + traveling Rossby waves + baroclinic thermal wind.
      // Per-cell and independent (reads only tempAnomalyC), so rows run in parallel.
      Parallel.For(0, LatCount, RowParallelOptions, iLat =>
      {
        float lat = LatRadTable[iLat];
        float cosLat = CosLatTable[iLat];
        float absDeg = MathF.Abs(lat) * (180f / MathF.PI);
        float midLatWeight = MathF.Sin(Math.Clamp((absDeg - 15f) / 60f, 0f, 1f) * MathF.PI);
        float baseZonal = PlanetaryWeatherSystem.ZonalCirculationRadPerSec(lat, energy);
        float coriolis = MathF.Tanh(lat * 4.5f);

        int iNorth = Math.Min(LatCount - 1, iLat + 1);
        int iSouth = Math.Max(0, iLat - 1);
        float invLatSpan = iNorth != iSouth ? 1f / ((iNorth - iSouth) * DLat) : 0f;

        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = LonRadTable[iLon];
          int ci = CellIndex(iLat, iLon);

          float rossby = rossbyAmp * midLatWeight * (
            MathF.Sin(lon * 3f - rossbyPhase + lat * 1.5f)
            + 0.45f * MathF.Sin(lon * 5f - rossbyPhase * 1.78f - lat * 2.0f));

          // Gentle baroclinic thermal wind from temperature gradient: sharpens frontal shear.
          int iEast = (iLon + 1) % LonCount;
          int iWest = (iLon - 1 + LonCount) % LonCount;
          float dTdLat = (tempAnomalyC[CellIndex(iNorth, iLon)] - tempAnomalyC[CellIndex(iSouth, iLon)]) * invLatSpan;
          float dTdLon = (tempAnomalyC[CellIndex(iLat, iEast)] - tempAnomalyC[CellIndex(iLat, iWest)]) / (2f * DLon * cosLat);
          float thermalScale = (0.0045f / (float)PlanetaryParams.SecondsPerDay) * energy * coriolis;

          windLon[ci] = baseZonal - dTdLat * thermalScale / cosLat;
          windLat[ci] = rossby + dTdLon * thermalScale;
        }
      });

      // Pass 2: Geostrophic cyclonic/anticyclonic swirl + Ekman frictional inflow/outflow around tracked systems.
      if (systems != null)
      {
        float speedNorm = (0.58f / (float)PlanetaryParams.SecondsPerDay) * MathF.Min(1.5f, energy);
        // Row-parallel with the system loop inside: each cell still accumulates the systems in list
        // order, so the sums are bit-identical to the sequential system-outer loop.
        Parallel.For(0, LatCount, RowParallelOptions, iLat =>
        {
        for (int sIdx = 0; sIdx < systems.Count; sIdx++)
        {
          var s = systems[sIdx];
          if (s.Intensity <= 0.03f || MathF.Abs(s.PressureAnomalyKpa) < 0.5f) continue;

          float rCore = MathF.Max(0.10f, s.AngularRadiusRad * MathF.Sqrt(MathF.Max(1f, s.AspectRatio)));
          float rMax = rCore * 1.85f;
          float rPeak = rCore * 0.55f;

          int latMin = Math.Max(0, (int)MathF.Floor(((s.LatitudeRad - rMax) + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount));
          int latMax = Math.Min(LatCount - 1, (int)MathF.Ceiling(((s.LatitudeRad + rMax) + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount));

          float pressureFactor = Math.Clamp(-s.PressureAnomalyKpa / 10f, -1.6f, 1.6f); // positive for lows, negative for highs
          float vortexSpeed = speedNorm * s.Intensity * MathF.Abs(pressureFactor);
          float lowSign = pressureFactor >= 0f ? 1f : -1f; // +1 = low (cyclonic + inflow), -1 = high (anticyclonic + outflow)

          if (iLat >= latMin && iLat <= latMax)
          {
            float lat = LatRadTable[iLat];
            float cosLat = CosLatTable[iLat];
            float dLat = lat - s.LatitudeRad;
            float coriolis = MathF.Tanh(lat * 4.5f);

            for (int iLon = 0; iLon < LonCount; iLon++)
            {
              float lon = LonRadTable[iLon];
              float dLon = PlanetaryWeatherSystem.WrapLongitude(lon - s.LongitudeRad);
              float dLonCos = dLon * cosLat;
              float r2 = dLonCos * dLonCos + dLat * dLat;
              if (r2 >= rMax * rMax || r2 < 1e-8f) continue;

              float r = MathF.Sqrt(r2);
              float u = r / rPeak;
              float edgeFade = 1f - PlanetaryAtmosphere.SmoothStep(rCore * 1.25f, rMax, r);
              float profile = u * MathF.Exp(0.5f * (1f - u * u)) * edgeFade;
              if (profile <= 1e-4f) continue;

              float invR = 1f / r;
              float rx = dLonCos * invR; // unit east radial
              float ry = dLat * invR;    // unit north radial

              // Tangential CCW vector = (-ry, rx). Multiply by lowSign * coriolis:
              // NH Low (+1 * +1) => CCW; SH Low (+1 * -1) => CW; NH High (-1 * +1) => CW; SH High (-1 * -1) => CCW.
              float tangMag = vortexSpeed * profile * lowSign * coriolis;
              // Ekman friction crosses isobars ~18-20° inward for lows, outward for highs.
              float radMag = -vortexSpeed * profile * lowSign * 0.30f;

              float vEast = -ry * tangMag + rx * radMag;
              float vNorth = rx * tangMag + ry * radMag;

              int ci = CellIndex(iLat, iLon);
              windLon[ci] += vEast / cosLat;
              windLat[ci] += vNorth;
            }
          }
        }
        });
      }

      // Clamp wind components to physical bounds.
      for (int i = 0; i < CellCount; i++)
      {
        windLon[i] = Math.Clamp(windLon[i], -MaxWindLonRadPerSec, MaxWindLonRadPerSec);
        windLat[i] = Math.Clamp(windLat[i], -MaxWindLatRadPerSec, MaxWindLatRadPerSec);
      }
    }

    private void ComputeVerticalVelocity(
      IReadOnlyList<PlanetaryWeatherSystem>? systems,
      in PlanetaryWeatherIndices idx,
      PlanetarySurfaceMask? surface,
      double solarClockSeconds)
    {
      var (subLat, subLon) = PlanetarySun.SubSolarPoint(solarClockSeconds, 0.41f, 60.0);
      float sinSubLat = MathF.Sin(subLat);
      float cosSubLat = MathF.Cos(subLat);
      float sinSubLon = MathF.Sin(subLon);
      float cosSubLon = MathF.Cos(subLon);
      float itczLat = 0.55f * subLat;
      float energy = MathF.Min(1.4f, idx.DynamicEnergy);
      // Scale convergence (~1e-4 1/s) to [-1, +1] vertical velocity proxy.
      const float convScale = 420f;
      // Scale orographic slope * wind (rad/s * 1/rad = 1/s) to vertical velocity proxy.
      const float oroScale = 520f;

      // Per-cell and independent (reads the finished wind field), so rows run in parallel.
      Parallel.For(0, LatCount, RowParallelOptions, iLat =>
      {
        float lat = LatRadTable[iLat];
        float sinLat = SinLatTable[iLat];
        float cosLat = CosLatTable[iLat];
        float sinLatTerm = sinLat * sinSubLat;
        float cosLatTerm = cosLat * cosSubLat;
        int iNorth = Math.Min(LatCount - 1, iLat + 1);
        int iSouth = Math.Max(0, iLat - 1);
        float invLatSpan = iNorth != iSouth ? 1f / ((iNorth - iSouth) * DLat * cosLat) : 0f;

        // Global overturning cells: ITCZ rising branch, subtropical descending dry belt, mid-latitude storm track.
        float dItcz = MathF.Abs(lat - itczLat);
        float absLat = MathF.Abs(lat);
        float hadley = (0.20f * MathF.Exp(-MathF.Pow(dItcz / 0.17f, 2f))
                      - 0.24f * MathF.Exp(-MathF.Pow((dItcz - 0.50f) / 0.18f, 2f))
                      + 0.12f * MathF.Exp(-MathF.Pow((absLat - 0.85f) / 0.22f, 2f))) * energy;

        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          int ci = CellIndex(iLat, iLon);
          int iEast = (iLon + 1) % LonCount;
          int iWest = (iLon - 1 + LonCount) % LonCount;

          // 1. Horizontal wind convergence (-div V).
          float duDLon = (windLon[CellIndex(iLat, iEast)] - windLon[CellIndex(iLat, iWest)]) / (2f * DLon);
          float dvCosDLat = (windLat[CellIndex(iNorth, iLon)] * CosLatTable[iNorth]
                           - windLat[CellIndex(iSouth, iLon)] * CosLatTable[iSouth]) * invLatSpan;
          float conv = -(duDLon + dvCosDLat) * convScale;

          // 2. Orographic lift (windward uplift, leeward rain-shadow subsidence).
          float oro = 0f;
          if (surface != null)
          {
            var (dElevLon, dElevLat) = surface.ElevationGradientAt(iLat, iLon);
            oro = (windLon[ci] * dElevLon + windLat[ci] * dElevLat) * oroScale;
          }

          // 3. Diurnal solar convective buoyancy (strongest over sunlit land, stabilizing at night).
          float cosDiffLon = CosLonTable[iLon] * cosSubLon + SinLonTable[iLon] * sinSubLon;
          float sun = MathF.Max(0f, sinLatTerm + cosLatTerm * cosDiffLon);
          float landFrac = surface != null ? Math.Clamp(1f - surface.Ocean[ci] - surface.Ice[ci], 0f, 1f) : 0.4f;
          float diurnal = (sun > 0.25f ? (sun - 0.25f) * (0.14f + 0.14f * landFrac) : -0.04f) * energy;

          verticalVelocity[ci] = Math.Clamp(conv + oro + hadley + diurnal + disturbance[ci], -1f, 1f);
        }
      });

      // 4. Frontal uplift along active storm systems & subsidence inside ClearHigh ridges.
      if (systems != null)
      {
        // Row-parallel, systems applied in list order per cell: bit-identical to the sequential loop.
        Parallel.For(0, LatCount, RowParallelOptions, iLat =>
        {
        for (int sIdx = 0; sIdx < systems.Count; sIdx++)
        {
          var s = systems[sIdx];
          if (s.Intensity <= 0.03f) continue;
          var profile = PlanetaryWeatherKinds.Get(s.Kind);
          float wPush = profile.IsCalm ? -0.45f : (profile.IsStorm ? 0.42f : 0.18f);

          float rMax = s.AngularRadiusRad * MathF.Max(1f, s.AspectRatio);
          int latMin = Math.Max(0, (int)MathF.Floor(((s.LatitudeRad - rMax) + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount));
          int latMax = Math.Min(LatCount - 1, (int)MathF.Ceiling(((s.LatitudeRad + rMax) + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount));

          if (iLat >= latMin && iLat <= latMax)
          {
            float lat = LatRadTable[iLat];
            for (int iLon = 0; iLon < LonCount; iLon++)
            {
              float inf = s.InfluenceAt(lat, LonRadTable[iLon]);
              if (inf <= 0.02f) continue;
              int ci = CellIndex(iLat, iLon);
              verticalVelocity[ci] = Math.Clamp(verticalVelocity[ci] + wPush * inf, -1f, 1f);
            }
          }
        }
        });
      }
    }

    private void StepCloudMicrophysics(
      in PlanetaryWeatherIndices idx,
      double dtDays,
      PlanetarySurfaceMask? surface,
      double solarClockSeconds)
    {
      float condensableBase = BaseCondensable(idx);
      float alienCondensable = MathF.Max(idx.AmmoniaCloud * 0.72f, idx.SulfurAerosol * 0.52f);
      // Water clouds depend strongly on ocean evaporation (dry inland breakup); alien NH3/H2S/tholin decks
      // condense from global atmospheric aerosols so dry alien worlds like Ketha sustain rich cloud belts.
      float waterDominance = condensableBase > 1e-4f
        ? Math.Clamp(idx.WaterCycle * 0.78f / (idx.WaterCycle * 0.78f + alienCondensable + 1e-4f), 0f, 1f)
        : 1f;
      var (subLat, subLon) = PlanetarySun.SubSolarPoint(solarClockSeconds, 0.41f, 60.0);
      float sinSubLat = MathF.Sin(subLat);
      float cosSubLat = MathF.Cos(subLat);
      float sinSubLon = MathF.Sin(subLon);
      float cosSubLon = MathF.Cos(subLon);
      int h2o = FindGasIndex("H2O");

      // Slow enough that the dry slot behind a rainout persists and is carried downstream,
      // while keeping global moisture from starving against cloud breakup (0.30 d).
      float evapK = 1f - MathF.Exp((float)(-dtDays / 1.2));
      // Saturation scales with what the planet can condense, so mean relative humidity sits below 1
      // and cloud needs uplift, cooling or a moisture surplus (a fixed threshold saturated Ketha's
      // ammonia deck everywhere).
      float satBase = MathF.Max(0.10f, condensableBase) * SatHeadroom;
      float dryMixK = 1f - MathF.Exp((float)(-dtDays / 3.0));
      float condenseK = 1f - MathF.Exp((float)(-dtDays / 0.22));
      float breakupK = 1f - MathF.Exp((float)(-dtDays / 0.30));
      float rainK = 1f - MathF.Exp((float)(-dtDays / 0.38));

      // Each cell reads and writes only its own slot, so rows run in parallel with bit-identical results.
      Parallel.For(0, LatCount, RowParallelOptions, iLat =>
      {
        float sinLat = SinLatTable[iLat];
        float cosLat = CosLatTable[iLat];
        float sinLatTerm = sinLat * sinSubLat;
        float cosLatTerm = cosLat * cosSubLat;
        // Climatological cooling: polar and winter-hemisphere air saturates earlier.
        float dailySun = Math.Clamp(PlanetarySun.DailyMeanInsolation(LatRadTable[iLat], subLat), 0f, 1.1f);
        float rowSat = satBase * (0.82f + 0.20f * dailySun);

        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          int ci = CellIndex(iLat, iLon);

          float w = verticalVelocity[ci];
          float tAnom = tempAnomalyC[ci];
          float cosDiffLon = CosLonTable[iLon] * cosSubLon + SinLonTable[iLon] * sinSubLon;
          float sun = MathF.Max(0f, sinLatTerm + cosLatTerm * cosDiffLon);

          // Wind speed enhances ocean/surface evaporation.
          float vEast = windLon[ci] * cosLat;
          float vNorth = windLat[ci];
          float speedNorm = Math.Clamp(MathF.Sqrt(vEast * vEast + vNorth * vNorth) / 0.0014f, 0f, 1.5f);

          // 1. Surface moisture recharge: oceans evaporate strongly (~1.04), vegetated land contributes
          // evapotranspiration (~0.74), while arid deserts (~0.32) and ice sheets (~0.46) stay drier.
          // Alien NH3/H2S/tholin decks condense from global atmospheric aerosols regardless of ocean cover.
          float waterSurfaceWet = surface != null
            ? Math.Clamp(0.74f + 0.30f * surface.Ocean[ci] - 0.42f * surface.Dry[ci] - 0.28f * surface.Ice[ci], 0.20f, 1.10f)
            : 0.95f;
          float surfaceWet = waterSurfaceWet * waterDominance + 0.97f * (1f - waterDominance);
          float h2oBoost = h2o >= 0 ? Math.Clamp(gasAnomalies[h2o * CellCount + ci] * 6f, -0.12f, 0.22f) : 0f;
          float warmth = Math.Clamp(1f + tAnom / 50f, 0.88f, 1.20f);
          float qEq = Math.Clamp(condensableBase * surfaceWet * (0.85f + 0.15f * sun) * (0.90f + 0.25f * speedNorm) * warmth + h2oBoost, 0f, 1.35f);

          float q = moisture[ci];
          // Evaporation recharges moisture quickly when q < qEq; moist marine air moving inland dries
          // only gradually via turbulent mixing (and primarily loses moisture via condensation/rainout).
          float moistRate = q < qEq ? evapK : dryMixK;
          q = Math.Clamp(q + (qEq - q) * moistRate, 0f, 1.45f);

          // 2. Clausius-Clapeyron saturation threshold modulated by adiabatic uplift/subsidence.
          // Cooler air and rising air (w > 0) lower qSat -> condensation; warmer air and subsiding air (w < 0) raise qSat -> breakup.
          float qSat = Math.Clamp(rowSat * (MathF.Exp(tAnom * 0.044f) - w * 0.42f), 0.05f, 1.40f);

          float cStrat = cloudDensity[ci];
          float cConv = convectiveCloud[ci];

          if (q > qSat)
          {
            // Condensation: form stratiform cloud deck and, under strong uplift, deep convective towers.
            float excess = q - qSat;
            float condensed = excess * condenseK;
            q -= condensed * 0.72f;

            float convShare = PlanetaryAtmosphere.SmoothStep(0.10f, 0.55f, w);
            cStrat = Math.Clamp(cStrat + condensed * (1.15f - 0.35f * convShare), 0f, 1f);
            cConv = Math.Clamp(cConv + condensed * convShare * 1.25f, 0f, 1f);

            // Modest latent heat release warms the parcel slightly.
            tempAnomalyC[ci] = Math.Clamp(tAnom + condensed * 1.8f, -14f, 14f);
          }
          else
          {
            // Sub-saturated air: evaporative cloud breakup (accelerated by subsidence).
            float deficit = qSat - q;
            float subBoost = 1f + MathF.Max(0f, -w) * 2.2f;
            float evapCloud = MathF.Min(cStrat, deficit * subBoost * breakupK * 1.15f);
            cStrat -= evapCloud;
            q = Math.Clamp(q + evapCloud * 0.75f, 0f, 1.45f);

            // Convective towers collapse rapidly once uplift ceases or air subsides.
            float convDecay = MathF.Exp((float)(-dtDays * subBoost / 0.16));
            cConv *= convDecay;
          }

          // 3. Autoconversion rainout: dense/convective clouds precipitate and self-deplete so storms break apart naturally.
          float totalCloud = cStrat + 0.45f * cConv;
          const float precipThreshold = 0.60f;
          if (totalCloud > precipThreshold)
          {
            float precipExcess = totalCloud - precipThreshold;
            float drained = precipExcess * rainK;
            precipitationRate[ci] = Math.Clamp(precipExcess * 1.75f, 0f, 1f);
            cStrat = MathF.Max(0f, cStrat - drained * 0.42f);
            cConv = MathF.Max(0f, cConv - drained * 0.58f);
          }
          else
          {
            precipitationRate[ci] = 0f;
          }

          // Keep convective tops backed by stratiform deck.
          if (cConv > cStrat) cStrat = Math.Clamp(cStrat + (cConv - cStrat) * 0.5f, 0f, 1f);

          moisture[ci] = q;
          cloudDensity[ci] = Math.Clamp(cStrat, 0f, 1f);
          convectiveCloud[ci] = Math.Clamp(cConv, 0f, 1f);
        }
      });
    }

    private void ApplyFrontalForcing(IReadOnlyList<PlanetaryWeatherSystem> systems, in PlanetaryWeatherIndices idx, double dtSeconds)
    {
      // Resolve (and start tracking) every gas the active systems push before touching the field arrays.
      foreach (var s in systems)
        foreach (var g in PlanetaryWeatherKinds.Get(s.Kind).GridGases)
          TrackGas(g.Formula);

      float forceK = 1f - MathF.Exp((float)(-dtSeconds / 550.0));
      // Row-parallel with systems applied in list order per cell: every cell sees the same sequence of
      // updates as the sequential loop, so the result is bit-identical. Gas slots were resolved above,
      // so slotByFormula is only read here.
      Parallel.For(0, LatCount, RowParallelOptions, iLat =>
      {
      for (int sIdx = 0; sIdx < systems.Count; sIdx++)
      {
        var s = systems[sIdx];
        if (s.Intensity <= 0.02f) continue;
        var profile = PlanetaryWeatherKinds.Get(s.Kind);

        float rMax = s.AngularRadiusRad * MathF.Max(1f, s.AspectRatio);
        int latMin = Math.Max(0, (int)MathF.Floor(((s.LatitudeRad - rMax) + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount));
        int latMax = Math.Min(LatCount - 1, (int)MathF.Ceiling(((s.LatitudeRad + rMax) + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount));

        if (iLat >= latMin && iLat <= latMax)
        {
          float lat = LatRadTable[iLat];
          for (int iLon = 0; iLon < LonCount; iLon++)
          {
            float inf = s.InfluenceAt(lat, LonRadTable[iLon]);
            if (inf <= 0.02f) continue;

            int ci = CellIndex(iLat, iLon);
            float wForce = forceK * MathF.Min(1f, inf * 1.4f);
            tempAnomalyC[ci] = Math.Clamp(tempAnomalyC[ci] + (s.TemperatureAnomalyC * inf - tempAnomalyC[ci]) * wForce, -14f, 14f);

            if (profile.GridCloudPush > 0f)
            {
              // Feed moisture & convective/stratiform cloud support along the system's core.
              float targetCloud = profile.GridCloudPush * inf;
              if (targetCloud > cloudDensity[ci])
                cloudDensity[ci] = Math.Clamp(cloudDensity[ci] + (targetCloud - cloudDensity[ci]) * (forceK * 0.95f), 0f, 1f);
              float targetMoist = Math.Clamp(targetCloud * 1.05f, 0f, 1.3f);
              if (targetMoist > moisture[ci])
                moisture[ci] = Math.Clamp(moisture[ci] + (targetMoist - moisture[ci]) * (forceK * 0.85f), 0f, 1.45f);
              if (profile.IsStorm)
              {
                float targetConv = Math.Clamp((targetCloud - 0.25f) * 1.15f, 0f, 0.95f);
                if (targetConv > convectiveCloud[ci])
                  convectiveCloud[ci] = Math.Clamp(convectiveCloud[ci] + (targetConv - convectiveCloud[ci]) * (forceK * 0.9f), 0f, 1f);
              }
            }

            if (profile.GridCloudClear > 0f)
            {
              float clear = 1f - profile.GridCloudClear * inf * forceK * 1.25f;
              cloudDensity[ci] *= clear;
              convectiveCloud[ci] *= clear * clear;
            }

            foreach (var g in profile.GridGases)
            {
              int k = slotByFormula[g.Formula] * CellCount + ci;
              gasAnomalies[k] = Math.Clamp(gasAnomalies[k] + g.PerInfluence * inf * forceK, -MaxGasAnomaly, MaxGasAnomaly);
            }
          }
        }
      }
      });
    }

    /// <summary>Injects a localized gas and/or temperature plume (e.g. colony exhaust, skyfire, engine) into the grid.</summary>
    public void InjectPlume(float latRad, float lonRad, string formula, float deltaFraction, float tempDeltaC = 0f)
    {
      int cLat = Math.Clamp((int)MathF.Floor((latRad + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount), 0, LatCount - 1);
      float wrappedLon = PlanetaryWeatherSystem.WrapLongitude(lonRad);
      int cLon = ((int)MathF.Floor((wrappedLon + MathF.PI) / PlanetaryWeatherSystem.TwoPi * LonCount) % LonCount + LonCount) % LonCount;

      bool hasTemp = MathF.Abs(tempDeltaC) > 1e-4f;
      bool hasGas = !string.IsNullOrEmpty(formula) && MathF.Abs(deltaFraction) > 1e-6f;
      int gasBase = hasGas ? TrackGas(formula) * CellCount : -1;

      // Stamp a smooth synoptic-scale Gaussian kernel (~±15° on the 48×96 grid) so plumes advect cleanly without 1-cell aliasing.
      const int radius = 4;
      for (int dLat = -radius; dLat <= radius; dLat++)
      {
        int iLat = Math.Clamp(cLat + dLat, 0, LatCount - 1);
        for (int dLon = -radius; dLon <= radius; dLon++)
        {
          int r2 = dLat * dLat + dLon * dLon;
          if (r2 > radius * radius) continue;
          float w = MathF.Exp(-r2 * 0.14f);
          int iLon = (cLon + dLon + LonCount) % LonCount;
          int ci = CellIndex(iLat, iLon);

          if (hasTemp)
            tempAnomalyC[ci] = Math.Clamp(tempAnomalyC[ci] + tempDeltaC * w, -14f, 14f);
          if (hasGas)
            gasAnomalies[gasBase + ci] = Math.Clamp(gasAnomalies[gasBase + ci] + deltaFraction * w, -MaxGasAnomaly, MaxGasAnomaly);
        }
      }
    }

    /// <summary>Smoothly samples temperature anomaly, cloud density, convective depth, wind, moisture, and the dominant gas plume at any sphere coordinate.</summary>
    public GridWeatherSample SampleBilinear(float latRad, float lonRad)
    {
      var w = Weights(latRad, lonRad);
      var sample = new GridWeatherSample
      {
        TempAnomalyC = w.Apply(tempAnomalyC, 0),
        CloudDensity = w.Apply(cloudDensity, 0),
        ConvectiveCloud = w.Apply(convectiveCloud, 0),
        Moisture = w.Apply(moisture, 0),
        VerticalVelocity = w.Apply(verticalVelocity, 0),
        WindLonRadPerSec = w.Apply(windLon, 0),
        WindLatRadPerSec = w.Apply(windLat, 0),
        PrecipitationRate = w.Apply(precipitationRate, 0),
        DominantGasIndex = -1,
        DominantFormula = string.Empty,
      };

      float bestAbs = 0f;
      for (int g = 0; g < formulas.Count; g++)
      {
        float val = w.Apply(gasAnomalies, g * CellCount);
        float abs = MathF.Abs(val);
        if (abs > bestAbs)
        {
          bestAbs = abs;
          sample.DominantGasIndex = g;
          sample.DominantGasDelta = val;
          sample.DominantFormula = formulas[g];
        }
      }
      return sample;
    }

    /// <summary>
    /// Strength of the synoptic-scale temperature contrast (°C across ~15°) around a sphere coordinate:
    /// the larger of the east-west and north-south differences. Fronts form where it is high.
    /// </summary>
    public float TemperatureContrastAt(float latRad, float lonRad)
    {
      int c = PlanetarySurfaceMask.CellAt(latRad, lonRad);
      int iLat = c / LonCount, iLon = c % LonCount;
      int span = Math.Max(1, LatCount / 12); // ~15° synoptic stencil (4 cells at 48×96)
      float east = tempAnomalyC[CellIndex(iLat, (iLon + span) % LonCount)];
      float west = tempAnomalyC[CellIndex(iLat, (iLon - span + LonCount) % LonCount)];
      float north = tempAnomalyC[CellIndex(Math.Min(LatCount - 1, iLat + span), iLon)];
      float south = tempAnomalyC[CellIndex(Math.Max(0, iLat - span), iLon)];
      return 0.5f * MathF.Max(MathF.Abs(east - west), MathF.Abs(north - south));
    }

    /// <summary>Interpolated anomaly of one gas at a sphere coordinate (0 if the gas is not tracked).</summary>
    public float SampleGas(float latRad, float lonRad, string formula)
    {
      int g = FindGasIndex(formula);
      return g < 0 ? 0f : Weights(latRad, lonRad).Apply(gasAnomalies, g * CellCount);
    }

    /// <summary>Interpolated anomaly of every tracked gas at a sphere coordinate, as (formula, delta) pairs.</summary>
    public void SampleGases(float latRad, float lonRad, List<(string formula, float delta)> into)
    {
      into.Clear();
      var w = Weights(latRad, lonRad);
      for (int g = 0; g < formulas.Count; g++)
        into.Add((formulas[g], w.Apply(gasAnomalies, g * CellCount)));
    }

    public PlanetaryAtmosphereGridState ExportState() => new()
    {
      LatCount = LatCount,
      LonCount = LonCount,
      TempAnomalyC = (float[])tempAnomalyC.Clone(),
      CloudDensity = (float[])cloudDensity.Clone(),
      Moisture = (float[])moisture.Clone(),
      ConvectiveCloud = (float[])convectiveCloud.Clone(),
      Disturbance = (float[])disturbance.Clone(),
      GasFormulas = formulas.ToArray(),
      GasAnomalies = (float[])gasAnomalies.Clone(),
    };

    public void Restore(PlanetaryAtmosphereGridState? state)
    {
      if (state == null) return;

      int srcLat = state.LatCount;
      int srcLon = state.LonCount;
      if (srcLat <= 0 || srcLon <= 0)
      {
        int len = state.TempAnomalyC?.Length ?? 0;
        if (!TryInferDimensions(len, out srcLat, out srcLon)) return;
      }
      int srcCells = srcLat * srcLon;

      Array.Clear(disturbance);
      if (state.Disturbance is { Length: CellCount } && srcCells == CellCount)
        Array.Copy(state.Disturbance, disturbance, CellCount);

      if (srcLat == LatCount && srcLon == LonCount)
      {
        if (state.TempAnomalyC is { Length: CellCount }) Array.Copy(state.TempAnomalyC, tempAnomalyC, CellCount);
        if (state.CloudDensity is { Length: CellCount }) Array.Copy(state.CloudDensity, cloudDensity, CellCount);
        if (state.Moisture is { Length: CellCount }) Array.Copy(state.Moisture, moisture, CellCount);
        else
        {
          for (int i = 0; i < CellCount; i++) moisture[i] = Math.Clamp(0.42f + cloudDensity[i] * 0.55f, 0f, 1.3f);
        }
        if (state.ConvectiveCloud is { Length: CellCount }) Array.Copy(state.ConvectiveCloud, convectiveCloud, CellCount);
        else
        {
          for (int i = 0; i < CellCount; i++) convectiveCloud[i] = Math.Clamp((cloudDensity[i] - 0.55f) * 0.9f, 0f, 0.7f);
        }
      }
      else
      {
        // Legacy resolution (e.g. 12×24 -> 48×96): bilinearly resample onto the current lattice.
        if (state.TempAnomalyC != null && state.TempAnomalyC.Length == srcCells)
          ResampleBilinear(state.TempAnomalyC, 0, srcLat, srcLon, tempAnomalyC, 0);
        if (state.CloudDensity != null && state.CloudDensity.Length == srcCells)
          ResampleBilinear(state.CloudDensity, 0, srcLat, srcLon, cloudDensity, 0);
        if (state.Moisture != null && state.Moisture.Length == srcCells)
          ResampleBilinear(state.Moisture, 0, srcLat, srcLon, moisture, 0);
        else
          for (int i = 0; i < CellCount; i++) moisture[i] = Math.Clamp(0.42f + cloudDensity[i] * 0.55f, 0f, 1.3f);
        if (state.ConvectiveCloud != null && state.ConvectiveCloud.Length == srcCells)
          ResampleBilinear(state.ConvectiveCloud, 0, srcLat, srcLon, convectiveCloud, 0);
        else
          for (int i = 0; i < CellCount; i++) convectiveCloud[i] = Math.Clamp((cloudDensity[i] - 0.55f) * 0.9f, 0f, 0.7f);
      }

      Array.Clear(gasAnomalies);
      var saved = state.GasAnomalies ?? Array.Empty<float>();
      var savedFormulas = state.GasFormulas ?? Array.Empty<string>();
      if (saved.Length != savedFormulas.Length * srcCells) return;

      // Gas-major, keyed by formula: match by name, so gases added or reordered since the save are fine.
      for (int g = 0; g < savedFormulas.Length; g++)
      {
        if (string.IsNullOrEmpty(savedFormulas[g])) continue;
        int slot = TrackGas(savedFormulas[g]);
        if (srcLat == LatCount && srcLon == LonCount)
          Array.Copy(saved, g * CellCount, gasAnomalies, slot * CellCount, CellCount);
        else
          ResampleBilinear(saved, g * srcCells, srcLat, srcLon, gasAnomalies, slot * CellCount);
      }
    }

    private static void ResampleBilinear(float[] src, int srcOffset, int srcLat, int srcLon, float[] dst, int dstOffset)
    {
      for (int iLat = 0; iLat < LatCount; iLat++)
      {
        float fLat = ((iLat + 0.5f) / LatCount) * srcLat - 0.5f;
        int lat0 = Math.Clamp((int)MathF.Floor(fLat), 0, srcLat - 1);
        int lat1 = Math.Clamp(lat0 + 1, 0, srcLat - 1);
        float tLat = Math.Clamp(fLat - lat0, 0f, 1f);

        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float fLon = ((iLon + 0.5f) / LonCount) * srcLon - 0.5f;
          int lon0 = ((int)MathF.Floor(fLon) % srcLon + srcLon) % srcLon;
          int lon1 = (lon0 + 1) % srcLon;
          float tLon = fLon - MathF.Floor(fLon);

          float v00 = src[srcOffset + lat0 * srcLon + lon0];
          float v10 = src[srcOffset + lat0 * srcLon + lon1];
          float v01 = src[srcOffset + lat1 * srcLon + lon0];
          float v11 = src[srcOffset + lat1 * srcLon + lon1];

          dst[dstOffset + CellIndex(iLat, iLon)] =
            (1f - tLat) * ((1f - tLon) * v00 + tLon * v10) +
            tLat * ((1f - tLon) * v01 + tLon * v11);
        }
      }
    }

    private static float BaseCondensable(in PlanetaryWeatherIndices idx) =>
      MathF.Max(idx.WaterCycle * 0.78f, MathF.Max(idx.AmmoniaCloud * 0.72f, idx.SulfurAerosol * 0.52f));

    private static float[] BuildLatTable()
    {
      var t = new float[LatCount];
      for (int i = 0; i < LatCount; i++)
        t[i] = -PlanetaryWeatherSystem.HalfPi + ((i + 0.5f) / LatCount) * MathF.PI;
      return t;
    }

    private static float[] BuildSinLatTable()
    {
      var t = new float[LatCount];
      for (int i = 0; i < LatCount; i++)
        t[i] = MathF.Sin(LatRadTable[i]);
      return t;
    }

    private static float[] BuildCosLatTable()
    {
      var t = new float[LatCount];
      for (int i = 0; i < LatCount; i++)
        t[i] = MathF.Max(0.12f, MathF.Cos(LatRadTable[i]));
      return t;
    }

    private static float[] BuildLonTable()
    {
      var t = new float[LonCount];
      for (int i = 0; i < LonCount; i++)
        t[i] = -MathF.PI + ((i + 0.5f) / LonCount) * PlanetaryWeatherSystem.TwoPi;
      return t;
    }

    private static float[] BuildSinLonTable()
    {
      var t = new float[LonCount];
      for (int i = 0; i < LonCount; i++)
        t[i] = MathF.Sin(LonRadTable[i]);
      return t;
    }

    private static float[] BuildCosLonTable()
    {
      var t = new float[LonCount];
      for (int i = 0; i < LonCount; i++)
        t[i] = MathF.Cos(LonRadTable[i]);
      return t;
    }

    /// <summary>
    /// Worker cap for the row-parallel loops (-1 = all cores, 1 = run rows sequentially). The rows
    /// write disjoint cells and keep each cell's update order, so every setting gives bit-identical
    /// results; this only trades latency for cores.
    /// </summary>
    public static int MaxParallelism
    {
      get => RowParallelOptions.MaxDegreeOfParallelism;
      set => RowParallelOptions.MaxDegreeOfParallelism = value == 0 ? -1 : value;
    }

    internal static readonly ParallelOptions RowParallelOptions = new();

    private int[] liveGasSlots = Array.Empty<int>();
    private int liveGasCount;

    /// <summary>
    /// Lists the gas slots whose anomaly field has any bit set. A field of all +0.0 is a fixed point of
    /// advection, diffusion, decay and the clamp, so leaving it out is exact (−0.0 counts as live, since
    /// the arithmetic would turn it into +0.0).
    /// </summary>
    private void MarkLiveGasFields(int gasCount)
    {
      if (liveGasSlots.Length < gasCount) liveGasSlots = new int[gasCount];
      int n = 0;
      var bits = System.Runtime.InteropServices.MemoryMarshal.Cast<float, int>(gasAnomalies.AsSpan());
      for (int g = 0; g < gasCount; g++)
      {
        if (bits.Slice(g * CellCount, CellCount).IndexOfAnyExcept(0) >= 0)
          liveGasSlots[n++] = g;
      }
      liveGasCount = n;
    }

    private static BilinearWeights Weights(float latRad, float lonRad)
    {
      float fLat = ((Math.Clamp(latRad, -PlanetaryWeatherSystem.HalfPi, PlanetaryWeatherSystem.HalfPi) + PlanetaryWeatherSystem.HalfPi) / MathF.PI) * LatCount - 0.5f;
      float wrappedLon = PlanetaryWeatherSystem.WrapLongitude(lonRad);
      float fLon = ((wrappedLon + MathF.PI) / PlanetaryWeatherSystem.TwoPi) * LonCount - 0.5f;

      int lat0 = Math.Clamp((int)MathF.Floor(fLat), 0, LatCount - 1);
      int lat1 = Math.Clamp(lat0 + 1, 0, LatCount - 1);
      float tLat = Math.Clamp(fLat - lat0, 0f, 1f);

      int lon0 = ((int)MathF.Floor(fLon) % LonCount + LonCount) % LonCount;
      int lon1 = (lon0 + 1) % LonCount;
      float tLon = fLon - MathF.Floor(fLon);

      return new BilinearWeights(
        CellIndex(lat0, lon0), CellIndex(lat0, lon1), CellIndex(lat1, lon0), CellIndex(lat1, lon1),
        (1f - tLat) * (1f - tLon), (1f - tLat) * tLon, tLat * (1f - tLon), tLat * tLon);
    }

    /// <summary>
    /// Seeds new disturbances (Gaussian uplift or subsidence blobs) at random sites. Sites with a strong
    /// temperature contrast (baroclinic eddies) or sunlit land (afternoon convection) are favoured.
    /// Deterministic in <paramref name="seed"/>; 0 seeds nothing.
    /// </summary>
    private void SeedDisturbances(in PlanetaryWeatherIndices idx, double dtDays, PlanetarySurfaceMask? surface, double solarClockSeconds, ulong seed)
    {
      if (seed == 0) return;
      float energy = MathF.Min(1.4f, idx.DynamicEnergy);
      double expected = DisturbancesPerDay * energy * dtDays;
      ulong k = 0;
      int count = (int)Math.Floor(expected);
      if (Hash01(seed, k++) < expected - count) count++;
      if (count == 0) return;

      var (subLat, subLon) = PlanetarySun.SubSolarPoint(solarClockSeconds, 0.41f, 60.0);
      float sinMaxLat = MathF.Sin(70f * MathF.PI / 180f);
      for (int n = 0; n < count; n++)
      {
        // Area-uniform site within ±70°.
        float lat = MathF.Asin((2f * Hash01(seed, k++) - 1f) * sinMaxLat);
        float lon = -MathF.PI + PlanetaryWeatherSystem.TwoPi * Hash01(seed, k++);
        float accept = Hash01(seed, k++);
        float signRoll = Hash01(seed, k++);
        float ampRoll = Hash01(seed, k++);
        float radiusRoll = Hash01(seed, k++);

        int c = PlanetarySurfaceMask.CellAt(lat, lon);
        float contrast = Math.Clamp(TemperatureContrastAt(lat, lon) / 4f, 0f, 1f);
        float land = surface != null ? Math.Clamp(1f - surface.Ocean[c] - surface.Ice[c], 0f, 1f) : 0.4f;
        float sun = PlanetarySun.Insolation(lat, lon, subLat, subLon);
        float weight = 0.40f + 0.35f * contrast + 0.25f * sun * (0.5f + land);
        if (accept > weight) continue;

        float sign = signRoll < 0.72f ? 1f : -1f;
        float amp = sign * (0.30f + 0.45f * ampRoll);
        int radius = 2 + (int)(radiusRoll * 3f); // 2..4 cells (7.5°..15°)
        StampBlob(disturbance, lat, lon, radius, amp, -1f, 1f);
      }
    }

    /// <summary>Adds a smooth Gaussian blob (cell radius, widened in longitude toward the poles) to a field.</summary>
    private static void StampBlob(float[] field, float latRad, float lonRad, int radius, float amount, float min, float max)
    {
      int c = PlanetarySurfaceMask.CellAt(latRad, lonRad);
      int cLat = c / LonCount, cLon = c % LonCount;
      float lonStretch = 1f / MathF.Max(0.3f, CosLatTable[cLat]);
      int lonRadius = (int)MathF.Ceiling(radius * lonStretch);
      float inv2Sigma2 = 2.2f / (radius * radius);
      for (int dLat = -radius; dLat <= radius; dLat++)
      {
        int iLat = cLat + dLat;
        if (iLat < 0 || iLat >= LatCount) continue;
        for (int dLon = -lonRadius; dLon <= lonRadius; dLon++)
        {
          float dl = dLon / lonStretch;
          float r2 = dLat * dLat + dl * dl;
          if (r2 > radius * radius) continue;
          int ci = CellIndex(iLat, ((cLon + dLon) % LonCount + LonCount) % LonCount);
          field[ci] = Math.Clamp(field[ci] + amount * MathF.Exp(-r2 * inv2Sigma2), min, max);
        }
      }
    }

    /// <summary>SplitMix64 hash of (seed, k) to [0, 1).</summary>
    private static float Hash01(ulong seed, ulong k)
    {
      ulong z = seed + (k + 1) * 0x9E3779B97F4A7C15UL;
      z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
      z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
      z ^= z >> 31;
      return (z >> 40) * (1f / (1UL << 24));
    }

    /// <summary>
    /// 4×4 Catmull-Rom stencil at a sphere point, clamped to the range of the 4 nearest nodes so it
    /// never overshoots (stays positive and within bounds) while keeping far sharper features than bilinear.
    /// </summary>
    private readonly struct CubicStencil
    {
      private readonly int r0, r1, r2, r3;     // row offsets (iLat * LonCount)
      private readonly int l0, l1, l2, l3;     // longitude indices
      private readonly float a0, a1, a2, a3;   // latitude weights
      private readonly float b0, b1, b2, b3;   // longitude weights

      private CubicStencil(int lat0, float tLat, int lon0, float tLon)
      {
        r0 = Math.Max(0, lat0 - 1) * LonCount;
        r1 = lat0 * LonCount;
        r2 = Math.Min(LatCount - 1, lat0 + 1) * LonCount;
        r3 = Math.Min(LatCount - 1, lat0 + 2) * LonCount;
        l0 = (lon0 - 1 + LonCount) % LonCount;
        l1 = lon0;
        l2 = (lon0 + 1) % LonCount;
        l3 = (lon0 + 2) % LonCount;
        (a0, a1, a2, a3) = CatmullRom(tLat);
        (b0, b1, b2, b3) = CatmullRom(tLon);
      }

      public static CubicStencil At(float latRad, float lonRad)
      {
        float fLat = ((Math.Clamp(latRad, -PlanetaryWeatherSystem.HalfPi, PlanetaryWeatherSystem.HalfPi) + PlanetaryWeatherSystem.HalfPi) / MathF.PI) * LatCount - 0.5f;
        float wrappedLon = PlanetaryWeatherSystem.WrapLongitude(lonRad);
        float fLon = ((wrappedLon + MathF.PI) / PlanetaryWeatherSystem.TwoPi) * LonCount - 0.5f;
        int lat0 = Math.Clamp((int)MathF.Floor(fLat), 0, LatCount - 1);
        float tLat = Math.Clamp(fLat - lat0, 0f, 1f);
        int lon0 = ((int)MathF.Floor(fLon) % LonCount + LonCount) % LonCount;
        float tLon = fLon - MathF.Floor(fLon);
        return new CubicStencil(lat0, tLat, lon0, tLon);
      }

      private static (float, float, float, float) CatmullRom(float t)
      {
        float t2 = t * t, t3 = t2 * t;
        return (
          0.5f * (-t3 + 2f * t2 - t),
          0.5f * (3f * t3 - 5f * t2 + 2f),
          0.5f * (-3f * t3 + 4f * t2 + t),
          0.5f * (t3 - t2));
      }

      private float Row(float[] f, int r) =>
        b0 * f[r + l0] + b1 * f[r + l1] + b2 * f[r + l2] + b3 * f[r + l3];

      public float Apply(float[] f)
      {
        float v = a0 * Row(f, r0) + a1 * Row(f, r1) + a2 * Row(f, r2) + a3 * Row(f, r3);
        float p = f[r1 + l1], q = f[r1 + l2], s = f[r2 + l1], u = f[r2 + l2];
        float lo = MathF.Min(MathF.Min(p, q), MathF.Min(s, u));
        float hi = MathF.Max(MathF.Max(p, q), MathF.Max(s, u));
        return Math.Clamp(v, lo, hi);
      }
    }

    private readonly struct BilinearWeights
    {
      private readonly int c00, c10, c01, c11;
      private readonly float w00, w10, w01, w11;

      public BilinearWeights(int c00, int c10, int c01, int c11, float w00, float w10, float w01, float w11)
      {
        this.c00 = c00; this.c10 = c10; this.c01 = c01; this.c11 = c11;
        this.w00 = w00; this.w10 = w10; this.w01 = w01; this.w11 = w11;
      }

      /// <summary>Interpolates a field stored at <paramref name="offset"/> + cell index.</summary>
      public float Apply(float[] field, int offset) =>
        w00 * field[offset + c00] + w10 * field[offset + c10] + w01 * field[offset + c01] + w11 * field[offset + c11];
    }
  }
}
