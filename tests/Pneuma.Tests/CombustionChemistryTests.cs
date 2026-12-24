using System;
using System.Collections.Generic;
using NUnit.Framework;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Gas;
using SolarWeb.Pneuma.Jobs.Combustion;
using SolarWeb.Pneuma.Simulation;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Grid;
using SolarWeb.Pneuma.MathA;
using Unity.Collections;

namespace SolarWeb.Pneuma.Tests
{
  /// <summary>
  /// Combustion recipes come from atoms and formation enthalpies alone: any fuel in any oxidizer, with
  /// atoms conserved and Hess's-law heat.
  /// </summary>
  public class CombustionChemistryTests
  {
    private GasRegistry registry = null!;
    private AtomicRegistry atoms = null!;
    private readonly Dictionary<string, int> id = new();

    private static AtomDefinition Atom(string symbol, int z, float mass, float en, int group, params int[] states) => new()
    {
      Name = symbol, Symbol = symbol, AtomicNumber = z,
      Properties = new AtomicProperties
      {
        AtomicMass_u = mass, Electronegativity_Pauling = en, Group = group, OxidationStates = new List<int>(states)
      }
    };

    private static GasDefinition Gas(string formula, float dHf, float ait = 0f, float lel = 0f, float potency = 0f,
      float uel = 75f, float velocity = 0f) => new()
    {
      Name = formula, ChemicalFormula = formula,
      Properties = new GasProperties
      {
        EnthalpyOfFormation_Jmol = dHf, AutoIgnitionTemperature = ait, LowerExplosiveLimit = lel, UpperExplosiveLimit = lel > 0 ? uel : 0f, LaminarBurningVelocity_ms = velocity,
        OxidizingPotency = potency, MolarHeatCapacityCp = 30f, CollisionDiameterAngstroms = 3.5f
      }
    };

    [SetUp]
    public void SetUp()
    {
      var atomList = new List<AtomDefinition>
      {
        Atom("H", 1, 1.008f, 2.20f, 1, 1, -1),
        Atom("C", 6, 12.011f, 2.55f, 14, 4, 2, -4),
        Atom("N", 7, 14.007f, 3.04f, 15, 5, 3, -3),
        Atom("O", 8, 15.999f, 3.44f, 16, -2),
        Atom("F", 9, 18.998f, 3.98f, 17, -1),
        Atom("S", 16, 32.06f, 2.58f, 16, 6, 4, -2),
        Atom("Cl", 17, 35.45f, 3.16f, 17, 7, 1, -1),
      };
      var gases = new List<GasDefinition>
      {
        Gas("N2", 0), Gas("O2", 0), Gas("O3", 142670), Gas("N2O", 82050, potency: 0.6f), Gas("F2", 0), Gas("Cl2", 0),
        Gas("H2", 0, 773f, 4f, velocity: 2.11f), Gas("CH4", -74870, 810f, 5f, uel: 15f, velocity: 0.37f),
        Gas("CO", -110530, 882f, 12.5f), Gas("H3N", -45900, 924f, 15f, uel: 28f, velocity: 0.07f),
        Gas("CO2", -393510), Gas("H2O", -241826), Gas("HF", -273300), Gas("HCl", -92310), Gas("CF4", -933200), Gas("CCl4", -95980),
        Gas("H2S", -20600, 505f, 4f, uel: 44f, velocity: 0.4f), Gas("O2S", -296840),
      };
      atoms = new AtomicRegistry();
      atoms.Initialize(atomList);
      var stoichiometry = new GasStoichiometry();
      stoichiometry.Initialize(gases.Count, atoms.TotalAtomCount);
      registry = new GasRegistry();
      registry.Initialize(gases, atoms, stoichiometry);
      id.Clear();
      foreach (var g in registry.AllGases) id[g.ChemicalFormula] = g.Id;
    }

    [TearDown]
    public void TearDown() => registry.Dispose();

    private int Id(string formula) => id[Formulas.Normalize(formula, atoms)];

    private (float electrons, float heat, Dictionary<string, float> products) Recipe(string fuel, string oxidizer)
    {
      ref var d = ref registry.GasData;
      int slot = d.OxidizerSlot[Id(oxidizer)];
      int r = Id(fuel) * d.OxidizerSlotCount + slot;
      var products = new Dictionary<string, float>();
      for (int i = d.BurnRecipeProductOffsets[r]; i < d.BurnRecipeProductOffsets[r + 1]; i++)
        products[registry.AllGases[d.BurnRecipeProductGas[i]].ChemicalFormula] = d.BurnRecipeProductMoles[i];
      return (d.BurnRecipeElectrons[r], d.BurnRecipeHeat_Jmol[r], products);
    }

    private float Product(Dictionary<string, float> products, string formula) =>
      products.TryGetValue(Formulas.Normalize(formula, atoms), out float m) ? m : 0f;

    [Test]
    public void Methane_InOxygen_MakesCO2AndWater_AtItsLowerHeatingValue()
    {
      var (e, heat, p) = Recipe("CH4", "O2");
      Assert.That(e, Is.EqualTo(8f).Within(1e-4), "CH4 + 2 O2: 8 electrons, two O2 of four each");
      Assert.That(Product(p, "CO2"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(Product(p, "H2O"), Is.EqualTo(2f).Within(1e-5));
      Assert.That(heat, Is.EqualTo(802292f).Within(10f));
      Assert.That(registry.GasData.EnthalpyOfCombustion_Jmol[Id("CH4")], Is.EqualTo(802292f).Within(10f),
        "the fuel value other systems read follows the same chemistry");
    }

    [Test]
    public void HydrogenSulfide_InOxygen_MakesOneSulfurDioxide_FromOneAndAHalfOxygen()
    {
      var (e, heat, p) = Recipe("H2S", "O2");
      Assert.That(e, Is.EqualTo(6f).Within(1e-4), "2 H2S + 3 O2 -> 2 SO2 + 2 H2O");
      Assert.That(Product(p, "O2S"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(Product(p, "H2O"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(heat, Is.EqualTo(-20600f + 296840f + 241826f).Within(10f));
    }

    [Test]
    public void Methane_InHalogens_MakesFluoridesOrChlorides()
    {
      var (eF, heatF, pF) = Recipe("CH4", "F2");
      Assert.That(eF, Is.EqualTo(8f).Within(1e-4));
      Assert.That(Product(pF, "CF4"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(Product(pF, "HF"), Is.EqualTo(4f).Within(1e-5));
      Assert.That(heatF, Is.EqualTo(-74870f + 933200f + 4 * 273300f).Within(10f));

      var (eCl, heatCl, pCl) = Recipe("CH4", "Cl2");
      Assert.That(eCl, Is.EqualTo(8f).Within(1e-4));
      Assert.That(Product(pCl, "CCl4"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(Product(pCl, "HCl"), Is.EqualTo(4f).Within(1e-5));
      Assert.That(heatCl, Is.EqualTo(-74870f + 95980f + 4 * 92310f).Within(10f));
    }

    [Test]
    public void Nitrogen_InFuel_LeavesAsN2_NotItsOxide()
    {
      var (e, heat, p) = Recipe("NH3", "O2");
      Assert.That(e, Is.EqualTo(3f).Within(1e-4), "4 NH3 + 3 O2 -> 2 N2 + 6 H2O");
      Assert.That(Product(p, "N2"), Is.EqualTo(0.5f).Within(1e-5));
      Assert.That(Product(p, "N2O"), Is.EqualTo(0f));
      Assert.That(heat, Is.EqualTo(-45900f + 1.5f * 241826f).Within(10f));
    }

    [Test]
    public void CarbonMonoxide_BurnsInOxygenAndFluorine_ButNotChlorine()
    {
      var (eO, heatO, pO) = Recipe("CO", "O2");
      Assert.That(eO, Is.EqualTo(2f).Within(1e-4), "its own O counts: half an O2");
      Assert.That(Product(pO, "CO2"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(heatO, Is.EqualTo(282980f).Within(10f));

      var (eF, _, pF) = Recipe("CO", "F2");
      Assert.That(eF, Is.EqualTo(4f).Within(1e-4), "CO + 2 F2 -> CF4 + 1/2 O2");
      Assert.That(Product(pF, "CF4"), Is.EqualTo(1f).Within(1e-5));
      Assert.That(Product(pF, "O2"), Is.EqualTo(0.5f).Within(1e-5));

      Assert.That(Recipe("CO", "Cl2").electrons, Is.EqualTo(0f), "CO + 2 Cl2 -> CCl4 + 1/2 O2 absorbs heat");
    }

    [Test]
    public void Oxidizers_AcceptElectronsByTheirAtoms_AndUnstableOnesAddHeat()
    {
      ref var d = ref registry.GasData;
      Assert.That(d.OxidizerElectronsPerMole[Id("O2")], Is.EqualTo(4f));
      Assert.That(d.OxidizerElectronsPerMole[Id("O3")], Is.EqualTo(6f));
      Assert.That(d.OxidizerElectronsPerMole[Id("F2")], Is.EqualTo(2f), "potency 2.0 is reactivity, not capacity");
      Assert.That(d.OxidizerElectronsPerMole[Id("Cl2")], Is.EqualTo(2f));
      Assert.That(d.OxidizerElectronsPerMole[Id("N2O")], Is.EqualTo(2f));
      Assert.That(d.OxidizerLeftoverGas[Id("N2O")], Is.EqualTo(Id("N2")));
      Assert.That(d.OxidizerLeftoverMoles[Id("N2O")], Is.EqualTo(1f).Within(1e-5));
      Assert.That(d.OxidizerHeat_Jmol[Id("O3")], Is.EqualTo(142670f).Within(1f));
      Assert.That(d.OxidizerSlot[Id("O2")], Is.EqualTo(d.OxidizerSlot[Id("O3")]));
      Assert.That(d.OxidizerSlot[Id("N2")], Is.EqualTo(-1));
      Assert.That(d.OxidizerSlot[Id("CO2")], Is.EqualTo(-1), "bound oxygen is no oxidizer");
    }

    [Test]
    public void Burn_WithoutOxygen_InFluorineAndNitrousOxide_ConservesAtoms()
    {
      // CH4 in a mix of F2 and N2O, no O2 at all.
      var start = new Dictionary<string, long> { ["CH4"] = 100_000_000, ["F2"] = 150_000_000, ["N2O"] = 150_000_000, ["N2"] = 600_000_000 };
      var end = RunBurn(start, steps: 200, out float tempRise);

      Assert.That(end["CH4"], Is.LessThan(start["CH4"] * 0.5), "the fire burns with no oxygen present");
      Assert.That(end["HF"], Is.GreaterThan(0), "fluorine's share makes fluorides");
      Assert.That(end["CO2"], Is.GreaterThan(0), "nitrous oxide's share makes oxides");
      Assert.That(tempRise, Is.GreaterThan(100f));

      foreach (string element in new[] { "C", "H", "F", "N", "O" })
        Assert.That(AtomTotal(end, element), Is.EqualTo(AtomTotal(start, element)).Within(AtomTotal(start, element) * 1e-5 + 50),
          $"{element} atoms are conserved");
    }

    /// <summary>A mixture at 101 kPa: fuel at the given percentage, the rest split by the oxygen share.</summary>
    private static Dictionary<string, long> Mix(string fuel, double percent, double oxygenShare = 0.2095)
    {
      const double total = 2e9;
      double f = total * percent / 100, rest = total - f;
      return new Dictionary<string, long> { [fuel] = (long)f, ["O2"] = (long)(rest * oxygenShare), ["N2"] = (long)(rest * (1 - oxygenShare)) };
    }

    /// <summary>Seconds until 90% of the fuel that can burn has burned.</summary>
    private float BurnSeconds(Dictionary<string, long> mix, string fuel, double burnable, float cells = 49f)
    {
      for (int steps = 1; steps <= 4000; steps++)
        if (mix[fuel] - RunBurn(mix, steps, out _, cells)[fuel] >= 0.9 * burnable) return steps * 4f / 60f;
      return float.PositiveInfinity;
    }

    private float Velocity(string fuel, float percent, float oxygenShare = 0.2095f)
    {
      ref var d = ref registry.GasData;
      int f = Id(fuel);
      float x = percent / 100f, electrons = (1f - x) * oxygenShare * 4f;
      var (perFuel, heat, _) = Recipe(fuel, "O2");
      float flameK = FlameSpeed.FlameTemperatureK(x * registry.AllGases[f].Properties.MolarHeatCapacityCp + (1f - x) * 29.2f, heat * System.MathF.Min(x, electrons / perFuel));
      return FlameSpeed.BurningVelocity(d.BurningVelocity_ms[f], d.FlameReferenceTemperature_K[f], d.FlameActivation_K[f],
        d.RichLimitEquivalence[f], d.RichLimitLogFactor[f], flameK, x * perFuel / electrons);
    }

    [TestCase("CH4", 9.48f, 5f, 15f, 0.37f)]
    [TestCase("H2", 29.53f, 4f, 75f, 2.11f)]
    [TestCase("NH3", 21.84f, 15f, 28f, 0.07f)]
    public void FlameSpeed_MatchesMeasurement_AtStoichiometry_AndCrawlsAtBothLimits(string fuel, float stoich, float lel, float uel, float measured)
    {
      Assert.That(Velocity(fuel, stoich), Is.EqualTo(measured).Within(measured * 0.02f));
      Assert.That(Velocity(fuel, lel), Is.EqualTo(FlameSpeed.LimitVelocity_ms).Within(0.002f));
      Assert.That(Velocity(fuel, uel), Is.EqualTo(FlameSpeed.LimitVelocity_ms).Within(0.002f));
      float stoichInOxygen = 400f / (4f + Recipe(fuel, "O2").electrons);
      Assert.That(Velocity(fuel, stoichInOxygen, 1f), Is.GreaterThan(measured * 1.5f), "pure oxygen burns faster than air");
      Assert.That(Velocity(fuel, stoich, 0.18f), Is.LessThan(measured), "extra inert gas slows it");
    }

    [Test]
    public void BurnTime_FollowsFuel_Strength_AndRoomSize()
    {
      double Burnable(string fuel, double percent) => Mix(fuel, percent)[fuel];
      float methane = BurnSeconds(Mix("CH4", 9.4), "CH4", Burnable("CH4", 9.4));
      Assert.That(methane, Is.InRange(1.5f, 3.5f), "7 m at roughly 3 m/s");
      Assert.That(BurnSeconds(Mix("H2", 29), "H2", Burnable("H2", 29)), Is.LessThan(methane / 3f));
      Assert.That(BurnSeconds(Mix("CH4", 6), "CH4", Burnable("CH4", 6)), Is.GreaterThan(methane * 2f), "lean mixtures burn slowly");
      Assert.That(BurnSeconds(Mix("CH4", 9.4), "CH4", Burnable("CH4", 9.4), cells: 196f), Is.EqualTo(methane * 2f).Within(0.3f),
        "twice as far across takes twice as long");
    }

    [Test]
    public void RichMixture_BurnsOnlyWhatItsOxygenReaches_AndConservesAtoms()
    {
      var start = Mix("CH4", 14);
      var end = RunBurn(start, steps: 3000, out _);
      Assert.That(start["CH4"] - end["CH4"], Is.EqualTo(start["O2"] / 2.0).Within(start["O2"] * 0.005));
      foreach (string element in new[] { "C", "H", "O", "N" })
        Assert.That(AtomTotal(end, element), Is.EqualTo(AtomTotal(start, element)).Within(AtomTotal(start, element) * 1e-5 + 5000));
    }

    private Dictionary<string, long> RunBurn(Dictionary<string, long> start, int steps, out float tempRise, float cells = 49f)
    {
      int n = registry.GasCount;
      ref var d = ref registry.GasData;
      var u = new NativeArray<long>(n, Allocator.Temp);
      foreach (var kv in start) u[Id(kv.Key)] = kv.Value;
      long total = 0;
      for (int g = 0; g < n; g++) total += u[g];
      var totals = new NativeArray<long>(1, Allocator.Temp); totals[0] = total;
      var temp = new NativeArray<float>(1, Allocator.Temp); temp[0] = 1200f;
      var burning = new NativeArray<bool>(1, Allocator.Temp); burning[0] = true;
      var intensity = new NativeArray<float>(1, Allocator.Temp);
      var front = new NativeArray<float>(1, Allocator.Temp);
      var volume = new NativeArray<float>(1, Allocator.Temp); volume[0] = cells * 2.5f;
      var active = new NativeArray<int>(1, Allocator.Temp);
      var cp = new NativeArray<float>(1, Allocator.Temp); cp[0] = 30f;
      var pressure = new NativeArray<float>(1, Allocator.Temp); pressure[0] = 101f;
      var job = new ProcessRegionCombustion
      {
        ActiveRegionIndices = active, uMoles = u, TotalUMoles = totals, EffectiveTotalUMoles = totals,
        TemperatureK = temp, IsBurning = burning, BurnIntensity = intensity, FlameFrontSpeed = front, RegionVolumes = volume,
        BurningVelocity_ms = d.BurningVelocity_ms, FlameReferenceTemperature_K = d.FlameReferenceTemperature_K, FlameActivation_K = d.FlameActivation_K,
        RichLimitEquivalence = d.RichLimitEquivalence, RichLimitLogFactor = d.RichLimitLogFactor,
        AutoIgnitionTemperature = d.AutoIgnitionTemperature, OxidizingPotency = d.OxidizingPotency, LowerExplosiveLimit = d.LowerExplosiveLimit,
        OxidizerSlotCount = d.OxidizerSlotCount, OxidizerSlot = d.OxidizerSlot, OxidizerElectronsPerMole = d.OxidizerElectronsPerMole,
        OxidizerLeftoverGas = d.OxidizerLeftoverGas, OxidizerLeftoverMoles = d.OxidizerLeftoverMoles, OxidizerHeat_Jmol = d.OxidizerHeat_Jmol,
        BurnRecipeElectrons = d.BurnRecipeElectrons, BurnRecipeHeat_Jmol = d.BurnRecipeHeat_Jmol,
        BurnRecipeProductOffsets = d.BurnRecipeProductOffsets, BurnRecipeProductGas = d.BurnRecipeProductGas, BurnRecipeProductMoles = d.BurnRecipeProductMoles,
        MixtureMolarCp = cp, PressureKpa = pressure,
        GasCount = n, RegionStride = 1, TimeStep = 4f / 60f, SentinelIndex = -1, MinCombustionPressureKpa = 5f,
      };
      for (int s = 0; s < steps; s++) job.Execute(0);
      tempRise = temp[0] - 1200f;
      var result = new Dictionary<string, long>();
      foreach (var g in registry.AllGases) result[g.ChemicalFormula] = u[g.Id];
      foreach (var f in new[] { "CH4", "NH3", "HF", "CO2" }) result[f] = u[Id(f)];
      return result;
    }

    private double AtomTotal(Dictionary<string, long> amounts, string element)
    {
      double sum = 0;
      foreach (var kv in amounts)
      {
        var parsed = Formulas.ParseFormula(kv.Key, atoms);
        if (parsed.TryGetValue(element, out var pair)) sum += (double)kv.Value * pair.Count;
      }
      return sum;
    }
  }
}
