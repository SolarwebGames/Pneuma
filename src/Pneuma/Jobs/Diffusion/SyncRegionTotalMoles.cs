using SolarWeb.Pneuma.Constants;
using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Simd;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Fused sync + precompute pass. Replaces the former SyncRegionTotalMoles + PrecomputeRegionPhysics
  /// pair, eliminating a second full stream of the uMoles array.
  ///
  /// Two gas-outer / region-inner passes over the batch:
  ///   Pass 1 — accumulate TotalUMoles and mass-weighted totals.
  ///   Pass 2 — compute MolarFractions and Cp/Cv mixture fractions (uMoles hot in L1 from pass 1).
  /// Per-region finalize writes pressure, activity hysteresis, and derived physics.
  /// Derived-physics writes (SpeedOfSound, TFactor, etc.) are skipped for quiescent regions.
  /// </summary>
  [BurstCompile]
  public unsafe struct SyncAndPrecomputeRegions : IJobParallelForBatch
  {
    public const int MaxBatch = 128;

    [ReadOnly] public NativeArray<long> uMoles;
    [ReadOnly] public NativeArray<float> GasMolarMassesScaled;      // MolarMass * 1e-6f
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> InternalMassTemperatureK;
    [ReadOnly] public NativeArray<float> MolarHeatCapacityAtConstantPressure;
    [ReadOnly] public NativeArray<float> MolarHeatCapacityAtConstantVolume;
    [ReadOnly] public NativeArray<float> GasThermalConductivity;
    [ReadOnly] public NativeArray<bool> IsBurning;
    [ReadOnly] public NativeArray<long> LiquidUMoles;                // GasCount * RegionStride
    [ReadOnly] public NativeArray<long> SolidUMoles;                 // GasCount * RegionStride
    [ReadOnly] public NativeArray<float> CondensedMolarHeatCapacity; // [gas] J/mol/K
    [ReadOnly] public NativeArray<float> LiquidMolarVolume;          // [gas] m^3/mol
    [ReadOnly] public NativeArray<float> SolidMolarVolume;           // [gas] m^3/mol; optional
    [ReadOnly] public NativeArray<int> CondensableGasIndices;
    public int CondensableGasCount;
    public float AmbientTemp;

    // Every written array opts out of the parallel-for range check: the sentinel is scheduled as its
    // own one-element batch with IndexOffset, so its writes land outside the scheduled [0, 1) range.
    [NativeDisableParallelForRestriction] public NativeArray<long> TotalUMoles;
    [NativeDisableParallelForRestriction] public NativeArray<float> AverageMolarMass;
    [NativeDisableParallelForRestriction] public NativeArray<float> PressureKpa;
    [NativeDisableParallelForRestriction] public NativeArray<float> PreviousPressureKpa;
    [NativeDisableParallelForRestriction] public NativeArray<float> PreviousTemperatureK;
    [NativeDisableParallelForRestriction] public NativeArray<float> PreviousEnclosingTemperatureK;
    [NativeDisableParallelForRestriction] public NativeArray<float> PreviousInternalMassTemperatureK;
    [NativeDisableParallelForRestriction] public NativeArray<int> ActiveTicks;
    [NativeDisableParallelForRestriction] public NativeArray<bool> RegionIsActive;

    [NativeDisableParallelForRestriction] public NativeArray<float> InvTotalUMoles;
    [NativeDisableParallelForRestriction] public NativeArray<float> RegionSpeedOfSound;
    [NativeDisableParallelForRestriction] public NativeArray<float> RegionInvVolConst;
    [NativeDisableParallelForRestriction] public NativeArray<float> RegionTFactor;
    [NativeDisableParallelForRestriction] public NativeArray<float> MixtureMolarCp;
    [NativeDisableParallelForRestriction] public NativeArray<float> MixtureThermalConductivity;
    [NativeDisableParallelForRestriction] public NativeArray<float> CondensedHeatCapacity;
    [NativeDisableParallelForRestriction] public NativeArray<float> LiquidVolumeM3;
    [NativeDisableParallelForRestriction] public NativeArray<float> SolidVolumeM3;
    [NativeDisableParallelForRestriction] public NativeArray<float> MolarFractions;   // GasCount * RegionStride
    /// <summary>Optional: per-gas presence bits ORed in from every batch (RegionPhysics.GasPresentMask).</summary>
    [NativeDisableParallelForRestriction] public NativeArray<long> GasPresentMask;

    public int GasCount;
    public int RegionStride;
    public float PressureDirtyThreshold;
    public float TemperatureDirtyThreshold;
    public int HysteresisTicks;
    public int SentinelIndex;

    /// <summary>
    /// Added to every batch start index, so one struct can be scheduled over a sub-range that does
    /// not begin at 0 (the sentinel, which sits past the unused tail of the dynamic pool).
    /// </summary>
    public int IndexOffset;

    public void Execute(int startIndex, int count)
    {
      startIndex += IndexOffset;

      long* uMolesPtr = (long*)uMoles.GetUnsafeReadOnlyPtr();
      float* fractionsPtr = (float*)MolarFractions.GetUnsafePtr();

      long* tUMoles = stackalloc long[MaxBatch];
      float* tMass = stackalloc float[MaxBatch];
      float* tCp = stackalloc float[MaxBatch];
      float* tCv = stackalloc float[MaxBatch];
      float* tK = stackalloc float[MaxBatch];
      float* invTotal = stackalloc float[MaxBatch];

      for (int j = 0; j < count; j++) { tUMoles[j] = 0; tMass[j] = 0f; tCp[j] = 0f; tCv[j] = 0f; tK[j] = 0f; }

      // Pass 1: accumulate totals — gas-outer, region-inner for sequential uMoles reads.
      for (int g = 0; g < GasCount; g++)
      {
        int rowBase = g * RegionStride + startIndex;
        FluxKernels.AccumulateTotals(uMolesPtr + rowBase, tUMoles, tMass,
                                     GasMolarMassesScaled[g], count);
      }

      for (int j = 0; j < count; j++)
        invTotal[j] = tUMoles[j] > 0 ? 1f / (float)tUMoles[j] : 0f;

      // Liquid and solid heat capacity, and the room the liquid takes from the gas. Written for every
      // region, quiescent or not: a pool's contents change through phase change and transport, which
      // need not make the region dirty.
      float* tLiqVol = stackalloc float[MaxBatch];
      float* tSolVol = stackalloc float[MaxBatch];
      for (int j = 0; j < count; j++) { tLiqVol[j] = 0f; tSolVol[j] = 0f; }
      if (CondensedHeatCapacity.IsCreated && LiquidUMoles.IsCreated && SolidUMoles.IsCreated)
      {
        float* tCond = stackalloc float[MaxBatch];
        for (int j = 0; j < count; j++) tCond[j] = 0f;
        long* liqPtr = (long*)LiquidUMoles.GetUnsafeReadOnlyPtr();
        long* solPtr = (long*)SolidUMoles.GetUnsafeReadOnlyPtr();
        bool haveVolumes = LiquidMolarVolume.IsCreated;
        if (CondensableGasIndices.IsCreated)
        {
          for (int ci = 0; ci < CondensableGasCount; ci++)
          {
            int g = CondensableGasIndices[ci];
            int rowBase = g * RegionStride + startIndex;
            float cPerUMol = CondensedMolarHeatCapacity[g] * 1e-6f;
            float vPerUMol = haveVolumes ? LiquidMolarVolume[g] * 1e-6f : 0f;
            FluxKernels.AccumulateCondensedTotals(
                liqPtr + rowBase, solPtr + rowBase, tCond, tLiqVol, cPerUMol, vPerUMol, count);
          }
        }
        else
        {
          for (int g = 0; g < GasCount; g++)
          {
            int rowBase = g * RegionStride + startIndex;
            float cPerUMol = CondensedMolarHeatCapacity[g] * 1e-6f;
            float vPerUMol = haveVolumes ? LiquidMolarVolume[g] * 1e-6f : 0f;
            FluxKernels.AccumulateCondensedTotals(
                liqPtr + rowBase, solPtr + rowBase, tCond, tLiqVol, cPerUMol, vPerUMol, count);
          }
        }
        for (int j = 0; j < count; j++) CondensedHeatCapacity[startIndex + j] = tCond[j];
        if (LiquidVolumeM3.IsCreated)
          for (int j = 0; j < count; j++) LiquidVolumeM3[startIndex + j] = tLiqVol[j];

        // Ice: its own volume, which the gas loses as it does the liquid's. The kernel above counts
        // the solid's heat capacity but sizes only the liquid, so the solid's volume is summed here
        // from its own molar volume.
        if (SolidMolarVolume.IsCreated)
        {
          for (int g = 0; g < GasCount; g++)
          {
            float vPerUMol = SolidMolarVolume[g] * 1e-6f;
            if (vPerUMol <= 0f) continue;
            long* row = solPtr + (g * RegionStride + startIndex);
            for (int j = 0; j < count; j++)
              if (row[j] > 0) tSolVol[j] += row[j] * vPerUMol;
          }
        }
      }
      if (SolidVolumeM3.IsCreated)
        for (int j = 0; j < count; j++) SolidVolumeM3[startIndex + j] = tSolVol[j];

      // Pass 2: molar fractions + Cp/Cv/k — uMoles is hot in L1 from pass 1.
      bool haveK = GasThermalConductivity.IsCreated && MixtureThermalConductivity.IsCreated;
      for (int g = 0; g < GasCount; g++)
      {
        int rowBase = g * RegionStride + startIndex;
        if (haveK)
        {
          FluxKernels.MolarFractionsHeatAndConductivity(uMolesPtr + rowBase, fractionsPtr + rowBase, invTotal,
                                                        tCp, tCv, tK,
                                                        MolarHeatCapacityAtConstantPressure[g],
                                                        MolarHeatCapacityAtConstantVolume[g],
                                                        GasThermalConductivity[g], count);
        }
        else
        {
          FluxKernels.MolarFractionsAndHeat(uMolesPtr + rowBase, fractionsPtr + rowBase, invTotal,
                                            tCp, tCv,
                                            MolarHeatCapacityAtConstantPressure[g],
                                            MolarHeatCapacityAtConstantVolume[g], count);
        }
      }

      if (GasPresentMask.IsCreated)
      {
        long present = 0;
        if (GasCount > 64) present = -1L;
        else
        {
          for (int g = 0; g < GasCount; g++)
          {
            int* row = (int*)(fractionsPtr + g * RegionStride + startIndex);
            for (int j = 0; j < count; j++)
              if (row[j] != 0) { present |= 1L << g; break; }
          }
        }
        if (present != 0)
          System.Threading.Interlocked.Or(ref *(long*)GasPresentMask.GetUnsafePtr(), present);
      }

      const float Rf = 8.314462618f;
      float safeAmbient = math.max(AmbientTemp, 0.01f);

      for (int j = 0; j < count; j++)
      {
        int simIdx = startIndex + j;
        long totalUMoles = tUMoles[j];
        float totalMass = tMass[j];
        float volume = RegionVolumes[simIdx];
        float tempK = TemperatureK[simIdx];
        float enclosingTempK = EnclosingTemperatureK[simIdx];
        float internalMassTempK = InternalMassTemperatureK[simIdx];

        // The gas has whatever the liquid leaves it.
        float gasVolume = SolarWeb.Pneuma.MathA.LiquidMath.GasVolume(volume, tLiqVol[j] + tSolVol[j]);

        float pressureKpa = 0f;
        if (volume >= 0.001f)
          pressureKpa = (totalUMoles * 1e-6f * Rf * tempK) / (gasVolume * 1000f);

        float deltaP = math.abs(pressureKpa - PreviousPressureKpa[simIdx]);
        float deltaT = math.abs(tempK - PreviousTemperatureK[simIdx]);
        float deltaET = math.abs(enclosingTempK - PreviousEnclosingTemperatureK[simIdx]);
        float deltaIT = math.abs(internalMassTempK - PreviousInternalMassTemperatureK[simIdx]);

        PreviousTemperatureK[simIdx] = tempK;
        PreviousEnclosingTemperatureK[simIdx] = enclosingTempK;
        PreviousInternalMassTemperatureK[simIdx] = internalMassTempK;

        bool isDirty = deltaP > PressureDirtyThreshold
                    || deltaT > TemperatureDirtyThreshold
                    || deltaET > TemperatureDirtyThreshold
                    || deltaIT > TemperatureDirtyThreshold
                    || IsBurning[simIdx] || simIdx == SentinelIndex;
        int priorActiveTicks = ActiveTicks[simIdx];

        if (isDirty) ActiveTicks[simIdx] = HysteresisTicks;
        else if (priorActiveTicks > 0) ActiveTicks[simIdx]--;

        RegionIsActive[simIdx] = volume > 0f;
        TotalUMoles[simIdx] = totalUMoles;
        PressureKpa[simIdx] = pressureKpa;
        PreviousPressureKpa[simIdx] = pressureKpa;
        AverageMolarMass[simIdx] = totalUMoles > 0
            ? totalMass / (totalUMoles * 1e-6f) : 28.97f;

        // Derived-physics outputs only need updating when the region is active — but an inactive
        // region's derived physics is still READ from outside it. RegionInvVolConst and
        // RegionTFactor feed PrecomputeFacePhysics and the destination-headroom limit in
        // ComputeRegionGasDiffusion for every face that touches this region, whichever side is
        // active.
        //
        // A region that is empty and thermally static is never dirty: its pressure is 0 and stays
        // 0, and its temperature does not move. Without the uninitialised check below it therefore
        // keeps the zeros it was allocated with forever, and a zero InvVolConst reads as "this
        // region can absorb nothing" — so a hard-vacuum room could never be refilled from the
        // outdoors, however large the pressure gap. Measured before this fix: a room seeded with
        // 0 or 1000 µmol never gained a single micromole across an open sentinel face, while the
        // same room seeded with 1 mol filled to ambient normally.
        bool derivedUninitialised = volume > 0.001f && RegionInvVolConst[simIdx] <= 0f;
        if (!isDirty && priorActiveTicks == 0 && !derivedUninitialised) continue;

        InvTotalUMoles[simIdx] = invTotal[j];

        float gamma = tCp[j] / math.max(tCv[j], 0.0001f);
        float molarMass = math.max(AverageMolarMass[simIdx], 1f);
        RegionSpeedOfSound[simIdx] = math.sqrt(gamma * AtmosphereConstants.R1K * math.max(tempK, 0.01f) / molarMass);

        float tRatio = math.max(tempK, 0.01f) / safeAmbient;
        RegionTFactor[simIdx] = math.pow(tRatio, 0.75f);
        RegionInvVolConst[simIdx] = volume > 0.001f ? (AtmosphereConstants.Rf / gasVolume) : 0f;
        MixtureMolarCp[simIdx] = tCp[j];
        if (haveK) MixtureThermalConductivity[simIdx] = tK[j];
      }
    }
  }
}
