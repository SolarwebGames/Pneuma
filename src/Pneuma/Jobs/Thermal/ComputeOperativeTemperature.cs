using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Fills each region's operative temperature (<see cref="ThermalMath.OperativeTemperatureK"/>): the
  /// temperature a pawn, plant or item there feels, its air and surrounding surfaces weighted by
  /// convective against radiative coupling. Purely derived from the node temperatures, so it is
  /// recomputed for every slot whenever a reader needs it and never saved.
  ///
  /// The sentinel is the outdoors at ambient: its gas temperature stands.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeOperativeTemperature : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<float> MixtureThermalConductivity;
    [ReadOnly] public NativeArray<float> MeanAirSpeedMS;

    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> EnclosingThermalConductance;

    [ReadOnly] public NativeArray<float> InternalMassTemperatureK;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalConductance;

    public int SentinelIndex;

    [WriteOnly] public NativeArray<float> OperativeTemperatureK;

    public void Execute(int r)
    {
      float gasK = TemperatureK[r];
      if (r == SentinelIndex)
      {
        OperativeTemperatureK[r] = gasK;
        return;
      }

      float mrt = ThermalMath.MeanRadiantTemperatureK(
          EnclosingTemperatureK[r], EnclosingThermalCapacity[r], EnclosingThermalConductance[r],
          InternalMassTemperatureK[r], InternalMassThermalCapacity[r], InternalMassThermalConductance[r]);
      float k = MixtureThermalConductivity.IsCreated ? MixtureThermalConductivity[r] : 0f;
      float airSpeed = MeanAirSpeedMS.IsCreated ? MeanAirSpeedMS[r] : 0f;
      OperativeTemperatureK[r] = ThermalMath.OperativeTemperatureK(gasK, PressureKpa[r], MixtureMolarCp[r], mrt, k, airSpeed);
    }
  }
}
