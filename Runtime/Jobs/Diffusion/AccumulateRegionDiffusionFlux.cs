using System.Threading;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct AccumulateRegionDiffusionFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceGasFlux;
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<long> PreviousLiquidUMoles;
    [ReadOnly] public NativeArray<long> PreviousSolidUMoles;

    [NativeDisableParallelForRestriction] public NativeArray<long> PendingGasDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingLiquidDelta;
    [NativeDisableParallelForRestriction] public NativeArray<long> PendingSolidDelta;

    /// <summary>
    /// Signed micromoles crossing the open boundary this tick, indexed by gas. Positive means gas
    /// entered the map from outdoors. This job is IJobParallelFor over gases, so slot g belongs to
    /// exactly one thread — plain accumulation, no atomics. See
    /// <see cref="Grid.RegionGasComposition.BoundaryFluxUMoles"/>.
    /// </summary>
    public NativeArray<long> BoundaryFluxUMoles;

    public int GasCount;
    public int RegionStride;
    public int FaceStride;
    public int FaceCount;
    public int SentinelIndex;

    public void Execute(int g)
    {
      int gasOffset = g * RegionStride;
      int fluxOffset = g * FaceStride;

      long* pGasDelta = (long*)PendingGasDelta.GetUnsafePtr();
      long* pLiqDelta = (long*)PendingLiquidDelta.GetUnsafePtr();
      long* pSolDelta = (long*)PendingSolidDelta.GetUnsafePtr();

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

        float flux = FaceGasFlux[fluxOffset + fIdx];
        if (math.abs(flux) < 1e-6f) continue;

        long gasDeltaLong = (long)math.round(flux);
        if (gasDeltaLong != 0)
        {
          if (!aIsSentinel) Interlocked.Add(ref pGasDelta[gasOffset + iA], -gasDeltaLong);
          if (!bIsSentinel) Interlocked.Add(ref pGasDelta[gasOffset + iB], gasDeltaLong);

          // Record what crossed the open boundary. Flux is signed A->B, so when A is the sentinel
          // a positive flux is gas entering the map, and when B is the sentinel a positive flux is
          // gas leaving it. Exactly one of these can fire: the both-sentinel case returned above.
          if (BoundaryFluxUMoles.IsCreated)
          {
            if (aIsSentinel) BoundaryFluxUMoles[g] += gasDeltaLong;
            else if (bIsSentinel) BoundaryFluxUMoles[g] -= gasDeltaLong;
          }
        }

        if (g == 0)
        {
          float totalFlux = FaceTotalGasFlux[fIdx];
          if (math.abs(totalFlux) > 1e-6f)
          {
            int srcIdx = (totalFlux > 0f) ? iA : iB;
            int dstIdx = (totalFlux > 0f) ? iB : iA;
            long srcTotal = TotalUMoles[srcIdx];

            if (srcTotal > 0)
            {
              double fracMoved = math.min(1.0, math.abs(totalFlux) / (double)srcTotal);
              for (int lg = 0; lg < GasCount; lg++)
              {
                int srcSlot = (lg * RegionStride) + srcIdx;
                int dstSlot = (lg * RegionStride) + dstIdx;

                long srcLiquid = PreviousLiquidUMoles[srcSlot];
                if (srcLiquid > 0)
                {
                  long liqToMove = (long)math.round(srcLiquid * fracMoved);
                  if (liqToMove > 0)
                  {
                    // Same open-boundary rule as the gas delta above.
                    if (srcIdx != SentinelIndex)
                      Interlocked.Add(ref pLiqDelta[srcSlot], -liqToMove);
                    if (dstIdx != SentinelIndex)
                      Interlocked.Add(ref pLiqDelta[dstSlot], liqToMove);
                  }
                }

                // Solids ride the same bulk flow as liquids: a condensed phase suspended in
                // moving gas is carried with it as aerosol or slurry. Nothing in the simulation
                // used to write a nonzero PendingSolidDelta — ApplyConservativeRegionFlux read it
                // and cleared it, but no producer existed — so any
                // species that froze became permanently immobile wherever it happened to be. A
                // nutrient tank dispensing KCl (melting point 1043 K, therefore solid at station
                // temperature) could never deliver it to the pipe network at all.
                long srcSolid = PreviousSolidUMoles[srcSlot];
                if (srcSolid > 0)
                {
                  long solToMove = (long)math.round(srcSolid * fracMoved);
                  if (solToMove > 0)
                  {
                    if (srcIdx != SentinelIndex)
                      Interlocked.Add(ref pSolDelta[srcSlot], -solToMove);
                    if (dstIdx != SentinelIndex)
                      Interlocked.Add(ref pSolDelta[dstSlot], solToMove);
                  }
                }
              }
            }
          }
        }
      }
    }
  }
}