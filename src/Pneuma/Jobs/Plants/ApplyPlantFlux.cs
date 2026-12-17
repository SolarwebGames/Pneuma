using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.MathA;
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
    private const float R_Constant = 8.314462618f;
    private const float Ln10 = 2.302585093f;
    private const float LatentReferenceK = 298.15f;
    /// <summary>[gas] Temperature at which the latent heat is B·R·ln10; optional (298.15 K).</summary>
    [ReadOnly] public NativeArray<float> VaporLatentReferenceK;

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
    /// the leaf surface — and ComputePhaseTransitions evaporates them toward saturation. When the
    /// optional thermal/Antoine buffers below are bound, the radiant light energy driving lit
    /// transpiration is credited up to the saturation deficit so undersaturated greenhouses do not
    /// suffer uncompensated evaporative cooling, while saturated sealed rooms receive 0 J and cannot
    /// runaway-heat.
    /// </summary>
    [ReadOnly] public NativeArray<byte> TranspiredGasMask;

    // Optional thermal + Antoine buffers for crediting absorbed light energy on undersaturated transpiration.
    [NativeDisableParallelForRestriction] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    [ReadOnly] public NativeArray<float> AntoineA;
    [ReadOnly] public NativeArray<float> AntoineB;
    [ReadOnly] public NativeArray<float> AntoineC;
    [ReadOnly] public NativeArray<float> MolarHeatCapacityCv;
    [ReadOnly] public NativeArray<float> CondensedMolarHeatCapacity;

    public void Execute(int gasId)
    {
      int baseIdx = gasId * RegionStride;
      int end = LiveRegionEnd > 0 ? math.min(LiveRegionEnd, RegionStride) : RegionStride;
      bool canCreditTranspirationLight =
          TemperatureK.IsCreated && TotalUMoles.IsCreated && PressureKpa.IsCreated
          && RegionVolumes.IsCreated && MixtureMolarCp.IsCreated
          && AntoineA.IsCreated && AntoineB.IsCreated && AntoineC.IsCreated
          && gasId < AntoineA.Length && AntoineA[gasId] != 0f;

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

          if (canCreditTranspirationLight)
          {
            long totalUMol = TotalUMoles[r];
            float pressureKpa = PressureKpa[r];
            if (totalUMol > 0 && pressureKpa > 0f)
            {
              float tempK = TemperatureK[r];
              float tClamped = math.max(tempK, 1f);
              float denomT = AntoineC[gasId] + tClamped;
              if (denomT > 1e-3f)
              {
                float pSatKpa = math.pow(10f, AntoineA[gasId] - AntoineB[gasId] / denomT) * 100f;
                float dpPerUMol = pressureKpa / (float)totalUMol;
                float pActual = (float)RegionUMoles[idx] * dpPerUMol;
                float dP = pSatKpa - pActual;
                if (dP > 0f && dpPerUMol > 1e-12f)
                {
                  float deficitUMol = dP / dpPerUMol;
                  float creditedUMol = math.min((float)flux, deficitUMol);
                  if (creditedUMol > 0f)
                  {
                    float cVapor = MolarHeatCapacityCv.IsCreated ? MolarHeatCapacityCv[gasId] : 0f;
                    float cLiquid = CondensedMolarHeatCapacity.IsCreated ? CondensedMolarHeatCapacity[gasId] : cVapor;
                    float tRef = VaporLatentReferenceK.IsCreated && VaporLatentReferenceK[gasId] > 0f ? VaporLatentReferenceK[gasId] : LatentReferenceK;
                    float latentRef = AntoineB[gasId] * R_Constant * Ln10 + (cLiquid - cVapor) * tRef;
                    float latent = math.max(0.1f * AntoineB[gasId] * R_Constant * Ln10, latentRef + (cVapor - cLiquid) * tClamped);
                    float joules = creditedUMol * 1e-6f * latent;
                    float condensedJK = CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[r] : 0f;
                    ThermalMath.ApplyHeat(ref tempK, (float)totalUMol, RegionVolumes[r], MixtureMolarCp[r], joules, condensedCapacity: condensedJK);
                    TemperatureK[r] = tempK;
                  }
                }
              }
            }
          }
          continue;
        }

        RegionUMoles[idx] = math.max(0, RegionUMoles[idx] + flux);
      }
    }
  }
}
