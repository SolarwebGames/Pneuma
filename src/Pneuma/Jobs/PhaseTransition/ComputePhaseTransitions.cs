using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.PhaseTransition
{
  /// <summary>
  /// Computes evaporation and condensation for all condensable gases in each active region.
  ///
  /// Physics: Antoine equation â€” logâ‚â‚€(P_sat_bar) = A âˆ’ B / (C + T_K)
  ///   P_sat converted to kPa: P_sat_kPa = 10^(log10Psat) Ã— 100
  ///
  /// Condensation (P_actual > P_sat): excess gas molecules transfer to liquid storage.
  /// Evaporation  (P_actual < P_sat, liquid > 0): liquid molecules transfer to gas phase.
  ///
  /// Rate is limited by CondensationRate / EvaporationRate [sâ»Â¹] so the system
  /// approaches equilibrium with a ~1/rate second time constant.
  ///
  /// Safe to run in parallel: each Execute() index maps to a unique region via
  /// ActiveRegionIndices, so no two invocations touch the same memory locations.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputePhaseTransitions : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    [ReadOnly] public NativeArray<long> TotalUMoles;        // [regionIdx]
    [ReadOnly] public NativeArray<float> PressureKpa;        // [regionIdx]
    public NativeArray<float> TemperatureK;                  // [regionIdx] - Latent heat applied here

    // Per-gas properties
    [ReadOnly] public NativeArray<float> AntoineA;
    [ReadOnly] public NativeArray<float> AntoineB;
    [ReadOnly] public NativeArray<float> AntoineC;
    [ReadOnly] public NativeArray<float> Solubility;      // [gas] solid solute; optional
    [ReadOnly] public NativeArray<float> HenrySolubility; // [gas] aqueous Henry's law gas; optional
    [ReadOnly] public NativeArray<float> MolarHeatCapacityCv;        // [gas] vapor, J/mol/K
    [ReadOnly] public NativeArray<float> CondensedMolarHeatCapacity; // [gas] liquid, J/mol/K
    [ReadOnly] public NativeArray<float> MixtureMolarCp; // [regionIdx]
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    public NativeArray<float> CondensedHeatCapacity;
    [ReadOnly] public NativeArray<int> AntoineGasIndices;
    public int AntoineGasCount;
    /// <summary>[gas] Temperature at which the latent heat is B·R·ln10; optional (298.15 K).</summary>
    [ReadOnly] public NativeArray<float> VaporLatentReferenceK;
    /// <summary>[gas] Melting point; below it vapour exchanges with the solid. Optional, with the next two.</summary>
    [ReadOnly] public NativeArray<float> MeltingPointK;
    [ReadOnly] public NativeArray<float> EnthalpyOfFusion; // [gas] J/mol
    /// <summary>[gas] Critical temperature; above it the species cannot be liquid. Optional.</summary>
    [ReadOnly] public NativeArray<float> CriticalTemperatureK;
    private const float SupercriticalPsatKpa = 1e9f;
    public NativeArray<long> SolidUMoles;                 // [gasId * RegionStride + regionIdx]
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<float> RegionVolumes; // [regionIdx]

    // Both read and written; each Execute() touches unique indices (g * RegionStride + simIdx)
    public NativeArray<long> GasUMoles;      // [gasId * RegionStride + regionIdx]
    public NativeArray<long> LiquidUMoles;   // [gasId * RegionStride + regionIdx]

    public int GasCount;
    public int RegionStride;
    public int SentinelIndex;
    public float TimeStep;
    public float EvaporationRate;    // [sâ»Â¹] â€” rate constant for liquidâ†’gas
    public float CondensationRate;   // [sâ»Â¹] â€” rate constant for gasâ†’liquid

    private const float R_Constant = 8.314462618f;
    private const float Ln10 = 2.302585093f;

    /// <summary>
    /// Temperature (K) at which a species' latent heat is the Antoine value B*R*ln10. Away from it
    /// the latent heat follows Kirchhoff's law, L(T) = L(T0) + (c_vapor - c_liquid)(T - T0), which is
    /// what makes a phase change conserve energy as the rest of the model counts it: sensible heat
    /// is n*c*T for each phase, so with a fixed latent heat, evaporating a mole of water at 329 K
    /// changed the total by (25.3 - 74.8) * 329 = -16 kJ that nothing paid for.
    /// </summary>
    private const float LatentReferenceK = 298.15f;

    /// <summary>
    /// Furthest one step's latent heat may move a region's temperature (30 K/s at 15 Hz). This
    /// limits how much is TRANSFERRED, so all of the heat of what does change phase is applied. It
    /// used to clip the temperature change instead, keeping the full mass transfer and discarding
    /// the heat beyond the clip, which made phase change a steady energy sink in small regions.
    /// </summary>
    private const float MaxPhaseDeltaTPerTick = 2f;

    // Compiled fully optimized at once, without profile-guided layout: the profile is taken on the first
    // steps after a load and the resulting code ran about twice as slow as plain optimized code.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    public void Execute(int index)
    {
      int simIdx = ActiveRegionIndices[index];
      if (simIdx == SentinelIndex) return;

      long totalUMol = TotalUMoles[simIdx];
      if (totalUMol <= 0) return;

      float invTotal = 1.0f / (float)totalUMol;
      float pressureKpa = PressureKpa[simIdx];
      float tempK = TemperatureK[simIdx];

      // Base heat capacity of the region's gas node, which is where latent heat lands. Shared helper so
      // the constant-volume gas capacity stays defined in one place. Energy is stored as this times
      // AtmosphereCalc.SpecificEnergyK(T), so the latent balance below runs on that curve; the slope
      // at the current temperature only paces the step.
      float capacity = ThermalMath.GetRegionBaseThermalCapacity(
          (float)totalUMol, RegionVolumes[simIdx], MixtureMolarCp[simIdx], condensedCapacity: CondensedJK(simIdx));

      if (capacity <= 0) return;

      // Partial pressure a gas gains per micromole moved into the gas phase, at fixed T: RT/V,
      // which is P/n for the region as a whole.
      float dpPerUMol = pressureKpa * invTotal;

      // Raoult's law: a species evaporates from a mixed liquid (a brine, say) at its saturation
      // pressure scaled by its share of the liquid. Counts every liquid, dissolved solutes too.
      double totalLiquid = -1.0;
      int hasSolvent = -1; // -1 = uncomputed, 0 = no, 1 = yes
      int loopCount = AntoineGasIndices.IsCreated ? AntoineGasCount : GasCount;
      for (int iter = 0; iter < loopCount; iter++)
      {
        int g = AntoineGasIndices.IsCreated ? AntoineGasIndices[iter] : iter;
        float A = AntoineA[g];
        if (A == 0f) continue; // not condensable

        // Absent species: with no vapour, liquid or solid, neither branch below can transfer anything
        // (dP <= 0 and nothing condensed to evaporate), so skip the Antoine pow() calls. Exact.
        {
          int presentIdx = (g * RegionStride) + simIdx;
          if (GasUMoles[presentIdx] == 0 && LiquidUMoles[presentIdx] == 0
              && (!SolidUMoles.IsCreated || SolidUMoles[presentIdx] == 0))
            continue;
        }

        // Aqueous gases (HenrySolubility > 0) are governed by Henry's law in ComputeGasDissolution
        // whenever a liquid solvent is present, rather than pure-liquid Antoine vapor pressure.
        if (HenrySolubility.IsCreated && HenrySolubility[g] > 0f)
        {
          if (hasSolvent < 0)
          {
            hasSolvent = 0;
            for (int lg = 0; lg < GasCount; lg++)
            {
              if (HenrySolubility[lg] > 0f) continue;
              if (Solubility.IsCreated && Solubility[lg] > 0f) continue;
              if (LiquidUMoles[(lg * RegionStride) + simIdx] > 0) { hasSolvent = 1; break; }
            }
          }
          if (hasSolvent == 1) continue;
        }

        float B = AntoineB[g];
        float C = AntoineC[g];

        int dataIdx = (g * RegionStride) + simIdx;
        long gasUMol = GasUMoles[dataIdx];
        long liquidMol = LiquidUMoles[dataIdx];
        long solidMol = SolidUMoles.IsCreated ? SolidUMoles[dataIdx] : 0L;

        float tClamped = math.max(tempK, 1f);
        float denomT = C + tClamped;
        if (denomT <= 1e-3f) continue;

        // Latent heat: B * R * ln(10), the Clausius-Clapeyron reading of the Antoine slope, at the
        // species' reference temperature, carried to this one by Kirchhoff's law (see LatentReferenceK).
        float cVapor = MolarHeatCapacityCv.IsCreated ? MolarHeatCapacityCv[g] : 0f;
        float cLiquid = CondensedMolarHeatCapacity.IsCreated ? CondensedMolarHeatCapacity[g] : cVapor;
        float dC = cVapor - cLiquid;                      // J/mol/K the gas node gains per mole evaporated
        float tRef = VaporLatentReferenceK.IsCreated && VaporLatentReferenceK[g] > 0f
            ? VaporLatentReferenceK[g] : LatentReferenceK;
        float latentFloor = 0.1f * B * R_Constant * Ln10;
        float latentRef = B * R_Constant * Ln10 + (cLiquid - cVapor) * tRef;

        // Below the melting point the vapour is in equilibrium with the solid: it deposits as frost
        // and the solid sublimes (dry ice, ice in vacuum). A supercooled liquid with no solid yet
        // keeps the liquid curve until the freezing job turns it. The solid's curve meets the
        // liquid's at the melting point and is steeper by the heat of fusion:
        //     P_solid(T) = P_liquid(Tm) · exp(−(ΔHsub/R)(1/T − 1/Tm)),  ΔHsub = ΔHvap(Tm) + ΔHfus.
        // Solid and liquid share one heat capacity in this model, so sublimation is vaporization
        // plus a constant fusion term and the exact energy update below still holds.
        float mp = MeltingPointK.IsCreated ? MeltingPointK[g] : 0f;
        bool overSolid = SolidUMoles.IsCreated && mp > 0f && tempK < mp && C + mp > 1e-3f
                         && (solidMol > 0 || liquidMol <= 0);

        float pSatKpa, dPsatdT, latent;
        long condensedMol;
        if (overSolid)
        {
          float fusion = EnthalpyOfFusion.IsCreated ? math.max(0f, EnthalpyOfFusion[g]) : 0f;
          float sublimationAtMp = math.max(latentFloor, latentRef + dC * mp) + fusion;
          float pLiquidAtMp = math.pow(10f, A - B / (C + mp)) * 100f;
          pSatKpa = pLiquidAtMp * math.pow(10f, -(sublimationAtMp / (R_Constant * Ln10)) * (1f / tClamped - 1f / mp));
          dPsatdT = pSatKpa * sublimationAtMp / (R_Constant * tClamped * tClamped);
          latentRef += fusion;
          latent = math.max(latentFloor, latentRef - fusion + dC * tClamped) + fusion;
          condensedMol = solidMol;
        }
        else
        {
          // Above the critical temperature with no liquid to boil off, pSat is SupercriticalPsatKpa,
          // so nothing transfers unless the partial pressure exceeds it: skip the pow() calls. This is
          // N2, O2 and Ar in every room. Exact: same pActual expression and comparison as below.
          if (liquidMol <= 0 && CriticalTemperatureK.IsCreated && CriticalTemperatureK[g] > 0f
              && tempK >= CriticalTemperatureK[g]
              && (float)gasUMol * invTotal * pressureKpa <= SupercriticalPsatKpa)
            continue;

          // Saturation vapor pressure via Antoine equation, and its slope dPsat/dT.
          // Over no liquid the vapor condenses as pure liquid, so the share is 1.
          float liquidShare = 1f;
          if (liquidMol > 0)
          {
            if (totalLiquid < 0.0)
            {
              totalLiquid = 0.0;
              for (int lg = 0; lg < GasCount; lg++)
              {
                long l = LiquidUMoles[(lg * RegionStride) + simIdx];
                if (l > 0) totalLiquid += l;
              }
            }
            liquidShare = totalLiquid > 0 ? (float)(liquidMol / totalLiquid) : 1f;
          }
          pSatKpa = math.pow(10f, A - B / denomT) * 100f * liquidShare; // bar -> kPa
          dPsatdT = pSatKpa * Ln10 * B / (denomT * denomT);
          // Above the critical temperature no pressure holds a liquid: nothing condenses and any
          // liquid boils off. The curve alone would keep condensing a dense gas indefinitely.
          if (CriticalTemperatureK.IsCreated && CriticalTemperatureK[g] > 0f && tempK >= CriticalTemperatureK[g])
          {
            pSatKpa = SupercriticalPsatKpa;
            dPsatdT = 0f;
          }
          latent = math.max(latentFloor, latentRef + dC * tClamped);
          condensedMol = liquidMol;
        }

        float pActual = (float)gasUMol * invTotal * pressureKpa;
        float dP = pActual - pSatKpa;
        float dTPerUMol = latent * 1e-6f / (capacity * AtmosphereCalc.GetTemperatureCapacityFactor(tempK));

        // How far this step may go: the transfer that leaves the region exactly saturated once
        // its own latent heat has moved the temperature. Condensing x umol lowers the partial
        // pressure by x*dpPerUMol, and its heat raises T, which raises pSat by dPsatdT*x*dTPerUMol
        // and the partial pressure itself by (pActual/T)*x*dTPerUMol. Evaporation is the mirror
        // image. Solving the linearized balance for x:
        //
        //     x_eq = dP / (dpPerUMol + (dPsatdT - pActual/T) * dTPerUMol)
        //
        // This replaces a 2 K-per-tick clamp on the temperature change that discarded every joule
        // beyond it. A region with little gas (a pipe) hit that clamp constantly, and an idle
        // circulating water loop lost about 45 W to it with nothing crossing its boundary.
        // Removing the clamp without this limit diverged: the step evaporated as much as the
        // zero-heat saturation deficit allowed, which can take more heat than the gas holds.
        //
        // When vapor is a large share of the gas the last term can win, and the linear balance
        // never closes: a strongly supersaturated vessel's own latent heat raises its vapor
        // pressure faster than condensing removes vapor, until pSat's curvature catches up. There
        // the zero-heat saturation deficit stands in, and the per-step temperature limit below
        // paces the approach.
        float denom = dpPerUMol + (dPsatdT - pActual / tClamped) * dTPerUMol;
        float eqUMol = denom > 1e-12f
            ? math.abs(dP) / denom
            : math.abs(dP) / math.max(dpPerUMol, 1e-12f);
        eqUMol = math.min(eqUMol, MaxPhaseDeltaTPerTick / math.max(dTPerUMol, 1e-20f));

        long transfer = 0;

        if (dP > 0f)
        {
          // Supersaturated -> condense toward saturation.
          float rateLimited = (float)gasUMol * CondensationRate * TimeStep;
          transfer = (long)math.min(eqUMol, rateLimited);
          transfer = math.clamp(transfer, 0L, gasUMol);
          if (transfer == 0) continue;

          GasUMoles[dataIdx] = gasUMol - transfer;
          if (CondensedHeatCapacity.IsCreated)
            CondensedHeatCapacity[simIdx] += math.max(1e-6f, transfer * 1e-6f * cLiquid);
          if (overSolid) SolidUMoles[dataIdx] = solidMol + transfer;
          else LiquidUMoles[dataIdx] = liquidMol + transfer;

          // Exothermic. Exact form of the balance C*U(T) + n_vapor*L_ref = const, with the vapor's
          // capacity becoming the liquid's (see LatentReferenceK) and U the integrated capacity curve.
          double dn = transfer * 1e-6;
          double after = capacity - dC * dn;
          if (after > 1e-6)
          {
            double u = (capacity * (double)AtmosphereCalc.SpecificEnergyK(tempK) + dn * latentRef) / after;
            tempK = AtmosphereCalc.TemperatureFromSpecificEnergyK((float)u);
            capacity = (float)after;
          }
        }
        else if (dP < 0f && condensedMol > 0)
        {
          // Undersaturated with liquid (or, below the melting point, solid) present -> evaporate
          // (sublime) toward saturation.
          float rateLimited = (float)condensedMol * EvaporationRate * TimeStep;
          transfer = (long)math.min(eqUMol, rateLimited);
          transfer = math.clamp(transfer, 0L, condensedMol);
          if (transfer == 0) continue;

          GasUMoles[dataIdx] = gasUMol + transfer;
          if (overSolid) SolidUMoles[dataIdx] = solidMol - transfer;
          else LiquidUMoles[dataIdx] = liquidMol - transfer;

          // Endothermic; the mirror image of condensation above.
          double dn = transfer * 1e-6;
          double after = capacity + dC * dn;
          if (after > 1e-6)
          {
            double u = (capacity * (double)AtmosphereCalc.SpecificEnergyK(tempK) - dn * latentRef) / after;
            tempK = AtmosphereCalc.TemperatureFromSpecificEnergyK((float)u);
            capacity = (float)after;
          }
        }
      }

      TemperatureK[simIdx] = math.max(1f, tempK);
    }
  }
}
