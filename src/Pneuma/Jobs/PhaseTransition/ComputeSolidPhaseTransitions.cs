using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.PhaseTransition
{
  /// <summary>
  /// Computes freezing and melting for all condensable/freezable gases in each active region, and
  /// dissolving and precipitating for solutes.
  ///
  /// If T < MeltingPointK: Liquid -> Solid (Freezing)
  /// If T > MeltingPointK: Solid -> Liquid (Melting)
  ///
  /// A solute (Solubility > 0) does neither: its liquid phase is "dissolved", so solid dissolves
  /// into the region's solvent up to Solubility * kg of solvent, and anything over that limit
  /// precipitates. The solvent is all non-solute liquid, so evaporating or freezing it out, or a
  /// consumer drinking it, concentrates the solution until salt comes out of it.
  ///
  /// Melting and freezing carry the enthalpy of fusion where a species declares one: melting draws
  /// it from the region, freezing returns it, and the moles that change phase in a step are limited
  /// to what the region's heat above (or below) the melting point can pay for. A region holding both
  /// phases therefore settles at the melting point, and an ice chunk in a warm room melts only as
  /// fast as the room can supply heat, chilling it as it goes. It used to melt at a flat 1/s with no
  /// energy cost: a chunk turned to water in seconds and the room never cooled. Liquid and solid
  /// carry the same capacity (3R per atom), so the latent heat is constant and the books close.
  ///
  /// A species with no enthalpy of fusion keeps the fixed-rate, energy-free behaviour, and the heat
  /// of solution is not modelled (KCl's ~17 kJ/mol would chill a freshly filled tank by a fraction
  /// of a kelvin).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeSolidPhaseTransitions : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    [NativeDisableParallelForRestriction] public NativeArray<float> TemperatureK; // latent heat of fusion applied here
    [ReadOnly] public NativeArray<float> MeltingPointK;
    [ReadOnly] public NativeArray<float> EnthalpyOfFusion; // [gas] J/mol; 0 = fixed rate, no heat

    // Region heat capacity, as ComputePhaseTransitions computes it. Optional: without them every
    // species takes the fixed-rate path.
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;

    /// <summary>Furthest one step's latent heat of fusion may move a region's temperature, as for evaporation.</summary>
    private const float MaxFusionDeltaTPerTick = 2f;
    [ReadOnly] public NativeArray<float> Solubility;   // [gas] mol per kg solvent; 0 = not a solute
    [ReadOnly] public NativeArray<float> HenrySolubility; // [gas] mol/(kg·kPa); > 0 excluded from solvent
    [ReadOnly] public NativeArray<float> MolarMass;    // [gas] g/mol, for the solvent's mass

    // Stride-based indexing: [gasId * RegionStride + regionIdx]
    public NativeArray<long> LiquidUMoles;
    public NativeArray<long> SolidUMoles;

    public int GasCount;
    public int RegionStride;
    public int SentinelIndex;
    public float TimeStep;
    public float FreezingRate; // [s^-1]
    public float MeltingRate;  // [s^-1]
    public float DissolutionRate; // [s^-1] approach to the solubility limit, either way
    public bool SkipSoluteScan;

    // Compiled fully optimized at once, without profile-guided layout: the profile is taken on the first
    // steps after a load and the resulting code ran about twice as slow as plain optimized code.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Execute(int index)
    {
      int simIdx = ActiveRegionIndices[index];
      if (simIdx == SentinelIndex) return;
      if (CondensedHeatCapacity.IsCreated && CondensedHeatCapacity[simIdx] <= 0f) return;

      float tempK = TemperatureK[simIdx];
      bool haveFusion = EnthalpyOfFusion.IsCreated && TotalUMoles.IsCreated && RegionVolumes.IsCreated && MixtureMolarCp.IsCreated;
      float capacity = haveFusion
        ? SolarWeb.Pneuma.MathA.ThermalMath.GetRegionBaseThermalCapacity(
            (float)math.max(0L, TotalUMoles[simIdx]), RegionVolumes[simIdx], MixtureMolarCp[simIdx],
            condensedCapacity: CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[simIdx] : 0f)
        : 0f;
      bool haveSolutes = !SkipSoluteScan && Solubility.IsCreated && MolarMass.IsCreated;

      // Mass of solvent: every non-solute liquid. And the moles dissolved in it (solutes and Henry
      // gases), whose molality lowers the solvent's freezing point: brine freezes below 0 °C.
      double solventKg = 0;
      double dissolvedMol = 0;
      if (haveSolutes)
      {
        for (int g = 0; g < GasCount; g++)
        {
          long l = LiquidUMoles[(g * RegionStride) + simIdx];
          if (Solubility[g] > 0f || (HenrySolubility.IsCreated && HenrySolubility[g] > 0f))
          {
            if (l > 0) dissolvedMol += l * 1e-6;
            continue;
          }
          if (l > 0) solventKg += l * 1e-9 * MolarMass[g]; // umol * g/mol -> kg
        }
      }
      float molality = solventKg > 0 ? (float)(dissolvedMol / solventKg) : 0f;

      for (int g = 0; g < GasCount; g++)
      {
        if (haveSolutes && Solubility[g] > 0f)
        {
          int sIdx = (g * RegionStride) + simIdx;
          long dissolved = LiquidUMoles[sIdx];
          long solid = SolidUMoles[sIdx];
          long limit = (long)(Solubility[g] * solventKg * 1e6);

          long move = 0; // positive dissolves, negative precipitates
          if (dissolved > limit)
            move = -(long)math.ceil((dissolved - limit) * math.saturate(DissolutionRate * TimeStep));
          else if (solid > 0)
            move = math.min(solid, (long)math.ceil((limit - dissolved) * math.saturate(DissolutionRate * TimeStep)));

          if (move != 0)
          {
            LiquidUMoles[sIdx] = dissolved + move;
            SolidUMoles[sIdx] = solid - move;
          }
          continue;
        }

        float mp = MeltingPointK[g];
        if (mp <= 0f) continue; // skip gases without defined melting point

        int dataIdx = (g * RegionStride) + simIdx;
        long liquidUMol = LiquidUMoles[dataIdx];
        long solidUMol = SolidUMoles[dataIdx];

        float lf = haveFusion ? EnthalpyOfFusion[g] : 0f;
        // A solvent holding dissolved matter freezes lower (its ice is pure). Gases dissolved in it
        // are not themselves solvents and keep their own melting point.
        bool isSolvent = !(HenrySolubility.IsCreated && HenrySolubility[g] > 0f);
        if (isSolvent && molality > 0f && EnthalpyOfFusion.IsCreated)
          mp -= SolarWeb.Pneuma.MathA.LiquidMath.FreezingPointDepressionK(mp, EnthalpyOfFusion[g], MolarMass[g], molality);
        if (lf > 0f)
        {
          if (capacity <= 0f) continue; // nothing to pay the latent heat with
          // Moles whose latent heat the region's sensible heat past the melting point covers, and
          // the per-step temperature cap, both as micromoles.
          // capacity is the base capacity: heat moves along the integrated curve
          // (AtmosphereCalc.SpecificEnergyK), and only the per-step cap uses its slope here.
          float joulesPerUMol = lf * 1e-6f;
          float perUMol = joulesPerUMol / (capacity * SolarWeb.Pneuma.MathA.AtmosphereCalc.GetTemperatureCapacityFactor(tempK)); // K per micromole, locally
          double cap = MaxFusionDeltaTPerTick / perUMol;
          if (tempK > mp && solidUMol > 0)
          {
            double byHeat = SolarWeb.Pneuma.MathA.ThermalMath.EnergyBetween(capacity, mp, tempK) / joulesPerUMol;
            long n = (long)math.min(math.min((double)solidUMol, solidUMol * (double)math.saturate(MeltingRate * TimeStep) + 1.0),
                                    math.min(byHeat, cap));
            if (n <= 0) continue;
            LiquidUMoles[dataIdx] = liquidUMol + n;
            SolidUMoles[dataIdx] = solidUMol - n;
            tempK = SolarWeb.Pneuma.MathA.ThermalMath.AddEnergy(tempK, capacity, -n * joulesPerUMol);
          }
          else if (tempK < mp && liquidUMol > 0)
          {
            double byHeat = SolarWeb.Pneuma.MathA.ThermalMath.EnergyBetween(capacity, tempK, mp) / joulesPerUMol;
            long n = (long)math.min(math.min((double)liquidUMol, liquidUMol * (double)math.saturate(FreezingRate * TimeStep) + 1.0),
                                    math.min(byHeat, cap));
            if (n <= 0) continue;
            LiquidUMoles[dataIdx] = liquidUMol - n;
            SolidUMoles[dataIdx] = solidUMol + n;
            tempK = SolarWeb.Pneuma.MathA.ThermalMath.AddEnergy(tempK, capacity, n * joulesPerUMol);
          }
          continue;
        }

        if (tempK < mp && liquidUMol > 0)
        {
          // Freezing: Liquid -> Solid
          long transfer = (long)(liquidUMol * FreezingRate * TimeStep);
          transfer = math.max(1L, transfer); // ensure progress
          transfer = math.min(transfer, liquidUMol);

          LiquidUMoles[dataIdx] = liquidUMol - transfer;
          SolidUMoles[dataIdx] = solidUMol + transfer;
        }
        else if (tempK > mp && solidUMol > 0)
        {
          // Melting: Solid -> Liquid
          long transfer = (long)(solidUMol * MeltingRate * TimeStep);
          transfer = math.max(1L, transfer); // ensure progress
          transfer = math.min(transfer, solidUMol);

          LiquidUMoles[dataIdx] = liquidUMol + transfer;
          SolidUMoles[dataIdx] = solidUMol - transfer;
        }
      }

      if (haveFusion) TemperatureK[simIdx] = math.max(1f, tempK);
    }
  }
}
