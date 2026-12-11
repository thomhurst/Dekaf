using System.IO.Hashing;
using System.Runtime.CompilerServices;

namespace Dekaf.Serialization;

/// <summary>Maps one Kafka header value to a child deserializer.</summary>
public readonly struct HeaderDeserializerRoute<T>
{
    public HeaderDeserializerRoute(ReadOnlyMemory<byte> headerValue, IDeserializer<T> deserializer)
    {
        HeaderValue = headerValue;
        Deserializer = deserializer ?? throw new ArgumentNullException(nameof(deserializer));
    }

    public ReadOnlyMemory<byte> HeaderValue
    {
        get;
    }
    public IDeserializer<T> Deserializer
    {
        get;
    }
}

/// <summary>Routes deserialization to a cached child deserializer using a Kafka header value.</summary>
/// <remarks>
/// The last header with the configured name wins. Missing, null, and unrecognized values use the
/// fallback. Routes are copied and indexed during construction; warmed calls do not allocate.
/// </remarks>
public sealed class HeaderRoutingDeserializer<T> :
    IDeserializer<T>,
    IAsyncDeserializerPreparer<T>,
    IAsyncDeserializerPreparationRequirement,
    IRecordHeaderDeserializer<T>,
    IRecordHeaderAsyncDeserializerPreparer<T>,
    ICallerOwnedHeaderDeserializer<T>,
    IRecordHeaderRoutingProvider
{
    private readonly string _headerName;
    private readonly IDeserializer<T> _fallbackDeserializer;
    private readonly RouteEntry[] _routes;
    // Open-addressed index into _routes: slot holds route index + 1, 0 marks an empty slot.
    // Capacity is a power of two at least twice the route count, so probes stay short.
    private readonly int[] _routeTable;

    public HeaderRoutingDeserializer(
        string headerName,
        IDeserializer<T> fallbackDeserializer,
        params HeaderDeserializerRoute<T>[] routes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headerName);
        ArgumentNullException.ThrowIfNull(fallbackDeserializer);
        ArgumentNullException.ThrowIfNull(routes);

        _headerName = headerName;
        _fallbackDeserializer = RecordHeaderDeserializer.WrapIfNeeded(fallbackDeserializer);
        _routes = new RouteEntry[routes.Length];
        for (int i = 0; i < routes.Length; i++)
        {
            HeaderDeserializerRoute<T> route = routes[i];
            if (route.Deserializer is null)
            {
                throw new ArgumentException("Header routes must specify a deserializer.", nameof(routes));
            }

            byte[] value = route.HeaderValue.ToArray();
            _routes[i] = new RouteEntry(
                Hash(value),
                value,
                RecordHeaderDeserializer.WrapIfNeeded(route.Deserializer));
        }

        _routeTable = new int[GetRouteTableCapacity(_routes.Length)];
        int mask = _routeTable.Length - 1;
        for (int i = 0; i < _routes.Length; i++)
        {
            ref readonly RouteEntry route = ref _routes[i];
            int slot = (int)route.Hash & mask;
            while (_routeTable[slot] != 0)
            {
                ref readonly RouteEntry existing = ref _routes[_routeTable[slot] - 1];
                if (existing.Hash == route.Hash && existing.Value.AsSpan().SequenceEqual(route.Value))
                {
                    throw new ArgumentException("Header route values must be unique.", nameof(routes));
                }

                slot = (slot + 1) & mask;
            }

            _routeTable[slot] = i + 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        Headers? headers = context.Headers;
        if (headers is not null)
        {
            for (int i = headers.Count - 1; i >= 0; i--)
            {
                Header header = headers[i];
                if (!string.Equals(header.Key, _headerName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!header.IsValueNull && TryGetDeserializer(header.Value.Span, out IDeserializer<T> deserializer))
                {
                    return DeserializeChild(deserializer, data, context);
                }

                break;
            }
        }

        return DeserializeChild(_fallbackDeserializer, data, context);
    }

    bool IAsyncDeserializerPreparationRequirement.RequiresPreparation => RequiresPreparation();

    bool IAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        out T value)
    {
        return DeserializerPreparation.TryDeserialize(
            SelectDeserializer(context),
            data,
            context,
            out value);
    }

    ValueTask IAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        CancellationToken cancellationToken)
    {
        return DeserializerPreparation.PrepareAsync(
            SelectDeserializer(context),
            data,
            context,
            cancellationToken);
    }

    T IRecordHeaderDeserializer<T>.Deserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        return DeserializeWithHeaders(data, context, in headers);
    }

    bool IRecordHeaderAsyncDeserializerPreparer<T>.TryDeserialize(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers,
        out T value)
    {
        return DeserializerPreparation.TryDeserialize(
            SelectDeserializer(in headers),
            data,
            context,
            in headers,
            out value);
    }

    ValueTask IRecordHeaderAsyncDeserializerPreparer<T>.PrepareAsync(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        RecordHeaderRoutingLookup headers,
        CancellationToken cancellationToken)
    {
        return DeserializerPreparation.PrepareAsync(
            SelectDeserializer(in headers),
            data,
            context,
            headers,
            cancellationToken);
    }

    T ICallerOwnedHeaderDeserializer<T>.DeserializeCallerOwned(
        ReadOnlyMemory<byte> data,
        SerializationContext context)
    {
        return Deserialize(data, context);
    }

    void IRecordHeaderRoutingProvider.CollectHeaderNames(List<string> names)
    {
        AddHeaderName(names, _headerName);
        CollectChildHeaderNames(names, _fallbackDeserializer);
        for (int index = 0; index < _routes.Length; index++)
        {
            CollectChildHeaderNames(names, _routes[index].Deserializer);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private T DeserializeWithHeaders(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        if (headers.TryGetLast(_headerName, out Header header)
            && !header.IsValueNull
            && TryGetDeserializer(header.Value.Span, out IDeserializer<T> deserializer))
        {
            return DeserializeChild(deserializer, data, context, in headers);
        }

        return DeserializeChild(_fallbackDeserializer, data, context, in headers);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IDeserializer<T> SelectDeserializer(SerializationContext context)
    {
        Headers? headers = context.Headers;
        if (headers is not null)
        {
            for (int index = headers.Count - 1; index >= 0; index--)
            {
                Header header = headers[index];
                if (!string.Equals(header.Key, _headerName, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!header.IsValueNull && TryGetDeserializer(header.Value.Span, out IDeserializer<T> deserializer))
                {
                    return deserializer;
                }

                break;
            }
        }

        return _fallbackDeserializer;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private IDeserializer<T> SelectDeserializer(in RecordHeaderRoutingLookup headers)
    {
        return headers.TryGetLast(_headerName, out Header header)
        && !header.IsValueNull
        && TryGetDeserializer(header.Value.Span, out IDeserializer<T> deserializer)
            ? deserializer
            : _fallbackDeserializer;
    }

    private bool RequiresPreparation()
    {
        if (DeserializerPreparation.RequiresPreparation(_fallbackDeserializer))
        {
            return true;
        }

        for (int i = 0; i < _routes.Length; i++)
        {
            if (DeserializerPreparation.RequiresPreparation(_routes[i].Deserializer))
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal T DeserializeWithHeaders(
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        ReadOnlySpan<Header> headers)
    {
        for (int i = headers.Length - 1; i >= 0; i--)
        {
            ref readonly Header header = ref headers[i];
            if (!string.Equals(header.Key, _headerName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!header.IsValueNull && TryGetDeserializer(header.Value.Span, out IDeserializer<T> deserializer))
            {
                return deserializer is HeaderRoutingDeserializer<T> nested
                    ? nested.DeserializeWithHeaders(data, context, headers)
                    : deserializer.Deserialize(data, context);
            }

            break;
        }

        return _fallbackDeserializer is HeaderRoutingDeserializer<T> nestedFallback
            ? nestedFallback.DeserializeWithHeaders(data, context, headers)
            : _fallbackDeserializer.Deserialize(data, context);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T DeserializeChild(
        IDeserializer<T> deserializer,
        ReadOnlyMemory<byte> data,
        SerializationContext context)
    {
        return RecordHeaderDeserializer.DeserializeCallerOwned(deserializer, data, context);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T DeserializeChild(
        IDeserializer<T> deserializer,
        ReadOnlyMemory<byte> data,
        SerializationContext context,
        in RecordHeaderRoutingLookup headers)
    {
        return RecordHeaderDeserializer.DeserializeChild(deserializer, data, context, in headers);
    }

    private static void CollectChildHeaderNames(
        List<string> names,
        IDeserializer<T> deserializer)
    {
        if (deserializer is IRecordHeaderRoutingProvider provider)
        {
            provider.CollectHeaderNames(names);
        }
    }

    private static void AddHeaderName(List<string> names, string headerName)
    {
        for (int index = 0; index < names.Count; index++)
        {
            if (string.Equals(names[index], headerName, StringComparison.Ordinal))
            {
                return;
            }
        }

        names.Add(headerName);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetDeserializer(ReadOnlySpan<byte> value, out IDeserializer<T> deserializer)
    {
        ulong hash = Hash(value);
        int[] table = _routeTable;
        int mask = table.Length - 1;
        int slot = (int)hash & mask;
        RouteEntry[] routes = _routes;
        int index;
        while ((index = table[slot]) != 0)
        {
            ref readonly RouteEntry route = ref routes[index - 1];
            if (route.Hash == hash && value.SequenceEqual(route.Value))
            {
                deserializer = route.Deserializer;
                return true;
            }

            slot = (slot + 1) & mask;
        }

        deserializer = null!;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Hash(ReadOnlySpan<byte> value)
    {
        return XxHash3.HashToUInt64(value);
    }

    private static int GetRouteTableCapacity(int routeCount)
    {
        // At least one empty slot always remains, so a miss terminates its probe.
        int capacity = 2;
        while (capacity < routeCount * 2)
        {
            capacity <<= 1;
        }

        return capacity;
    }

    private readonly record struct RouteEntry(ulong Hash, byte[] Value, IDeserializer<T> Deserializer);
}
