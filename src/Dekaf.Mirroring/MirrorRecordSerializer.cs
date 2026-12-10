using System.Buffers.Binary;
using System.Text;

namespace Dekaf.Mirroring;

/// <summary>
/// Reads and writes the records of MirrorMaker 2's offset-syncs and checkpoints topics.
/// </summary>
/// <remarks>
/// MirrorMaker 2 writes these records with Kafka's protocol types: big-endian integers and strings
/// with a 16-bit length prefix. A checkpoint value starts with a 16-bit format version; version 0
/// is the only one MirrorMaker 2 defines. Writing is for tests and tools; MirrorMaker 2 owns these
/// topics in production.
/// </remarks>
public static class MirrorRecordSerializer
{
    private const short CheckpointVersion = 0;

    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads an offset-syncs record.
    /// </summary>
    /// <exception cref="MirrorRecordFormatException">The key or value is not an offset sync.</exception>
    public static MirrorOffsetSync DeserializeOffsetSync(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var keyReader = new Reader(key, "offset sync key");
        string topic = keyReader.ReadString();
        int partition = keyReader.ReadInt32();

        var valueReader = new Reader(value, "offset sync value");
        long upstreamOffset = valueReader.ReadInt64();
        long downstreamOffset = valueReader.ReadInt64();

        return new MirrorOffsetSync(new TopicPartition(topic, partition), upstreamOffset, downstreamOffset);
    }

    /// <summary>
    /// Reads a checkpoints record.
    /// </summary>
    /// <exception cref="MirrorRecordFormatException">
    /// The key or value is not a checkpoint, or the value has a format version other than 0.
    /// </exception>
    public static MirrorCheckpoint DeserializeCheckpoint(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value)
    {
        var keyReader = new Reader(key, "checkpoint key");
        string group = keyReader.ReadString();
        string topic = keyReader.ReadString();
        int partition = keyReader.ReadInt32();

        var valueReader = new Reader(value, "checkpoint value");
        short version = valueReader.ReadInt16();
        if (version != CheckpointVersion)
        {
            throw new MirrorRecordFormatException(
                $"Checkpoint value has format version {version}; only version {CheckpointVersion} is supported.");
        }

        long upstreamOffset = valueReader.ReadInt64();
        long downstreamOffset = valueReader.ReadInt64();
        string metadata = valueReader.ReadString();

        return new MirrorCheckpoint(group, new TopicPartition(topic, partition), upstreamOffset, downstreamOffset, metadata);
    }

    /// <summary>
    /// Writes the key of an offset-syncs record.
    /// </summary>
    public static byte[] SerializeOffsetSyncKey(MirrorOffsetSync offsetSync)
    {
        var writer = new Writer(StringSize(offsetSync.SourcePartition.Topic) + sizeof(int));
        writer.WriteString(offsetSync.SourcePartition.Topic);
        writer.WriteInt32(offsetSync.SourcePartition.Partition);
        return writer.ToArray();
    }

    /// <summary>
    /// Writes the value of an offset-syncs record.
    /// </summary>
    public static byte[] SerializeOffsetSyncValue(MirrorOffsetSync offsetSync)
    {
        var writer = new Writer(sizeof(long) * 2);
        writer.WriteInt64(offsetSync.UpstreamOffset);
        writer.WriteInt64(offsetSync.DownstreamOffset);
        return writer.ToArray();
    }

    /// <summary>
    /// Writes the key of a checkpoints record.
    /// </summary>
    public static byte[] SerializeCheckpointKey(MirrorCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        var writer = new Writer(
            StringSize(checkpoint.ConsumerGroupId) + StringSize(checkpoint.Partition.Topic) + sizeof(int));
        writer.WriteString(checkpoint.ConsumerGroupId);
        writer.WriteString(checkpoint.Partition.Topic);
        writer.WriteInt32(checkpoint.Partition.Partition);
        return writer.ToArray();
    }

    /// <summary>
    /// Writes the value of a checkpoints record in format version 0.
    /// </summary>
    public static byte[] SerializeCheckpointValue(MirrorCheckpoint checkpoint)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);

        var writer = new Writer(sizeof(short) + sizeof(long) * 2 + StringSize(checkpoint.Metadata));
        writer.WriteInt16(CheckpointVersion);
        writer.WriteInt64(checkpoint.UpstreamOffset);
        writer.WriteInt64(checkpoint.DownstreamOffset);
        writer.WriteString(checkpoint.Metadata);
        return writer.ToArray();
    }

    private static int StringSize(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        int byteCount = s_utf8.GetByteCount(value);
        if (byteCount > short.MaxValue)
        {
            throw new ArgumentException(
                $"A string of {byteCount} UTF-8 bytes is longer than the {short.MaxValue} bytes the format allows.",
                nameof(value));
        }

        return sizeof(short) + byteCount;
    }

    private ref struct Reader
    {
        private readonly ReadOnlySpan<byte> _buffer;
        private readonly string _description;
        private int _position;

        public Reader(ReadOnlySpan<byte> buffer, string description)
        {
            _buffer = buffer;
            _description = description;
            _position = 0;
        }

        public short ReadInt16()
        {
            return BinaryPrimitives.ReadInt16BigEndian(Take(sizeof(short)));
        }

        public int ReadInt32()
        {
            return BinaryPrimitives.ReadInt32BigEndian(Take(sizeof(int)));
        }

        public long ReadInt64()
        {
            return BinaryPrimitives.ReadInt64BigEndian(Take(sizeof(long)));
        }

        public string ReadString()
        {
            short length = ReadInt16();
            if (length < 0)
            {
                throw new MirrorRecordFormatException($"The {_description} has a string with negative length {length}.");
            }

            ReadOnlySpan<byte> bytes = Take(length);
            try
            {
                return s_utf8.GetString(bytes);
            }
            catch (DecoderFallbackException exception)
            {
                throw new MirrorRecordFormatException($"The {_description} has a string that is not valid UTF-8.", exception);
            }
        }

        private ReadOnlySpan<byte> Take(int count)
        {
            if (_buffer.Length - _position < count)
            {
                throw new MirrorRecordFormatException(
                    $"The {_description} ends after {_buffer.Length} bytes; {_position + count} bytes are needed.");
            }

            ReadOnlySpan<byte> slice = _buffer.Slice(_position, count);
            _position += count;
            return slice;
        }
    }

    private ref struct Writer
    {
        private readonly byte[] _buffer;
        private int _position;

        public Writer(int size)
        {
            _buffer = new byte[size];
            _position = 0;
        }

        public void WriteInt16(short value)
        {
            BinaryPrimitives.WriteInt16BigEndian(_buffer.AsSpan(_position), value);
            _position += sizeof(short);
        }

        public void WriteInt32(int value)
        {
            BinaryPrimitives.WriteInt32BigEndian(_buffer.AsSpan(_position), value);
            _position += sizeof(int);
        }

        public void WriteInt64(long value)
        {
            BinaryPrimitives.WriteInt64BigEndian(_buffer.AsSpan(_position), value);
            _position += sizeof(long);
        }

        public void WriteString(string value)
        {
            int byteCount = s_utf8.GetBytes(value, _buffer.AsSpan(_position + sizeof(short)));
            WriteInt16((short)byteCount);
            _position += byteCount;
        }

        public readonly byte[] ToArray()
        {
            return _buffer;
        }
    }
}
