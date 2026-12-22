using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.Simd;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Applies the accumulated per-region flux deltas to the composition arrays, and zeroes each
  /// delta as it is consumed so the pending buffers start the next tick clean.
  ///
  /// Runs over every region that can hold gas (static + live dynamic slots), not the active list:
  /// the diffusion jobs compute flux for every face regardless of endpoint activity. If application
  /// were gated on activity, flux across an active↔inactive face would be applied on one side and
  /// left pending on the other, creating or destroying gas. Regions that receive a delta large enough
  /// to matter are woken via ActiveTicks — see <see cref="WakeMassFraction"/>.
  ///
  /// Zero-on-consume replaces the old per-tick clear pass. It holds because accumulation only writes
  /// regions referenced by a face, faces only reference live regions or the sentinel (which is never
  /// written), and every live region lies below the scheduled range end.
  ///
  /// Gas-outer / region-inner over each batch so the rows stream sequentially and vectorize. Liquid
  /// and solid rows are only visited for condensable gases; the others are always zero.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct ApplyConservativeRegionFlux : IJobParallelForBatch
  {
    public const int MaxBatch = 128;

    [NativeDisableParallelForRestriction] public NativeArray<long> PendingGasDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingLiquidDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingSolidDelta;

    [NativeDisableParallelForRestriction] public NativeArray<long> uMoles;
    [NativeDisableParallelForRestriction] public NativeArray<long> LiquidUMoles;
    [NativeDisableParallelForRestriction] public NativeArray<long> SolidUMoles;
    [NativeDisableParallelForRestriction] public NativeArray<long> RegionNetFlux;
    public NativeArray<int> ActiveTicks;
    public int HysteresisTicks;

    /// <summary>
    /// Fraction of a region's own gas inventory that has to move in one tick to keep it awake.
    ///
    /// Waking on <i>any</i> nonzero delta meant dormancy required the net mass change to be exactly
    /// zero in integer micromoles, which from an arbitrary starting state essentially never happens:
    /// the temperature gap decays exponentially and pressure chases it, so a settled pair of rooms
    /// trickles a micromole back and forth indefinitely and both ends stay permanently active. The
    /// dormancy optimisation then never engages at all.
    ///
    /// Relative rather than absolute because regions span several orders of magnitude in volume. A
    /// flat micromole figure that reads as negligible in a 250 m^3 tank is a 0.024 kPa-per-tick
    /// pressure swing in a 0.1 m^3 pipe segment — it would let pipes sleep while they were still
    /// moving. Since dP/P = dn/n at fixed temperature and volume, a relative mole threshold *is* a
    /// relative pressure threshold, so one number is correct at every scale. 1e-5 matches
    /// PressureDirtyThreshold (0.001 kPa) against atmospheric pressure, which is the equivalent
    /// convention SyncAndPrecomputeRegions already uses for the pressure-change test.
    ///
    /// This gates only the wake decision. Every delta is still applied in full — the gas path is
    /// mass-neutral only as a sum over species, so discarding small per-species deltas would invent
    /// a net mass flux. See the deadband discussion on ThermalMath.ThermalDeadbandK.
    /// </summary>
    public float WakeMassFraction;

    // Heat owed by condensed-phase transport (AccumulateRegionDiffusionFlux.BookCondensedMove).
    // Applied here because this job visits every live region, active or not, exactly as the deltas
    // that carried the heat are applied.
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedHeatJ;
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedArrivingJK;
    [NativeDisableParallelForRestriction] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<long> TotalUMolesSnapshot;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> MixtureMolarCp;
    /// <summary>
    /// Updated here with the capacity transport moved, so the thermal jobs later this tick divide
    /// their heat by what each region now holds. Left at the start-of-tick figure, a pipe that had
    /// just received a slug of liquid answered the next job's heat with the capacity of its gas alone.
    /// </summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> CondensedHeatCapacity;
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedCapacityDeltaJK;

    [ReadOnly] public NativeArray<int> CondensableGasIndices;
    public int CondensableGasCount;

    public int GasCount;
    public int RegionStride;

    /// <summary>
    /// Optional bit g set when gas g has a nonzero fraction in some region at this step's sync (see
    /// <see cref="SyncAndPrecomputeRegions.GasPresentMask"/>). An absent gas has zero micromoles in
    /// every region, and its flux rows are +/-0, which accumulation does not book, so its delta row
    /// is zero too. Applying a zero delta to a zero row changes nothing, so the row is skipped.
    /// </summary>
    [ReadOnly] public NativeArray<long> GasPresentMask;

    public void Execute(int startIndex, int count)
    {
      // Micromoles that actually moved, and the inventory to judge them against, per region.
      long* movedUMoles = stackalloc long[MaxBatch];
      long* totalUMoles = stackalloc long[MaxBatch];
      for (int j = 0; j < count; j++) { movedUMoles[j] = 0L; totalUMoles[j] = 0L; }

      long* pGasDelta = (long*)PendingGasDelta.GetUnsafePtr();
      long* pGas = (long*)uMoles.GetUnsafePtr();
      long* pNet = (long*)RegionNetFlux.GetUnsafePtr();

      long presentMask = GasPresentMask.IsCreated && GasCount <= 64 ? GasPresentMask[0] : -1L;
      for (int g = 0; g < GasCount; g++)
      {
        if (presentMask != -1L && ((presentMask >> g) & 1L) == 0) continue;
        long* d = pGasDelta + (g * RegionStride + startIndex);
        long* u = pGas + (g * RegionStride + startIndex);
        long* net = pNet + (g * RegionStride + startIndex);

        FluxKernels.ApplyGasRow(d, u, net, movedUMoles, totalUMoles, count);
      }

      if (CondensableGasCount > 0)
      {
        long* pLiqDelta = (long*)PendingLiquidDelta.GetUnsafePtr();
        long* pSolDelta = (long*)PendingSolidDelta.GetUnsafePtr();
        long* pLiq = (long*)LiquidUMoles.GetUnsafePtr();
        long* pSol = (long*)SolidUMoles.GetUnsafePtr();

        for (int ci = 0; ci < CondensableGasCount; ci++)
        {
          int rowStart = CondensableGasIndices[ci] * RegionStride + startIndex;
          FluxKernels.ApplyPhaseRow(pLiqDelta + rowStart, pLiq + rowStart, movedUMoles, count);
          FluxKernels.ApplyPhaseRow(pSolDelta + rowStart, pSol + rowStart, movedUMoles, count);
        }
      }

      if (PendingCondensedHeatJ.IsCreated && TemperatureK.IsCreated)
      {
        for (int j = 0; j < count; j++)
        {
          int r = startIndex + j;
          float q = PendingCondensedHeatJ[r];
          float arriving = PendingCondensedArrivingJK[r];
          float capDelta = PendingCondensedCapacityDeltaJK.IsCreated ? PendingCondensedCapacityDeltaJK[r] : 0f;
          if (q == 0f && arriving == 0f && capDelta == 0f) continue;
          PendingCondensedHeatJ[r] = 0f;
          PendingCondensedArrivingJK[r] = 0f;
          if (PendingCondensedCapacityDeltaJK.IsCreated) PendingCondensedCapacityDeltaJK[r] = 0f;

          // The resident condensed phase is what was here at the start of the tick, less what left.
          float resident = 0f;
          if (CondensedHeatCapacity.IsCreated)
          {
            resident = math.max(0f, CondensedHeatCapacity[r] + capDelta - arriving);
            CondensedHeatCapacity[r] = math.max(0f, CondensedHeatCapacity[r] + capDelta);
          }
          if (q == 0f) continue;

          float t = TemperatureK[r];
          SolarWeb.Pneuma.MathA.ThermalMath.ApplyHeat(ref t, (float)TotalUMolesSnapshot[r], RegionVolumes[r],
              MixtureMolarCp[r], q, condensedCapacity: resident + arriving);
          if (math.abs(t - TemperatureK[r]) > 0.001f) ActiveTicks[r] = HysteresisTicks;
          TemperatureK[r] = t;
        }
      }

      for (int j = 0; j < count; j++)
      {
        // An empty region has a zero threshold, so any gas arriving in a vacuum still wakes it.
        long threshold = (long)(totalUMoles[j] * WakeMassFraction);
        if (movedUMoles[j] > threshold) ActiveTicks[startIndex + j] = HysteresisTicks;
      }
    }
  }
}
