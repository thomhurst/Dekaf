#if NET
using System.Runtime.CompilerServices;
using Dekaf.Serialization;

namespace Dekaf.Producer;

/// <summary>
/// Stack storage for a produced record's headers while the accumulator encodes them, so that a
/// record with up to <see cref="Capacity"/> headers needs no pooled header array unless it waits
/// for buffer space. A record with more headers rents one.
/// </summary>
[InlineArray(Capacity)]
internal struct HeaderStackBuffer
{
    internal const int Capacity = 8;

    private Header _element0;
}
#endif
