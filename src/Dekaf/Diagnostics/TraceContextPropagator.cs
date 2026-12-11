using System.Diagnostics;
using System.Runtime.CompilerServices;
using Dekaf.Serialization;

namespace Dekaf.Diagnostics;

/// <summary>
/// W3C Trace Context propagation for Kafka message headers.
/// Injects/extracts <c>traceparent</c> and <c>tracestate</c> headers
/// following the W3C specification.
/// </summary>
internal static class TraceContextPropagator
{
    internal const string TraceparentHeader = "traceparent";
    internal const string TracestateHeader = "tracestate";
    internal const int TraceparentLength = Header.TraceparentLength;

    static TraceContextPropagator()
    {
        Header.ConfigureDeferredTraceparentWriter(
            static (value, destination) => WriteTraceparentUnchecked((Activity)value, destination));
    }

    /// <summary>
    /// Injects the current trace context into message headers.
    /// Returns immediately when <paramref name="activity"/> is null (zero cost).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Headers? InjectTraceContext(Headers? headers, Activity? activity)
    {
        if (activity is null)
        {
            return headers;
        }

        return InjectTraceContextSlow(headers, activity);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Headers InjectTraceContextSlow(Headers? headers, Activity activity)
    {
        headers ??= new Headers(2);

        headers.AddDeferredTraceContext(activity, activity.TraceStateString);

        return headers;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteTraceparent(Activity activity, Span<byte> destination)
    {
        if (destination.Length < TraceparentLength)
        {
            throw new ArgumentException("The traceparent destination must be at least 55 bytes.", nameof(destination));
        }

        WriteTraceparentUnchecked(activity, destination);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void WriteTraceparentUnchecked(Activity activity, Span<byte> destination)
    {
        destination[0] = (byte)'0';
        destination[1] = (byte)'0';
        destination[2] = (byte)'-';

        Span<byte> traceId = stackalloc byte[16];
        activity.TraceId.CopyTo(traceId);
        WriteLowerHex(traceId, destination.Slice(3, 32));
        destination[35] = (byte)'-';

        Span<byte> spanId = stackalloc byte[8];
        activity.SpanId.CopyTo(spanId);
        WriteLowerHex(spanId, destination.Slice(36, 16));
        destination[52] = (byte)'-';
        destination[53] = (byte)'0';
        destination[54] = activity.Recorded ? (byte)'1' : (byte)'0';
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void WriteLowerHex(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        const string HexDigits = "0123456789abcdef";
        for (int i = 0; i < source.Length; i++)
        {
            byte value = source[i];
            destination[i * 2] = (byte)HexDigits[value >> 4];
            destination[(i * 2) + 1] = (byte)HexDigits[value & 0x0f];
        }
    }

    /// <summary>
    /// Extracts trace context from consumed message headers.
    /// Returns null if no valid <c>traceparent</c> header is found.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ActivityContext? ExtractTraceContext(IReadOnlyList<Header>? headers)
    {
        if (headers is null || headers.Count == 0)
        {
            return null;
        }

        return ExtractTraceContextSlow(headers);
    }

    /// <summary>
    /// Extracts trace context straight from a record's pooled headers, without copying them.
    /// The header values must stay valid for the duration of the call.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ActivityContext? ExtractTraceContext(ReadOnlySpan<Header> headers)
    {
        if (headers.IsEmpty)
        {
            return null;
        }

        return ExtractTraceContextSlow(headers);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ActivityContext? ExtractTraceContextSlow(IReadOnlyList<Header> headers)
    {
        Header? traceparent = null;
        Header? tracestate = null;

        for (int i = 0; i < headers.Count; i++)
        {
            Header header = headers[i];
            if (header.Key == TraceparentHeader)
            {
                traceparent = header;
            }
            else if (header.Key == TracestateHeader)
            {
                tracestate = header;
            }
        }

        return ParseTraceContext(traceparent, tracestate);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ActivityContext? ExtractTraceContextSlow(ReadOnlySpan<Header> headers)
    {
        Header? traceparent = null;
        Header? tracestate = null;

        foreach (ref readonly Header header in headers)
        {
            if (header.Key == TraceparentHeader)
            {
                traceparent = header;
            }
            else if (header.Key == TracestateHeader)
            {
                tracestate = header;
            }
        }

        return ParseTraceContext(traceparent, tracestate);
    }

    [SkipLocalsInit] // Every byte in the consumed stack slice is written first.
    private static ActivityContext? ParseTraceContext(Header? traceparent, Header? tracestate)
    {
        if (traceparent is not { IsValueNull: false } parent)
        {
            return null;
        }

        // Only the fixed prefix and its extension delimiter are understood. Parse the ASCII
        // bytes in place, including arbitrarily large unknown future-version fields.
        Span<byte> deferred = stackalloc byte[TraceparentLength];
        scoped ReadOnlySpan<byte> bytes = parent.RawValue.Span;
        if (parent.DeferredValue is Activity activity)
        {
            WriteTraceparentUnchecked(activity, deferred);
            bytes = deferred;
        }

        return ParseTraceparent(bytes[..Math.Min(bytes.Length, TraceparentLength + 1)], tracestate);
    }

    /// <summary>
    /// Parses a W3C traceparent header value into an <see cref="ActivityContext"/>.
    /// Format: {version}-{traceId}-{spanId}-{traceFlags}
    /// </summary>
    [SkipLocalsInit] // IDs are consumed only after both decoders fill their entire destination.
    private static ActivityContext? ParseTraceparent(ReadOnlySpan<byte> span, Header? tracestate)
    {
        // Minimum length: "00-" + 32 (traceId) + "-" + 16 (spanId) + "-" + 2 (flags) = 55
        if (span.Length < TraceparentLength)
        {
            return null;
        }

        if (span[2] != (byte)'-' || span[35] != (byte)'-' || span[52] != (byte)'-')
        {
            return null;
        }

        if (!TryParseHexByte(span[..2], out byte version) || version == 0xff)
        {
            return null;
        }

        // Version 00 has exactly 55 characters. Higher versions may append opaque fields
        // after a dash; W3C requires readers not to interpret those unknown fields.
        if (span.Length > TraceparentLength && (version == 0 || span[TraceparentLength] != (byte)'-'))
        {
            return null;
        }

        if (!TryParseHexByte(span.Slice(53, 2), out byte flags))
        {
            return null;
        }

        Span<byte> traceId = stackalloc byte[16];
        Span<byte> spanId = stackalloc byte[8];
        if (!TryDecodeIdentifier(span.Slice(3, 32), traceId) ||
            !TryDecodeIdentifier(span.Slice(36, 16), spanId))
        {
            return null;
        }

        // Validate and decode once before the platform APIs materialize their owned strings.
        return new ActivityContext(
            ActivityTraceId.CreateFromBytes(traceId),
            ActivitySpanId.CreateFromBytes(spanId),
            (ActivityTraceFlags)flags,
            tracestate?.GetValueAsString(),
            isRemote: true);
    }

    private static bool TryDecodeIdentifier(ReadOnlySpan<byte> hex, Span<byte> bytes)
    {
        int nonzero = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            int hi = HexCharToNibble(hex[i * 2]);
            int lo = HexCharToNibble(hex[(i * 2) + 1]);
            if ((hi | lo) < 0)
            {
                return false;
            }

            int value = (hi << 4) | lo;
            bytes[i] = (byte)value;
            nonzero |= value;
        }

        return nonzero != 0;
    }

    private static bool TryParseHexByte(ReadOnlySpan<byte> hex, out byte result)
    {
        result = 0;
        if (hex.Length != 2)
        {
            return false;
        }

        int hi = HexCharToNibble(hex[0]);
        int lo = HexCharToNibble(hex[1]);

        if (hi < 0 || lo < 0)
        {
            return false;
        }

        result = (byte)((hi << 4) | lo);
        return true;
    }

    private static int HexCharToNibble(byte c)
    {
        return c switch
        {
            >= (byte)'0' and <= (byte)'9' => c - '0',
            >= (byte)'a' and <= (byte)'f' => c - 'a' + 10,
            _ => -1
        };
    }
}
