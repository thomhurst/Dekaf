using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Dekaf.Serialization.Json;

/// <summary>
/// JSON serializer using System.Text.Json.
/// </summary>
/// <typeparam name="T">Type to serialize.</typeparam>
public sealed class JsonSerializer<T> : ISerde<T>
{
    // Keep small scratch buffers warm; return oversized arrays to a shared, GC-trimmed pool.
    private const int MaxRetainedBufferBytes = 1024 * 1024;

    [ThreadStatic]
    private static JsonBufferWriter? s_threadSharedBuffer;

    [ThreadStatic]
    private static JsonWriterCache? s_threadWriterCache;

    [ThreadStatic]
    private static bool s_threadInUse;

    private readonly JsonSerializerOptions? _options;
    private readonly JsonTypeInfo<T>? _typeInfo;

    [RequiresDynamicCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    [RequiresUnreferencedCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    public JsonSerializer(JsonSerializerOptions? options = null)
    {
        _options = options ?? CreateDefaultOptions();
    }

    public JsonSerializer(JsonTypeInfo<T> typeInfo)
    {
        ArgumentNullException.ThrowIfNull(typeInfo);
        _typeInfo = typeInfo;
    }

    private static JsonSerializerOptions CreateDefaultOptions()
    {
        return new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        };
    }

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = JsonSerializerAotMessages.ReflectionBranchJustification)]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = JsonSerializerAotMessages.ReflectionBranchJustification)]
    public void Serialize<TWriter>(T value, ref TWriter destination, SerializationContext context)
        where TWriter : IBufferWriter<byte>
        , allows ref struct
    {
        // Utf8JsonWriter cannot accept the generic TWriter directly because the
        // 'allows ref struct' constraint prevents boxing to IBufferWriter<byte>.
        // A ThreadStatic JsonBufferWriter is used as an intermediate buffer.
        // Ownership includes destination callbacks as well as converters.
        // Synchronous user code can reenter another serializer of the same T.
        bool nested = s_threadInUse;
        JsonBufferWriter sharedBuffer = nested ? new JsonBufferWriter() : s_threadSharedBuffer ??= new JsonBufferWriter();
        JsonWriterCache writerCache = nested ? new JsonWriterCache() : s_threadWriterCache ??= new JsonWriterCache();
        Utf8JsonWriter? jsonWriter = null;
        s_threadInUse = true;

        try
        {
            sharedBuffer.ResetWrittenCount();
            jsonWriter = writerCache.GetWriter(sharedBuffer, _typeInfo?.Options ?? _options!);
            if (_typeInfo is not null)
            {
                System.Text.Json.JsonSerializer.Serialize(jsonWriter, value, _typeInfo);
            }
            else
            {
                System.Text.Json.JsonSerializer.Serialize(jsonWriter, value, _options);
            }

            jsonWriter.Flush();

            ReadOnlySpan<byte> written = sharedBuffer.WrittenSpan;
            Span<byte> span = destination.GetSpan(written.Length);
            written.CopyTo(span);
            destination.Advance(written.Length);
        }
        finally
        {
            s_threadInUse = nested;
            if (nested || sharedBuffer.Capacity > MaxRetainedBufferBytes)
            {
                // Reset also releases the writer's Memory<byte> before the array is returned.
                // Retain cached wrapper objects for sustained large-payload workloads.
                jsonWriter?.Reset(sharedBuffer);
                sharedBuffer.ReleaseBuffer();
            }
        }
    }

    /// <summary>
    /// Capacity of the scratch buffer retained on the current thread, or 0 when none is cached.
    /// </summary>
    internal static int RetainedBufferCapacity => s_threadSharedBuffer?.Capacity ?? 0;

    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = JsonSerializerAotMessages.ReflectionBranchJustification)]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = JsonSerializerAotMessages.ReflectionBranchJustification)]
    public T Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
    {
        // Tombstones (null values) arrive as empty data with IsNull set; they are not JSON.
        if (context.IsNull)
        {
            return default!;
        }

        return _typeInfo is not null
            ? System.Text.Json.JsonSerializer.Deserialize(data.Span, _typeInfo)!
            : System.Text.Json.JsonSerializer.Deserialize<T>(data.Span, _options)!;
    }
}

/// <summary>
/// Extension methods for using JSON serialization.
/// </summary>
public static class JsonSerializerExtensions
{
    /// <summary>
    /// Configures the producer to use JSON serialization for values.
    /// </summary>
    [RequiresDynamicCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    [RequiresUnreferencedCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    public static ProducerBuilder<TKey, TValue> UseJsonSerializer<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        JsonSerializerOptions? options = null)
    {
        return builder.WithValueSerializer(new JsonSerializer<TValue>(options));
    }

    /// <summary>
    /// Configures the producer to use NativeAOT-safe JSON serialization for values.
    /// </summary>
    public static ProducerBuilder<TKey, TValue> UseJsonSerializer<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        JsonTypeInfo<TValue> typeInfo)
    {
        return builder.WithValueSerializer(new JsonSerializer<TValue>(typeInfo));
    }

    /// <summary>
    /// Configures the producer to use JSON serialization for keys.
    /// </summary>
    [RequiresDynamicCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    [RequiresUnreferencedCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    public static ProducerBuilder<TKey, TValue> UseJsonKeySerializer<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        JsonSerializerOptions? options = null)
    {
        return builder.WithKeySerializer(new JsonSerializer<TKey>(options));
    }

    /// <summary>
    /// Configures the producer to use NativeAOT-safe JSON serialization for keys.
    /// </summary>
    public static ProducerBuilder<TKey, TValue> UseJsonKeySerializer<TKey, TValue>(
        this ProducerBuilder<TKey, TValue> builder,
        JsonTypeInfo<TKey> typeInfo)
    {
        return builder.WithKeySerializer(new JsonSerializer<TKey>(typeInfo));
    }

    /// <summary>
    /// Configures the consumer to use JSON deserialization for values.
    /// </summary>
    [RequiresDynamicCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    [RequiresUnreferencedCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    public static ConsumerBuilder<TKey, TValue> UseJsonDeserializer<TKey, TValue>(
        this ConsumerBuilder<TKey, TValue> builder,
        JsonSerializerOptions? options = null)
    {
        return builder.WithValueDeserializer(new JsonSerializer<TValue>(options));
    }

    /// <summary>
    /// Configures the consumer to use NativeAOT-safe JSON deserialization for values.
    /// </summary>
    public static ConsumerBuilder<TKey, TValue> UseJsonDeserializer<TKey, TValue>(
        this ConsumerBuilder<TKey, TValue> builder,
        JsonTypeInfo<TValue> typeInfo)
    {
        return builder.WithValueDeserializer(new JsonSerializer<TValue>(typeInfo));
    }

    /// <summary>
    /// Configures the consumer to use JSON deserialization for keys.
    /// </summary>
    [RequiresDynamicCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    [RequiresUnreferencedCode(JsonSerializerAotMessages.ReflectionSerializationMessage)]
    public static ConsumerBuilder<TKey, TValue> UseJsonKeyDeserializer<TKey, TValue>(
        this ConsumerBuilder<TKey, TValue> builder,
        JsonSerializerOptions? options = null)
    {
        return builder.WithKeyDeserializer(new JsonSerializer<TKey>(options));
    }

    /// <summary>
    /// Configures the consumer to use NativeAOT-safe JSON deserialization for keys.
    /// </summary>
    public static ConsumerBuilder<TKey, TValue> UseJsonKeyDeserializer<TKey, TValue>(
        this ConsumerBuilder<TKey, TValue> builder,
        JsonTypeInfo<TKey> typeInfo)
    {
        return builder.WithKeyDeserializer(new JsonSerializer<TKey>(typeInfo));
    }
}

internal static class JsonSerializerAotMessages
{
    public const string ReflectionSerializationMessage =
        "JsonSerializerOptions-based JSON serialization can require runtime reflection. " +
        "Use the JsonTypeInfo<T> overload for NativeAOT-safe serialization.";

    public const string ReflectionBranchJustification =
        "The reflection-based System.Text.Json overload is reachable only from the annotated " +
        "JsonSerializerOptions constructor; JsonTypeInfo construction stays NativeAOT-safe.";
}
