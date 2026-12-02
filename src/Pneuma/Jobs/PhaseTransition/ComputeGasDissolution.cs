using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.PhaseTransition
{
  /// <summary>
  /// Computes Henry's law gas dissolution and outgassing between <see cref="GasUMoles"/> and
  /// <see cref="LiquidUMoles"/> for gases with <see cref="HenrySolubility"/> &gt; 0.
  ///
  /// Equilibrium dissolved concentration is proportional to the gas's partial pressure and the
  /// region's solvent mass: C_eq = H * P_gas * m_solvent. Without a solvent the gas's liquid is the
  /// pure condensed substance, left to ComputePhaseTransitions (which boils it off above its boiling
  /// point, as when the water around dissolved ammonia is removed at room temperature).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeGasDissolution : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> PressureKpa;

    [ReadOnly] public NativeArray<float> Solubility;      // [gas] solid solute mol/kg; > 0 excluded from solvent
    [ReadOnly] public NativeArray<float> HenrySolubility; // [gas] mol / (kg solvent · kPa)
    [ReadOnly] public NativeArray<float> MolarMass;       // [gas] g/mol

    public NativeArray<long> GasUMoles;    // [gasId * RegionStride + regionIdx]
    public NativeArray<long> LiquidUMoles; // [gasId * RegionStride + regionIdx]

    public int GasCount;
    public int RegionStride;
    public int SentinelIndex;
    public float TimeStep;
    public float DissolutionRate; // [s^-1]

    public void Execute(int index)
    {
      int simIdx = ActiveRegionIndices[index];
      if (simIdx == SentinelIndex) return;

      double solventKg = 0;
      for (int g = 0; g < GasCount; g++)
      {
        if (Solubility[g] > 0f || HenrySolubility[g] > 0f) continue;
        long l = LiquidUMoles[(g * RegionStride) + simIdx];
        if (l > 0) solventKg += l * 1e-9 * MolarMass[g];
      }

      long totalGasUMol = math.max(0L, TotalUMoles[simIdx]);
      float pressureKpa = math.max(0f, PressureKpa[simIdx]);
      float rateFrac = math.saturate(DissolutionRate * TimeStep);
      if (rateFrac <= 0f) return;

      for (int g = 0; g < GasCount; g++)
      {
        float henry = HenrySolubility[g];
        if (henry <= 0f) continue;

        int idx = (g * RegionStride) + simIdx;
        long gasUMol = GasUMoles[idx];
        long dissolvedUMol = LiquidUMoles[idx];

        // No solvent: the gas's liquid phase is the pure condensed substance (liquid ammonia in a
        // cold canister), not a solution. Henry's law has nothing to say about it; boiling and
        // condensation (ComputePhaseTransitions, which only defers to this job while a solvent is
        // present) govern it. Forcing it out here boiled pure liquid NH3 well below -33 C.
        if (solventKg <= 1e-9) continue;

        // Partition the gas between the phases rather than chasing C_eq = H * P * m alone.
        // The dissolved equilibrium is linear in this gas's own moles: P_gas = n_gas * (P / n_total),
        // so C_eq = K * n_gas with K = H * m * (P / n_total). Conserving N = n_gas + n_dissolved,
        // the two-phase equilibrium is n_dissolved* = N * K / (1 + K). Relaxing toward that is
        // stable at any step; relaxing toward H * P * m with the current gas instead overshoots
        // whenever the solvent can hold far more than the head space (K >> 1, e.g. NH3 over a
        // full tank of water), emptying the gas phase one tick and flooding it the next.
        long totalUMol = gasUMol + dissolvedUMol;
        if (totalUMol <= 0) continue;

        long targetDissolved;
        if (totalGasUMol > 0 && pressureKpa > 0f)
        {
          double k = henry * solventKg * 1e6 * (pressureKpa / (double)totalGasUMol);
          targetDissolved = (long)(totalUMol * (k / (1.0 + k)));
        }
        else
        {
          // No gas phase to read a pressure from: let dissolved gas start coming out of solution
          // so the next step has a partial pressure to partition against.
          targetDissolved = 0;
        }

        long delta = targetDissolved - dissolvedUMol;
        if (delta == 0) continue;
        long move = (long)System.Math.Ceiling(math.abs(delta) * (double)rateFrac);
        move = math.min(move, math.abs(delta));
        if (delta > 0)
        {
          move = math.min(move, gasUMol);
          GasUMoles[idx] = gasUMol - move;
          LiquidUMoles[idx] = dissolvedUMol + move;
        }
        else
        {
          move = math.min(move, dissolvedUMol);
          LiquidUMoles[idx] = dissolvedUMol - move;
          GasUMoles[idx] = gasUMol + move;
        }
      }
    }
  }
}
