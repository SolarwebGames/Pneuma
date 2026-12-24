using System;
using System.Collections.Generic;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.MathA;
using Unity.Collections;

namespace SolarWeb.Pneuma.Gas
{
  /// <summary>
  /// Derives how every fuel burns in every oxidizer from atoms and formation enthalpies, so no gas or
  /// oxidizer is special-cased.
  ///
  /// An oxidizer (OxidizingPotency &gt; 0) acts through one oxidizing element X: its most electronegative
  /// atom that takes a negative oxidation state (O in O2, O3 and N2O; F in F2; Cl in Cl2). Each X atom
  /// accepts |lowest oxidation state| electrons (O 2, halogens 1). Its other atoms leave as their free
  /// element (N2O gives N2).
  ///
  /// A fuel's recipe with X sends each of its elements to the most exothermic product per atom the
  /// registry offers: a gas made only of that element and X, or the free element (so N goes to N2, not
  /// N2O; C to CO2, not CO; O bound in CO burned in fluorine to O2). The X atoms those products hold, less
  /// the fuel's own, are what the burn draws from the oxidizer. Heat is Hess's law over gas-phase
  /// formation enthalpies. A fuel with an element that has no product with X, or whose recipe is not
  /// exothermic, does not burn in X (H2S in chlorine, CO in chlorine).
  ///
  /// OxidizingPotency stays the oxidizer's reactivity (ignition threshold); it no longer sets capacity.
  /// </summary>
  public static class CombustionChemistry
  {
    /// <summary>Burning velocity [m/s] of a fuel that declares none: about what most hydrocarbons have.</summary>
    public const float DefaultBurningVelocity_ms = 0.4f;

    private const float AirOxygenFraction = 0.2095f;
    private const float AirMolarCp = 29.2f;

    public static void Build(GasRegistry registry, AtomicRegistry atoms)
    {
      var gases = registry.AllGases;
      int n = gases.Length;
      var parsed = new Dictionary<string, Formulas.AtomCountPair>[n];
      for (int g = 0; g < n; g++) parsed[g] = Formulas.ParseFormula(gases[g].ChemicalFormula, atoms);

      // Oxidizing elements: one slot each.
      var slotOfElement = new Dictionary<string, int>();
      var slotValence = new List<int>();
      var oxSlot = new int[n];
      var oxElectrons = new float[n];
      var oxLeftoverGas = new int[n];
      var oxLeftoverMoles = new float[n];
      var oxHeat = new float[n];
      for (int g = 0; g < n; g++)
      {
        oxSlot[g] = -1;
        oxLeftoverGas[g] = -1;
        if (gases[g].Properties.OxidizingPotency <= 0f) continue;
        if (!TryOxidizingElement(parsed[g], out var x, out int valence)) continue;

        int leftoverGas = -1;
        float leftoverMoles = 0f;
        bool ok = true;
        foreach (var pair in parsed[g].Values)
        {
          if (pair.Definition.Symbol == x.Symbol) continue;
          // Leftover atoms leave as their free element; only one kind is supported.
          int free = FreeElementGas(gases, parsed, pair.Definition.Symbol);
          if (free < 0 || leftoverGas >= 0) { ok = false; break; }
          leftoverGas = free;
          leftoverMoles = pair.Count / (float)parsed[free][pair.Definition.Symbol].Count;
        }
        if (!ok || !TryFormation(gases[g], parsed[g], out float hOx)) continue;
        float hLeft = 0f;
        if (leftoverGas >= 0 && !TryFormation(gases[leftoverGas], parsed[leftoverGas], out hLeft)) continue;

        if (!slotOfElement.TryGetValue(x.Symbol, out int slot))
        {
          slot = slotValence.Count;
          slotOfElement[x.Symbol] = slot;
          slotValence.Add(valence);
        }
        oxSlot[g] = slot;
        oxElectrons[g] = parsed[g][x.Symbol].Count * valence;
        oxLeftoverGas[g] = leftoverGas;
        oxLeftoverMoles[g] = leftoverMoles;
        // Heat freed per mole consumed beyond what X at its standard state gives (ozone's extra kick).
        oxHeat[g] = hOx - leftoverMoles * hLeft;
      }

      int k = Math.Max(1, slotValence.Count);
      var recipeElectrons = new float[n * k];
      var recipeHeat = new float[n * k];
      var offsets = new int[n * k + 1];
      var productGas = new List<int>();
      var productMoles = new List<float>();
      var slotSymbols = new string[slotValence.Count];
      foreach (var kv in slotOfElement) slotSymbols[kv.Value] = kv.Key;

      for (int g = 0; g < n; g++)
      {
        var props = gases[g].Properties;
        bool fuel = props.AutoIgnitionTemperature > 0f && props.OxidizingPotency <= 0.5f;
        for (int s = 0; s < k; s++)
        {
          int r = g * k + s;
          offsets[r] = productGas.Count;
          if (!fuel || s >= slotSymbols.Length) continue;
          if (!TryRecipe(gases, parsed, g, slotSymbols[s], out var products, out float xNeeded, out float heat)) continue;
          recipeElectrons[r] = xNeeded * slotValence[s];
          recipeHeat[r] = heat;
          foreach (var (pg, pm) in products) { productGas.Add(pg); productMoles.Add(pm); }
        }
      }
      offsets[n * k] = productGas.Count;

      // The fuel value elsewhere (power plants) follows the same chemistry as fires in O2.
      if (slotOfElement.TryGetValue("O", out int oSlot))
        for (int g = 0; g < n; g++)
          if (recipeElectrons[g * k + oSlot] > 0f) gases[g].Properties.EnthalpyOfCombustion_Jmol = recipeHeat[g * k + oSlot];

      var velocity = new float[n];
      var flameRef = new float[n];
      var flameActivation = new float[n];
      var richEquivalence = new float[n];
      var richLogFactor = new float[n];
      bool hasOxygenSlot = slotOfElement.TryGetValue("O", out int airSlot);
      for (int g = 0; g < n; g++)
      {
        var props = gases[g].Properties;
        velocity[g] = props.LaminarBurningVelocity_ms > 0f ? props.LaminarBurningVelocity_ms : DefaultBurningVelocity_ms;
        flameRef[g] = FlameSpeed.MaxFlameTemperatureK;
        if (!hasOxygenSlot || recipeElectrons[g * k + airSlot] <= 0f) continue;
        FitFlame(props, recipeElectrons[g * k + airSlot], recipeHeat[g * k + airSlot], velocity[g],
          out flameRef[g], out flameActivation[g], out richEquivalence[g], out richLogFactor[g]);
      }

      ref var d = ref registry.GasData;
      d.BurningVelocity_ms = ToNative(velocity);
      d.FlameReferenceTemperature_K = ToNative(flameRef);
      d.FlameActivation_K = ToNative(flameActivation);
      d.RichLimitEquivalence = ToNative(richEquivalence);
      d.RichLimitLogFactor = ToNative(richLogFactor);
      d.OxidizerSlotCount = k;
      d.OxidizerSlot = ToNative(oxSlot);
      d.OxidizerElectronsPerMole = ToNative(oxElectrons);
      d.OxidizerLeftoverGas = ToNative(oxLeftoverGas);
      d.OxidizerLeftoverMoles = ToNative(oxLeftoverMoles);
      d.OxidizerHeat_Jmol = ToNative(oxHeat);
      d.BurnRecipeElectrons = ToNative(recipeElectrons);
      d.BurnRecipeHeat_Jmol = ToNative(recipeHeat);
      d.BurnRecipeProductOffsets = ToNative(offsets);
      d.BurnRecipeProductGas = ToNative(productGas.Count > 0 ? productGas.ToArray() : new int[1]);
      d.BurnRecipeProductMoles = ToNative(productMoles.Count > 0 ? productMoles.ToArray() : new float[1]);
      for (int g = 0; g < n; g++) d.EnthalpyOfCombustion_Jmol[g] = gases[g].Properties.EnthalpyOfCombustion_Jmol;
    }

    /// <summary>
    /// Fits <see cref="FlameSpeed"/> to three points in air: the declared velocity at stoichiometry, and
    /// <see cref="FlameSpeed.LimitVelocity_ms"/> at each of the fuel's flammability limits.
    /// </summary>
    private static void FitFlame(GasProperties props, float electrons, float heat, float velocity,
        out float referenceK, out float activationK, out float richEquivalence, out float richLogFactor)
    {
      activationK = richEquivalence = richLogFactor = 0f;
      float electronsPerAir = 4f * AirOxygenFraction;
      float stoich = electronsPerAir / (electronsPerAir + electrons);
      referenceK = InAir(stoich);
      if (velocity <= FlameSpeed.LimitVelocity_ms) return;

      float lean = props.LowerExplosiveLimit * 0.01f;
      if (lean > 0f && lean < stoich)
        activationK = MathF.Log(velocity / FlameSpeed.LimitVelocity_ms) / (1f / InAir(lean) - 1f / referenceK);

      float rich = props.UpperExplosiveLimit * 0.01f;
      if (rich <= stoich || rich >= 0.999f) return;
      richEquivalence = rich * electrons / ((1f - rich) * electronsPerAir);
      float atLimit = FlameSpeed.BurningVelocity(velocity, referenceK, activationK, 0f, 0f, InAir(rich), richEquivalence);
      richLogFactor = MathF.Min(0f, MathF.Log(FlameSpeed.LimitVelocity_ms / atLimit));

      float InAir(float x) => FlameSpeed.FlameTemperatureK(
        x * props.MolarHeatCapacityCp + (1f - x) * AirMolarCp,
        heat * MathF.Min(x, (1f - x) * electronsPerAir / electrons));
    }

    public static void Dispose(ref GasDataBuffer d)
    {
      if (d.BurningVelocity_ms.IsCreated) d.BurningVelocity_ms.Dispose();
      if (d.FlameReferenceTemperature_K.IsCreated) d.FlameReferenceTemperature_K.Dispose();
      if (d.FlameActivation_K.IsCreated) d.FlameActivation_K.Dispose();
      if (d.RichLimitEquivalence.IsCreated) d.RichLimitEquivalence.Dispose();
      if (d.RichLimitLogFactor.IsCreated) d.RichLimitLogFactor.Dispose();
      if (d.OxidizerSlot.IsCreated) d.OxidizerSlot.Dispose();
      if (d.OxidizerElectronsPerMole.IsCreated) d.OxidizerElectronsPerMole.Dispose();
      if (d.OxidizerLeftoverGas.IsCreated) d.OxidizerLeftoverGas.Dispose();
      if (d.OxidizerLeftoverMoles.IsCreated) d.OxidizerLeftoverMoles.Dispose();
      if (d.OxidizerHeat_Jmol.IsCreated) d.OxidizerHeat_Jmol.Dispose();
      if (d.BurnRecipeElectrons.IsCreated) d.BurnRecipeElectrons.Dispose();
      if (d.BurnRecipeHeat_Jmol.IsCreated) d.BurnRecipeHeat_Jmol.Dispose();
      if (d.BurnRecipeProductOffsets.IsCreated) d.BurnRecipeProductOffsets.Dispose();
      if (d.BurnRecipeProductGas.IsCreated) d.BurnRecipeProductGas.Dispose();
      if (d.BurnRecipeProductMoles.IsCreated) d.BurnRecipeProductMoles.Dispose();
    }

    private static bool TryRecipe(GasDefinition[] gases, Dictionary<string, Formulas.AtomCountPair>[] parsed, int fuel,
        string x, out List<(int gas, float moles)> products, out float xNeeded, out float heat)
    {
      products = new List<(int, float)>();
      xNeeded = 0f;
      heat = 0f;
      if (!TryFormation(gases[fuel], parsed[fuel], out float hFuel)) return false;

      float xInProducts = 0f, ownX = 0f, hProducts = 0f;
      foreach (var pair in parsed[fuel].Values)
      {
        string e = pair.Definition.Symbol;
        if (e == x) { ownX += pair.Count; continue; }

        // The most exothermic home per atom of e: a gas of only e and X, or e's free element.
        int best = -1;
        float bestPerAtom = float.MaxValue;
        for (int p = 0; p < gases.Length; p++)
        {
          var atomsP = parsed[p];
          if (!atomsP.ContainsKey(e)) continue;
          bool binary = atomsP.Count == 2 && atomsP.ContainsKey(x);
          bool free = atomsP.Count == 1;
          if (!binary && !free) continue;
          if (!TryFormation(gases[p], atomsP, out float hP)) continue;
          float perAtom = hP / atomsP[e].Count;
          if (perAtom < bestPerAtom) { bestPerAtom = perAtom; best = p; }
        }
        if (best < 0) return false;

        float moles = pair.Count / (float)parsed[best][e].Count;
        AddProduct(products, best, moles);
        if (parsed[best].TryGetValue(x, out var xp)) xInProducts += moles * xp.Count;
        hProducts += moles * gases[best].Properties.EnthalpyOfFormation_Jmol;
      }

      xNeeded = xInProducts - ownX;
      heat = hFuel - hProducts;
      // Nothing to oxidize, or a reaction that would absorb heat: not a fire.
      return xNeeded > 1e-4f && heat > 0f;
    }

    private static void AddProduct(List<(int gas, float moles)> products, int gas, float moles)
    {
      for (int i = 0; i < products.Count; i++)
        if (products[i].gas == gas) { products[i] = (gas, products[i].moles + moles); return; }
      products.Add((gas, moles));
    }

    private static bool TryOxidizingElement(Dictionary<string, Formulas.AtomCountPair> atoms, out AtomDefinition x, out int valence)
    {
      x = null!;
      valence = 0;
      float bestEn = float.MinValue;
      foreach (var pair in atoms.Values)
      {
        var def = pair.Definition;
        int v = ElectronsAccepted(def);
        if (v <= 0) continue;
        float en = def.Properties.Electronegativity_Pauling;
        if (en > bestEn) { bestEn = en; x = def; valence = v; }
      }
      return valence > 0;
    }

    /// <summary>Electrons an atom takes as an oxidizer: the magnitude of its lowest oxidation state.</summary>
    private static int ElectronsAccepted(AtomDefinition def)
    {
      var states = def.Properties.OxidationStates;
      if (states != null && states.Count > 0)
      {
        int min = 0;
        foreach (int s in states) min = Math.Min(min, s);
        return -min;
      }
      // No oxidation-state data: chalcogens take 2, halogens 1.
      return def.Properties.Group switch { 16 => 2, 17 => 1, _ => 0 };
    }

    private static int FreeElementGas(GasDefinition[] gases, Dictionary<string, Formulas.AtomCountPair>[] parsed, string element)
    {
      int best = -1;
      float bestPerAtom = float.MaxValue;
      for (int p = 0; p < gases.Length; p++)
      {
        if (parsed[p].Count != 1 || !parsed[p].TryGetValue(element, out var pair)) continue;
        float perAtom = gases[p].Properties.EnthalpyOfFormation_Jmol / pair.Count;
        if (perAtom < bestPerAtom) { bestPerAtom = perAtom; best = p; }
      }
      return best;
    }

    /// <summary>A pure element's formation enthalpy is whatever it declares (0 unless, like O3, it says
    /// otherwise); a compound's must be declared.</summary>
    private static bool TryFormation(GasDefinition gas, Dictionary<string, Formulas.AtomCountPair> atoms, out float h)
    {
      h = gas.Properties.EnthalpyOfFormation_Jmol;
      return atoms.Count == 1 || h != 0f;
    }

    private static NativeArray<T> ToNative<T>(T[] values) where T : struct
    {
      var a = new NativeArray<T>(Math.Max(1, values.Length), Allocator.Persistent);
      for (int i = 0; i < values.Length; i++) a[i] = values[i];
      return a;
    }

    private static NativeArray<T> ToNative<T>(List<T> values) where T : struct => ToNative(values.ToArray());
  }
}
