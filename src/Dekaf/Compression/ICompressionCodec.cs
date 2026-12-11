using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Dekaf.Protocol.Records;

namespace Dekaf.Compression;

/// <summary>
/// Interface for compression codecs.
/// </summary>
public interface ICompressionCodec
{
    /// <summary>
    /// The compression type.
    /// </summary>
    CompressionType Type
    {
        get;
    }

    /// <summary>
    /// Compresses data.
    /// </summary>
    void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination);

    /// <summary>
    /// Decompresses data.
    /// </summary>
    void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination);
}

/// <summary>
/// A compression codec that supports producer-local integer compression levels.
/// </summary>
public interface ICompressionCodecWithLevel : ICompressionCodec
{
    /// <summary>
    /// Creates a codec of the same compression type with the specified level,
    /// without modifying this codec.
    /// </summary>
    /// <param name="compressionLevel">The codec-specific compression level.</param>
    /// <returns>A codec configured with the specified level.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The level is outside the codec's supported range.</exception>
    ICompressionCodec WithCompressionLevel(int compressionLevel);
}

/// <summary>
/// Registry for compression codecs.
/// </summary>
public sealed class CompressionCodecRegistry
{
    // One slot per protocol-defined CompressionType (None..Brotli), read on every compressed batch
    // without a dictionary probe. The dictionary stays the source of truth for any other value.
    private const int FastSlotCount = (int)CompressionType.Brotli + 1;

    private readonly ConcurrentDictionary<CompressionType, ICompressionCodec> _codecs;
    private readonly ICompressionCodec?[] _fastCodecs = new ICompressionCodec?[FastSlotCount];

    /// <summary>
    /// Sentinel value indicating no compression level is set (<see cref="DefaultCompressionLevel"/> returns null).
    /// </summary>
    private const int NotSet = int.MinValue;

    private int _defaultCompressionLevel = NotSet;

    /// <summary>
    /// Default global registry with built-in codecs.
    /// Used by RecordBatch for compression/decompression when no specific registry is provided.
    /// <para/>
    /// <b>Warning:</b> This is a process-global singleton. Codec registrations and configuration
    /// changes affect all clients in the same process. If multiple clients need different codec
    /// configurations, create separate <see cref="CompressionCodecRegistry"/> instances instead.
    /// </summary>
    public static CompressionCodecRegistry Default
    {
        get;
    } = new();

    /// <summary>
    /// Default compression level hint for codec registration.
    /// When set, codec extension methods (AddLz4, AddZstd, etc.) can use this level
    /// as a fallback when no explicit level is provided.
    /// Null means use each codec's built-in default.
    /// This property is thread-safe via <see cref="Volatile"/> reads/writes.
    /// </summary>
    public int? DefaultCompressionLevel
    {
        get
        {
            int value = Volatile.Read(ref _defaultCompressionLevel);
            return value == NotSet ? null : value;
        }
        set
        {
            Volatile.Write(ref _defaultCompressionLevel, value ?? NotSet);
        }
    }

    /// <summary>
    /// Creates a registry with built-in codecs.
    /// </summary>
    public CompressionCodecRegistry()
    {
        _codecs = new ConcurrentDictionary<CompressionType, ICompressionCodec>();
        Register(new NoneCompressionCodec());
        Register(new GzipCompressionCodec());
    }

    private CompressionCodecRegistry(CompressionCodecRegistry source)
    {
        _codecs = new ConcurrentDictionary<CompressionType, ICompressionCodec>(source._codecs);
        foreach (KeyValuePair<CompressionType, ICompressionCodec> entry in _codecs)
        {
            if ((uint)entry.Key < FastSlotCount)
            {
                _fastCodecs[(int)entry.Key] = entry.Value;
            }
        }

        DefaultCompressionLevel = source.DefaultCompressionLevel;
    }

    internal CompressionCodecRegistry WithCompressionLevel(CompressionType type, int compressionLevel)
    {
        if (GetCodec(type) is not ICompressionCodecWithLevel configurableCodec)
        {
            return this; // Codecs such as Snappy have no configurable level.
        }

        // Validate and create the codec before taking a snapshot. All of this work
        // happens once per producer, never while compressing a batch.
        ICompressionCodec codec = configurableCodec.WithCompressionLevel(compressionLevel);
        var registry = new CompressionCodecRegistry(this);
        registry.Register(codec);
        return registry;
    }

    /// <summary>
    /// Registers a codec.
    /// </summary>
    public void Register(ICompressionCodec codec)
    {
        CompressionType type = codec.Type;

        // Serialize writers so the slot and the dictionary always name the same codec.
        lock (_fastCodecs)
        {
            _codecs[type] = codec;
            if ((uint)type < FastSlotCount)
            {
                Volatile.Write(ref _fastCodecs[(int)type], codec);
            }
        }
    }

    /// <summary>
    /// Removes the codec for <paramref name="type"/>. Tests use it to simulate a missing codec package.
    /// </summary>
    internal bool TryUnregister(CompressionType type, [NotNullWhen(true)] out ICompressionCodec? removed)
    {
        lock (_fastCodecs)
        {
            if (!_codecs.TryRemove(type, out removed))
            {
                return false;
            }

            if ((uint)type < FastSlotCount)
            {
                Volatile.Write(ref _fastCodecs[(int)type], null);
            }

            return true;
        }
    }

    /// <summary>
    /// Gets a codec for the specified compression type.
    /// </summary>
    public ICompressionCodec GetCodec(CompressionType type)
    {
        if (TryGetCodec(type, out ICompressionCodec? codec))
        {
            return codec;
        }

        if (CompressionCodecNotRegisteredException.IsOptionalCodec(type))
        {
            throw new CompressionCodecNotRegisteredException(type);
        }

        throw new NotSupportedException($"Compression type {type} is not supported. Please register the appropriate codec.");
    }

    /// <summary>
    /// As <see cref="GetCodec"/>, for a fetched record batch: a missing optional codec's exception carries
    /// the batch's <paramref name="baseOffset"/>, so the consumer can raise it at the batch's own offset.
    /// </summary>
    internal ICompressionCodec GetCodecForBatch(CompressionType type, long baseOffset)
    {
        if (TryGetCodec(type, out ICompressionCodec? codec))
        {
            return codec;
        }

        if (CompressionCodecNotRegisteredException.IsOptionalCodec(type))
        {
            throw new CompressionCodecNotRegisteredException(type, baseOffset);
        }

        return GetCodec(type);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCodec(CompressionType type, [NotNullWhen(true)] out ICompressionCodec? codec)
    {
        if ((uint)type < FastSlotCount)
        {
            codec = Volatile.Read(ref _fastCodecs[(int)type]);
            return codec is not null;
        }

        return _codecs.TryGetValue(type, out codec);
    }

    /// <summary>
    /// Checks if a codec is registered.
    /// </summary>
    public bool IsSupported(CompressionType type)
    {
        return _codecs.ContainsKey(type);
    }
}
