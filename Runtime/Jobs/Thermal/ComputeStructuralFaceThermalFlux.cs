using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace SolarWeb.Pneuma.Jobs.Thermal
{
  [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
  public struct ComputeEnclosingFaceThermalFlux : IJobParallelFor
  {
    [ReadOnly] public NativeArray<float> TemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingTemperatureK;
    [ReadOnly] public NativeArray<float> EnclosingThermalCapacity;
    [ReadOnly] public NativeArray<int> FaceRegionA, FaceRegionB;
    [ReadOnly] public NativeArray<float> FaceThermalConductivity;
    [ReadOnly] public NativeArray<int> RegionToRoomIndex;
    [ReadOnly] public NativeArray<int> RegionFaceCounts;

    public float TimeStep;
    public int SentinelRegionIndex;

    [WriteOnly] public NativeArray<float> EnclosingFaceThermalFlux;

    public void Execute(int fIdx)
    {
      int iA = FaceRegionA[fIdx];
      int iB = FaceRegionB[fIdx];

      if (iA < 0 || iB < 0 || (iA == SentinelRegionIndex && iB == SentinelRegionIndex))
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        return;
      }

      float tA = EnclosingTemperatureK[iA];
      float tB = EnclosingTemperatureK[iB];

      // Fallback to gas temperature for sentinel if its structural temperature wasn't initialized
      if (iA == SentinelRegionIndex && tA <= 0f) tA = TemperatureK[iA];
      if (iB == SentinelRegionIndex && tB <= 0f) tB = TemperatureK[iB];

      float capA = 0f;
      float capB = 0f;

      if (iA < EnclosingThermalCapacity.Length) capA = (iA == SentinelRegionIndex) ? float.MaxValue : EnclosingThermalCapacity[iA];
      if (iB < EnclosingThermalCapacity.Length) capB = (iB == SentinelRegionIndex) ? float.MaxValue : EnclosingThermalCapacity[iB];

      // Prevent infinite exchange if either has near-zero capacity
      if (capA <= 1e-6f || capB <= 1e-6f)
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        return;
      }

      float dT = tA - tB;

      // Clamp to max possible exchange to reach equilibrium
      // If one side is infinite capacity (sentinel), maxFlux = dT * capSide
      float maxFlux;
      if (capA > 1e12f) maxFlux = dT * capB;
      else if (capB > 1e12f) maxFlux = dT * capA;
      else maxFlux = dT * (capA * capB) / (capA + capB);

      // Two regions of the same RimWorld Room are just an open-air split of one
      // connected space (RimWorld's Region graph can subdivide a single room).
      // Model that as fast convective mixing rather than wall-speed conduction,
      // so the structural overlay doesn't show a persistent cold patch.
      int roomA = (iA == SentinelRegionIndex) ? -2 : RegionToRoomIndex[iA];
      int roomB = (iB == SentinelRegionIndex) ? -2 : RegionToRoomIndex[iB];
      if (roomA == roomB && roomA >= 0)
      {
        // maxFlux is the amount that fully equilibrates THIS pair in isolation. All
        // faces are computed against the same pre-tick snapshot (Jacobi-style), so a
        // region with more than one same-room neighbor would otherwise have every
        // neighbor push a full pairwise-equilibrium amount at once, overshooting past
        // the true equilibrium and — since the overshoot itself becomes next tick's dT —
        // diverging tick over tick instead of settling. Dividing by the larger side's
        // total face count keeps each region's combined same-room exchange within one
        // pairwise-equilibrium's worth per tick, so it stays stable regardless of how
        // many same-room neighbors it has.
        int faceCountA = (iA >= 0 && iA < RegionFaceCounts.Length) ? RegionFaceCounts[iA] : 1;
        int faceCountB = (iB >= 0 && iB < RegionFaceCounts.Length) ? RegionFaceCounts[iB] : 1;
        int degree = math.max(1, math.max(faceCountA, faceCountB));
        EnclosingFaceThermalFlux[fIdx] = maxFlux / degree;
        return;
      }

      const float StructuralConductionFraction = 0.2f;
      float conductivity = FaceThermalConductivity[fIdx];

      if (conductivity <= 0f)
      {
        EnclosingFaceThermalFlux[fIdx] = 0f;
        return;
      }

      float flux = conductivity * dT * StructuralConductionFraction * TimeStep;

      if (math.abs(flux) > math.abs(maxFlux))
      {
        flux = maxFlux;
      }

      EnclosingFaceThermalFlux[fIdx] = flux;
    }
  }
}