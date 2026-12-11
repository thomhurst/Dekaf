using System.Runtime.InteropServices;

namespace Dekaf.Internal;

/// <summary>
/// A <see cref="long"/> on a cache line of its own, for a counter that many threads update while
/// other threads read the fields around it. The value sits 64 bytes from either end of the
/// 128-byte struct, so no neighbouring field shares its 64-byte cache line. Use
/// <see cref="Value"/> with <see cref="Interlocked"/> and <see cref="Volatile"/> as with a plain
/// field.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
internal struct PaddedInt64
{
    [FieldOffset(64)]
    public long Value;
}
