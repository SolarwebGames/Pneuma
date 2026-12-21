using Unity.Collections;
using System;

namespace SolarWeb.Pneuma.Grid
{
  public class DynamicFaceBuffer : IDisposable
  {
    public NativeList<int> RegionA;
    public NativeList<int> RegionB;
    public NativeList<byte> Type;
    public NativeList<float> GasPermeability;
    public NativeList<float> ThermalConductivity;
    public NativeList<float> RadiativeConductivity;
    public NativeList<float> SurfaceArea;
    public NativeList<float> MinCollisionDiameter;
    public NativeList<float> MaxCollisionDiameter;
    public NativeList<float> MaxPressureDeltaKpa;

    public NativeList<float> LimitedVel;
    public NativeList<float> MaxSafeAdvection;
    public NativeList<float> TFactor;
    public NativeList<sbyte> FlowDirection;
    public NativeList<float> ActivePumpRate;
    public NativeList<float> MaxPumpPressureKpa;
    public NativeList<float> RegulatorKpa;
    public NativeList<byte> RegulatorMode;
    public NativeList<float> WindExposureX;
    public NativeList<float> WindExposureZ;
    public NativeList<float> FanVelocityNormal;
    public NativeList<float> FanSpeed;
    public NativeList<float> FacePressureOffsetKpa;

    public NativeList<float> GasFlux;
    public NativeList<float> TotalGasFlux;
    public NativeList<float> TotalHeatCapFlux;

    /// <summary>Convective counterflow between the gas on each side, J per tick.</summary>
    public NativeList<float> ThermalFlux;
    public NativeList<float> RadiativeFlux;

    /// <summary>Solid conduction between the nodes on each side, J per tick.</summary>
    public NativeList<float> SolidThermalFlux;

    public NativeList<int> SourceEdge;

    public void Initialize(int initialCapacity, int gasCount)
    {
      RegionA = new NativeList<int>(initialCapacity, Allocator.Persistent);
      RegionB = new NativeList<int>(initialCapacity, Allocator.Persistent);
      Type = new NativeList<byte>(initialCapacity, Allocator.Persistent);
      GasPermeability = new NativeList<float>(initialCapacity, Allocator.Persistent);
      ThermalConductivity = new NativeList<float>(initialCapacity, Allocator.Persistent);
      RadiativeConductivity = new NativeList<float>(initialCapacity, Allocator.Persistent);
      SurfaceArea = new NativeList<float>(initialCapacity, Allocator.Persistent);
      MinCollisionDiameter = new NativeList<float>(initialCapacity, Allocator.Persistent);
      MaxCollisionDiameter = new NativeList<float>(initialCapacity, Allocator.Persistent);
      MaxPressureDeltaKpa = new NativeList<float>(initialCapacity, Allocator.Persistent);

      LimitedVel = new NativeList<float>(initialCapacity, Allocator.Persistent);
      MaxSafeAdvection = new NativeList<float>(initialCapacity, Allocator.Persistent);
      TFactor = new NativeList<float>(initialCapacity, Allocator.Persistent);
      FlowDirection = new NativeList<sbyte>(initialCapacity, Allocator.Persistent);
      ActivePumpRate = new NativeList<float>(initialCapacity, Allocator.Persistent);
      MaxPumpPressureKpa = new NativeList<float>(initialCapacity, Allocator.Persistent);
      RegulatorKpa = new NativeList<float>(initialCapacity, Allocator.Persistent);
      RegulatorMode = new NativeList<byte>(initialCapacity, Allocator.Persistent);
      WindExposureX = new NativeList<float>(initialCapacity, Allocator.Persistent);
      WindExposureZ = new NativeList<float>(initialCapacity, Allocator.Persistent);
      FanVelocityNormal = new NativeList<float>(initialCapacity, Allocator.Persistent);
      FanSpeed = new NativeList<float>(initialCapacity, Allocator.Persistent);
      FacePressureOffsetKpa = new NativeList<float>(initialCapacity, Allocator.Persistent);

      GasFlux = new NativeList<float>(initialCapacity * gasCount, Allocator.Persistent);
      TotalGasFlux = new NativeList<float>(initialCapacity, Allocator.Persistent);
      TotalHeatCapFlux = new NativeList<float>(initialCapacity, Allocator.Persistent);
      ThermalFlux = new NativeList<float>(initialCapacity, Allocator.Persistent);
      RadiativeFlux = new NativeList<float>(initialCapacity, Allocator.Persistent);
      SolidThermalFlux = new NativeList<float>(initialCapacity, Allocator.Persistent);

      SourceEdge = new NativeList<int>(initialCapacity, Allocator.Persistent);
    }

    /// <summary>
    /// Every per-face row list above is appended in lockstep by
    /// <c>RegionGraphMutator.BuildFacesForDynamicRegion</c>, so they must always share one
    /// length. If an append batch is ever interrupted partway (e.g. a NativeList safety throw
    /// when a previously scheduled job that reads the list wasn't completed), the later lists
    /// end up shorter than the earlier ones. After that, any dynamic-face job that iterates
    /// <c>RegionA.Length</c> while indexing a shorter list (SourceEdge, etc.) reads out of
    /// bounds and hard-crashes with no managed stack — observed in DetectBloom /
    /// SanitizeBloomFaces at DynamicDiffusion.cs. This truncates every row list to their
    /// common minimum length, dropping the orphaned partial face, and returns how many
    /// entries were trimmed (0 when already consistent) plus the observed min/max so the
    /// caller can log the anomaly. Flux buffers (GasFlux/TotalGasFlux/ThermalFlux/
    /// RadiativeFlux/SolidThermalFlux) are sized separately by ResizeDynFluxLists and are not
    /// touched here.
    /// </summary>
    public int HealRowLengths(out int minLen, out int maxLen)
    {
      minLen = RegionA.Length;
      maxLen = RegionA.Length;
      Accumulate(RegionB.Length, ref minLen, ref maxLen);
      Accumulate(Type.Length, ref minLen, ref maxLen);
      Accumulate(GasPermeability.Length, ref minLen, ref maxLen);
      Accumulate(ThermalConductivity.Length, ref minLen, ref maxLen);
      Accumulate(RadiativeConductivity.Length, ref minLen, ref maxLen);
      Accumulate(MaxPressureDeltaKpa.Length, ref minLen, ref maxLen);
      Accumulate(SurfaceArea.Length, ref minLen, ref maxLen);
      Accumulate(MinCollisionDiameter.Length, ref minLen, ref maxLen);
      Accumulate(MaxCollisionDiameter.Length, ref minLen, ref maxLen);
      Accumulate(SourceEdge.Length, ref minLen, ref maxLen);
      Accumulate(LimitedVel.Length, ref minLen, ref maxLen);
      Accumulate(MaxSafeAdvection.Length, ref minLen, ref maxLen);
      Accumulate(TFactor.Length, ref minLen, ref maxLen);
      Accumulate(FlowDirection.Length, ref minLen, ref maxLen);
      Accumulate(ActivePumpRate.Length, ref minLen, ref maxLen);
      Accumulate(MaxPumpPressureKpa.Length, ref minLen, ref maxLen);
      Accumulate(RegulatorKpa.Length, ref minLen, ref maxLen);
      Accumulate(RegulatorMode.Length, ref minLen, ref maxLen);
      Accumulate(WindExposureX.Length, ref minLen, ref maxLen);
      Accumulate(WindExposureZ.Length, ref minLen, ref maxLen);
      Accumulate(FanVelocityNormal.Length, ref minLen, ref maxLen);
      Accumulate(FanSpeed.Length, ref minLen, ref maxLen);
      Accumulate(FacePressureOffsetKpa.Length, ref minLen, ref maxLen);

      if (minLen == maxLen) return 0;

      var opt = NativeArrayOptions.UninitializedMemory;
      if (RegionA.Length > minLen) RegionA.Resize(minLen, opt);
      if (RegionB.Length > minLen) RegionB.Resize(minLen, opt);
      if (Type.Length > minLen) Type.Resize(minLen, opt);
      if (GasPermeability.Length > minLen) GasPermeability.Resize(minLen, opt);
      if (ThermalConductivity.Length > minLen) ThermalConductivity.Resize(minLen, opt);
      if (RadiativeConductivity.Length > minLen) RadiativeConductivity.Resize(minLen, opt);
      if (MaxPressureDeltaKpa.Length > minLen) MaxPressureDeltaKpa.Resize(minLen, opt);
      if (SurfaceArea.Length > minLen) SurfaceArea.Resize(minLen, opt);
      if (MinCollisionDiameter.Length > minLen) MinCollisionDiameter.Resize(minLen, opt);
      if (MaxCollisionDiameter.Length > minLen) MaxCollisionDiameter.Resize(minLen, opt);
      if (SourceEdge.Length > minLen) SourceEdge.Resize(minLen, opt);
      if (LimitedVel.Length > minLen) LimitedVel.Resize(minLen, opt);
      if (MaxSafeAdvection.Length > minLen) MaxSafeAdvection.Resize(minLen, opt);
      if (TFactor.Length > minLen) TFactor.Resize(minLen, opt);
      if (FlowDirection.Length > minLen) FlowDirection.Resize(minLen, opt);
      if (ActivePumpRate.Length > minLen) ActivePumpRate.Resize(minLen, opt);
      if (MaxPumpPressureKpa.Length > minLen) MaxPumpPressureKpa.Resize(minLen, opt);
      if (RegulatorKpa.Length > minLen) RegulatorKpa.Resize(minLen, opt);
      if (RegulatorMode.Length > minLen) RegulatorMode.Resize(minLen, opt);
      if (WindExposureX.Length > minLen) WindExposureX.Resize(minLen, opt);
      if (WindExposureZ.Length > minLen) WindExposureZ.Resize(minLen, opt);
      if (FanVelocityNormal.Length > minLen) FanVelocityNormal.Resize(minLen, opt);
      if (FanSpeed.Length > minLen) FanSpeed.Resize(minLen, opt);
      if (FacePressureOffsetKpa.Length > minLen) FacePressureOffsetKpa.Resize(minLen, opt);

      return maxLen - minLen;
    }

    private static void Accumulate(int len, ref int min, ref int max)
    {
      if (len < min) min = len;
      if (len > max) max = len;
    }

    public void Dispose()
    {
      if (RegionA.IsCreated) RegionA.Dispose();
      if (RegionB.IsCreated) RegionB.Dispose();
      if (Type.IsCreated) Type.Dispose();
      if (GasPermeability.IsCreated) GasPermeability.Dispose();
      if (ThermalConductivity.IsCreated) ThermalConductivity.Dispose();
      if (RadiativeConductivity.IsCreated) RadiativeConductivity.Dispose();
      if (SurfaceArea.IsCreated) SurfaceArea.Dispose();
      if (MinCollisionDiameter.IsCreated) MinCollisionDiameter.Dispose();
      if (MaxCollisionDiameter.IsCreated) MaxCollisionDiameter.Dispose();
      if (MaxPressureDeltaKpa.IsCreated) MaxPressureDeltaKpa.Dispose();

      if (LimitedVel.IsCreated) LimitedVel.Dispose();
      if (MaxSafeAdvection.IsCreated) MaxSafeAdvection.Dispose();
      if (TFactor.IsCreated) TFactor.Dispose();
      if (FlowDirection.IsCreated) FlowDirection.Dispose();
      if (ActivePumpRate.IsCreated) ActivePumpRate.Dispose();
      if (MaxPumpPressureKpa.IsCreated) MaxPumpPressureKpa.Dispose();
      if (RegulatorKpa.IsCreated) RegulatorKpa.Dispose();
      if (RegulatorMode.IsCreated) RegulatorMode.Dispose();
      if (WindExposureX.IsCreated) WindExposureX.Dispose();
      if (WindExposureZ.IsCreated) WindExposureZ.Dispose();
      if (FanVelocityNormal.IsCreated) FanVelocityNormal.Dispose();
      if (FanSpeed.IsCreated) FanSpeed.Dispose();
      if (FacePressureOffsetKpa.IsCreated) FacePressureOffsetKpa.Dispose();

      if (GasFlux.IsCreated) GasFlux.Dispose();
      if (TotalGasFlux.IsCreated) TotalGasFlux.Dispose();
      if (TotalHeatCapFlux.IsCreated) TotalHeatCapFlux.Dispose();
      if (ThermalFlux.IsCreated) ThermalFlux.Dispose();
      if (RadiativeFlux.IsCreated) RadiativeFlux.Dispose();
      if (SolidThermalFlux.IsCreated) SolidThermalFlux.Dispose();

      if (SourceEdge.IsCreated) SourceEdge.Dispose();
    }
  }
}
