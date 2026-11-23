using System;
using Unity.Collections;

namespace SolarWeb.Pneuma.Grid
{
  /// <summary>
  /// Tracks plant populations per unique (Profile, LeafRegion, RootRegion) combination.
  /// Uses Structure of Arrays (SoA) for better Burst/Job performance.
  /// </summary>
	public class RegionPlantPopulation : IDisposable
  {
    public NativeList<int> ProfileIdx;
    public NativeList<int> LeafRegionIdx;
    public NativeList<int> RootInRegionIdx;
    public NativeList<int> RootOutRegionIdx;
    public NativeList<int> CountMature;
    public NativeList<int> CountGrowing;
    public NativeList<int> CountSowing;

    /// <summary>
    /// Sum of RimWorld's Plant.GrowthRate over the group — the product of the fertility,
    /// temperature, light, noxious haze and drought factors, and zero when blighted, out of season
    /// or below growMinGlow. Drives the forward (photosynthetic) direction of the reaction, so gas
    /// exchange tracks actual carbon fixation and stops in the dark.
    /// </summary>
    public NativeList<float> SumGrowthRate;

    /// <summary>
    /// Sum of Plant.Growth (0..1 maturity) over the group, used as a standing-biomass proxy.
    /// Drives respiration, which continues whether or not the plant is growing.
    /// </summary>
    public NativeList<float> SumBiomass;

    /// <summary>
    /// SumGrowthRate split by how it answers to metabolic efficiency e. The plant patches scale
    /// fertility by e, and vanilla's fertility factor is f*s + (1 - s), so a plant's growth is
    /// e*Fertile + Fixed (times the starvation gate) rather than e times its rate: rice and potato,
    /// at sensitivity 0.4, keep 60% of their growth at zero fertility. Gas exchange follows the same
    /// curve so it tracks the food actually grown.
    /// </summary>
    public NativeList<float> SumGrowthFertile;
    public NativeList<float> SumGrowthFixed;

    public void Initialize(int regionStride, int profileCount)
    {
      int initialCapacity = regionStride * profileCount;
      ProfileIdx = new NativeList<int>(initialCapacity, Allocator.Persistent);
      LeafRegionIdx = new NativeList<int>(initialCapacity, Allocator.Persistent);
      RootInRegionIdx = new NativeList<int>(initialCapacity, Allocator.Persistent);
      RootOutRegionIdx = new NativeList<int>(initialCapacity, Allocator.Persistent);
      CountMature = new NativeList<int>(initialCapacity, Allocator.Persistent);
      CountGrowing = new NativeList<int>(initialCapacity, Allocator.Persistent);
      CountSowing = new NativeList<int>(initialCapacity, Allocator.Persistent);
      SumGrowthRate = new NativeList<float>(initialCapacity, Allocator.Persistent);
      SumBiomass = new NativeList<float>(initialCapacity, Allocator.Persistent);
      SumGrowthFertile = new NativeList<float>(initialCapacity, Allocator.Persistent);
      SumGrowthFixed = new NativeList<float>(initialCapacity, Allocator.Persistent);
    }

    public void Dispose()
    {
      if (ProfileIdx.IsCreated) ProfileIdx.Dispose();
      if (LeafRegionIdx.IsCreated) LeafRegionIdx.Dispose();
      if (RootInRegionIdx.IsCreated) RootInRegionIdx.Dispose();
      if (RootOutRegionIdx.IsCreated) RootOutRegionIdx.Dispose();
      if (CountMature.IsCreated) CountMature.Dispose();
      if (CountGrowing.IsCreated) CountGrowing.Dispose();
      if (CountSowing.IsCreated) CountSowing.Dispose();
      if (SumGrowthRate.IsCreated) SumGrowthRate.Dispose();
      if (SumBiomass.IsCreated) SumBiomass.Dispose();
      if (SumGrowthFertile.IsCreated) SumGrowthFertile.Dispose();
      if (SumGrowthFixed.IsCreated) SumGrowthFixed.Dispose();
    }
  }
}
