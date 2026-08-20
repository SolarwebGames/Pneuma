using System;
using SolarWeb.Pneuma.Data;
using Unity.Collections;

namespace SolarWeb.Pneuma.Grid
{
  public class RegionGasComposition : IDisposable
  {
    public NativeArray<long> uMoles;
    public NativeArray<long> PendinguMolesDelta; // Atomic accumulation buffer
    public NativeArray<float> uMolesResidue;
    public NativeArray<long> RegionNetFlux; // Net flux per gas per region [GasCount * Stride]
    public NativeArray<long> TotalUMoles;
    public NativeArray<float> InvTotalUMoles;
    public NativeArray<float> PressureKpa;
    public NativeArray<float> PreviousPressureKpa;

    /// <summary>
    /// Signed micromoles that crossed a sentinel (outdoors) face this tick, one slot per gas.
    /// Positive means gas entered the map from outside; negative means it vented out.
    ///
    /// The sentinel is an open boundary with no balance sheet, so AccumulateRegionDiffusionFlux
    /// books only the real side of such a face — gas crossing it is genuinely created or destroyed.
    /// That is correct, but it also means a bug that invents or loses gas at the boundary is
    /// indistinguishable from normal venting. Recording the crossing turns "gas vanished" into a
    /// named term the transport invariant can balance against.
    ///
    /// Written by AccumulateRegionDiffusionFlux, which is IJobParallelFor over gases, so slot g is
    /// touched by exactly one thread and needs no atomics.
    /// </summary>
    public NativeArray<long> BoundaryFluxUMoles;

    public void Initialize(int regionStride, int gasCount)
    {
      uMoles.Resize(regionStride * gasCount);
      PendinguMolesDelta.Resize(regionStride * gasCount);
      uMolesResidue.Resize(regionStride * gasCount);
      RegionNetFlux.Resize(regionStride * gasCount);

      TotalUMoles.Resize(regionStride);
      InvTotalUMoles.Resize(regionStride);
      PressureKpa.Resize(regionStride);
      PreviousPressureKpa.Resize(regionStride);

      BoundaryFluxUMoles.Resize(gasCount);
    }

    public void Dispose()
    {
      uMoles.SafeDispose();
      PendinguMolesDelta.SafeDispose();
      uMolesResidue.SafeDispose();
      RegionNetFlux.SafeDispose();
      TotalUMoles.SafeDispose();
      InvTotalUMoles.SafeDispose();
      PressureKpa.SafeDispose();
      PreviousPressureKpa.SafeDispose();
      BoundaryFluxUMoles.SafeDispose();
    }
  }
}