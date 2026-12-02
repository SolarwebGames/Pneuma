using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Plants
{
  /// <summary>
  /// Scales each plant group's turnover down to what its regions can actually supply this tick.
  ///
  /// EvaluatePlantAtmosphere judges supply by partial pressure or concentration, not by quantity, so
  /// a group can ask for more than a region holds: several basins sharing a small line, the last
  /// micromoles of a pool, a respiring fungus in a near vacuum. ApplyPlantFlux clamps the consumed
  /// gas at zero, but the products were booked in full, so the shortfall came back as oxygen (or CO2)
  /// made from nothing. Limiting the reaction before it is booked keeps both sides of it in step.
  ///
  /// Demand is summed over every group drawing on a (gas, region) pair before any group is scaled, so
  /// basins sharing a line split what it holds in proportion to what they asked for. Optional inputs
  /// (fertilizers) never limit the reaction; their shortfall is simply not consumed, and nothing is
  /// produced against it.
  ///
  /// Serial: groups are few, and the sum has to see all of them.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct LimitPlantFlux : IJob
  {
    public int GroupCount;
    public int RegionStride;
    public int SentinelRegionIndex;
    public int MaxReagentsPerProfile;

    [ReadOnly] public NativeArray<int> InputGasIds;
    [ReadOnly] public NativeArray<float> InputMolarRatios;
    [ReadOnly] public NativeArray<bool> InputIsRoot;
    [ReadOnly] public NativeArray<float> InputGrowthBonus;
    [ReadOnly] public NativeArray<int> InputCounts;

    [ReadOnly] public NativeArray<int> OutputGasIds;
    [ReadOnly] public NativeArray<float> OutputMolarRatios;
    [ReadOnly] public NativeArray<bool> OutputIsRoot;
    /// <summary>Optional: transpired outputs are not consumed by respiration.</summary>
    [ReadOnly] public NativeArray<bool> OutputIsTranspired;
    [ReadOnly] public NativeArray<int> OutputCounts;

    [ReadOnly] public NativeArray<int> GroupProfileIdx;
    [ReadOnly] public NativeArray<int> GroupLeafRegionIdx;
    [ReadOnly] public NativeArray<int> GroupRootInRegionIdx;

    [ReadOnly] public NativeArray<long> RegionUMoles;
    /// <summary>Liquid per region; ApplyPlantFlux draws it before the gas, so it counts as supply.</summary>
    [ReadOnly] public NativeArray<long> RegionLiquidUMoles;

    public NativeArray<float> GroupFluxScale;
    public NativeArray<float> GroupEfficiency;

    /// <summary>Scratch, [gasId * RegionStride + region]: µmol asked of each pair this tick.</summary>
    public NativeArray<double> Demand;

    /// <summary>
    /// Optional scratch list of touched <see cref="Demand"/> indices. When created, <see cref="Demand"/>
    /// is assumed pre-zeroed and only touched slots are cleared at the end of <see cref="Execute"/>,
    /// avoiding a full <c>GasCount * RegionStride</c> clear every tick.
    /// </summary>
    public NativeList<int> TouchedIndices;

    public void Execute()
    {
      bool sparseClear = TouchedIndices.IsCreated;
      if (sparseClear)
      {
        TouchedIndices.Clear();
      }
      else
      {
        for (int i = 0; i < Demand.Length; i++) Demand[i] = 0;
      }

      for (int g = 0; g < GroupCount; g++)
      {
        float flux = GroupFluxScale[g];
        if (flux == 0f) continue;
        int n = ConsumedCount(g, flux);
        for (int c = 0; c < n; c++)
        {
          if (!Consumed(g, flux, c, out int idx, out float ratio)) continue;
          if (sparseClear && Demand[idx] == 0.0)
            TouchedIndices.Add(idx);
          Demand[idx] += math.abs(flux) * ratio;
        }
      }

      for (int g = 0; g < GroupCount; g++)
      {
        float flux = GroupFluxScale[g];
        if (flux == 0f) continue;

        double k = 1.0;
        int n = ConsumedCount(g, flux);
        for (int c = 0; c < n; c++)
        {
          if (!Consumed(g, flux, c, out int idx, out _)) continue;
          double demand = Demand[idx];
          if (demand <= 0) continue;
          double available = math.max(0L, RegionUMoles[idx])
                           + (RegionLiquidUMoles.IsCreated ? math.max(0L, RegionLiquidUMoles[idx]) : 0L);
          if (available < demand) k = math.min(k, available / demand);
        }

        if (k >= 1.0) continue;
        GroupFluxScale[g] = (float)(flux * k);
        // A plant cannot grow on gas it did not get.
        if (flux > 0f && g < GroupEfficiency.Length) GroupEfficiency[g] = (float)(GroupEfficiency[g] * k);
      }

      if (sparseClear)
      {
        for (int i = 0; i < TouchedIndices.Length; i++)
          Demand[TouchedIndices[i]] = 0.0;
      }
    }

    /// <summary>Reagent slots to scan: inputs when photosynthesising, outputs when respiring.</summary>
    private int ConsumedCount(int g, float flux)
    {
      int pIdx = GroupProfileIdx[g];
      return flux > 0f ? InputCounts[pIdx] : OutputCounts[pIdx];
    }

    /// <summary>
    /// Whether slot <paramref name="c"/> of group <paramref name="g"/> is drawn from a region this
    /// tick, and if so the (gas, region) index and molar ratio. Targets regions exactly as
    /// AccumulatePlantFlux does.
    /// </summary>
    private bool Consumed(int g, float flux, int c, out int idx, out float ratio)
    {
      idx = -1;
      ratio = 0f;
      int pIdx = GroupProfileIdx[g];
      int slot = pIdx * MaxReagentsPerProfile + c;
      int leafReg = GroupLeafRegionIdx[g];
      if (leafReg < 0) leafReg = SentinelRegionIndex;

      int gasId;
      int targetReg;
      if (flux > 0f)
      {
        gasId = InputGasIds[slot];
        if (gasId < 0) return false;
        if (InputGrowthBonus.IsCreated && InputGrowthBonus[slot] > 0f) return false; // optional
        bool isRoot = InputIsRoot[slot];
        int rootIn = GroupRootInRegionIdx[g];
        if (isRoot && rootIn < 0) return false;
        targetReg = isRoot ? rootIn : leafReg;
        ratio = InputMolarRatios[slot];
      }
      else
      {
        // Respiration consumes the products, through the leaves only (see AccumulatePlantFlux).
        gasId = OutputGasIds[slot];
        if (gasId < 0 || OutputIsRoot[slot]) return false;
        if (OutputIsTranspired.IsCreated && OutputIsTranspired[slot]) return false;
        targetReg = leafReg;
        ratio = OutputMolarRatios[slot];
      }

      // The sentinel is the open outdoors: an infinite reservoir with no balance sheet.
      if (targetReg == SentinelRegionIndex || ratio <= 0f) return false;
      idx = gasId * RegionStride + targetReg;
      return true;
    }
  }
}
