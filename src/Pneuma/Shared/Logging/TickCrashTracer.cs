using System;
using System.IO;
using System.Text;

namespace SolarWeb.Pneuma.Logging
{
  /// <summary>
  /// Ultra-cheap "which job ran last" breadcrumb for the per-tick simulation pipeline.
  ///
  /// Per-tick Burst jobs are compiled without bounds checks in release, so corrupt region
  /// state (e.g. a NaN temperature or an out-of-range index) makes one of them read past a
  /// NativeArray and hard-crash the process with no managed stack — only an obfuscated
  /// PneumaJobs.dll address. Because <c>AtmosphereManager.SequentialMode</c> completes each
  /// job synchronously before the next starts, recording the job name immediately before it
  /// runs means the last name written is the job that crashed.
  ///
  /// A single file handle is held open, and each <see cref="Mark"/> seeks to 0 and overwrites a
  /// fixed-width line, flushing only to the OS (NOT fsync). A process access-violation does not
  /// lose OS-buffered writes — the kernel still owns those bytes and commits them — so the last
  /// mark survives the crash without paying a disk sync per job.
  ///
  /// Disabled by default. The host (e.g. the RimWorld mod) sets <see cref="FilePath"/> and toggles
  /// <see cref="Enabled"/>, and should enable <c>AtmosphereManager.SequentialMode</c> alongside it —
  /// that sequential completion, not the writes, is the main cost of tracing.
  /// </summary>
  public static class TickCrashTracer
  {
    // Fixed record width so overwriting at offset 0 fully covers the previous (possibly
    // longer) line without truncating the file each call.
    private const int RecordWidth = 200;

    public static bool Enabled;
    public static string? FilePath;

    private static FileStream? stream;
    private static byte[]? buffer;
    private static string lastJob = "none";

    /// <summary>Records that <paramref name="job"/> is about to run on <paramref name="tick"/>.</summary>
    public static void Mark(int tick, string job)
    {
      if (!Enabled || FilePath == null) return;
      try
      {
        stream ??= new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read);
        buffer ??= new byte[RecordWidth];

        string line = $"tick={tick} job={job} prevJob={lastJob}";
        int n = Encoding.ASCII.GetBytes(line, 0, Math.Min(line.Length, RecordWidth), buffer, 0);
        for (int i = n; i < RecordWidth; i++) buffer[i] = (byte)' ';

        stream.Seek(0, SeekOrigin.Begin);
        stream.Write(buffer, 0, RecordWidth);
        stream.Flush(); // managed buffer -> OS; survives a process crash without fsync cost

        lastJob = job;
      }
      catch { /* tracing must never disturb the sim */ }
    }

    /// <summary>Writes a final "clean" marker so a later read can tell the sim didn't crash.</summary>
    public static void MarkTickComplete(int tick)
    {
      if (!Enabled || FilePath == null) return;
      Mark(tick, "TICK_COMPLETE");
    }

    public static void Close()
    {
      try { stream?.Dispose(); }
      catch { }
      stream = null;
      buffer = null;
    }
  }
}
