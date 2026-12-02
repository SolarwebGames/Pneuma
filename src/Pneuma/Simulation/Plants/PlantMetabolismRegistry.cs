using SolarWeb.Pneuma.Data;
using System;
using Unity.Collections;

namespace SolarWeb.Pneuma.Grid
{
  /// <summary>
  /// Universal definitions for different plant metabolic profiles.
  /// Each profile defines stoichiometric gas-formula reactions and hazard tolerance.
  /// </summary>
  public class PlantMetabolismRegistry : IDisposable
  {
    public const int MaxReagentsPerProfile = 4;

    // --- Reaction inputs: [profileIdx * MaxReagentsPerProfile + slot] ---
    /// <summary>Gas IDs for each input slot. -1 = unused.</summary>
    public NativeArray<int> InputGasIds;
    public NativeArray<float> InputMolarRatios;
    public NativeArray<float> InputMinPressuresPa;
    public NativeArray<bool> InputIsRoot;
    /// <summary>
    /// Growth bonus for an optional input at full supply (0.25 = 25% faster), or 0 for a required
    /// one. A required input limits growth when short (Liebig); an optional one multiplies growth by
    /// 1 + bonus * supply and costs nothing when absent.
    /// </summary>
    public NativeArray<float> InputGrowthBonus;

    // --- Reaction outputs: [profileIdx * MaxReagentsPerProfile + slot] ---
    /// <summary>Gas IDs for each output slot. -1 = unused.</summary>
    public NativeArray<int> OutputGasIds;
    public NativeArray<float> OutputMolarRatios;
    public NativeArray<bool> OutputIsRoot;
    /// <summary>
    /// Transpiration: an output emitted only while the group photosynthesises (water drawn up
    /// through the roots and released from the leaves), never reversed by respiration.
    /// </summary>
    public NativeArray<bool> OutputIsTranspired;

    /// <summary>
    /// Per gas, 1 when any profile emits that gas as a transpired output (water). ApplyPlantFlux
    /// deposits those outputs as liquid on the leaf region so the phase-transition step evaporates
    /// them and charges the latent heat; built by <see cref="RebuildTranspiredGasMask"/>.
    /// </summary>
    public NativeArray<byte> TranspiredGasMask;

    /// <summary>Number of active input slots per profile.</summary>
    public NativeArray<int> InputCounts;
    /// <summary>Number of active output slots per profile.</summary>
    public NativeArray<int> OutputCounts;

    /// <summary>Multiplier for growth based on atmospheric radioactivity (Radiotrophs = positive).</summary>
    public NativeArray<float> RadiationAffinity;

    /// <summary>Sensitivity to chemical hazards (Corrosiveness/BioInterference).</summary>
    public NativeArray<float> ChemicalTolerance;

    /// <summary>Reaction turnover in µMol/s for a fully grown plant at GrowthRate 1.0. Each
    /// reagent's flux is this scaled by its molarRatio, so O2 output falls out of the stoichiometry
    /// rather than needing its own field.</summary>
    public NativeArray<float> ReactionRateUMolPerSecond;

    /// <summary>Respiration as a fraction of peak turnover, charged continuously against standing
    /// biomass. Runs the reaction backwards, so an unlit plant is a net O2 consumer.</summary>
    public NativeArray<float> RespirationFraction;

    /// <summary>Efficiency below which growth ramps to zero (PlantNutrientGate.GrowthGate); 0 means
    /// any efficiency above zero grows at the fertility-scaled rate.</summary>
    public NativeArray<float> StarvationThreshold;

    /// <summary>
    /// Root-zone salinity response (Maas–Hoffman): total dissolved salt in the root line, in mol per
    /// kg of solvent, up to which growth is unaffected. See <see cref="SaltSlopePerMolality"/>.
    /// </summary>
    public NativeArray<float> SaltThresholdMolality;

    /// <summary>
    /// Fractional growth lost per mol/kg of salt above <see cref="SaltThresholdMolality"/>; 0 disables
    /// salinity effects. Growth reaches zero at threshold + 1/slope.
    /// </summary>
    public NativeArray<float> SaltSlopePerMolality;

    /// <summary>
    /// Root-burn damage per tick once the line is twice as salty as the zero-growth point, ramping
    /// linearly from nothing at that point; reported through the group's chemical stress.
    /// </summary>
    public NativeArray<float> SaltBurnDamagePerTick;

    /// <summary>Per-profile effective Corrosiveness, indexed [profileIdx * GasCount + gasId].
    /// Gases scoring below hazardThreshold are zeroed so they contribute no chemical stress.</summary>
    public NativeArray<float> EffectiveCorrosiveness;

    /// <summary>Per-profile effective BioInterference, indexed [profileIdx * GasCount + gasId].</summary>
    public NativeArray<float> EffectiveBioInterference;

    public int ProfileCount;
    public int GasCount;

    /// <summary>Recomputes <see cref="TranspiredGasMask"/> from the output slots. Call after populating them.</summary>
    public void RebuildTranspiredGasMask(int gasCount)
    {
      TranspiredGasMask.SafeDispose();
      TranspiredGasMask = new NativeArray<byte>(math.max(1, gasCount), Allocator.Persistent);
      for (int p = 0; p < ProfileCount; p++)
      {
        int count = OutputCounts.IsCreated && p < OutputCounts.Length ? OutputCounts[p] : 0;
        for (int i = 0; i < count; i++)
        {
          int slot = p * MaxReagentsPerProfile + i;
          int gasId = OutputGasIds[slot];
          if (OutputIsTranspired[slot] && gasId >= 0 && gasId < gasCount)
            TranspiredGasMask[gasId] = 1;
        }
      }
    }

    public void Initialize(int profileCount)
    {
      ProfileCount = profileCount;
      int slots = profileCount * MaxReagentsPerProfile;
      InputGasIds.Resize(slots);
      InputMolarRatios.Resize(slots);
      InputMinPressuresPa.Resize(slots);
      InputIsRoot.Resize(slots);
      InputGrowthBonus.Resize(slots);
      OutputGasIds.Resize(slots);
      OutputMolarRatios.Resize(slots);
      OutputIsRoot.Resize(slots);
      OutputIsTranspired.Resize(slots);
      InputCounts.Resize(profileCount);
      OutputCounts.Resize(profileCount);
      RadiationAffinity.Resize(profileCount);
      ChemicalTolerance.Resize(profileCount);
      ReactionRateUMolPerSecond.Resize(profileCount);
      RespirationFraction.Resize(profileCount);
      StarvationThreshold.Resize(profileCount);
      SaltThresholdMolality.Resize(profileCount);
      SaltSlopePerMolality.Resize(profileCount);
      SaltBurnDamagePerTick.Resize(profileCount);
      // Mark all slots as unused (-1); NativeArray zero-initialises by default
      for (int i = 0; i < slots; i++) { InputGasIds[i] = -1; OutputGasIds[i] = -1; }
    }

    public void Dispose()
    {
      InputGasIds.SafeDispose();
      InputMolarRatios.SafeDispose();
      InputMinPressuresPa.SafeDispose();
      InputIsRoot.SafeDispose();
      InputGrowthBonus.SafeDispose();
      OutputGasIds.SafeDispose();
      OutputMolarRatios.SafeDispose();
      OutputIsRoot.SafeDispose();
      OutputIsTranspired.SafeDispose();
      TranspiredGasMask.SafeDispose();
      InputCounts.SafeDispose();
      OutputCounts.SafeDispose();
      RadiationAffinity.SafeDispose();
      ChemicalTolerance.SafeDispose();
      ReactionRateUMolPerSecond.SafeDispose();
      RespirationFraction.SafeDispose();
      StarvationThreshold.SafeDispose();
      SaltThresholdMolality.SafeDispose();
      SaltSlopePerMolality.SafeDispose();
      SaltBurnDamagePerTick.SafeDispose();
      EffectiveCorrosiveness.SafeDispose();
      EffectiveBioInterference.SafeDispose();
    }
  }
}
