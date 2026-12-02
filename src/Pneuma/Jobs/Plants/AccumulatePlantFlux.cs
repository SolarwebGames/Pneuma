using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Plants
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct AccumulatePlantFlux : IJobParallelFor
  {
    public int GroupCount;
    public int SentinelRegionIndex;
    public int RegionStride;
    public int MaxReagentsPerProfile;

    [ReadOnly] public NativeArray<int> InputGasIds;
    [ReadOnly] public NativeArray<float> InputMolarRatios;
    [ReadOnly] public NativeArray<bool> InputIsRoot;
    [ReadOnly] public NativeArray<int> InputCounts;

    [ReadOnly] public NativeArray<int> OutputGasIds;
    [ReadOnly] public NativeArray<float> OutputMolarRatios;
    [ReadOnly] public NativeArray<bool> OutputIsRoot;
    /// <summary>Optional: transpired outputs are skipped while respiring rather than reversed.</summary>
    [ReadOnly] public NativeArray<bool> OutputIsTranspired;
    [ReadOnly] public NativeArray<int> OutputCounts;

    [ReadOnly] public NativeArray<int> GroupProfileIdx;
    [ReadOnly] public NativeArray<int> GroupLeafRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootInRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootOutRegionIdx;

    [ReadOnly] public NativeArray<float> GroupFluxScale;

    // Parallel execution is over GasCount. Since each thread operates on a disjoint slice
    // of FluxAccumulator (defined by gasId * RegionStride), we don't need Interlocked operations!
    [NativeDisableParallelForRestriction] public NativeArray<long> FluxAccumulator;

    public void Execute(int gasId)
    {
      for (int i = 0; i < GroupCount; i++)
      {
        // Signed: negative means the group is respiring rather than photosynthesising, and the
        // reaction runs backwards. The -= on inputs and += on outputs below already do the right
        // thing with a negative flux, so only the zero case is skipped.
        //
        // Backwards, though, only through the leaves. Respiration burns sugar against oxygen and
        // breathes out CO2; it does not hand back the nutrients the roots took up. Reversing root
        // reagents too emitted KCl and N2 into the nutrient line as gas every night, from nothing.
        float fluxScale = GroupFluxScale[i];
        if (fluxScale == 0f) continue;
        bool respiring = fluxScale < 0f;

        int pIdx = GroupProfileIdx[i];
        int leafReg = GroupLeafRegionIdx[i];
        if (leafReg < 0) leafReg = SentinelRegionIndex;
        int rootInReg = GroupRootInRegionIdx[i];
        int rootOutReg = GroupRootOutRegionIdx[i];

        int inCount = InputCounts[pIdx];
        for (int s = 0; s < inCount; s++)
        {
          int slot = pIdx * MaxReagentsPerProfile + s;
          if (InputGasIds[slot] == gasId)
          {
            bool isRoot = InputIsRoot[slot];
            if (isRoot && (respiring || rootInReg < 0)) continue;

            int targetReg = isRoot ? rootInReg : leafReg;
            // Round rather than truncate: near the day/night crossover the net turnover passes
            // through zero, and truncation there would bias every small group towards no exchange.
            long flux = (long)math.round(fluxScale * InputMolarRatios[slot]);
            FluxAccumulator[gasId * RegionStride + targetReg] -= flux;
          }
        }

        int outCount = OutputCounts[pIdx];
        for (int s = 0; s < outCount; s++)
        {
          int slot = pIdx * MaxReagentsPerProfile + s;
          if (OutputGasIds[slot] == gasId)
          {
            bool isRoot = OutputIsRoot[slot];
            if (isRoot && (respiring || rootOutReg < 0)) continue;
            if (respiring && OutputIsTranspired.IsCreated && OutputIsTranspired[slot]) continue;

            int targetReg = isRoot ? rootOutReg : leafReg;
            long flux = (long)math.round(fluxScale * OutputMolarRatios[slot]);
            FluxAccumulator[gasId * RegionStride + targetReg] += flux;
          }
        }
      }
    }
  }

  /// <summary>
  /// Single-pass accumulation over <see cref="GroupCount"/> for small/medium group counts, avoiding
  /// <c>GasCount</c> separate job dispatches and <c>GasCount</c> redundant scans of all groups.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct AccumulatePlantFluxDirect : IJob
  {
    public int GroupCount;
    public int SentinelRegionIndex;
    public int RegionStride;
    public int MaxReagentsPerProfile;

    [ReadOnly] public NativeArray<int> InputGasIds;
    [ReadOnly] public NativeArray<float> InputMolarRatios;
    [ReadOnly] public NativeArray<bool> InputIsRoot;
    [ReadOnly] public NativeArray<int> InputCounts;

    [ReadOnly] public NativeArray<int> OutputGasIds;
    [ReadOnly] public NativeArray<float> OutputMolarRatios;
    [ReadOnly] public NativeArray<bool> OutputIsRoot;
    /// <summary>Optional: transpired outputs are skipped while respiring rather than reversed.</summary>
    [ReadOnly] public NativeArray<bool> OutputIsTranspired;
    [ReadOnly] public NativeArray<int> OutputCounts;

    [ReadOnly] public NativeArray<int> GroupProfileIdx;
    [ReadOnly] public NativeArray<int> GroupLeafRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootInRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootOutRegionIdx;

    [ReadOnly] public NativeArray<float> GroupFluxScale;

    public NativeArray<long> FluxAccumulator;

    public void Execute()
    {
      for (int i = 0; i < GroupCount; i++)
      {
        float fluxScale = GroupFluxScale[i];
        if (fluxScale == 0f) continue;
        bool respiring = fluxScale < 0f;

        int pIdx = GroupProfileIdx[i];
        int leafReg = GroupLeafRegionIdx[i];
        if (leafReg < 0) leafReg = SentinelRegionIndex;
        int rootInReg = GroupRootInRegionIdx[i];
        int rootOutReg = GroupRootOutRegionIdx[i];

        int inCount = InputCounts[pIdx];
        for (int s = 0; s < inCount; s++)
        {
          int slot = pIdx * MaxReagentsPerProfile + s;
          int gasId = InputGasIds[slot];
          if (gasId < 0) continue;
          bool isRoot = InputIsRoot[slot];
          if (isRoot && (respiring || rootInReg < 0)) continue;

          int targetReg = isRoot ? rootInReg : leafReg;
          long flux = (long)math.round(fluxScale * InputMolarRatios[slot]);
          FluxAccumulator[gasId * RegionStride + targetReg] -= flux;
        }

        int outCount = OutputCounts[pIdx];
        for (int s = 0; s < outCount; s++)
        {
          int slot = pIdx * MaxReagentsPerProfile + s;
          int gasId = OutputGasIds[slot];
          if (gasId < 0) continue;
          bool isRoot = OutputIsRoot[slot];
          if (isRoot && (respiring || rootOutReg < 0)) continue;
          if (respiring && OutputIsTranspired.IsCreated && OutputIsTranspired[slot]) continue;

          int targetReg = isRoot ? rootOutReg : leafReg;
          long flux = (long)math.round(fluxScale * OutputMolarRatios[slot]);
          FluxAccumulator[gasId * RegionStride + targetReg] += flux;
        }
      }
    }
  }
}
