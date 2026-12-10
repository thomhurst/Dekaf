using System.Buffers;
using ProtoBuf.Meta;

namespace Dekaf.SchemaRegistry.ProtobufNet;

/// <summary>
/// The Schema Registry view of one protobuf-net contract type: the generated <c>.proto</c> schema,
/// the fully-qualified message name, and the encoded Confluent message-index array.
/// </summary>
/// <remarks>
/// Built once per serializer. protobuf-net emits every contract as a top-level message, so the
/// message-index path always has a single element. For a <c>[ProtoInclude]</c> subtype it names the
/// hierarchy's root message, which is the message protobuf-net writes.
/// </remarks>
internal sealed class ProtobufNetContract
{
    private ProtobufNetContract(Schema schema, string fullName, byte[] messageIndexes)
    {
        Schema = schema;
        FullName = fullName;
        MessageIndexes = messageIndexes;
    }

    internal Schema Schema
    {
        get;
    }

    internal string FullName
    {
        get;
    }

    internal byte[] MessageIndexes
    {
        get;
    }

    internal static ProtobufNetContract Create(Type type, RuntimeTypeModel model, ProtoSyntax syntax)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(model);

        string schemaString = model.GetSchema(new SchemaGenerationOptions
        {
            Types = { type },
            Syntax = syntax
        });
        // protobuf-net writes a [ProtoInclude] subtype inside its root base message, so the payload's
        // message, and the name subject strategies receive, is the hierarchy's root.
        MetaType root = model[type];
        while (root.BaseType is { } baseType)
        {
            root = baseType;
        }

        string messageName = root.GetSchemaTypeName();

        string? package = null;
        int messageIndex = -1;
        int topLevelMessages = 0;
        foreach (ReadOnlySpan<char> rawLine in schemaString.AsSpan().EnumerateLines())
        {
            // protobuf-net writes top-level declarations without indentation.
            if (rawLine.StartsWith("package ", StringComparison.Ordinal))
            {
                package = rawLine["package ".Length..].TrimEnd().TrimEnd(';').Trim().ToString();
            }
            else if (rawLine.StartsWith("import ", StringComparison.Ordinal))
            {
                ValidateImport(type, rawLine);
            }
            else if (rawLine.StartsWith("message ", StringComparison.Ordinal))
            {
                ReadOnlySpan<char> name = rawLine["message ".Length..];
                int end = name.IndexOfAny(' ', '{');
                if (end >= 0)
                {
                    name = name[..end];
                }

                if (name.SequenceEqual(messageName))
                {
                    messageIndex = topLevelMessages;
                }

                topLevelMessages++;
            }
        }

        if (messageIndex < 0)
        {
            throw new InvalidOperationException(
                $"protobuf-net did not generate a top-level message named '{messageName}' for {type}.");
        }

        string fullName = string.IsNullOrEmpty(package) ? messageName : package + "." + messageName;
        var schema = new Schema
        {
            SchemaType = SchemaType.Protobuf,
            SchemaString = schemaString
        };

        return new ProtobufNetContract(schema, fullName, EncodeMessageIndexes(messageIndex));
    }

    /// <summary>
    /// Encodes a single-element Confluent message-index path. The path <c>[0]</c> uses the
    /// one-byte <c>0</c> shorthand; otherwise the array length and each index are zig-zag varints.
    /// </summary>
    internal static byte[] EncodeMessageIndexes(int messageIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(messageIndex);
        if (messageIndex == 0)
        {
            return [0];
        }

        var buffer = new ArrayBufferWriter<byte>(6);
        WriteZigZagVarint(buffer, 1);
        WriteZigZagVarint(buffer, messageIndex);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// Returns the number of bytes the Confluent message-index array occupies at the start of
    /// <paramref name="payload" />.
    /// </summary>
    internal static int ReadMessageIndexesLength(ReadOnlySpan<byte> payload)
    {
        int offset = 0;
        int count = ReadZigZagVarint(payload, ref offset);
        if (count < 0)
        {
            throw new InvalidDataException("Protobuf message-index array length cannot be negative.");
        }

        if (count > payload.Length - offset)
        {
            throw new InvalidDataException(
                $"Protobuf message-index array declares {count} entries but only {payload.Length - offset} bytes remain.");
        }

        for (int i = 0; i < count; i++)
        {
            if (ReadZigZagVarint(payload, ref offset) < 0)
            {
                throw new InvalidDataException("Protobuf message index cannot be negative.");
            }
        }

        return offset;
    }

    private static void ValidateImport(Type type, ReadOnlySpan<char> line)
    {
        int start = line.IndexOf('"');
        int end = start < 0 ? -1 : line[(start + 1)..].IndexOf('"');
        string import = start < 0 || end < 0
            ? line.ToString()
            : line.Slice(start + 1, end).ToString();
        if (IsSchemaRegistryBuiltIn(import))
        {
            return;
        }

        throw new NotSupportedException(
            $"The protobuf-net schema for {type} imports '{import}', which Schema Registry does not provide. " +
            "Use types that map to google/protobuf well-known types instead, for example by applying " +
            "[CompatibilityLevel(CompatibilityLevel.Level300)] so DateTime and TimeSpan map to Timestamp and Duration.");
    }

    // Keep aligned with the Google.Protobuf serializer's known-dependency set, which mirrors
    // Schema Registry's ProtobufSchema.KNOWN_DEPENDENCIES.
    private static bool IsSchemaRegistryBuiltIn(string import)
    {
        return import.StartsWith("google/protobuf/", StringComparison.Ordinal)
            || import.StartsWith("google/type/", StringComparison.Ordinal)
            || import is "confluent/meta.proto" or "confluent/type/decimal.proto" or "confluent/type/variant.proto";
    }

    private static void WriteZigZagVarint(IBufferWriter<byte> writer, int value)
    {
        uint encoded = (uint)((value << 1) ^ (value >> 31));
        Span<byte> span = writer.GetSpan(5);
        int written = 0;
        while (encoded >= 0x80)
        {
            span[written++] = (byte)(encoded | 0x80);
            encoded >>= 7;
        }

        span[written++] = (byte)encoded;
        writer.Advance(written);
    }

    private static int ReadZigZagVarint(ReadOnlySpan<byte> payload, ref int offset)
    {
        uint result = 0;
        for (int shift = 0; shift < 35; shift += 7)
        {
            if (offset >= payload.Length)
            {
                throw new InvalidDataException("Protobuf message-index array is truncated.");
            }

            byte current = payload[offset++];
            if (shift == 28 && current > 0x0F)
            {
                // Only the low four bits of the fifth byte fit in 32 bits.
                throw new InvalidDataException("Protobuf message-index varint overflows a 32-bit integer.");
            }

            result |= (uint)(current & 0x7F) << shift;
            if ((current & 0x80) == 0)
            {
                return (int)(result >> 1) ^ -(int)(result & 1);
            }
        }

        throw new InvalidDataException("Protobuf message-index varint is longer than five bytes.");
    }
}
