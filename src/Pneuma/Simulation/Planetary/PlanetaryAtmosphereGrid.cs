using System;
using System.Collections.Generic;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Bilinearly interpolated local atmospheric grid sample at (lat, lon).</summary>
  public struct GridWeatherSample
  {
    public float TempAnomalyC;
    public float CloudDensity;
    /// <summary>Slot of the gas with the largest absolute anomaly here, or -1 if none.</summary>
    public int DominantGasIndex;
    public float DominantGasDelta;
    /// <summary>Formula of the dominant gas, or empty if none.</summary>
    public string DominantFormula;
  }

  /// <summary>Serializable snapshot of <see cref="PlanetaryAtmosphereGrid"/>.</summary>
  public sealed class PlanetaryAtmosphereGridState
  {
    public float[] TempAnomalyC = Array.Empty<float>();
    public float[] CloudDensity = Array.Empty<float>();
    /// <summary>Formula of each gas block in <see cref="GasAnomalies"/>.</summary>
    public string[] GasFormulas = Array.Empty<string>();
    /// <summary>Gas-major anomalies: block g (of <see cref="PlanetaryAtmosphereGrid.CellCount"/> cells) belongs to <see cref="GasFormulas"/>[g].</summary>
    public float[] GasAnomalies = Array.Empty<float>();
  }

  /// <summary>
  /// Coarse 12x24 spherical lat/lon advection grid modeling planet-wide temperature anomalies,
  /// cloud condensation decks, and downwind gas plume transport via semi-Lagrangian advection
  /// and spherical eddy diffusion. Zero Unity/RimWorld dependencies.
  ///
  /// Gases are keyed by chemical formula and tracked on demand: any gas the simulation injects
  /// (colony plumes, weather system signatures, or <see cref="TrackGas"/> from a gas registry) gets
  /// its own anomaly field the first time it appears. Storage is gas-major, so adding a gas appends a block.
  /// </summary>
  public sealed class PlanetaryAtmosphereGrid
  {
    public const int LatCount = 12;
    public const int LonCount = 24;
    public const int CellCount = LatCount * LonCount;

    private const float MaxGasAnomaly = 0.04f;

    private readonly float[] tempAnomalyC = new float[CellCount];
    private readonly float[] cloudDensity = new float[CellCount];
    private readonly float[] scratchTemp = new float[CellCount];
    private readonly float[] scratchCloud = new float[CellCount];

    private readonly List<string> formulas = new();
    private readonly Dictionary<string, int> slotByFormula = new();
    private float[] gasAnomalies = Array.Empty<float>();
    private float[] scratchGas = Array.Empty<float>();

    public ReadOnlySpan<float> TempAnomalyC => tempAnomalyC;
    public ReadOnlySpan<float> CloudDensity => cloudDensity;

    /// <summary>Formulas of the gases the grid currently tracks, in slot order.</summary>
    public IReadOnlyList<string> TrackedFormulas => formulas;
    public int TrackedGasCount => formulas.Count;

    public static int CellIndex(int iLat, int iLon) => iLat * LonCount + iLon;

    public static float CellLatRad(int iLat) =>
      -PlanetaryWeatherSystem.HalfPi + ((iLat + 0.5f) / LatCount) * MathF.PI;

    public static float CellLonRad(int iLon) =>
      -MathF.PI + ((iLon + 0.5f) / LonCount) * PlanetaryWeatherSystem.TwoPi;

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

    /// <summary>Seeds an initial realistic cloud and gentle thermal pattern from the current chemistry.</summary>
    public void SeedFromChemistry(in PlanetaryWeatherIndices idx, IReadOnlyList<PlanetaryWeatherSystem> systems)
    {
      Array.Clear(tempAnomalyC);
      Array.Clear(cloudDensity);
      Array.Clear(gasAnomalies);

      if (idx.DynamicEnergy <= 0.05f) return;

      float baseCondensable = MathF.Max(idx.WaterCycle * 0.72f, MathF.Max(idx.AmmoniaCloud * 0.68f, idx.SulfurAerosol * 0.48f));
      for (int iLat = 0; iLat < LatCount; iLat++)
      {
        float lat = CellLatRad(iLat);
        float latBand = 0.75f + 0.35f * MathF.Cos(lat * 2.2f);
        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = CellLonRad(iLon);
          int ci = CellIndex(iLat, iLon);
          float wave = 0.5f + 0.5f * MathF.Sin(lon * 2f + lat * 1.5f);
          tempAnomalyC[ci] = MathF.Sin(lon * 3f - lat * 2f) * 2.2f * MathF.Min(1.2f, idx.DynamicEnergy);
          cloudDensity[ci] = Math.Clamp(baseCondensable * latBand * (0.45f + 0.55f * wave), 0f, 0.92f);
        }
      }

      if (systems != null)
        ApplyFrontalForcing(systems, idx, dtSeconds: 400.0);
    }

    /// <summary>
    /// Advances the global temperature, cloud, and gas plume fields by <paramref name="dtSeconds"/>
    /// using semi-Lagrangian advection, spherical eddy diffusion, frontal forcing, and condensation.
    /// </summary>
    public void Step(
      PlanetaryAtmosphere planet,
      IReadOnlyList<PlanetaryWeatherSystem> systems,
      in PlanetaryWeatherIndices idx,
      double dtSeconds)
    {
      if (planet == null || dtSeconds <= 0) return;

      if (idx.DynamicEnergy <= 0.05f)
      {
        Array.Clear(tempAnomalyC);
        Array.Clear(cloudDensity);
        Array.Clear(gasAnomalies);
        return;
      }

      float dt = (float)dtSeconds;
      double dtDays = dtSeconds / PlanetaryParams.SecondsPerDay;
      int gasCount = formulas.Count;

      // 1. Semi-Lagrangian advection along the 3-cell wind field + Rossby wave meandering.
      for (int iLat = 0; iLat < LatCount; iLat++)
      {
        float lat = CellLatRad(iLat);
        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = CellLonRad(iLon);
          int ci = CellIndex(iLat, iLon);

          float vLon = PlanetaryWeatherSystem.ZonalCirculationRadPerSec(lat, idx.DynamicEnergy);
          float vLat = (0.06f / (float)PlanetaryParams.SecondsPerDay) * idx.DynamicEnergy * MathF.Sin(lon * 3f + lat * 2f);

          float srcLat = Math.Clamp(lat - vLat * dt, -PlanetaryWeatherSystem.HalfPi + 0.05f, PlanetaryWeatherSystem.HalfPi - 0.05f);
          float srcLon = PlanetaryWeatherSystem.WrapLongitude(lon - vLon * dt);

          var w = Weights(srcLat, srcLon);
          scratchTemp[ci] = w.Apply(tempAnomalyC, 0);
          scratchCloud[ci] = w.Apply(cloudDensity, 0);
          for (int g = 0; g < gasCount; g++)
            scratchGas[g * CellCount + ci] = w.Apply(gasAnomalies, g * CellCount);
        }
      }

      // 2. Spherical eddy diffusion (4-neighbor Laplacian) + radiative relaxation.
      float diffK = Math.Clamp((float)(0.22 * dtDays), 0f, 0.22f);
      float tempDecay = MathF.Exp((float)(-dtDays / 2.5));
      float gasDecay = MathF.Exp((float)(-dtDays / 3.0));

      for (int iLat = 0; iLat < LatCount; iLat++)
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

          for (int g = 0; g < gasCount; g++)
          {
            int b = g * CellCount;
            float cur = scratchGas[b + ci];
            float avgG = 0.25f * (scratchGas[b + cN] + scratchGas[b + cS] + scratchGas[b + cE] + scratchGas[b + cW]);
            gasAnomalies[b + ci] = Math.Clamp((cur + diffK * (avgG - cur)) * gasDecay, -MaxGasAnomaly, MaxGasAnomaly);
          }
        }
      }

      // 3. Frontal forcing (warm/cold air masses, frontal uplift clouds, storm gas signatures).
      if (systems != null)
        ApplyFrontalForcing(systems, idx, dtSeconds);

      // 4. Temperature-dependent cloud condensation/evaporation.
      float condensableBase = MathF.Max(idx.WaterCycle * 0.72f, MathF.Max(idx.AmmoniaCloud * 0.68f, idx.SulfurAerosol * 0.48f));
      float cloudRelax = 1f - MathF.Exp((float)(-dtDays / 0.8));
      int h2o = FindGasIndex("H2O");
      for (int i = 0; i < CellCount; i++)
      {
        // Cooler air condenses more cloud; warmer air evaporates cloud decks.
        float tempMod = 1f + Math.Clamp(-tempAnomalyC[i] / 18f, -0.45f, 0.55f);
        float h2oBoost = h2o >= 0 ? Math.Clamp(gasAnomalies[h2o * CellCount + i] * 8f, -0.15f, 0.25f) : 0f;
        float targetCloud = Math.Clamp(condensableBase * tempMod + h2oBoost, 0f, 0.95f);
        cloudDensity[i] = Math.Clamp(cloudDensity[i] + (targetCloud - cloudDensity[i]) * cloudRelax, 0f, 1f);
      }
    }

    private void ApplyFrontalForcing(IReadOnlyList<PlanetaryWeatherSystem> systems, in PlanetaryWeatherIndices idx, double dtSeconds)
    {
      // Resolve (and start tracking) every gas the active systems push before touching the field arrays.
      foreach (var s in systems)
        foreach (var g in PlanetaryWeatherKinds.Get(s.Kind).GridGases)
          TrackGas(g.Formula);

      float forceK = 1f - MathF.Exp((float)(-dtSeconds / 550.0));
      for (int iLat = 0; iLat < LatCount; iLat++)
      {
        float lat = CellLatRad(iLat);
        for (int iLon = 0; iLon < LonCount; iLon++)
        {
          float lon = CellLonRad(iLon);
          int ci = CellIndex(iLat, iLon);

          float targetTemp = 0f;
          float maxInf = 0f;
          float cloudPush = 0f;

          for (int sIdx = 0; sIdx < systems.Count; sIdx++)
          {
            var s = systems[sIdx];
            float inf = s.InfluenceAt(lat, lon);
            if (inf <= 0.02f) continue;

            targetTemp += s.TemperatureAnomalyC * inf;
            if (inf > maxInf) maxInf = inf;

            var profile = PlanetaryWeatherKinds.Get(s.Kind);
            if (profile.GridCloudPush > 0f)
              cloudPush = MathF.Max(cloudPush, profile.GridCloudPush * inf);
            if (profile.GridCloudClear > 0f)
              cloudDensity[ci] *= 1f - profile.GridCloudClear * inf * forceK;
            foreach (var g in profile.GridGases)
            {
              int k = slotByFormula[g.Formula] * CellCount + ci;
              gasAnomalies[k] = Math.Clamp(gasAnomalies[k] + g.PerInfluence * inf * forceK, -MaxGasAnomaly, MaxGasAnomaly);
            }
          }

          if (maxInf > 0.02f)
            tempAnomalyC[ci] = Math.Clamp(tempAnomalyC[ci] + (targetTemp - tempAnomalyC[ci]) * (forceK * MathF.Min(1f, maxInf * 1.4f)), -14f, 14f);

          if (cloudPush > 0.01f)
            cloudDensity[ci] = Math.Clamp(cloudDensity[ci] + (cloudPush - cloudDensity[ci]) * (forceK * 1.25f), 0f, 1f);
        }
      }
    }

    /// <summary>Injects a localized gas and/or temperature plume (e.g. colony exhaust, skyfire, engine) into the grid.</summary>
    public void InjectPlume(float latRad, float lonRad, string formula, float deltaFraction, float tempDeltaC = 0f)
    {
      int iLat = Math.Clamp((int)MathF.Floor((latRad + PlanetaryWeatherSystem.HalfPi) / MathF.PI * LatCount), 0, LatCount - 1);
      float wrappedLon = PlanetaryWeatherSystem.WrapLongitude(lonRad);
      int iLon = ((int)MathF.Floor((wrappedLon + MathF.PI) / PlanetaryWeatherSystem.TwoPi * LonCount) % LonCount + LonCount) % LonCount;

      int ci = CellIndex(iLat, iLon);
      if (MathF.Abs(tempDeltaC) > 1e-4f)
        tempAnomalyC[ci] = Math.Clamp(tempAnomalyC[ci] + tempDeltaC, -14f, 14f);

      if (!string.IsNullOrEmpty(formula) && MathF.Abs(deltaFraction) > 1e-6f)
      {
        int k = TrackGas(formula) * CellCount + ci;
        gasAnomalies[k] = Math.Clamp(gasAnomalies[k] + deltaFraction, -MaxGasAnomaly, MaxGasAnomaly);
      }
    }

    /// <summary>Smoothly samples temperature anomaly, cloud density, and the dominant gas plume at any sphere coordinate.</summary>
    public GridWeatherSample SampleBilinear(float latRad, float lonRad)
    {
      var w = Weights(latRad, lonRad);
      var sample = new GridWeatherSample
      {
        TempAnomalyC = w.Apply(tempAnomalyC, 0),
        CloudDensity = w.Apply(cloudDensity, 0),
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
    /// Strength of the temperature contrast (°C across one cell) around a sphere coordinate: the larger
    /// of the east-west and north-south differences between neighbouring cells. Fronts form where it is high.
    /// </summary>
    public float TemperatureContrastAt(float latRad, float lonRad)
    {
      int c = PlanetarySurfaceMask.CellAt(latRad, lonRad);
      int iLat = c / LonCount, iLon = c % LonCount;
      float east = tempAnomalyC[CellIndex(iLat, (iLon + 1) % LonCount)];
      float west = tempAnomalyC[CellIndex(iLat, (iLon - 1 + LonCount) % LonCount)];
      float north = tempAnomalyC[CellIndex(Math.Min(LatCount - 1, iLat + 1), iLon)];
      float south = tempAnomalyC[CellIndex(Math.Max(0, iLat - 1), iLon)];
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
      TempAnomalyC = (float[])tempAnomalyC.Clone(),
      CloudDensity = (float[])cloudDensity.Clone(),
      GasFormulas = formulas.ToArray(),
      GasAnomalies = (float[])gasAnomalies.Clone(),
    };

    public void Restore(PlanetaryAtmosphereGridState? state)
    {
      if (state == null) return;
      if (state.TempAnomalyC is { Length: CellCount }) Array.Copy(state.TempAnomalyC, tempAnomalyC, CellCount);
      if (state.CloudDensity is { Length: CellCount }) Array.Copy(state.CloudDensity, cloudDensity, CellCount);

      Array.Clear(gasAnomalies);
      var saved = state.GasAnomalies ?? Array.Empty<float>();
      var savedFormulas = state.GasFormulas ?? Array.Empty<string>();

      if (saved.Length != savedFormulas.Length * CellCount) return;

      // Gas-major, keyed by formula: match by name, so gases added or reordered since the save are fine.
      for (int g = 0; g < savedFormulas.Length; g++)
      {
        if (string.IsNullOrEmpty(savedFormulas[g])) continue;
        int slot = TrackGas(savedFormulas[g]);
        Array.Copy(saved, g * CellCount, gasAnomalies, slot * CellCount, CellCount);
      }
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
