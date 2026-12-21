using Unity.Mathematics;
using SolarWeb.Pneuma.Compiler;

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
    /// Heat capacity floor (J/K) credited to a region's gas node per standard cell of volume. About 2%
    /// of what a cell of air at one atmosphere holds, so it is invisible while gas is present and only
    /// guards the division when a region is close to vacuum.
    /// </summary>
    public const float VacuumCapacityPerCellJK = 30f;

    /// <summary>
    /// Heat capacity (Joules per Kelvin) of a region's GAS node: the gas mixture plus the small
    /// per-volume floor above.
    ///
    /// A region is a RIGID control volume — rooms never change size — so the gas holding its own
    /// energy does so at constant volume, and the capacity is Cv. Cp remains correct for gas
    /// *crossing* a face (see <see cref="CalculateAdvectiveJoules"/>): that is transported enthalpy,
    /// a different quantity, and pairing Cp on the streams against Cv here is what makes the balance
    /// conserve energy exactly. See <see cref="CalculateFlowWorkJoules"/> for the full statement.
    ///
    /// Callers pass mixture Cp because that is what the physics buffer stores; the conversion belongs
    /// here. Cv = Cp - R is exact rather than approximate — GasPhysicsAnalyzer derives Cv from
    /// degrees of freedom and then defines Cp as Cv + R for every gas, so no gas in the registry can
    /// disagree.
    ///
    /// Structure is deliberately NOT included. A region's shell and internal mass are separate nodes
    /// with their own temperatures and reach the gas only through the surface films in
    /// ComputeStructureAndMassGasThermalExchange. This once added their capacity here as well, which
    /// counted every room's structure twice and made its air answer heaters, vents and leaks as
    /// sluggishly as solid walls. Use <see cref="GetStructureThermalCapacity"/> for those nodes.
    ///
    /// Liquid and solid held in the region DO belong here: the model keeps them at the gas node's
    /// temperature, so they must take their share of any heat it receives. Pass their capacity as
    /// <paramref name="condensedCapacity"/> (RegionPhysicsBuffer.CondensedHeatCapacity). Without it
    /// a tank's water pool had no thermal mass at all: evaporating 2 mol out of a 10,000 mol pool
    /// chilled the gas above it by 15 K, where the real pool (~750 kJ/K) would barely move.
    /// </summary>
    public static float GetRegionThermalCapacity(float totalUMoles, float volume, float mixtureMolarCp, float temperatureK,
                                                 float condensedCapacity = 0f)
    {
      return GetRegionBaseThermalCapacity(totalUMoles, volume, mixtureMolarCp, condensedCapacity)
             * AtmosphereCalc.GetTemperatureCapacityFactor(temperatureK);
    }

    /// <summary>
    /// The gas node's capacity (J/K) before the high-temperature factor: what
    /// <see cref="GetRegionThermalCapacity"/> returns at or below 100 °C. Energy is stored as this
    /// times <see cref="AtmosphereCalc.SpecificEnergyK"/>; heat is applied with <see cref="AddEnergy"/>.
    /// <see cref="GetRegionThermalCapacity"/> is the slope of that curve at one temperature, fit only for
    /// estimating step limits.
    /// </summary>
    public static float GetRegionBaseThermalCapacity(float totalUMoles, float volume, float mixtureMolarCp, float condensedCapacity = 0f)
    {
      float moles = totalUMoles / 1_000_000f;
      // Floor guards a degenerate mixture; it cannot bind on a real gas (monatomic Cv is 12.5).
      float mixtureMolarCv = math.max(1f, mixtureMolarCp - 8.314f);
      float airCapacity = mixtureMolarCv * moles;
      float vacuumCapacity = (volume / 2.5f) * VacuumCapacityPerCellJK;
      return airCapacity + vacuumCapacity + math.max(0f, condensedCapacity);
    }

    /// <summary>
    /// The temperature a node of base capacity <paramref name="baseCapacity"/> (J/K) at
    /// <paramref name="temperatureK"/> reaches after taking <paramref name="joules"/>, along the
    /// integrated capacity curve (<see cref="AtmosphereCalc.SpecificEnergyK"/>). Exact: the node's
    /// energy changes by precisely <paramref name="joules"/> unless the 1 K floor binds. Every heat
    /// application goes through this, so heat moved between two nodes is conserved at any temperature.
    /// </summary>
    public static float AddEnergy(float temperatureK, float baseCapacity, float joules)
    {
      if (baseCapacity <= 1e-6f || joules == 0f) return temperatureK;
      float u = AtmosphereCalc.SpecificEnergyK(temperatureK) + joules / baseCapacity;
      return math.max(1f, AtmosphereCalc.TemperatureFromSpecificEnergyK(u));
    }

    /// <summary>Joules a node of base capacity <paramref name="baseCapacity"/> gains going from <paramref name="fromK"/> to <paramref name="toK"/>.</summary>
    public static float EnergyBetween(float baseCapacity, float fromK, float toK)
    {
      return baseCapacity * (AtmosphereCalc.SpecificEnergyK(toK) - AtmosphereCalc.SpecificEnergyK(fromK));
    }

    /// <summary>
    /// Joules node A must hand node B for the two to reach one temperature, along the integrated curve
    /// (positive when A is the hotter). The exact counterpart of <see cref="CalculateMaxEquilibriumFlux"/>.
    /// </summary>
    public static float EquilibriumJoules(float baseA, float tA, float baseB, float tB)
    {
      if (baseA <= 1e-6f || baseB <= 1e-6f) return 0f;
      float uA = AtmosphereCalc.SpecificEnergyK(tA);
      float uB = AtmosphereCalc.SpecificEnergyK(tB);
      float uEq = (baseA * uA + baseB * uB) / (baseA + baseB);
      return baseA * (uA - uEq);
    }

    /// <summary>
    /// The temperature two bodies settle at when merged, weighted by base capacity (or by moles, for
    /// gas of one mixture). Blending the temperatures themselves conserves energy only below 100 °C.
    /// </summary>
    public static float BlendTemperature(float weightA, float tA, float weightB, float tB)
    {
      float w = weightA + weightB;
      if (w <= 0f) return weightA > weightB ? tA : tB;
      float u = (weightA * AtmosphereCalc.SpecificEnergyK(tA) + weightB * AtmosphereCalc.SpecificEnergyK(tB)) / w;
      return AtmosphereCalc.TemperatureFromSpecificEnergyK(u);
    }

    /// <summary>
    /// Molar heat capacity (J/mol/K) credited to a species held as liquid or solid: 3R per atom, the
    /// Dulong-Petit / Kopp estimate. Gives 74.8 for water against a measured 75.3 for the liquid. Gas
    /// definitions carry no condensed-phase data, and this is close enough for the common species.
    /// </summary>
    public static float CondensedMolarHeatCapacity(int atomCount)
    {
      return 3f * 8.314462618f * math.max(1, atomCount);
    }

    /// <summary>
    /// Heat capacity (J/K) of a structural node — a region's shell or internal mass — at the given
    /// temperature, with the same high-temperature scaling the gas node gets.
    /// </summary>
    public static float GetStructureThermalCapacity(float capacity, float temperatureK)
    {
      return math.max(0f, capacity) * AtmosphereCalc.GetTemperatureCapacityFactor(temperatureK);
    }

    /// <summary>
    /// Computes the maximum equilibrium heat transfer (Joules) between two thermal capacities
    /// across a temperature difference dT = tA - tB in a single explicit timestep.
    /// Returns maxFlux with the same sign as dT (positive means A loses heat to B).
    /// </summary>
    public static float CalculateMaxEquilibriumJoules(float tA, float tB, float capA, float capB, bool aIsSentinel, bool bIsSentinel)
    {
      // Along the integrated capacity curve. The tangent form below, dT * capA*capB/(capA+capB), takes
      // each node's capacity at its own temperature; the curve is convex, so at the hot end that
      // overstates what the node holds above equilibrium (about 2x for gas flashed to 16 000 K), the
      // sender bottoms out at the 1 K floor, and the receiver keeps the difference — energy from nowhere.
      // capA and capB are the tangent capacities at tA and tB, as every caller computes them.
      if (aIsSentinel && bIsSentinel) return 0f;
      float uA = AtmosphereCalc.SpecificEnergyK(tA);
      float uB = AtmosphereCalc.SpecificEnergyK(tB);
      if (aIsSentinel) return capB / AtmosphereCalc.GetTemperatureCapacityFactor(tB) * (uA - uB);
      if (bIsSentinel) return capA / AtmosphereCalc.GetTemperatureCapacityFactor(tA) * (uA - uB);
      if (capA <= 1e-6f || capB <= 1e-6f) return 0f;
      return EquilibriumJoules(capA / AtmosphereCalc.GetTemperatureCapacityFactor(tA), tA,
                               capB / AtmosphereCalc.GetTemperatureCapacityFactor(tB), tB);
    }

    /// <summary>
    /// Tangent-capacity estimate of <see cref="CalculateMaxEquilibriumJoules"/>, exact only while both
    /// nodes are at or below 100 °C. Prefer <see cref="CalculateMaxEquilibriumJoules"/>.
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
    /// Applies energy flux (Joules) to a region's GAS temperature, dividing by the gas node's own
    /// capacity. Used by every job that moves heat into or out of a region's air.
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
    /// <param name="condensedCapacity">Liquid and solid capacity (J/K); see <see cref="GetRegionThermalCapacity"/>.</param>
    public static void ApplyHeat(ref float temperatureK, float totalUMoles, float volume, float mixtureMolarCp, float joules, float arrivingUMoles = 0f,
                                 float condensedCapacity = 0f)
    {
      float baseCapacity = GetRegionBaseThermalCapacity(totalUMoles + arrivingUMoles, volume, mixtureMolarCp, condensedCapacity);
      temperatureK = ApplyClampedEnergy(temperatureK, baseCapacity, joules);
    }

    /// <summary>
    /// <see cref="AddEnergy"/> with the step bounded to <see cref="MaxDeltaTPerApply"/>, the stability
    /// guard ApplyHeat and ApplyStructureHeat have always applied.
    /// </summary>
    private static float ApplyClampedEnergy(float temperatureK, float baseCapacity, float joules)
    {
      if (baseCapacity <= 1e-6f) return temperatureK;
      float after = AddEnergy(temperatureK, baseCapacity, joules);
      return math.max(1f, math.clamp(after, temperatureK - MaxDeltaTPerApply, temperatureK + MaxDeltaTPerApply));
    }

    /// <summary>
    /// Largest temperature equivalent (K) a heat carry may hold. Far above float rounding at room
    /// temperature (~3e-5 K), far below anything that matters if the region's capacity changes under it.
    /// </summary>
    public const float MaxHeatCarryK = 1e-3f;

    /// <summary>
    /// <see cref="ApplyHeat(ref float, float, float, float, float, float, float)"/>, keeping what
    /// float rounding drops. A large-capacity region taking a slow trickle (a water tank warmed
    /// through its shell: ~7 J a tick into ~750 kJ/K is 1e-5 K) gets a step below half a float
    /// ulp at 293 K, so the temperature never moves and the heat vanishes every tick while the
    /// other side of the face still loses it. <paramref name="carryJ"/> holds the joules the
    /// temperature could not represent and adds them to the next apply.
    /// </summary>
    public static void ApplyHeat(ref float temperatureK, ref float carryJ, float totalUMoles, float volume, float mixtureMolarCp,
                                 float joules, float arrivingUMoles = 0f, float condensedCapacity = 0f)
    {
      float baseCapacity = GetRegionBaseThermalCapacity(totalUMoles + arrivingUMoles, volume, mixtureMolarCp, condensedCapacity);
      if (baseCapacity <= 1e-6f)
      {
        carryJ = 0f;
        return;
      }

      float total = joules + carryJ;
      float before = temperatureK;
      float slope = baseCapacity * AtmosphereCalc.GetTemperatureCapacityFactor(before);
      // Below the factor's onset this is exactly the old linear update, so the carry still catches
      // what float rounding drops. Above it, rounding against the curve is far smaller than the carry
      // bound; the clamp only discards a stability-capped step's excess, as it always has.
      float deltaT = math.clamp(total / slope, -MaxDeltaTPerApply, MaxDeltaTPerApply);
      if (before + deltaT <= AtmosphereCalc.CapacityFactorOnsetK && before <= AtmosphereCalc.CapacityFactorOnsetK)
      {
        temperatureK = math.max(1f, before + deltaT);
        float droppedK = deltaT - (temperatureK - before);
        float maxCarry = baseCapacity * MaxHeatCarryK;
        carryJ = math.clamp(droppedK * baseCapacity, -maxCarry, maxCarry);
        return;
      }

      temperatureK = ApplyClampedEnergy(before, baseCapacity, total);
      float droppedJ = total - EnergyBetween(baseCapacity, before, temperatureK);
      float maxCarryJ = slope * MaxHeatCarryK;
      carryJ = math.clamp(droppedJ, -maxCarryJ, maxCarryJ);
    }

    /// <summary>
    /// <see cref="ApplyHeat(ref float, float, float, float, float, float, float)"/> without the
    /// <see cref="MaxDeltaTPerApply"/> bound, for a flux already clamped to its pair's equilibrium
    /// against live temperatures. Bounding only one side of such a pair is what breaks it: a cell a
    /// heater had flashed to ~60 000 K could shed 150 K a face while the room took every joule.
    /// </summary>
    public static void ApplyHeatExact(ref float temperatureK, float totalUMoles, float volume, float mixtureMolarCp, float joules,
                                      float condensedCapacity = 0f)
    {
      temperatureK = AddEnergy(temperatureK, GetRegionBaseThermalCapacity(totalUMoles, volume, mixtureMolarCp, condensedCapacity), joules);
    }

    /// <summary><see cref="ApplyStructureHeat"/> without the step bound; see <see cref="ApplyHeatExact"/>.</summary>
    public static void ApplyStructureHeatExact(ref float temperatureK, float capacity, float joules)
    {
      temperatureK = AddEnergy(temperatureK, math.max(0f, capacity), joules);
    }

    /// <summary>Applies energy flux (Joules) to a structural node of the given raw capacity (J/K).</summary>
    public static void ApplyStructureHeat(ref float temperatureK, float capacity, float joules)
    {
      temperatureK = ApplyClampedEnergy(temperatureK, math.max(0f, capacity), joules);
    }

    // ── Pump power ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Physical seconds each simulated second stands for. A game day is 60 000 ticks, 1 000
    /// simulated seconds, and is taken to be a real day (86 400 s) for everything measured in watts:
    /// machine work (pump power, the convention the processors' power draws are balanced on) and all
    /// heat transfer — conduction, radiation, convective exchange and gas-to-wall films. Heat carried
    /// by moving gas (advected enthalpy, flow and compression work, latent heat) follows the moles
    /// actually moved and needs no clock.
    /// </summary>
    public const float PhysicalSecondsPerSimSecond = 86.4f;

    /// <summary>Wire-to-fluid efficiency of a pump, fan or compressor (motor × impeller).</summary>
    public const float PumpEfficiency = 0.6f;

    /// <summary>
    /// Inlet pressure floor for the power limit. Only guards the logarithm; far below anything a
    /// mechanical pump reaches, so a vacuum pump still slows as its inlet empties.
    /// </summary>
    public const float PumpPowerMinSourcePressureKpa = 0.01f;

    /// <summary>Joules of fluid work a pump of <paramref name="maxPowerW"/> can do per simulated second.</summary>
    public static float PumpEnergyBudgetJPerSimSecond(float maxPowerW) =>
        maxPowerW * PumpEfficiency * PhysicalSecondsPerSimSecond;

    /// <summary>
    /// Ideal (isothermal) work to move one mole of gas from <paramref name="pSrc"/> up to
    /// <paramref name="pDest"/>: R·T·ln(pDest/pSrc). Zero when pumping level or downhill.
    /// </summary>
    public static float GasPumpWorkPerMoleJ(float pDest, float pSrc, float tSrc)
    {
      if (pDest <= pSrc) return 0f;
      float ratio = pDest / math.max(PumpPowerMinSourcePressureKpa, pSrc);
      return 8.314f * math.clamp(tSrc, 1f, PumpMaxSourceTempK) * math.log(math.max(1f, ratio));
    }

    /// <summary>
    /// A gas pump's molar rate (µmol/s) after its head curve and its power. The head curve falls
    /// linearly to zero at <paramref name="maxHeadKpa"/> of back-pressure; the power limit then
    /// caps the rate so the work done on the gas stays within the motor's rating — a 50 W fan
    /// cannot hold 30 mol/s against 50 kPa (≈36 kW). No limit when <paramref name="maxPowerW"/> ≤ 0.
    /// </summary>
    public static float LimitGasPumpRate(float pumpRate, float pSrc, float pDest, float tSrc, float maxHeadKpa, float maxPowerW)
    {
      if (pumpRate <= 0f) return 0f;
      if (maxHeadKpa > 0f)
        pumpRate *= math.max(0f, 1f - math.max(0f, pDest - pSrc) / maxHeadKpa);
      if (maxPowerW > 0f)
      {
        float workPerMole = GasPumpWorkPerMoleJ(pDest, pSrc, tSrc);
        if (workPerMole > 1e-6f)
          pumpRate = math.min(pumpRate, PumpEnergyBudgetJPerSimSecond(maxPowerW) / workPerMole * 1e6f);
      }
      return pumpRate;
    }

    /// <summary>
    /// A liquid pump's molar rate (µmol/s) after its head curve and its power: lifting a liquid
    /// of molar volume <paramref name="molarVolumeM3"/> against <paramref name="backKpa"/> costs
    /// ΔP·V per mole. No limit when <paramref name="maxPowerW"/> ≤ 0.
    /// </summary>
    public static float LimitLiquidPumpRate(float pumpRate, float backKpa, float molarVolumeM3, float maxHeadKpa, float maxPowerW)
    {
      if (pumpRate <= 0f) return 0f;
      float back = math.max(0f, backKpa);
      if (maxHeadKpa > 0f)
        pumpRate *= math.max(0f, 1f - back / maxHeadKpa);
      if (maxPowerW > 0f)
      {
        float workPerMole = back * 1000f * math.max(0f, molarVolumeM3);
        if (workPerMole > 1e-9f)
          pumpRate = math.min(pumpRate, PumpEnergyBudgetJPerSimSecond(maxPowerW) / workPerMole * 1e6f);
      }
      return pumpRate;
    }

    /// <summary>
    /// Calculates the adiabatic compression work (Joules) performed by a pump.
    /// </summary>
    public static float CalculatePumpWorkJ(float pDest, float pSrc, float tSrc, float inflowUMoles, float pumpRate, float timeStep, float maxPumpPressure, float maxPumpPowerW = 0f)
    {
      if (pumpRate <= 0f || maxPumpPressure <= 0f || inflowUMoles <= 1e-9f) return 0f;

      // The same head curve and power limit the flux kernels applied to the flow.
      pumpRate = LimitGasPumpRate(pumpRate, pSrc, pDest, tSrc, maxPumpPressure, maxPumpPowerW);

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
      float workJ = actualPumpUMoles * 1e-6f * workPerMole;
      // First Law: the gas cannot receive more work than the motor delivers to it over the
      // physical time this step stands for (see PumpEnergyBudgetJPerSimSecond).
      if (maxPumpPowerW > 0f)
        workJ = math.min(workJ, PumpEnergyBudgetJPerSimSecond(maxPumpPowerW) * timeStep);
      return workJ;
    }

    // ── Structural heat paths ─────────────────────────────────────────────────────

    /// <summary>FaceType of a region's roof face (0 is a horizontal cell-to-cell face).</summary>
    public const byte RoofFaceType = 1;

    /// <summary>FaceType of a region's floor face.</summary>
    public const byte FloorFaceType = 2;

    /// <summary>
    /// FaceType of a vessel wall — a pipe run, tank or radiator — facing the air around it. RegionA is
    /// the vessel, whose shell carries the face; RegionB is the space it sits in, whose GAS carries it,
    /// because a pipe in a room trades heat with the room's air, not with the room's walls.
    ///
    /// Must match RegionFaceLink.VesselFaceType, which this assembly cannot reference.
    /// </summary>
    public const byte VesselFaceType = 3;

    /// <summary>
    /// FaceType of a spacecraft radiator panel wall facing the space around it. Behaves identically
    /// to <see cref="VesselFaceType"/> for vessel-wall film conduction and shell/air-side routing,
    /// except that when facing the sentinel it radiates to the shadowed orbital sky
    /// (<c>RadiatorSkyTemperatureK</c>) rather than the sunlit hull equilibrium temperature.
    ///
    /// Must match RegionFaceLink.RadiatorFaceType, which this assembly cannot reference.
    /// </summary>
    public const byte RadiatorFaceType = 4;

    /// <summary>True for vessel-wall face types (pipes, tanks, and radiator panels).</summary>
    public static bool IsVesselFace(byte faceType) => faceType == VesselFaceType || faceType == RadiatorFaceType;

    /// <summary>Natural-convection film coefficient between still indoor air and a surface, W/(m²·K), at one atmosphere.</summary>
    public const float IndoorFilmCoefficientWm2K = 5f;

    /// <summary>Outdoor surface film coefficient, W/(m²·K), at one atmosphere. Outdoor air is rarely still.</summary>
    public const float OutdoorFilmCoefficientWm2K = 10f;

    /// <summary>Below this pressure (kPa) gas stops convecting and a film conducts only in the free-molecular regime.</summary>
    public const float RarefiedFilmPressureKpa = 1f;

    /// <summary>Ceiling on <see cref="FilmPressureFactor"/>, so a pressurised tank cannot couple without bound.</summary>
    public const float MaxFilmPressureFactor = 10f;

    /// <summary>
    /// A region whose shell is lighter than this (J/K) is treated as having none, and its side of a
    /// structural or radiative face is carried by its gas instead. Doorways and test regions have no
    /// shell, and a face must always have somewhere to put its heat.
    /// </summary>
    public const float MinShellCapacityJK = 1f;

    /// <summary>
    /// How a surface film scales with the pressure of the gas carrying it, relative to one standard
    /// atmosphere.
    ///
    /// Natural convection goes roughly as the square root of gas density, so a film keeps much of its
    /// strength in a thin atmosphere. Below <see cref="RarefiedFilmPressureKpa"/> the gas no longer
    /// convects and conducts in the free-molecular regime, where transfer is proportional to pressure,
    /// so the factor tapers linearly to exactly zero in vacuum. That zero is what lets a vented room's
    /// walls and furniture hold their heat, and what stops a hull conducting into space.
    /// </summary>
    public static float FilmPressureFactor(float pressureKpa)
    {
      float p = math.max(0f, pressureKpa);
      float standard = SolarWeb.Pneuma.Constants.AtmosphereConstants.StandardAtmosphereKpa;

      if (p >= RarefiedFilmPressureKpa)
        return math.min(MaxFilmPressureFactor, math.sqrt(p / standard));

      return (p / RarefiedFilmPressureKpa) * math.sqrt(RarefiedFilmPressureKpa / standard);
    }

    /// <summary>Reference molar heat capacity of standard air (J/(mol*K)), used to normalize gas-property film scaling.</summary>
    public const float StandardAirMolarCp = 29.1f;

    /// <summary>Reference thermal conductivity of standard dry air at 273.15 K (W/(m*K)) matching GasPhysicsAnalyzer's Eucken formula.</summary>
    public const float StandardAirThermalConductivity = 0.0234f;

    /// <summary>
    /// Surface-film scaling factor taking gas pressure, molar heat capacity, and thermal conductivity
    /// into account. Returns the exact same value as <see cref="FilmPressureFactor"/> for standard air.
    /// When <paramref name="mixtureThermalConductivity"/> is provided (&gt; 0), uses laminar/natural
    /// boundary-layer scaling h ~ k^(3/4) * Cp^(1/4), making helium ~3.5x better than air as a
    /// coolant while argon/krypton/xenon act as thermal-break insulators (~0.69x / ~0.43x / ~0.29x).
    /// </summary>
    public static float FilmGasFactor(float pressureKpa, float mixtureMolarCp, float mixtureThermalConductivity = 0f)
    {
      float pFactor = FilmPressureFactor(pressureKpa);
      if (pFactor <= 0f) return 0f;
      float cpRatio = mixtureMolarCp > 0f ? math.clamp(mixtureMolarCp / StandardAirMolarCp, 0.25f, 4f) : 1f;
      if (mixtureThermalConductivity <= 0f)
        return pFactor * cpRatio;

      float kRatio = math.clamp(mixtureThermalConductivity / StandardAirThermalConductivity, 0.05f, 12f);
      float propFactor = math.clamp(math.pow(kRatio, 0.75f) * math.pow(cpRatio, 0.25f), 0.15f, 6f);
      return pFactor * propFactor;
    }

    /// <summary>
    /// Linearized radiative exchange between a warm object and the surfaces around it, W/(m²·K):
    /// 4·ε·σ·T³ with ε ≈ 0.9 near room temperature. It needs no gas, so it is what remains in vacuum.
    /// </summary>
    public const float RadiativeFilmCoefficientWm2K = 5f;

    /// <summary>
    /// ASHRAE / ISO 7730 forced-convection film multiplier for moving air at <paramref name="airSpeedMS"/>:
    /// sqrt(h_0^2 + (12.1 * sqrt(v))^2) / h_0. Returns 1.0 in still air (v == 0).
    /// </summary>
    public static float ForcedConvectionFilmMultiplier(float airSpeedMS)
    {
      float v = math.max(0f, airSpeedMS);
      if (v <= 1e-4f) return 1f;
      float hForced = 12.1f * math.sqrt(v);
      float hTotal = math.sqrt(IndoorFilmCoefficientWm2K * IndoorFilmCoefficientWm2K + hForced * hForced);
      return hTotal / IndoorFilmCoefficientWm2K;
    }

    /// <summary>
    /// Fraction of an object's heat exchange with a room carried by its air rather than radiated to
    /// the room's surfaces: h_c / (h_c + h_r). About one half at one atmosphere, falling to zero in
    /// vacuum as the convective film does. It decides both where heat released in a room goes and how
    /// much the air counts toward the temperature an object there feels.
    /// </summary>
    public static float ConvectiveShare(float pressureKpa, float mixtureMolarCp, float mixtureThermalConductivity = 0f,
                                        float airSpeedMS = 0f)
    {
      float hc = IndoorFilmCoefficientWm2K
               * ForcedConvectionFilmMultiplier(airSpeedMS)
               * FilmGasFactor(pressureKpa, mixtureMolarCp, mixtureThermalConductivity);
      return hc / (hc + RadiativeFilmCoefficientWm2K);
    }

    /// <summary>
    /// Mean temperature of the surfaces a region's occupants see: its shell and internal mass, each
    /// weighted by its one-atmosphere film conductance, which is proportional to its exposed area. A
    /// node lighter than <see cref="MinShellCapacityJK"/> is no surface. NaN when there is none.
    /// </summary>
    public static float MeanRadiantTemperatureK(float shellK, float shellCapacityJK, float shellConductance,
                                                float massK, float massCapacityJK, float massConductance)
    {
      float ws = shellCapacityJK >= MinShellCapacityJK ? math.max(0f, shellConductance) : 0f;
      float wm = massCapacityJK >= MinShellCapacityJK ? math.max(0f, massConductance) : 0f;
      float w = ws + wm;
      return w > 0f ? (shellK * ws + massK * wm) / w : float.NaN;
    }

    /// <summary>
    /// Operative temperature: what a pawn, plant or item in the region feels, the air and the
    /// surrounding surfaces weighted by <see cref="ConvectiveShare"/>. In vacuum it is the surfaces'
    /// temperature, so a few residual moles flashed hot read as nothing; with no surfaces it is the air.
    /// Devices that measure or control the air itself read the gas temperature instead.
    /// </summary>
    public static float OperativeTemperatureK(float gasK, float pressureKpa, float mixtureMolarCp, float meanRadiantK,
                                              float mixtureThermalConductivity = 0f, float airSpeedMS = 0f)
    {
      if (float.IsNaN(meanRadiantK)) return gasK;
      float w = ConvectiveShare(pressureKpa, mixtureMolarCp, mixtureThermalConductivity, airSpeedMS);
      return w * gasK + (1f - w) * meanRadiantK;
    }

    /// <summary>Two conductances (W/K) in series. Zero if either path is broken.</summary>
    public static float SeriesConductance(float a, float b)
    {
      if (a <= 0f || b <= 0f) return 0f;
      return a * b / (a + b);
    }

    /// <summary>
    /// Conductance (W/K) from a region's shell to the outdoors across a face whose solid conductance
    /// is <paramref name="solidConductance"/>.
    ///
    /// Heat conducts through the structure to its outer skin and must then leave on an outdoor surface
    /// film, so the two sit in series — and the film needs gas. Against vacuum it is zero and so is the
    /// whole path; the skin can then only radiate (ComputeFaceRadiativeFlux). Without this, a hull
    /// conducted straight into a vacuum sentinel as though space were a solid at ambient temperature,
    /// roughly doubling a station's heat loss.
    ///
    /// Floors pass straight through: what lies under a floor is terrain, not air. A foundation on an
    /// airless moon really does conduct into the regolith. A platform over space must arrive with zero
    /// conductance from the host: its Space layer breaks the series path, and a deck laid as base
    /// terrain with no Space layer under it is zeroed by the host (Kalyphos's SpansVacuum flag).
    /// </summary>
    public static float OutdoorBoundaryConductance(float solidConductance, float surfaceAreaM2, float outdoorPressureKpa, byte faceType)
    {
      if (faceType == FloorFaceType) return solidConductance;

      float film = OutdoorFilmCoefficientWm2K * math.max(0f, surfaceAreaM2) * FilmPressureFactor(outdoorPressureKpa);
      return SeriesConductance(solidConductance, film);
    }

    /// <summary>
    /// Whether a region's side of a structural or radiative face is carried by its shell rather than
    /// its gas. The shell carries it unless the region has no shell, or the face is a vessel wall and
    /// this is the air side of it. The compute and apply jobs must make the same choice or energy is
    /// booked to one node and taken from another, so all of them call this.
    /// </summary>
    public static bool UsesShellNode(float enclosingThermalCapacity, bool isAirSideOfVessel)
    {
      return !isAirSideOfVessel && enclosingThermalCapacity >= MinShellCapacityJK;
    }

    /// <summary>
    /// Buoyant plume length scale (m) and the fraction of an ideal plume that actually crosses a
    /// cell boundary and stays on the far side. A free plume overstates cell-to-cell exchange
    /// badly — most of the circulation recirculates within the cell it started in — so the
    /// efficiency is the knob that sets how fast heat spreads through a room.
    /// </summary>
    public const float ConvectionLengthScaleM = 1f;
    public const float ConvectiveMixingEfficiency = 0.06f;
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
    /// Calibration: for two equal adjacent regions the difference decays as exp(-2Qt/V), so the
    /// e-folding time is tau = V / (2 * v * A * openness). The target is tau ~= 2 real minutes for a
    /// 25 m^3 region across a 3-cell-pair open face (7.5 m^2: cells are 1 m wide and 2.5 m tall, so a
    /// vertical cell-to-cell face is 2.5 m^2), i.e. 25 / (2 * v * 7.5 * 1.0) = 119 s. Scales
    /// inversely and linearly with tau, so a measured tau 2x too slow means halving this.
    ///
    /// This was 0.014 m/s, which did not deliver that target: the measured thermal e-folding time was
    /// 211 s, 1.8x slow. Corrected to 0.025 by the scaling rule above (0.014 * 211/119 = 0.0248,
    /// rounded to a clean figure). Measured tau at 0.025 is 130 s — the response to this constant is
    /// close to linear but not exactly so, which is why the gate asserts a band rather than a point.
    ///
    /// The drift went unnoticed because the test that called itself the calibration gate seeded two
    /// rooms 20 K apart at equal MOLES, so most of its progress came from the one-shot
    /// pressure-equalisation flow work rather than from this term — it passed across a wide range of
    /// eddy velocities. Heat_EqualizesBetweenRooms_WithinTargetTime now seeds from pressure
    /// equilibrium and measures the e-folding time as a ratio across a window, so it responds to this
    /// constant: it fails at 0.014 and passes at 0.025.
    ///
    /// Since the game-clock change the exchange is no longer held back by slow gas flow, so the
    /// measured tau matches the analytic figure: 25 / (2 * 0.025 * 7.5) = 67 s (measured 64 s), not
    /// the 2-minute target above. 0.025 was kept, because the same constant drives composition
    /// mixing; the gate now asserts the analytic tau for whatever value this holds.
    ///
    /// At this value the term sits at ~1.2% of the gradEquilLimit clamp in
    /// ComputeRegionGasDiffusion, so it still converges geometrically with no risk of gradient
    /// reversal. Composition mixing is unaffected in practice — it is already dominated by molecular
    /// diffusion and that clamp, and equalises well inside the 50 s sampling window either way.
    /// </summary>
    public const float EddyExchangeVelocityMS = 0.025f;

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
    /// <see cref="CalculateAdvectiveJoules(float, float, float)"/> plus the internal energy the
    /// high-temperature capacity factor adds to the arriving gas: its Cv share
    /// (<paramref name="inflowHeatCapFlux"/> - R * <paramref name="inflowUMoles"/>) times the excess
    /// <see cref="AtmosphereCalc.ExcessSpecificEnergyK"/> it carries over the gas it joins.
    ///
    /// With energy stored as Cv * SpecificEnergyK(T), the rigid-volume balance reads
    ///     n'*Cv*U(T') = n*Cv*U(T) + in*(Cv*U(Tin) + R*Tin) - out*(Cv*U(T) + R*T) + Q,
    /// which is the linear balance (mixing Cp*(Tin - T), flow work R*T*net) plus exactly this term.
    /// Zero whenever both temperatures are at or below 100 °C.
    /// </summary>
    public static float CalculateAdvectiveJoules(float inflowHeatCapFlux, float inflowUMoles, float tNeighbor, float tSelf)
    {
      if (inflowHeatCapFlux <= 0f) return 0f;
      float joules = inflowHeatCapFlux * 1e-6f * (tNeighbor - tSelf);
      float excess = AtmosphereCalc.ExcessSpecificEnergyK(tNeighbor) - AtmosphereCalc.ExcessSpecificEnergyK(tSelf);
      if (excess != 0f)
      {
        float cvFlux = math.max(0f, inflowHeatCapFlux - 8.314f * math.abs(inflowUMoles));
        joules += cvFlux * 1e-6f * excess;
      }
      return joules;
    }

    /// <summary>
    /// Flow work (Joules) done on the gas in a region by a net change in how much of it there is —
    /// the R*T*(nDotIn - nDotOut) term of the rigid-volume energy balance. Negative for net outflow,
    /// positive for net inflow. Mass moving at uniform temperature carries no net enthalpy, so
    /// without this a room venting to vacuum would keep its temperature exactly; in reality the
    /// remaining gas expands into the vacated volume and chills, and gas pushed into a region
    /// compresses and warms.
    ///
    /// The full balance for a region, which is a RIGID control volume:
    ///
    ///     n*Cv*dT/dt = SUM_in nDot*Cp*(Tin - T)      mixing — inflow only, CalculateAdvectiveJoules
    ///                + R*T*(nDotIn - nDotOut)        flow work — signed, on the net, this function
    ///                + Q                             convection, structure films, combustion
    ///
    /// Obtained from d(n*Cv*T)/dt = nDotIn*Cp*Tin - nDotOut*Cp*T + Q by expanding the left side with
    /// dn/dt = nDotIn - nDotOut.
    ///
    /// Over one explicit step this is EXACT, not an approximation, provided the heat is divided by
    /// the capacity of the gas the region holds AFTER the step, n + in - out (pass the net as
    /// ApplyHeat's arrivingUMoles). Then n'*Cv*T' = n*Cv*T + SUM in*Cp*Tin - out*Cp*T + Q to the
    /// last joule, and since a donor loses out*Cp*T at the same snapshot temperature its neighbor's
    /// mixing term credits, every face conserves energy whatever the step size.
    ///
    /// This used to integrate the continuous adiabatic path instead, T2/T1 = (n2/n1)^(R/Cv), so that
    /// an expand-then-recompress cycle returned to its starting temperature. That path assumes the
    /// gas crossing the face does so at the region's continuously changing temperature, while the
    /// neighbor's mixing term books it at the snapshot temperature. The mismatch is second order in
    /// the net flow and has the same sign on both sides of a face, so it created energy wherever net
    /// flow swung from tick to tick: a low-head circulation pump's loop gained ~30% more than the
    /// pump's work. The linear form gives up some accuracy on the temperature path of a single
    /// very large step (half a region's gas leaving in one tick) in exchange for exact conservation.
    /// </summary>
    public static float CalculateFlowWorkJoules(float netInflowUMoles, float totalUMoles, float temperatureK, float mixtureMolarCp)
    {
      if (netInflowUMoles == 0f || totalUMoles <= 0f) return 0f;

      // A region emptied outright has no gas left to carry a temperature.
      if (totalUMoles + netInflowUMoles <= 0f) return 0f;

      return 8.314f * temperatureK * (netInflowUMoles * 1e-6f);
    }
  }
}
