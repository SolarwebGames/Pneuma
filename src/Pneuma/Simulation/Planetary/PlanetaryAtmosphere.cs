using System;
using System.Collections.Generic;
using System.Linq;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Gas;

namespace SolarWeb.Pneuma.Planetary
{
  /// <summary>Flammability data for one gas. Explosive limits are in percent (vol%), like <see cref="GasProperties"/>.</summary>
  public struct PlanetaryGasHazard
  {
    public float LowerExplosiveLimitPct;
    public float UpperExplosiveLimitPct;
    public float OxidizingPotency;

    public bool IsFuel => LowerExplosiveLimitPct > 0f;
  }

  /// <summary>Combustion product for one mol of fuel: (oxygen consumed, products).</summary>
  public sealed class CombustionStoichiometry
  {
    public double O2PerMolFuel;
    public List<(string formula, double molPerMolFuel)> Products = new();
  }

  public enum BiosphereComponent { Flora, Fauna, Mats }

  public sealed class BiosphereSource
  {
    public string Formula = string.Empty;
    public BiosphereComponent Component;
    public double MolPerSec;
    /// <summary>Atmospheric feedstock consumed per mol produced (e.g. MethanoBulb turns CO2 into CH4). Null = root/food feedstock.</summary>
    public string? ConsumesFormula;
    public double ConsumesPerMol;

    public BiosphereSource() { }
    public BiosphereSource(string formula, BiosphereComponent component, double molPerSec, string? consumes = null, double consumesPerMol = 0)
    {
      Formula = formula; Component = component; MolPerSec = molPerSec;
      ConsumesFormula = consumes; ConsumesPerMol = consumesPerMol;
    }
  }

  /// <summary>Tunable parameters for <see cref="PlanetaryAtmosphere.Step"/>. Seconds are simulation seconds (1 day = 1000 s).</summary>
  public sealed class PlanetaryParams
  {
    public const double SecondsPerDay = 1000.0;

    /// <summary>
    /// Native biosphere gas production at full component health (mol/s), applied as R·H_component·(1 − x/x0).
    /// Each gas is produced by the organisms that actually make it on Ketha: methanotroph mats
    /// release H2S (CH4 → CO2 + ½H2S), MethanoBulb and SulfurVine flora release CH4 and NH3,
    /// and thiotroph fauna plus mats respire CO2. Killing one link therefore shuts off the next.
    /// </summary>
    public List<BiosphereSource> BiosphereSources = new()
    {
      new BiosphereSource("H2S", BiosphereComponent.Mats, 30),                    // sulfur from the substrate
      new BiosphereSource("CH4", BiosphereComponent.Flora, 25, "CO2", 1.0),       // MethanoBulb: CO2 (+ root H2S) -> CH4
      new BiosphereSource("H3N", BiosphereComponent.Flora, 8, "N2", 0.5),         // SulfurVine fixes N2
      new BiosphereSource("CO2", BiosphereComponent.Fauna, 5),                    // respiration of food carbon
      new BiosphereSource("CO2", BiosphereComponent.Mats, 5, "CH4", 1.0),         // methanotroph: CH4 -> CO2
    };

    /// <summary>Geological sources that never stop (vents), applied as G·(1 − x/x0).</summary>
    public Dictionary<string, double> GeologicalMolPerSec = new()
    {
      ["H2S"] = 0.5, ["CH4"] = 0.3,
    };

    public double H2EscapeTauDays = 2;
    public double COOxidationTauDaysOxic = 10;
    public double COOxidationTauDaysAnoxic = 60;
    public double SO2RainoutTauDays = 20;
    public double H2OCondenseTauDays = 5;

    /// <summary>Slow abiotic oxidation: extent = k · xO2 · xFuel (mol fuel/s).</summary>
    public double AbioticOxidationMolPerSec = 2000;
    /// <summary>Flaming combustion of fuel (mol/s) at flammability risk 1.</summary>
    public double FireMolPerSec = 300;

    public double BiosphereFallTauDays = 12;
    public double BiosphereRiseTauDays = 90;

    // Suitability thresholds (fractions at the canonical 140 kPa reference); see KethaPlanetaryAtmosphere.xml.
    public float FloraCO2Dead = 0.005f, FloraCO2Healthy = 0.014f;        // MethanoBulb needs CO2 >= 2000 Pa
    public float FaunaH2SDead = 0.04f, FaunaH2SHealthy = 0.07f;          // Thiotroph lethal thresholds 0.04-0.06
    public float FaunaO2Safe = 0.0005f, FaunaO2Lethal = 0.01f;           // Thiotroph O2 hazard toxicity 0.9
    public float MatCH4Dead = 0.03f, MatCH4Healthy = 0.057f;             // Methanotroph needs CH4 >= 8000 Pa
    public float FloraWeight = 0.45f, FaunaWeight = 0.35f, MatWeight = 0.20f;

    // Terran life (Earth plants and animals the colony's world seeds once the air allows it).
    // StandardTerrestrial plants need CO2 >= 40 Pa (~0.04%) and suffer from NH3/H2S bio-interference;
    // terran animals (O2 vital gas, lethal thresholds 8-12%) need oxygen and little CO2 or toxics.
    public float TerranPlantCO2Dead = 0.0002f, TerranPlantCO2Healthy = 0.0005f;
    public float TerranO2Dead = 0.10f, TerranO2Healthy = 0.17f;
    public float TerranAnimalCO2Safe = 0.02f, TerranAnimalCO2Lethal = 0.05f;
    public float TerranH2SSafe = 0.0003f, TerranH2SLethal = 0.003f;
    public float TerranNH3Safe = 0.003f, TerranNH3Lethal = 0.02f;

    /// <summary>Greenhouse cooling at completion (K) as CO2 and CH4 are removed.</summary>
    public float GreenhouseCoolingK = 6f;

    public float RevisionFractionStep = 0.0005f;
    public float RevisionPressureStepKpa = 0.5f;
  }

  /// <summary>
  /// Planet-scale gas inventory used for terraforming. Holds an abstracted "effective atmosphere"
  /// (moles by formula) that colony emissions and planetary engines change, plus a native-biosphere
  /// health term that pushes back toward the native composition. Maps express their local outdoor
  /// air relative to this via <see cref="ExpressRelative"/>.
  /// </summary>
  public sealed class PlanetaryAtmosphere
  {
    public const string LedgerEngines = "Engines";
    public const string LedgerColony = "Colony";
    public const string LedgerBiosphere = "Biosphere";
    public const string LedgerGeology = "Geology";
    public const string LedgerSinks = "Sinks";
    public const string LedgerFire = "Fire";
    public const string LedgerOxidation = "Oxidation";
    public const string LedgerWeather = "Weather";

    public static readonly Dictionary<string, PlanetaryGasHazard> DefaultHazards = new()
    {
      ["CH4"] = new PlanetaryGasHazard { LowerExplosiveLimitPct = 5f, UpperExplosiveLimitPct = 15f },
      ["H2S"] = new PlanetaryGasHazard { LowerExplosiveLimitPct = 4f, UpperExplosiveLimitPct = 44f },
      ["H2"] = new PlanetaryGasHazard { LowerExplosiveLimitPct = 4f, UpperExplosiveLimitPct = 75f },
      ["H3N"] = new PlanetaryGasHazard { LowerExplosiveLimitPct = 15f, UpperExplosiveLimitPct = 28f },
      ["CO"] = new PlanetaryGasHazard { LowerExplosiveLimitPct = 12.5f, UpperExplosiveLimitPct = 74f },
      ["O2"] = new PlanetaryGasHazard { OxidizingPotency = 1f },
    };

    public static readonly Dictionary<string, CombustionStoichiometry> Combustion = new()
    {
      ["CH4"] = new CombustionStoichiometry { O2PerMolFuel = 2.0, Products = { ("CO2", 1.0), ("H2O", 2.0) } },
      ["H2S"] = new CombustionStoichiometry { O2PerMolFuel = 1.5, Products = { ("OS2", 1.0), ("H2O", 1.0) } },
      ["H2"] = new CombustionStoichiometry { O2PerMolFuel = 0.5, Products = { ("H2O", 1.0) } },
      ["H3N"] = new CombustionStoichiometry { O2PerMolFuel = 0.75, Products = { ("N2", 0.5), ("H2O", 1.5) } },
      ["CO"] = new CombustionStoichiometry { O2PerMolFuel = 0.5, Products = { ("CO2", 1.0) } },
    };

    private readonly Dictionary<string, double> moles = new();
    private readonly Dictionary<string, double> canonicalFractions = new();
    private Dictionary<string, double> revisionSnapshot = new();
    private float revisionSnapshotPressure;

    public Dictionary<string, PlanetaryGasHazard> Hazards = new(DefaultHazards);

    public double ReferenceTotalMol { get; private set; }
    public float ReferencePressureKpa { get; private set; }
    public float ReferenceTemperatureK { get; private set; }
    public float CanonicalGreenhouse { get; private set; }
    public float FloraHealth { get; set; } = 1f;
    public float FaunaHealth { get; set; } = 1f;
    public float MatHealth { get; set; } = 1f;

    /// <summary>Weighted native-biosphere health, 0..1. Setting it sets every component.</summary>
    public float BiosphereHealth
    {
      get => Params.FloraWeight * FloraHealth + Params.FaunaWeight * FaunaHealth + Params.MatWeight * MatHealth;
      set { FloraHealth = FaunaHealth = MatHealth = Clamp01(value); }
    }

    public float ComponentHealth(BiosphereComponent c) => c switch
    {
      BiosphereComponent.Flora => FloraHealth,
      BiosphereComponent.Fauna => FaunaHealth,
      _ => MatHealth,
    };
    public int Revision { get; private set; }

    /// <summary>Per-category, per-formula mol accumulated since the last <see cref="RollLedger"/>.</summary>
    public Dictionary<string, Dictionary<string, double>> CurrentLedger { get; } = new();
    /// <summary>The ledger for the previous complete period (normally one day).</summary>
    public Dictionary<string, Dictionary<string, double>> LastLedger { get; private set; } = new();

    public IReadOnlyDictionary<string, double> Moles => moles;
    public IReadOnlyDictionary<string, double> CanonicalFractions => canonicalFractions;

    public double TotalMol
    {
      get { double t = 0; foreach (var v in moles.Values) t += v; return t; }
    }

    public float PressureKpa => ReferenceTotalMol > 0 ? (float)(ReferencePressureKpa * TotalMol / ReferenceTotalMol) : 0f;

    public float TemperatureK =>
      ReferenceTemperatureK - Params.GreenhouseCoolingK * (1f - Math.Min(1f, Greenhouse / Math.Max(1e-6f, CanonicalGreenhouse)));

    public float Greenhouse => (float)(Fraction("CO2") + 3.0 * Fraction("CH4"));

    public PlanetaryParams Params { get; set; } = new();

    /// <summary>Creates a planet at its canonical (pre-terraforming) composition.</summary>
    public PlanetaryAtmosphere(ExternalEnvironment canonical, double referenceTotalMol, PlanetaryParams? parameters = null)
    {
      if (parameters != null) Params = parameters;
      ReferenceTotalMol = referenceTotalMol;
      ReferencePressureKpa = canonical.TotalPressureKpa;
      ReferenceTemperatureK = canonical.TemperatureK;

      double sum = canonical.GasProportions.Where(g => !string.IsNullOrEmpty(g.Formula)).Sum(g => (double)g.Proportion);
      if (sum <= 0) sum = 1;
      foreach (var gp in canonical.GasProportions)
      {
        if (string.IsNullOrEmpty(gp.Formula) || gp.Proportion <= 0) continue;
        double frac = gp.Proportion / sum;
        canonicalFractions[gp.Formula!] = frac;
        moles[gp.Formula!] = frac * referenceTotalMol;
      }
      CanonicalGreenhouse = Greenhouse;
      TakeRevisionSnapshot();
    }

    /// <summary>Restores a saved state. Call after construction from the canonical environment.</summary>
    public void Restore(IDictionary<string, double> savedMoles, float floraHealth, float faunaHealth, float matHealth, int revision)
    {
      moles.Clear();
      foreach (var kvp in savedMoles) if (kvp.Value > 0) moles[kvp.Key] = kvp.Value;
      FloraHealth = Clamp01(floraHealth);
      FaunaHealth = Clamp01(faunaHealth);
      MatHealth = Clamp01(matHealth);
      Revision = revision;
      TakeRevisionSnapshot();
    }

    /// <summary>Overwrites the composition by fractions at a given pressure (debug presets, tests).</summary>
    public void SetComposition(IDictionary<string, double> fractions, float pressureKpa)
    {
      double sum = fractions.Values.Where(v => v > 0).Sum();
      if (sum <= 0) return;
      double total = ReferenceTotalMol * pressureKpa / ReferencePressureKpa;
      moles.Clear();
      foreach (var kvp in fractions)
        if (kvp.Value > 0) moles[kvp.Key] = kvp.Value / sum * total;
      Revision++;
      TakeRevisionSnapshot();
    }

    public double MolesOf(string formula) => moles.TryGetValue(formula, out var v) ? v : 0.0;

    public double Fraction(string formula)
    {
      double total = TotalMol;
      return total > 0 ? MolesOf(formula) / total : 0.0;
    }

    public double CanonicalFraction(string formula) => canonicalFractions.TryGetValue(formula, out var v) ? v : 0.0;

    /// <summary>Adds (or removes, when negative) moles of a gas, clamped at zero. Returns the applied delta.</summary>
    public double ApplyDelta(string formula, double mol, string? ledgerCategory = null)
    {
      if (string.IsNullOrEmpty(formula) || mol == 0 || double.IsNaN(mol)) return 0;
      double current = MolesOf(formula);
      double next = Math.Max(0, current + mol);
      double applied = next - current;
      if (next > 0) moles[formula] = next; else moles.Remove(formula);
      if (ledgerCategory != null && applied != 0) Ledger(ledgerCategory, formula, applied);
      return applied;
    }

    private void Ledger(string category, string formula, double mol)
    {
      if (!CurrentLedger.TryGetValue(category, out var byGas))
        CurrentLedger[category] = byGas = new Dictionary<string, double>();
      byGas.TryGetValue(formula, out double prev);
      byGas[formula] = prev + mol;
    }

    /// <summary>Closes the current ledger period and starts a new one.</summary>
    public void RollLedger()
    {
      LastLedger = CurrentLedger.ToDictionary(k => k.Key, k => new Dictionary<string, double>(k.Value));
      CurrentLedger.Clear();
    }

    /// <summary>
    /// Bumps <see cref="Revision"/> if the composition has drifted noticeably since the last bump.
    /// Maps re-sync their outdoor air whenever the revision changes. Returns true on a bump.
    /// </summary>
    public bool UpdateRevision()
    {
      double total = TotalMol;
      bool changed = Math.Abs(PressureKpa - revisionSnapshotPressure) > Params.RevisionPressureStepKpa;
      if (!changed && total > 0)
      {
        foreach (var formula in moles.Keys.Union(revisionSnapshot.Keys))
        {
          double now = MolesOf(formula) / total;
          revisionSnapshot.TryGetValue(formula, out double then);
          if (Math.Abs(now - then) > Params.RevisionFractionStep) { changed = true; break; }
        }
      }
      if (!changed) return false;
      Revision++;
      TakeRevisionSnapshot();
      return true;
    }

    private void TakeRevisionSnapshot()
    {
      double total = TotalMol;
      revisionSnapshot = total > 0 ? moles.ToDictionary(k => k.Key, k => k.Value / total) : new Dictionary<string, double>();
      revisionSnapshotPressure = PressureKpa;
    }

    // ── Flammability ────────────────────────────────────────────────────────────

    /// <summary>
    /// Ignition risk of the planetary air, 0..1. Mirrors the region explosion-risk calculation in
    /// ComputeMetabolismDanger: a fuel inside its explosive range scores 1, one within 5 points of
    /// its LEL scores up to 0.5, and the result scales with available oxidizer (saturating at 10% O2).
    /// </summary>
    public float FlammabilityRisk()
    {
      double total = TotalMol;
      if (total <= 0) return 0f;
      float maxRisk = 0f;
      double oxidizer = 0;
      foreach (var kvp in moles)
      {
        if (!Hazards.TryGetValue(kvp.Key, out var hz)) continue;
        double frac = kvp.Value / total;
        oxidizer += frac * hz.OxidizingPotency;
        if (!hz.IsFuel) continue;
        float pct = (float)(frac * 100.0);
        if (pct >= hz.LowerExplosiveLimitPct && pct <= hz.UpperExplosiveLimitPct) maxRisk = Math.Max(maxRisk, 1f);
        else if (pct > 0)
        {
          float near = Clamp01(1f - Math.Abs(pct - hz.LowerExplosiveLimitPct) / 5f);
          maxRisk = Math.Max(maxRisk, near * 0.5f);
        }
      }
      return maxRisk * Clamp01((float)(oxidizer / 0.1));
    }

    // ── Biosphere ───────────────────────────────────────────────────────────────

    public float FloraSuitability => SmoothStep(Params.FloraCO2Dead, Params.FloraCO2Healthy, (float)Fraction("CO2"));

    public float FaunaSuitability =>
      SmoothStep(Params.FaunaH2SDead, Params.FaunaH2SHealthy, (float)Fraction("H2S"))
      * (1f - SmoothStep(Params.FaunaO2Safe, Params.FaunaO2Lethal, (float)Fraction("O2")));

    public float MatSuitability => SmoothStep(Params.MatCH4Dead, Params.MatCH4Healthy, (float)Fraction("CH4"));

    private float TerranToxicFactor =>
      (1f - SmoothStep(Params.TerranH2SSafe, Params.TerranH2SLethal, (float)Fraction("H2S")))
      * (1f - SmoothStep(Params.TerranNH3Safe, Params.TerranNH3Lethal, (float)Fraction("H3N")));

    /// <summary>How well Earth plants can grow in the open air (0..1): enough CO2, little H2S or NH3.</summary>
    public float TerranPlantSuitability =>
      SmoothStep(Params.TerranPlantCO2Dead, Params.TerranPlantCO2Healthy, (float)Fraction("CO2")) * TerranToxicFactor;

    /// <summary>How well Earth animals can live in the open air (0..1): oxygen, little CO2, H2S or NH3.</summary>
    public float TerranAnimalSuitability =>
      SmoothStep(Params.TerranO2Dead, Params.TerranO2Healthy, (float)Fraction("O2"))
      * (1f - SmoothStep(Params.TerranAnimalCO2Safe, Params.TerranAnimalCO2Lethal, (float)Fraction("CO2")))
      * TerranToxicFactor;

    public float BiosphereSuitability =>
      Params.FloraWeight * FloraSuitability + Params.FaunaWeight * FaunaSuitability + Params.MatWeight * MatSuitability;

    // ── Time step ───────────────────────────────────────────────────────────────

    /// <summary>Advances natural planetary processes by <paramref name="dtSeconds"/> simulation seconds.</summary>
    public void Step(double dtSeconds)
    {
      if (dtSeconds <= 0) return;
      var p = Params;
      double dtDays = dtSeconds / PlanetaryParams.SecondsPerDay;

      // 1. Native biosphere production pushes depleted gases back, in proportion to the
      //    health of the organisms that make them.
      foreach (var src in p.BiosphereSources)
      {
        double deficit = Deficit(src.Formula);
        if (deficit <= 0 || src.MolPerSec <= 0) continue;
        double produced = src.MolPerSec * ComponentHealth(src.Component) * deficit * dtSeconds;
        if (src.ConsumesFormula != null && src.ConsumesPerMol > 0)
        {
          produced = Math.Min(produced, MolesOf(src.ConsumesFormula) / src.ConsumesPerMol);
          if (produced <= 0) continue;
          ApplyDelta(src.ConsumesFormula, -produced * src.ConsumesPerMol, LedgerBiosphere);
        }
        ApplyDelta(src.Formula, produced, LedgerBiosphere);
      }

      // 2. Geological sources (vents) never stop.
      foreach (var kvp in p.GeologicalMolPerSec)
      {
        double deficit = Deficit(kvp.Key);
        if (deficit > 0 && kvp.Value > 0) ApplyDelta(kvp.Key, kvp.Value * deficit * dtSeconds, LedgerGeology);
      }

      // 3. First-order sinks.
      double o2Frac = Fraction("O2");
      Decay("H2", p.H2EscapeTauDays, dtDays, null);
      Decay("CO", o2Frac >= 0.01 ? p.COOxidationTauDaysOxic : p.COOxidationTauDaysAnoxic, dtDays, "CO2");
      Decay("OS2", p.SO2RainoutTauDays, dtDays, null);
      Decay("H2O", p.H2OCondenseTauDays, dtDays, null);

      // 4. Slow abiotic oxidation of fuels by free oxygen.
      double total = TotalMol;
      if (total > 0 && MolesOf("O2") > 0)
      {
        foreach (var fuel in Combustion.Keys.ToList())
        {
          double xFuel = Fraction(fuel);
          if (xFuel <= 0) continue;
          Burn(fuel, p.AbioticOxidationMolPerSec * Fraction("O2") * xFuel * dtSeconds, LedgerOxidation);
        }
      }

      // 5. Flaming combustion when the sky itself is flammable.
      float risk = FlammabilityRisk();
      if (risk > 0)
      {
        double fuelTotal = Combustion.Keys.Sum(f => Fraction(f));
        if (fuelTotal > 0)
        {
          double burnTotal = p.FireMolPerSec * risk * dtSeconds;
          foreach (var fuel in Combustion.Keys.ToList())
          {
            double share = Fraction(fuel) / fuelTotal;
            if (share > 0) Burn(fuel, burnTotal * share, LedgerFire);
          }
        }
      }

      // 6. Each biosphere component relaxes toward its current suitability.
      FloraHealth = Relax(FloraHealth, FloraSuitability, dtDays);
      FaunaHealth = Relax(FaunaHealth, FaunaSuitability, dtDays);
      MatHealth = Relax(MatHealth, MatSuitability, dtDays);
    }

    private double Deficit(string formula)
    {
      double x0 = CanonicalFraction(formula);
      return x0 > 0 ? Clamp01d(1.0 - Fraction(formula) / x0) : 0;
    }

    private float Relax(float health, float target, double dtDays)
    {
      double tau = target < health ? Params.BiosphereFallTauDays : Params.BiosphereRiseTauDays;
      double k = 1.0 - Math.Exp(-dtDays / Math.Max(1e-6, tau));
      return Clamp01((float)(health + (target - health) * k));
    }

    private void Decay(string formula, double tauDays, double dtDays, string? product)
    {
      double m = MolesOf(formula);
      if (m <= 0 || tauDays <= 0) return;
      double removed = m * (1.0 - Math.Exp(-dtDays / tauDays));
      ApplyDelta(formula, -removed, LedgerSinks);
      if (product != null) ApplyDelta(product, removed, LedgerSinks);
    }

    /// <summary>Burns up to <paramref name="molFuel"/> of a fuel, limited by available O2. Returns extent burned.</summary>
    public double ApplyCombustion(string fuel, double molFuel, string ledger = LedgerWeather)
    {
      if (molFuel <= 0 || !Combustion.TryGetValue(fuel, out var st)) return 0;
      double o2 = MolesOf("O2");
      double limit = Math.Min(MolesOf(fuel), st.O2PerMolFuel > 0 ? o2 / st.O2PerMolFuel : double.MaxValue);
      double extent = Math.Min(molFuel, limit);
      if (extent <= 0) return 0;
      ApplyDelta(fuel, -extent, ledger);
      ApplyDelta("O2", -extent * st.O2PerMolFuel, ledger);
      foreach (var (product, coeff) in st.Products) ApplyDelta(product, extent * coeff, ledger);
      return extent;
    }

    /// <summary>Burns up to <paramref name="molFuel"/> of a fuel, limited by available O2.</summary>
    private void Burn(string fuel, double molFuel, string ledger) => ApplyCombustion(fuel, molFuel, ledger);

    // ── Map expression ──────────────────────────────────────────────────────────

    /// <summary>
    /// Expresses a local environment (biome or landmark variant of the canonical air) under the
    /// current planetary state. Gases in the canonical mix scale by planet/canonical, so a
    /// local excess (e.g. 1.5× H2S at vent fields) persists proportionally; gases absent from the
    /// canonical mix (O2, H2, CO…) are added from the planet. Before any terraforming
    /// (<see cref="Revision"/> == 0) the local environment is returned unchanged.
    /// </summary>
    public ExternalEnvironment ExpressRelative(ExternalEnvironment local, ExternalEnvironment canonical)
    {
      if (Revision == 0) return local;

      var canon = Normalized(canonical);
      var loc = Normalized(local);
      double total = TotalMol;
      var result = new Dictionary<string, double>();
      foreach (var formula in loc.Keys.Union(canon.Keys).Union(moles.Keys))
      {
        double planetFrac = total > 0 ? MolesOf(formula) / total : 0;
        loc.TryGetValue(formula, out double l);
        canon.TryGetValue(formula, out double c);
        double v = c > 0 ? planetFrac * l / c : planetFrac + l;
        if (v > 0) result[formula] = v;
      }
      double sum = result.Values.Sum();

      var env = new ExternalEnvironment
      {
        Name = local.Name,
        TemperatureK = local.TemperatureK + (TemperatureK - canonical.TemperatureK),
        TotalPressureKpa = Math.Max(1f, local.TotalPressureKpa * PressureKpa / Math.Max(1e-3f, canonical.TotalPressureKpa)),
        GasProportions = new List<ExternalEnvironment.GasProportion>(),
        // A sea covering the map is the map's own, not the planet's air: carry it over unchanged.
        LiquidDepthM = local.LiquidDepthM,
        LiquidProportions = local.LiquidProportions != null
          ? new List<ExternalEnvironment.GasProportion>(local.LiquidProportions)
          : new List<ExternalEnvironment.GasProportion>(),
      };
      if (sum <= 0) return env;
      foreach (var kvp in result.OrderByDescending(k => k.Value))
        env.GasProportions.Add(new ExternalEnvironment.GasProportion(kvp.Key) { Proportion = (float)(kvp.Value / sum) });
      return env;
    }

    private static Dictionary<string, double> Normalized(ExternalEnvironment env)
    {
      var d = new Dictionary<string, double>();
      if (env?.GasProportions == null) return d;
      foreach (var gp in env.GasProportions)
      {
        if (string.IsNullOrEmpty(gp.Formula) || gp.Proportion <= 0) continue;
        d.TryGetValue(gp.Formula!, out double prev);
        d[gp.Formula!] = prev + gp.Proportion;
      }
      double sum = d.Values.Sum();
      if (sum > 0) foreach (var key in d.Keys.ToList()) d[key] /= sum;
      return d;
    }

    /// <summary>
    /// Builds a hazard table from a gas registry so the planet's explosive limits match the gas defs.
    /// Only free oxidizers count as oxidizer: the registry derives potency from oxygen and halogen
    /// atoms, which would make bound oxygen (CO2, H2O, SO2) support combustion. A molecule counts
    /// only if it is made purely of O, N and halogens (O2, O3, N2O, F2, Cl2).
    /// </summary>
    public static Dictionary<string, PlanetaryGasHazard> HazardsFromRegistry(GasRegistry registry)
    {
      var table = new Dictionary<string, PlanetaryGasHazard>(DefaultHazards);
      foreach (var gas in registry.AllGases)
      {
        var props = gas.Properties;
        float oxidizer = IsFreeOxidizer(gas.ChemicalFormula) ? props.OxidizingPotency : 0f;
        if (props.LowerExplosiveLimit <= 0 && oxidizer <= 0) continue;
        table[gas.ChemicalFormula] = new PlanetaryGasHazard
        {
          LowerExplosiveLimitPct = props.LowerExplosiveLimit,
          UpperExplosiveLimitPct = props.UpperExplosiveLimit,
          OxidizingPotency = oxidizer,
        };
      }
      return table;
    }

    public static bool IsFreeOxidizer(string formula)
    {
      if (string.IsNullOrEmpty(formula)) return false;
      bool hasOxidizingAtom = false;
      for (int i = 0; i < formula.Length; i++)
      {
        char c = formula[i];
        if (!char.IsUpper(c)) continue;
        string symbol = i + 1 < formula.Length && char.IsLower(formula[i + 1]) ? formula.Substring(i, 2) : c.ToString();
        switch (symbol)
        {
          case "O": case "F": case "Cl": case "Br": case "I": hasOxidizingAtom = true; break;
          case "N": break;
          default: return false;
        }
      }
      return hasOxidizingAtom;
    }

    /// <summary>
    /// Hermite ramp from 0 at <paramref name="edge0"/> to 1 at <paramref name="edge1"/>. Edges may be
    /// descending (edge0 &gt; edge1) for a ramp that falls as <paramref name="x"/> rises.
    /// </summary>
    public static float SmoothStep(float edge0, float edge1, float x)
    {
      float span = edge1 - edge0;
      if (MathF.Abs(span) < 1e-9f) span = 1e-9f;
      float t = Clamp01((x - edge0) / span);
      return t * t * (3f - 2f * t);
    }

    private static float Clamp01(float v) => v < 0 ? 0 : v > 1 ? 1 : v;
    private static double Clamp01d(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
  }
}
