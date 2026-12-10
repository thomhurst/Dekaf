using Dekaf.Protocol.Records;

namespace Dekaf.Compression;

/// <summary>
/// Thrown when data uses an optional compression codec (Snappy, LZ4, Zstd or Brotli) whose package
/// is not registered. It derives from <see cref="NotSupportedException"/>, which
/// <see cref="CompressionCodecRegistry.GetCodec"/> has always thrown for a missing codec.
/// </summary>
internal sealed class CompressionCodecNotRegisteredException : NotSupportedException
{
    public CompressionCodecNotRegisteredException(CompressionType type, long baseOffset = -1)
        : base($"No {type} compression codec is registered. {GetRegistrationHint(type)}")
    {
        Type = type;
        BaseOffset = baseOffset;
    }

    public CompressionType Type
    {
        get;
    }

    /// <summary>
    /// The first offset of the fetched record batch that uses the codec, or -1 when the codec was not
    /// looked up for a fetched batch.
    /// </summary>
    public long BaseOffset
    {
        get;
    }

    /// <summary>
    /// Whether <paramref name="type"/> is a codec that ships in its own package.
    /// </summary>
    public static bool IsOptionalCodec(CompressionType type)
    {
        return type is CompressionType.Snappy or CompressionType.Lz4 or CompressionType.Zstd or CompressionType.Brotli;
    }

    public static string GetRegistrationHint(CompressionType type)
    {
        return $"Add the Dekaf.Compression.{type} package and call CompressionCodecRegistry.Default.Add{type}() before creating clients.";
    }
}
