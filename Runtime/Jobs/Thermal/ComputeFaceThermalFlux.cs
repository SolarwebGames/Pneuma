using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

using SolarWeb.Pneuma.MathA;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  /// <summary>
  /// Convective counterflow between the gas of two regions: warm air crossing a permeable face while
  /// an equal amount of cold air comes back, moving heat but no net mass. Advective heat from net mass
  /// transport is applied separately by ApplyRegionAdvectiveThermal.
  ///
  /// This is the only gas-to-gas heat path across a face. Conduction runs through solid structure,
  /// shell to shell, in ComputeEnclosingFaceThermalFlux, and radiation leaves from surfaces in
  /// ComputeFaceRadiativeFlux; a room's air reaches either only through its surface films in
  /// ComputeStructureAndMassGasThermalExchange. This job once also conducted gas-to-gas through every
  /// face, walls included, which gave heat a second parallel route through the same wall.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeFaceThermalFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;

    // A face with no gas path cannot convect, and a fan set on the face stirs the air even with no
    // temperature gradient to drive a plume.
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;

    /// <summary>
    /// Under-relaxation applied to every face's flux so that summing a region's faces in the Jacobi
    /// apply job cannot overshoot equilibrium. See the note at the end of Execute for why this is a
    /// constant rather than a per-region face count. Raise toward 1 for snappier heat transfer,
    /// lower it if regions start oscillating.
    /// </summary>
    private const float FaceRelaxation = 0.5f;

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

      if (iA < 0 || iB < 0 || iA > SentinelRegionIndex || iB > SentinelRegionIndex
          || (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          || FaceGasPermeability[fIdx] <= 0f)
      {
        FaceThermalFlux[fIdx] = 0f;
        return;
      }

      float tA = TemperatureK[iA];
      float tB = TemperatureK[iB];

      // Equilibrium deadband. Convection and the equilibrium clamp both ride (tA - tB), so beneath
      // this the face is settled and everything below evaluates to noise — which the apply job would
      // still spend a tick applying, and which can keep a region from ever settling. Symmetric, so no
      // energy is created or destroyed.
      if (math.abs(tA - tB) < ThermalMath.ThermalDeadbandK)
      {
        FaceThermalFlux[fIdx] = 0f;
        return;
      }

      int hot = (tA > tB) ? iA : iB;

      // A directional pump moves net mass and is already accounted for as advection; only a face
      // with no flow direction is a stirring fan.
      float forced = (FaceFlowDirection[fIdx] == 0) ? FaceActivePumpRate[fIdx] : 0f;

      // The sentinel's TotalUMoles is quoted for a single cell and it carries no region volume, so
      // give it the standard cell volume rather than dividing by zero. In vacuum its mole count is ~0
      // anyway, which correctly yields no convection.
      float hotVolume = (hot == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[hot];

      // Circulation scales with how open the face is, not just its area. A near-sealed door must not
      // convect like an open doorway.
      float openness = ThermalMath.CalculateFaceOpenness(FaceGasPermeability[fIdx], FaceSurfaceArea[fIdx]);

      float exchangeUMoles = ThermalMath.CalculateConvectiveExchangeUMoles(
          tA, tB, FaceSurfaceArea[fIdx], (float)TotalUMoles[hot], hotVolume, forced, openness);

      // Cp of the gas actually doing the carrying, i.e. the warm side's mixture.
      float flux = exchangeUMoles * 1e-6f * MixtureMolarCp[hot] * (tA - tB) * TimeStep;

      bool aIsSentinel = iA == SentinelRegionIndex;
      bool bIsSentinel = iB == SentinelRegionIndex;

      float capA = aIsSentinel ? 0f
        : ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iA], RegionVolumes[iA], MixtureMolarCp[iA], tA, condensedCapacity: CondensedJK(iA));
      float capB = bIsSentinel ? 0f
        : ThermalMath.GetRegionThermalCapacity((float)TotalUMoles[iB], RegionVolumes[iB], MixtureMolarCp[iB], tB, condensedCapacity: CondensedJK(iB));

      float maxFlux = ThermalMath.CalculateMaxEquilibriumFlux(tA - tB, capA, capB, aIsSentinel, bIsSentinel);
      flux = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux);

      // Under-relax the shared value.
      //
      // The clamp above bounds one face to a full equilibration, but ApplyRegionThermalFlux is Jacobi
      // and sums a region's faces, so without some damping a region with k faces could move k times
      // further than the gap to the most extreme thing it touches.
      //
      // Damping has to be applied here, to the one stored value, rather than to a region's summed
      // total in the apply job. Conservation rests on the pairing: A loses exactly what B gains
      // because both read this number. Clamping one region's total afterwards truncates its side only
      // — the neighbour never learns and still applies the full amount, so energy is created or
      // destroyed on every tick the clamp engages. That is why this is a factor and not a clamp.
      //
      // A fixed factor, NOT a per-region face-count divisor: dividing by how connected a room happens
      // to be is not a physical quantity, and in practice it switched heat transfer off outright.
      FaceThermalFlux[fIdx] = flux * FaceRelaxation;
    }
  }
}
