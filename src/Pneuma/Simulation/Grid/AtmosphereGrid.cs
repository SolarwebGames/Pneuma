using System;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using SolarWeb.Pneuma.Data;

namespace SolarWeb.Pneuma.Grid
{
  public class AtmosphereGrid : IDisposable
  {
    public const byte MASK_EXPOSED = 0x01;
    public const byte MASK_CLEAR_EXPOSED = 0xFE;
    public const float DefaultCellVolume = 2.5f;

    /// <summary>
    /// Maximum number of simultaneously active dynamic regions (split cells).
    /// Each uses one slot in the region pool at the end of every region buffer.
    /// </summary>
    public const int MaxDynRegions = 3000;

    public ExternalEnvironment AmbientEnvironment = null!;

    /// <summary>True when the outdoors is a liquid body rather than open air. See ExternalEnvironment.IsSubmerged.</summary>
    public bool SentinelSubmerged => AmbientEnvironment != null && AmbientEnvironment.IsSubmerged;

    /// <summary>
    /// Radiative sky sink temperature (K) for outdoor <c>RadiatorFaceType</c> faces when &gt; 0.
    /// Models an edge-on, low-α/high-ε spacecraft radiator radiating to the shadowed orbital sky
    /// (planet IR + deep space + daytime planetary albedo) while sunlit hulls, outdoor tanks and
    /// bare pipes still use <c>TemperatureK[SentinelRegionIndex]</c>. When &lt;= 0 (atmospheric
    /// maps), radiator faces fall back to <c>TemperatureK[SentinelRegionIndex]</c>.
    /// </summary>
    public float RadiatorSkyTemperatureK;

    public int SimCellCount;
    public int WorldCellCount;
    public int SimRegionCount;         // number of static regions built from the map
    public int DynamicRegionPoolStart; // = SimRegionCount; first dynamic slot index
    public int DynRegionCount;         // number of currently live dynamic regions

    /// <summary>
    /// One past the highest live dynamic slot. Every slot at or above it is free and fully reset, so
    /// region-range passes can stop at <see cref="LiveRegionEnd"/> instead of walking all
    /// <see cref="MaxDynRegions"/> pool slots every tick. Maintained by RegionGraphMutator.
    /// </summary>
    public int DynRegionHighWater;

    /// <summary>Exclusive end of the region range that can hold live gas (static + live dynamic). Excludes the sentinel.</summary>
    public int LiveRegionEnd => DynamicRegionPoolStart + DynRegionHighWater;

    /// <summary>Sentinel cell index (= SimCellCount). Cells mapped here have no sim data.</summary>
    public int SentinelCellIndex => SimCellCount;

    /// <summary>
    /// Sentinel region index. Shifted outward from the old SimRegionCount to leave room
    /// for the dynamic pool. Set by AtmosphereGridBuilder to DynamicRegionPoolStart + MaxDynRegions.
    /// </summary>
    public int SentinelRegionIndex;

    /// <summary>Advances once per tick's advective pass; stamps RegionPhysicsBuffer.AdvectedNetUMoles.</summary>
    public int AdvectionStamp;

    public int GasCount;

    /// <summary>Per gas, liquid molar volume (m^3/mol), for RecalculateRegionPressure's gas volume.</summary>
    public float[] GasLiquidMolarVolume = System.Array.Empty<float>();
    public float[] GasSolidMolarVolume = System.Array.Empty<float>();
    public int MapWidth;
    public int MapHeight;
    public int Stride;
    public int RegionStride;

    // ── Core Grid ──────────────────────────────────────────────────
    public GridLookups GridLookups = new();
    public WorldPhysicsBuffer WorldPhysicsBuffer = new();

    // ── Region Simulation ──────────────────────────────────────────
    public RegionPhysicsBuffer RegionPhysicsBuffer = new();
    public RegionGasComposition RegionGasComposition = new();
    public RegionFaceBuffer RegionFaceBuffer = new();
    public RegionStates RegionStates = new();
    public LiquidComposition LiquidComposition = new();
    public LiquidComposition SolidComposition = new();
    public GasStoichiometry GasStoichiometry = new();
    public PlantMetabolismRegistry PlantMetabolismRegistry = new();
    public RegionPlantPopulation RegionPlantPopulation = new();
    public RegionPlantStates RegionPlantStates = new();
    public TopologyBuffer TopologyBuffer = new();

    // ── Dynamic Simulation ─────────────────────────────────────────
    public DynamicRegionBuffer DynamicRegions = new();
    public DynamicFaceBuffer DynamicFaces = new();

    // ── Event Buffers ──────────────────────────────────────────────
    public AtmosphereEvents Events = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetRegionUMoleIndex(int gasIndex, int regionSimIndex) => (gasIndex * RegionStride) + regionSimIndex;

    /// <summary>
    /// World cell each static face to the outdoors opens at, for faces with no wall links to walk
    /// (an outdoor pipe vent). Set from RegionFaceLink.OutdoorWorldIndex by AtmosphereGridBuilder.
    /// </summary>
    public readonly System.Collections.Generic.Dictionary<int, int> FaceOutletCells = new();

    /// <summary>
    /// True for a cell of open air holding a plume. Such a region is outdoors: code asking "is this a
    /// room?" by comparing against <see cref="SentinelRegionIndex"/> has to ask this as well.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsOutdoorRegion(int regionIdx) =>
      regionIdx >= DynamicRegionPoolStart && regionIdx < SentinelRegionIndex
      && DynamicRegions.Outdoor.IsCreated && DynamicRegions.Outdoor[regionIdx - DynamicRegionPoolStart] == 1;

    /// <summary>True for the sentinel and for plume cells: anywhere under open air.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsOutdoors(int regionIdx) => regionIdx == SentinelRegionIndex || IsOutdoorRegion(regionIdx);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int GetSimIndex(int worldIdx)
    {
      if (worldIdx < 0 || worldIdx >= GridLookups.WorldToSimIndex.Length) return -2;
      return GridLookups.WorldToSimIndex[worldIdx];
    }

    public void RecalculateRegionPressure(int regionIdx)
    {
      if (regionIdx < 0 || regionIdx >= RegionStride) return;

      float volume = RegionPhysicsBuffer.RegionVolumes[regionIdx];
      if (volume < 0.001f)
      {
        RegionGasComposition.PressureKpa[regionIdx] = 0f;
        return;
      }

      long totalUMoles = 0;
      for (int g = 0; g < GasCount; g++)
      {
        totalUMoles += RegionGasComposition.uMoles[GetRegionUMoleIndex(g, regionIdx)];
      }
      RegionGasComposition.TotalUMoles[regionIdx] = totalUMoles;

      // Liquid takes room from the gas, as in SyncAndPrecomputeRegions.
      float liquidVolume = 0f;
      if (LiquidComposition.uMoles.IsCreated)
      {
        for (int g = 0; g < GasCount && g < GasLiquidMolarVolume.Length; g++)
        {
          long l = LiquidComposition.uMoles[GetRegionUMoleIndex(g, regionIdx)];
          if (l > 0) liquidVolume += l * 1e-6f * GasLiquidMolarVolume[g];
        }
      }
      if (RegionPhysicsBuffer.LiquidVolumeM3.IsCreated) RegionPhysicsBuffer.LiquidVolumeM3[regionIdx] = liquidVolume;

      // Ice takes its own (larger) volume from the gas too.
      float solidVolume = 0f;
      if (SolidComposition.uMoles.IsCreated)
      {
        for (int g = 0; g < GasCount && g < GasSolidMolarVolume.Length; g++)
        {
          long s = SolidComposition.uMoles[GetRegionUMoleIndex(g, regionIdx)];
          if (s > 0) solidVolume += s * 1e-6f * GasSolidMolarVolume[g];
        }
      }
      if (RegionPhysicsBuffer.SolidVolumeM3.IsCreated) RegionPhysicsBuffer.SolidVolumeM3[regionIdx] = solidVolume;
      double gasVolume = SolarWeb.Pneuma.MathA.LiquidMath.GasVolume(volume, liquidVolume + solidVolume);

      double moles = totalUMoles / 1e6;
      double pressurePa = (moles * SolarWeb.Pneuma.Constants.AtmosphereConstants.R * RegionPhysicsBuffer.TemperatureK[regionIdx]) / gasVolume;
      RegionGasComposition.PressureKpa[regionIdx] = (float)(pressurePa / 1000.0);
    }

    public XElement CaptureAtmosphereSnapshot(int worldIdx, Func<int, string> getGasName)
    {
      var root = new XElement("AtmosphereSnapshot");

      int regIdx = (worldIdx >= 0 && worldIdx < GridLookups.WorldToRegionIndex.Length)
        ? GridLookups.WorldToRegionIndex[worldIdx] : -1;
      if (regIdx < 0) regIdx = SentinelRegionIndex;

      var region = new XElement("Region", new XAttribute("index", regIdx));
      region.Add(new XAttribute("pressure", RegionGasComposition.PressureKpa[regIdx]));
      region.Add(new XAttribute("temperature", RegionPhysicsBuffer.TemperatureK[regIdx]));

      bool isDynamic = regIdx >= DynamicRegionPoolStart && regIdx < SentinelRegionIndex;
      if (isDynamic)
        region.Add(new XAttribute("dynamic", true));

      for (int g = 0; g < GasCount; g++)
      {
        long amt = RegionGasComposition.uMoles[g * RegionStride + regIdx];
        if (amt > 0)
        {
          region.Add(new XElement("Gas",
            new XAttribute("name", getGasName(g)),
            new XAttribute("uMol", amt)));
        }
      }
      root.Add(region);

      return root;
    }

    public void Dispose()
    {
      GridLookups.Dispose();
      WorldPhysicsBuffer.Dispose();
      TopologyBuffer.Dispose();
      RegionPhysicsBuffer.Dispose();
      RegionGasComposition.Dispose();
      RegionFaceBuffer.Dispose();
      RegionStates.Dispose();
      LiquidComposition.Dispose();
      SolidComposition.Dispose();
      GasStoichiometry.Dispose();
      PlantMetabolismRegistry.Dispose();
      RegionPlantPopulation.Dispose();
      RegionPlantStates.Dispose();

      DynamicRegions.Dispose();
      DynamicFaces.Dispose();
      Events.Dispose();
    }
  }
}