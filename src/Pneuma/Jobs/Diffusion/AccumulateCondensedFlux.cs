using SolarWeb.Pneuma.Compiler;
using SolarWeb.Pneuma.MathA;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Moves liquid and solid across faces (entrainment + bulk liquid flow) and books their carried
  /// sensible heat and displacement work. Extracted from gas 0 of AccumulateRegionDiffusionFlux so
  /// all gas rows balance evenly across worker threads and condensed-phase writes need no atomics.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct AccumulateCondensedFlux : IJob
  {
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<long> PreviousLiquidUMoles;
    [ReadOnly] public NativeArray<long> PreviousSolidUMoles;

    [ReadOnly] public NativeArray<byte> RetainsLiquidPool;
    [ReadOnly] public NativeArray<byte> SettledCondensate;
    private bool IsSettled(int region) => SettledCondensate.IsCreated && region != SentinelIndex && SettledCondensate[region] != 0;

    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> LiquidVolumeM3;
    [ReadOnly] public NativeArray<float> CondensedHeatCapacity;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;

    [ReadOnly] public NativeArray<float> CondensedMolarHeatCapacity; // J/mol/K
    [ReadOnly] public NativeArray<float> LiquidMolarVolume;          // m^3/mol

    [ReadOnly] public NativeArray<float> FacePortDepthA;
    [ReadOnly] public NativeArray<float> FacePortDepthB;
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;
    [ReadOnly] public NativeArray<float> FaceRegulatorKpa;
    [ReadOnly] public NativeArray<byte> FaceRegulatorMode;

    [NativeDisableParallelForRestriction] public NativeArray<long> PendingLiquidDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingSolidDelta;

    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedHeatJ;
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedArrivingJK;
    [NativeDisableParallelForRestriction] public NativeArray<float> PendingCondensedCapacityDeltaJK;
    [NativeDisableParallelForRestriction] public NativeArray<float> LiquidPumpWorkJ;
    public bool ClearDiagnostics;

    public int GasCount;
    public int RegionStride;
    public int FaceCount;
    public int SentinelIndex;
    public float TimeStep;

    public const double PoolSprayMolPerGasMol = AccumulateRegionDiffusionFlux.PoolSprayMolPerGasMol;

    public void Execute()
    {
      if (ClearDiagnostics && LiquidPumpWorkJ.IsCreated)
      {
        for (int r = 0; r < LiquidPumpWorkJ.Length; r++) LiquidPumpWorkJ[r] = 0f;
      }

      // Every move this job books is a share of liquid or solid held at the start of the tick by the
      // face's source, so a face whose two regions hold none does nothing. Flag the regions that
      // hold any, then skip dry faces. Exact: the faces that remain run in the same order, so the
      // float heat accumulators sum identically. On a dry map this replaces 2*GasCount strided
      // reads per face with one sequential scan of the live rows.
      int* faceA = (int*)FaceRegionA.GetUnsafeReadOnlyPtr();
      int* faceB = (int*)FaceRegionB.GetUnsafeReadOnlyPtr();
      int scanEnd = 0; // one past the highest non-sentinel region any face touches
      for (int f = 0; f < FaceCount; f++)
      {
        int a = faceA[f], b = faceB[f];
        if (a != SentinelIndex && a >= scanEnd) scanEnd = a + 1;
        if (b != SentinelIndex && b >= scanEnd) scanEnd = b + 1;
      }

      // Bounded so a very large map cannot overrun the stack; past that, every face is visited.
      const int MaxFlagBytes = 64 * 1024;
      byte* wet = null;
      if (scanEnd <= MaxFlagBytes)
      {
        byte* flags = stackalloc byte[math.max(scanEnd, 1)];
        wet = flags;
        long* liq = (long*)PreviousLiquidUMoles.GetUnsafeReadOnlyPtr();
        long* sol = (long*)PreviousSolidUMoles.GetUnsafeReadOnlyPtr();
        for (int r = 0; r < scanEnd; r++) wet[r] = 0;
        for (int g = 0; g < GasCount; g++)
        {
          long* lRow = liq + (g * RegionStride);
          long* sRow = sol + (g * RegionStride);
          for (int r = 0; r < scanEnd; r++)
            if ((lRow[r] | sRow[r]) != 0) wet[r] = 1;
        }
      }
      bool sentinelWet = false;
      if (wet != null && SentinelIndex >= 0 && SentinelIndex < RegionStride)
      {
        for (int g = 0; g < GasCount && !sentinelWet; g++)
        {
          int slot = (g * RegionStride) + SentinelIndex;
          sentinelWet = (PreviousLiquidUMoles[slot] | PreviousSolidUMoles[slot]) != 0;
        }
      }

      for (int fIdx = 0; fIdx < FaceCount; fIdx++)
      {
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];

        bool aIsSentinel = iA == SentinelIndex;
        bool bIsSentinel = iB == SentinelIndex;
        if (aIsSentinel && bIsSentinel) continue;

        if (wet != null)
        {
          bool aWet = aIsSentinel ? sentinelWet : wet[iA] != 0;
          bool bWet = bIsSentinel ? sentinelWet : wet[iB] != 0;
          if (!aWet && !bWet) continue;
        }

        EntrainCondensed(fIdx, iA, iB);
        if (FacePortDepthA.IsCreated && !aIsSentinel && !bIsSentinel)
          BulkLiquidFlow(fIdx, iA, iB);
      }
    }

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

        long srcSolid = PreviousSolidUMoles[srcSlot];
        if (srcSolid > 0)
        {
          long solToMove = (long)math.round(srcSolid * fracMoved);
          if (solToMove > 0) BookCondensedMove(lg, srcIdx, dstIdx, solToMove, liquid: false);
        }
      }
    }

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

      float pressureVol = 0f;
      if (perm > 0f && dP != 0f)
      {
        bool forward = dP > 0f;
        if (dir == 0 || (dir > 0) == forward)
        {
          float share = forward ? shareA : shareB;
          float vol = LiquidMath.LiquidConductanceM3PerSecPerKpa * perm * math.abs(dP) * share * TimeStep;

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
        float maxHead = FaceMaxPumpPressureKpa[fIdx];
        float scale = maxHead > 0f ? math.max(0f, 1f - back / maxHead) : 1f;

        float uMol = pumpRate * scale * share * TimeStep;
        float vm = MeanLiquidMolarVolume(pSrc);
        float vol = uMol * 1e-6f * vm;
        pumpVol = dir > 0 ? vol : -vol;
      }

      float totalVol = pressureVol + pumpVol;
      if (math.abs(totalVol) <= 1e-12f) return;

      int src = totalVol > 0f ? iA : iB;
      int dst = totalVol > 0f ? iB : iA;

      if (IsSettled(src)) return;

      float reg = FaceRegulatorKpa[fIdx];
      if (reg >= 0f && (FaceRegulatorMode[fIdx] == SolarWeb.Pneuma.Data.RegulatorModes.HoldSource
          ? PressureKpa[src] <= reg
          : PressureKpa[dst] >= reg)) return;

      float srcLiquidVol = SourceLiquidVolume(src);
      if (srcLiquidVol <= 0f) return;

      float vMove = math.abs(totalVol);
      vMove = math.min(vMove, 0.5f * srcLiquidVol / FaceCountOf(src));
      float free = math.max(0f, LiquidMath.MaxLiquidFillFraction * RegionVolumes[dst] - LiquidVolumeM3[dst]);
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

    private void BookCondensedMove(int lg, int src, int dst, long n, bool liquid)
    {
      int srcSlot = (lg * RegionStride) + src;
      int dstSlot = (lg * RegionStride) + dst;
      long* pDelta = liquid ? (long*)PendingLiquidDelta.GetUnsafePtr() : (long*)PendingSolidDelta.GetUnsafePtr();

      bool srcSent = src == SentinelIndex;
      bool dstSent = dst == SentinelIndex;
      if (!srcSent) pDelta[srcSlot] -= n;
      if (!dstSent) pDelta[dstSlot] += n;

      if (!PendingCondensedHeatJ.IsCreated || !CondensedMolarHeatCapacity.IsCreated) return;

      float moles = n * 1e-6f;
      float tSrc = TemperatureK[src];
      float tDst = TemperatureK[dst];
      float carried = CondensedMolarHeatCapacity[lg] * moles;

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

    private float LiquidShare(int region, float portDepth)
    {
      float volume = RegionVolumes[region];
      float liquidVolume = LiquidVolumeM3[region];
      if (liquidVolume <= 0f || volume <= 1e-6f) return 0f;

      bool pooled = RetainsLiquidPool.IsCreated && RetainsLiquidPool[region] != 0;
      return pooled
        ? LiquidMath.Submergence(liquidVolume, volume, portDepth)
        : math.saturate(liquidVolume / volume);
    }

    private float GasVolume(int region) => LiquidMath.GasVolume(RegionVolumes[region], LiquidVolumeM3[region]);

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
