using SolarWeb.Pneuma.Logging;
using Unity.Burst;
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
  /// runs gases × faces over just the per-gas maths. The per-face work used to be repeated once per
  /// gas; it is by far the larger share of the cost.
  /// </summary>
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public unsafe struct ComputeRegionGasDiffusion : IJobParallelForBatch
  {
    public const int MaxBatch = 64;

    [ReadOnly, NoAlias] public NativeArray<float> MolarFractions;
    [NativeDisableParallelForRestriction, NoAlias] public NativeArray<float> FaceGasFlux;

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
    [ReadOnly] public NativeArray<float> FaceRegulatorKpa;

    [ReadOnly] public NativeArray<float> FaceWindExposureX;
    [ReadOnly] public NativeArray<float> FaceWindExposureZ;
    public float2 WindVelocity;

    [ReadOnly] public NativeArray<long> TotalUMoles;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;
    [ReadOnly] public NativeArray<int> DynRegionFaceCount;
    public int DynamicRegionPoolStart;
    public int SentinelRegionIndex;

    public int RegionStride;
    public int FaceStride;
    public int GasCount;
    public float TimeStep;

    /// <summary>
    /// Volume (m^3) to credit the sentinel with when computing its molar density for convective
    /// mixing. Passed in rather than read from AtmosphereGrid.DefaultCellVolume because this
    /// assembly only references SolarWeb.Pneuma.Shared, not Simulation.
    /// </summary>
    public float SentinelCellVolume;

    public void Execute(int startIndex, int count)
    {
      // ── Phase A: per-face scalars (gas-independent) ────────────────────────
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
      float* advLimits = stackalloc float[MaxBatch];
      float* safetyFactors = stackalloc float[MaxBatch];
      float* headroomQuarter = stackalloc float[MaxBatch];
      float* headroomFaceCount = stackalloc float[MaxBatch];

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

        if (aSent && bSent)
        {
          skip[j] = 1;
          continue;
        }
        skip[j] = 0;

        float perm = FaceGasPermeability[fIdx];
        perms[j] = perm;
        tFactors[j] = FaceTFactor[fIdx];

        sbyte flowDir = FaceFlowDirection[fIdx];
        flowDirs[j] = flowDir;

        // Wind must pass the same permeability gate as pressure-driven flow. FaceLimitedVel is
        // already scaled by permeability in PrecomputeFacePhysics, so a sealed face contributes no
        // bulk flow — but FaceAggregator accumulates WindExposure for every contributing cell
        // regardless of how sealed it is, so an ungated wind term advected gas straight through an
        // intact wall. Per-face, so it scales every gas equally and the cancellation below holds.
        float vel = FaceLimitedVel[fIdx];
        float windVel = (WindVelocity.x * FaceWindExposureX[fIdx] + WindVelocity.y * FaceWindExposureZ[fIdx])
            * perm;
        float combinedVel = vel + windVel;
        if (flowDir != 0)
        {
          combinedVel = math.select(math.min(0f, combinedVel), math.max(0f, combinedVel), flowDir > 0);
        }
        combinedVels[j] = combinedVel;

        // One-way (check-valve) faces only pass anything while the pressure/wind gradient drives
        // bulk flow in the allowed direction (combinedVel is already direction-masked above, so
        // nonzero means the valve is open).
        valveOpen[j] = (byte)((flowDir > 0 ? combinedVel > 0f : combinedVel < 0f) ? 1 : 0);

        // Convective mixing exchange rate — see the per-gas loop for why it rides the gradient.
        float exchange = 0f;
        if (perm > 0f)
        {
          int hot = (TemperatureK[iA] > TemperatureK[iB]) ? iA : iB;
          float hotVolume = (hot == SentinelRegionIndex) ? SentinelCellVolume : RegionVolumes[hot];
          float forced = (flowDir == 0) ? FaceActivePumpRate[fIdx] : 0f;

          // Circulation scales with how open the face is, not just its area. A door at 0.002-0.01
          // permeability would otherwise stir exactly like an open doorway.
          float openness = SolarWeb.Pneuma.MathA.ThermalMath.CalculateFaceOpenness(
              perm, FaceSurfaceArea[fIdx]);

          exchange = SolarWeb.Pneuma.MathA.ThermalMath.CalculateConvectiveExchangeUMoles(
              TemperatureK[iA], TemperatureK[iB], FaceSurfaceArea[fIdx],
              (float)TotalUMoles[hot], hotVolume, forced, openness);
        }
        exchanges[j] = exchange;

        float nA = (float)TotalUMoles[iA];
        float nB = (float)TotalUMoles[iB];
        nAs[j] = nA;
        nBs[j] = nB;

        // The finite side sets the scale. min() would hand the limit to the sentinel, whose
        // one-cell inventory is a density figure rather than a capacity — see LimitingMoles.
        limitingMolesArr[j] = SolarWeb.Pneuma.MathA.ThermalMath.LimitingMoles(nA, nB, aSent, bSent);

        // Face count must be PER-FACE, never the source side's. Picking it by the sign of a gas's
        // own flux is exactly the per-gas condition the header of the gas loop forbids: gases
        // moving A->B would be divided by faceCount(A) and gases moving B->A by faceCount(B), so
        // the clamped rates stop being a common multiple of (fracA - fracB) and sum_g stops
        // cancelling. The larger count is the tighter limit, so max() is the safe direction.
        faceScales[j] = (float)math.max(GetFaceCount(iA), GetFaceCount(iB));

        // Back-pressure: reduce pump rate as destination pressure rises above source.
        float pumpRate = FaceActivePumpRate[fIdx];
        float maxPumpPressure = FaceMaxPumpPressureKpa[fIdx];
        if (pumpRate != 0f && maxPumpPressure > 0f)
        {
          float pA = PressureKpa[iA];
          float pB = PressureKpa[iB];
          float backPressure = math.select(
            math.max(0f, pA - pB),
            math.max(0f, pB - pA),
            flowDir > 0);
          float pumpScale = math.max(0f, 1f - backPressure / maxPumpPressure);
          pumpRate *= pumpScale;
        }
        dirPumpRates[j] = (float)flowDir * pumpRate;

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

      // ── Phase B: per-gas maths ─────────────────────────────────────────────
      float* fractions = (float*)MolarFractions.GetUnsafeReadOnlyPtr();
      float* fluxOut = (float*)FaceGasFlux.GetUnsafePtr();

      for (int g = 0; g < GasCount; g++)
      {
        float sConstant = S_Constants[g];
        float gasDiameter = GasCollisionDiameters[g];

        float* gasFractions = fractions + g * RegionStride;
        float* gasFlux = fluxOut + g * FaceStride;

        float scaledS = sConstant * combinedScale;

        for (int j = 0; j < count; j++)
        {
          int fIdx = startIndex + j;

          if (skip[j] != 0)
          {
            gasFlux[fIdx] = 0f;
            continue;
          }

          int iA = faceA[j];
          int iB = faceB[j];

          bool canPass = (gasDiameter >= MinCollisionDiameter[fIdx]) & (gasDiameter <= MaxCollisionDiameter[fIdx]);
          float mask = math.select(0f, 1f, canPass);

          float fracA = gasFractions[iA];
          float fracB = gasFractions[iB];

          sbyte flowDir = flowDirs[j];
          float combinedVel = combinedVels[j];

          float advectedFrac = math.select(fracB, fracA, combinedVel > 0);
          float advectionRate = combinedVel * advectedFrac * combinedScale;

          // Molecular diffusion plus the convective counterflow below. Both ride the fraction
          // gradient, and both are mass-neutral only as a SUM over gases: at any face,
          // sum_g(fracA_g - fracB_g) = 1 - 1 = 0. Nothing here may drop or rescale an individual
          // gas on a per-gas condition, or that cancellation breaks and the face acquires a net
          // mass flux. At a sentinel face that flux is booked on the room side only
          // (AccumulateRegionDiffusionFlux treats the outdoors as an open boundary), so it is
          // destroyed outright and the room silently loses gas.
          //
          // Everything in this loop sees exactly one gas and cannot know whether the others cancel
          // it. Per-face scalars (openness, the eddy velocity, TimeStep) are safe because they
          // multiply every gas equally — which is why they are resolved in phase A.
          float diffusionRate = perms[j] * (fracA - fracB) * tFactors[j] * scaledS;

          // Convective mixing. The same counterflow that carries heat in ComputeFaceThermalFlux also
          // swaps composition: circulation moves far more gas between cells than molecular diffusion
          // does, which is why smoke and CO2 spread through a room rather than creeping. Net mass is
          // zero, so this rides on the fraction gradient like diffusion and is bounded by the same
          // gradient-equilibration clamp below.
          if (perms[j] > 0f)
          {
            diffusionRate += exchanges[j] * (fracA - fracB) * TimeStep;
          }

          if (flowDir != 0)
          {
            // Diffusion is fraction-driven and ignores absolute pressure, so without this gate it
            // ratchets gas through a closed valve into a pressurized region forever.
            diffusionRate = valveOpen[j] != 0
                ? math.select(math.min(0f, diffusionRate), math.max(0f, diffusionRate), flowDir > 0)
                : 0f;
          }

          // Gradient-proportional equilibration limit: prevents per-tick gradient reversal (explicit stability).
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

          // Inventory bound: a face cannot drain more of gas g than the source actually holds. Both
          // terms are source-side — the source's own total, not limitingMoles — so an empty
          // destination cannot veto the transfer (that deadlocked tank -> pipe runs at 0 kPa).
          // The face count stays per-face; see phase A.
          float netSrcMoles = forward ? nAs[j] : nBs[j];
          float combinedLimit = (netSrcMoles * netSrcFrac * safetyFactors[j]) / faceScales[j];

          bool netSrcIsSentinel = forward ? aIsSentinel[j] != 0 : bIsSentinel[j] != 0;
          if (netSrcIsSentinel)
          {
            combinedLimit = (headroomQuarter[j] * netSrcFrac) / headroomFaceCount[j];
          }

          fluxVal = math.clamp(fluxVal, -combinedLimit, combinedLimit);

          if (flowDir != 0)
          {
            fluxVal = math.select(math.min(0f, fluxVal), math.max(0f, fluxVal), flowDir > 0);
          }

          float maxRegP = FaceRegulatorKpa[fIdx];
          if (maxRegP >= 0f && fluxVal != 0f)
          {
            fluxVal = ApplyRegulator(fluxVal, maxRegP, iA, iB, fracA, fracB);
          }

          gasFlux[fIdx] = fluxVal * mask;
        }
      }
    }

    private float ApplyRegulator(float fluxVal, float maxRegP, int iA, int iB, float fracA, float fracB)
    {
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
        fluxVal = (fluxVal > 0f)
            ? math.min(fluxVal, math.max(0f, faceLimit))
            : math.max(fluxVal, math.min(0f, -faceLimit));
      }
      return fluxVal;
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
