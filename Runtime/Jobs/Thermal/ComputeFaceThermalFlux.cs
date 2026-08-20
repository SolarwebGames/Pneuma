using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.Constants;
using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeFaceThermalFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceThermalConductivity;
    [ReadOnly] public NativeArray<float> RegionPressureKpa;

    // Convective counterflow inputs. A face with no gas path cannot convect, and a fan set on the
    // face stirs the air even with no temperature gradient to drive a plume.
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<float> InternalMassThermalCapacity;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;

    public float TimeStep;
    public int SentinelRegionIndex;

    /// <summary>
    /// Volume (m^3) to credit the sentinel with when computing its molar density for convection.
    /// Its TotalUMoles is quoted for a single cell and it carries no RegionVolumes entry. Passed in
    /// rather than read from AtmosphereGrid.DefaultCellVolume because this assembly only references
    /// SolarWeb.Pneuma.Shared, not Simulation.
    /// </summary>
    public float SentinelCellVolume;

    [WriteOnly] public NativeArray<float> FaceThermalFlux;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
      {
        FaceThermalFlux[fIdx] = 0f;
        return;
      }

      float tA = TemperatureK[iA];
      float tB = TemperatureK[iB];

      // Equilibrium deadband. Conduction, convection and the equilibrium clamp all ride (tA - tB),
      // so beneath this the face is at thermal equilibrium and every term below evaluates to
      // noise — which ApplyRegionThermalFlux would still spend a tick applying, and which can keep
      // a region from ever settling. Sits 50x below TemperatureDirtyThreshold so a real gradient
      // is never masked, and is symmetric, so no energy is created or destroyed.
      //
      // Checked up front rather than at the write so a settled face also skips the convective
      // math below — that is where the per-face cost lives.
      if (math.abs(tA - tB) < ThermalMath.ThermalDeadbandK)
      {
        FaceThermalFlux[fIdx] = 0f;
        return;
      }

      // Conduction (Fourier's Law), plus the convective counterflow below. Advective heat from net
      // mass transport is applied separately by ApplyRegionAdvectiveThermal using the pre-tick
      // PreviousTemperatureK snapshot; convection moves no net mass, so it belongs here.
      float avgPressure = (RegionPressureKpa[iA] + RegionPressureKpa[iB]) * 0.5f;
      // Efficiency represents gas-mediated conduction. We maintain a floor of 0.01 (1%) 
      // to represent structural conduction through the physical medium (walls, floors).
      float efficiency = math.clamp(avgPressure / AtmosphereConstants.StandardAtmosphereKpa, 0.01f, 1.0f);
      float flux = FaceThermalConductivity[fIdx] * (tA - tB) * TimeStep * efficiency;

      // Convective counterflow. Conduction alone is ~0.16 W/K across a cell face, so without this
      // a heater's output stays trapped in its own tile. Gated on gas permeability: a sealed wall
      // still conducts, but nothing circulates through it.
      int hot = (tA > tB) ? iA : iB;
      if (FaceGasPermeability[fIdx] > 0f && MixtureMolarCp.IsCreated
          && TotalUMoles.IsCreated && RegionVolumes.IsCreated
          && hot >= 0 && hot < MixtureMolarCp.Length)
      {
        // A directional pump moves net mass and is already accounted for as advection; only a
        // face with no flow direction is a stirring fan.
        float forced = (FaceFlowDirection[fIdx] == 0) ? FaceActivePumpRate[fIdx] : 0f;

        // The sentinel's TotalUMoles is quoted for a single cell and it carries no region volume,
        // so give it the standard cell volume rather than dividing by zero. In vacuum its mole
        // count is ~0 anyway, which correctly yields no convection.
        float hotVolume = (hot == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[hot];

        // Circulation scales with how open the face is, not just its area. A sealed wall already
        // conducts without circulating; a near-sealed door must behave the same way rather than
        // convecting like an open doorway.
        float openness = ThermalMath.CalculateFaceOpenness(
            FaceGasPermeability[fIdx], FaceSurfaceArea[fIdx]);

        float exchangeUMoles = ThermalMath.CalculateConvectiveExchangeUMoles(
            tA, tB, FaceSurfaceArea[fIdx],
            (float)TotalUMoles[hot], hotVolume, forced, openness);

        // Cp of the gas actually doing the carrying, i.e. the warm side's mixture.
        flux += exchangeUMoles * 1e-6f * MixtureMolarCp[hot] * (tA - tB) * TimeStep;
      }

      if (MixtureMolarCp.IsCreated && TotalUMoles.IsCreated && RegionVolumes.IsCreated)
      {
        // Only the true sentinel is an infinite reservoir. Virtual holder/pipe regions
        // have no RimWorld room (RegionToRoomIndex == -1) but are finite-capacity regions
        // that must still exchange heat with the outdoor sentinel — do not treat them as
        // sentinels here.
        bool aIsSentinel = (iA == SentinelRegionIndex || iA < 0);
        bool bIsSentinel = (iB == SentinelRegionIndex || iB < 0);

        float capA = 0f;
        float capB = 0f;

        if (!aIsSentinel && iA >= 0 && iA < MixtureMolarCp.Length)
        {
          float structCapA = (EnclosingThermalCapacity.IsCreated && iA < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[iA] + InternalMassThermalCapacity[iA]) : 0f;
          capA = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], tA, structCapA);
        }

        if (!bIsSentinel && iB >= 0 && iB < MixtureMolarCp.Length)
        {
          float structCapB = (EnclosingThermalCapacity.IsCreated && iB < EnclosingThermalCapacity.Length) ? (EnclosingThermalCapacity[iB] + InternalMassThermalCapacity[iB]) : 0f;
          capB = ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], tB, structCapB);
        }

        float maxFlux = ThermalMath.CalculateMaxEquilibriumFlux(tA - tB, capA, capB, aIsSentinel, bIsSentinel);
        flux = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);
      }

      FaceThermalFlux[fIdx] = flux;
    }
  }
}