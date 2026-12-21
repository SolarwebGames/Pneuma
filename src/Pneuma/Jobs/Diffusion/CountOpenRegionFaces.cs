using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Diffusion.Jobs
{
  /// <summary>
  /// Counts, per static region, the faces that pass gas this tick (permeable or pumped) and
  /// computes the back-pressure-scaled active pumped inflow per passive outflow face.
  ///
  /// The flow limiters split a region's per-tick equilibration budget across its faces so that N
  /// simultaneous inflows cannot each close a quarter of the gap and overshoot together. Splitting it
  /// across every face the region owns counted its walls, roof and floor as inflows too. A room's
  /// one open doorway then got a sixth to a tenth of the budget, and gas through an open door into an
  /// ordinary room ran several times slower than physics allows (see DoorwayTransportTests).
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct CountOpenRegionFaces : IJobParallelFor
  {
    /// <summary>
    /// Effective open area (m^2) below which a face is a seam rather than an opening. An intact wall's
    /// leakage sums to a few hundredths over a whole room side; an open doorway is about 2.
    /// </summary>
    public const float OpenPermeability = 0.05f;

    [ReadOnly] public NativeArray<int> RegionFaceOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<int> RegionFaceIndices;
    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;
    /// <summary>Motor rating (W) of each face's pump. Optional.</summary>
    [ReadOnly] public NativeArray<float> FaceMaxPumpPowerW;
    /// <summary>Implicitly resolved pump flow (ResolvePumpRates). Optional; used in place of the curve when present.</summary>
    [ReadOnly] public NativeArray<float> FaceEffectivePumpRate;
    /// <summary>Region gas temperatures, for the pump power limit. Optional (293 K when absent).</summary>
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> FacePortDepthA;
    [ReadOnly] public NativeArray<float> FacePortDepthB;
    [ReadOnly] public NativeArray<float> PressureKpa;
    /// <summary>Optional fan-jet normal velocity (m/s, signed A→B) for multi-region corridor throughflow credit.</summary>
    [ReadOnly] public NativeArray<float> FaceFanVelocityNormal;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;
    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    public int SentinelRegionIndex;

    [WriteOnly] public NativeArray<int> RegionOpenFaceCounts;
    [WriteOnly] public NativeArray<float> RegionPumpedInflowPerOutflowFace;
    [WriteOnly] public NativeArray<float> RegionPumpedOutflowPerInflowFace;
    [WriteOnly] public NativeArray<float> RegionJetStirringUMolPerS;

    public void Execute(int region)
    {
      int offset = RegionFaceOffsets[region];
      int count = RegionFaceCounts[region];
      int open = 0;
      int pumpedInFaces = 0;
      int pumpedOutFaces = 0;
      float pumpedInUMolPerS = 0f;
      float pumpedOutUMolPerS = 0f;
      float jetStirringUMolPerS = 0f;
      bool trackPumped = FaceRegionA.IsCreated && FaceFlowDirection.IsCreated
          && (RegionPumpedInflowPerOutflowFace.IsCreated
              || RegionPumpedOutflowPerInflowFace.IsCreated
              || RegionJetStirringUMolPerS.IsCreated);

      for (int i = 0; i < count; i++)
      {
        int f = RegionFaceIndices[offset + i];
        float pump = FaceActivePumpRate[f];
        if (FaceGasPermeability[f] > OpenPermeability || pump != 0f) open++;

        if (trackPumped && pump == 0f && FaceFlowDirection[f] == 0 && FaceFanVelocityNormal.IsCreated
            && FaceSurfaceArea.IsCreated && TotalUMoles.IsCreated && RegionVolumes.IsCreated)
        {
          float fanVel = FaceFanVelocityNormal[f];
          float perm = FaceGasPermeability[f];
          if (fanVel != 0f && perm > OpenPermeability)
          {
            float area = FaceSurfaceArea[f];
            float openness = SolarWeb.Pneuma.MathA.ThermalMath.CalculateFaceOpenness(perm, area);
            if (openness > 0f)
            {
              int iA = FaceRegionA[f];
              int iB = FaceRegionB[f];
              int src = fanVel > 0f ? iA : iB;
              float srcVol = (src == SentinelRegionIndex || src < 0 || src >= RegionVolumes.Length)
                ? 2.5f
                : RegionVolumes[src];
              float srcDensityUMolM3 = (srcVol > 1e-6f && src >= 0 && src < TotalUMoles.Length)
                ? (float)TotalUMoles[src] / srcVol
                : 0f;
              float fanUMolPerS = math.abs(fanVel) * area * openness * srcDensityUMolM3;
              if (fanUMolPerS > 0f)
              {
                bool pushingIntoMe = (iA == region && fanVel < 0f) || (iB == region && fanVel > 0f);
                if (pushingIntoMe)
                {
                  pumpedInFaces++;
                  pumpedInUMolPerS += fanUMolPerS;
                }
                else
                {
                  pumpedOutFaces++;
                  pumpedOutUMolPerS += fanUMolPerS;
                }
              }
            }
          }
        }

        if (trackPumped && pump > 0f)
        {
          sbyte dir = FaceFlowDirection[f];
          if (dir == 0) continue;
          int iA = FaceRegionA[f];
          int iB = FaceRegionB[f];
          // Bottom/submerged ports pump liquid, not gas — never credit them as gas flow.
          float srcPortDepth = dir > 0
            ? (FacePortDepthA.IsCreated ? FacePortDepthA[f] : 0f)
            : (FacePortDepthB.IsCreated ? FacePortDepthB[f] : 0f);
          if (srcPortDepth > 0f) continue;

          // Same head curve and power limit as the flux kernel, so the credited flow is the flow.
          int src = dir > 0 ? iA : iB;
          int dst = dir > 0 ? iB : iA;
          float tSrc = TemperatureK.IsCreated ? TemperatureK[src] : 293.15f;
          float maxPowerW = FaceMaxPumpPowerW.IsCreated ? FaceMaxPumpPowerW[f] : 0f;
          pump = FaceEffectivePumpRate.IsCreated
              ? FaceEffectivePumpRate[f]
              : SolarWeb.Pneuma.MathA.ThermalMath.LimitGasPumpRate(
                  pump, PressureKpa[src], PressureKpa[dst], tSrc, FaceMaxPumpPressureKpa[f], maxPowerW);

          jetStirringUMolPerS += pump;

          bool pushingIntoMe = (iA == region && dir < 0) || (iB == region && dir > 0);
          if (pushingIntoMe)
          {
            pumpedInFaces++;
            pumpedInUMolPerS += pump;
          }
          else
          {
            pumpedOutFaces++;
            pumpedOutUMolPerS += pump;
          }
        }
      }

      RegionOpenFaceCounts[region] = open;
      if (RegionPumpedInflowPerOutflowFace.IsCreated)
      {
        int outflowFaces = math.max(1, open - pumpedInFaces);
        RegionPumpedInflowPerOutflowFace[region] = pumpedInUMolPerS / outflowFaces;
      }
      if (RegionPumpedOutflowPerInflowFace.IsCreated)
      {
        int inflowFaces = math.max(1, open - pumpedOutFaces);
        RegionPumpedOutflowPerInflowFace[region] = pumpedOutUMolPerS / inflowFaces;
      }
      if (RegionJetStirringUMolPerS.IsCreated)
      {
        RegionJetStirringUMolPerS[region] = jetStirringUMolPerS;
      }
    }
  }
}
