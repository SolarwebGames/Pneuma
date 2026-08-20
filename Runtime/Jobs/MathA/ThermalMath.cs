using Unity.Mathematics;
using Unity.Burst;

namespace SolarWeb.Pneuma.MathA
{
  [BurstCompile]
  public static class ThermalMath
  {
    /// <summary>
    /// Hard bound on how far a single ApplyHeat invocation may move a region's
    /// temperature (150 K per sim tick = 2250 K/s at 15 Hz — far above any legitimate
    /// combustion transient, but low enough to stop single-tick multi-thousand-kelvin
    /// jumps in near-zero-capacity regions from destabilizing the explicit integration).
    /// </summary>
    public const float MaxDeltaTPerApply = 150f;

    /// <summary>
    /// Pump work caps: source pressure floor (kPa), compression ratio ceiling, and the
    /// hottest source temperature credited for compression work. Real multistage
    /// compressors top out well below 100:1; the previous 0.1 kPa floor let the ratio
    /// reach ~1000:1 against a near-vacuum source, and an already-runaway neighbor
    /// temperature multiplied the work term without bound.
    /// </summary>
    public const float PumpMinSourcePressureKpa = 1f;
    public const float PumpMaxPressureRatio = 100f;
    public const float PumpMaxSourceTempK = 2000f;

    /// <summary>
    /// Calculates the heat capacity (Joules per Kelvin) of a region based on gas mixture,
    /// volume/vacuum floor, and structural/internal mass thermal capacity.
    /// </summary>
    public static float GetRegionThermalCapacity(float totalUMoles, float volume, float mixtureMolarCp, float temperatureK, float structuralCapacity = 0f)
    {
      float moles = totalUMoles / 1_000_000f;
      float airCapacity = mixtureMolarCp * moles;
      float vacuumCapacity = (volume / 2.5f) * 30f;
      float effectiveStructural = math.max(vacuumCapacity, structuralCapacity);
      return (airCapacity + effectiveStructural) * AtmosphereCalc.GetTemperatureCapacityFactor(temperatureK);
    }

    /// <summary>
    /// Computes the maximum equilibrium heat transfer (Joules) between two thermal capacities
    /// across a temperature difference dT = tA - tB in a single explicit timestep.
    /// Returns maxFlux with the same sign as dT (positive means A loses heat to B).
    /// </summary>
    public static float CalculateMaxEquilibriumFlux(float dT, float capA, float capB, bool aIsSentinel, bool bIsSentinel)
    {
      if (aIsSentinel && bIsSentinel) return 0f;
      if (aIsSentinel) return dT * capB;
      if (bIsSentinel) return dT * capA;

      if (capA <= 1e-6f || capB <= 1e-6f) return 0f;
      return dT * (capA * capB) / (capA + capB);
    }

    /// <summary>
    /// Mole count that should set the stability scale for a face, given both endpoints.
    ///
    /// Explicit-integration clamps exist to stop a region overshooting in a single step. Only a
    /// FINITE region can overshoot, so an infinite reservoir must never be the limiter. The
    /// sentinel is credited with exactly one cell of gas — enough to give it the right density,
    /// which is all the flux equations need — but that figure is inventory, not capacity, and
    /// using it as a limit throttles exchange with the outdoors by a factor that swings with
    /// ambient pressure (~10x on a terrestrial map, ~10^5 against vacuum).
    ///
    /// Mirrors the convention <see cref="CalculateMaxEquilibriumFlux"/> already uses on the
    /// thermal side, where the sentinel is likewise treated as unbounded.
    /// </summary>
    public static float LimitingMoles(float nA, float nB, bool aIsSentinel, bool bIsSentinel)
    {
      if (aIsSentinel && bIsSentinel) return 0f;
      if (aIsSentinel) return nB;
      if (bIsSentinel) return nA;
      return math.min(nA, nB);
    }

    /// <summary>
    /// Micromoles the destination can still absorb before reaching <paramref name="targetKpa"/>,
    /// scaled to a safe per-face share. Used where the source is unbounded and therefore cannot
    /// supply the limit itself — the destination's headroom becomes the stability scale instead.
    ///
    /// The 0.25 share makes the approach geometric, so pressure converges on the target without
    /// overshooting however many faces feed the region.
    /// </summary>
    public static float DestinationHeadroomUMoles(float targetKpa, float destKpa, float destInvVolConst,
                                                  float destTemperatureK, float sourceFrac, int destFaceCount)
    {
      float denom = destInvVolConst * destTemperatureK;
      if (denom <= 1e-6f) return 0f;

      float gapKpa = targetKpa - destKpa;
      if (gapKpa <= 0f) return 0f;

      float uMolesToTarget = (gapKpa * 1000f / denom) * 1_000_000f;
      return (uMolesToTarget * 0.25f * sourceFrac) / math.max(1, destFaceCount);
    }

    /// <summary>
    /// Clamps a heat flux (Joules) so it does not exceed the equilibrium flux maxFlux.
    /// </summary>
    public static float ClampToEquilibriumFlux(float flux, float maxFlux)
    {
      if (math.abs(flux) > math.abs(maxFlux))
      {
        return maxFlux;
      }
      return flux;
    }

    /// <summary>
    /// Calculates the heat capacity of a region based on gas mixture and vacuum floor,
    /// then applies energy flux (Joules) to update the temperature.
    /// Used by both static (ApplyRegionThermalFlux) and dynamic (ApplyDynamicThermalFlux) jobs.
    /// </summary>
    /// <param name="arrivingUMoles">
    /// Moles that flowed into the region this tick and are not yet reflected in
    /// <paramref name="totalUMoles"/> (which is a pre-tick snapshot). Advected heat must be
    /// divided by the capacity of the gas that ends up in the region, not the gas that was
    /// there before — otherwise the update is a perturbation rather than a mixture and
    /// overshoots by roughly the ratio of arriving to resident moles. That error is unbounded
    /// as the resident count approaches zero, which is exactly the case of outside air rushing
    /// into a depressurized room.
    /// </param>
    public static void ApplyHeat(ref float temperatureK, float totalUMoles, float volume, float mixtureMolarCp, float joules, float structuralCapacity = 0f, float arrivingUMoles = 0f)
    {
      float capacity = GetRegionThermalCapacity(totalUMoles + arrivingUMoles, volume, mixtureMolarCp, temperatureK, structuralCapacity);

      if (capacity > 1e-6f)
      {
        float deltaT = math.clamp(joules / capacity, -MaxDeltaTPerApply, MaxDeltaTPerApply);
        temperatureK = math.max(1f, temperatureK + deltaT);
      }
    }

    /// <summary>
    /// Calculates the adiabatic compression work (Joules) performed by a pump.
    /// </summary>
    public static float CalculatePumpWorkJ(float pDest, float pSrc, float tSrc, float inflowUMoles, float pumpRate, float timeStep, float maxPumpPressure)
    {
      if (pumpRate <= 0f || maxPumpPressure <= 0f || inflowUMoles <= 1e-9f) return 0f;

      float deltaP = pDest - pSrc;

      if (maxPumpPressure > 0f)
      {
        float backPressure = math.max(0f, deltaP);
        float pumpScale = math.max(0f, 1f - backPressure / maxPumpPressure);
        pumpRate *= pumpScale;
      }

      // Compression work only applies when pumping uphill (pDest > pSrc): the ratio is
      // floored at exactly 1 so level or downhill pumping generates zero heat. A higher
      // floor (formerly 1.05) charged ln(1.05) per mole on every pumped mole, which made
      // any continuously circulating loop a perpetual heater even at pressure equilibrium.
      // The source-pressure floor avoids log(infinity) when pumping from a vacuum, and
      // the ratio/temperature ceilings bound the work at ~11 kJ/mol even when the source
      // region is near-vacuum or its temperature has been driven unphysically high.
      float pRatio = math.clamp(pDest / math.max(PumpMinSourcePressureKpa, pSrc), 1f, PumpMaxPressureRatio);
      float workPerMole = 8.314f * math.clamp(tSrc, 1f, PumpMaxSourceTempK) * math.log(pRatio);

      float actualPumpUMoles = math.min(pumpRate * timeStep, inflowUMoles);
      return actualPumpUMoles * 1e-6f * workPerMole;
    }

    /// <summary>
    /// Buoyant plume length scale (m) and the fraction of an ideal plume that actually crosses a
    /// cell boundary and stays on the far side. A free plume overstates cell-to-cell exchange
    /// badly — most of the circulation recirculates within the cell it started in — so the
    /// efficiency is the knob that sets how fast heat spreads through a room.
    /// </summary>
    public const float ConvectionLengthScaleM = 1f;
    public const float ConvectiveMixingEfficiency = 0.02f;
    public const float GravityMS2 = 9.81f;

    /// <summary>
    /// Effective face-normal exchange speed (m/s) of nominally still indoor air.
    ///
    /// The buoyant plume term below is driven entirely by dT, so at uniform temperature it is
    /// exactly zero and a settled room mixes only by molecular diffusion — which takes days.
    /// Real indoor air is never quiescent: occupants, machinery and sub-region thermal structure
    /// keep it moving at ~0.1 m/s with no measurable room-scale gradient, and the well-mixed
    /// region model has no way to represent that. This is the floor that stands in for it.
    ///
    /// This is counterflow: equal mass crosses each way, so it moves composition and heat but no
    /// net mass and no pressure. Because it rides the gradient it is self-terminating — at
    /// equilibrium it is exactly zero — which is what keeps regions able to reach an inactive
    /// state. A persistent velocity field would not have that property.
    ///
    /// Calibration: for two equal adjacent regions the composition difference decays as
    /// exp(-2Qt/V), so the e-folding time is tau = V / (2 * v * A * openness). 0.014 m/s targets
    /// tau ~= 2 real minutes for a 25 m^3 region across a 3-cell-pair open face (7.5 m^2: cells
    /// are 1 m wide and 2.5 m tall, so a vertical cell-to-cell face is 2.5 m^2). Scales inversely
    /// and linearly with tau, so a measured tau 2x too slow means halving this.
    ///
    /// At this value the term sits at ~0.7% of the gradEquilLimit clamp in
    /// ComputeRegionGasDiffusion, so it converges geometrically with no risk of gradient reversal.
    /// </summary>
    public const float EddyExchangeVelocityMS = 0.014f;

    /// <summary>
    /// Per-area gas permeability treated as fully open air, used to normalize a face's
    /// permeability into a 0..1 openness factor. Without this normalization the convective term
    /// scales with surface area alone and a closed door convects exactly like an open doorway.
    ///
    /// Set from the build path: FaceScanner.CreateFinalFace gives a fully open horizontal face
    /// 1/(totalGasR * flowArea) = 1/(1 * 2.5) = 0.4, which FaceAggregator then sums as
    /// perm * area = 1.0 over a 2.5 m^2 face, i.e. a ratio of 0.4.
    ///
    /// The dirty-recompute path disagrees: RecomputeDirtyFaceMetrics' series/parallel walk gives
    /// the same face 1/0.4 = 2.5 over that area, a ratio of 1.0 — 2.5x higher. That inconsistency
    /// predates this code. Normalizing against the *lower* (build) value means the recompute path
    /// merely saturates instead of overshooting, so a face's openness does not jump 2.5x the first
    /// time something marks it dirty. Doors land at 0.005-0.025 either way.
    /// </summary>
    public const float OpenAirPermeabilityPerArea = 0.4f;

    /// <summary>
    /// Temperature gradients below this are treated as exact equilibrium and produce zero flux.
    ///
    /// ComputeFaceThermalFlux writes one scalar per face, and ApplyRegionThermalFlux books it
    /// symmetrically, so zeroing it below a threshold conserves energy exactly. That is what makes
    /// a deadband safe HERE and unsafe on the gas path: gas flux is per-species and is mass-neutral
    /// only as a sum over species, so a per-species deadband breaks the cancellation and invents a
    /// net mass flux. See the comment in ComputeRegionGasDiffusion.Execute — an earlier version of
    /// this change carried a CompositionDeadbandFrac and silently drained rooms into the sentinel.
    ///
    /// Sits 50x below TemperatureDirtyThreshold in SyncAndPrecomputeRegions, so it cannot mask a
    /// gradient large enough to matter, while still letting a settled face stop trickling heat and
    /// allowing both endpoints to reach an inactive state.
    /// </summary>
    public const float ThermalDeadbandK = 0.01f;

    /// <summary>
    /// Normalizes a face's aggregated gas permeability into a 0..1 openness factor.
    ///
    /// permeability / area recovers the effective per-area permeability in the same units as the
    /// XML FaceGasPermeability value: ~1.0 for open air, ~0.01 for a door. Both face-metric build
    /// paths agree on that scale for a fully open horizontal face — FaceAggregator sums
    /// perm*area = 1.0*2.5 over a 2.5 m^2 face, and RecomputeDirtyFaceMetrics' series/parallel
    /// walk yields 1/0.4 = 2.5 over the same area — so the ratio is 1.0 either way. The saturate
    /// guards specialized faces (vents, pipes) whose flow area is set independently.
    /// </summary>
    public static float CalculateFaceOpenness(float gasPermeability, float surfaceArea)
    {
      if (surfaceArea <= 1e-6f || gasPermeability <= 0f) return 0f;
      return math.saturate((gasPermeability / surfaceArea) / OpenAirPermeabilityPerArea);
    }

    /// <summary>
    /// Rate (µmol/s) at which convection swaps gas across a face: warm gas crosses one way and is
    /// replaced by an equal amount of cold gas coming back, so there is no net mass transfer but a
    /// large heat and composition transfer.
    ///
    /// This is the dominant heat path in a real room and the sim had none of it. Molecular
    /// conduction in air is ~0.065 W/m/K, which over a single cell face works out to roughly
    /// 0.16 W/K — three orders below what a heater puts out, which is why heat piled up in the
    /// source cell instead of spreading.
    ///
    /// The rate follows the buoyant plume velocity sqrt(2 g (dT/T) L) riding on top of the ambient
    /// eddy floor <see cref="EddyExchangeVelocityMS"/>, carried by the warm side's gas density, so
    /// it falls to nothing in vacuum exactly as convection must. A fan contributes
    /// <paramref name="forcedUMolesPerSecond"/> and takes over when it exceeds buoyancy, which is
    /// what makes forced-air heaters spread heat before any gradient has built up.
    /// </summary>
    /// <param name="openness">
    /// 0..1 from <see cref="CalculateFaceOpenness"/>. Circulation scales with how open the face
    /// actually is, not just its area — without this a closed door mixes like an open doorway,
    /// because permeability never entered this calculation at all.
    /// </param>
    public static float CalculateConvectiveExchangeUMoles(float tA, float tB, float surfaceArea,
                                                          float hotUMoles, float hotVolume,
                                                          float forcedUMolesPerSecond,
                                                          float openness)
    {
      float density = (hotVolume > 1e-6f) ? hotUMoles / hotVolume : 0f; // µmol/m^3
      if (density <= 0f || surfaceArea <= 0f || openness <= 0f) return 0f;

      float dT = math.abs(tA - tB);
      float tAvg = math.max(1f, (tA + tB) * 0.5f);

      // Efficiency discounts the plume only — it represents how much of a free plume actually
      // crosses the boundary and stays across, which is meaningless for ambient turbulence.
      float vBuoy = ConvectiveMixingEfficiency
                  * math.sqrt(2f * GravityMS2 * (dT / tAvg) * ConvectionLengthScaleM);

      // Quadrature rather than max(): continuous through dT = 0 (no derivative kink to ring on),
      // and a buoyant plume genuinely rides on top of ambient stirring instead of replacing it.
      float v = math.sqrt(vBuoy * vBuoy + EddyExchangeVelocityMS * EddyExchangeVelocityMS);

      float natural = v * surfaceArea * openness * density;
      return math.max(natural, math.max(0f, forcedUMolesPerSecond));
    }

    /// <summary>
    /// Calculates the advective heat flux (Joules) from gas mass transport.
    /// </summary>
    public static float CalculateAdvectiveJoules(float inflowHeatCapFlux, float tNeighbor, float tSelf)
    {
      if (inflowHeatCapFlux <= 0f) return 0f;
      return inflowHeatCapFlux * 1e-6f * (tNeighbor - tSelf);
    }

    /// <summary>
    /// Adiabatic expansion cooling (Joules, always negative) for gas remaining in a region after
    /// some of it has left. Mass leaving at uniform temperature carries no net enthalpy, so
    /// without this a room venting to vacuum would keep its temperature exactly; in reality the
    /// remaining gas expands into the vacated volume and chills.
    ///
    /// Uses T2/T1 = (n2/n1)^(gamma-1), with gamma-1 = R/(Cp-R) from the mixture Cp. The result is
    /// expressed against the gas-only capacity so that ApplyHeat damps it against structural mass,
    /// which is the physical behaviour: the gas cools fast, the walls resist.
    /// </summary>
    public static float CalculateExpansionCoolingJoules(float outflowUMoles, float totalUMoles, float temperatureK, float mixtureMolarCp)
    {
      if (outflowUMoles <= 0f || totalUMoles <= 0f) return 0f;

      float cv = mixtureMolarCp - 8.314f;
      if (cv <= 1e-6f) return 0f;

      float remaining = totalUMoles - outflowUMoles;
      if (remaining <= 0f) return 0f;

      // Clamp the compression ratio so a region emptying almost completely in one tick cannot
      // drive pow() toward zero and produce an unbounded temperature drop.
      float ratio = math.clamp(remaining / totalUMoles, 0.5f, 1f);
      float gammaMinusOne = 8.314f / cv;

      float deltaT = temperatureK * (math.pow(ratio, gammaMinusOne) - 1f);

      float gasCapacity = mixtureMolarCp * (remaining / 1_000_000f);
      return deltaT * gasCapacity;
    }
  }
}
