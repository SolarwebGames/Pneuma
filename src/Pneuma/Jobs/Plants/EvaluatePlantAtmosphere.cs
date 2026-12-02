using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using SolarWeb.Pneuma.Constants;

namespace SolarWeb.Pneuma.Jobs.Plants
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct EvaluatePlantAtmosphere : IJobParallelFor
  {
    public float TimeStep;
    public int GasCount;
    public int SentinelRegionIndex;
    public int RegionStride;
    public int MaxReagentsPerProfile;

    // --- Gas Hazards (per-profile effective values) ---
    [ReadOnly] public NativeArray<float> PerProfileCorrosiveness;   // [pIdx * GasCount + gasId]
    [ReadOnly] public NativeArray<float> PerProfileBioInterference; // [pIdx * GasCount + gasId]
    [ReadOnly] public NativeArray<float> IonizingPotential;

    // --- Plant Metabolic Reactions (SoA) ---
    [ReadOnly] public NativeArray<int> InputGasIds;        // [pIdx * MaxReagentsPerProfile + slot]
    [ReadOnly] public NativeArray<float> InputMinPressuresPa;
    /// <summary>Growth bonus at full supply for an optional input; 0 marks a required one.</summary>
    [ReadOnly] public NativeArray<float> InputGrowthBonus;
    [ReadOnly] public NativeArray<bool> InputIsRoot;
    [ReadOnly] public NativeArray<int> InputCounts;        // [pIdx]

    [ReadOnly] public NativeArray<float> RadiationAffinity;
    [ReadOnly] public NativeArray<float> ChemicalTolerance;
    [ReadOnly] public NativeArray<float> ReactionRateUMolPerSecond;
    [ReadOnly] public NativeArray<float> RespirationFraction;

    // --- Plant Groups (Input SoA) ---
    [ReadOnly] public NativeArray<int> GroupProfileIdx;
    [ReadOnly] public NativeArray<int> GroupLeafRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootInRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootOutRegionIdx;
    [ReadOnly] public NativeArray<int> GroupCountMature;
    [ReadOnly] public NativeArray<int> GroupCountGrowing;
    [ReadOnly] public NativeArray<int> GroupCountSowing;
    [ReadOnly] public NativeArray<float> GroupSumGrowthRate;
    [ReadOnly] public NativeArray<float> GroupSumBiomass;
    /// <summary>Optional split of GroupSumGrowthRate; see RegionPlantPopulation.SumGrowthFertile.</summary>
    [ReadOnly] public NativeArray<float> GroupSumGrowthFertile;
    [ReadOnly] public NativeArray<float> GroupSumGrowthFixed;
    [ReadOnly] public NativeArray<float> StarvationThreshold; // [pIdx]

    // --- Root-zone salinity (Maas–Hoffman), optional: [pIdx] ---
    [ReadOnly] public NativeArray<float> SaltThresholdMolality;
    [ReadOnly] public NativeArray<float> SaltSlopePerMolality;
    [ReadOnly] public NativeArray<float> SaltBurnDamagePerTick;

    // --- Grid State ---
    [ReadOnly] public NativeArray<long> RegionUMoles;      // [gasId * RegionStride + regIdx]
    [ReadOnly] public NativeArray<long> RegionTotalUMoles;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;
    /// <summary>Liquid held per region; a root input present as liquid is available in full.</summary>
    [ReadOnly] public NativeArray<long> RegionLiquidUMoles;
    [ReadOnly] public NativeArray<float> GasSolubility; // [gas] nonzero marks a solute
    [ReadOnly] public NativeArray<float> GasHenrySolubility; // [gas] nonzero marks a dissolved gas
    [ReadOnly] public NativeArray<float> GasMolarMass;  // [gas] g/mol

    /// <summary>
    /// Concentration of a dissolved root input (mol per kg of solvent) at which roots get all they
    /// need; a line carrying less supplies proportionally less. Real roots' high-affinity uptake
    /// saturates well below 1 mM; 3 mmol/kg sits under a Hoagland-type solution's ~5–10 mM of each
    /// macronutrient, so a correctly dosed line feeds fully with room for depletion between doses.
    /// </summary>
    public const float RootSoluteSaturationMolality = 0.003f;

    // --- Outputs (SoA) ---
    [WriteOnly] public NativeArray<float> GroupEfficiency;
    [WriteOnly] public NativeArray<float> GroupChemicalStress;
    [WriteOnly] public NativeArray<float> GroupRadiologicalStress;
    [WriteOnly] public NativeArray<float> GroupFluxScale;

    public void Execute(int index)
    {
      int pIdx = GroupProfileIdx[index];
      int leafReg = GroupLeafRegionIdx[index];
      int rootInReg = GroupRootInRegionIdx[index];
      int rootOutReg = GroupRootOutRegionIdx[index];

      if (leafReg < 0) leafReg = SentinelRegionIndex;

      float leafPressurePa = RegionPressureKpa[leafReg] * 1000f;
      long leafTotalMoles = GetTotalRegionUMoles(leafReg);

      int countMature = GroupCountMature[index];
      int countGrowing = GroupCountGrowing[index];
      int countSowing = GroupCountSowing[index];

      if (countMature + countGrowing + countSowing == 0)
      {
        GroupEfficiency[index] = 0f;
        GroupChemicalStress[index] = 0f;
        GroupRadiologicalStress[index] = 0f;
        GroupFluxScale[index] = 0f;
        return;
      }

      // 1. Environmental Hazard Evaluation (Leaves and Roots)
      ComputeRegionHazards(leafReg, leafTotalMoles, pIdx, out float leafChem, out float leafBio, out float leafRad);
      float chemStress = leafChem;
      float bioInterference = leafBio;
      float radStress = leafRad;

      // Root-borne hazards (Input and Output pipes)
      long rootInTotalMoles = 0;
      if (rootInReg >= 0)
      {
        if (rootInReg == leafReg)
        {
          rootInTotalMoles = leafTotalMoles;
          chemStress += leafChem;
          bioInterference += leafBio;
          radStress += leafRad;
        }
        else
        {
          rootInTotalMoles = GetTotalRegionUMoles(rootInReg);
          ComputeRegionHazards(rootInReg, rootInTotalMoles, pIdx, out float rc, out float rb, out float rr, excludeRootInputs: true);
          chemStress += rc;
          bioInterference += rb;
          radStress += rr;
        }
      }
      if (rootOutReg >= 0 && rootOutReg != rootInReg)
      {
        if (rootOutReg == leafReg)
        {
          chemStress += leafChem;
          bioInterference += leafBio;
          radStress += leafRad;
        }
        else
        {
          long rootOutTotalMoles = GetTotalRegionUMoles(rootOutReg);
          ComputeRegionHazards(rootOutReg, rootOutTotalMoles, pIdx, out float rc, out float rb, out float rr, excludeRootInputs: true);
          chemStress += rc;
          bioInterference += rb;
          radStress += rr;
        }
      }

      float tolerance = ChemicalTolerance[pIdx];
      float finalChemStress = (chemStress + bioInterference) * (1f - tolerance);
      float radAffinity = RadiationAffinity[pIdx];
      float finalRadStress = radAffinity < 0f ? radStress * math.abs(radAffinity) : 0f;

      // 2. Metabolic Efficiency â€” Liebig's law over the required inputs, times the boost from any
      // optional ones (InputGrowthBonus > 0: a fertilizer the plant grows faster on but can do
      // without).
      float efficiency = 1f;
      float boost = 1f;
      int inCount = InputCounts[pIdx];
      for (int s = 0; s < inCount; s++)
      {
        int slot = pIdx * MaxReagentsPerProfile + s;
        int gasId = InputGasIds[slot];
        if (gasId < 0) continue;

        bool isRoot = InputIsRoot[slot];
        float bonus = InputGrowthBonus.IsCreated ? InputGrowthBonus[slot] : 0f;
        bool optional = bonus > 0f;

        if (isRoot)
        {
          // Soil: the plant is in ordinary ground, which this simulation does not model, so its
          // root needs are taken as satisfied, and there is no fertilizer line to gain from.
          if (rootInReg == PlantRootRegions.Soil) continue;

          // Any other negative value means the plant sits in a gas-fed grower whose input port
          // reaches no network â€” it is connected to nothing and can draw nothing. Treating that
          // as soil, which testing only for a negative index used to do, let an entirely unpiped
          // hydroponics basin grow at full speed. An optional input is simply missed.
          if (rootInReg < 0)
          {
            if (optional) continue;
            efficiency = 0f;
            break;
          }
        }

        int targetReg = isRoot ? rootInReg : leafReg;
        long targetMoles = isRoot ? rootInTotalMoles : leafTotalMoles;
        float supply = Supply(slot, gasId, isRoot, targetReg, targetMoles);

        if (optional) boost *= 1f + bonus * supply;
        else efficiency = math.min(efficiency, supply);
      }
      efficiency *= boost;

      // Root-zone salinity: an over-concentrated line (undiluted nutrient stock, say) costs growth
      // above the profile's tolerance and burns roots past the point where growth reaches zero.
      float saltBurn = 0f;
      if (rootInReg >= 0 && SaltSlopePerMolality.IsCreated)
      {
        float slope = SaltSlopePerMolality[pIdx];
        if (slope > 0f)
        {
          float salinity = SaltMolality(rootInReg);
          float threshold = SaltThresholdMolality[pIdx];
          if (salinity > threshold)
          {
            efficiency *= math.saturate(1f - slope * (salinity - threshold));
            float zeroAt = threshold + 1f / slope;
            if (salinity > zeroAt && SaltBurnDamagePerTick.IsCreated)
              saltBurn = SaltBurnDamagePerTick[pIdx] * math.saturate((salinity - zeroAt) / zeroAt);
          }
        }
      }

      // Radiotrophic boost
      if (radAffinity > 0f) efficiency *= (1f + radStress * radAffinity);

      GroupEfficiency[index] = efficiency;
      GroupChemicalStress[index] = finalChemStress + saltBurn;
      GroupRadiologicalStress[index] = finalRadStress;

      // 3. Prepare Flux Scale for Phase 2
      //
      // Photosynthesis tracks carbon fixation, which RimWorld already computes as Plant.GrowthRate
      // (fertility Ã— temperature Ã— light Ã— haze Ã— drought, zero when blighted or too dark), summed
      // per group by PlantTracker. Efficiency is applied here, along the same fertility curve and
      // starvation gate the plant patches use (see Photosynthesis), rather than double-counted: the
      // sampled GrowthRate carries no atmospheric gating, because PlantTracker re-seeds every
      // group's Efficiency to 1 before it reads GrowthRate, so both the FertilityGrid postfix and
      // PlantNutrientGate.GrowthGate see a neutral value during the scan.
      //
      // Respiration is charged against standing biomass instead of growth, so it continues when
      // the plant is not growing and an unlit group becomes a net O2 consumer. Its fraction is
      // signed: positive for an autotroph, whose respiration reverses its declared photosynthetic
      // reaction, and negative for a heterotroph such as a fungus, whose declared reaction is
      // already respiratory and is reinforced rather than reversed.
      float photosynthesis = Photosynthesis(index, pIdx, efficiency);
      float respiration = RespirationFraction[pIdx] * GroupSumBiomass[index];
      GroupFluxScale[index] = (photosynthesis - respiration) * ReactionRateUMolPerSecond[pIdx] * TimeStep;
    }

    /// <summary>
    /// The group's growth rate at efficiency <paramref name="e"/>, exactly as the plant patches
    /// produce it: fertility scaled by e through vanilla's f*s + (1 - s) factor, then the
    /// starvation gate. Without the split it falls back to the rate times e.
    /// </summary>
    private float Photosynthesis(int index, int pIdx, float e)
    {
      if (!GroupSumGrowthFertile.IsCreated || !GroupSumGrowthFixed.IsCreated
          || index >= GroupSumGrowthFertile.Length || index >= GroupSumGrowthFixed.Length)
        return GroupSumGrowthRate[index] * e;

      float rate = e * GroupSumGrowthFertile[index] + GroupSumGrowthFixed[index];
      float threshold = StarvationThreshold.IsCreated ? StarvationThreshold[pIdx] : 0f;
      float gate = threshold <= 0f ? (e > 0f ? 1f : 0f) : math.saturate(e / threshold);
      return rate * gate;
    }

    /// <summary>
    /// How well one input is supplied, 0 to 1. Roots drink: a line carrying the input as liquid
    /// supplies it however little of it is vapor (ApplyPlantFlux draws the liquid first), and a
    /// dissolved input, a solute, is judged by its concentration. Anything else by its partial
    /// pressure against the input's minimum.
    /// </summary>
    private float Supply(int slot, int gasId, bool isRoot, int targetReg, long targetMoles)
    {
      if (isRoot && RegionLiquidUMoles.IsCreated && RegionLiquidUMoles[gasId * RegionStride + targetReg] > 0)
      {
        bool solute = (GasSolubility.IsCreated && GasSolubility[gasId] > 0f)
            || (GasHenrySolubility.IsCreated && GasHenrySolubility[gasId] > 0f);
        if (!solute) return 1f;
        return math.saturate(Molality(gasId, targetReg) / RootSoluteSaturationMolality);
      }

      float targetPressure = RegionPressureKpa[targetReg] * 1000f;
      float partialPa = targetMoles > 0
        ? ((float)RegionUMoles[gasId * RegionStride + targetReg] / targetMoles) * targetPressure
        : 0f;

      float minPa = math.max(0.01f, InputMinPressuresPa[slot]);
      return math.saturate(partialPa / minPa);
    }

    /// <summary>
    /// Total dissolved salt in a region, mol per kg of solvent: every species with a solid
    /// solubility (KCl, KNO3, ...). Dissolved gases are left out — they carry no osmotic load here.
    /// </summary>
    private float SaltMolality(int regIdx)
    {
      if (!RegionLiquidUMoles.IsCreated || !GasSolubility.IsCreated) return 0f;
      double solventKg = 0, saltUMol = 0;
      for (int g = 0; g < GasCount; g++)
      {
        long l = RegionLiquidUMoles[g * RegionStride + regIdx];
        if (l <= 0) continue;
        if (GasSolubility[g] > 0f) saltUMol += l;
        else if (!(GasHenrySolubility.IsCreated && GasHenrySolubility[g] > 0f)) solventKg += l * 1e-9 * GasMolarMass[g];
      }
      if (solventKg <= 1e-9) return 0f;
      return (float)(saltUMol * 1e-6 / solventKg);
    }

    /// <summary>Dissolved moles of a solute per kg of the region's solvent (its non-solute liquid).</summary>
    private float Molality(int gasId, int regIdx)
    {
      double solventKg = 0;
      for (int g = 0; g < GasCount; g++)
      {
        if ((GasSolubility.IsCreated && GasSolubility[g] > 0f)
            || (GasHenrySolubility.IsCreated && GasHenrySolubility[g] > 0f)) continue;
        long l = RegionLiquidUMoles[g * RegionStride + regIdx];
        if (l > 0) solventKg += l * 1e-9 * GasMolarMass[g];
      }
      if (solventKg <= 1e-9) return 0f;
      return (float)(RegionLiquidUMoles[gasId * RegionStride + regIdx] * 1e-6 / solventKg);
    }

    /// <summary>
    /// Whether <paramref name="gasId"/> is one of the profile's root inputs. A root line exists to
    /// carry those nutrients, so their presence there (dissolved NH3's equilibrium vapor over a
    /// nutrient solution, say) is not a chemical hazard to the roots that feed on them. Leaf
    /// exposure is still judged in full.
    /// </summary>
    private bool IsRootInput(int pIdx, int gasId)
    {
      int inCount = InputCounts[pIdx];
      for (int s = 0; s < inCount; s++)
      {
        int slot = pIdx * MaxReagentsPerProfile + s;
        if (InputGasIds[slot] == gasId && InputIsRoot[slot]) return true;
      }
      return false;
    }

    private void ComputeRegionHazards(int regIdx, long totalMoles, int pIdx,
        out float chemStress, out float bioInterference, out float radStress,
        bool excludeRootInputs = false)
    {
      chemStress = 0f;
      bioInterference = 0f;
      radStress = 0f;
      if (totalMoles <= 0) return;

      float invTotal = 1f / (float)totalMoles;
      int profBase = pIdx * GasCount;
      for (int g = 0; g < GasCount; g++)
      {
        float c = PerProfileCorrosiveness[profBase + g];
        float b = PerProfileBioInterference[profBase + g];
        float r = IonizingPotential[g];
        if (c == 0f && b == 0f && r == 0f) continue;
        if (excludeRootInputs && (c != 0f || b != 0f) && IsRootInput(pIdx, g))
        {
          c = 0f;
          b = 0f;
          if (r == 0f) continue;
        }

        float fraction = (float)RegionUMoles[(g * RegionStride) + regIdx] * invTotal;
        chemStress += fraction * c;
        bioInterference += fraction * b;
        radStress += fraction * r;
      }
    }

    private long GetTotalRegionUMoles(int regIdx)
    {
      if (RegionTotalUMoles.IsCreated) return RegionTotalUMoles[regIdx];
      long total = 0;
      for (int g = 0; g < GasCount; g++) total += RegionUMoles[g * RegionStride + regIdx];
      return total;
    }
  }
}
