using System;
using System.Collections.Generic;
using SolarWeb.Pneuma.Atoms;
using SolarWeb.Pneuma.Data;
using SolarWeb.Pneuma.Grid;
using Unity.Collections;
using Unity.Mathematics;
using static SolarWeb.Pneuma.Atoms.Formulas;

namespace SolarWeb.Pneuma.Gas
{
  public class GasRegistry : IDisposable
  {
    public GasDefinition[] AllGases = null!;
    private string[] idFormulaLookup = null!;
    private readonly Dictionary<string, GasDefinition> allGases = new();
    private readonly Dictionary<string, string> gasAliases = new();
    private AtomicRegistry atomicRegistry = null!;
    public GasDataBuffer GasData;
    public int GasCount;

    public void Initialize(List<GasDefinition> gases, AtomicRegistry atomicRegistry, GasStoichiometry stoichiometry)
    {
      GasCount = gases.Count;
      int totalAtomEntries = 0;
      this.atomicRegistry = atomicRegistry;

      List<int[]> compositions = new();
      AllGases = gases.ToArray();
      idFormulaLookup = new string[GasCount];

      for (var i = 0; i < gases.Count; i++)
      {
        var gas = gases[i];
        gas.Id = i;
        var parsedAtoms = ParseFormula(gas.ChemicalFormula, atomicRegistry);
        var normalizedFormula = Normalize(gas.ChemicalFormula, atomicRegistry, parsedAtoms);
        gas.ChemicalFormula = normalizedFormula;
        int totalAtomsInGas = 0;
        foreach (var kvp in parsedAtoms) totalAtomsInGas += kvp.Value.Count;
        allGases[normalizedFormula] = gas;
        idFormulaLookup[gas.Id] = normalizedFormula;
        int[] indices = new int[totalAtomsInGas];
        int startIndex = 0;
        foreach (var kvp in parsedAtoms)
        {
          for (int j = 0; j < kvp.Value.Count; j++) indices[startIndex++] = kvp.Value.Definition.AtomicNumber - 1;
        }

        compositions.Add(indices);
        totalAtomEntries += indices.Length;
      }

      // Find max atomic number to size ElementOxideGasId
      int maxAtomicNumber = 0;
      foreach (var gas in AllGases)
      {
        var parsed = Formulas.ParseFormula(gas.ChemicalFormula, atomicRegistry);
        foreach (var atom in parsed.Values) maxAtomicNumber = Math.Max(maxAtomicNumber, atom.Definition.AtomicNumber);
      }

      GasData = new GasDataBuffer
      {
        MolarMass = new NativeArray<float>(GasCount, Allocator.Persistent),
        CollisionDiameter = new NativeArray<float>(GasCount, Allocator.Persistent),
        MeanElectronegativity = new NativeArray<float>(GasCount, Allocator.Persistent),
        ChemicalAffinity = new NativeArray<float>(GasCount, Allocator.Persistent),
        PlasmaSolubility = new NativeArray<float>(GasCount, Allocator.Persistent),
        StructuralWarpingPotential = new NativeArray<float>(GasCount, Allocator.Persistent),
        Radioactivity = new NativeArray<float>(GasCount, Allocator.Persistent),
        AtomicCompositionIndices = new NativeArray<int>(totalAtomEntries, Allocator.Persistent),
        CompositionOffsets = new NativeArray<int>(GasCount + 1, Allocator.Persistent),
        ElementOxideGasId = new NativeArray<int>(maxAtomicNumber, Allocator.Persistent),
        ElementOxideStoichiometry = new NativeArray<float>(maxAtomicNumber, Allocator.Persistent),
        S_Constants = new NativeArray<float>(GasCount, Allocator.Persistent),
        OxidizingPotency = new NativeArray<float>(GasCount, Allocator.Persistent),
        EnthalpyOfCombustion_Jmol = new NativeArray<float>(GasCount, Allocator.Persistent),
        CombustionColor = new NativeArray<float3>(GasCount, Allocator.Persistent),
        OverlayColor = new NativeArray<float3>(GasCount, Allocator.Persistent),
        InGameColor = new NativeArray<float4>(GasCount, Allocator.Persistent),
        MolarHeatCapacityCp = new NativeArray<float>(GasCount, Allocator.Persistent),
        MolarHeatCapacityCv = new NativeArray<float>(GasCount, Allocator.Persistent),
        CondensedMolarHeatCapacity = new NativeArray<float>(GasCount, Allocator.Persistent),
        LiquidMolarVolume = new NativeArray<float>(GasCount, Allocator.Persistent),
        SolidMolarVolume = new NativeArray<float>(GasCount, Allocator.Persistent),
        EnthalpyOfFusion = new NativeArray<float>(GasCount, Allocator.Persistent),
        Solubility = new NativeArray<float>(GasCount, Allocator.Persistent),
        HenrySolubility = new NativeArray<float>(GasCount, Allocator.Persistent),
        ReferenceViscosity_uPas = new NativeArray<float>(GasCount, Allocator.Persistent),
        SutherlandConstant_K = new NativeArray<float>(GasCount, Allocator.Persistent),
        ThermalConductivity_WmK = new NativeArray<float>(GasCount, Allocator.Persistent),

        LowerExplosiveLimit = new NativeArray<float>(GasCount, Allocator.Persistent),
        UpperExplosiveLimit = new NativeArray<float>(GasCount, Allocator.Persistent),
        AutoIgnitionTemperature = new NativeArray<float>(GasCount, Allocator.Persistent),
        MeltingPoint_K = new NativeArray<float>(GasCount, Allocator.Persistent),

        AntoineA = new NativeArray<float>(GasCount, Allocator.Persistent),
        AntoineB = new NativeArray<float>(GasCount, Allocator.Persistent),
        AntoineC = new NativeArray<float>(GasCount, Allocator.Persistent),
        VaporLatentReferenceK = new NativeArray<float>(GasCount, Allocator.Persistent),
        CriticalTemperatureK = new NativeArray<float>(GasCount, Allocator.Persistent),

        MolarMassScaled = new NativeArray<float>(GasCount, Allocator.Persistent),

        Corrosiveness = new NativeArray<float>(GasCount, Allocator.Persistent),
        BioInterference = new NativeArray<float>(GasCount, Allocator.Persistent),
        IonizingPotential = new NativeArray<float>(GasCount, Allocator.Persistent),
      };

      // Initialize oxide mapping to -1
      for (int i = 0; i < maxAtomicNumber; i++) GasData.ElementOxideGasId[i] = -1;

      int currentOffset = 0;
      for (int i = 0; i < gases.Count; i++)
      {
        var gas = gases[i];
        var indices = compositions[i];
        GasPhysicsAnalyzer.DeriveProperties(atomicRegistry, gas, stoichiometry);

        GasData.MolarMass[i] = gas.Properties.MolarMass;
        GasData.CollisionDiameter[i] = gas.Properties.CollisionDiameterAngstroms;
        GasData.MeanElectronegativity[i] = gas.Properties.MeanElectronegativity;
        GasData.ChemicalAffinity[i] = gas.Properties.ChemicalAffinity;
        GasData.PlasmaSolubility[i] = gas.Properties.PlasmaSolubility;
        GasData.StructuralWarpingPotential[i] = gas.Properties.StructuralWarpingPotential;
        GasData.Radioactivity[i] = gas.Properties.Radioactivity;
        GasData.S_Constants[i] = gas.Properties.DiffusionConstant;
        GasData.OxidizingPotency[i] = gas.Properties.OxidizingPotency;
        GasData.EnthalpyOfCombustion_Jmol[i] = gas.Properties.EnthalpyOfCombustion_Jmol;
        GasData.CombustionColor[i] = gas.CombustionColor;
        GasData.OverlayColor[i] = gas.OverlayColor;
        GasData.InGameColor[i] = gas.InGameColor;
        GasData.MolarHeatCapacityCp[i] = gas.Properties.MolarHeatCapacityCp;
        GasData.MolarHeatCapacityCv[i] = gas.Properties.MolarHeatCapacityCv;
        GasData.CondensedMolarHeatCapacity[i] = SolarWeb.Pneuma.MathA.ThermalMath.CondensedMolarHeatCapacity(gas.Properties.AtomCount);
        GasData.LiquidMolarVolume[i] = SolarWeb.Pneuma.MathA.LiquidMath.LiquidMolarVolume(
            gas.Properties.LiquidMolarVolume_m3, gas.Properties.MolarMass);
        GasData.SolidMolarVolume[i] = SolarWeb.Pneuma.MathA.LiquidMath.SolidMolarVolume(
            gas.Properties.SolidMolarVolume_m3, GasData.LiquidMolarVolume[i]);
        GasData.Solubility[i] = System.Math.Max(0f, gas.Properties.SolubilityMolPerKgSolvent);
        GasData.HenrySolubility[i] = System.Math.Max(0f, gas.Properties.HenrySolubilityMolPerKgAtm) / 101.325f;
        GasData.EnthalpyOfFusion[i] = System.Math.Max(0f, gas.Properties.EnthalpyOfFusion_Jmol);
        GasData.ReferenceViscosity_uPas[i] = gas.Properties.ReferenceViscosity_uPas;
        GasData.SutherlandConstant_K[i] = gas.Properties.SutherlandConstant_K;
        GasData.ThermalConductivity_WmK[i] = gas.Properties.GasThermalConductivity_WmK;

        GasData.LowerExplosiveLimit[i] = gas.Properties.LowerExplosiveLimit;
        GasData.UpperExplosiveLimit[i] = gas.Properties.UpperExplosiveLimit;
        GasData.AutoIgnitionTemperature[i] = gas.Properties.AutoIgnitionTemperature;
        GasData.MeltingPoint_K[i] = gas.Properties.MeltingPoint_K;

        GasData.AntoineA[i] = gas.Properties.AntoineA;
        GasData.AntoineB[i] = gas.Properties.AntoineB;
        GasData.AntoineC[i] = gas.Properties.AntoineC;
        GasData.VaporLatentReferenceK[i] = gas.Properties.VaporLatentReferenceK > 0f ? gas.Properties.VaporLatentReferenceK : 298.15f;
        GasData.CriticalTemperatureK[i] = System.Math.Max(0f, gas.Properties.CriticalTemperature_K);

        GasData.MolarMassScaled[i] = gas.Properties.MolarMass * 1e-6f;

        GasData.Corrosiveness[i] = gas.Properties.Corrosiveness;
        GasData.BioInterference[i] = gas.Properties.BioInterference;
        GasData.IonizingPotential[i] = gas.Properties.IonizingPotential;

        if (GasData.LowerExplosiveLimit[i] > 0)
        {
          GasData.FuelGasMask |= (1UL << i);
        }

        GasData.CompositionOffsets[i] = currentOffset;
        for (int j = 0; j < indices.Length; j++)
        {
          int atomicIdx = indices[j];
          GasData.AtomicCompositionIndices[currentOffset + j] = atomicIdx;
        }
        currentOffset += indices.Length;
      }
      GasData.CompositionOffsets[GasCount] = currentOffset;

      // Rows that may hold a condensed phase, and therefore have to be snapshotted and transported.
      //
      // This list drives CopyPhaseSnapshots and ApplyConservativeRegionFlux — both of which are
      // transport, not phase change. The phase-transition jobs do NOT use it: they iterate every gas
      // and guard internally on AntoineA, so narrowing this list does not save them any work.
      //
      // Antoine data alone is the wrong test. A species only gets a liquid or solid row populated by
      // a phase transition if it has Antoine coefficients, but a row can also be filled by direct
      // injection — which is exactly how a nutrient tank dispenses KCl. Potassium chloride melts at
      // 1043 K, so it is solid at station temperature, and the production def (like 26 of the 29
      // shipped gases) carries melting and boiling points but no Antoine coefficients. Keyed on
      // AntoineA it was classified non-condensable, so its solid row was never snapshotted and
      // AccumulateRegionDiffusionFlux — which reads PreviousSolidUMoles to decide what to entrain —
      // always saw zero. The entrainment code added to fix precisely that case could never fire.
      //
      // A defined melting point means the species has a solid phase that something could put into
      // the grid, so it needs transporting. In practice that is every shipped gas; the list is kept
      // rather than replaced with a plain GasCount loop so a species defined with no phase points at
      // all still costs nothing.
      var tempCondensable = new List<int>();
      for (int i = 0; i < GasCount; i++)
      {
        bool canTransition = GasData.AntoineA[i] != 0f;
        bool hasCondensedPhase = GasData.MeltingPoint_K[i] > 0f;
        bool dissolves = GasData.Solubility[i] > 0f || GasData.HenrySolubility[i] > 0f;
        // A declared liquid density means the species is meant to exist as a liquid (a sea, a
        // flood), whether or not anything here can condense it.
        bool declaresLiquid = AllGases[i].Properties.LiquidMolarVolume_m3 > 0f;
        if (canTransition || hasCondensedPhase || dissolves || declaresLiquid) tempCondensable.Add(i);
      }
      GasData.CondensableGasCount = tempCondensable.Count;
      GasData.CondensableGasIndices = new NativeArray<int>(
        tempCondensable.Count == 0 ? 1 : tempCondensable.Count, Allocator.Persistent);
      for (int i = 0; i < tempCondensable.Count; i++)
        GasData.CondensableGasIndices[i] = tempCondensable[i];

      var tempAntoine = new List<int>();
      bool hasSolutes = false;
      bool hasHenryGases = false;
      float minAit = float.MaxValue;
      for (int i = 0; i < GasCount; i++)
      {
        if (GasData.AntoineA[i] != 0f) tempAntoine.Add(i);
        if (GasData.Solubility[i] > 0f) hasSolutes = true;
        if (GasData.HenrySolubility[i] > 0f) hasHenryGases = true;
        float ait = GasData.AutoIgnitionTemperature[i];
        if (ait > 0f && GasData.OxidizingPotency[i] <= 0.5f && ait < minAit) minAit = ait;
      }
      GasData.AntoineGasCount = tempAntoine.Count;
      GasData.AntoineGasIndices = new NativeArray<int>(
        tempAntoine.Count == 0 ? 1 : tempAntoine.Count, Allocator.Persistent);
      for (int i = 0; i < tempAntoine.Count; i++)
        GasData.AntoineGasIndices[i] = tempAntoine[i];
      GasData.HasSolutes = hasSolutes;
      GasData.HasHenryGases = hasHenryGases;
      GasData.MinAutoIgnitionTemperature = minAit;

      // Final pass to resolve oxides correctly using the gas dictionary
      foreach (var gas in AllGases)
      {
        var parsed = Formulas.ParseFormula(gas.ChemicalFormula, atomicRegistry);
        foreach (var pair in parsed.Values)
        {
          var atom = pair.Definition;
          int atomicIdx = atom.AtomicNumber - 1;
          if (atomicIdx < maxAtomicNumber && GasData.ElementOxideGasId[atomicIdx] == -1)
          {
            string standard = atom.Properties.StandardOxideFormula;
            string fallback = atom.Properties.FallbackOxideFormula;

            if (string.IsNullOrEmpty(standard)) continue; // Not an oxidizable element

            GasDefinition? resolvedGas = null;

            // 1. Try Standard
            if (allGases.TryGetValue(standard, out var oxideGas))
            {
              resolvedGas = oxideGas;
            }
            // 2. Try Fallback
            else if (!string.IsNullOrEmpty(fallback) && allGases.TryGetValue(fallback, out oxideGas))
            {
              resolvedGas = oxideGas;
            }
            // 3. Global Backup
            else if (allGases.TryGetValue("CO2", out oxideGas))
            {
              resolvedGas = oxideGas;
            }

            if (resolvedGas != null)
            {
              GasData.ElementOxideGasId[atomicIdx] = resolvedGas.Id;
              var oxideParsed = Formulas.ParseFormula(resolvedGas.ChemicalFormula, atomicRegistry);
              if (oxideParsed.TryGetValue(atom.Symbol, out var oxidePair))
              {
                GasData.ElementOxideStoichiometry[atomicIdx] = oxidePair.Count;
              }
              else
              {
                // Element is not in the byproduct (e.g., Silicon -> CO2)
                // Use 1:1 molar fallback
                GasData.ElementOxideStoichiometry[atomicIdx] = 1f;
              }
            }
          }
        }
      }

      CombustionChemistry.Build(this, atomicRegistry);
    }

    public GasDefinition GetGasFromFormula(string formula)
    {
      var normalizedFormula = formula;

      if (!allGases.TryGetValue(normalizedFormula, out var gas))
      {
        if (!gasAliases.TryGetValue(formula, out var normalized))
        {
          normalized = Normalize(formula, atomicRegistry);
          gasAliases[formula] = normalized;
        }

        if (!allGases.TryGetValue(normalized, out gas))
        {
          throw new Exception($"Gas with formula {formula} not found (normalized: {normalized})");
        }
      }

      return gas;
    }


    public void Dispose()
    {
      GasData.MolarMass.SafeDispose();
      GasData.CollisionDiameter.SafeDispose();
      GasData.MeanElectronegativity.SafeDispose();
      GasData.ChemicalAffinity.SafeDispose();
      GasData.PlasmaSolubility.SafeDispose();
      GasData.StructuralWarpingPotential.SafeDispose();
      GasData.Radioactivity.SafeDispose();
      GasData.AtomicCompositionIndices.SafeDispose();
      GasData.CompositionOffsets.SafeDispose();
      GasData.S_Constants.SafeDispose();
      GasData.OxidizingPotency.SafeDispose();
      GasData.EnthalpyOfCombustion_Jmol.SafeDispose();
      GasData.CombustionColor.SafeDispose();
      GasData.OverlayColor.SafeDispose();
      GasData.InGameColor.SafeDispose();
      GasData.ElementOxideGasId.SafeDispose();
      GasData.ElementOxideStoichiometry.SafeDispose();
      CombustionChemistry.Dispose(ref GasData);
      GasData.MolarHeatCapacityCp.SafeDispose();
      GasData.MolarHeatCapacityCv.SafeDispose();
      GasData.CondensedMolarHeatCapacity.SafeDispose();
      GasData.LiquidMolarVolume.SafeDispose();
      GasData.SolidMolarVolume.SafeDispose();
      GasData.EnthalpyOfFusion.SafeDispose();
      GasData.Solubility.SafeDispose();
      GasData.HenrySolubility.SafeDispose();
      GasData.ReferenceViscosity_uPas.SafeDispose();
      GasData.SutherlandConstant_K.SafeDispose();
      GasData.ThermalConductivity_WmK.SafeDispose();

      GasData.LowerExplosiveLimit.SafeDispose();
      GasData.UpperExplosiveLimit.SafeDispose();
      GasData.AutoIgnitionTemperature.SafeDispose();
      GasData.MeltingPoint_K.SafeDispose();

      GasData.AntoineA.SafeDispose();
      GasData.AntoineB.SafeDispose();
      GasData.AntoineC.SafeDispose();
      GasData.VaporLatentReferenceK.SafeDispose();
      GasData.CriticalTemperatureK.SafeDispose();

      GasData.MolarMassScaled.SafeDispose();
      GasData.CondensableGasIndices.SafeDispose();
      GasData.AntoineGasIndices.SafeDispose();
    }
  }
}
