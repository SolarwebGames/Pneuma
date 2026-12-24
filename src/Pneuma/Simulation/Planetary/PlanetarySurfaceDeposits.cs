using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Names of the surface deposits weather leaves behind.</summary>
  public static class PlanetaryDepositMaterials
  {
    /// <summary>Rain and condensation (H2O). Evaporates back on the day side.</summary>
    public const string Water = "Water";
    /// <summary>Sulfur dioxide washed out by rain (O2S).</summary>
    public const string Sulfate = "Sulfate";
    /// <summary>Chlorine washed out or deposited by fog (Cl2).</summary>
    public const string Chloride = "Chloride";
    /// <summary>Organic haze from methane photolysis (CH4).</summary>
    public const string Tholin = "Tholin";
  }

  /// <summary>Serializable snapshot of <see cref="PlanetarySurfaceDeposits"/>.</summary>
  public sealed class PlanetarySurfaceDepositsState
  {
    public string[] Materials = Array.Empty<string>();
    /// <summary>Material-major: block m (of <see cref="PlanetaryAtmosphereGrid.CellCount"/> cells) belongs to <see cref="Materials"/>[m].</summary>
    public double[] Moles = Array.Empty<double>();
  }

  /// <summary>
  /// What weather has deposited on the ground, per grid cell. Materials are keyed by name and tracked on
  /// demand. Amounts are in moles of the gas that was removed from the air (e.g. Sulfate counts mol O2S),
  /// so deposits and the planet's Weather ledger balance exactly.
  /// </summary>
  public sealed class PlanetarySurfaceDeposits
  {
    private const int Cells = PlanetaryAtmosphereGrid.CellCount;

    private readonly List<string> materials = new();
    private readonly Dictionary<string, int> slotByMaterial = new();
    private double[] moles = Array.Empty<double>();
    private readonly float[] weightScratch = new float[Cells];
    // The system state weightScratch was computed for: a system usually lays several materials in one step.
    private (float, float, float, float, float, float) weightKey;
    private float weightTotal;
    private bool weightsValid;
    private readonly double[] removedScratch = new double[Cells];

    public IReadOnlyList<string> Materials => materials;

    public int Track(string material)
    {
      if (string.IsNullOrEmpty(material)) throw new ArgumentException("Material is required.", nameof(material));
      if (slotByMaterial.TryGetValue(material, out int slot)) return slot;
      slot = materials.Count;
      materials.Add(material);
      slotByMaterial[material] = slot;
      Array.Resize(ref moles, materials.Count * Cells);
      return slot;
    }

    public double At(string material, int cell) =>
      slotByMaterial.TryGetValue(material, out int slot) ? moles[slot * Cells + cell] : 0.0;

    public double AtPoint(string material, float latRad, float lonRad) =>
      At(material, PlanetarySurfaceMask.CellAt(latRad, lonRad));

    public double Total(string material)
    {
      if (!slotByMaterial.TryGetValue(material, out int slot)) return 0.0;
      double sum = 0;
      for (int c = 0; c < Cells; c++) sum += moles[slot * Cells + c];
      return sum;
    }

    public void Add(string material, int cell, double mol)
    {
      if (mol <= 0) return;
      // Track first: it may resize (replace) the array, which must not be read before that.
      int slot = Track(material);
      moles[slot * Cells + cell] += mol;
    }

    /// <summary>Removes up to <paramref name="mol"/>; returns the amount actually removed.</summary>
    public double Remove(string material, int cell, double mol)
    {
      if (mol <= 0 || !slotByMaterial.TryGetValue(material, out int slot)) return 0;
      int k = slot * Cells + cell;
      double taken = Math.Min(mol, moles[k]);
      moles[k] -= taken;
      return taken;
    }

    /// <summary>Spreads a deposit over the cells under a weather system, weighted by its influence.</summary>
    public void DepositUnder(PlanetaryWeatherSystem system, string material, double mol)
    {
      if (mol <= 0) return;
      int slot = Track(material);

      float total = UpdateWeights(system);
      if (total <= 0f)
      {
        moles[slot * Cells + PlanetarySurfaceMask.CellAt(system.LatitudeRad, system.LongitudeRad)] += mol;
        return;
      }
      for (int c = 0; c < Cells; c++)
        if (weightScratch[c] > 0f) moles[slot * Cells + c] += mol * (weightScratch[c] / total);
    }

    /// <summary>
    /// Fills <see cref="weightScratch"/> with the system's influence times cell area and returns the sum.
    /// Rows are computed in parallel; the sum runs in cell order, so it does not depend on thread count.
    /// </summary>
    private float UpdateWeights(PlanetaryWeatherSystem system)
    {
      // Everything InfluenceAt reads.
      var key = (system.LatitudeRad, system.LongitudeRad, system.AngularRadiusRad, system.AspectRatio, system.OrientationRad, system.Intensity);
      if (weightsValid && key.Equals(weightKey)) return weightTotal;

      Parallel.For(0, PlanetaryAtmosphereGrid.LatCount, PlanetaryAtmosphereGrid.RowParallelOptions, iLat =>
      {
        float lat = PlanetaryAtmosphereGrid.CellLatRad(iLat);
        // Cells shrink toward the poles: weight by area (cos lat) so deposits per area follow influence.
        float area = MathF.Cos(lat);
        for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
          weightScratch[PlanetaryAtmosphereGrid.CellIndex(iLat, iLon)] = system.InfluenceAt(lat, PlanetaryAtmosphereGrid.CellLonRad(iLon)) * area;
      });

      float total = 0f;
      for (int c = 0; c < Cells; c++) total += weightScratch[c];
      weightKey = key;
      weightTotal = total;
      weightsValid = true;
      return total;
    }

    /// <summary>
    /// Removes a share of a material from every cell that holds some; <paramref name="rate"/> gets the
    /// latitude row and cell index and must be safe to call from several threads. Returns the moles
    /// removed, summed in cell order so the result does not depend on thread count.
    /// </summary>
    internal double RemoveShare(string material, Func<int, int, double> rate)
    {
      if (!slotByMaterial.TryGetValue(material, out int slot)) return 0;
      Parallel.For(0, PlanetaryAtmosphereGrid.LatCount, PlanetaryAtmosphereGrid.RowParallelOptions, iLat =>
      {
        for (int iLon = 0; iLon < PlanetaryAtmosphereGrid.LonCount; iLon++)
        {
          int c = PlanetaryAtmosphereGrid.CellIndex(iLat, iLon);
          int k = slot * Cells + c;
          double held = moles[k];
          double mol = held > 0 ? held * rate(iLat, c) : 0;
          double taken = mol > 0 ? Math.Min(mol, held) : 0;
          moles[k] = held - taken;
          removedScratch[c] = taken;
        }
      });
      double removed = 0;
      for (int c = 0; c < Cells; c++) removed += removedScratch[c];
      return removed;
    }

    public PlanetarySurfaceDepositsState ExportState() => new()
    {
      Materials = materials.ToArray(),
      Moles = (double[])moles.Clone(),
    };

    public void Restore(PlanetarySurfaceDepositsState? state)
    {
      Array.Clear(moles);
      if (state?.Materials == null || state.Moles == null || state.Materials.Length == 0) return;

      int matCount = state.Materials.Length;
      if (state.Moles.Length == matCount * Cells)
      {
        for (int m = 0; m < matCount; m++)
        {
          if (string.IsNullOrEmpty(state.Materials[m])) continue;
          int slot = Track(state.Materials[m]);
          Array.Copy(state.Moles, m * Cells, moles, slot * Cells, Cells);
        }
        return;
      }

      // Legacy grid size (e.g. 12x24 -> 48x96): distribute each old cell evenly across its covered new cells
      // so total deposited moles are strictly conserved.
      if (state.Moles.Length % matCount != 0) return;
      int oldCells = state.Moles.Length / matCount;
      if (!PlanetaryAtmosphereGrid.TryInferDimensions(oldCells, out int oldLat, out int oldLon)) return;

      for (int m = 0; m < matCount; m++)
      {
        if (string.IsNullOrEmpty(state.Materials[m])) continue;
        int slot = Track(state.Materials[m]);
        int dstBase = slot * Cells;
        int srcBase = m * oldCells;

        for (int oLat = 0; oLat < oldLat; oLat++)
        {
          int nLat0 = oLat * PlanetaryAtmosphereGrid.LatCount / oldLat;
          int nLat1 = Math.Max(nLat0 + 1, (oLat + 1) * PlanetaryAtmosphereGrid.LatCount / oldLat);
          for (int oLon = 0; oLon < oldLon; oLon++)
          {
            double val = state.Moles[srcBase + oLat * oldLon + oLon];
            if (val <= 0) continue;
            int nLon0 = oLon * PlanetaryAtmosphereGrid.LonCount / oldLon;
            int nLon1 = Math.Max(nLon0 + 1, (oLon + 1) * PlanetaryAtmosphereGrid.LonCount / oldLon);
            int subCount = (nLat1 - nLat0) * (nLon1 - nLon0);
            double share = val / subCount;
            for (int nLat = nLat0; nLat < nLat1; nLat++)
              for (int nLon = nLon0; nLon < nLon1; nLon++)
                moles[dstBase + PlanetaryAtmosphereGrid.CellIndex(nLat, nLon)] += share;
          }
        }
      }
    }
  }

  /// <summary>What a weather kind's feedback sees for one system on one step.</summary>
  public sealed class PlanetaryWeatherFeedbackContext
  {
    public PlanetaryAtmosphere Planet = null!;
    public PlanetaryWeatherParams Params = null!;
    public PlanetaryWeatherSystem System = null!;
    /// <summary>System area relative to a 0.35 rad reference, times intensity (and daylight for sunlight-driven kinds).</summary>
    public float AreaScale;
    public double DtSeconds;
    internal PlanetarySurfaceDeposits Deposits = null!;

    /// <summary>Removes gas from the planet's air (Weather ledger) and returns the moles actually removed.</summary>
    public double RemoveGas(string formula, double mol) =>
      mol > 0 ? -Planet.ApplyDelta(formula, -mol, PlanetaryAtmosphere.LedgerWeather) : 0;

    /// <summary>Lays a deposit on the ground under this system.</summary>
    public void Deposit(string material, double mol) => Deposits.DepositUnder(System, material, mol);

    /// <summary>Removes gas from the air and deposits it under this system as <paramref name="material"/>.</summary>
    public double RainOut(string formula, string material, double mol)
    {
      double removed = RemoveGas(formula, mol);
      Deposit(material, removed);
      return removed;
    }
  }
}
