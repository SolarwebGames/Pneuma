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
    [ReadOnly] public NativeArray<float> RegionPumpedInflowPerOutflowFace;
    [ReadOnly] public NativeArray<float> RegionPumpedOutflowPerInflowFace;
    [ReadOnly] public NativeArray<int> DynRegionFaceCount;
    public int DynamicRegionPoolStart;

    [ReadOnly] public NativeArray<float> FacePressureOffset;
    /// <summary>Fan-jet air velocity normal to the face (m/s, signed A→B). Optional.</summary>
    [ReadOnly] public NativeArray<float> FaceFanVelocityNormal;
    /// <summary>Region volumes (m³), used to compute local gas density for fan dynamic head. Optional.</summary>
    [ReadOnly] public NativeArray<float> RegionVolumes;
    /// <summary>Region average molar mass (g/mol), used for fan dynamic head. Optional.</summary>
    [ReadOnly] public NativeArray<float> AverageMolarMass;

    public int SentinelRegionIndex;
    public float TimeStep;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    /// <summary>Implicitly resolved pump flow (ResolvePumpRates). Optional; budgets the pump when present.</summary>
    [ReadOnly] public NativeArray<float> FaceEffectivePumpRate;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;

    [WriteOnly] public NativeArray<float> FaceLimitedVel;
    [WriteOnly] public NativeArray<float> FaceMaxSafeAdvection;
    [WriteOnly] public NativeArray<float> FaceCombinedTFactor;

    // Pumped through-flow from a small inlet. Optional (dynamic faces carry no pumps).
    [ReadOnly] public NativeArray<int> RegionFaceListOffsets;
    [ReadOnly] public NativeArray<int> RegionFaceListCounts;
    [ReadOnly] public NativeArray<int> RegionFaceListIndices;
    /// <summary>Last step's net µmol across each face, signed A→B.</summary>
    [ReadOnly] public NativeArray<float> FaceTotalGasFlux;
    /// <summary>
    /// µmol a pump may draw this step on top of half its inlet's contents: what reached the inlet
    /// through its other faces last step. 0 for faces without a running directional pump.
    /// </summary>
    [WriteOnly] public NativeArray<float> FacePumpSourceCreditUMol;
    /// <summary>
    /// For a regulated face, µmol that left side A / side B through their other faces last step:
    /// through-flow a destination passes on, which its regulator need not hold back.
    /// </summary>
    [WriteOnly] public NativeArray<float> FaceRegulatorOutflowCreditA;
    [WriteOnly] public NativeArray<float> FaceRegulatorOutflowCreditB;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      if (iA == SentinelRegionIndex && iB == SentinelRegionIndex)
      {
        FaceLimitedVel[fIdx] = 0f;
        FaceMaxSafeAdvection[fIdx] = 0f;
        FaceCombinedTFactor[fIdx] = 0f;
        WriteSourceCredit(fIdx, 0f);
        return;
      }

      float permeability = FaceGasPermeability[fIdx];
      if (permeability <= 0f && FaceActivePumpRate[fIdx] <= 0f)
      {
        FaceLimitedVel[fIdx] = 0f;
        FaceMaxSafeAdvection[fIdx] = 0f;
        FaceCombinedTFactor[fIdx] = 0f;
        WriteSourceCredit(fIdx, 0f);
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
            WriteSourceCredit(fIdx, 0f);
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

      // sourceTotalMoles is used for the safety limit to prevent draining more than exists.
      // Both terms must be in consistent mol units:
      //   term1: absDeltaP [kPa] * 1000 → Pa, divided by denom [Pa/mol] → mol
      //   term2: sourceTotalMoles [µmol] / 1e6 → mol, capped at 0.5/face to prevent oscillation
      // Divide the pressure term by destFaceCount so that N simultaneous inflows into a small
      // region share the equilibration budget (prevents 1-cell pressure spikes).
      // Use destFaceCount=1 for the sentinel (infinite sink) so outflow to space is not throttled.
      // A running directional pump moves gas its own way whatever the pressures say (its one-way
      // face blocks the reverse), so its source is the pump's inlet. Choosing by pressure sign made
      // a pump lifting into a small pipe that had risen above the room be capped by half the
      // *pipe's* contents, and the pipe flip-flopped every step.
      bool pumpFace = FaceFlowDirection[fIdx] != 0 && FaceActivePumpRate[fIdx] > 0f;
      bool forwardAB = pumpFace ? FaceFlowDirection[fIdx] > 0 : deltaP > 0;
      int sourceRegIdx = forwardAB ? iA : iB;
      int destRegIdx = forwardAB ? iB : iA;
      float sourceTotalMoles = forwardAB ? (float)totalMolesA : (float)totalMolesB;
      int sourceFaceCount = GetFaceCount(sourceRegIdx);
      int destFaceCount = GetFaceCount(destRegIdx);

      bool sourceIsSentinel = sourceRegIdx == SentinelRegionIndex;
      bool destIsSentinel = destRegIdx == SentinelRegionIndex;

      // Exact Gershgorin multi-face stability denominator: each side's pressure sensitivity
      // (R*T/V) scales only by its own open-face count, not the other side's. That prevents
      // a small pipe venting into a large multi-doorway room from being penalized by the
      // room's doorways, while guaranteeing zero pressure overshoot when all faces act at once.
      float srcInvVolT = sourceIsSentinel ? 0f : (RegionInvVolConst[sourceRegIdx] * TemperatureK[sourceRegIdx]);
      float dstInvVolT = destIsSentinel ? 0f : (RegionInvVolConst[destRegIdx] * TemperatureK[destRegIdx]);
      float gershgorinDenom = sourceFaceCount * srcInvVolT + destFaceCount * dstInvVolT;
      float safeMolesToFix = absDeltaP * 1000f / (gershgorinDenom + 1e-6f);

      // Only a directional pump moves net mass, so only it earns extra net-advection headroom.
      // A face with no flow direction carries a stirring fan — convective counterflow with zero
      // net mass transfer, handled in ComputeFaceThermalFlux. Crediting its rate here let a
      // heated cell shed ~10% of its gas per tick on its own pressure rise, and the expansion
      // cooling charged against that outflow drove the tile to the 1 K floor within seconds.
      float pumpCapacity = (FaceFlowDirection[fIdx] != 0)
          ? (FaceEffectivePumpRate.IsCreated ? FaceEffectivePumpRate[fIdx] : FaceActivePumpRate[fIdx]) * 1e-6f * TimeStep
          : 0f;

      // Pure feedforward (1.0f) cancels the upstream/downstream pump's inflow/outflow so the
      // net pressure dynamics are governed solely by the critically damped 0.5 * safeMolesToFix term.
      // Exclude faces carrying direct fan velocity (they already compute their own bounded fanCapacity).
      bool isFanFace = FaceFanVelocityNormal.IsCreated && FaceFanVelocityNormal[fIdx] != 0f;
      float pushCredit = (!sourceIsSentinel && !isFanFace && FaceFlowDirection[fIdx] == 0 && permeability > 0f
          && RegionPumpedInflowPerOutflowFace.IsCreated && sourceRegIdx < DynamicRegionPoolStart)
          ? RegionPumpedInflowPerOutflowFace[sourceRegIdx] * 1e-6f * TimeStep
          : 0f;
      float pullCredit = (!destIsSentinel && !isFanFace && FaceFlowDirection[fIdx] == 0 && permeability > 0f
          && RegionPumpedOutflowPerInflowFace.IsCreated && destRegIdx < DynamicRegionPoolStart)
          ? RegionPumpedOutflowPerInflowFace[destRegIdx] * 1e-6f * TimeStep
          : 0f;
      float throughflowCredit = math.max(pushCredit, pullCredit);

      float fanCapacity = 0f;
      if (FaceFanVelocityNormal.IsCreated && FaceFlowDirection[fIdx] == 0 && permeability > 0f)
      {
        float fanVelNormal = FaceFanVelocityNormal[fIdx];
        if (fanVelNormal != 0f)
        {
          float openness = SolarWeb.Pneuma.MathA.ThermalMath.CalculateFaceOpenness(permeability, FaceSurfaceArea[fIdx]);
          if (openness > 0f)
          {
            bool fanFwd = fanVelNormal > 0f;
            int fanSrc = fanFwd ? iA : iB;
            int fanDst = fanFwd ? iB : iA;
            float fanSrcVol = (fanSrc == SentinelRegionIndex || !RegionVolumes.IsCreated)
                ? 2.5f
                : RegionVolumes[fanSrc];
            float molarDensity = (fanSrcVol > 1e-6f) ? ((float)TotalUMoles[fanSrc] * 1e-6f) / fanSrcVol : 0f;
            float avgMolarMassKgMol = (AverageMolarMass.IsCreated && fanSrc < AverageMolarMass.Length)
                ? AverageMolarMass[fanSrc] * 1e-3f
                : 0.029f;
            float dynHeadKpa = SolarWeb.Pneuma.MathA.FanJetMath.DynamicPressureHeadKpa(
                math.abs(fanVelNormal), molarDensity, avgMolarMassKgMol);
            // Physical axial-fan static stall head: ~4x dynamic head (50 Pa domestic, ~250 Pa industrial),
            // scaled by face openness so closed/leaky seams cannot pressurize.
            float stallHeadKpa = math.max(0.05f, dynHeadKpa * 4f) * openness;
            float adverseP = math.max(0f, PressureKpa[fanDst] - PressureKpa[fanSrc]);
            float remainingHeadKpa = math.max(0f, stallHeadKpa - adverseP);
            if (remainingHeadKpa > 0f && molarDensity > 0f)
            {
              float fanCurve = remainingHeadKpa / (stallHeadKpa + 1e-6f);
              float desiredFanMol = math.abs(fanVelNormal) * FaceSurfaceArea[fIdx] * openness * molarDensity * fanCurve * TimeStep;
              float headSafeMol = (remainingHeadKpa * 1000f / (gershgorinDenom + 1e-6f)) * 0.5f;
              int fanDstFaces = GetFaceCount(fanDst);
              if (fanDstFaces <= 1 || fanDst == SentinelRegionIndex)
              {
                fanCapacity = math.min(desiredFanMol, fanDst == SentinelRegionIndex ? desiredFanMol : headSafeMol);
              }
              else
              {
                // Open corridor/loop: credit last step's outflow through the destination's other faces
                // so circulation ramps smoothly to steady state without overshooting stallHeadKpa.
                float dstOutflowMol = math.max(0f, -NetInflowExcept(fanDst, fIdx)) * 1e-6f;
                fanCapacity = math.min(desiredFanMol, headSafeMol + dstOutflowMol);
              }
            }
          }
        }
      }

      // Half of the Gershgorin bound (0.5f) is critically damped with zero overshoot, plus any
      // active pump, fan jet headroom, or steady pumped through-flow on this face.
      float destBudget = (safeMolesToFix * 0.5f) + pumpCapacity + fanCapacity + throughflowCredit;

      // The source-side cap stops a finite region shedding more than half its contents per face
      // per tick. Any gas actively pumped INTO sourceRegIdx on this same tick (pushCredit) can
      // pass straight through without draining sourceRegIdx.
      // A pump drawing from a small pipe that is refilled as fast as it is emptied (a radiator's
      // return line) may also take what reached that pipe through its other faces last step;
      // half its contents per step alone held a 0.15 m³ return line to ~6 mol/s, far below what the
      // vent's motor could move.
      float pumpSourceCredit = (pumpFace && !sourceIsSentinel) ? SourceInflowCredit(sourceRegIdx, fIdx) : 0f;
      WriteSourceCredit(fIdx, pumpSourceCredit);
      float maxSourceOutflow = (sourceTotalMoles / 1e6f) * 0.5f / sourceFaceCount + pushCredit
                             + pumpSourceCredit * 1e-6f;
      FaceMaxSafeAdvection[fIdx] = sourceIsSentinel
          ? destBudget
          : math.min(destBudget, maxSourceOutflow);

      FaceCombinedTFactor[fIdx] = (RegionTFactor[iA] + RegionTFactor[iB]) * 0.5f;
    }

    private void WriteSourceCredit(int fIdx, float credit)
    {
      if (FacePumpSourceCreditUMol.IsCreated) FacePumpSourceCreditUMol[fIdx] = credit;
      if (FaceRegulatorOutflowCreditA.IsCreated && FaceRegulatorOutflowCreditB.IsCreated)
      {
        bool regulated = FaceRegulatorKpa[fIdx] >= 0f
            && FaceRegulatorMode[fIdx] != SolarWeb.Pneuma.Data.RegulatorModes.HoldSource;
        FaceRegulatorOutflowCreditA[fIdx] = regulated ? math.max(0f, -NetInflowExcept(FaceRegionA[fIdx], fIdx)) : 0f;
        FaceRegulatorOutflowCreditB[fIdx] = regulated ? math.max(0f, -NetInflowExcept(FaceRegionB[fIdx], fIdx)) : 0f;
      }
    }

    /// <summary>Last step's µmol into a static region through every face except <paramref name="exceptFace"/>.</summary>
    private float SourceInflowCredit(int region, int exceptFace) => math.max(0f, NetInflowExcept(region, exceptFace));

    /// <summary>Last step's net µmol into a static region through every face except <paramref name="exceptFace"/> (signed).</summary>
    private float NetInflowExcept(int region, int exceptFace)
    {
      if (!FaceTotalGasFlux.IsCreated || !RegionFaceListOffsets.IsCreated || region < 0
          || region == SentinelRegionIndex
          || region >= DynamicRegionPoolStart || region >= RegionFaceListOffsets.Length) return 0f;
      int off = RegionFaceListOffsets[region];
      int cnt = RegionFaceListCounts[region];
      float inflow = 0f;
      for (int i = 0; i < cnt; i++)
      {
        int fi = RegionFaceListIndices[off + i];
        if (fi == exceptFace) continue;
        float flux = FaceTotalGasFlux[fi];
        inflow += FaceRegionB[fi] == region ? flux : -flux;
      }
      return inflow;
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