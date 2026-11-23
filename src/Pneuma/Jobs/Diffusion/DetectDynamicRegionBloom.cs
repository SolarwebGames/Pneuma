using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct DetectDynamicRegionBloom : IJobParallelFor
  {
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<int> FaceSourceEdge;
    [ReadOnly] public NativeArray<float> FaceGasPermeability;

    [ReadOnly] public NativeArray<float> PressureKpa;

    [ReadOnly] public NativeArray<int> CellFaceCellA;
    [ReadOnly] public NativeArray<int> CellFaceCellB;
    [ReadOnly] public NativeArray<int> SimToWorldIndex;
    [ReadOnly] public NativeArray<int> WorldToSimIndex;

    [ReadOnly] public NativeArray<int> DynRegionWorldIdx;

    public int DynamicRegionPoolStart;
    public int SentinelRegionIndex;
    public int SentinelCellIndex;

    public float BloomPressureRatio;
    public float BloomAbsoluteKpa;

    public ParallelWriter<int> SplitQueue;

    public void Execute(int i)
    {
      int regA = FaceRegionA[i];
      int regB = FaceRegionB[i];

      if (regA == SentinelRegionIndex && regB == SentinelRegionIndex) return;

      bool aIsDynamic = regA >= DynamicRegionPoolStart && regA < SentinelRegionIndex;
      bool bIsDynamic = regB >= DynamicRegionPoolStart && regB < SentinelRegionIndex;

      if (aIsDynamic == bIsDynamic) return;

      // BuildFacesForDynamicRegion deliberately keeps faces that are gas-tight but thermally
      // conductive, so a wall still conducts heat between the cells it separates. Gas cannot cross
      // such a face, so a pressure front must not either — without this check a pressurised cell
      // blooms straight through solid walls into the room beyond.
      if (FaceGasPermeability[i] <= 0f) return;

      int dynReg = aIsDynamic ? regA : regB;
      int staticReg = aIsDynamic ? regB : regA;

      if (staticReg == SentinelRegionIndex) return;

      // A dynamic face can reference a stale or unmapped static region after a topology
      // rebuild that queued a breach-cell split (breach cells border vacuum / unmapped
      // space, whose region resolves to -1). This job is Burst-compiled with no bounds
      // checking in release, so PressureKpa[-1] — or any out-of-range index below — is a
      // hard native crash rather than an exception. A face that references an invalid
      // region simply can't bloom, so guard every unchecked index and skip such faces.
      if (dynReg < 0 || dynReg >= PressureKpa.Length) return;
      if (staticReg < 0 || staticReg >= PressureKpa.Length) return;

      float pDyn = PressureKpa[dynReg];
      float pStatic = PressureKpa[staticReg];

      if (pDyn > pStatic * BloomPressureRatio && (pDyn - pStatic) > BloomAbsoluteKpa)
      {
        int edgeIdx = FaceSourceEdge[i];
        if (edgeIdx < 0 || edgeIdx >= CellFaceCellA.Length) return;

        int simA = CellFaceCellA[edgeIdx];
        int simB = CellFaceCellB[edgeIdx];

        int dynSlot = dynReg - DynamicRegionPoolStart;
        if (dynSlot < 0 || dynSlot >= DynRegionWorldIdx.Length) return;
        int dynWorldIdx = DynRegionWorldIdx[dynSlot];

        if (dynWorldIdx < 0 || dynWorldIdx >= WorldToSimIndex.Length) return;

        int dynSimIdx = WorldToSimIndex[dynWorldIdx];

        int neighborSimIdx = (simA == dynSimIdx) ? simB : simA;

        if (neighborSimIdx != SentinelCellIndex)
        {
          if (neighborSimIdx < 0 || neighborSimIdx >= SimToWorldIndex.Length) return;
          int neighborWorldIdx = SimToWorldIndex[neighborSimIdx];
          SplitQueue.AddNoResize(neighborWorldIdx);
        }
      }
    }
  }
}
