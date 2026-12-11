#if !NETSTANDARD2_0
using System.Buffers;
using System.Diagnostics;

namespace Dekaf.Compression;

/// <summary>
/// A span-based streaming encoder, such as <c>BrotliEncoder</c> or <c>GZipEncoder</c>, behind a struct
/// adapter so <see cref="SpanCompression"/> calls it without boxing or virtual dispatch.
/// </summary>
internal interface ISpanEncoder
{
    OperationStatus Compress(
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesConsumed,
        out int bytesWritten,
        bool isFinalBlock);
}

/// <summary>
/// A span-based streaming decoder, such as <c>BrotliDecoder</c> or <c>GZipDecoder</c>, behind a struct
/// adapter so <see cref="SpanCompression"/> calls it without boxing or virtual dispatch.
/// </summary>
internal interface ISpanDecoder
{
    OperationStatus Decompress(
        ReadOnlySpan<byte> source,
        Span<byte> destination,
        out int bytesConsumed,
        out int bytesWritten);

    /// <summary>
    /// Called when a stream ends before its input does. Returns <see langword="true"/> after preparing to
    /// decode another stream that starts with <paramref name="firstByte"/>, or <see langword="false"/> to
    /// ignore the rest of the input. <paramref name="secondByte"/> is the byte after it, read across
    /// segment boundaries, or -1 when the input ends after <paramref name="firstByte"/>.
    /// </summary>
    bool TryStartNextStream(byte firstByte, int secondByte);
}

/// <summary>
/// Drives span-based encoders and decoders between a <see cref="ReadOnlySequence{T}"/> and an
/// <see cref="IBufferWriter{T}"/>, without a stream wrapper or an intermediate buffer.
/// </summary>
internal static class SpanCompression
{
    // Asked for when the writer's free room is full. A size cap on the writer is enforced by Advance.
    private const int BufferSize = 8192;

    internal static void Compress<TEncoder>(
        ref TEncoder encoder,
        ReadOnlySequence<byte> source,
        IBufferWriter<byte> destination)
        where TEncoder : struct, ISpanEncoder
    {
        // Write into the room the writer already has; grow only when the encoder fills it.
        Span<byte> output = destination.GetSpan();
        int written = 0;

        if (source.IsSingleSegment)
        {
            Encode(ref encoder, source.FirstSpan, isFinalBlock: true, destination, ref output, ref written);
        }
        else
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                Encode(ref encoder, segment.Span, isFinalBlock: false, destination, ref output, ref written);
            }

            Encode(ref encoder, ReadOnlySpan<byte>.Empty, isFinalBlock: true, destination, ref output, ref written);
        }

        destination.Advance(written);
    }

    internal static void Decompress<TDecoder>(
        ref TDecoder decoder,
        ReadOnlySequence<byte> source,
        IBufferWriter<byte> destination,
        string invalidDataMessage)
        where TDecoder : struct, ISpanDecoder
    {
        ReadOnlySequence<byte>.Enumerator segments = source.GetEnumerator();
        ReadOnlySpan<byte> input = source.FirstSpan;
        segments.MoveNext();

        Span<byte> output = destination.GetSpan();
        int written = 0;

        while (true)
        {
            OperationStatus status = decoder.Decompress(
                input,
                output.Slice(written),
                out int consumed,
                out int produced);
            written += produced;
            input = input.Slice(consumed);

            switch (status)
            {
                case OperationStatus.DestinationTooSmall:
                    destination.Advance(written);
                    written = 0;
                    output = destination.GetSpan(BufferSize);
                    break;

                case OperationStatus.NeedMoreData:
                    Debug.Assert(input.IsEmpty, "Decoders buffer partial input internally.");

                    if (TryMoveToNonEmptySegment(ref segments, ref input))
                    {
                        break;
                    }

                    // Input that ends mid-stream yields what was decoded, as the stream decoders did. A
                    // decoder that filled the output can still hold decoded bytes, so drain it first.
                    if (written < output.Length)
                    {
                        destination.Advance(written);
                        return;
                    }

                    destination.Advance(written);
                    written = 0;
                    output = destination.GetSpan(BufferSize);
                    break;

                case OperationStatus.Done:
                    if (!TryMoveToNonEmptySegment(ref segments, ref input) ||
                        !decoder.TryStartNextStream(input[0], PeekSecondByte(segments, input)))
                    {
                        destination.Advance(written);
                        return;
                    }

                    break;

                default:
                    throw new InvalidDataException(invalidDataMessage);
            }
        }
    }

    private static void Encode<TEncoder>(
        ref TEncoder encoder,
        ReadOnlySpan<byte> input,
        bool isFinalBlock,
        IBufferWriter<byte> destination,
        ref Span<byte> output,
        ref int written)
        where TEncoder : struct, ISpanEncoder
    {
        while (true)
        {
            OperationStatus status = encoder.Compress(
                input,
                output.Slice(written),
                out int consumed,
                out int produced,
                isFinalBlock);
            written += produced;
            input = input.Slice(consumed);

            if (status == OperationStatus.Done)
            {
                Debug.Assert(input.IsEmpty, "An encoder reports Done only once it has taken all of its input.");
                return;
            }

            if (status != OperationStatus.DestinationTooSmall)
            {
                throw new InvalidOperationException($"The compression encoder failed with status {status}.");
            }

            destination.Advance(written);
            written = 0;
            output = destination.GetSpan(BufferSize);
        }
    }

    // Reads the byte after input[0] without consuming it; the enumerator is a copy, so the caller's
    // position does not move. Runs once per finished stream, not per segment.
    private static int PeekSecondByte(ReadOnlySequence<byte>.Enumerator segments, ReadOnlySpan<byte> input)
    {
        if (input.Length > 1)
        {
            return input[1];
        }

        while (segments.MoveNext())
        {
            ReadOnlySpan<byte> next = segments.Current.Span;
            if (!next.IsEmpty)
            {
                return next[0];
            }
        }

        return -1;
    }

    private static bool TryMoveToNonEmptySegment(
        ref ReadOnlySequence<byte>.Enumerator segments,
        ref ReadOnlySpan<byte> input)
    {
        while (input.IsEmpty)
        {
            if (!segments.MoveNext())
            {
                return false;
            }

            input = segments.Current.Span;
        }

        return true;
    }
}
#endif
