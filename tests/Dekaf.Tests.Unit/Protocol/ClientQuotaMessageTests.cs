using System.Buffers;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Protocol;

public sealed class ClientQuotaMessageTests
{
    [Test]
    public async Task DescribeClientQuotasRequest_HasCorrectApiMetadata()
    {
        await Assert.That(DescribeClientQuotasRequest.ApiKey).IsEqualTo(ApiKey.DescribeClientQuotas);
        await Assert.That(DescribeClientQuotasRequest.IsFlexibleVersion(0)).IsFalse();
        await Assert.That(DescribeClientQuotasRequest.IsFlexibleVersion(1)).IsTrue();
        await Assert.That(DescribeClientQuotasRequest.GetRequestHeaderVersion(0)).IsEqualTo((short)1);
        await Assert.That(DescribeClientQuotasRequest.GetRequestHeaderVersion(1)).IsEqualTo((short)2);
        await Assert.That(DescribeClientQuotasRequest.GetResponseHeaderVersion(0)).IsEqualTo((short)0);
        await Assert.That(DescribeClientQuotasRequest.GetResponseHeaderVersion(1)).IsEqualTo((short)1);
    }

    [Test]
    public async Task DescribeClientQuotasRequest_V0_Legacy_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        var request = new DescribeClientQuotasRequest
        {
            Components =
            [
                new DescribeClientQuotasRequestComponent
                {
                    EntityType = "user",
                    MatchType = 0,
                    Match = "alice"
                }
            ],
            Strict = true
        };

        request.Write(ref writer, version: 0);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int componentCount = reader.ReadInt32();
        string? entityType = reader.ReadString();
        sbyte matchType = reader.ReadInt8();
        string? match = reader.ReadString();
        bool strict = reader.ReadBoolean();

        await Assert.That(componentCount).IsEqualTo(1);
        await Assert.That(entityType).IsEqualTo("user");
        await Assert.That(matchType).IsEqualTo((sbyte)0);
        await Assert.That(match).IsEqualTo("alice");
        await Assert.That(strict).IsTrue();
    }

    [Test]
    public async Task DescribeClientQuotasRequest_V1_Flexible_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        var request = new DescribeClientQuotasRequest
        {
            Components =
            [
                new DescribeClientQuotasRequestComponent
                {
                    EntityType = "client-id",
                    MatchType = 2,
                    Match = null
                }
            ],
            Strict = false
        };

        request.Write(ref writer, version: 1);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int componentCount = reader.ReadUnsignedVarInt() - 1;
        string? entityType = reader.ReadCompactString();
        sbyte matchType = reader.ReadInt8();
        string? match = reader.ReadCompactString();
        reader.SkipTaggedFields();
        bool strict = reader.ReadBoolean();
        reader.SkipTaggedFields();

        await Assert.That(componentCount).IsEqualTo(1);
        await Assert.That(entityType).IsEqualTo("client-id");
        await Assert.That(matchType).IsEqualTo((sbyte)2);
        await Assert.That(match).IsNull();
        await Assert.That(strict).IsFalse();
    }

    [Test]
    public async Task DescribeClientQuotasResponse_V0_Legacy_CanBeParsed()
    {
        byte[] data = BuildDescribeResponse(version: 0);
        var reader = new KafkaProtocolReader(data);

        var response = (DescribeClientQuotasResponse)DescribeClientQuotasResponse.Read(ref reader, version: 0);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(25);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.ErrorMessage).IsNull();
        await Assert.That(response.Entries).IsNotNull();
        await Assert.That(response.Entries!.Count).IsEqualTo(1);
        await Assert.That(response.Entries[0].Entity.Count).IsEqualTo(2);
        await Assert.That(response.Entries[0].Entity[0].EntityType).IsEqualTo("user");
        await Assert.That(response.Entries[0].Entity[0].EntityName).IsEqualTo("alice");
        await Assert.That(response.Entries[0].Entity[1].EntityName).IsNull();
        await Assert.That(response.Entries[0].Values[0].Key).IsEqualTo("consumer_byte_rate");
        await Assert.That(response.Entries[0].Values[0].Value).IsEqualTo(1024.5);
    }

    [Test]
    public async Task DescribeClientQuotasResponse_V1_Flexible_CanBeParsed()
    {
        byte[] data = BuildDescribeResponse(version: 1);
        var reader = new KafkaProtocolReader(data);

        var response = (DescribeClientQuotasResponse)DescribeClientQuotasResponse.Read(ref reader, version: 1);

        await Assert.That(response.Entries).IsNotNull();
        await Assert.That(response.Entries!.Count).IsEqualTo(1);
        await Assert.That(response.Entries[0].Entity[1].EntityType).IsEqualTo("client-id");
        await Assert.That(response.Entries[0].Values[0].Value).IsEqualTo(1024.5);
    }

    [Test]
    public async Task DescribeClientQuotasResponse_NullEntries_CanBeParsed()
    {
        byte[] data = BuildDescribeResponse(version: 0, entriesNull: true);
        var reader = new KafkaProtocolReader(data);

        var response = (DescribeClientQuotasResponse)DescribeClientQuotasResponse.Read(ref reader, version: 0);

        await Assert.That(response.Entries).IsNull();
    }

    [Test]
    public async Task AlterClientQuotasRequest_HasCorrectApiMetadata()
    {
        await Assert.That(AlterClientQuotasRequest.ApiKey).IsEqualTo(ApiKey.AlterClientQuotas);
        await Assert.That(AlterClientQuotasRequest.IsFlexibleVersion(0)).IsFalse();
        await Assert.That(AlterClientQuotasRequest.IsFlexibleVersion(1)).IsTrue();
        await Assert.That(AlterClientQuotasRequest.GetRequestHeaderVersion(0)).IsEqualTo((short)1);
        await Assert.That(AlterClientQuotasRequest.GetRequestHeaderVersion(1)).IsEqualTo((short)2);
        await Assert.That(AlterClientQuotasRequest.GetResponseHeaderVersion(0)).IsEqualTo((short)0);
        await Assert.That(AlterClientQuotasRequest.GetResponseHeaderVersion(1)).IsEqualTo((short)1);
    }

    [Test]
    public async Task AlterClientQuotasRequest_V0_Legacy_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        AlterClientQuotasRequest request = CreateAlterRequest(validateOnly: true);

        request.Write(ref writer, version: 0);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int entryCount = reader.ReadInt32();
        int entityCount = reader.ReadInt32();
        string? entityType = reader.ReadString();
        string? entityName = reader.ReadString();
        int opCount = reader.ReadInt32();
        string? key = reader.ReadString();
        double value = reader.ReadFloat64();
        bool remove = reader.ReadBoolean();
        bool validateOnly = reader.ReadBoolean();

        await Assert.That(entryCount).IsEqualTo(1);
        await Assert.That(entityCount).IsEqualTo(1);
        await Assert.That(entityType).IsEqualTo("user");
        await Assert.That(entityName).IsEqualTo("alice");
        await Assert.That(opCount).IsEqualTo(1);
        await Assert.That(key).IsEqualTo("consumer_byte_rate");
        await Assert.That(value).IsEqualTo(2048.25);
        await Assert.That(remove).IsFalse();
        await Assert.That(validateOnly).IsTrue();
    }

    [Test]
    public async Task AlterClientQuotasRequest_V1_Flexible_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);
        AlterClientQuotasRequest request = CreateAlterRequest(validateOnly: false);

        request.Write(ref writer, version: 1);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        int entryCount = reader.ReadUnsignedVarInt() - 1;
        int entityCount = reader.ReadUnsignedVarInt() - 1;
        string? entityType = reader.ReadCompactString();
        string? entityName = reader.ReadCompactString();
        reader.SkipTaggedFields();
        int opCount = reader.ReadUnsignedVarInt() - 1;
        string? key = reader.ReadCompactString();
        double value = reader.ReadFloat64();
        bool remove = reader.ReadBoolean();
        reader.SkipTaggedFields();
        reader.SkipTaggedFields();
        bool validateOnly = reader.ReadBoolean();
        reader.SkipTaggedFields();

        await Assert.That(entryCount).IsEqualTo(1);
        await Assert.That(entityCount).IsEqualTo(1);
        await Assert.That(entityType).IsEqualTo("user");
        await Assert.That(entityName).IsEqualTo("alice");
        await Assert.That(opCount).IsEqualTo(1);
        await Assert.That(key).IsEqualTo("consumer_byte_rate");
        await Assert.That(value).IsEqualTo(2048.25);
        await Assert.That(remove).IsFalse();
        await Assert.That(validateOnly).IsFalse();
    }

    [Test]
    public async Task AlterClientQuotasResponse_V0_Legacy_CanBeParsed()
    {
        byte[] data = BuildAlterResponse(version: 0);
        var reader = new KafkaProtocolReader(data);

        var response = (AlterClientQuotasResponse)AlterClientQuotasResponse.Read(ref reader, version: 0);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(12);
        await Assert.That(response.Entries.Count).IsEqualTo(1);
        await Assert.That(response.Entries[0].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.Entries[0].ErrorMessage).IsNull();
        await Assert.That(response.Entries[0].Entity[0].EntityType).IsEqualTo("user");
        await Assert.That(response.Entries[0].Entity[0].EntityName).IsEqualTo("alice");
    }

    [Test]
    public async Task AlterClientQuotasResponse_V1_Flexible_CanBeParsed()
    {
        byte[] data = BuildAlterResponse(version: 1);
        var reader = new KafkaProtocolReader(data);

        var response = (AlterClientQuotasResponse)AlterClientQuotasResponse.Read(ref reader, version: 1);

        await Assert.That(response.Entries.Count).IsEqualTo(1);
        await Assert.That(response.Entries[0].Entity[0].EntityType).IsEqualTo("user");
    }

    private static AlterClientQuotasRequest CreateAlterRequest(bool validateOnly)
    {
        return new()
        {
            Entries =
            [
                new AlterClientQuotasRequestEntry
                {
                    Entity =
                    [
                        new AlterClientQuotasEntityData
                        {
                            EntityType = "user",
                            EntityName = "alice"
                        }
                    ],
                    Ops =
                    [
                        new AlterClientQuotasOpData
                        {
                            Key = "consumer_byte_rate",
                            Value = 2048.25,
                            Remove = false
                        }
                    ]
                }
            ],
            ValidateOnly = validateOnly
        };
    }

    private static byte[] BuildDescribeResponse(short version, bool entriesNull = false)
    {
        bool flexible = version >= 1;
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(25);
        writer.WriteInt16((short)ErrorCode.None);
        WriteNullableString(ref writer, null, flexible);

        if (entriesNull)
        {
            if (flexible)
            {
                writer.WriteUnsignedVarInt(0);
            }
            else
            {
                writer.WriteInt32(-1);
            }
        }
        else
        {
            WriteArrayLength(ref writer, 1, flexible);
            WriteDescribeEntry(ref writer, flexible);
        }

        if (flexible)
        {
            writer.WriteEmptyTaggedFields();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static byte[] BuildAlterResponse(short version)
    {
        bool flexible = version >= 1;
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(12);
        WriteArrayLength(ref writer, 1, flexible);
        writer.WriteInt16((short)ErrorCode.None);
        WriteNullableString(ref writer, null, flexible);
        WriteArrayLength(ref writer, 1, flexible);
        WriteNullableString(ref writer, "user", flexible);
        WriteNullableString(ref writer, "alice", flexible);

        if (flexible)
        {
            writer.WriteEmptyTaggedFields();
            writer.WriteEmptyTaggedFields();
            writer.WriteEmptyTaggedFields();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static void WriteDescribeEntry(ref KafkaProtocolWriter writer, bool flexible)
    {
        WriteArrayLength(ref writer, 2, flexible);
        WriteNullableString(ref writer, "user", flexible);
        WriteNullableString(ref writer, "alice", flexible);
        if (flexible)
        {
            writer.WriteEmptyTaggedFields();
        }

        WriteNullableString(ref writer, "client-id", flexible);
        WriteNullableString(ref writer, null, flexible);
        if (flexible)
        {
            writer.WriteEmptyTaggedFields();
        }

        WriteArrayLength(ref writer, 1, flexible);
        WriteNullableString(ref writer, "consumer_byte_rate", flexible);
        writer.WriteFloat64(1024.5);
        if (flexible)
        {
            writer.WriteEmptyTaggedFields();
            writer.WriteEmptyTaggedFields();
        }
    }

    private static void WriteArrayLength(ref KafkaProtocolWriter writer, int length, bool flexible)
    {
        if (flexible)
        {
            writer.WriteUnsignedVarInt(length + 1);
        }
        else
        {
            writer.WriteInt32(length);
        }
    }

    private static void WriteNullableString(ref KafkaProtocolWriter writer, string? value, bool flexible)
    {
        if (flexible)
        {
            writer.WriteCompactNullableString(value);
        }
        else
        {
            writer.WriteString(value);
        }
    }
}
