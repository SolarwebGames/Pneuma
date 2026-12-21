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
    [ReadOnly] public NativeArray<float> FaceFanSpeed;

    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>Per region, heat capacity (J/K) of the liquid and solid it holds, which share the gas node's temperature.</summary>
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    private float CondensedJK(int region) => CondensedHeatCapacity.IsCreated ? CondensedHeatCapacity[region] : 0f;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> RegionJetStirringUMolPerS;
    public int DynamicRegionPoolStart;

    /// <summary>
    /// Under-relaxation for faces scheduled without region face lists (the dynamic faces), so that
    /// summing a region's faces in the Jacobi apply job cannot overshoot equilibrium. Static faces
    /// use the exact per-region stability factor instead (see StabilityFactor).
    /// </summary>
    private const float FaceRelaxation = 0.5f;

    /// <summary>
    /// Optional per-region face lists (static faces). When bound, each face's flux is scaled by the
    /// stability factor of the stiffer of its two regions, so a region with many faces approaches
    /// its neighbours without overshooting them however strong the exchange. Unbound (the dynamic
    /// face path), the fixed <see cref="FaceRelaxation"/> applies instead.
    /// </summary>
    [ReadOnly] public NativeArray<int> RegionFaceOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<int> RegionFaceIndices;

    public float TimeStep;
    public int SentinelRegionIndex;

    /// <summary>
    /// Volume (m^3) to credit the sentinel with when computing its molar density for convection.
    /// Its TotalUMoles is quoted for a single cell and it carries no RegionVolumes entry. Passed in
    /// rather than read from AtmosphereGrid.DefaultCellVolume because this assembly only references
    /// SolarWeb.Pneuma.Shared, not Simulation.
    /// </summary>
    public float SentinelCellVolume;

    [NativeDisableParallelForRestriction] public NativeArray<float> FaceThermalFlux;

    /// <summary>
    /// Which pass this schedule runs when the per-face/per-region caches are bound (static faces):
    /// <see cref="PassConductance"/> fills <see cref="FaceConductanceCache"/> per face,
    /// <see cref="PassStability"/> fills <see cref="RegionPhiCache"/> per region from those values, and
    /// <see cref="PassFlux"/> (the default) computes the flux. Without the caches every face recomputed
    /// the conductance of all faces of both its regions (quadratic in region degree); the cached
    /// passes sum the same values in the same order, so the result is bit-identical.
    /// </summary>
    public int Pass;
    public const int PassFlux = 0, PassConductance = 1, PassStability = 2;

    [NativeDisableParallelForRestriction] public NativeArray<float> FaceConductanceCache;
    [NativeDisableParallelForRestriction] public NativeArray<float> RegionPhiCache;
    /// <summary>Regions [0, PhiCacheCount) have <see cref="RegionPhiCache"/> filled; others compute it directly.</summary>
    public int PhiCacheCount;

    public void Execute(int index)
    {
      switch (Pass)
      {
        case PassConductance:
          FaceConductanceCache[index] = Conductance(index);
          return;
        case PassStability:
          RegionPhiCache[index] = StabilityFactor(index, index == SentinelRegionIndex ? 0f : Capacity(index));
          return;
        default:
          ExecuteFlux(index);
          return;
      }
    }

    private float FaceConductance(int fIdx) => FaceConductanceCache.IsCreated ? FaceConductanceCache[fIdx] : Conductance(fIdx);

    private float Phi(int r, float cap) =>
      RegionPhiCache.IsCreated && r >= 0 && r < PhiCacheCount ? RegionPhiCache[r] : StabilityFactor(r, cap);

    private void ExecuteFlux(int fIdx)
    {
      float g = FaceConductance(fIdx);
      if (g <= 0f)
      {
        FaceThermalFlux[fIdx] = 0f;
        return;
      }

      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];
      float tA = TemperatureK[iA];
      float tB = TemperatureK[iB];
      bool aIsSentinel = iA == SentinelRegionIndex;
      bool bIsSentinel = iB == SentinelRegionIndex;

      float flux = g * TimeStep * (tA - tB);

      float capA = aIsSentinel ? 0f : Capacity(iA);
      float capB = bIsSentinel ? 0f : Capacity(iB);
      float maxFlux = ThermalMath.CalculateMaxEquilibriumJoules(tA, tB, capA, capB, aIsSentinel, bIsSentinel);

      if (RegionFaceOffsets.IsCreated)
      {
        // Stability across all of a region's faces at once. With S = G_r dt / C_r (G_r the region's
        // total face conductance) the explicit update moves the region S of the way toward the
        // conductance-weighted mean of its neighbours: exact and monotone while S <= 1, overshooting
        // past it beyond. phi = min(1, 1/S) leaves stable regions untouched, so steady states (a
        // source feeding a sink through the face) keep their true G, and stops a stiff region at
        // that mean instead of past it. Both regions read this one stored value, so energy is
        // conserved; the stiffer side governs.
        float phi = math.min(Phi(iA, capA), Phi(iB, capB));
        FaceThermalFlux[fIdx] = ThermalMath.ClampToEquilibriumFlux(flux * phi, maxFlux);
        return;
      }

      // No face lists (dynamic faces): the per-face clamp plus a fixed under-relaxation, since the
      // apply job is Jacobi and sums a region's faces. A factor rather than a post-hoc clamp keeps
      // the pairing that conserves energy.
      FaceThermalFlux[fIdx] = ThermalMath.ClampToEquilibriumFlux(flux, maxFlux) * FaceRelaxation;
    }

    private float Capacity(int r) => ThermalMath.GetRegionThermalCapacity(
        (float)TotalUMoles[r], RegionVolumes[r], MixtureMolarCp[r], TemperatureK[r], condensedCapacity: CondensedJK(r));

    /// <summary>(1 - e^-S) / S for S = (summed face conductance of the region) x dt / capacity; 1 for the sentinel.</summary>
    private float StabilityFactor(int r, float cap)
    {
      if (r == SentinelRegionIndex || r < 0 || r >= DynamicRegionPoolStart || r >= RegionFaceOffsets.Length) return 1f;
      if (cap <= 1e-6f) return 0f;
      int off = RegionFaceOffsets[r];
      int cnt = RegionFaceCounts[r];
      float gSum = 0f;
      for (int i = 0; i < cnt; i++)
        gSum += FaceConductance(RegionFaceIndices[off + i]);
      float sN = gSum * TimeStep / cap;
      return sN <= 1f ? 1f : 1f / sN;
    }

    /// <summary>
    /// Heat-exchange conductance of a face (J/K per simulated second, on the game-day clock): the
    /// counterflow molar rate times the carrying gas's Cp. Zero for a face that cannot convect.
    /// </summary>
    private float Conductance(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      if (iA < 0 || iB < 0 || iA > SentinelRegionIndex || iB > SentinelRegionIndex
          || (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
          || FaceGasPermeability[fIdx] <= 0f)
        return 0f;

      float tA = TemperatureK[iA];
      float tB = TemperatureK[iB];

      // Equilibrium deadband. Convection and the equilibrium clamp both ride (tA - tB), so beneath
      // this the face is settled and everything below evaluates to noise — which the apply job would
      // still spend a tick applying, and which can keep a region from ever settling. Symmetric, so no
      // energy is created or destroyed.
      if (math.abs(tA - tB) < ThermalMath.ThermalDeadbandK)
        return 0f;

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

      // Turbulent HVAC jet entrainment: active gas vents/pumps moving air in or out of a room
      // region stir the surrounding room air (~4x their own molar flow) across wide-open interior
      // room boundaries (>= 2.5 m², i.e. at least one full open tile, never 1 m² pipe/tank ports).
      bool aIsSentinel = iA == SentinelRegionIndex;
      bool bIsSentinel = iB == SentinelRegionIndex;
      if (!aIsSentinel && !bIsSentinel && FaceFlowDirection[fIdx] == 0
          && FaceSurfaceArea[fIdx] >= 2.5f && openness >= 0.5f && RegionJetStirringUMolPerS.IsCreated)
      {
        const float JetEntrainmentFactor = 4f;
        float stirA = iA < DynamicRegionPoolStart ? RegionJetStirringUMolPerS[iA] : 0f;
        float stirB = iB < DynamicRegionPoolStart ? RegionJetStirringUMolPerS[iB] : 0f;
        forced = math.max(forced, (stirA + stirB) * JetEntrainmentFactor * openness);
      }

      if (FaceFanSpeed.IsCreated && FaceFlowDirection[fIdx] == 0 && openness > 0f && hotVolume > 1e-6f)
      {
        float fanSpeed = FaceFanSpeed[fIdx];
        if (fanSpeed > 0f)
        {
          float hotDensityUMolM3 = (float)TotalUMoles[hot] / hotVolume;
          float fanEntrain = fanSpeed * FaceSurfaceArea[fIdx] * openness * hotDensityUMolM3 * 0.25f;
          forced = math.max(forced, fanEntrain);
        }
      }

      float exchangeUMoles = ThermalMath.CalculateConvectiveExchangeUMoles(
          tA, tB, FaceSurfaceArea[fIdx], (float)TotalUMoles[hot], hotVolume, forced, openness);

      // Cp of the gas actually doing the carrying, i.e. the warm side's mixture.
      // Heat transfer runs on the game-day clock (ThermalMath.PhysicalSecondsPerSimSecond).
      return exchangeUMoles * 1e-6f * MixtureMolarCp[hot] * ThermalMath.PhysicalSecondsPerSimSecond;
    }
  }
}
