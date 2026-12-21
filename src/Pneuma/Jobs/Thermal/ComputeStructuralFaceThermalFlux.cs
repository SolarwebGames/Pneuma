using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Solid conduction across a face, from one region's structural shell to the next, and
  /// (when <see cref="FaceRadiativeFlux"/> is bound) thermal radiation P = ε·σ·A·(T_A⁴ − T_B⁴) in
  /// the same pass so each face's endpoints are resolved once.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeEnclosingFaceThermalFlux : IJobParallelFor
  {
    private const float StefanBoltzmann = 5.670374419e-8f;

    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<float> MixtureThermalConductivity;
    private float ThermalK(int region) => MixtureThermalConductivity.IsCreated ? MixtureThermalConductivity[region] : 0f;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;

    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceThermalConductivity;
    [ReadOnly] public NativeArray<float> FaceRadiativeConductivity;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;
    [ReadOnly] public NativeArray<byte> FaceType;

    public float TimeStep;
    public int SentinelRegionIndex;
    /// <summary>
    /// Radiative sink temperature (K) for outdoor <see cref="ThermalMath.RadiatorFaceType"/> faces
    /// when &gt; 0. When &lt;= 0, radiator faces use <c>TemperatureK[SentinelRegionIndex]</c>.
    /// </summary>
    public float RadiatorSkyTemperatureK;

    [WriteOnly] public NativeArray<float> EnclosingFaceThermalFlux;
    [WriteOnly] public NativeArray<float> FaceRadiativeFlux;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];
      bool computeRad = FaceRadiativeFlux.IsCreated;

      if (iA < 0 || iB < 0 || iA > SentinelRegionIndex || iB > SentinelRegionIndex
          || (iA == SentinelRegionIndex && iB == SentinelRegionIndex))
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        if (computeRad) FaceRadiativeFlux[fIdx] = 0f;
        return;
      }

      float area = FaceSurfaceArea[fIdx];
      float epsilon = computeRad ? FaceRadiativeConductivity[fIdx] : 0f;
      bool radActive = computeRad && epsilon > 0f && area > 0f;

      float conductance = FaceThermalConductivity[fIdx];
      byte faceType = FaceType[fIdx];
      bool vessel = ThermalMath.IsVesselFace(faceType);
      bool aIsSentinel = iA == SentinelRegionIndex;
      bool bIsSentinel = iB == SentinelRegionIndex;

      if (conductance > 0f)
      {
        if (vessel)
          conductance *= ThermalMath.FilmGasFactor(RegionPressureKpa[iB], MixtureMolarCp[iB], ThermalK(iB));
        else if (aIsSentinel || bIsSentinel)
          conductance = ThermalMath.OutdoorBoundaryConductance(
              conductance, area, RegionPressureKpa[SentinelRegionIndex], faceType);
      }

      bool solidActive = conductance > 0f;
      if (!solidActive && !radActive)
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        if (computeRad) FaceRadiativeFlux[fIdx] = 0f;
        return;
      }

      ResolveNode(iA, false, out float tA, out float capA);
      ResolveNode(iB, vessel && solidActive, out float tB, out float capB);

      // On vacuum orbital maps, station floors (underside) face the planet/space rather than
      // direct sunlight, so both their conductive and radiative sink is the shaded sky.
      bool shadedFloor = faceType == ThermalMath.FloorFaceType && RadiatorSkyTemperatureK > 0f;
      if (shadedFloor)
      {
        if (aIsSentinel) tA = RadiatorSkyTemperatureK;
        if (bIsSentinel) tB = RadiatorSkyTemperatureK;
      }

      if (solidActive)
      {
        float dT = tA - tB;
        if (math.abs(dT) < ThermalMath.ThermalDeadbandK)
        {
          EnclosingFaceThermalFlux[fIdx] = 0f;
        }
        else
        {
          // Heat transfer runs on the game-day clock (ThermalMath.PhysicalSecondsPerSimSecond).
          float flux = conductance * dT * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
          float maxFlux = ThermalMath.CalculateMaxEquilibriumJoules(tA, tB, capA, capB, aIsSentinel, bIsSentinel);
          EnclosingFaceThermalFlux[fIdx] = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);
        }
      }
      else
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
      }

      if (computeRad)
      {
        if (!radActive)
        {
          FaceRadiativeFlux[fIdx] = 0f;
        }
        else
        {
          float radTB = tB;
          float radCapB = capB;
          if (vessel && solidActive)
            ResolveNode(iB, false, out radTB, out radCapB);
          if ((faceType == ThermalMath.RadiatorFaceType || shadedFloor) && bIsSentinel && RadiatorSkyTemperatureK > 0f)
            radTB = RadiatorSkyTemperatureK;

          float tA4 = tA * tA * tA * tA;
          float tB4 = radTB * radTB * radTB * radTB;
          float radFlux = epsilon * StefanBoltzmann * area * (tA4 - tB4) * TimeStep * ThermalMath.PhysicalSecondsPerSimSecond;
          float maxRadFlux = ThermalMath.CalculateMaxEquilibriumJoules(tA, radTB, capA, radCapB, aIsSentinel, bIsSentinel);
          FaceRadiativeFlux[fIdx] = ThermalMath.ClampToEquilibriumFlux(radFlux, maxRadFlux);
        }
      }
    }

    /// <summary>Temperature and capacity of the node carrying a region's side of this face.</summary>
    private void ResolveNode(int region, bool isAirSideOfVessel, out float temperatureK, out float capacity)
    {
      if (region == SentinelRegionIndex)
      {
        temperatureK = TemperatureK[region];
        capacity = 0f; // Unused: CalculateMaxEquilibriumFlux treats the sentinel as unbounded.
        return;
      }

      if (ThermalMath.UsesShellNode(EnclosingThermalCapacity[region], isAirSideOfVessel))
      {
        temperatureK = EnclosingTemperatureK[region];
        capacity = ThermalMath.GetStructureThermalCapacity(EnclosingThermalCapacity[region], temperatureK);
        return;
      }

      temperatureK = TemperatureK[region];
      capacity = ThermalMath.GetRegionThermalCapacity(
          (float)TotalUMoles[region], RegionVolumes[region], MixtureMolarCp[region], temperatureK, condensedCapacity: CondensedJK(region));
    }
  }
}
