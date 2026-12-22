using System.Threading;
using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.MathA;
using SolarWeb.Pneuma.Simd;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Turns the per-face gas flux into per-region pending deltas, and moves liquid and solid across
  /// faces.
  ///
  /// Parallel over gases: each gas books its own rows. Condensed phases are handled entirely by the
  /// gas-0 invocation, which walks every face once, so everything it writes (liquid and solid deltas,
  /// and the condensed heat terms) has a single writer and needs no atomics beyond the shared delta
  /// rows.
  ///
  /// Condensed phases move two ways:
  ///  - Carried by the gas that crossed: droplets and aerosol riding the flow out of a pipe or room,
  ///    or spray off a pooled vessel's liquid surface.
  ///  - As bulk liquid, through a face whose port sits under the source's liquid (a pooled vessel)
  ///    or out of a region partly filled with liquid (a pipe), driven by the pressure difference and
  ///    by the face's pump. Static faces only: dynamic faces are doorways between rooms.
  ///
  /// Every condensed move carries its heat (see BookCondensedMove), so liquid leaving a hot tank
  /// warms the pipe it enters.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct AccumulateRegionDiffusionFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceGasFlux;
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<long> PreviousLiquidUMoles;
    [ReadOnly] public NativeArray<long> PreviousSolidUMoles;

    /// <summary>Per region, 1 where liquid is a settled pool. See RegionPhysicsBuffer.RetainsLiquidPool.</summary>
    [ReadOnly] public NativeArray<byte> RetainsLiquidPool;
    /// <summary>Per region, 1 where condensed matter lies settled (room floors). See RegionPhysicsBuffer.SettledCondensate.</summary>
    [ReadOnly] public NativeArray<byte> SettledCondensate;
    private bool IsSettled(int region) => SettledCondensate.IsCreated && region != SentinelIndex && SettledCondensate[region] != 0;

    // Region state for condensed-phase transport and its heat.
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> LiquidVolumeM3;
    /// <summary>Optional: ice volume per region, which takes room but never flows.</summary>
    [ReadOnly] public NativeArray<float> SolidVolumeM3;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;

    // Per gas.
    [ReadOnly] public NativeArray<float> CondensedMolarHeatCapacity; // J/mol/K
    [ReadOnly] public NativeArray<float> LiquidMolarVolume;          // m^3/mol

    // Static-face properties for bulk liquid flow. Left unassigned for dynamic faces.
    [ReadOnly] public NativeArray<float> FacePortDepthA;
    [ReadOnly] public NativeArray<float> FacePortDepthB;
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;
    /// <summary>Motor rating (W) of each face's pump; caps the liquid it can lift. Optional.</summary>
    [ReadOnly] public NativeArray<float> FaceMaxPumpPowerW;
    [ReadOnly] public NativeArray<float> FaceRegulatorKpa;
    [ReadOnly] public NativeArray<byte> FaceRegulatorMode;

    [NativeDisableParallelForRestriction] public NativeArray<long> PendingGasDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingLiquidDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingSolidDelta;

    /// <summary>Joules owed to each region's gas node by condensed moves; applied by ApplyConservativeRegionFlux.</summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedHeatJ;
    /// <summary>Heat capacity (J/K) of condensed phase arriving this tick, so that heat mixes rather than overshoots.</summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedArrivingJK;
    /// <summary>Net capacity (J/K) each region gains or loses with this tick's condensed moves.</summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedCapacityDeltaJK;
    /// <summary>Diagnostic, J per tick: work done pushing liquid into a region at higher pressure than it left.</summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> LiquidPumpWorkJ;
    /// <summary>Zero LiquidPumpWorkJ first. Set on the first of the static/dynamic passes only.</summary>
    public bool ClearDiagnostics;
    public bool SkipCondensed;

    /// <summary>
    /// Signed micromoles crossing the open boundary this tick, indexed by gas. Positive means gas
    /// entered the map from outdoors. This job is IJobParallelFor over gases, so slot g belongs to
    /// exactly one thread — plain accumulation, no atomics. See
    /// <see cref="Grid.RegionGasComposition.BoundaryFluxUMoles"/>.
    /// </summary>
    public NativeArray<long> BoundaryFluxUMoles;

    /// <summary>
    /// Optional bit g set when gas g has a nonzero fraction in some region this step (see
    /// <see cref="SyncAndPrecomputeRegions.GasPresentMask"/>). An absent gas's flux row is all +/-0,
    /// which AccumulateGasFluxRow already treats as no flux, so skipping it changes nothing.
    /// </summary>
    [ReadOnly] public NativeArray<long> GasPresentMask;

    public int GasCount;
    public int RegionStride;
    public int FaceStride;
    public int FaceCount;
    public int SentinelIndex;
    public float TimeStep;

    /// <summary>
    /// Spray carried off a settled pool by gas leaving its vessel: moles of liquid per mole of gas
    /// moved. About 0.06% by mass for water in nitrogen, the order of carry-over a vessel without a
    /// mist eliminator shows, and far below what a pool would lose if it were dispersed through the gas.
    ///
    /// Liquid used to leave every region in proportion to the share of its GAS that moved. For a tank
    /// that meant its pool followed the gas: a circulating nutrient tank sent about 0.5% of a
    /// 10,000 mol water pool into its line every tick, around 15 L/s, and about 160 mol of it sat
    /// sloshing in a 0.5 m^3 pipe.
    /// </summary>
    public const double PoolSprayMolPerGasMol = 1e-3;

    public void Execute(int g)
    {
      int gasOffset = g * RegionStride;
      int fluxOffset = g * FaceStride;

      long* pGasDelta = (long*)PendingGasDelta.GetUnsafePtr();

      if (SkipCondensed || g != 0)
      {
        if (GasPresentMask.IsCreated && GasCount <= 64 && g < 64 && ((GasPresentMask[0] >> g) & 1L) == 0)
          return;
        float* pFlux = (float*)FaceGasFlux.GetUnsafeReadOnlyPtr() + fluxOffset;
        int* pFaceA = (int*)FaceRegionA.GetUnsafeReadOnlyPtr();
        int* pFaceB = (int*)FaceRegionB.GetUnsafeReadOnlyPtr();
        long boundaryDelta = FluxKernels.AccumulateGasFluxRow(
            pFlux, pFaceA, pFaceB, pGasDelta + gasOffset, FaceCount, SentinelIndex);
        if (BoundaryFluxUMoles.IsCreated && boundaryDelta != 0)
          BoundaryFluxUMoles[g] += boundaryDelta;
        return;
      }

      if (g == 0 && !SkipCondensed && ClearDiagnostics && LiquidPumpWorkJ.IsCreated)
      {
        for (int r = 0; r < LiquidPumpWorkJ.Length; r++) LiquidPumpWorkJ[r] = 0f;
      }

      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        // The sentinel is the outdoors: an unbounded open boundary, not a region with a
        // balance sheet. Gas crossing into the map is created and gas venting out is
        // destroyed, so we book the delta on the real side only and leave the sentinel
        // untouched — which is exactly what ApplyConservativeRegionFlux already assumes when
        // it early-returns on the sentinel index.
        //
        // This previously skipped the face outright whenever either side was the sentinel,
        // which silently discarded every room-to-outdoors flux in both directions: rooms
        // could not vent to space and could not fill from outside air. ComputeRegionGasDiffusion
        // still wrote a real flux for those faces and the flow arrows still drew it, so the
        // simulation looked alive while no moles ever moved.
        bool aIsSentinel = iA == SentinelIndex;
        bool bIsSentinel = iB == SentinelIndex;
        if (aIsSentinel && bIsSentinel) continue;

        // Condensed phases first: a face whose port is under liquid carries no gas at all, so this
        // must not sit behind the gas-flux test below. It used to, keyed on gas 0's own flux, so a
        // face carrying no gas 0 also carried no liquid.
        if (g == 0 && !SkipCondensed)
        {
          EntrainCondensed(fIdx, iA, iB);
          if (FacePortDepthA.IsCreated && !aIsSentinel && !bIsSentinel)
            BulkLiquidFlow(fIdx, iA, iB);
        }

        float flux = FaceGasFlux[fluxOffset + fIdx];
        if (math.abs(flux) < 1e-6f) continue;

        long gasDeltaLong = (long)math.round(flux);
        if (gasDeltaLong != 0)
        {
          if (!aIsSentinel) pGasDelta[gasOffset + iA] -= gasDeltaLong;
          if (!bIsSentinel) pGasDelta[gasOffset + iB] += gasDeltaLong;

          // Record what crossed the open boundary. Flux is signed A->B, so when A is the sentinel
          // a positive flux is gas entering the map, and when B is the sentinel a positive flux is
          // gas leaving it. Exactly one of these can fire: the both-sentinel case returned above.
          if (BoundaryFluxUMoles.IsCreated)
          {
            if (aIsSentinel) BoundaryFluxUMoles[g] += gasDeltaLong;
            else if (bIsSentinel) BoundaryFluxUMoles[g] -= gasDeltaLong;
          }
        }
      }
    }

    /// <summary>
    /// Liquid and solid carried by the gas that crossed this face: a share of a dispersed source's
    /// condensed phase equal to the share of its gas that moved, or spray off a pooled source. A
    /// settled source (puddles and ice on a room floor) sheds nothing: the room's air moving between
    /// its regions every tick used to spread one melting ice chunk across the whole room.
    /// </summary>
    private void EntrainCondensed(int fIdx, int iA, int iB)
    {
      float totalFlux = FaceTotalGasFlux[fIdx];
      if (math.abs(totalFlux) <= 1e-6f) return;

      int srcIdx = (totalFlux > 0f) ? iA : iB;
      int dstIdx = (totalFlux > 0f) ? iB : iA;
      if (IsSettled(srcIdx)) return;
      long srcTotal = TotalUMoles[srcIdx];
      if (srcTotal <= 0) return;

      double fracMoved = math.min(1.0, math.abs(totalFlux) / (double)srcTotal);

      // A pooled source sheds spray, a fixed loading on the gas that left, shared across its liquids
      // by their share of the pool. Never more than the dispersed rule would move.
      bool srcIsPool = srcIdx != SentinelIndex && RetainsLiquidPool.IsCreated && RetainsLiquidPool[srcIdx] != 0;
      double liquidFrac = fracMoved;
      if (srcIsPool)
      {
        long srcPool = 0;
        for (int lg = 0; lg < GasCount; lg++) srcPool += PreviousLiquidUMoles[(lg * RegionStride) + srcIdx];
        liquidFrac = srcPool > 0
          ? math.min(fracMoved, math.abs(totalFlux) * PoolSprayMolPerGasMol / srcPool)
          : 0.0;
      }

      for (int lg = 0; lg < GasCount; lg++)
      {
        int srcSlot = (lg * RegionStride) + srcIdx;

        long srcLiquid = PreviousLiquidUMoles[srcSlot];
        if (srcLiquid > 0)
        {
          long liqToMove = (long)math.round(srcLiquid * liquidFrac);
          if (liqToMove > 0) BookCondensedMove(lg, srcIdx, dstIdx, liqToMove, liquid: true);
        }

        // Solids ride the same bulk flow as liquids: a condensed phase suspended in moving gas is
        // carried with it as aerosol or slurry. Nothing in the simulation used to write a nonzero
        // PendingSolidDelta, so any species that froze became permanently immobile wherever it
        // happened to be. A nutrient tank dispensing KCl (melting point 1043 K, therefore solid at
        // station temperature) could never deliver it to the pipe network at all.
        long srcSolid = PreviousSolidUMoles[srcSlot];
        if (srcSolid > 0)
        {
          long solToMove = (long)math.round(srcSolid * fracMoved);
          if (solToMove > 0) BookCondensedMove(lg, srcIdx, dstIdx, solToMove, liquid: false);
        }
      }
    }

    /// <summary>
    /// Bulk liquid across a face: pressure-driven through an open face, plus whatever the face's
    /// pump lifts. Either way, only from a side that offers liquid at the port (see LiquidShare).
    /// Liquid is incompressible here, so moving it squeezes the gas it enters and frees room for the
    /// gas it leaves; pressure-driven flow is limited so it cannot overshoot that equalisation.
    /// </summary>
    private void BulkLiquidFlow(int fIdx, int iA, int iB)
    {
      float perm = FaceGasPermeability[fIdx];
      sbyte dir = FaceFlowDirection[fIdx];
      float pumpRate = FaceActivePumpRate[fIdx];
      if (perm <= 0f && pumpRate <= 0f) return;

      float shareA = LiquidShare(iA, FacePortDepthA[fIdx]);
      float shareB = LiquidShare(iB, FacePortDepthB[fIdx]);
      if (shareA <= 0f && shareB <= 0f) return;

      float pA = PressureKpa[iA];
      float pB = PressureKpa[iB];
      float dP = pA - pB;

      // Signed A->B volumes this tick (m^3).
      float pressureVol = 0f;
      if (perm > 0f && dP != 0f)
      {
        bool forward = dP > 0f;
        if (dir == 0 || (dir > 0) == forward)
        {
          float share = forward ? shareA : shareB;
          float vol = LiquidMath.LiquidConductanceM3PerSecPerKpa * perm * math.abs(dP) * share * TimeStep;

          // Equalisation: moving dV raises the receiving gas by ~p/Vg per m^3 and lowers the
          // sending gas likewise. Half the volume that would level them, so it converges.
          float stiffness = pA / GasVolume(iA) + pB / GasVolume(iB);
          if (stiffness > 1e-6f) vol = math.min(vol, 0.5f * math.abs(dP) / stiffness);
          pressureVol = forward ? vol : -vol;
        }
      }

      float pumpVol = 0f;
      if (pumpRate > 0f && dir != 0)
      {
        int pSrc = dir > 0 ? iA : iB;
        float share = dir > 0 ? shareA : shareB;
        float back = math.max(0f, PressureKpa[dir > 0 ? iB : iA] - PressureKpa[pSrc]);
        float vm = MeanLiquidMolarVolume(pSrc);
        float maxPowerW = FaceMaxPumpPowerW.IsCreated ? FaceMaxPumpPowerW[fIdx] : 0f;
        float limitedRate = SolarWeb.Pneuma.MathA.ThermalMath.LimitLiquidPumpRate(
            pumpRate, back, vm, FaceMaxPumpPressureKpa[fIdx], maxPowerW);

        // The pump moves the same molar rate of whatever is at its inlet; ComputeRegionGasDiffusion
        // pumps gas only for the share of the inlet that is not under liquid.
        float uMol = limitedRate * share * TimeStep;
        float vol = uMol * 1e-6f * vm;
        pumpVol = dir > 0 ? vol : -vol;
      }

      float totalVol = pressureVol + pumpVol;
      if (math.abs(totalVol) <= 1e-12f) return;

      int src = totalVol > 0f ? iA : iB;
      int dst = totalVol > 0f ? iB : iA;

      // Water on a floor does not flow between a room's regions on their small pressure differences.
      // It can still arrive in a room, say from a pipe vent.
      if (IsSettled(src)) return;

      float reg = FaceRegulatorKpa[fIdx];
      if (reg >= 0f && (FaceRegulatorMode[fIdx] == SolarWeb.Pneuma.Data.RegulatorModes.HoldSource
          ? PressureKpa[src] <= reg
          : PressureKpa[dst] >= reg)) return;

      float srcLiquidVol = SourceLiquidVolume(src);
      if (srcLiquidVol <= 0f) return;

      float vMove = math.abs(totalVol);
      vMove = math.min(vMove, 0.5f * srcLiquidVol / FaceCountOf(src));
      float free = math.max(0f, LiquidMath.MaxLiquidFillFraction * RegionVolumes[dst] - LiquidVolumeM3[dst] - SolidVolume(dst));
      vMove = math.min(vMove, 0.5f * free / FaceCountOf(dst));
      if (vMove <= 0f) return;

      double frac = math.min(1.0, (double)vMove / srcLiquidVol);
      for (int lg = 0; lg < GasCount; lg++)
      {
        long srcLiquid = PreviousLiquidUMoles[(lg * RegionStride) + src];
        if (srcLiquid <= 0) continue;
        long n = (long)math.round(srcLiquid * frac);
        if (n > 0) BookCondensedMove(lg, src, dst, n, liquid: true);
      }
    }

    /// <summary>
    /// Books one condensed-phase transfer and the heat that goes with it.
    ///
    /// Sensible heat: the arriving liquid or solid is at the source's temperature, so the receiving
    /// node is owed c*n*(Tsrc - Tdst), with c*n added to its capacity for that mixing. The source
    /// loses c*n*Tsrc of stored heat along with the material and keeps its temperature. Before this,
    /// condensed phases moved with no heat at all.
    ///
    /// Displacement work, liquids only: dV of liquid leaving frees that much room for the source's
    /// gas, which expands and does p_src*dV of work, and squeezes the receiver's gas by the same
    /// volume. The receiver gets max(p_src, p_dst)*dV: its own compression, plus the friction loss of
    /// flowing downhill. Net, that is zero for flow from high pressure to low and exactly the lift
    /// (p_dst - p_src)*dV when a pump pushes uphill, which is recorded as LiquidPumpWorkJ.
    /// </summary>
    private void BookCondensedMove(int lg, int src, int dst, long n, bool liquid)
    {
      int srcSlot = (lg * RegionStride) + src;
      int dstSlot = (lg * RegionStride) + dst;
      long* pDelta = liquid ? (long*)PendingLiquidDelta.GetUnsafePtr() : (long*)PendingSolidDelta.GetUnsafePtr();

      // Same open-boundary rule as the gas delta.
      bool srcSent = src == SentinelIndex;
      bool dstSent = dst == SentinelIndex;
      if (!srcSent) Interlocked.Add(ref pDelta[srcSlot], -n);
      if (!dstSent) Interlocked.Add(ref pDelta[dstSlot], n);

      if (!PendingCondensedHeatJ.IsCreated || !CondensedMolarHeatCapacity.IsCreated) return;

      float moles = n * 1e-6f;
      float tSrc = TemperatureK[src];
      float tDst = TemperatureK[dst];
      float carried = CondensedMolarHeatCapacity[lg] * moles; // J/K

      if (!dstSent)
      {
        PendingCondensedHeatJ[dst] += carried * (tSrc - tDst);
        PendingCondensedArrivingJK[dst] += carried;
      }
      if (PendingCondensedCapacityDeltaJK.IsCreated)
      {
        if (!dstSent) PendingCondensedCapacityDeltaJK[dst] += carried;
        if (!srcSent) PendingCondensedCapacityDeltaJK[src] -= carried;
      }

      if (liquid && LiquidMolarVolume.IsCreated && PressureKpa.IsCreated)
      {
        float dV = moles * LiquidMolarVolume[lg];
        float pSrc = PressureKpa[src];
        float pDst = PressureKpa[dst];
        if (!srcSent) PendingCondensedHeatJ[src] -= pSrc * dV * 1000f;
        if (!dstSent)
        {
          PendingCondensedHeatJ[dst] += math.max(pSrc, pDst) * dV * 1000f;
          if (LiquidPumpWorkJ.IsCreated && pDst > pSrc)
            LiquidPumpWorkJ[dst] += (pDst - pSrc) * dV * 1000f;
        }
      }
    }

    /// <summary>
    /// Share of what a face draws from this side that is liquid. A pooled vessel offers liquid only
    /// at a port under its surface; any other region holds its liquid dispersed, so offers it in
    /// proportion to the volume it fills.
    /// </summary>
    private float LiquidShare(int region, float portDepth)
    {
      float volume = RegionVolumes[region];
      float liquidVolume = LiquidVolumeM3[region];
      if (liquidVolume <= 0f || volume <= 1e-6f) return 0f;

      bool pooled = RetainsLiquidPool.IsCreated && RetainsLiquidPool[region] != 0;
      return pooled
        ? LiquidMath.Submergence(liquidVolume + SolidVolume(region), volume, portDepth)
        : math.saturate(liquidVolume / volume);
    }

    private float GasVolume(int region) => LiquidMath.GasVolume(RegionVolumes[region], LiquidVolumeM3[region] + SolidVolume(region));

    private float SolidVolume(int region) =>
        SolidVolumeM3.IsCreated && region < SolidVolumeM3.Length ? math.max(0f, SolidVolumeM3[region]) : 0f;

    /// <summary>Volume (m^3) of the liquid the source held at the start of the tick.</summary>
    private float SourceLiquidVolume(int region)
    {
      float v = 0f;
      for (int lg = 0; lg < GasCount; lg++)
      {
        long l = PreviousLiquidUMoles[(lg * RegionStride) + region];
        if (l > 0) v += l * 1e-6f * LiquidMolarVolume[lg];
      }
      return v;
    }

    private float MeanLiquidMolarVolume(int region)
    {
      double moles = 0, volume = 0;
      for (int lg = 0; lg < GasCount; lg++)
      {
        long l = PreviousLiquidUMoles[(lg * RegionStride) + region];
        if (l <= 0) continue;
        moles += l * 1e-6;
        volume += l * 1e-6 * LiquidMolarVolume[lg];
      }
      return moles > 0 ? (float)(volume / moles) : 1.8e-5f;
    }

    private float FaceCountOf(int region)
    {
      if (!RegionFaceCounts.IsCreated || region >= RegionFaceCounts.Length) return 1f;
      return math.max(1, RegionFaceCounts[region]);
    }
  }
}
