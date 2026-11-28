using Unity.Mathematics;

namespace SolarWeb.Pneuma.Data
{
  /// <summary>
  /// Diffused per-cell airflow sample generated from face fluxes across room interiors,
  /// allowing streamlines and staggered chevrons to render continuously rather than only
  /// along region boundaries.
  /// </summary>
  public struct FlowCellSample
  {
    public float3 Position;      // World cell center (x + 0.5, 0, z + 0.5)
    public float2 Direction;     // Normalized XZ flow direction
    public float FluxMagnitude;  // Diffused flux magnitude (µmol/s scale)
    public float3 Color;         // Dominant gas overlay color
  }
}
