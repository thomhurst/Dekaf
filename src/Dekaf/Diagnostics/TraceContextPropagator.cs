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
        int traceparent = -1;
        int tracestate = -1;

        for (int i = 0; i < headers.Count; i++)
        {
            string key = headers[i].Key;
            if (key == TraceparentHeader)
            {
                traceparent = i;
            }
            else if (key == TracestateHeader)
            {
                tracestate = i;
            }
        }

        if (traceparent < 0)
        {
            return null;
        }

        Header parent = headers[traceparent];
        if (!TryReadTraceparent(in parent, out ActivityTraceId traceId, out ActivitySpanId spanId, out ActivityTraceFlags flags))
        {
            return null;
        }

        return new ActivityContext(
            traceId,
            spanId,
            flags,
            tracestate < 0 ? null : headers[tracestate].GetValueAsString(),
            isRemote: true);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ActivityContext? ExtractTraceContextSlow(ReadOnlySpan<Header> headers)
    {
        // Record positions rather than copying headers: the parse reads the traceparent in place.
        int traceparent = -1;
        int tracestate = -1;

        for (int i = 0; i < headers.Length; i++)
        {
            string key = headers[i].Key;
            if (key == TraceparentHeader)
            {
                traceparent = i;
            }
            else if (key == TracestateHeader)
            {
                tracestate = i;
            }
        }

        if (traceparent < 0 ||
            !TryReadTraceparent(in headers[traceparent], out ActivityTraceId traceId, out ActivitySpanId spanId, out ActivityTraceFlags flags))
        {
            return null;
        }

        // The tracestate string is materialized only for a valid traceparent.
        return new ActivityContext(
            traceId,
            spanId,
            flags,
            tracestate < 0 ? null : headers[tracestate].GetValueAsString(),
            isRemote: true);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadTraceparent(
        in Header header,
        out ActivityTraceId traceId,
        out ActivitySpanId spanId,
        out ActivityTraceFlags flags)
    {
        if (header.IsValueNull)
        {
            traceId = default;
            spanId = default;
            flags = default;
            return false;
        }

        // Consumed headers carry no deferred value; keep the Activity formatting and its stack
        // buffer out of this frame.
        if (header.DeferredValue is not null)
        {
            return TryReadDeferredTraceparent(in header, out traceId, out spanId, out flags);
        }

        // Only the fixed prefix and its extension delimiter are understood. Parse the ASCII
        // bytes in place, including arbitrarily large unknown future-version fields.
        ReadOnlySpan<byte> bytes = header.RawValue.Span;
        return TryParseTraceparent(bytes[..Math.Min(bytes.Length, TraceparentLength + 1)], out traceId, out spanId, out flags);
    }

    [SkipLocalsInit] // Every byte in the consumed stack slice is written first.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadDeferredTraceparent(
        in Header header,
        out ActivityTraceId traceId,
        out ActivitySpanId spanId,
        out ActivityTraceFlags flags)
    {
        if (header.DeferredValue is Activity activity)
        {
            Span<byte> formatted = stackalloc byte[TraceparentLength];
            WriteTraceparentUnchecked(activity, formatted);
            return TryParseTraceparent(formatted, out traceId, out spanId, out flags);
        }

        ReadOnlySpan<byte> bytes = header.RawValue.Span;
        return TryParseTraceparent(bytes[..Math.Min(bytes.Length, TraceparentLength + 1)], out traceId, out spanId, out flags);
    }

    /// <summary>
    /// Parses a W3C traceparent header value.
    /// Format: {version}-{traceId}-{spanId}-{traceFlags}
    /// </summary>
    [SkipLocalsInit] // IDs are consumed only after both decoders fill their entire destination.
    private static bool TryParseTraceparent(
        ReadOnlySpan<byte> span,
        out ActivityTraceId traceId,
        out ActivitySpanId spanId,
        out ActivityTraceFlags flags)
    {
        traceId = default;
        spanId = default;
        flags = default;

        // Minimum length: "00-" + 32 (traceId) + "-" + 16 (spanId) + "-" + 2 (flags) = 55
        if (span.Length < TraceparentLength)
        {
            return false;
        }

        if (span[2] != (byte)'-' || span[35] != (byte)'-' || span[52] != (byte)'-')
        {
            return false;
        }

        if (!TryParseHexByte(span[..2], out byte version) || version == 0xff)
        {
            return false;
        }

        // Version 00 has exactly 55 characters. Higher versions may append opaque fields
        // after a dash; W3C requires readers not to interpret those unknown fields.
        if (span.Length > TraceparentLength && (version == 0 || span[TraceparentLength] != (byte)'-'))
        {
            return false;
        }

        if (!TryParseHexByte(span.Slice(53, 2), out byte flagByte))
        {
            return false;
        }

        Span<byte> traceIdBytes = stackalloc byte[16];
        Span<byte> spanIdBytes = stackalloc byte[8];
        if (!TryDecodeIdentifier(span.Slice(3, 32), traceIdBytes) ||
            !TryDecodeIdentifier(span.Slice(36, 16), spanIdBytes))
        {
            return false;
        }

        // Validate and decode once before the platform APIs materialize their owned strings.
        traceId = ActivityTraceId.CreateFromBytes(traceIdBytes);
        spanId = ActivitySpanId.CreateFromBytes(spanIdBytes);
        flags = (ActivityTraceFlags)flagByte;
        return true;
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
