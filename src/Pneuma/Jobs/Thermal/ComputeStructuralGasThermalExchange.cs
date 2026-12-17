using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Surface-film heat exchange between a region's gas and its two structural nodes: the shell (roof,
  /// floor, walls) and the internal mass (buildings standing in the room).
  ///
  /// The conductances are films at one standard atmosphere, built from real exposed areas by
  /// RegionStructureAggregator (and set directly for pipe and tank interiors). They are scaled here by
  /// <see cref="ThermalMath.FilmPressureFactor"/>, because a film is carried by the gas: in a vented
  /// room it falls to zero and the walls and furniture keep their heat instead of pouring it into a
  /// few moles of residual gas.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeStructureAndMassGasThermalExchange : IJobParallelForDefer
  {
    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> InternalMassTemperatureK;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> PressureKpa;

    /// <summary>Shell film conductance, W/K at one standard atmosphere.</summary>
    [ReadOnly] public NativeArray<float> EnclosingThermalConductance;

    /// <summary>Internal-mass film conductance, W/K at one standard atmosphere.</summary>
    [ReadOnly] public NativeArray<float> InternalMassThermalConductance;

    public float TimeStep;
    [ReadOnly] public NativeArray<int> ActiveRegionIndices;
    public int SentinelIndex;

    [WriteOnly] public NativeArray<float> EnclosingGasHeatFlux;
    [WriteOnly] public NativeArray<float> InternalMassGasHeatFlux;

    public void Execute(int index)
    {
      int rIdx = ActiveRegionIndices[index];
      if (rIdx < 0 || rIdx == SentinelIndex)
      {
        if (rIdx >= 0)
        {
          EnclosingGasHeatFlux[rIdx] = 0f;
          InternalMassGasHeatFlux[rIdx] = 0f;
        }
        return;
      }

      float film = ThermalMath.FilmPressureFactor(PressureKpa[rIdx]);

      // Wall films run on the game-day clock (PhysicalSecondsPerSimSecond), like the pumps that move
      // the gas: a slow pumpdown chilled room air ~90 K below its walls because gas left 86x faster
      // than the walls could warm what stayed, freezing Ketha ammonia out of the air. ApplyPair clamps
      // each exchange to the pair's equilibrium, so the stiffer film cannot overshoot.
      float filmSeconds = TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
      float eDT = EnclosingTemperatureK[rIdx] - TemperatureK[rIdx];
      EnclosingGasHeatFlux[rIdx] = EnclosingThermalConductance[rIdx] * film * eDT * filmSeconds;

      float iDT = InternalMassTemperatureK[rIdx] - TemperatureK[rIdx];
      InternalMassGasHeatFlux[rIdx] = InternalMassThermalConductance[rIdx] * film * iDT * filmSeconds;
    }
  }
}
