using System;
using System.Runtime.InteropServices;

namespace SolarWeb.Pneuma.Mathematics
{
  /// <summary>
  /// Four packed 32-bit words, used by <c>GasStoichiometry.AtomicMasks</c> as a 128-bit element
  /// presence bitmask.
  ///
  /// RimWorld 1.7's compatibility layer provides int4/float4/bool4/half4 but not uint4, so Pneuma
  /// declares its own. Only the members the mask code actually uses are implemented: field access
  /// and construction from zero. Bitwise and comparison operators are deliberately omitted — adding
  /// them would imply a general-purpose vector type that nothing needs.
  /// </summary>
  [StructLayout(LayoutKind.Sequential)]
  public struct uint4 : IEquatable<uint4>
  {
    public uint x, y, z, w;

    public uint4(uint x, uint y, uint z, uint w)
    {
      this.x = x; this.y = y; this.z = z; this.w = w;
    }

    /// <summary>Allows <c>uint4 mask = 0;</c>, matching Unity.Mathematics' splat conversion.</summary>
    public static implicit operator uint4(uint v) => new(v, v, v, v);
    public static implicit operator uint4(int v) => new((uint)v, (uint)v, (uint)v, (uint)v);

    public bool Equals(uint4 o) => x == o.x && y == o.y && z == o.z && w == o.w;
    public override bool Equals(object? obj) => obj is uint4 o && Equals(o);
    public override int GetHashCode() => HashCode.Combine(x, y, z, w);
    public override string ToString() => $"uint4({x}, {y}, {z}, {w})";

    public static bool operator ==(uint4 a, uint4 b) => a.Equals(b);
    public static bool operator !=(uint4 a, uint4 b) => !a.Equals(b);
  }
}
