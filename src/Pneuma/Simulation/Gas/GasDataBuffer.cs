using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Gas
{
  public struct GasDataBuffer
  {
    // Physics & Diffusion
    [ReadOnly] public NativeArray<float> MolarMass;
    [ReadOnly] public NativeArray<float> CollisionDiameter;
    [ReadOnly] public NativeArray<float> MeanElectronegativity;
    [ReadOnly] public NativeArray<float> OxidizingPotency;
    [ReadOnly] public NativeArray<float> EnthalpyOfCombustion_Jmol;
    [ReadOnly] public NativeArray<float3> CombustionColor;
    [ReadOnly] public NativeArray<float3> OverlayColor;
    [ReadOnly] public NativeArray<float4> InGameColor;

    // Metabolic & Solubility
    [ReadOnly] public NativeArray<float> ChemicalAffinity;
    [ReadOnly] public NativeArray<float> PlasmaSolubility;
    [ReadOnly] public NativeArray<float> StructuralWarpingPotential;
    [ReadOnly] public NativeArray<float> Radioactivity;

    [ReadOnly] public NativeArray<float> Corrosiveness;
    [ReadOnly] public NativeArray<float> BioInterference;
    [ReadOnly] public NativeArray<float> IonizingPotential;

    public ulong FuelGasMask;

    [ReadOnly] public NativeArray<int> AtomicCompositionIndices;
    [ReadOnly] public NativeArray<int> CompositionOffsets; // Where each gas starts in the indices array
    [ReadOnly] public NativeArray<int> ElementOxideGasId;   // [ElementIndex] -> Product GasId
    [ReadOnly] public NativeArray<float> ElementOxideStoichiometry; // [ElementIndex] -> Number of atoms of this element in one molecule of the oxide

    // Combustion chemistry (built by CombustionChemistry from atoms and formation enthalpies).
    /// <summary>Distinct oxidizing elements (O, F, Cl...): the recipe tables' second dimension.</summary>
    public int OxidizerSlotCount;
    /// <summary>[GasId] -> slot of the element it oxidizes with, or -1 when the gas is no oxidizer.</summary>
    [ReadOnly] public NativeArray<int> OxidizerSlot;
    /// <summary>[GasId] -> electrons one mole accepts (O2 4, O3 6, N2O 2, F2 2, Cl2 2).</summary>
    [ReadOnly] public NativeArray<float> OxidizerElectronsPerMole;
    /// <summary>[GasId] -> gas its non-oxidizing atoms leave as (N2O -> N2), or -1.</summary>
    [ReadOnly] public NativeArray<int> OxidizerLeftoverGas;
    [ReadOnly] public NativeArray<float> OxidizerLeftoverMoles;
    /// <summary>[GasId] -> heat freed per mole consumed beyond its element's standard state (O3, N2O) [J/mol].</summary>
    [ReadOnly] public NativeArray<float> OxidizerHeat_Jmol;
    /// <summary>[fuel * OxidizerSlotCount + slot] -> electrons per mole of fuel; 0 = does not burn there.</summary>
    [ReadOnly] public NativeArray<float> BurnRecipeElectrons;
    /// <summary>[fuel * OxidizerSlotCount + slot] -> heat per mole of fuel, oxidizer at standard state [J/mol].</summary>
    [ReadOnly] public NativeArray<float> BurnRecipeHeat_Jmol;
    /// <summary>[fuel * OxidizerSlotCount + slot] -> start of its products (length recipes + 1).</summary>
    [ReadOnly] public NativeArray<int> BurnRecipeProductOffsets;
    [ReadOnly] public NativeArray<int> BurnRecipeProductGas;
    /// <summary>Moles of each product per mole of fuel.</summary>
    [ReadOnly] public NativeArray<float> BurnRecipeProductMoles;
    [ReadOnly] public NativeArray<float> MolarHeatCapacityCp;
    [ReadOnly] public NativeArray<float> MolarHeatCapacityCv;
    /// <summary>Molar heat capacity of the species as liquid or solid. See ThermalMath.CondensedMolarHeatCapacity.</summary>
    [ReadOnly] public NativeArray<float> CondensedMolarHeatCapacity;
    /// <summary>Liquid molar volume (m^3/mol). See LiquidMath.LiquidMolarVolume.</summary>
    [ReadOnly] public NativeArray<float> LiquidMolarVolume;

    /// <summary>Solid molar volume (m^3/mol). See LiquidMath.SolidMolarVolume.</summary>
    [ReadOnly] public NativeArray<float> SolidMolarVolume;
    /// <summary>Enthalpy of fusion, J/mol; 0 = not modelled. See GasProperties.EnthalpyOfFusion_Jmol.</summary>
    [ReadOnly] public NativeArray<float> EnthalpyOfFusion;
    /// <summary>Solubility, mol per kg of solvent; nonzero marks a solute. See GasProperties.SolubilityMolPerKgSolvent.</summary>
    [ReadOnly] public NativeArray<float> Solubility;
    /// <summary>Henry's law solubility, mol / (kg solvent · kPa); nonzero marks a gas that dissolves in liquid solvent.</summary>
    [ReadOnly] public NativeArray<float> HenrySolubility;
    [ReadOnly] public NativeArray<float> S_Constants;

    // Transport properties (at 273.15 K reference, temperature-corrected at runtime)
    /// <summary>Dynamic viscosity at 273.15 K [μPa·s]. Derived via Chapman-Enskog theory.</summary>
    [ReadOnly] public NativeArray<float> ReferenceViscosity_uPas;

    [ReadOnly] public NativeArray<float> SutherlandConstant_K;

    [ReadOnly] public NativeArray<float> ThermalConductivity_WmK;

    // Ignition properties
    [ReadOnly] public NativeArray<float> LowerExplosiveLimit;
    [ReadOnly] public NativeArray<float> UpperExplosiveLimit;
    [ReadOnly] public NativeArray<float> AutoIgnitionTemperature;

    // Flame speed per fuel, fitted by CombustionChemistry (see FlameSpeed)
    [ReadOnly] public NativeArray<float> BurningVelocity_ms;
    [ReadOnly] public NativeArray<float> FlameReferenceTemperature_K;
    [ReadOnly] public NativeArray<float> FlameActivation_K;
    [ReadOnly] public NativeArray<float> RichLimitEquivalence;
    [ReadOnly] public NativeArray<float> RichLimitLogFactor;

    [ReadOnly] public NativeArray<float> MeltingPoint_K;

    [ReadOnly] public NativeArray<float> AntoineA;
    [ReadOnly] public NativeArray<float> AntoineB;
    [ReadOnly] public NativeArray<float> AntoineC;
    /// <summary>Temperature [K] at which the latent heat of vaporization is AntoineB·R·ln10.</summary>
    [ReadOnly] public NativeArray<float> VaporLatentReferenceK;
    /// <summary>Critical temperature [K]; above it the species cannot be liquid. 0 = no limit.</summary>
    [ReadOnly] public NativeArray<float> CriticalTemperatureK;

    // Derived / precomputed helpers
    /// <summary>MolarMass * 1e-6f — eliminates per-element scaling in the sync inner loop.</summary>
    [ReadOnly] public NativeArray<float> MolarMassScaled;
    /// <summary>Indices of gases where AntoineA != 0 (condensable). Phase snapshot copies only these rows.</summary>
    [ReadOnly] public NativeArray<int> CondensableGasIndices;
    public int CondensableGasCount;
    [ReadOnly] public NativeArray<int> AntoineGasIndices;
    public int AntoineGasCount;
    public bool HasSolutes;
    public bool HasHenryGases;
    public float MinAutoIgnitionTemperature;

    public bool IsCreated => MolarMass.IsCreated;
  }
}