namespace SolarWeb.Pneuma.Data
{
  /// <summary>How a face's regulator pressure (RegulatorKpa) limits flow through it.</summary>
  public static class RegulatorModes
  {
    /// <summary>Pressure-reducing: flow stops once the receiving side reaches the setpoint.</summary>
    public const byte CapDestination = 0;

    /// <summary>Relief / back-pressure: flow only while the sending side is above the setpoint, and only down to it.</summary>
    public const byte HoldSource = 1;
  }
}
