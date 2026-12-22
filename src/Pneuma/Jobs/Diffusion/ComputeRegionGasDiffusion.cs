using System.Numerics;
using SolarWeb.Pneuma.Logging;
using SolarWeb.Pneuma.Simd;
using SolarWeb.Pneuma.Compiler;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Diffusion
{
  /// <summary>
  /// Per-face, per-gas transport flux.
  ///
  /// Batched over faces. Each batch first resolves everything that depends only on the face
  /// (velocity, wind, valve state, convective exchange, face counts, limits) into stack arrays, then
  /// runs gases Ã— faces over just the per-gas maths. The per-face work used to be repeated once per
  /// gas; it is by far the larger share of the cost.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct ComputeRegionGasDiffusion : IJobParallelForBatch
  {
    public const int MaxBatch = 64;

    [ReadOnly, NoAlias] public NativeArray<float> MolarFractions;
    [NativeDisableParallelForRestriction, NoAlias] public NativeArray<float> FaceGasFlux;
    [ReadOnly] public NativeArray<float> GasMolarHeatCapacityCp;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceTotalGasFlux;
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceTotalHeatCapFlux;

    [ReadOnly] public NativeArray<int> FaceRegionA;
    [ReadOnly] public NativeArray<int> FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceLimitedVel;
    [ReadOnly] public NativeArray<float> FaceMaxSafeAdvection;
    [ReadOnly] public NativeArray<float> FaceTFactor;
    [ReadOnly] public NativeArray<float> FaceGasPermeability;
    [ReadOnly] public NativeArray<float> FaceSurfaceArea;
    [ReadOnly] public NativeArray<float> S_Constants;
    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> RegionInvVolConst;
    /// <summary>Region gas volumes (m^3), for the convective-mixing molar density.</summary>
    [ReadOnly] public NativeArray<float> RegionVolumes;

    [ReadOnly] public NativeArray<float> GasCollisionDiameters;
    [ReadOnly] public NativeArray<float> MinCollisionDiameter;
    [ReadOnly] public NativeArray<float> MaxCollisionDiameter;
    [ReadOnly] public NativeArray<sbyte> FaceFlowDirection;
    [ReadOnly] public NativeArray<float> FaceActivePumpRate;
    [ReadOnly] public NativeArray<float> FaceMaxPumpPressureKpa;
    /// <summary>Motor rating (W) of each face's pump; caps its flow by the work it can do. Optional.</summary>
    [ReadOnly] public NativeArray<float> FaceMaxPumpPowerW;
    /// <summary>Implicitly resolved pump flow (ResolvePumpRates). Optional; used in place of the curve when present.</summary>
    [ReadOnly] public NativeArray<float> FaceEffectivePumpRate;
    /// <summary>Extra µmol each pump may draw from its inlet this step (PrecomputeFacePhysics). Optional.</summary>
    [ReadOnly] public NativeArray<float> FacePumpSourceCreditUMol;
    /// <summary>µmol that left each side of a regulated face through its other faces last step (PrecomputeFacePhysics). Optional.</summary>
    [ReadOnly] public NativeArray<float> FaceRegulatorOutflowCreditA;
    [ReadOnly] public NativeArray<float> FaceRegulatorOutflowCreditB;
    [ReadOnly] public NativeArray<float> FaceRegulatorKpa;
    /// <summary>Per-face <see cref="SolarWeb.Pneuma.Data.RegulatorModes"/>: how FaceRegulatorKpa limits flow.</summary>
    [ReadOnly] public NativeArray<byte> FaceRegulatorMode;

    // Ports under a vessel's liquid pass liquid (AccumulateRegionDiffusionFlux), not gas. Left
    // unassigned for dynamic faces, which join rooms.
    [ReadOnly] public NativeArray<float> FacePortDepthA;
    [ReadOnly] public NativeArray<float> FacePortDepthB;
    [ReadOnly] public NativeArray<byte> RetainsLiquidPool;
    [ReadOnly] public NativeArray<float> LiquidVolumeM3;
    /// <summary>Optional: ice volume per region; with the liquid it sets the surface over a port.</summary>
    [ReadOnly] public NativeArray<float> SolidVolumeM3;
    /// <summary>Per region, 1 where the region floods (RegionPhysicsBuffer.Floodable): its ports go under like a vessel's.</summary>
    [ReadOnly] public NativeArray<byte> Floodable;

    /// <summary>
    /// True when the outdoors is a liquid body (ExternalEnvironment.IsSubmerged). The sentinel then
    /// holds no free gas: every port onto it is under liquid, so nothing diffuses or flows in from it,
    /// while gas above its pressure still escapes out to it (advection uses the source side's port).
    /// </summary>
    public bool SentinelSubmerged;

    [ReadOnly] public NativeArray<float> FaceWindExposureX;
    [ReadOnly] public NativeArray<float> FaceWindExposureZ;
    [ReadOnly] public NativeArray<float> FaceFanVelocityNormal;
    [ReadOnly] public NativeArray<float> FaceFanSpeed;
    [ReadOnly] public NativeArray<float> AverageMolarMass;
    public float2 WindVelocity;

    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<float> RegionPumpedInflowPerOutflowFace;
    [ReadOnly] public NativeArray<int> DynRegionFaceCount;
    public int DynamicRegionPoolStart;
    public int SentinelRegionIndex;

    public int RegionStride;
    public int FaceStride;
    public int GasCount;
    public float TimeStep;

    /// <summary>
    /// Volume (m^3) to credit the sentinel with when computing its molar density for convective
    /// mixing. Passed in rather than read from AtmosphereGrid.DefaultCellVolume to keep Runtime/Jobs
    /// from naming types in Runtime/Simulation. That used to be enforced by an assembly boundary;
    /// since the Burst split was collapsed into one assembly it is a convention, but the layering is
    /// still worth keeping - a job struct reaching up into the orchestration layer is how you end up
    /// unable to schedule it.
    /// </summary>
    public float SentinelCellVolume;

    /// <summary>
    /// EXPERIMENTAL, off by default. Writes zero flux for any face whose two regions are both
    /// quiescent (ActiveTicks == 0), instead of computing it. Exists so QuiescentFaceSkipTests can
    /// measure what that costs in fidelity before anything relies on it: quiescence only means
    /// pressure and temperature held still, which is not the same as no gas moving (counter-diffusion
    /// at equal pressure, steady pumped through-flow, sources too slow to cross the threshold).
    /// </summary>
    public bool SkipQuiescentFaces;
    /// <summary>Per region, from SyncAndPrecomputeRegions. Read only when SkipQuiescentFaces.</summary>
    [ReadOnly] public NativeArray<int> ActiveTicks;
    /// <summary>
    /// Optional RegionPhysics.GasPresentMask. A gas whose bit is clear has +0 fractions on both sides
    /// of every face, for which the vector kernel stores +0 in every lane; its row is cleared instead.
    /// The valve, regulator and scalar-tail passes still run, so the result is bit-identical.
    /// </summary>
    [ReadOnly] public NativeArray<long> GasPresentMask;

    public void Execute(int startIndex, int count)
    {
      // â”€â”€ Phase A: per-face scalars (gas-independent) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
      int* faceA = stackalloc int[MaxBatch];
      int* faceB = stackalloc int[MaxBatch];
      byte* skip = stackalloc byte[MaxBatch];
      byte* aIsSentinel = stackalloc byte[MaxBatch];
      byte* bIsSentinel = stackalloc byte[MaxBatch];
      sbyte* flowDirs = stackalloc sbyte[MaxBatch];
      byte* valveOpen = stackalloc byte[MaxBatch];
      float* combinedVels = stackalloc float[MaxBatch];
      float* perms = stackalloc float[MaxBatch];
      float* tFactors = stackalloc float[MaxBatch];
      float* exchanges = stackalloc float[MaxBatch];
      float* limitingMolesArr = stackalloc float[MaxBatch];
      float* faceScales = stackalloc float[MaxBatch];
      float* nAs = stackalloc float[MaxBatch];
      float* nBs = stackalloc float[MaxBatch];
      float* dirPumpRates = stackalloc float[MaxBatch];
      float* pumpSourceCredits = stackalloc float[MaxBatch];
      float* advLimits = stackalloc float[MaxBatch];
      float* safetyFactors = stackalloc float[MaxBatch];
      float* headroomQuarter = stackalloc float[MaxBatch];
      float* headroomFaceCount = stackalloc float[MaxBatch];
      float* gasPassA = stackalloc float[MaxBatch];
      float* gasPassB = stackalloc float[MaxBatch];
      int* aSentMask = stackalloc int[MaxBatch];
      int* bSentMask = stackalloc int[MaxBatch];
      int* skipMask = stackalloc int[MaxBatch];
      float* fracAs = stackalloc float[MaxBatch];
      float* fracBs = stackalloc float[MaxBatch];
      bool anyValve = false;
      bool anyRegulator = false;
      bool anyActive = false;

      float combinedScale = TimeStep * 1_000_000f;

      for (int j = 0; j < count; j++)
      {
        int fIdx = startIndex + j;
        int iA = FaceRegionA[fIdx];
        int iB = FaceRegionB[fIdx];
        faceA[j] = iA;
        faceB[j] = iB;

        bool aSent = iA == SentinelRegionIndex;
        bool bSent = iB == SentinelRegionIndex;
        aIsSentinel[j] = (byte)(aSent ? 1 : 0);
        bIsSentinel[j] = (byte)(bSent ? 1 : 0);
        aSentMask[j] = aSent ? -1 : 0;
        bSentMask[j] = bSent ? -1 : 0;

        if (aSent && bSent)
        {
          skip[j] = 1;
          skipMask[j] = -1;
          continue;
        }
        if (SkipQuiescentFaces && !aSent && !bSent && ActiveTicks[iA] == 0 && ActiveTicks[iB] == 0)
        {
          skip[j] = 1;
          skipMask[j] = -1;
          continue;
        }

        float perm = FaceGasPermeability[fIdx];
        float vel = FaceLimitedVel[fIdx];
        float pumpRateRaw = FaceActivePumpRate[fIdx];
        if (perm <= 0f && vel == 0f && pumpRateRaw == 0f)
        {
          skip[j] = 1;
          skipMask[j] = -1;
          continue;
        }

        skip[j] = 0;
        skipMask[j] = 0;
        anyActive = true;

        perms[j] = perm;
        tFactors[j] = FaceTFactor[fIdx];

        sbyte flowDir = FaceFlowDirection[fIdx];
        flowDirs[j] = flowDir;
        if (flowDir != 0) anyValve = true;
        if (FaceRegulatorKpa[fIdx] >= 0f) anyRegulator = true;

        // Wind must pass the same permeability gate as pressure-driven flow. FaceLimitedVel is
        // already scaled by permeability in PrecomputeFacePhysics, so a sealed face contributes no
        // bulk flow — but FaceAggregator accumulates WindExposure for every contributing cell
        // regardless of how sealed it is, so an ungated wind term advected gas straight through an
        // intact wall. Per-face, so it scales every gas equally and the cancellation below holds.
        float windVel = (WindVelocity.x * FaceWindExposureX[fIdx] + WindVelocity.y * FaceWindExposureZ[fIdx])
            * perm;
        float fanVelMolPerS = 0f;
        float openness = (perm > 0f)
            ? SolarWeb.Pneuma.MathA.ThermalMath.CalculateFaceOpenness(perm, FaceSurfaceArea[fIdx])
            : 0f;
        if (FaceFanVelocityNormal.IsCreated && openness > 0f)
        {
          float fanVelNormal = FaceFanVelocityNormal[fIdx];
          if (fanVelNormal != 0f)
          {
            int fanSrc = fanVelNormal > 0f ? iA : iB;
            int fanDst = fanVelNormal > 0f ? iB : iA;
            float fanSrcVol = (fanSrc == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[fanSrc];
            float molarDensity = (fanSrcVol > 1e-6f) ? ((float)TotalUMoles[fanSrc] * 1e-6f) / fanSrcVol : 0f;
            float avgMolarMassKgMol = (AverageMolarMass.IsCreated && fanSrc < AverageMolarMass.Length)
                ? AverageMolarMass[fanSrc] * 1e-3f
                : 0.029f;
            float dynHeadKpa = SolarWeb.Pneuma.MathA.FanJetMath.DynamicPressureHeadKpa(
                math.abs(fanVelNormal), molarDensity, avgMolarMassKgMol);
            float stallHeadKpa = math.max(0.05f, dynHeadKpa * 4f) * openness;
            float adverseP = math.max(0f, PressureKpa[fanDst] - PressureKpa[fanSrc]);
            float fanCurve = math.saturate((stallHeadKpa - adverseP) / (stallHeadKpa + 1e-6f));
            fanVelMolPerS = fanVelNormal * FaceSurfaceArea[fIdx] * openness * molarDensity * fanCurve;
          }
        }
        float combinedVel = vel + windVel + fanVelMolPerS;
        if (flowDir != 0)
        {
          combinedVel = math.select(math.min(0f, combinedVel), math.max(0f, combinedVel), flowDir > 0);
        }
        combinedVels[j] = combinedVel;

        // One-way (check-valve) faces only pass anything while the pressure/wind gradient drives
        // bulk flow in the allowed direction (combinedVel is already direction-masked above, so
        // nonzero means the valve is open).
        valveOpen[j] = (byte)((flowDir > 0 ? combinedVel > 0f : combinedVel < 0f) ? 1 : 0);

        // Convective mixing exchange rate â€” see the per-gas loop for why it rides the gradient.
        float exchange = 0f;
        if (perm > 0f)
        {
          int hot = (TemperatureK[iA] > TemperatureK[iB]) ? iA : iB;
          float hotVolume = (hot == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[hot];
          float forced = (flowDir == 0) ? FaceActivePumpRate[fIdx] : 0f;

          if (FaceFanSpeed.IsCreated && flowDir == 0 && openness > 0f && hotVolume > 1e-6f)
          {
            float fanSpeed = FaceFanSpeed[fIdx];
            if (fanSpeed > 0f)
            {
              float hotDensityUMolM3 = (float)TotalUMoles[hot] / hotVolume;
              float fanEntrain = fanSpeed * FaceSurfaceArea[fIdx] * openness * hotDensityUMolM3 * 0.25f;
              forced = math.max(forced, fanEntrain);
            }
          }

          exchange = SolarWeb.Pneuma.MathA.ThermalMath.CalculateConvectiveExchangeUMoles(
              TemperatureK[iA], TemperatureK[iB], FaceSurfaceArea[fIdx],
              (float)TotalUMoles[hot], hotVolume, forced, openness);
        }
        exchanges[j] = exchange;

        // Gas passes a port only in proportion to how far it is out of the liquid. Every factor here
        // is per face, so it scales all gases equally and the per-gas cancellation still holds.
        float passA = 1f - PortSubmergence(iA, fIdx, sideA: true);
        float passB = 1f - PortSubmergence(iB, fIdx, sideA: false);
        gasPassA[j] = passA;
        gasPassB[j] = passB;
        if (passA < 1f || passB < 1f)
        {
          float both = math.min(passA, passB);
          perms[j] *= both;
          exchanges[j] *= both;
          combinedVels[j] = combinedVel * (combinedVel > 0f ? passA : passB);
          if (combinedVels[j] == 0f) valveOpen[j] = 0;
        }

        float nA = (float)TotalUMoles[iA];
        float nB = (float)TotalUMoles[iB];
        // Credit simultaneous pumped inflow into a small intermediate plenum on passive faces so
        // the source-drain cap does not force the pipe to inflate just to pass its pumped flow.
        if (flowDir == 0 && RegionPumpedInflowPerOutflowFace.IsCreated)
        {
          if (!aSent && iA < DynamicRegionPoolStart) nA += RegionPumpedInflowPerOutflowFace[iA] * TimeStep * 2f;
          if (!bSent && iB < DynamicRegionPoolStart) nB += RegionPumpedInflowPerOutflowFace[iB] * TimeStep * 2f;
        }
        nAs[j] = nA;
        nBs[j] = nB;

        // The finite side sets the scale. min() would hand the limit to the sentinel, whose
        // one-cell inventory is a density figure rather than a capacity â€” see LimitingMoles.
        limitingMolesArr[j] = SolarWeb.Pneuma.MathA.ThermalMath.LimitingMoles(nA, nB, aSent, bSent);

        // Face count must be PER-FACE, never the source side's. Picking it by the sign of a gas's
        // own flux is exactly the per-gas condition the header of the gas loop forbids: gases
        // moving A->B would be divided by faceCount(A) and gases moving B->A by faceCount(B), so
        // the clamped rates stop being a common multiple of (fracA - fracB) and sum_g stops
        // cancelling. The larger count is the tighter limit, so max() is the safe direction.
        faceScales[j] = (float)math.max(GetFaceCount(iA), GetFaceCount(iB));

        // Back-pressure and motor power: the head curve and the work the pump can afford.
        float pumpRate = FaceActivePumpRate[fIdx];
        if (pumpRate > 0f && flowDir != 0)
        {
          int src = flowDir > 0 ? iA : iB;
          int dst = flowDir > 0 ? iB : iA;
          float maxPowerW = FaceMaxPumpPowerW.IsCreated ? FaceMaxPumpPowerW[fIdx] : 0f;
          pumpRate = FaceEffectivePumpRate.IsCreated
              ? FaceEffectivePumpRate[fIdx]
              : SolarWeb.Pneuma.MathA.ThermalMath.LimitGasPumpRate(
                  pumpRate, PressureKpa[src], PressureKpa[dst], TemperatureK[src],
                  FaceMaxPumpPressureKpa[fIdx], maxPowerW);
        }
        // A pump whose inlet is under liquid lifts liquid instead (AccumulateRegionDiffusionFlux).
        pumpRate *= flowDir > 0 ? gasPassA[j] : gasPassB[j];
        dirPumpRates[j] = (float)flowDir * pumpRate;
        // What reached the pump's inlet through its other faces last step (PrecomputeFacePhysics):
        // a refilled small inlet can pass that on as well as half its own contents.
        pumpSourceCredits[j] = (flowDir != 0 && FacePumpSourceCreditUMol.IsCreated) ? FacePumpSourceCreditUMol[fIdx] : 0f;

        advLimits[j] = math.abs(FaceMaxSafeAdvection[fIdx] * 1_000_000f);
        safetyFactors[j] = (flowDir != 0) ? 0.9f : 0.5f;

        // An unbounded source cannot supply its own drain limit, so the destination's headroom
        // becomes the stability scale: fill toward ambient, a quarter of the remaining gap per face
        // per tick. When the sentinel is the source the destination is always the other side, so
        // everything except the gas's source fraction is fixed per face. Mirrors
        // ThermalMath.DestinationHeadroomUMoles with sourceFrac factored out.
        float quarter = 0f;
        float destFaceCount = 1f;
        if (aSent || bSent)
        {
          int destIdx = aSent ? iB : iA;
          float destInvVolConst = RegionInvVolConst.IsCreated ? RegionInvVolConst[destIdx] : 0f;
          float denom = destInvVolConst * TemperatureK[destIdx];
          float gapKpa = PressureKpa[SentinelRegionIndex] - PressureKpa[destIdx];
          if (denom > 1e-6f && gapKpa > 0f)
          {
            float uMolesToTarget = (gapKpa * 1000f / denom) * 1_000_000f;
            quarter = uMolesToTarget * 0.25f;
          }
          destFaceCount = math.max(1, GetFaceCount(destIdx));
        }
        headroomQuarter[j] = quarter;
        headroomFaceCount[j] = destFaceCount;
      }

      // â”€â”€ Phase B: per-gas maths â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
      float* fractions = (float*)MolarFractions.GetUnsafeReadOnlyPtr();
      float* fluxOut = (float*)FaceGasFlux.GetUnsafePtr();
      float* pMinDia = (float*)MinCollisionDiameter.GetUnsafeReadOnlyPtr() + startIndex;
      float* pMaxDia = (float*)MaxCollisionDiameter.GetUnsafeReadOnlyPtr() + startIndex;
      float* pRegKpa = (float*)FaceRegulatorKpa.GetUnsafeReadOnlyPtr() + startIndex;

      bool canVectorize = FluxKernels.UseVector && Vector.IsHardwareAccelerated;
      int w = Vector<float>.Count;

      bool fusedSum = FaceTotalGasFlux.IsCreated && FaceTotalHeatCapFlux.IsCreated && GasMolarHeatCapacityCp.IsCreated;
      float* pTotalGas = fusedSum ? (float*)FaceTotalGasFlux.GetUnsafePtr() + startIndex : null;
      float* pTotalHeat = fusedSum ? (float*)FaceTotalHeatCapFlux.GetUnsafePtr() + startIndex : null;
      if (fusedSum)
      {
        UnsafeUtility.MemClear(pTotalGas, (long)count * sizeof(float));
        UnsafeUtility.MemClear(pTotalHeat, (long)count * sizeof(float));
      }

      if (!anyActive)
      {
        long rowBytes = (long)count * sizeof(float);
        for (int g = 0; g < GasCount; g++)
        {
          UnsafeUtility.MemClear(fluxOut + (g * FaceStride + startIndex), rowBytes);
        }
        return;
      }

      var vZero = Vector<float>.Zero;
      var vOne = Vector<float>.One;
      var vCombinedScale = new Vector<float>(combinedScale);
      var vTimeStep = new Vector<float>(TimeStep);
      var vQuarter = new Vector<float>(0.25f);

      long presentMask = GasPresentMask.IsCreated && GasCount <= 64 ? GasPresentMask[0] : -1L;

      for (int g = 0; g < GasCount; g++)
      {
        float sConstant = S_Constants[g];
        float gasDiameter = GasCollisionDiameters[g];

        float* gasFractions = fractions + g * RegionStride;
        float* gasFlux = fluxOut + (g * FaceStride + startIndex);

        float scaledS = sConstant * combinedScale;

        int j = 0;
        bool gasAbsent = presentMask != -1L && ((presentMask >> g) & 1L) == 0;
        if (canVectorize)
        {
          if (gasAbsent)
          {
            // Same lanes the vector loop below would have written, all +0; the valve and regulator
            // passes after it still run on the zero fractions.
            for (int k = 0; k < count; k++) { fracAs[k] = 0f; fracBs[k] = 0f; }
            j = count - (count % w);
            UnsafeUtility.MemClear(gasFlux, (long)j * sizeof(float));
          }
          else
          {
            for (int k = 0; k < count; k++)
            {
              if (skip[k] != 0) { fracAs[k] = 0f; fracBs[k] = 0f; }
              else { fracAs[k] = gasFractions[faceA[k]]; fracBs[k] = gasFractions[faceB[k]]; }
            }
          }

          var vGasDia = new Vector<float>(gasDiameter);
          var vScaledS = new Vector<float>(scaledS);

          for (; j <= count - w; j += w)
          {
            var vMinDia = Vector.LoadUnsafe(ref *(pMinDia + j));
            var vMaxDia = Vector.LoadUnsafe(ref *(pMaxDia + j));
            var canPass = Vector.BitwiseAnd(Vector.GreaterThanOrEqual(vGasDia, vMinDia), Vector.LessThanOrEqual(vGasDia, vMaxDia));
            var vMask = Vector.ConditionalSelect(canPass, vOne, vZero);

            var vFracA = Vector.LoadUnsafe(ref *(fracAs + j));
            var vFracB = Vector.LoadUnsafe(ref *(fracBs + j));
            var vCombinedVel = Vector.LoadUnsafe(ref *(combinedVels + j));
            var vPerm = Vector.LoadUnsafe(ref *(perms + j));
            var vTFactor = Vector.LoadUnsafe(ref *(tFactors + j));
            var vExchange = Vector.LoadUnsafe(ref *(exchanges + j));
            var vLimitingMoles = Vector.LoadUnsafe(ref *(limitingMolesArr + j));
            var vFaceScale = Vector.LoadUnsafe(ref *(faceScales + j));
            var vAdvLimit = Vector.LoadUnsafe(ref *(advLimits + j));
            var vSafety = Vector.LoadUnsafe(ref *(safetyFactors + j));
            var vNA = Vector.LoadUnsafe(ref *(nAs + j));
            var vNB = Vector.LoadUnsafe(ref *(nBs + j));
            var vHeadQ = Vector.LoadUnsafe(ref *(headroomQuarter + j));
            var vHeadFC = Vector.LoadUnsafe(ref *(headroomFaceCount + j));
            var vASent = Vector.LoadUnsafe(ref *(aSentMask + j));
            var vBSent = Vector.LoadUnsafe(ref *(bSentMask + j));
            var vSkip = Vector.LoadUnsafe(ref *(skipMask + j));

            var vAdvFrac = Vector.ConditionalSelect(Vector.GreaterThan(vCombinedVel, vZero), vFracA, vFracB);
            var vAdvRate = vCombinedVel * vAdvFrac * vCombinedScale;

            var vDiffFrac = vFracA - vFracB;
            var vDiffRate = vPerm * vDiffFrac * vTFactor * vScaledS;
            var vConv = vExchange * vDiffFrac * vTimeStep;
            vDiffRate = Vector.ConditionalSelect(Vector.GreaterThan(vPerm, vZero), vDiffRate + vConv, vDiffRate);

            var vGradLimit = Vector.Abs(vDiffFrac) * vLimitingMoles * vQuarter / vFaceScale;
            vDiffRate = Vector.ConditionalSelect(Vector.GreaterThan(vDiffRate, vGradLimit), vGradLimit,
                Vector.ConditionalSelect(Vector.LessThan(vDiffRate, -vGradLimit), -vGradLimit, vDiffRate));

            var vSrcFrac = Vector.ConditionalSelect(Vector.GreaterThan(vAdvRate, vZero), vFracA, vFracB);
            var vPerGasLimit = vAdvLimit * vSrcFrac;
            var vLimAdv = Vector.ConditionalSelect(Vector.GreaterThan(vAdvRate, vPerGasLimit), vPerGasLimit,
                Vector.ConditionalSelect(Vector.LessThan(vAdvRate, -vPerGasLimit), -vPerGasLimit, vAdvRate));

            var vFlux = vLimAdv + vDiffRate;

            var vFwd = Vector.GreaterThan(vFlux, vZero);
            var vNetSrcFrac = Vector.ConditionalSelect(vFwd, vFracA, vFracB);
            var vNetSrcMoles = Vector.ConditionalSelect(vFwd, vNA, vNB);
            var vCombLimit = (vNetSrcMoles * vNetSrcFrac * vSafety) / vFaceScale;
            var vSentLimit = (vHeadQ * vNetSrcFrac) / vHeadFC;
            var vNetSent = Vector.ConditionalSelect(vFwd, vASent, vBSent);
            vCombLimit = Vector.ConditionalSelect(vNetSent, vSentLimit, vCombLimit);

            vFlux = Vector.ConditionalSelect(Vector.GreaterThan(vFlux, vCombLimit), vCombLimit,
                Vector.ConditionalSelect(Vector.LessThan(vFlux, -vCombLimit), -vCombLimit, vFlux));

            vFlux = Vector.ConditionalSelect(vSkip, vZero, vFlux * vMask);
            vFlux.StoreUnsafe(ref *(gasFlux + j));
          }

          if (anyValve)
          {
            for (int k = 0; k < j; k++)
            {
              sbyte flowDir = flowDirs[k];
              if (flowDir == 0 || skip[k] != 0) continue;

              bool canPass = (gasDiameter >= pMinDia[k]) & (gasDiameter <= pMaxDia[k]);
              if (!canPass) { gasFlux[k] = 0f; continue; }

              float fracA = fracAs[k];
              float fracB = fracBs[k];
              float combinedVel = combinedVels[k];

              float advectedFrac = math.select(fracB, fracA, combinedVel > 0);
              float advectionRate = combinedVel * advectedFrac * combinedScale;

              float diffusionRate = perms[k] * (fracA - fracB) * tFactors[k] * scaledS;
              if (perms[k] > 0f)
                diffusionRate += exchanges[k] * (fracA - fracB) * TimeStep;

              diffusionRate = valveOpen[k] != 0
                  ? math.select(math.min(0f, diffusionRate), math.max(0f, diffusionRate), flowDir > 0)
                  : 0f;

              float gradEquilLimit = math.abs(fracA - fracB) * limitingMolesArr[k] * 0.25f / faceScales[k];
              diffusionRate = math.clamp(diffusionRate, -gradEquilLimit, gradEquilLimit);

              float pumpedFrac = math.select(fracB, fracA, flowDir > 0);
              float pumpFlux = dirPumpRates[k] * pumpedFrac * TimeStep;

              float advectionPlusPump = advectionRate + pumpFlux;
              float sourceFrac = math.select(fracB, fracA, advectionPlusPump > 0);
              float perGasLimit = advLimits[k] * sourceFrac;
              float limitedAdvection = math.clamp(advectionPlusPump, -perGasLimit, perGasLimit);

              float fluxVal = limitedAdvection + diffusionRate;

              bool forward = fluxVal > 0;
              float netSrcFrac = forward ? fracA : fracB;
              float netSrcMoles = forward ? nAs[k] : nBs[k];
              float combinedLimit = (netSrcMoles * netSrcFrac * safetyFactors[k]) / faceScales[k];

              bool netSrcIsSentinel = forward ? aIsSentinel[k] != 0 : bIsSentinel[k] != 0;
              if (netSrcIsSentinel)
                combinedLimit = (headroomQuarter[k] * netSrcFrac) / headroomFaceCount[k];
              else if (forward == (flowDirs[k] > 0) && flowDirs[k] != 0)
                combinedLimit += pumpSourceCredits[k] * netSrcFrac;

              fluxVal = math.clamp(fluxVal, -combinedLimit, combinedLimit);
              fluxVal = math.select(math.min(0f, fluxVal), math.max(0f, fluxVal), flowDir > 0);

              gasFlux[k] = fluxVal;
            }
          }

          if (anyRegulator)
          {
            for (int k = 0; k < j; k++)
            {
              if (skip[k] != 0) continue;
              float maxRegP = pRegKpa[k];
              float fv = gasFlux[k];
              if (maxRegP >= 0f && fv != 0f)
              {
                bool canPass = (gasDiameter >= pMinDia[k]) & (gasDiameter <= pMaxDia[k]);
                if (canPass)
                {
                  fv = ApplyRegulator(fv, maxRegP, FaceRegulatorMode[startIndex + k], faceA[k], faceB[k], fracAs[k], fracBs[k], startIndex + k);
                  gasFlux[k] = fv;
                }
              }
            }
          }
        }

        for (; j < count; j++)
        {
          if (skip[j] != 0)
          {
            gasFlux[j] = 0f;
            continue;
          }

          int iA = faceA[j];
          int iB = faceB[j];

          bool canPass = (gasDiameter >= pMinDia[j]) & (gasDiameter <= pMaxDia[j]);
          float mask = math.select(0f, 1f, canPass);

          float fracA = gasFractions[iA];
          float fracB = gasFractions[iB];

          sbyte flowDir = flowDirs[j];
          float combinedVel = combinedVels[j];

          float advectedFrac = math.select(fracB, fracA, combinedVel > 0);
          float advectionRate = combinedVel * advectedFrac * combinedScale;

          float diffusionRate = perms[j] * (fracA - fracB) * tFactors[j] * scaledS;

          if (perms[j] > 0f)
          {
            diffusionRate += exchanges[j] * (fracA - fracB) * TimeStep;
          }

          if (flowDir != 0)
          {
            diffusionRate = valveOpen[j] != 0
                ? math.select(math.min(0f, diffusionRate), math.max(0f, diffusionRate), flowDir > 0)
                : 0f;
          }

          float gradEquilLimit = math.abs(fracA - fracB) * limitingMolesArr[j] * 0.25f / faceScales[j];
          diffusionRate = math.clamp(diffusionRate, -gradEquilLimit, gradEquilLimit);

          float pumpedFrac = math.select(fracB, fracA, flowDir > 0);
          float pumpFlux = dirPumpRates[j] * pumpedFrac * TimeStep;

          float advectionPlusPump = advectionRate + pumpFlux;
          float sourceFrac = math.select(fracB, fracA, advectionPlusPump > 0);
          float perGasLimit = advLimits[j] * sourceFrac;
          float limitedAdvection = math.clamp(advectionPlusPump, -perGasLimit, perGasLimit);

          float fluxVal = limitedAdvection + diffusionRate;

          bool forward = fluxVal > 0;
          float netSrcFrac = forward ? fracA : fracB;
          float netSrcMoles = forward ? nAs[j] : nBs[j];
          float combinedLimit = (netSrcMoles * netSrcFrac * safetyFactors[j]) / faceScales[j];

          bool netSrcIsSentinel = forward ? aIsSentinel[j] != 0 : bIsSentinel[j] != 0;
          if (netSrcIsSentinel)
          {
            combinedLimit = (headroomQuarter[j] * netSrcFrac) / headroomFaceCount[j];
          }
          else if (forward == (flowDirs[j] > 0) && flowDirs[j] != 0)
          {
            combinedLimit += pumpSourceCredits[j] * netSrcFrac;
          }

          fluxVal = math.clamp(fluxVal, -combinedLimit, combinedLimit);

          if (flowDir != 0)
          {
            fluxVal = math.select(math.min(0f, fluxVal), math.max(0f, fluxVal), flowDir > 0);
          }

          float maxRegP = pRegKpa[j];
          if (maxRegP >= 0f && fluxVal != 0f)
          {
            fluxVal = ApplyRegulator(fluxVal, maxRegP, FaceRegulatorMode[startIndex + j], iA, iB, fracA, fracB, startIndex + j);
          }

          gasFlux[j] = fluxVal * mask;
        }

        if (fusedSum)
        {
          float cp = GasMolarHeatCapacityCp[g];
          int k = 0;
          if (canVectorize)
          {
            var vCp = new Vector<float>(cp);
            for (; k <= count - w; k += w)
            {
              Vector<float> vf = Vector.LoadUnsafe(ref *(gasFlux + k));
              (Vector.LoadUnsafe(ref *(pTotalGas + k)) + vf).StoreUnsafe(ref *(pTotalGas + k));
              (Vector.LoadUnsafe(ref *(pTotalHeat + k)) + vf * vCp).StoreUnsafe(ref *(pTotalHeat + k));
            }
          }
          for (; k < count; k++)
          {
            float f = gasFlux[k];
            pTotalGas[k] += f;
            pTotalHeat[k] += f * cp;
          }
        }
      }
    }

    private float ApplyRegulator(float fluxVal, float maxRegP, byte mode, int iA, int iB, float fracA, float fracB, int fIdx)
    {
      if (mode == SolarWeb.Pneuma.Data.RegulatorModes.HoldSource)
      {
        // Relief / back-pressure: the sending side only gives up what it holds above the setpoint.
        int iSrc = (fluxVal > 0f) ? iA : iB;
        float pSrc = PressureKpa[iSrc];
        if (pSrc <= maxRegP)
          return 0f;

        float denomSrc = RegionInvVolConst[iSrc] * TemperatureK[iSrc];
        if (denomSrc > 1e-6f)
        {
          float uMolesAbove = (pSrc - maxRegP) * 1000f / denomSrc * 1_000_000f;
          float srcFracH = (fluxVal > 0f) ? fracA : fracB;
          float limitH = (uMolesAbove * 0.25f * srcFracH) / (float)GetFaceCount(iSrc);
          fluxVal = (fluxVal > 0f)
              ? math.min(fluxVal, math.max(0f, limitH))
              : math.max(fluxVal, math.min(0f, -limitH));
        }
        return fluxVal;
      }

      int iDest = (fluxVal > 0f) ? iB : iA;
      float pDest = PressureKpa[iDest];

      if (pDest >= maxRegP)
        return 0f;

      float denomDest = RegionInvVolConst[iDest] * TemperatureK[iDest];
      if (denomDest > 1e-6f)
      {
        float molesToLimit = (maxRegP - pDest) * 1000f / denomDest;
        float uMolesToLimit = molesToLimit * 1_000_000f;
        float srcFrac = (fluxVal > 0f) ? fracA : fracB;

        float faceLimit = (uMolesToLimit * 0.25f * srcFrac) / (float)GetFaceCount(iDest);
        // A destination that passes gas on as fast as it receives it (a pipe feeding a radiator) is
        // nowhere near its setpoint for that through-flow: let it through on top of the quarter-gap
        // approach, or a 0.15 m³ pipe far below a 101 kPa setpoint held its vent to ~7 mol/s.
        if (iDest == iB ? FaceRegulatorOutflowCreditB.IsCreated : FaceRegulatorOutflowCreditA.IsCreated)
          faceLimit += (iDest == iB ? FaceRegulatorOutflowCreditB[fIdx] : FaceRegulatorOutflowCreditA[fIdx]) * srcFrac;
        fluxVal = (fluxVal > 0f)
            ? math.min(fluxVal, math.max(0f, faceLimit))
            : math.max(fluxVal, math.min(0f, -faceLimit));
      }
      return fluxVal;
    }

    /// <summary>
    /// How far under liquid this face's port is on one side: 1 for a submerged sentinel, the level
    /// against the port's depth for a pooled vessel or floodable room, 0 for anything else.
    /// </summary>
    private float PortSubmergence(int region, int fIdx, bool sideA)
    {
      if (region == SentinelRegionIndex) return SentinelSubmerged ? 1f : 0f;
      if (!FacePortDepthA.IsCreated || !RetainsLiquidPool.IsCreated || !LiquidVolumeM3.IsCreated) return 0f;
      bool pooled = RetainsLiquidPool[region] != 0 || (Floodable.IsCreated && Floodable[region] != 0);
      if (!pooled) return 0f;
      float depth = sideA ? FacePortDepthA[fIdx] : FacePortDepthB[fIdx];
      float solid = SolidVolumeM3.IsCreated && region < SolidVolumeM3.Length ? math.max(0f, SolidVolumeM3[region]) : 0f;
      return SolarWeb.Pneuma.MathA.LiquidMath.Submergence(LiquidVolumeM3[region] + solid, RegionVolumes[region], depth);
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
