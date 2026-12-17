using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.Logging;
using SolarWeb.Pneuma.Metabolism;

namespace SolarWeb.Pneuma.Jobs.Metabolism
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct Breathe : IJobParallelFor
  {
    public float TimeStep;
    public MetabolismProperties Props;
    public int GasCount;
    public int BlockSize;
    public int Count;
    public int RegionStride;
    public int SentinelRegionIndex;

    [ReadOnly] public NativeArray<int> WorldIndices;
    [ReadOnly] public NativeArray<int> WorldToRegionIndex;
    [ReadOnly] public NativeArray<float> LungEfficiencies;

    [ReadOnly] public NativeArray<long> RegionUMoles;
    [ReadOnly] public NativeArray<long> RegionTotalUMoles;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;

    [NativeDisableParallelForRestriction] public NativeArray<long> InternalStorage;
    [NativeDisableParallelForRestriction] public NativeArray<long> EntityLungNetFlux;

    [ReadOnly] public NativeArray<bool> HasExternalSupply;
    [ReadOnly] public NativeArray<long> ExternalLungSupply;
    [NativeDisableParallelForRestriction] public NativeArray<long> ExternalNetConsumed;

    // ── Breathing under liquid (optional: unassigned means everyone breathes air) ──────────
    /// <summary>[entityIdx] BreathingModes value. See MetabolismBatch.BreathingMode.</summary>
    [ReadOnly] public NativeArray<byte> BreathingMode;
    /// <summary>Region liquid (gas-major, like RegionUMoles): what gills ventilate.</summary>
    [ReadOnly] public NativeArray<long> RegionLiquidUMoles;
    /// <summary>Per gas, µmol of the covering liquid in one sentinel cell (submerged outdoors).</summary>
    [ReadOnly] public NativeArray<long> SentinelLiquidUMoles;
    /// <summary>Per gas, Henry solubility (mol/kg/atm); 0 for a species that does not dissolve as a gas.</summary>
    [ReadOnly] public NativeArray<float> HenrySolubility;
    /// <summary>Per gas, solid solubility (mol/kg); nonzero marks a dissolved solid, not solvent.</summary>
    [ReadOnly] public NativeArray<float> Solubility;
    [ReadOnly] public NativeArray<float> MolarMass;

    private bool CanBreatheWater => BreathingMode.IsCreated && HenrySolubility.IsCreated && MolarMass.IsCreated
                                    && Solubility.IsCreated && (RegionLiquidUMoles.IsCreated || SentinelLiquidUMoles.IsCreated);

    private long LiquidAt(int g, int rIdx)
    {
      if (rIdx == SentinelRegionIndex)
        return SentinelLiquidUMoles.IsCreated ? SentinelLiquidUMoles[g] : 0L;
      return RegionLiquidUMoles.IsCreated ? RegionLiquidUMoles[g * RegionStride + rIdx] : 0L;
    }

    /// <summary>Mass (kg) of solvent in a region's liquid: everything that is neither a dissolved gas nor a dissolved solid.</summary>
    private double SolventKg(int rIdx)
    {
      double kg = 0;
      for (int g = 0; g < GasCount; g++)
      {
        if (HenrySolubility[g] > 0f || Solubility[g] > 0f) continue;
        long n = LiquidAt(g, rIdx);
        if (n > 0) kg += n * 1e-6 * MolarMass[g] * 1e-3;
      }
      return kg;
    }

    /// <summary>
    /// Partial pressure (kPa) a dissolved gas would hold over the liquid: its molality over its Henry
    /// solubility (which GasRegistry stores per kPa). What a gill "sees", in the same terms a lung
    /// sees a gas mix.
    /// </summary>
    private double DissolvedPartialKpa(int g, int rIdx, double solventKg)
    {
      float h = HenrySolubility[g];
      if (h <= 0f || solventKg <= 0) return 0;
      long n = LiquidAt(g, rIdx);
      return n > 0 ? (n * 1e-6 / solventKg) / h : 0;
    }

    public unsafe void Execute(int blockIdx)
    {
      int entityBase = blockIdx * BlockSize;
      int blockBase = blockIdx * GasCount * BlockSize;

      // Per-lane scratch — true stack allocation, zero atomic/safety overhead
      int* regIdx = stackalloc int[BlockSize];
      bool* isSentinel = stackalloc bool[BlockSize];
      bool* useExternal = stackalloc bool[BlockSize];
      long* totalAtmoMoles = stackalloc long[BlockSize];
      float* pressureMult = stackalloc float[BlockSize];
      long* ventilateAmt = stackalloc long[BlockSize];
      long* totalLungMoles = stackalloc long[BlockSize];
      long* targetMoles = stackalloc long[BlockSize];
      float* invTotalAtmo = stackalloc float[BlockSize];
      float* invTotalLung = stackalloc float[BlockSize];
      byte* mode = stackalloc byte[BlockSize];
      double* solventKg = stackalloc double[BlockSize];
      bool waterCapable = CanBreatheWater;

      // totalLungMoles is an accumulator — must be zeroed before Phase 2.
      // All other arrays are fully written in Phase 1 before being read.
      for (int l = 0; l < BlockSize; l++) totalLungMoles[l] = 0;

      // ── Phase 1: Per-lane scalar setup (scatter reads, not vectorizable) ────────
      for (int lane = 0; lane < BlockSize; lane++)
      {
        int e = entityBase + lane;
        if (e >= Count)
        {
          regIdx[lane] = SentinelRegionIndex;
          isSentinel[lane] = true;
          continue;
        }

        int worldIdx = WorldIndices[e];
        int rIdx = (worldIdx >= 0 && worldIdx < WorldToRegionIndex.Length)
            ? WorldToRegionIndex[worldIdx] : -1;
        if (rIdx < 0) rIdx = SentinelRegionIndex;

        regIdx[lane] = rIdx;
        isSentinel[lane] = (rIdx == SentinelRegionIndex);
        useExternal[lane] = HasExternalSupply[e];
        mode[lane] = BreathingMode.IsCreated ? BreathingMode[e] : BreathingModes.Air;
        // A sealed supply (helmet and tank) works anywhere: it overrides holding breath and gills.
        if (useExternal[lane]) mode[lane] = BreathingModes.Air;
        if (mode[lane] == BreathingModes.Water && !waterCapable) mode[lane] = BreathingModes.BreathHold;
        solventKg[lane] = 0;

        if (mode[lane] == BreathingModes.Water)
        {
          // Gills: the medium is the liquid's dissolved gases, as the partial pressures they hold.
          double solvent = SolventKg(rIdx);
          double totalKpa = 0;
          if (solvent > 0)
            for (int g = 0; g < GasCount; g++) totalKpa += DissolvedPartialKpa(g, rIdx, solvent);
          if (totalKpa <= 0) mode[lane] = BreathingModes.BreathHold; // gills in air, or in a dry room
          else
          {
            solventKg[lane] = solvent;
            totalAtmoMoles[lane] = (long)(totalKpa * 1e6); // a normaliser for the medium's fractions
            // Scaled to one atmosphere, as a lung's medium is. The total was in kPa but read as
            // atm, so gills in sea water breathed at the 10x clamp.
            pressureMult[lane] = math.clamp((float)(totalKpa / 101.325), 0f, 10f);
          }
        }

        if (mode[lane] != BreathingModes.Air)
        {
          if (mode[lane] == BreathingModes.BreathHold)
          {
            totalAtmoMoles[lane] = 0;
            pressureMult[lane] = 0f;
          }
        }
        else if (useExternal[lane])
        {
          long extTotal = 0;
          for (int g = 0; g < GasCount; g++)
            extTotal += ExternalLungSupply[blockBase + g * BlockSize + lane];
          totalAtmoMoles[lane] = extTotal;
          pressureMult[lane] = 1.0f;
        }
        else
        {
          totalAtmoMoles[lane] = RegionTotalUMoles[rIdx];
          pressureMult[lane] = math.clamp(RegionPressureKpa[rIdx] / 101.325f, 0f, 10f);
        }

        invTotalAtmo[lane] = totalAtmoMoles[lane] > 1 ? 1.0f / totalAtmoMoles[lane] : 0f;
        ventilateAmt[lane] = mode[lane] == BreathingModes.BreathHold
            ? 0L
            : (long)(Props.VentilationRate * TimeStep * LungEfficiencies[e]);
      }

      // ── Phase 2: Accumulate totalLungMoles per lane (contiguous — Burst SIMD) ──
      for (int g = 0; g < GasCount; g++)
      {
        int gasBase = blockBase + g * BlockSize;
        for (int lane = 0; lane < BlockSize; lane++)
          totalLungMoles[lane] += InternalStorage[gasBase + lane];
      }

      // ── Phase 3: Per-lane scalar calcs ───────────────────────────────────────────
      for (int lane = 0; lane < BlockSize; lane++)
      {
        if (entityBase + lane >= Count) continue;
        invTotalLung[lane] = totalLungMoles[lane] > 0 ? 1.0f / totalLungMoles[lane] : 0f;
        targetMoles[lane] = (long)(Props.LungCapacityUMol * pressureMult[lane]);
      }

      // ── Phase 4: Per-gas ventilation + direct lung update (inner loop SIMD) ─────
      for (int g = 0; g < GasCount; g++)
      {
        int gasBase = blockBase + g * BlockSize;

        for (int lane = 0; lane < BlockSize; lane++)
        {
          int e = entityBase + lane;
          if (e >= Count)
          {
            EntityLungNetFlux[gasBase + lane] = 0;
            continue;
          }

          if (mode[lane] == BreathingModes.BreathHold)
          {
            // Nothing in, nothing out: the lungs keep what they hold for the blood to use up.
            EntityLungNetFlux[gasBase + lane] = 0;
            continue;
          }

          bool gills = mode[lane] == BreathingModes.Water;
          long atmoMolesForGas = useExternal[lane]
              ? ExternalLungSupply[gasBase + lane]
              : gills
                  ? (long)(DissolvedPartialKpa(g, regIdx[lane], solventKg[lane]) * 1e6)
                  : RegionUMoles[g * RegionStride + regIdx[lane]];

          float atmoFrac = atmoMolesForGas * invTotalAtmo[lane];

          if (useExternal[lane] && atmoMolesForGas == 0)
          {
            // Waste gas with no external supply — vent scrubbed gas to room
            long scrubbed = InternalStorage[gasBase + lane];
            InternalStorage[gasBase + lane] = 0;
            EntityLungNetFlux[gasBase + lane] = scrubbed; // positive = exhale to region
            ExternalNetConsumed[gasBase + lane] = 0;
            continue;
          }

          long lungAmt = InternalStorage[gasBase + lane];
          long exhaustAmt = math.min(
              (long)(ventilateAmt[lane] * (lungAmt * invTotalLung[lane])),
              lungAmt);
          long fillGap = math.max(0L, targetMoles[lane] - totalLungMoles[lane]);
          long gapFillAmt = (long)(fillGap * atmoFrac);
          long inhaleAmt = (long)(ventilateAmt[lane] * atmoFrac) + gapFillAmt;
          // Gills can only take what is actually dissolved in a finite body of liquid.
          if (gills && !isSentinel[lane])
            inhaleAmt = math.min(inhaleAmt, LiquidAt(g, regIdx[lane]) + exhaustAmt);

          long netToAtmosphere = exhaustAmt - inhaleAmt;

          if (useExternal[lane])
          {
            InternalStorage[gasBase + lane] = math.max(0L, lungAmt - netToAtmosphere);
            ExternalNetConsumed[gasBase + lane] = inhaleAmt - exhaustAmt;
            EntityLungNetFlux[gasBase + lane] = 0; // no region exchange
          }
          else if (isSentinel[lane])
          {
            InternalStorage[gasBase + lane] = math.max(0L, lungAmt - netToAtmosphere);
            EntityLungNetFlux[gasBase + lane] = 0; // discard (infinite outdoors)
          }
          else
          {
            // Direct update — no exchanger lag
            InternalStorage[gasBase + lane] -= netToAtmosphere;
            EntityLungNetFlux[gasBase + lane] = netToAtmosphere;
          }
        }
      }
    }
  }
}
