using System;

namespace SolarWeb.Pneuma.Logging
{
  /// <summary>
  /// Logging facade that routes Pneuma diagnostics to the host application's logger (e.g.
  /// RimWorld's <c>Verse.Log</c>) without Pneuma taking a hard dependency on it. The host
  /// wires these actions at startup; when a level is unset the call is a no-op, so Pneuma
  /// stays usable as a standalone library.
  ///
  /// Prefer this over <c>UnityEngine.Debug</c> for anything the host should surface, so
  /// messages go through the host's console, log file, and dedup/limit rules.
  /// </summary>
  public static class PneumaLog
  {
    public static Action<string>? ErrorSink;
    public static Action<string>? WarningSink;
    public static Action<string>? MessageSink;

    public static void Error(string message) => ErrorSink?.Invoke(message);
    public static void Warning(string message) => WarningSink?.Invoke(message);
    public static void Message(string message) => MessageSink?.Invoke(message);
  }
}
