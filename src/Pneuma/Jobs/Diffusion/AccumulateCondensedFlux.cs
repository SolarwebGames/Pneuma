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

    /// <summary>Per region, 1 where the region floods. See RegionPhysicsBuffer.Floodable. Optional.</summary>
    [ReadOnly] public NativeArray<byte> Floodable;
    /// <summary>Per gas, molar mass (g/mol): the density of a flooding liquid follows from it. Required with Floodable.</summary>
    [ReadOnly] public NativeArray<float> MolarMass;

    /// <summary>True when the outdoors is a liquid body (ExternalEnvironment.IsSubmerged).</summary>
    public bool SentinelSubmerged;
    /// <summary>Per gas, µmol of the covering liquid in one full sentinel cell (ExternalEnvironment.LiquidUMolesInOneCell).</summary>
    [ReadOnly] public NativeArray<long> SentinelLiquidUMoles;
    /// <summary>Density (kg/m^3) of the covering liquid.</summary>
    public float SentinelLiquidDensityKgM3;

    /// <summary>
    /// Optional diagnostic, per face: liquid volume (m^3) the flood path moved this tick, positive A to
    /// B. Read by the host to draw flow and splashes. Overwritten for every face each tick.
    /// </summary>
    [NativeDisableParallelForRestriction] public NativeArray<float> FaceLiquidFlowM3;

    private bool FloodsAt(int region) => region == SentinelIndex
      ? SentinelSubmerged
      : Floodable.IsCreated && MolarMass.IsCreated && Floodable[region] != 0;

    [ReadOnly] public NativeArray<float> PressureKpa;
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> RegionVolumes;
    [ReadOnly] public NativeArray<float> LiquidVolumeM3;
    /// <summary>Optional: ice volume per region. It takes room and raises the level, but never flows.</summary>
    [ReadOnly] public NativeArray<float> SolidVolumeM3;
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
    /// <summary>Motor rating (W) of each face's pump; caps the liquid it can lift. Optional.</summary>
    [ReadOnly] public NativeArray<float> FaceMaxPumpPowerW;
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
      bool sentinelWet = SentinelSubmerged;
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

        if (FaceLiquidFlowM3.IsCreated && fIdx < FaceLiquidFlowM3.Length) FaceLiquidFlowM3[fIdx] = 0f;

        bool aIsSentinel = iA == SentinelIndex;
        bool bIsSentinel = iB == SentinelIndex;
        if (aIsSentinel && bIsSentinel) continue;

        if (wet != null)
        {
          bool aWet = aIsSentinel ? sentinelWet : wet[iA] != 0;
          bool bWet = bIsSentinel ? sentinelWet : wet[iB] != 0;
          if (!aWet && !bWet) continue;
        }

        // Between two flooding regions (or one and a submerged outdoors) liquid moves as a body of
        // water, by the pressure at the floor. Nothing rides the air across such a face: rooms are
        // settled, and a submerged sentinel has no air to carry anything in.
        if (FloodsAt(iA) && FloodsAt(iB))
        {
          FloodFlow(fIdx, iA, iB);
          continue;
        }

        EntrainCondensed(fIdx, iA, iB);
        // Pumps and valves move liquid too; a submerged outdoors is a liquid reservoir for them
        // (a sea intake or outfall), an open-air one is not.
        if (FacePortDepthA.IsCreated && ((!aIsSentinel && !bIsSentinel) || SentinelSubmerged))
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
      // Dynamic faces leave the port depths unassigned; the depth is only read when they exist.
      float dstPortDepth = !FacePortDepthA.IsCreated ? 0f
          : (totalFlux > 0f) ? FacePortDepthB[fIdx] : FacePortDepthA[fIdx];
      bool dstIsHeadspaceVent = FacePortDepthA.IsCreated
          && FaceFlowDirection[fIdx] == 0
          && FaceActivePumpRate[fIdx] <= 0f
          && dstIdx != SentinelIndex && RetainsLiquidPool.IsCreated && RetainsLiquidPool[dstIdx] != 0
          && dstPortDepth <= 0.05f;
      double liquidFrac = dstIsHeadspaceVent ? 0.0 : fracMoved;
      if (!dstIsHeadspaceVent && srcIsPool)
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
        if (srcLiquid > 0 && liquidFrac > 0.0)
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

      float pA = LiquidSidePressure(iA);
      float pB = LiquidSidePressure(iB);
      float dP = pA - pB;

      float pressureVol = 0f;
      if (perm > 0f && dP != 0f)
      {
        bool forward = dP > 0f;
        if (dir == 0 || (dir > 0) == forward)
        {
          // Do not let passive pressure flow turn a pooled vessel's top headspace gas vent
          // (flowDir == 0, pumpRate == 0, portDepth == 0) into a one-way liquid diode that
          // drains liquid out of the pipe manifold back into the tank.
          int dstReg = forward ? iB : iA;
          float dstPortDepth = forward ? FacePortDepthB[fIdx] : FacePortDepthA[fIdx];
          bool dstIsHeadspaceVent = dir == 0 && pumpRate <= 0f
              && RetainsLiquidPool.IsCreated && dstReg != SentinelIndex && RetainsLiquidPool[dstReg] != 0
              && dstPortDepth <= 0.05f;
          if (!dstIsHeadspaceVent)
          {
            float share = forward ? shareA : shareB;
            float vol = LiquidMath.LiquidConductanceM3PerSecPerKpa * perm * math.abs(dP) * share * TimeStep;

            float stiffness = (iA == SentinelIndex ? 0f : pA / GasVolume(iA))
                            + (iB == SentinelIndex ? 0f : pB / GasVolume(iB));
            if (stiffness > 1e-6f) vol = math.min(vol, 0.5f * math.abs(dP) / stiffness);
            pressureVol = forward ? vol : -vol;
          }
        }
      }

      float pumpVol = 0f;
      if (pumpRate > 0f && dir != 0)
      {
        int pSrc = dir > 0 ? iA : iB;
        bool pSrcPooled = (RetainsLiquidPool.IsCreated && pSrc != SentinelIndex && RetainsLiquidPool[pSrc] != 0) || FloodsAt(pSrc);
        float share = pSrcPooled ? (dir > 0 ? shareA : shareB) : (LiquidVolumeM3[pSrc] > 0f ? 1f : 0f);
        float back = math.max(0f, LiquidSidePressure(dir > 0 ? iB : iA) - LiquidSidePressure(pSrc));
        float vm = MeanLiquidMolarVolume(pSrc);
        float maxPowerW = FaceMaxPumpPowerW.IsCreated ? FaceMaxPumpPowerW[fIdx] : 0f;
        float limitedRate = SolarWeb.Pneuma.MathA.ThermalMath.LimitLiquidPumpRate(
            pumpRate, back, vm, FaceMaxPumpPressureKpa[fIdx], maxPowerW);

        float uMol = limitedRate * share * TimeStep;
        float vol = uMol * 1e-6f * vm;
        pumpVol = dir > 0 ? vol : -vol;
      }

      float totalVol = pressureVol + pumpVol;
      if (math.abs(totalVol) <= 1e-12f) return;

      int src = totalVol > 0f ? iA : iB;
      int dst = totalVol > 0f ? iB : iA;

      // Settled rooms keep their puddles, but a floodable room holding more than a puddle can be
      // pumped or drained like any other body of liquid.
      if (IsSettled(src) && !(FloodsAt(src) && src != SentinelIndex
            && LiquidMath.LiquidHeight(LiquidVolumeM3[src], RegionVolumes[src]) >= LiquidMath.MinFloodFlowDepthM))
        return;

      float reg = FaceRegulatorKpa[fIdx];
      if (reg >= 0f && (FaceRegulatorMode[fIdx] == SolarWeb.Pneuma.Data.RegulatorModes.HoldSource
          ? PressureKpa[src] <= reg
          : PressureKpa[dst] >= reg)) return;

      bool srcSea = src == SentinelIndex;
      bool dstSea = dst == SentinelIndex;
      float srcLiquidVol = srcSea ? float.MaxValue : SourceLiquidVolume(src);
      if (srcLiquidVol <= 0f) return;

      float vMove = math.abs(totalVol);
      if (!srcSea) vMove = math.min(vMove, 0.5f * srcLiquidVol / FaceCountOf(src));
      if (!dstSea)
      {
        float maxFill = FloodsAt(dst) ? LiquidMath.MaxFloodFillFraction : LiquidMath.MaxLiquidFillFraction;
        float free = math.max(0f, maxFill * RegionVolumes[dst] - LiquidVolumeM3[dst] - SolidVolume(dst));
        vMove = math.min(vMove, 0.5f * free / FaceCountOf(dst));
      }
      if (vMove <= 0f) return;

      if (srcSea)
      {
        double perCell = vMove / (double)math.max(1e-6f, RegionVolumes[SentinelIndex]);
        for (int lg = 0; lg < GasCount; lg++)
        {
          long cell = SentinelLiquidUMoles.IsCreated ? SentinelLiquidUMoles[lg] : 0L;
          if (cell <= 0) continue;
          long n = (long)math.round(cell * perCell);
          if (n > 0) BookCondensedMove(lg, src, dst, n, liquid: true);
        }
      }
      else
      {
        double frac = math.min(1.0, (double)vMove / srcLiquidVol);
        for (int lg = 0; lg < GasCount; lg++)
        {
          long srcLiquid = PreviousLiquidUMoles[(lg * RegionStride) + src];
          if (srcLiquid <= 0) continue;
          long n = (long)math.round(srcLiquid * frac);
          if (n > 0) BookCondensedMove(lg, src, dst, n, liquid: true);
        }
      }

      if (FaceLiquidFlowM3.IsCreated && fIdx < FaceLiquidFlowM3.Length)
        FaceLiquidFlowM3[fIdx] = totalVol > 0f ? vMove : -vMove;
    }

    /// <summary>
    /// Pressure a liquid port sees: a region's gas pressure, or for a submerged outdoors the pressure
    /// at the map's floor (the gas, ceiling-height pressure plus a cell's head of the sea).
    /// </summary>
    private float LiquidSidePressure(int region)
    {
      if (region == SentinelIndex && SentinelSubmerged)
        return PressureKpa[region] + LiquidMath.HeadKpa(SentinelLiquidDensityKgM3, LiquidMath.CellHeightM);
      return PressureKpa[region];
    }

    /// <summary>
    /// Liquid flow across an opening between two flooding regions. Map regions are one cell tall and
    /// their openings (doorways, breaches, leaky walls) run floor to ceiling, so the drive is the
    /// difference in pressure at the floor: each side's gas pressure plus the head of the liquid
    /// standing on it. A submerged sentinel stands full height at its gas (ceiling) pressure, which
    /// makes its floor pressure the ambient surface pressure plus the full depth of the liquid.
    ///
    /// The rate is an orifice law through the wetted part of the opening, then capped at half the
    /// volume that would equalise the two floor pressures (head stiffness plus compression of the
    /// trapped gas), so levels converge without overshoot; and, as for every other condensed move,
    /// at half the source's liquid and half the destination's free volume, shared across faces.
    /// </summary>
    private void FloodFlow(int fIdx, int iA, int iB)
    {
      if (!FaceGasPermeability.IsCreated) return;
      float perm = FaceGasPermeability[fIdx];
      if (perm <= 0f) return;

      bool aSent = iA == SentinelIndex;
      bool bSent = iB == SentinelIndex;

      float rhoA = aSent ? SentinelLiquidDensityKgM3 : LiquidDensity(iA);
      float rhoB = bSent ? SentinelLiquidDensityKgM3 : LiquidDensity(iB);
      // The surface each side presents: liquid plus any ice in it. The floor carries the weight of
      // both; ice floats, so it presses down exactly as the water it displaces would.
      float hA = aSent ? LiquidMath.CellHeightM : LiquidMath.CondensedLevel(LiquidVolumeM3[iA], SolidVolume(iA), RegionVolumes[iA]);
      float hB = bSent ? LiquidMath.CellHeightM : LiquidMath.CondensedLevel(LiquidVolumeM3[iB], SolidVolume(iB), RegionVolumes[iB]);

      float floorA = PressureKpa[iA] + (aSent ? LiquidMath.HeadKpa(rhoA, hA) : FloorHead(iA));
      float floorB = PressureKpa[iB] + (bSent ? LiquidMath.HeadKpa(rhoB, hB) : FloorHead(iB));
      float dP = floorA - floorB;
      if (dP == 0f) return;

      bool forward = dP > 0f;
      int src = forward ? iA : iB;
      int dst = forward ? iB : iA;
      bool srcSent = forward ? aSent : bSent;
      bool dstSent = forward ? bSent : aSent;
      float hSrc = forward ? hA : hB;
      float hDst = forward ? hB : hA;
      float rho = forward ? rhoA : rhoB;

      // A puddle does not flow: below this depth the source's liquid stays where it lies. Only liquid
      // counts; ice under or in it is not something that can pour.
      if (!srcSent && LiquidMath.LiquidHeight(LiquidVolumeM3[src], RegionVolumes[src]) < LiquidMath.MinFloodFlowDepthM) return;

      // Only the part of the opening below the higher of the two levels passes liquid.
      float wetted = math.saturate(math.max(hSrc, hDst) / LiquidMath.CellHeightM);
      float absDP = math.abs(dP);
      float vol = LiquidMath.OrificeVolume(perm * wetted, absDP, rho, TimeStep);

      float faces = math.max(srcSent ? 1f : FaceCountOf(src), dstSent ? 1f : FaceCountOf(dst));
      float stiffness = (srcSent ? 0f : FloorStiffness(src, rho)) + (dstSent ? 0f : FloorStiffness(dst, rho));
      if (stiffness > 1e-12f) vol = math.min(vol, 0.5f * absDP / stiffness / faces);

      float srcLiquidVol = srcSent ? 0f : SourceLiquidVolume(src);
      if (!srcSent)
      {
        if (srcLiquidVol <= 0f) return;
        vol = math.min(vol, 0.5f * srcLiquidVol / FaceCountOf(src));
      }
      if (!dstSent)
      {
        float free = math.max(0f, LiquidMath.MaxFloodFillFraction * RegionVolumes[dst] - LiquidVolumeM3[dst] - SolidVolume(dst));
        vol = math.min(vol, 0.5f * free / FaceCountOf(dst));
      }
      if (vol <= 1e-9f) return;

      if (srcSent)
      {
        // The outdoors is unbounded: draw the covering liquid's composition, per cell volume.
        float cellVolume = math.max(1e-6f, RegionVolumes[SentinelIndex]);
        double perCell = vol / (double)cellVolume;
        for (int lg = 0; lg < GasCount; lg++)
        {
          long cell = SentinelLiquidUMoles.IsCreated ? SentinelLiquidUMoles[lg] : 0L;
          if (cell <= 0) continue;
          long n = (long)math.round(cell * perCell);
          if (n > 0) BookCondensedMove(lg, src, dst, n, liquid: true);
        }
      }
      else
      {
        double frac = math.min(1.0, (double)vol / srcLiquidVol);
        for (int lg = 0; lg < GasCount; lg++)
        {
          long srcLiquid = PreviousLiquidUMoles[(lg * RegionStride) + src];
          if (srcLiquid <= 0) continue;
          long n = (long)math.round(srcLiquid * frac);
          if (n > 0) BookCondensedMove(lg, src, dst, n, liquid: true);
        }
      }

      if (FaceLiquidFlowM3.IsCreated && fIdx < FaceLiquidFlowM3.Length)
        FaceLiquidFlowM3[fIdx] = forward ? vol : -vol;
    }

    /// <summary>
    /// kPa of floor-pressure rise per m^3 of liquid added to a region: the head of the deeper column
    /// plus the compression of the gas the liquid displaces.
    /// </summary>
    private float FloorStiffness(int region, float rho)
    {
      float volume = math.max(1e-6f, RegionVolumes[region]);
      float head = rho * LiquidMath.GravityMS2 * (LiquidMath.CellHeightM / volume) * 1e-3f;
      float gas = PressureKpa[region] / math.max(1e-6f, GasVolume(region));
      return head + gas;
    }

    /// <summary>Density (kg/m^3) of a region's liquid, from its composition; water when it holds none.</summary>
    private float LiquidDensity(int region)
    {
      double massKg = 0, volume = 0;
      for (int lg = 0; lg < GasCount; lg++)
      {
        long l = PreviousLiquidUMoles[(lg * RegionStride) + region];
        if (l <= 0) continue;
        double moles = l * 1e-6;
        massKg += moles * MolarMass[lg] * 1e-3;
        volume += moles * LiquidMolarVolume[lg];
      }
      return volume > 0 ? (float)(massKg / volume) : LiquidMath.DefaultLiquidDensityKgM3;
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
      if (region == SentinelIndex) return SentinelSubmerged ? 1f : 0f;
      float volume = RegionVolumes[region];
      float liquidVolume = LiquidVolumeM3[region];
      if (liquidVolume <= 0f || volume <= 1e-6f) return 0f;

      // Vessels and flooding rooms hold their liquid as a pool: a port draws it only when under it.
      // Ice in the pool lifts the surface, so it counts toward covering the port.
      bool pooled = (RetainsLiquidPool.IsCreated && RetainsLiquidPool[region] != 0) || FloodsAt(region);
      return pooled
        ? LiquidMath.Submergence(liquidVolume + SolidVolume(region), volume, portDepth)
        : math.saturate(liquidVolume / volume);
    }

    private float GasVolume(int region) => LiquidMath.GasVolume(RegionVolumes[region], LiquidVolumeM3[region] + SolidVolume(region));

    private float SolidVolume(int region) =>
        SolidVolumeM3.IsCreated && region < SolidVolumeM3.Length ? math.max(0f, SolidVolumeM3[region]) : 0f;

    /// <summary>
    /// Floor pressure (kPa) of a region's condensed contents: the weight of its liquid and ice over
    /// its floor. With no ice this equals the liquid's density times its height.
    /// </summary>
    private float FloorHead(int region)
    {
      double massKg = 0;
      for (int lg = 0; lg < GasCount; lg++)
      {
        int slot = (lg * RegionStride) + region;
        long n = math.max(0L, PreviousLiquidUMoles[slot]) + math.max(0L, PreviousSolidUMoles[slot]);
        if (n > 0) massKg += n * 1e-9 * MolarMass[lg];
      }
      return LiquidMath.FloorHeadKpa((float)massKg, RegionVolumes[region]);
    }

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
