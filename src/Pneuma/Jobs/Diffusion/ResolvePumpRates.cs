using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Resolves each gas pump's flow for this step implicitly, before any kernel moves gas.
  ///
  /// A pump's head curve and motor power (<see cref="MathA.ThermalMath.LimitGasPumpRate"/>) depend
  /// on the pressures either side of it, and those pressures depend on what the pump moves. Read
  /// at the start of the step (explicitly), a 30 mol/s pump feeding a 0.15 m³ pipe that holds
  /// ~1.5 mol overfills it, sees the back-pressure next step, all but stops, and the pipe
  /// flip-flops every step. Here the curve is instead evaluated at the end-of-step pressures the
  /// flow itself produces at its outlet (backward Euler):
  ///
  ///   p_dst' = p_dst + k_dst·(q·dt + other_dst),   q = LimitGasPumpRate(p_src, p_dst')
  ///
  /// where k = R·T/V and other_dst is the outlet's net inflow through its other faces last step.
  /// In steady state other_dst = −q·dt, so the outlet does not move and the flow is the curve's
  /// own; only the overshoot is gone. The curve falls monotonically as q rises, so the fixed point
  /// is unique and bisection finds it.
  ///
  /// The inlet stays explicit. Its inflow last step was itself capped by this pump's pull credit
  /// (RegionPumpedOutflowPerInflowFace), so predicting the inlet from it locked a pump pulling
  /// from a small pipe at whatever it pulled before; draining an inlet is already bounded stably by
  /// the half-contents source cap in PrecomputeFacePhysics.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ResolvePumpRates : IJobParallelFor
  {
    private const int Iterations = 20;

    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPowerW;
    [ReadOnly] public NativeArray<float> FacePortDepthA;
    [ReadOnly] public NativeArray<float> FacePortDepthB;
    /// <summary>Last step's net µmol across each face, signed A→B.</summary>
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;

    [ReadOnly] public NativeArray<int> RegionFaceOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<int> RegionFaceIndices;

    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> RegionInvVolConst;

    public int SentinelRegionIndex;
    public int DynamicRegionPoolStart;
    public float TimeStep;

    /// <summary>The flow each face's pump delivers this step (µmol/s); 0 for faces with no pump.</summary>
    [WriteOnly] public NativeArray<float> FaceEffectivePumpRate;

    public void Execute(int f)
    {
      float raw = FaceActivePumpRate[f];
      sbyte dir = FaceFlowDirection[f];
      if (raw <= 0f || dir == 0)
      {
        FaceEffectivePumpRate[f] = raw;
        return;
      }

      int iA = FaceRegionA[f];
      int iB = FaceRegionB[f];
      int src = dir > 0 ? iA : iB;
      int dst = dir > 0 ? iB : iA;
      float head = FaceMaxPumpPressureKpa[f];
      float power = FaceMaxPumpPowerW.IsCreated ? FaceMaxPumpPowerW[f] : 0f;
      float pSrc = PressureKpa[src];
      float pDst = PressureKpa[dst];
      float tSrc = TemperatureK[src];

      // A port under liquid lifts liquid (AccumulateRegionDiffusionFlux), and a pump with neither a
      // head curve nor a motor has no pressure feedback to resolve.
      float srcPortDepth = dir > 0
          ? (FacePortDepthA.IsCreated ? FacePortDepthA[f] : 0f)
          : (FacePortDepthB.IsCreated ? FacePortDepthB[f] : 0f);
      if (srcPortDepth > 0f || (head <= 0f && power <= 0f))
      {
        FaceEffectivePumpRate[f] = MathA.ThermalMath.LimitGasPumpRate(raw, pSrc, pDst, tSrc, head, power);
        return;
      }

      // Last step's µmol into dst through this face; the rest of dst's net inflow is what its other
      // faces did.
      float thisIntoDst = (dir > 0 ? 1f : -1f) * FaceTotalGasFlux[f];
      float kDst = Stiffness(dst);
      float otherDst = NetInflow(dst) - thisIntoDst;

      float lo = 0f;
      float hi = raw;
      // Already-limited at hi: nothing to resolve.
      if (Residual(hi, raw, pSrc, pDst, tSrc, head, power, kDst, otherDst) >= 0f)
      {
        FaceEffectivePumpRate[f] = raw;
        return;
      }
      for (int it = 0; it < Iterations; it++)
      {
        float mid = 0.5f * (lo + hi);
        if (Residual(mid, raw, pSrc, pDst, tSrc, head, power, kDst, otherDst) >= 0f) lo = mid;
        else hi = mid;
      }
      FaceEffectivePumpRate[f] = lo;
    }

    /// <summary>curve(q at end-of-step pressures) − q: positive while q is below the fixed point.</summary>
    private float Residual(float q, float raw, float pSrc, float pDst, float tSrc, float head, float power,
                           float kDst, float otherDst)
    {
      float pDstEnd = math.max(0f, pDst + kDst * (otherDst + q * TimeStep));
      return MathA.ThermalMath.LimitGasPumpRate(raw, pSrc, pDstEnd, tSrc, head, power) - q;
    }

    /// <summary>kPa per µmol of a region (R·T/V); 0 for the unbounded outdoors.</summary>
    private float Stiffness(int region)
    {
      if (region == SentinelRegionIndex || region < 0 || region >= RegionInvVolConst.Length) return 0f;
      return RegionInvVolConst[region] * TemperatureK[region] * 1e-9f;
    }

    /// <summary>Last step's net µmol into a static region through all of its faces.</summary>
    private float NetInflow(int region)
    {
      if (region == SentinelRegionIndex || region < 0 || region >= DynamicRegionPoolStart
          || region >= RegionFaceOffsets.Length) return 0f;
      int off = RegionFaceOffsets[region];
      int cnt = RegionFaceCounts[region];
      float net = 0f;
      for (int i = 0; i < cnt; i++)
      {
        int fi = RegionFaceIndices[off + i];
        float flux = FaceTotalGasFlux[fi];
        net += FaceRegionB[fi] == region ? flux : -flux;
      }
      return net;
    }
  }
}
