using SolarWeb.Pneuma.Data;
using System;
using Unity.Collections;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Grid
{
  public class RegionFaceBuffer : IDisposable
  {
    public int TotalFaceCount;
    public int FaceStride;

    public NativeArray<int> FaceRegionA;
    public NativeArray<int> FaceRegionB;
    public NativeArray<byte> FaceType;

    public NativeArray<int> RegionFaceOffsets;
    public NativeArray<int> RegionFaceCounts;
    public NativeArray<int> RegionFaceIndices;

    /// <summary>
    /// Per static region, how many of its faces pass gas this tick (see CountOpenRegionFaces). The
    /// flow limiters share a region's equilibration budget among these, not among every face it
    /// has: walls, roof and floor carry nothing and must not throttle the openings that do.
    /// </summary>
    public NativeArray<int> RegionOpenFaceCounts;

    /// <summary>
    /// Per static region, active pumped inflow (µmol/s) per passive outflow face (see
    /// CountOpenRegionFaces). Used by PrecomputeFacePhysics so small intermediate plenums
    /// (such as short pipe runs feeding a radiator) can pass steady pumped through-flow
    /// without building up artificial explicit-Euler back-pressure.
    /// </summary>
    public NativeArray<float> RegionPumpedInflowPerOutflowFace;

    /// <summary>
    /// Per static region, active gas-phase pumped outflow (µmol/s) per passive inflow face (see
    /// CountOpenRegionFaces). Symmetric counterpart to RegionPumpedInflowPerOutflowFace so return
    /// pipes being actively evacuated by a downstream vent do not develop an artificial vacuum drop.
    /// </summary>
    public NativeArray<float> RegionPumpedOutflowPerInflowFace;

    /// <summary>
    /// Per static region, total back-pressure-scaled active gas pump flow (µmol/s) touching the
    /// region (inflow + outflow). Used by ComputeFaceThermalFlux to model HVAC jet entrainment
    /// stirring across wide-open interior faces of a ventilated room.
    /// </summary>
    public NativeArray<float> RegionJetStirringUMolPerS;

    public NativeArray<float> FaceGasPermeability;
    public NativeArray<float> FaceThermalConductivity;
    public NativeArray<float> FaceRadiativeConductivity;
    public NativeArray<float> FaceSurfaceArea;
    public NativeArray<float> FaceLimitedVel;
    public NativeArray<float> FaceMaxSafeAdvection;
    public NativeArray<float> FacePressureOffsetKpa;
    public NativeArray<float> FaceTFactor;

    public NativeArray<float> MinCollisionDiameter;
    public NativeArray<float> MaxCollisionDiameter;

    public NativeArray<sbyte> FaceFlowDirection;
    public NativeArray<float> FaceActivePumpRate;
    public NativeArray<float> FaceMaxPumpPressureKpa;
    public NativeArray<float> FaceMaxPumpPowerW;
    /// <summary>Each pump's flow this step after its head curve and motor power, resolved implicitly (ResolvePumpRates).</summary>
    public NativeArray<float> FaceEffectivePumpRate;
    /// <summary>Extra µmol a pump may draw from its inlet this step: the inlet's inflow last step (PrecomputeFacePhysics).</summary>
    public NativeArray<float> FacePumpSourceCreditUMol;
    /// <summary>For regulated faces: µmol that left side A / B through their other faces last step.</summary>
    public NativeArray<float> FaceRegulatorOutflowCreditA;
    public NativeArray<float> FaceRegulatorOutflowCreditB;
    public NativeArray<float> FaceRegulatorKpa;
    public NativeArray<byte> FaceRegulatorMode;
    /// <summary>Port depth on each side, 0 at the top of a vessel to 1 at the bottom. See RegionFaceLink.PortDepthA.</summary>
    public NativeArray<float> FacePortDepthA;
    public NativeArray<float> FacePortDepthB;
    public NativeArray<float> FaceWindExposureX;
    public NativeArray<float> FaceWindExposureZ;
    /// <summary>Fan-jet air velocity normal to the face (m/s, signed along FaceDirection).</summary>
    public NativeArray<float> FaceFanVelocityNormal;
    /// <summary>Fan-jet air speed magnitude across the face (m/s), drives turbulent entrainment.</summary>
    public NativeArray<float> FaceFanSpeed;
    public NativeArray<int3> FaceDirection;
    public NativeArray<float> FaceMaxPressureDeltaKpa;

    public NativeArray<float> FaceGasFlux;
    public NativeArray<float> FaceTotalGasFlux;
    public NativeArray<float> FaceTotalHeatCapFlux;
    public NativeArray<float> FaceThermalFlux;
    public NativeArray<float> FaceRadiativeFlux;
    public NativeArray<float> EnclosingFaceThermalFlux; // J per tick, struct-to-struct across face

    /// <summary>
    /// Per-region-face offset into RegionFaceToCellSimA/B flat arrays.
    /// Size: FaceStride.
    /// </summary>
    public NativeArray<int> RegionFaceToCellOffsets;

    /// <summary>Number of constituent sim-cell pairs for each region face. Size: FaceStride.</summary>
    public NativeArray<int> RegionFaceToCellCounts;

    /// <summary>
    /// Flat list of sim-cell A indices for each region-face constituent pair.
    /// Total size is sum of all RegionFaceToCellCounts.
    /// </summary>
    public NativeArray<int> RegionFaceToCellSimA;

    /// <summary>Flat list of sim-cell B indices (parallel to RegionFaceToCellSimA).</summary>
    public NativeArray<int> RegionFaceToCellSimB;

    public void Initialize(int faceCount, int faceStride, int gasCount, int regionStride, int totalCellPairCount)
    {
      TotalFaceCount = faceCount;
      FaceStride = faceStride;

      FaceRegionA.Resize(faceStride);
      FaceRegionB.Resize(faceStride);
      FaceType.Resize(faceStride);
      FaceGasPermeability.Resize(faceStride);
      FaceThermalConductivity.Resize(faceStride);
      FaceRadiativeConductivity.Resize(faceStride);
      FaceSurfaceArea.Resize(faceStride);

      MinCollisionDiameter.Resize(faceStride);
      MaxCollisionDiameter.Resize(faceStride);
      FaceLimitedVel.Resize(faceStride);
      FaceMaxSafeAdvection.Resize(faceStride);
      FaceFlowDirection.Resize(faceStride);
      FaceActivePumpRate.Resize(faceStride);
      FaceMaxPumpPressureKpa.Resize(faceStride);
      FaceMaxPumpPowerW.Resize(faceStride);
      FaceEffectivePumpRate.Resize(faceStride);
      FacePumpSourceCreditUMol.Resize(faceStride);
      FaceRegulatorOutflowCreditA.Resize(faceStride);
      FaceRegulatorOutflowCreditB.Resize(faceStride);
      FaceRegulatorKpa.Resize(faceStride);
      FaceRegulatorMode.Resize(faceStride);
      FacePortDepthA.Resize(faceStride);
      FacePortDepthB.Resize(faceStride);
      FaceMaxPressureDeltaKpa.Resize(faceStride);
      FaceWindExposureX.Resize(faceStride);
      FaceWindExposureZ.Resize(faceStride);
      FaceFanVelocityNormal.Resize(faceStride);
      FaceFanSpeed.Resize(faceStride);
      FaceDirection.Resize(faceStride);
      FacePressureOffsetKpa.Resize(faceStride);
      FaceTFactor.Resize(faceStride);
      FaceGasFlux.Resize(faceStride * gasCount);
      FaceTotalGasFlux.Resize(faceStride);
      FaceTotalHeatCapFlux.Resize(faceStride);
      FaceThermalFlux.Resize(faceStride);
      FaceRadiativeFlux.Resize(faceStride);
      EnclosingFaceThermalFlux.Resize(faceStride);

      RegionFaceOffsets.Resize(regionStride);
      RegionFaceCounts.Resize(regionStride);
      RegionOpenFaceCounts.Resize(regionStride);
      RegionPumpedInflowPerOutflowFace.Resize(regionStride);
      RegionPumpedOutflowPerInflowFace.Resize(regionStride);
      RegionJetStirringUMolPerS.Resize(regionStride);
      RegionFaceIndices.Resize(faceCount * 2);

      RegionFaceToCellOffsets.Resize(faceStride);
      RegionFaceToCellCounts.Resize(faceStride);
      int pairSlots = System.Math.Max(1, totalCellPairCount);
      RegionFaceToCellSimA.Resize(pairSlots);
      RegionFaceToCellSimB.Resize(pairSlots);
    }

    public void Dispose()
    {
      FaceRegionA.SafeDispose();
      FaceRegionB.SafeDispose();
      FaceType.SafeDispose();
      FaceGasPermeability.SafeDispose();
      FaceThermalConductivity.SafeDispose();
      FaceRadiativeConductivity.SafeDispose();
      FaceSurfaceArea.SafeDispose();
      MinCollisionDiameter.SafeDispose();
      MaxCollisionDiameter.SafeDispose();
      FaceLimitedVel.SafeDispose();
      FaceMaxSafeAdvection.SafeDispose();
      FaceFlowDirection.SafeDispose();
      FaceActivePumpRate.SafeDispose();
      FaceMaxPumpPressureKpa.SafeDispose();
      FaceMaxPumpPowerW.SafeDispose();
      FaceEffectivePumpRate.SafeDispose();
      FacePumpSourceCreditUMol.SafeDispose();
      FaceRegulatorOutflowCreditA.SafeDispose();
      FaceRegulatorOutflowCreditB.SafeDispose();
      FaceRegulatorKpa.SafeDispose();
      FaceRegulatorMode.SafeDispose();
      FacePortDepthA.SafeDispose();
      FacePortDepthB.SafeDispose();
      FaceMaxPressureDeltaKpa.SafeDispose();
      FaceWindExposureX.SafeDispose();
      FaceWindExposureZ.SafeDispose();
      FaceFanVelocityNormal.SafeDispose();
      FaceFanSpeed.SafeDispose();
      FaceDirection.SafeDispose();
      FacePressureOffsetKpa.SafeDispose();
      FaceTFactor.SafeDispose();
      FaceGasFlux.SafeDispose();
      FaceTotalGasFlux.SafeDispose();
      FaceTotalHeatCapFlux.SafeDispose();
      FaceThermalFlux.SafeDispose();
      FaceRadiativeFlux.SafeDispose();
      EnclosingFaceThermalFlux.SafeDispose();
      RegionFaceOffsets.SafeDispose();
      RegionFaceCounts.SafeDispose();
      RegionOpenFaceCounts.SafeDispose();
      RegionPumpedInflowPerOutflowFace.SafeDispose();
      RegionPumpedOutflowPerInflowFace.SafeDispose();
      RegionJetStirringUMolPerS.SafeDispose();
      RegionFaceIndices.SafeDispose();
      RegionFaceToCellOffsets.SafeDispose();
      RegionFaceToCellCounts.SafeDispose();
      RegionFaceToCellSimA.SafeDispose();
      RegionFaceToCellSimB.SafeDispose();
    }
  }
}