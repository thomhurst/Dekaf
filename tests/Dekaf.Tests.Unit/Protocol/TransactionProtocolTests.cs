using System.Buffers;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// Tests for transaction protocol message encoding/decoding.
/// </summary>
public sealed class TransactionProtocolTests
{
    [Test]
    public async Task InitProducerIdRequest_V2_Flexible_WritesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new InitProducerIdRequest
        {
            TransactionalId = "txn-2",
            TransactionTimeoutMs = 30000
        };
        request.Write(ref writer, version: 2);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        // COMPACT_NULLABLE_STRING: TransactionalId
        string? txnId = reader.ReadCompactString();
        // INT32: TransactionTimeoutMs
        int timeoutMs = reader.ReadInt32();
        // Empty tagged fields
        reader.SkipTaggedFields();
        bool end = reader.End;

        await Assert.That(txnId).IsEqualTo("txn-2");
        await Assert.That(timeoutMs).IsEqualTo(30000);
        await Assert.That(end).IsTrue();
    }

    [Test]
    public async Task InitProducerIdRequest_V3_IncludesProducerIdAndEpoch()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new InitProducerIdRequest
        {
            TransactionalId = "txn-3",
            TransactionTimeoutMs = 60000,
            ProducerId = 42,
            ProducerEpoch = 5
        };
        request.Write(ref writer, version: 3);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        string? txnId = reader.ReadCompactString();
        int timeoutMs = reader.ReadInt32();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        reader.SkipTaggedFields();
        bool end = reader.End;

        await Assert.That(txnId).IsEqualTo("txn-3");
        await Assert.That(timeoutMs).IsEqualTo(60000);
        await Assert.That(producerId).IsEqualTo(42L);
        await Assert.That(producerEpoch).IsEqualTo((short)5);
        await Assert.That(end).IsTrue();
    }

    [Test]
    public async Task InitProducerIdRequest_V6_IncludesTwoPhaseCommitFlags()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new InitProducerIdRequest
        {
            TransactionalId = "txn-2pc",
            TransactionTimeoutMs = 60000,
            ProducerId = 42,
            ProducerEpoch = 5,
            EnableTwoPhaseCommit = true,
            KeepPreparedTransaction = true
        };
        request.Write(ref writer, version: 6);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        string? txnId = reader.ReadCompactString();
        int timeoutMs = reader.ReadInt32();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        bool enableTwoPhaseCommit = reader.ReadBoolean();
        bool keepPreparedTransaction = reader.ReadBoolean();
        reader.SkipTaggedFields();
        bool end = reader.End;

        await Assert.That(txnId).IsEqualTo("txn-2pc");
        await Assert.That(timeoutMs).IsEqualTo(60000);
        await Assert.That(producerId).IsEqualTo(42L);
        await Assert.That(producerEpoch).IsEqualTo((short)5);
        await Assert.That(enableTwoPhaseCommit).IsTrue();
        await Assert.That(keepPreparedTransaction).IsTrue();
        await Assert.That(end).IsTrue();
    }

    [Test]
    public async Task InitProducerIdResponse_V2_Flexible_ReadsCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(50);
        writer.WriteInt16(0);
        writer.WriteInt64(2000);
        writer.WriteInt16(7);
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (InitProducerIdResponse)InitProducerIdResponse.Read(ref reader, version: 2);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(50);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.ProducerId).IsEqualTo(2000L);
        await Assert.That(response.ProducerEpoch).IsEqualTo((short)7);
    }

    [Test]
    public async Task InitProducerIdResponse_V6_ReadsOngoingPreparedTransaction()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(50);
        writer.WriteInt16(0);
        writer.WriteInt64(2000);
        writer.WriteInt16(7);
        writer.WriteInt64(3000);
        writer.WriteInt16(9);
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (InitProducerIdResponse)InitProducerIdResponse.Read(ref reader, version: 6);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(50);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.ProducerId).IsEqualTo(2000L);
        await Assert.That(response.ProducerEpoch).IsEqualTo((short)7);
        await Assert.That(response.OngoingTransactionProducerId).IsEqualTo(3000L);
        await Assert.That(response.OngoingTransactionProducerEpoch).IsEqualTo((short)9);
    }

    [Test]
    public async Task AddPartitionsToTxnRequest_V4_WritesTransactionsArray()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new AddPartitionsToTxnRequest
        {
            TransactionalId = "txn-v4",
            ProducerId = 200,
            ProducerEpoch = 5,
            VerifyOnly = false,
            Topics =
            [
                new AddPartitionsToTxnTopic
                {
                    Name = "topic-x",
                    Partitions = [3]
                }
            ]
        };
        request.Write(ref writer, version: 4);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        // v4: Transactions compact array (length + 1 = 2 for 1 element)
        int txnArrayLen = reader.ReadUnsignedVarInt();
        // TransactionalId (compact string)
        string txnId = reader.ReadCompactNonNullableString();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        byte verifyOnly = reader.ReadUInt8();
        // Topics compact array (length + 1 = 2 for 1 element)
        int topicsArrayLen = reader.ReadUnsignedVarInt();
        string topicName = reader.ReadCompactNonNullableString();
        // Partitions compact array (length + 1 = 2 for 1 element)
        int partitionsArrayLen = reader.ReadUnsignedVarInt();
        int partition = reader.ReadInt32();

        await Assert.That(txnArrayLen).IsEqualTo(2); // 1 element + 1
        await Assert.That(txnId).IsEqualTo("txn-v4");
        await Assert.That(producerId).IsEqualTo(200L);
        await Assert.That(producerEpoch).IsEqualTo((short)5);
        await Assert.That(verifyOnly).IsEqualTo((byte)0);
        await Assert.That(topicsArrayLen).IsEqualTo(2); // 1 element + 1
        await Assert.That(topicName).IsEqualTo("topic-x");
        await Assert.That(partitionsArrayLen).IsEqualTo(2); // 1 element + 1
        await Assert.That(partition).IsEqualTo(3);
    }

    [Test]
    public async Task AddPartitionsToTxnResponse_V4_ReadsCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        // ThrottleTimeMs
        writer.WriteInt32(50);
        // ErrorCode (top-level, new in v4)
        writer.WriteInt16(0);
        // ResultsByTransaction compact array (1 element → length + 1 = 2)
        writer.WriteUnsignedVarInt(2);
        // TransactionalId
        writer.WriteCompactString("txn-v4");
        // TopicResults compact array (1 element → length + 1 = 2)
        writer.WriteUnsignedVarInt(2);
        // Topic name
        writer.WriteCompactString("topic-x");
        // ResultsByPartition compact array (1 element → length + 1 = 2)
        writer.WriteUnsignedVarInt(2);
        // Partition 3, no error
        writer.WriteInt32(3);
        writer.WriteInt16(0);
        // Partition-level tagged fields
        writer.WriteEmptyTaggedFields();
        // Topic-level tagged fields
        writer.WriteEmptyTaggedFields();
        // Transaction-level tagged fields
        writer.WriteEmptyTaggedFields();
        // Response-level tagged fields
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (AddPartitionsToTxnResponse)AddPartitionsToTxnResponse.Read(ref reader, version: 4);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(50);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.Results.Count).IsEqualTo(1);
        await Assert.That(response.Results[0].Name).IsEqualTo("topic-x");
        await Assert.That(response.Results[0].Partitions.Count).IsEqualTo(1);
        await Assert.That(response.Results[0].Partitions[0].PartitionIndex).IsEqualTo(3);
        await Assert.That(response.Results[0].Partitions[0].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task EndTxnRequest_V3_Flexible_WritesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new EndTxnRequest
        {
            TransactionalId = "txn-flex",
            ProducerId = 500,
            ProducerEpoch = 10,
            Committed = true
        };
        request.Write(ref writer, version: 3);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        string? txnId = reader.ReadCompactString();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        sbyte committed = reader.ReadInt8();
        reader.SkipTaggedFields();
        bool end = reader.End;

        await Assert.That(txnId).IsEqualTo("txn-flex");
        await Assert.That(producerId).IsEqualTo(500L);
        await Assert.That(producerEpoch).IsEqualTo((short)10);
        await Assert.That(committed).IsEqualTo((sbyte)1);
        await Assert.That(end).IsTrue();
    }

    [Test]
    public async Task EndTxnResponse_V3_Flexible_ReadsCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(25);
        writer.WriteInt16((short)ErrorCode.InvalidTxnState);
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (EndTxnResponse)EndTxnResponse.Read(ref reader, version: 3);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(25);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
    }

    [Test]
    public async Task EndTxnResponse_V5_WithEpochBump_ReadsCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        // ThrottleTimeMs
        writer.WriteInt32(10);
        // ErrorCode = None
        writer.WriteInt16(0);
        writer.WriteInt64(42L);
        writer.WriteInt16(7);
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (EndTxnResponse)EndTxnResponse.Read(ref reader, version: 5);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(10);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(response.ProducerId).IsEqualTo(42L);
        await Assert.That(response.ProducerEpoch).IsEqualTo((short)7);
    }

    [Test]
    public async Task EndTxnResponse_V4_NoTaggedFields_DefaultsToMinusOne()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(0);
        writer.WriteInt16(0);
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (EndTxnResponse)EndTxnResponse.Read(ref reader, version: 4);

        await Assert.That(response.ProducerId).IsEqualTo(-1L);
        await Assert.That(response.ProducerEpoch).IsEqualTo((short)-1);
    }

    [Test]
    public async Task EndTxnResponse_V3_BackwardCompatible_NoEpochFields()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteInt32(25);
        writer.WriteInt16((short)ErrorCode.InvalidTxnState);
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (EndTxnResponse)EndTxnResponse.Read(ref reader, version: 3);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(25);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.InvalidTxnState);
        await Assert.That(response.ProducerId).IsEqualTo(-1L);
        await Assert.That(response.ProducerEpoch).IsEqualTo((short)-1);
    }

    [Test]
    public async Task TxnOffsetCommitRequest_V3_Flexible_WithGroupInfo()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new TxnOffsetCommitRequest
        {
            TransactionalId = "txn-flex",
            GroupId = "group-flex",
            ProducerId = 500,
            ProducerEpoch = 8,
            GenerationIdOrMemberEpoch = 3,
            MemberId = "member-1",
            GroupInstanceId = "instance-1",
            Topics =
            [
                new TxnOffsetCommitRequestTopic
                {
                    Name = "topic-b",
                    Partitions =
                    [
                        new TxnOffsetCommitRequestPartition
                        {
                            PartitionIndex = 1,
                            CommittedOffset = 100,
                            CommittedLeaderEpoch = 5,
                            CommittedMetadata = null
                        }
                    ]
                }
            ]
        };
        request.Write(ref writer, version: 3);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        string? txnId = reader.ReadCompactString();
        string? groupId = reader.ReadCompactString();
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        int generationId = reader.ReadInt32();
        string? memberId = reader.ReadCompactString();
        string? groupInstanceId = reader.ReadCompactString();
        // Topics compact array
        int topicCount = reader.ReadUnsignedVarInt() - 1;
        string topicName = reader.ReadCompactNonNullableString();
        // Partitions compact array
        int partitionCount = reader.ReadUnsignedVarInt() - 1;
        int partitionIndex = reader.ReadInt32();
        long committedOffset = reader.ReadInt64();
        int committedLeaderEpoch = reader.ReadInt32();

        await Assert.That(txnId).IsEqualTo("txn-flex");
        await Assert.That(groupId).IsEqualTo("group-flex");
        await Assert.That(producerId).IsEqualTo(500L);
        await Assert.That(producerEpoch).IsEqualTo((short)8);
        await Assert.That(generationId).IsEqualTo(3);
        await Assert.That(memberId).IsEqualTo("member-1");
        await Assert.That(groupInstanceId).IsEqualTo("instance-1");
        await Assert.That(topicCount).IsEqualTo(1);
        await Assert.That(topicName).IsEqualTo("topic-b");
        await Assert.That(partitionCount).IsEqualTo(1);
        await Assert.That(partitionIndex).IsEqualTo(1);
        await Assert.That(committedOffset).IsEqualTo(100L);
        await Assert.That(committedLeaderEpoch).IsEqualTo(5);
    }

    [Test]
    public async Task WriteTxnMarkersRequest_V1_AbortMarker_WritesCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new WriteTxnMarkersRequest
        {
            Markers =
            [
                new WriteTxnMarkersRequestMarker
                {
                    ProducerId = 42,
                    ProducerEpoch = 7,
                    TransactionResult = false,
                    CoordinatorEpoch = 5,
                    Topics =
                    [
                        new WriteTxnMarkersRequestTopic
                        {
                            Name = "orders",
                            PartitionIndexes = [1]
                        }
                    ]
                }
            ]
        };
        request.Write(ref writer, version: 1);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        int markerCount = reader.ReadUnsignedVarInt() - 1;
        long producerId = reader.ReadInt64();
        short producerEpoch = reader.ReadInt16();
        bool transactionResult = reader.ReadBoolean();
        int topicCount = reader.ReadUnsignedVarInt() - 1;
        string topicName = reader.ReadCompactNonNullableString();
        int partitionCount = reader.ReadUnsignedVarInt() - 1;
        int partitionIndex = reader.ReadInt32();
        reader.SkipTaggedFields();
        int coordinatorEpoch = reader.ReadInt32();
        reader.SkipTaggedFields();
        reader.SkipTaggedFields();
        bool end = reader.End;

        await Assert.That(markerCount).IsEqualTo(1);
        await Assert.That(producerId).IsEqualTo(42L);
        await Assert.That(producerEpoch).IsEqualTo((short)7);
        await Assert.That(transactionResult).IsFalse();
        await Assert.That(topicCount).IsEqualTo(1);
        await Assert.That(topicName).IsEqualTo("orders");
        await Assert.That(partitionCount).IsEqualTo(1);
        await Assert.That(partitionIndex).IsEqualTo(1);
        await Assert.That(coordinatorEpoch).IsEqualTo(5);
        await Assert.That(end).IsTrue();
    }

    [Test]
    public async Task WriteTxnMarkersRequest_V2_IncludesTransactionVersion()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new WriteTxnMarkersRequest
        {
            Markers =
            [
                new WriteTxnMarkersRequestMarker
                {
                    ProducerId = 42,
                    ProducerEpoch = 7,
                    TransactionResult = false,
                    CoordinatorEpoch = 5,
                    TransactionVersion = 2,
                    Topics =
                    [
                        new WriteTxnMarkersRequestTopic
                        {
                            Name = "orders",
                            PartitionIndexes = [1]
                        }
                    ]
                }
            ]
        };
        request.Write(ref writer, version: 2);

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);

        _ = reader.ReadUnsignedVarInt();
        _ = reader.ReadInt64();
        _ = reader.ReadInt16();
        _ = reader.ReadBoolean();
        _ = reader.ReadUnsignedVarInt();
        _ = reader.ReadCompactNonNullableString();
        _ = reader.ReadUnsignedVarInt();
        _ = reader.ReadInt32();
        reader.SkipTaggedFields();
        _ = reader.ReadInt32();
        sbyte transactionVersion = reader.ReadInt8();
        reader.SkipTaggedFields();
        reader.SkipTaggedFields();
        bool end = reader.End;

        await Assert.That(transactionVersion).IsEqualTo((sbyte)2);
        await Assert.That(end).IsTrue();
    }

    [Test]
    public async Task WriteTxnMarkersResponse_V1_ReadsCorrectly()
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        writer.WriteUnsignedVarInt(2);
        writer.WriteInt64(42);
        writer.WriteUnsignedVarInt(2);
        writer.WriteCompactString("orders");
        writer.WriteUnsignedVarInt(2);
        writer.WriteInt32(1);
        writer.WriteInt16((short)ErrorCode.InvalidProducerEpoch);
        writer.WriteEmptyTaggedFields();
        writer.WriteEmptyTaggedFields();
        writer.WriteEmptyTaggedFields();
        writer.WriteEmptyTaggedFields();

        var reader = new KafkaProtocolReader(buffer.WrittenMemory);
        var response = (WriteTxnMarkersResponse)WriteTxnMarkersResponse.Read(ref reader, version: 1);

        await Assert.That(response.Markers.Count).IsEqualTo(1);
        await Assert.That(response.Markers[0].ProducerId).IsEqualTo(42L);
        await Assert.That(response.Markers[0].Topics[0].Name).IsEqualTo("orders");
        await Assert.That(response.Markers[0].Topics[0].Partitions[0].PartitionIndex).IsEqualTo(1);
        await Assert.That(response.Markers[0].Topics[0].Partitions[0].ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
    }

    #region Version Constants Tests

    [Test]
    public async Task InitProducerIdRequest_VersionConstants()
    {
        await Assert.That(InitProducerIdRequest.ApiKey).IsEqualTo(ApiKey.InitProducerId);
        await Assert.That(InitProducerIdRequest.LowestSupportedVersion).IsEqualTo((short)2);
        await Assert.That(InitProducerIdRequest.HighestSupportedVersion).IsEqualTo((short)6);
    }

    [Test]
    public async Task AddPartitionsToTxnRequest_VersionConstants()
    {
        await Assert.That(AddPartitionsToTxnRequest.ApiKey).IsEqualTo(ApiKey.AddPartitionsToTxn);
        await Assert.That(AddPartitionsToTxnRequest.LowestSupportedVersion).IsEqualTo((short)3);
        await Assert.That(AddPartitionsToTxnRequest.HighestSupportedVersion).IsEqualTo((short)3);
    }

    [Test]
    public async Task EndTxnRequest_VersionConstants()
    {
        await Assert.That(EndTxnRequest.ApiKey).IsEqualTo(ApiKey.EndTxn);
        await Assert.That(EndTxnRequest.LowestSupportedVersion).IsEqualTo((short)3);
        await Assert.That(EndTxnRequest.HighestSupportedVersion).IsEqualTo((short)5);
    }

    [Test]
    public async Task TxnOffsetCommitRequest_VersionConstants()
    {
        await Assert.That(TxnOffsetCommitRequest.ApiKey).IsEqualTo(ApiKey.TxnOffsetCommit);
        await Assert.That(TxnOffsetCommitRequest.LowestSupportedVersion).IsEqualTo((short)3);
        await Assert.That(TxnOffsetCommitRequest.HighestSupportedVersion).IsEqualTo((short)6);
        await Assert.That(TxnOffsetCommitResponse.ApiKey).IsEqualTo(ApiKey.TxnOffsetCommit);
        await Assert.That(TxnOffsetCommitResponse.LowestSupportedVersion).IsEqualTo((short)3);
        await Assert.That(TxnOffsetCommitResponse.HighestSupportedVersion).IsEqualTo((short)6);
    }

    [Test]
    public async Task AddOffsetsToTxnRequest_VersionConstants()
    {
        await Assert.That(AddOffsetsToTxnRequest.ApiKey).IsEqualTo(ApiKey.AddOffsetsToTxn);
        await Assert.That(AddOffsetsToTxnRequest.LowestSupportedVersion).IsEqualTo((short)0);
        await Assert.That(AddOffsetsToTxnRequest.HighestSupportedVersion).IsEqualTo((short)4);
        await Assert.That(AddOffsetsToTxnResponse.LowestSupportedVersion).IsEqualTo((short)0);
        await Assert.That(AddOffsetsToTxnResponse.HighestSupportedVersion).IsEqualTo((short)4);
    }

    [Test]
    [Arguments((short)0, false, (short)1, (short)0)]
    [Arguments((short)1, false, (short)1, (short)0)]
    [Arguments((short)2, false, (short)1, (short)0)]
    [Arguments((short)3, true, (short)2, (short)1)]
    [Arguments((short)4, true, (short)2, (short)1)]
    public async Task AddOffsetsToTxnRequest_HeaderVersions(
        short version,
        bool flexible,
        short requestHeaderVersion,
        short responseHeaderVersion)
    {
        await Assert.That(AddOffsetsToTxnRequest.IsFlexibleVersion(version)).IsEqualTo(flexible);
        await Assert.That(KafkaMessageMetadata<AddOffsetsToTxnRequest, AddOffsetsToTxnResponse>.GetRequestHeaderVersion(version))
            .IsEqualTo(requestHeaderVersion);
        await Assert.That(KafkaMessageMetadata<AddOffsetsToTxnRequest, AddOffsetsToTxnResponse>.GetResponseHeaderVersion(version))
            .IsEqualTo(responseHeaderVersion);
    }

    [Test]
    [Arguments((short)0)]
    [Arguments((short)1)]
    [Arguments((short)2)]
    public async Task AddOffsetsToTxnRequest_NonFlexible_WritesLegacyStringsWithoutTaggedFields(short version)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new AddOffsetsToTxnRequest
        {
            TransactionalId = "txn",
            ProducerId = 42,
            ProducerEpoch = 3,
            GroupId = "group"
        };
        request.Write(ref writer, version);

        byte[] expected =
        [
            0x00, 0x03, (byte)'t', (byte)'x', (byte)'n',
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2A,
            0x00, 0x03,
            0x00, 0x05, (byte)'g', (byte)'r', (byte)'o', (byte)'u', (byte)'p'
        ];
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expected);
    }

    [Test]
    [Arguments((short)3)]
    [Arguments((short)4)]
    public async Task AddOffsetsToTxnRequest_Flexible_WritesCompactStringsAndTaggedFields(short version)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(buffer);

        var request = new AddOffsetsToTxnRequest
        {
            TransactionalId = "txn",
            ProducerId = 42,
            ProducerEpoch = 3,
            GroupId = "group"
        };
        request.Write(ref writer, version);

        byte[] expected =
        [
            0x04, (byte)'t', (byte)'x', (byte)'n',
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x2A,
            0x00, 0x03,
            0x06, (byte)'g', (byte)'r', (byte)'o', (byte)'u', (byte)'p',
            0x00
        ];
        await Assert.That(buffer.WrittenSpan.ToArray()).IsEquivalentTo(expected);
    }

    [Test]
    [Arguments((short)0)]
    [Arguments((short)1)]
    [Arguments((short)2)]
    public async Task AddOffsetsToTxnResponse_NonFlexible_ReadsWithoutTaggedFields(short version)
    {
        // A trailing byte after the error code must stay unread: non-flexible responses have no tagged fields.
        byte[] data = [0x00, 0x00, 0x00, 0x0A, 0x00, 0x2F, 0x7F];
        (AddOffsetsToTxnResponse response, long consumed) = ReadAddOffsetsToTxnResponse(data, version);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(10);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
        await Assert.That(consumed).IsEqualTo(6L);
    }

    [Test]
    [Arguments((short)3)]
    [Arguments((short)4)]
    public async Task AddOffsetsToTxnResponse_Flexible_SkipsTaggedFields(short version)
    {
        byte[] data = [0x00, 0x00, 0x00, 0x0A, 0x00, 0x2F, 0x00];
        (AddOffsetsToTxnResponse response, long consumed) = ReadAddOffsetsToTxnResponse(data, version);

        await Assert.That(response.ThrottleTimeMs).IsEqualTo(10);
        await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.InvalidProducerEpoch);
        await Assert.That(consumed).IsEqualTo(7L);
    }

    private static (AddOffsetsToTxnResponse Response, long Consumed) ReadAddOffsetsToTxnResponse(byte[] data, short version)
    {
        var reader = new KafkaProtocolReader(data);
        var response = (AddOffsetsToTxnResponse)AddOffsetsToTxnResponse.Read(ref reader, version);
        return (response, reader.Consumed);
    }

    [Test]
    public async Task WriteTxnMarkersRequest_VersionConstants()
    {
        await Assert.That(WriteTxnMarkersRequest.ApiKey).IsEqualTo(ApiKey.WriteTxnMarkers);
        await Assert.That(WriteTxnMarkersRequest.LowestSupportedVersion).IsEqualTo((short)1);
        await Assert.That(WriteTxnMarkersRequest.HighestSupportedVersion).IsEqualTo((short)2);
        await Assert.That(WriteTxnMarkersResponse.ApiKey).IsEqualTo(ApiKey.WriteTxnMarkers);
        await Assert.That(WriteTxnMarkersResponse.LowestSupportedVersion).IsEqualTo((short)1);
        await Assert.That(WriteTxnMarkersResponse.HighestSupportedVersion).IsEqualTo((short)2);
    }

    #endregion
}
