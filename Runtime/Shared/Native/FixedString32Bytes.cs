using System;
using System.Text;

namespace SolarWeb.Pneuma.Native
{
  /// <summary>
  /// A 32-byte inline UTF-8 string, replacing <c>Unity.Collections.FixedString32Bytes</c>.
  ///
  /// RimWorld 1.7's Unity compatibility layer (UnityStubs.dll) implements the containers and math
  /// Pneuma relies on, but not the FixedString family. Pneuma needs one for
  /// <see cref="Logging.JobLogEvent"/>, which is stored in a NativeQueue and written from jobs, so
  /// the type must stay unmanaged — a managed string field there would both break the container's
  /// unmanaged constraint and allocate on a worker thread.
  ///
  /// Layout is one length byte followed by 31 bytes of UTF-8 payload. This deliberately does NOT
  /// match Unity's own layout (ushort length + 29 bytes); nothing persists or interops with these
  /// bytes, so only the behaviour needs to match. Content longer than 31 UTF-8 bytes is truncated
  /// on a character boundary rather than splitting a multi-byte sequence.
  /// </summary>
  public unsafe struct FixedString32Bytes : IEquatable<FixedString32Bytes>
  {
    public const int Capacity = 31;

    private byte length;
    private fixed byte bytes[Capacity];

    public int Length => length;

    public FixedString32Bytes(string? value)
    {
      length = 0;
      if (string.IsNullOrEmpty(value)) return;

      // Encode char by char so a truncated string never ends mid-sequence, which would make
      // ToString() emit a replacement character into the XML job log.
      fixed (byte* dst = bytes)
      {
        int written = 0;
        for (int i = 0; i < value!.Length; i++)
        {
          // Keep surrogate pairs together; they encode to 4 bytes as a unit.
          int charCount = char.IsHighSurrogate(value[i]) && i + 1 < value.Length ? 2 : 1;
          int needed;
          fixed (char* src = value)
            needed = Encoding.UTF8.GetByteCount(src + i, charCount);

          if (written + needed > Capacity) break;

          fixed (char* src = value)
            Encoding.UTF8.GetBytes(src + i, charCount, dst + written, Capacity - written);

          written += needed;
          i += charCount - 1;
        }
        length = (byte)written;
      }
    }

    public static implicit operator FixedString32Bytes(string? value) => new(value);

    public override string ToString()
    {
      if (length == 0) return string.Empty;
      fixed (byte* src = bytes) return Encoding.UTF8.GetString(src, length);
    }

    public bool Equals(FixedString32Bytes other)
    {
      if (length != other.length) return false;
      fixed (byte* a = bytes)
      {
        byte* b = other.bytes;
        for (int i = 0; i < length; i++)
          if (a[i] != b[i]) return false;
      }
      return true;
    }

    public override bool Equals(object? obj) => obj is FixedString32Bytes o && Equals(o);

    public override int GetHashCode()
    {
      // FNV-1a over the payload; stable for a given byte sequence.
      uint hash = 2166136261u;
      fixed (byte* p = bytes)
        for (int i = 0; i < length; i++) hash = (hash ^ p[i]) * 16777619u;
      return (int)hash;
    }

    public static bool operator ==(FixedString32Bytes a, FixedString32Bytes b) => a.Equals(b);
    public static bool operator !=(FixedString32Bytes a, FixedString32Bytes b) => !a.Equals(b);
  }
}
