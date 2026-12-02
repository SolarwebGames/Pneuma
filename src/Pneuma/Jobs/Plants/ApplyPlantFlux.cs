using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Plants
{
  /// <summary>
  /// Drains PlantNetFlux (staged by AccumulatePlantFlux) into RegionUMoles, the same way
  /// ApplyLungFlux drains EntityLungNetFlux for pawn respiration.
  ///
  /// Plants run in Phase 3, after the transport window has closed, so they cannot stage into
  /// PendinguMolesDelta and cannot use RegionNetFlux — that buffer is report-only and is
  /// overwritten by ApplyConservativeRegionFlux earlier in the tick.
  ///
  /// PlantNetFlux is deliberately left intact rather than zeroed as it drains, so it survives to
  /// the end of the tick as the readable "what plants did" term for GasReadout and
  /// AtmosphereMassAudit. Folding it into RegionNetFlux instead would have made the audit's
  /// transport-versus-everything-else split report photosynthesis as diffusion. AtmosphereManager
  /// clears it at the top of the next tick alongside RegionNetFlux.
  ///
  /// Parallel over gasId: each thread owns the disjoint slice [gasId * RegionStride ..
  /// gasId * RegionStride + RegionStride), so no atomics are needed.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyPlantFlux : IJobParallelFor
  {
    public int RegionStride;
    public int LiveRegionEnd;
    public int SentinelRegionIndex;

    [ReadOnly] public NativeArray<long> PlantNetFlux;

    // The job index is a gas, but the writes land at gasId * RegionStride + r, outside the index
    // the safety system expects. Each thread still owns a disjoint slice, so the restriction is
    // waived here exactly as it is on AccumulatePlantFlux.FluxAccumulator.
    [NativeDisableParallelForRestriction] public NativeArray<long> RegionUMoles;

    /// <summary>Liquid per region. Consumption draws on it before the gas, as roots take up water.</summary>
    [NativeDisableParallelForRestriction] public NativeArray<long> RegionLiquidUMoles;

    /// <summary>
    /// Per gas, 1 for transpired outputs (water). Those land as liquid on the leaf region — water at
    /// the leaf surface — and ComputePhaseTransitions evaporates them toward saturation, charging the
    /// latent heat to the room. Emitting them straight into the gas skipped that charge, and once the
    /// air saturated the condensing surplus released latent heat that had never been paid: a sealed
    /// greenhouse heated by ~44 kJ per mole transpired (22 C to 46 C in a day). Optional.
    /// </summary>
    [ReadOnly] public NativeArray<byte> TranspiredGasMask;

    public void Execute(int gasId)
    {
      int baseIdx = gasId * RegionStride;
      int end = LiveRegionEnd > 0 ? math.min(LiveRegionEnd, RegionStride) : RegionStride;

      for (int r = 0; r < end; r++)
      {
        // The sentinel is the open outdoor boundary with no balance sheet. Outdoor plants
        // breathe against an infinite reservoir, so their flux is discarded rather than
        // accumulated, matching how Breathe handles sentinel-region pawns.
        if (r == SentinelRegionIndex) continue;

        int idx = baseIdx + r;
        long flux = PlantNetFlux[idx];
        if (flux == 0) continue;

        if (flux < 0 && RegionLiquidUMoles.IsCreated)
        {
          long liquid = RegionLiquidUMoles[idx];
          long take = math.min(liquid, -flux);
          RegionLiquidUMoles[idx] = liquid - take;
          flux += take;
        }

        if (flux > 0 && RegionLiquidUMoles.IsCreated && TranspiredGasMask.IsCreated
            && gasId < TranspiredGasMask.Length && TranspiredGasMask[gasId] != 0)
        {
          RegionLiquidUMoles[idx] += flux;
          continue;
        }

        RegionUMoles[idx] = math.max(0, RegionUMoles[idx] + flux);
      }
    }
  }
}
