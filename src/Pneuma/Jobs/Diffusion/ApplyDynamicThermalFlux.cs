using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Applies convective counterflow across dynamic faces to the gas on each side. Sequential: dynamic
  /// faces are few and can write into static regions already touched by ApplyRegionThermalFlux.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyDynamicThermalFlux : IJob
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceThermalFlux;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float> TemperatureK;

    public int FaceCount;
    public int SentinelRegionIndex;

    public void Execute()
    {
      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          continue;

        float flux = FaceThermalFlux[fIdx];
        if (flux == 0f) continue;

        bool aIsSentinel = (iA == SentinelRegionIndex || iA < 0);
        bool bIsSentinel = (iB == SentinelRegionIndex || iB < 0);

        // Re-clamped against the live temperatures: faces are applied one after another, so an earlier
        // face may already have moved one of these regions toward the other. That clamp is exact
        // (CalculateMaxEquilibriumJoules), so both sides take the whole flux unbounded: capping one
        // side's step and not the other's created energy.
        float tA = aIsSentinel ? TemperatureK[SentinelRegionIndex] : TemperatureK[iA];
        float tB = bIsSentinel ? TemperatureK[SentinelRegionIndex] : TemperatureK[iB];

        float capA = aIsSentinel ? 0f
          : ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], tA, condensedCapacity: CondensedJK(iA));
        float capB = bIsSentinel ? 0f
          : ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], tB, condensedCapacity: CondensedJK(iB));

        float maxFlux = ThermalMath.CalculateMaxEquilibriumJoules(tA, tB, capA, capB, aIsSentinel, bIsSentinel);
        flux = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);

        if (!aIsSentinel)
        {
          float temp = TemperatureK[iA];
          ThermalMath.ApplyHeatExact(ref temp, (float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], -flux, condensedCapacity: CondensedJK(iA));
          TemperatureK[iA] = temp;
        }

        if (!bIsSentinel)
        {
          float temp = TemperatureK[iB];
          ThermalMath.ApplyHeatExact(ref temp, (float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], flux, condensedCapacity: CondensedJK(iB));
          TemperatureK[iB] = temp;
        }
      }
    }
  }

  /// <summary>
  /// Applies solid conduction and radiation across dynamic faces to the node carrying each side, the
  /// dynamic counterpart of ApplyEnclosingFaceThermalFlux. Sequential for the same reason as
  /// <see cref="ApplyDynamicThermalFlux"/>, and must run after the static apply.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ApplyDynamicSolidThermalFlux : IJob
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<byte> FaceType;
    [ReadOnly] public NativeArray<float> FaceSolidThermalFlux;
    [ReadOnly] public NativeArray<float> FaceRadiativeFlux;

    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    public NativeArray<float> TemperatureK;
    public NativeArray<float> EnclosingTemperatureK;

    public int FaceCount;
    public int SentinelRegionIndex;

    public void Execute()
    {
      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          continue;

        float solid = FaceSolidThermalFlux[fIdx];
        float radiative = FaceRadiativeFlux[fIdx];
        if (solid == 0f && radiative == 0f) continue;

        bool vessel = ThermalMath.IsVesselFace(FaceType[fIdx]);

        ApplyToSide(iA, -solid, -radiative, false);
        ApplyToSide(iB, solid, radiative, vessel);
      }
    }

    private void ApplyToSide(int region, float solidJoules, float radiativeJoules, bool isAirSideOfVessel)
    {
      if (region < 0 || region >= SentinelRegionIndex) return;

      float shellCapacity = EnclosingThermalCapacity[region];
      float shellJoules = 0f;
      float gasJoules = 0f;

      if (ThermalMath.UsesShellNode(shellCapacity, isAirSideOfVessel)) shellJoules += solidJoules;
      else gasJoules += solidJoules;

      if (ThermalMath.UsesShellNode(shellCapacity, false)) shellJoules += radiativeJoules;
      else gasJoules += radiativeJoules;

      if (shellJoules != 0f)
      {
        float shellTemp = EnclosingTemperatureK[region];
        ThermalMath.ApplyStructureHeatExact(ref shellTemp, shellCapacity, shellJoules);
        EnclosingTemperatureK[region] = shellTemp;
      }

      if (gasJoules != 0f)
      {
        float gasTemp = TemperatureK[region];
        ThermalMath.ApplyHeatExact(ref gasTemp, (float)TotalUMoles[region], RegionVolumes[region], MixtureMolarCp[region], gasJoules, condensedCapacity: CondensedJK(region));
        TemperatureK[region] = gasTemp;
      }
    }
  }
}
