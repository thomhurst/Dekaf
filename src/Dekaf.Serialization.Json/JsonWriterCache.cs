using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Dekaf.Serialization;

/// <summary>
/// Thread-confined writers configured from their serializer options.
/// </summary>
internal sealed class JsonWriterCache
{
    // Only used as a Reset target; serialization never writes to this buffer.
    private static readonly ArrayBufferWriter<byte> s_detachedBuffer = new();

    private ConditionalWeakTable<JsonSerializerOptions, Utf8JsonWriter>? _writers;
    private JsonSerializerOptions? _lastOptions;
    private Utf8JsonWriter? _lastWriter;
    private JsonSerializerOptions? _previousOptions;
    private Utf8JsonWriter? _previousWriter;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Utf8JsonWriter GetWriter(IBufferWriter<byte> buffer, JsonSerializerOptions options)
    {
        Utf8JsonWriter? writer = _lastWriter;
        if (writer is not null && ReferenceEquals(_lastOptions, options) && options.IsReadOnly)
        {
            writer.Reset(buffer);
            return writer;
        }

        if (_previousWriter is { } previousWriter && ReferenceEquals(_previousOptions, options) && options.IsReadOnly)
        {
            writer?.Reset(s_detachedBuffer);
            _previousOptions = _lastOptions;
            _previousWriter = writer;
            _lastOptions = options;
            _lastWriter = previousWriter;
            previousWriter.Reset(buffer);
            return previousWriter;
        }

        return GetConfiguredWriter(buffer, options);
    }

    private Utf8JsonWriter GetConfiguredWriter(IBufferWriter<byte> buffer, JsonSerializerOptions options)
    {
        // Inactive cached writers must not retain an old scratch array or buffer.
        _lastWriter?.Reset(s_detachedBuffer);

        // Options can still change before System.Text.Json first uses them. Only immutable
        // configurations enter the weak cache; the last writer becomes reusable once frozen.
        Utf8JsonWriter writer;
        if (options.IsReadOnly)
        {
            ConditionalWeakTable<JsonSerializerOptions, Utf8JsonWriter> writers = _writers ??= new();
            if (!writers.TryGetValue(options, out writer!))
            {
                writer = CreateWriter(options);
                writers.Add(options, writer);
            }
        }
        else
        {
            writer = CreateWriter(options);
        }
        // Keep two direct entries for interleaved serializers. Other configurations remain
        // weakly cached, so the number of strongly retained options stays bounded.
        _previousOptions = _lastOptions;
        _previousWriter = _lastWriter;
        _lastOptions = options;
        _lastWriter = writer;
        writer.Reset(buffer);
        return writer;
    }

    public void DiscardCurrent()
    {
        _lastWriter?.Reset(s_detachedBuffer);
        if (_lastOptions is not null)
        {
            _writers?.Remove(_lastOptions);
        }

        _lastOptions = null;
        _lastWriter = null;
    }

    private static Utf8JsonWriter CreateWriter(JsonSerializerOptions options)
    {
        var writerOptions = new JsonWriterOptions
        {
            Encoder = options.Encoder,
            Indented = options.WriteIndented,
            MaxDepth = options.MaxDepth == 0 ? 64 : options.MaxDepth,
            IndentCharacter = options.IndentCharacter,
            IndentSize = options.IndentSize,
            NewLine = options.NewLine,
        };
        return new Utf8JsonWriter(s_detachedBuffer, writerOptions);
    }
}
