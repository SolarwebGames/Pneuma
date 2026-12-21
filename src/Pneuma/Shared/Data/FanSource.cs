using Unity.Mathematics;

namespace SolarWeb.Pneuma.Data
{
  /// <summary>
  /// Blittable descriptor for an active directional air fan or blower registered by the host.
  /// Projected onto the world cell grid by <see cref="Simulation.Environment.FanJetFieldManager"/>
  /// using Abramovich–Schlichting turbulent jet physics.
  /// </summary>
  public struct FanSource
  {
    /// <summary>World cell index of the fan's origin tile.</summary>
    public int OriginWorldIdx;

    /// <summary>Unit direction vector in the XZ plane along which the fan discharges air.</summary>
    public float2 Direction;

    /// <summary>Rotor / nozzle exit diameter (m). Typical: 0.45 m domestic, 0.85 m industrial.</summary>
    public float NozzleDiameterM;

    /// <summary>Effective nozzle exit velocity (m/s), already scaled by speed setting and motor ceiling.</summary>
    public float ExitVelocityMS;

    /// <summary>Maximum axial reach (m / cells) beyond which the jet is cut off.</summary>
    public float MaxRangeM;

    /// <summary>Turbulent jet half-width spreading rate S = db_(1/2)/dx. Standard round jet ≈ 0.094.</summary>
    public float SpreadingRate;

    /// <summary>Potential-core length factor K = x_c / D_0. Standard round jet ≈ 5.2.</summary>
    public float CoreLengthFactor;
  }
}
