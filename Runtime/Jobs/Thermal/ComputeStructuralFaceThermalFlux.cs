using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Solid conduction across a face, from one region's structural shell to the next.
  ///
  /// A region's shell is its roof, floor and share of the walls around it. Heat crosses a wall by
  /// conducting through the wall, so this is the path joining the rooms on either side of it, and a
  /// room to the outdoors. The gas on each side reaches it only through its own surface film. Face
  /// conductance is the series conductance of the solid a face crosses (k·A/t for each cell), with no
  /// air in it.
  ///
  /// Toward the sentinel an outdoor surface film sits in series and vanishes with outdoor pressure,
  /// so in vacuum a hull conducts only as far as its own skin and radiation
  /// (<see cref="ComputeFaceRadiativeFlux"/>) carries the heat on. See
  /// <see cref="ThermalMath.OutdoorBoundaryConductance"/>.
  ///
  /// Vessel faces (<see cref="ThermalMath.VesselFaceType"/>) couple a pipe or tank wall to the air of
  /// the space it sits in. Their conductance is a surface film authored at one atmosphere and scaled
  /// by that air's pressure.
  ///
  /// A region with no shell falls back to its gas node, so a face always has somewhere to put its
  /// heat. ApplyEnclosingFaceThermalFlux and ApplyDynamicSolidThermalFlux make the same choice through
  /// <see cref="ThermalMath.UsesShellNode"/>.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeEnclosingFaceThermalFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;

    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceThermalConductivity;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;
    [ReadOnly] public NativeArray<byte> FaceType;

    public float TimeStep;
    public int SentinelRegionIndex;

    [WriteOnly] public NativeArray<float> EnclosingFaceThermalFlux;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      float conductance = FaceThermalConductivity[fIdx];

      if (iA < 0 || iB < 0 || iA > SentinelRegionIndex || iB > SentinelRegionIndex
          || (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          || conductance <= 0f)
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        return;
      }

      byte faceType = FaceType[fIdx];
      bool vessel = faceType == ThermalMath.VesselFaceType;
      bool aIsSentinel = iA == SentinelRegionIndex;
      bool bIsSentinel = iB == SentinelRegionIndex;

      if (vessel)
      {
        // RegionB is the air around the vessel — a room, or the outdoors — and its film carries the face.
        conductance *= ThermalMath.FilmPressureFactor(RegionPressureKpa[iB]);
      }
      else if (aIsSentinel || bIsSentinel)
      {
        conductance = ThermalMath.OutdoorBoundaryConductance(
            conductance, FaceSurfaceArea[fIdx], RegionPressureKpa[SentinelRegionIndex], faceType);
      }

      if (conductance <= 0f)
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        return;
      }

      ResolveNode(iA, false, out float tA, out float capA);
      ResolveNode(iB, vessel, out float tB, out float capB);

      float dT = tA - tB;
      if (math.abs(dT) < ThermalMath.ThermalDeadbandK)
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        return;
      }

      float flux = conductance * dT * TimeStep;
      float maxFlux = ThermalMath.CalculateMaxEquilibriumFlux(dT, capA, capB, aIsSentinel, bIsSentinel);
      EnclosingFaceThermalFlux[fIdx] = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);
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
          (float)TotalUMoles[region], RegionVolumes[region], MixtureMolarCp[region], temperatureK);
    }
  }
}
