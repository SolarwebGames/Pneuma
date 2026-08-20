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
      if (pumpRate <= 0f || inflowUMoles <= 1e-9f) return 0f;

      float deltaP = pDest - pSrc;

      if (maxPumpPressure > 0f)
      {
        float backPressure = math.max(0f, deltaP);
        float pumpScale = math.max(0f, 1f - backPressure / maxPumpPressure);
        pumpRate *= pumpScale;
      }

      // Small offsets prevent log(1) being zero for minimum work and avoid log(infinity) if source pressure is zero.
      float pRatio = math.max(1.05f, pDest / math.max(0.1f, pSrc));
      float workPerMole = 8.314f * tSrc * math.log(pRatio);

      float actualPumpUMoles = math.min(pumpRate * timeStep, inflowUMoles);
      return actualPumpUMoles * 1e-6f * workPerMole;
    }

    /// <summary>
    /// Calculates the advective heat flux (Joules) from gas mass transport.
    /// </summary>
    public static float CalculateAdvectiveJoules(float inflowHeatCapFlux, float tNeighbor, float tSelf)
    {
      if (inflowHeatCapFlux <= 0f) return 0f;
      return inflowHeatCapFlux * 1e-6f * (tNeighbor - tSelf);
    }
  }
}
