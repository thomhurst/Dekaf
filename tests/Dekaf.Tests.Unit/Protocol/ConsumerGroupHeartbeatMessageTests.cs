using System.Buffers;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// Tests for ConsumerGroupHeartbeat request and response message encoding/decoding (KIP-848).
/// </summary>
public sealed class ConsumerGroupHeartbeatMessageTests
{
    #region Request Construction

    [Test]
    public async Task Request_CanBeConstructed_WithRequiredFields()
    {
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "my-group",
            MemberId = "",
            MemberEpoch = 0
        };

        await Assert.That(request.GroupId).IsEqualTo("my-group");
        await Assert.That(request.MemberId).IsEqualTo("");
        await Assert.That(request.MemberEpoch).IsEqualTo(0);
    }

    [Test]
    public async Task Request_CanBeConstructed_WithAllFields()
    {
        var topicId = Guid.NewGuid();
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "my-group",
            MemberId = "member-1",
            MemberEpoch = 5,
            InstanceId = "instance-1",
            RackId = "rack-a",
            RebalanceTimeoutMs = 30000,
            SubscribedTopicNames = ["topic-1", "topic-2"],
            ServerAssignor = "uniform",
            TopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = topicId,
                    Partitions = [0, 1, 2]
                }
            ]
        };

        await Assert.That(request.GroupId).IsEqualTo("my-group");
        await Assert.That(request.MemberId).IsEqualTo("member-1");
        await Assert.That(request.MemberEpoch).IsEqualTo(5);
        await Assert.That(request.InstanceId).IsEqualTo("instance-1");
        await Assert.That(request.RackId).IsEqualTo("rack-a");
        await Assert.That(request.RebalanceTimeoutMs).IsEqualTo(30000);
        await Assert.That(request.SubscribedTopicNames!.Count).IsEqualTo(2);
        await Assert.That(request.ServerAssignor).IsEqualTo("uniform");
        await Assert.That(request.TopicPartitions!.Count).IsEqualTo(1);
        await Assert.That(request.TopicPartitions[0].TopicId).IsEqualTo(topicId);
        await Assert.That(request.TopicPartitions[0].Partitions.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Request_NullableFields_DefaultToNull()
    {
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "my-group",
            MemberId = "",
            MemberEpoch = 0
        };

        await Assert.That(request.InstanceId).IsNull();
        await Assert.That(request.RackId).IsNull();
        await Assert.That(request.SubscribedTopicNames).IsNull();
        await Assert.That(request.ServerAssignor).IsNull();
        await Assert.That(request.TopicPartitions).IsNull();
    }

    [Test]
    public async Task Request_RebalanceTimeoutMs_DefaultsToNegativeOne()
    {
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "my-group",
            MemberId = "",
            MemberEpoch = 0
        };

        await Assert.That(request.RebalanceTimeoutMs).IsEqualTo(-1);
    }

    [Test]
    public async Task Request_MemberEpoch_NegativeOne_MeansLeave()
    {
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "my-group",
            MemberId = "member-1",
            MemberEpoch = -1
        };

        await Assert.That(request.MemberEpoch).IsEqualTo(-1);
    }

    #endregion

    #region Request API Metadata

    [Test]
    public async Task Request_ApiKey_IsConsumerGroupHeartbeat()
    {
        await Assert.That(ConsumerGroupHeartbeatRequest.ApiKey).IsEqualTo(ApiKey.ConsumerGroupHeartbeat);
    }

    [Test]
    public async Task Request_LowestSupportedVersion_Is0()
    {
        await Assert.That(ConsumerGroupHeartbeatRequest.LowestSupportedVersion).IsEqualTo((short)0);
    }

    [Test]
    public async Task Request_HighestSupportedVersion_Is1()
    {
        // Kafka 4.4.0 ships v0-1; the KIP-1327 v2 codec stays unnegotiated until a release ships it.
        await Assert.That(ConsumerGroupHeartbeatRequest.HighestSupportedVersion).IsEqualTo((short)1);
    }

    #endregion

    #region Request Encoding

    [Test]
    public async Task Request_Write_JoinGroup_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "test",
            MemberId = "",
            MemberEpoch = 0,
            RebalanceTimeoutMs = 60000,
            SubscribedTopicNames = ["my-topic"],
            ServerAssignor = "uniform"
        };
        request.Write(ref writer, version: 0);

        // Verify the output is non-empty and can be produced without error
        await Assert.That(buffer.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Request_Write_WithNullOptionalFields_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "test",
            MemberId = "",
            MemberEpoch = 0
        };
        request.Write(ref writer, version: 0);

        await Assert.That(buffer.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Request_Write_WithTopicPartitions_EncodesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var topicId = Guid.NewGuid();
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "test",
            MemberId = "member-1",
            MemberEpoch = 3,
            TopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = topicId,
                    Partitions = [0, 1]
                }
            ]
        };
        request.Write(ref writer, version: 0);

        await Assert.That(buffer.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task Request_Write_V1_IncludesSubscribedTopicRegex()
    {
        // v1 adds SubscribedTopicRegex as a positional field.
        // Verify that v1 writes more bytes than v0 for the same request content.
        var request = new ConsumerGroupHeartbeatRequest
        {
            GroupId = "test",
            MemberId = "member-1",
            MemberEpoch = 0,
            SubscribedTopicNames = ["my-topic"]
        };

        var v0Buffer = new ArrayBufferWriter<byte>();
        var v0Writer = new KafkaProtocolWriter(v0Buffer);
        request.Write(ref v0Writer, version: 0);

        var v1Buffer = new ArrayBufferWriter<byte>();
        var v1Writer = new KafkaProtocolWriter(v1Buffer);
        request.Write(ref v1Writer, version: 1);

        // v1 should be larger due to the extra SubscribedTopicRegex field (null → 1 byte varint)
        await Assert.That(v1Buffer.WrittenCount).IsGreaterThan(v0Buffer.WrittenCount);
    }

    #endregion

    #region Response Construction

    [Test]
    public async Task Response_CanBeConstructed_WithRequiredFields()
    {
        var response = new ConsumerGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None
        };

        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.ThrottleTimeMs).IsEqualTo(0);
        await Assert.That(response.MemberEpoch).IsEqualTo(0);
        await Assert.That(response.HeartbeatIntervalMs).IsEqualTo(0);
    }

    [Test]
    public async Task Response_CanBeConstructed_WithAllFields()
    {
        var topicId = Guid.NewGuid();
        var response = new ConsumerGroupHeartbeatResponse
        {
            ThrottleTimeMs = 100,
            ErrorCode = ErrorCode.None,
            ErrorMessage = null,
            MemberId = "member-1",
            MemberEpoch = 5,
            HeartbeatIntervalMs = 5000,
            Assignment = new ConsumerGroupHeartbeatAssignment
            {
                AssignedTopicPartitions =
                [
                    new ConsumerGroupHeartbeatTopicPartitions
                    {
                        TopicId = topicId,
                        Partitions = [0, 1, 2]
                    }
                ],
                PendingTopicPartitions = []
            }
        };

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(100);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.MemberId).IsEqualTo("member-1");
        await Assert.That(response.MemberEpoch).IsEqualTo(5);
        await Assert.That(response.HeartbeatIntervalMs).IsEqualTo(5000);
        await Assert.That(response.Assignment).IsNotNull();
        await Assert.That(response.Assignment!.AssignedTopicPartitions.Count).IsEqualTo(1);
        await Assert.That(response.Assignment.PendingTopicPartitions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Response_Assignment_CanBeNull()
    {
        var response = new ConsumerGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.None,
            MemberId = "member-1",
            MemberEpoch = 3,
            HeartbeatIntervalMs = 5000,
            Assignment = null
        };

        await Assert.That(response.Assignment).IsNull();
    }

    [Test]
    public async Task Response_WithError_HasErrorMessage()
    {
        var response = new ConsumerGroupHeartbeatResponse
        {
            ErrorCode = ErrorCode.GroupAuthorizationFailed,
            ErrorMessage = "Not authorized"
        };

        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(response.ErrorMessage).IsEqualTo("Not authorized");
    }

    #endregion

    #region Response API Metadata

    [Test]
    public async Task Response_ApiKey_IsConsumerGroupHeartbeat()
    {
        await Assert.That(ConsumerGroupHeartbeatResponse.ApiKey).IsEqualTo(ApiKey.ConsumerGroupHeartbeat);
    }

    [Test]
    public async Task Response_LowestSupportedVersion_Is0()
    {
        await Assert.That(ConsumerGroupHeartbeatResponse.LowestSupportedVersion).IsEqualTo((short)0);
    }

    [Test]
    public async Task Response_HighestSupportedVersion_Is1()
    {
        // Kafka 4.4.0 ships v0-1; the KIP-1327 v2 codec stays unnegotiated until a release ships it.
        await Assert.That(ConsumerGroupHeartbeatResponse.HighestSupportedVersion).IsEqualTo((short)1);
    }

    #endregion

    #region TopicPartitions

    [Test]
    public async Task TopicPartitions_CanBeConstructed()
    {
        var topicId = Guid.NewGuid();
        var tp = new ConsumerGroupHeartbeatTopicPartitions
        {
            TopicId = topicId,
            Partitions = [0, 1, 2]
        };

        await Assert.That(tp.TopicId).IsEqualTo(topicId);
        await Assert.That(tp.Partitions.Count).IsEqualTo(3);
        await Assert.That(tp.Partitions[0]).IsEqualTo(0);
        await Assert.That(tp.Partitions[1]).IsEqualTo(1);
        await Assert.That(tp.Partitions[2]).IsEqualTo(2);
    }

    [Test]
    public async Task TopicPartitions_Write_ProducesOutput()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var tp = new ConsumerGroupHeartbeatTopicPartitions
        {
            TopicId = Guid.NewGuid(),
            Partitions = [0, 1]
        };
        tp.Write(ref writer);

        // UUID (16 bytes) + compact array header + 2 * INT32 (8 bytes) + tagged fields
        await Assert.That(buffer.WrittenCount).IsGreaterThan(0);
    }

    [Test]
    public async Task TopicPartitions_WriteAndRead_RoundTrips()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var topicId = Guid.NewGuid();
        var original = new ConsumerGroupHeartbeatTopicPartitions
        {
            TopicId = topicId,
            Partitions = [0, 3, 7]
        };
        original.Write(ref writer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var deserialized = ConsumerGroupHeartbeatTopicPartitions.Read(ref reader, version: 0);

        await Assert.That(deserialized.TopicId).IsEqualTo(topicId);
        await Assert.That(deserialized.Partitions.Count).IsEqualTo(3);
        await Assert.That(deserialized.Partitions[0]).IsEqualTo(0);
        await Assert.That(deserialized.Partitions[1]).IsEqualTo(3);
        await Assert.That(deserialized.Partitions[2]).IsEqualTo(7);
    }

    [Test]
    public async Task TopicPartitions_EmptyPartitions_RoundTrips()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var topicId = Guid.NewGuid();
        var original = new ConsumerGroupHeartbeatTopicPartitions
        {
            TopicId = topicId,
            Partitions = []
        };
        original.Write(ref writer);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var deserialized = ConsumerGroupHeartbeatTopicPartitions.Read(ref reader, version: 0);

        await Assert.That(deserialized.TopicId).IsEqualTo(topicId);
        await Assert.That(deserialized.Partitions.Count).IsEqualTo(0);
    }

    #endregion

    #region Response Wire Format Parsing

    [Test]
    public async Task Response_Read_NullAssignment_ParsesCorrectly()
    {
        // Nullable non-tagged struct fields use a single signed byte marker:
        // -1 (0xFF) = null, >= 0 (e.g., 0x01) = present
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0);                     // ThrottleTimeMs
        writer.WriteInt16(0);                     // ErrorCode = None
        writer.WriteUnsignedVarInt(0);            // ErrorMessage = null (compact nullable string)
        WriteCompactNullableString(ref writer, "member-1"); // MemberId
        writer.WriteInt32(1);                     // MemberEpoch
        writer.WriteInt32(5000);                  // HeartbeatIntervalMs
        writer.WriteInt8(-1);                     // Assignment = null (signed byte marker)
        writer.WriteUnsignedVarInt(0);            // Response tagged fields

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (ConsumerGroupHeartbeatResponse)ConsumerGroupHeartbeatResponse.Read(ref reader, version: 0);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(0);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.ErrorMessage).IsNull();
        await Assert.That(response.MemberId).IsEqualTo("member-1");
        await Assert.That(response.MemberEpoch).IsEqualTo(1);
        await Assert.That(response.HeartbeatIntervalMs).IsEqualTo(5000);
        await Assert.That(response.Assignment).IsNull();
    }

    [Test]
    public async Task Response_Read_WithAssignment_ParsesCorrectly()
    {
        var topicId = Guid.NewGuid();

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0);                     // ThrottleTimeMs
        writer.WriteInt16(0);                     // ErrorCode = None
        writer.WriteUnsignedVarInt(0);            // ErrorMessage = null
        WriteCompactNullableString(ref writer, "member-1"); // MemberId
        writer.WriteInt32(1);                     // MemberEpoch
        writer.WriteInt32(5000);                  // HeartbeatIntervalMs
        writer.WriteInt8(1);                      // Assignment = present (signed byte marker)
        // TopicPartitions compact array: 1 element
        writer.WriteUnsignedVarInt(1 + 1);
        writer.WriteUuid(topicId);
        writer.WriteUnsignedVarInt(1 + 1);        // Partitions: 1 element
        writer.WriteInt32(0);                     // partition 0
        writer.WriteUnsignedVarInt(0);            // TopicPartitions[0] tagged fields
        writer.WriteUnsignedVarInt(0);            // Assignment tagged fields
        writer.WriteUnsignedVarInt(0);            // Response tagged fields

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (ConsumerGroupHeartbeatResponse)ConsumerGroupHeartbeatResponse.Read(ref reader, version: 0);

        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.MemberId).IsEqualTo("member-1");
        await Assert.That(response.MemberEpoch).IsEqualTo(1);
        await Assert.That(response.HeartbeatIntervalMs).IsEqualTo(5000);
        await Assert.That(response.Assignment).IsNotNull();
        await Assert.That(response.Assignment!.AssignedTopicPartitions.Count).IsEqualTo(1);
        await Assert.That(response.Assignment.AssignedTopicPartitions[0].TopicId).IsEqualTo(topicId);
        await Assert.That(response.Assignment.AssignedTopicPartitions[0].Partitions.Count).IsEqualTo(1);
        await Assert.That(response.Assignment.AssignedTopicPartitions[0].Partitions[0]).IsEqualTo(0);
    }

    [Test]
    public async Task Response_Read_EmptyAssignment_ParsesCorrectly()
    {
        // Assignment struct is present but TopicPartitions array is empty
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0);                     // ThrottleTimeMs
        writer.WriteInt16(0);                     // ErrorCode = None
        writer.WriteUnsignedVarInt(0);            // ErrorMessage = null
        WriteCompactNullableString(ref writer, "member-1"); // MemberId
        writer.WriteInt32(1);                     // MemberEpoch
        writer.WriteInt32(5000);                  // HeartbeatIntervalMs
        writer.WriteInt8(1);                      // Assignment = present (signed byte marker)
        writer.WriteUnsignedVarInt(0 + 1);        // TopicPartitions: empty compact array
        writer.WriteUnsignedVarInt(0);            // Assignment tagged fields
        writer.WriteUnsignedVarInt(0);            // Response tagged fields

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (ConsumerGroupHeartbeatResponse)ConsumerGroupHeartbeatResponse.Read(ref reader, version: 0);

        await Assert.That(response.Assignment).IsNotNull();
        await Assert.That(response.Assignment!.AssignedTopicPartitions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Response_Read_V1_SameWireFormatAsV0_ParsesCorrectly()
    {
        // v1 (KIP-1082) is semantic-only for the response — wire format is identical to v0.
        // PendingTopicPartitions is NOT a positional field in any version.
        var topicId = Guid.NewGuid();

        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0);                     // ThrottleTimeMs
        writer.WriteInt16(0);                     // ErrorCode = None
        writer.WriteUnsignedVarInt(0);            // ErrorMessage = null
        WriteCompactNullableString(ref writer, "client-generated-uuid"); // MemberId (echoed)
        writer.WriteInt32(1);                     // MemberEpoch
        writer.WriteInt32(5000);                  // HeartbeatIntervalMs
        writer.WriteInt8(1);                      // Assignment = present
        // AssignedTopicPartitions: 1 element (same layout as v0)
        writer.WriteUnsignedVarInt(1 + 1);
        writer.WriteUuid(topicId);
        writer.WriteUnsignedVarInt(1 + 1);        // Partitions: 1 element
        writer.WriteInt32(0);                     // partition 0
        writer.WriteUnsignedVarInt(0);            // TopicPartitions[0] tagged fields
        writer.WriteUnsignedVarInt(0);            // Assignment tagged fields
        writer.WriteUnsignedVarInt(0);            // Response tagged fields

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (ConsumerGroupHeartbeatResponse)ConsumerGroupHeartbeatResponse.Read(ref reader, version: 1);

        await Assert.That(response.MemberId).IsEqualTo("client-generated-uuid");
        await Assert.That(response.MemberEpoch).IsEqualTo(1);
        await Assert.That(response.Assignment).IsNotNull();
        await Assert.That(response.Assignment!.AssignedTopicPartitions.Count).IsEqualTo(1);
        await Assert.That(response.Assignment.AssignedTopicPartitions[0].TopicId).IsEqualTo(topicId);
        await Assert.That(response.Assignment.PendingTopicPartitions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Response_Read_V2_DecodesNewPartitionsTaggedField()
    {
        var topicId = Guid.NewGuid();
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0);
        writer.WriteInt16(0);
        writer.WriteUnsignedVarInt(0);
        WriteCompactNullableString(ref writer, "member-1");
        writer.WriteInt32(1);
        writer.WriteInt32(5000);
        writer.WriteInt8(1);
        writer.WriteUnsignedVarInt(2);             // one assigned topic
        writer.WriteUuid(topicId);
        writer.WriteUnsignedVarInt(4);             // three partitions
        writer.WriteInt32(0);
        writer.WriteInt32(1);
        writer.WriteInt32(2);
        writer.WriteUnsignedVarInt(1);             // one topic tagged field
        writer.WriteUnsignedVarInt(0);             // NewPartitions tag
        writer.WriteUnsignedVarInt(5);             // compact array header + one int32
        writer.WriteUnsignedVarInt(2);             // one new partition
        writer.WriteInt32(2);
        writer.WriteUnsignedVarInt(0);             // assignment tagged fields
        writer.WriteUnsignedVarInt(0);             // response tagged fields

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (ConsumerGroupHeartbeatResponse)ConsumerGroupHeartbeatResponse.Read(ref reader, version: 2);
        ConsumerGroupHeartbeatTopicPartitions topicPartitions = response.Assignment!.AssignedTopicPartitions[0];

        await Assert.That(topicPartitions.Partitions).IsEquivalentTo([0, 1, 2]);
        await Assert.That(topicPartitions.NewPartitions).IsEquivalentTo([2]);
    }

    [Test]
    public async Task TopicPartitions_Read_V2_SkipsUnknownTailInNewPartitionsTaggedField()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteUuid(Guid.NewGuid());
        writer.WriteUnsignedVarInt(1);             // no assigned partitions
        writer.WriteUnsignedVarInt(1);             // one tagged field
        writer.WriteUnsignedVarInt(0);             // NewPartitions tag
        writer.WriteUnsignedVarInt(6);             // known payload plus one future byte
        writer.WriteUnsignedVarInt(2);             // one new partition
        writer.WriteInt32(2);
        writer.WriteInt8(0x7f);                    // unknown future field data
        writer.WriteInt32(0x12345678);             // following structure sentinel

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var topicPartitions = ConsumerGroupHeartbeatTopicPartitions.Read(ref reader, version: 2);
        int sentinel = reader.ReadInt32();
        bool readerEnded = reader.End;

        await Assert.That(topicPartitions.NewPartitions).IsEquivalentTo([2]);
        await Assert.That(sentinel).IsEqualTo(0x12345678);
        await Assert.That(readerEnded).IsTrue();
    }

    [Test]
    public async Task TopicPartitions_Read_V2_RejectsNewPartitionsPayloadLargerThanDeclaredSize()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteUuid(Guid.NewGuid());
        writer.WriteUnsignedVarInt(1);             // no assigned partitions
        writer.WriteUnsignedVarInt(1);             // one tagged field
        writer.WriteUnsignedVarInt(0);             // NewPartitions tag
        writer.WriteUnsignedVarInt(4);             // payload actually consumes five bytes
        writer.WriteUnsignedVarInt(2);             // one new partition
        writer.WriteInt32(2);

        await Assert.That(() => ReadTopicPartitions(buffer.WrittenMemory, version: 2))
            .ThrowsExactly<MalformedProtocolDataException>();
    }

    /// <summary>
    /// Helper to write a compact nullable string (varint length+1, then UTF-8 bytes; 0 for null).
    /// </summary>
    private static void WriteCompactNullableString(ref KafkaProtocolWriter writer, string? value)
    {
        if (value is null)
        {
            writer.WriteUnsignedVarInt(0);
            return;
        }

        writer.WriteCompactString(value);
    }

    private static ConsumerGroupHeartbeatTopicPartitions ReadTopicPartitions(
        ReadOnlyMemory<byte> data,
        short version)
    {
        var reader = new KafkaProtocolReader(data);
        return ConsumerGroupHeartbeatTopicPartitions.Read(ref reader, version);
    }

    #endregion

    #region Assignment

    [Test]
    public async Task Assignment_CanBeConstructed_WithEmptyLists()
    {
        var assignment = new ConsumerGroupHeartbeatAssignment
        {
            AssignedTopicPartitions = [],
            PendingTopicPartitions = []
        };

        await Assert.That(assignment.AssignedTopicPartitions.Count).IsEqualTo(0);
        await Assert.That(assignment.PendingTopicPartitions.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Assignment_CanBeConstructed_WithAssignedAndPending()
    {
        var topicId1 = Guid.NewGuid();
        var topicId2 = Guid.NewGuid();

        var assignment = new ConsumerGroupHeartbeatAssignment
        {
            AssignedTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = topicId1,
                    Partitions = [0, 1]
                }
            ],
            PendingTopicPartitions =
            [
                new ConsumerGroupHeartbeatTopicPartitions
                {
                    TopicId = topicId2,
                    Partitions = [2]
                }
            ]
        };

        await Assert.That(assignment.AssignedTopicPartitions.Count).IsEqualTo(1);
        await Assert.That(assignment.AssignedTopicPartitions[0].TopicId).IsEqualTo(topicId1);
        await Assert.That(assignment.PendingTopicPartitions.Count).IsEqualTo(1);
        await Assert.That(assignment.PendingTopicPartitions[0].TopicId).IsEqualTo(topicId2);
    }

    #endregion
}
