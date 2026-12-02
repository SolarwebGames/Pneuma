using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Diffusion.Jobs
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct PrecomputeFacePhysics : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> RegionSpeedOfSound;
    [ReadOnly] public NativeArray<float> RegionInvVolConst;
    [ReadOnly] public NativeArray<float> RegionTFactor;
    [ReadOnly] public NativeArray<long> TotalUMoles;

    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;

    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;

    [ReadOnly] public NativeArray<float> FaceRegulatorKpa;
    [ReadOnly] public NativeArray<byte> FaceRegulatorMode;

    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<int> DynRegionFaceCount;
    public int DynamicRegionPoolStart;

    [ReadOnly] public NativeArray<float> FacePressureOffset;

    public int SentinelRegionIndex;
    public float TimeStep;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;

    [WriteOnly] public NativeArray<float> FaceLimitedVel;
    [WriteOnly] public NativeArray<float> FaceMaxSafeAdvection;
    [WriteOnly] public NativeArray<float> FaceCombinedTFactor;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
      {
        FaceLimitedVel[fIdx] = 0f;
        FaceMaxSafeAdvection[fIdx] = 0f;
        FaceCombinedTFactor[fIdx] = 0f;
        return;
      }

      float permeability = FaceGasPermeability[fIdx];
      if (permeability <= 0f && FaceActivePumpRate[fIdx] <= 0f)
      {
        FaceLimitedVel[fIdx] = 0f;
        FaceMaxSafeAdvection[fIdx] = 0f;
        FaceCombinedTFactor[fIdx] = 0f;
        return;
      }

      float pA = PressureKpa[iA];
      float pB = PressureKpa[iB];

      float maxOutputKpa = FaceRegulatorKpa[fIdx];
      if (maxOutputKpa >= 0f)
      {
        if (FaceRegulatorMode[fIdx] == SolarWeb.Pneuma.Data.RegulatorModes.HoldSource)
        {
          // Relief / back-pressure: shut until the inlet rises above the setpoint.
          if (pA <= maxOutputKpa)
          {
            FaceLimitedVel[fIdx] = 0f;
            FaceMaxSafeAdvection[fIdx] = 0f;
            FaceCombinedTFactor[fIdx] = 0f;
            return;
          }
        }
        else if (pA > maxOutputKpa) pA = maxOutputKpa;
      }

      float totalMolesA = TotalUMoles[iA];
      float totalMolesB = TotalUMoles[iB];

      float deltaP = (pA - pB) + FacePressureOffset[fIdx];
      float absDeltaP = math.abs(deltaP);

      float avgSpeedOfSound = (RegionSpeedOfSound[iA] + RegionSpeedOfSound[iB]) * 0.5f;

      // rawVel here represents "Bulk Flow Capacity" (Area * VelocityFactor), not Velocity (m/s)
      // because FaceGasPermeability scales with the number of cells (Area).
      // Multiply absDeltaP by 1000 to convert kPa → Pa so the sqrt gives a correct m/s-scale velocity.
      float rawVel = math.sign(deltaP) * math.sqrt(absDeltaP * 1000f) * permeability;

      // To clamp correctly, we must convert Flow -> Velocity -> Clamp -> Flow.
      // Use FaceGasPermeability (Effective Area) to get the velocity through the permeable part.
      // Using FaceSurfaceArea (Geometric Area) would underestimate velocity for small leaks, bypassing the speed limit.
      float velocity = 0f;

      if (permeability > 1e-6f)
      {
        velocity = rawVel / permeability; // m/s estimate
      }

      float clampedVelocity = math.clamp(velocity, -avgSpeedOfSound, avgSpeedOfSound);

      FaceLimitedVel[fIdx] = clampedVelocity * permeability;

      float denom = (RegionInvVolConst[iA] * TemperatureK[iA]) + (RegionInvVolConst[iB] * TemperatureK[iB]);

      // sourceTotalMoles is used for the safety limit to prevent draining more than exists.
      // Both terms must be in consistent mol units:
      //   term1: absDeltaP [kPa] * 1000 → Pa, divided by denom [Pa/mol] → mol
      //   term2: sourceTotalMoles [µmol] / 1e6 → mol, capped at 0.5/face to prevent oscillation
      // Divide the pressure term by destFaceCount so that N simultaneous inflows into a small
      // region share the equilibration budget (prevents 1-cell pressure spikes).
      // Use destFaceCount=1 for the sentinel (infinite sink) so outflow to space is not throttled.
      int sourceRegIdx = (deltaP > 0) ? iA : iB;
      int destRegIdx = (deltaP > 0) ? iB : iA;
      float sourceTotalMoles = (deltaP > 0) ? (float)totalMolesA : (float)totalMolesB;
      int sourceFaceCount = GetFaceCount(sourceRegIdx);
      int destFaceCount = GetFaceCount(destRegIdx);

      float molesToFix = absDeltaP * 1000f / (denom + 1e-6f);

      // Only a directional pump moves net mass, so only it earns extra net-advection headroom.
      // A face with no flow direction carries a stirring fan — convective counterflow with zero
      // net mass transfer, handled in ComputeFaceThermalFlux. Crediting its rate here let a
      // heated cell shed ~10% of its gas per tick on its own pressure rise, and the expansion
      // cooling charged against that outflow drove the tile to the 1 K floor within seconds.
      float pumpCapacity = (FaceFlowDirection[fIdx] != 0)
          ? FaceActivePumpRate[fIdx] * 1e-6f * TimeStep
          : 0f;

      // The destination-side equilibration budget is the principled limiter: it is the share of
      // the pressure gap this face may close in one tick, so it converges without overshoot.
      float destBudget = (molesToFix * 0.25f / destFaceCount) + pumpCapacity;

      // The source-side cap stops a finite region shedding more than half its contents per face
      // per tick. An unbounded source has no such failure mode, and applying the cap there meant
      // inflow from the outdoors was throttled by the sentinel's fictional one-cell inventory
      // regardless of the pressure difference — hard-capping refill at ~half a cell per face and
      // making that rate swing with ambient pressure.
      bool sourceIsSentinel = sourceRegIdx == SentinelRegionIndex;
      FaceMaxSafeAdvection[fIdx] = sourceIsSentinel
          ? destBudget
          : math.min(destBudget, (sourceTotalMoles / 1e6f) * 0.5f / sourceFaceCount);

      FaceCombinedTFactor[fIdx] = (RegionTFactor[iA] + RegionTFactor[iB]) * 0.5f;
    }

    private int GetFaceCount(int regIdx)
    {
      if (regIdx == SentinelRegionIndex) return 1;
      if (regIdx >= DynamicRegionPoolStart)
      {
        return math.max(1, DynRegionFaceCount[regIdx - DynamicRegionPoolStart]);
      }
      return math.max(1, RegionFaceCounts[regIdx]);
    }
  }
}