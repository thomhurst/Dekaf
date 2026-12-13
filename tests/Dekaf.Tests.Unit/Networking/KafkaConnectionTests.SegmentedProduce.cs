using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Dekaf.Compression;
using Dekaf.Internal;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Tests.Unit.Protocol;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Networking;

public sealed partial class KafkaConnectionTests
{
    private const int LargePayloadLength = KafkaConnection.MinimumScatterGatherPayloadLength * 2;

    [Test]
    [Arguments(CompressionType.None, (short)7)]
    [Arguments(CompressionType.Gzip, (short)7)]
    [Arguments(CompressionType.None, (short)12)]
    [Arguments(CompressionType.Gzip, (short)12)]
    [Arguments(CompressionType.None, (short)13)]
    [Arguments(CompressionType.Gzip, (short)13)]
    public async Task SegmentedProduce_SingleBatch_MatchesContiguousSerializationWithoutCopyingPayload(
        CompressionType compression,
        short apiVersion)
    {
        byte[] payload = CreatePayload(LargePayloadLength, seed: 1);
        RecordBatch batch = CreatePreparedBatch(payload, compression);
        ProduceRequest request = CreateScratchRequest(
            [("segment-topic", [CreatePartition(5, compression, batch)])]);

        try
        {
            await AssertSegmentedFrameMatchesAsync(
                request,
                apiVersion,
                expectedPayloadArrays: [GetEncodedArray(batch, payload)],
                maximumMetadataLength: KafkaConnection.SegmentedProduceMetadataInitialCapacity + sizeof(int));
        }
        finally
        {
            batch.ReturnPreCompressedBuffer();
        }
    }

    [Test]
    [Arguments(CompressionType.None, (short)7)]
    [Arguments(CompressionType.Gzip, (short)7)]
    [Arguments(CompressionType.None, (short)12)]
    [Arguments(CompressionType.Gzip, (short)12)]
    [Arguments(CompressionType.None, (short)13)]
    [Arguments(CompressionType.Gzip, (short)13)]
    public async Task SegmentedProduce_MultiBatch_MatchesContiguousSerializationWithoutCopyingLargePayloads(
        CompressionType compression,
        short apiVersion)
    {
        byte[] payloadA = CreatePayload(LargePayloadLength, seed: 2);
        byte[] smallPayload = CreatePayload(100, seed: 3);
        byte[] payloadB = CreatePayload(LargePayloadLength + 17, seed: 4);
        byte[] payloadC = CreatePayload(LargePayloadLength, seed: 5);
        RecordBatch largeA = CreatePreparedBatch(payloadA, compression);
        RecordBatch small = CreatePreparedBatch(smallPayload, compression);
        RecordBatch largeB = CreatePreparedBatch(payloadB, compression);
        RecordBatch largeC = CreatePreparedBatch(payloadC, compression);
        ProduceRequest request = CreateScratchRequest(
        [
            ("topic-a", [CreatePartition(0, compression, largeA, small), CreatePartition(3, compression, largeB)]),
            ("topic-b", [CreatePartition(1, compression, largeC)])
        ]);

        try
        {
            await AssertSegmentedFrameMatchesAsync(
                request,
                apiVersion,
                expectedPayloadArrays: [
                    GetEncodedArray(largeA, payloadA),
                    GetEncodedArray(largeB, payloadB),
                    GetEncodedArray(largeC, payloadC)
                ],
                copiedPayloadArrays: [GetEncodedArray(small, smallPayload)]);
        }
        finally
        {
            largeA.ReturnPreCompressedBuffer();
            small.ReturnPreCompressedBuffer();
            largeB.ReturnPreCompressedBuffer();
            largeC.ReturnPreCompressedBuffer();
        }
    }

    [Test]
    public async Task SegmentedProduce_MultiSegmentPreEncodedRecords_ReferencesEverySegment()
    {
        byte[] payload = CreatePayload(LargePayloadLength * 2, seed: 6);
        RecordBatch batch = CreateBatchShell();
        batch.SetPreEncodedRecords(SequenceTestHelpers.CreateMultiSegmentSequence(payload, LargePayloadLength));
        ProduceRequest request = CreateScratchRequest(
            [("sequence-topic", [CreatePartition(0, CompressionType.None, batch)])]);

        KafkaConnection.SegmentedFrame frame = await AssertSegmentedFrameMatchesAsync(
            request,
            apiVersion: 12,
            expectedPayloadArrays: [payload],
            returnFrame: false);
        try
        {
            // prefix metadata, first payload segment, second payload segment, suffix metadata
            await Assert.That(frame.SegmentCount).IsEqualTo(4);
            await Assert.That(frame.GetSegment(1).Array).IsSameReferenceAs(payload);
            await Assert.That(frame.GetSegment(1).Offset).IsEqualTo(0);
            await Assert.That(frame.GetSegment(2).Array).IsSameReferenceAs(payload);
            await Assert.That(frame.GetSegment(2).Offset).IsEqualTo(LargePayloadLength);
        }
        finally
        {
            frame.Return();
        }
    }

    [Test]
    public async Task SegmentedProduce_PayloadAtThreshold_IsReferencedAsItsOwnSegment()
    {
        byte[] payload = CreatePayload(KafkaConnection.MinimumScatterGatherPayloadLength, seed: 7);
        RecordBatch batch = CreatePreparedBatch(payload, CompressionType.None);
        ProduceRequest request = CreateScratchRequest(
            [("threshold-topic", [CreatePartition(0, CompressionType.None, batch)])]);

        KafkaConnection.SegmentedFrame frame = await AssertSegmentedFrameMatchesAsync(
            request,
            apiVersion: 12,
            expectedPayloadArrays: [payload],
            returnFrame: false);
        try
        {
            // prefix metadata, payload, suffix metadata
            await Assert.That(frame.SegmentCount).IsEqualTo(3);
        }
        finally
        {
            frame.Return();
        }
    }

    [Test]
    public async Task SegmentedProduce_NoPayloadReachesThreshold_FallsBackToCopying()
    {
        RecordBatch first = CreatePreparedBatch(
            CreatePayload(KafkaConnection.MinimumScatterGatherPayloadLength - 1, seed: 11),
            CompressionType.None);
        RecordBatch second = CreatePreparedBatch(CreatePayload(100, seed: 12), CompressionType.None);
        ProduceRequest request = CreateScratchRequest(
        [
            ("small-a", [CreatePartition(0, CompressionType.None, first)]),
            ("small-b", [CreatePartition(1, CompressionType.None, second)])
        ]);
        var connection = new KafkaConnection("localhost", 9092);

        bool segmented = connection.TryPreSerializeSegmentedProduceRequest(
            request,
            correlationId: 1,
            apiVersion: 12,
            headerVersion: 2,
            out KafkaConnection.SegmentedFrame frame);

        await Assert.That(segmented).IsFalse();
        await Assert.That(frame.SegmentCount).IsEqualTo(0);
    }

    [Test]
    public async Task SegmentedProduce_AnyUnpreparedCompressedBatch_FallsBackWithoutRenting()
    {
        RecordBatch prepared = CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 8), CompressionType.Gzip);
        var unprepared = new RecordBatch
        {
            Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
        };
        ProduceRequest request = CreateScratchRequest(
        [
            ("ready-topic", [CreatePartition(0, CompressionType.Gzip, prepared)]),
            ("fallback-topic", [CreatePartition(1, CompressionType.Gzip, unprepared)])
        ]);
        var connection = new KafkaConnection("localhost", 9092);

        try
        {
            bool segmented = connection.TryPreSerializeSegmentedProduceRequest(
                request,
                correlationId: 1,
                apiVersion: 12,
                headerVersion: 2,
                out KafkaConnection.SegmentedFrame frame);

            await Assert.That(segmented).IsFalse();
            await Assert.That(frame.SegmentCount).IsEqualTo(0);
        }
        finally
        {
            prepared.ReturnPreCompressedBuffer();
        }
    }

    [Test]
    public async Task ScatterGatherSender_FrameThatFitsOneSend_UsesPendingSegmentsDirectly()
    {
        using var sender = new KafkaConnection.SocketScatterGatherSender();
        for (int i = 0; i < KafkaConnection.SocketScatterGatherSender.MaximumSegmentsPerSend; i++)
        {
            sender.PendingSegments.Add(new ArraySegment<byte>(new byte[4]));
        }

        sender.BeginPendingSend();
        sender.LoadSendWindow();

        await Assert.That(sender.SendWindow).IsSameReferenceAs(sender.PendingSegments);
        await Assert.That(sender.Segments.Count).IsEqualTo(0);

        sender.ConsumeSentBytes(2);
        sender.LoadSendWindow();

        await Assert.That(sender.SendWindow).IsSameReferenceAs(sender.Segments);
        await Assert.That(sender.Segments[0].Offset).IsEqualTo(2);
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendFireAndForgetAsync_MultiBatchProduce_WritesValidSegmentedFrame(
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            // More payload segments than one send window holds, so the write also crosses windows.
            var partitions = new ProduceRequestPartitionData[KafkaConnection.SocketScatterGatherSender.MaximumSegmentsPerSend];
            for (int i = 0; i < partitions.Length; i++)
            {
                partitions[i] = CreatePartition(
                    i,
                    CompressionType.None,
                    CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 100 + i), CompressionType.None));
            }

            var request = new ProduceRequest
            {
                Acks = 0,
                TimeoutMs = 30_000,
                TopicData = [new ProduceRequestTopicData { Name = "socket-topic", PartitionData = partitions }]
            };

            const short ApiVersion = 12;
            // The frame can exceed the loopback socket buffers, so the write may need the read.
            Task send = connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                request,
                ApiVersion,
                cancellationToken).AsTask();

            byte[] actual = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            await send;
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(actual.AsSpan(4));
            byte[] expected = SerializeContiguous(request, ApiVersion, correlationId, clientId: null);

            await Assert.That(actual).IsEquivalentTo(expected.AsSpan(sizeof(int)).ToArray(), CollectionOrdering.Matching);

            // A contiguous fallback would deliver the same bytes; only a segmented write creates the sender.
            await Assert.That(GetPrivateField<KafkaConnection.SocketScatterGatherSender?>(connection, "_scatterGatherSender"))
                .IsNotNull();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task DisposeAsync_AfterSegmentedWrite_ClaimsSenderAndRejectsLaterWrites(
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            ProduceRequest request = CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 9), CompressionType.None));
            await connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(request, 12, cancellationToken);
            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            await Assert.That(GetPrivateField<int>(connection, "_scatterGatherSenderState")).IsEqualTo(0);

            await connection.DisposeAsync();

            await Assert.That(GetPrivateField<int>(connection, "_scatterGatherSenderState")).IsEqualTo(2);
            await Assert.That(async () => await connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                    request, 12, cancellationToken))
                .ThrowsException();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task DisposeAsync_DuringSegmentedWrite_LeavesSenderToTheWriter(
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            // Warm the shared sender with one completed segmented write, so the test can hold
            // the reference that disposal must hand to the next writer.
            ProduceRequest warmup = CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 10), CompressionType.None));
            await connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(warmup, 12, cancellationToken);
            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            KafkaConnection.SocketScatterGatherSender sender = GetPrivateField<KafkaConnection.SocketScatterGatherSender>(connection, "_scatterGatherSender");

            // The write-started callback runs while the writer holds the sender (state Active).
            // It blocks until disposal has exchanged the state, so disposal must take the
            // active-sender branch and leave the sender to this writer.
            var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int observedState = -1;
            bool disposalClaimedSender = false;
            ProduceRequest request = CreateFireAndForgetRequest(
                CreatePreparedBatch(CreatePayload(LargePayloadLength, seed: 11), CompressionType.None));
            request.Acks = 1;
            Task writeTask = Task.Run(() => ((IKafkaRequestWriteObserverConnection)connection)
                .SendWithWriteObservationAsync<ProduceRequest, ProduceResponse>(
                    request,
                    apiVersion: 12,
                    () =>
                    {
                        observedState = GetPrivateField<int>(connection, "_scatterGatherSenderState");
                        writeStarted.SetResult();
                        disposalClaimedSender = SpinWait.SpinUntil(
                            () => GetPrivateField<int>(connection, "_scatterGatherSenderState") == 2,
                            TimeSpan.FromSeconds(20));
                    },
                    CancellationToken.None)
                .AsTask(), CancellationToken.None);

            await writeStarted.Task.WaitAsync(cancellationToken);
            await Assert.That(observedState).IsEqualTo(1);

            Task disposeTask = connection.DisposeAsync().AsTask();
            await Assert.That(async () => await writeTask).ThrowsException();
            await disposeTask;

            // Checked apart from the write failure, which a timed-out wait would also produce.
            await Assert.That(disposalClaimedSender).IsTrue();
            await Assert.That(GetPrivateField<int>(connection, "_scatterGatherSenderState")).IsEqualTo(2);
            await Assert.That(sender.DisposeCount).IsEqualTo(1);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<KafkaConnection.SegmentedFrame> AssertSegmentedFrameMatchesAsync(
        ProduceRequest request,
        short apiVersion,
        byte[][] expectedPayloadArrays,
        byte[][]? copiedPayloadArrays = null,
        bool returnFrame = true,
        int? maximumMetadataLength = null)
    {
        const int CorrelationId = 123;
        short headerVersion = KafkaMessageMetadata<ProduceRequest, ProduceResponse>
            .GetRequestHeaderVersion(apiVersion);
        byte[] expected = SerializeContiguous(request, apiVersion, CorrelationId, "segment-client");

        var connection = new KafkaConnection("localhost", 9092, "segment-client");
        bool segmented = connection.TryPreSerializeSegmentedProduceRequest(
            request,
            CorrelationId,
            apiVersion,
            headerVersion,
            out KafkaConnection.SegmentedFrame frame);

        await Assert.That(segmented).IsTrue();
        try
        {
            var actual = new ArrayBufferWriter<byte>();
            var referencedArrays = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
            var payloadArrays = new HashSet<byte[]>(expectedPayloadArrays, ReferenceEqualityComparer.Instance);
            int metadataLength = 0;
            for (int i = 0; i < frame.SegmentCount; i++)
            {
                ArraySegment<byte> segment = frame.GetSegment(i);
                actual.Write(segment.AsSpan());
                referencedArrays.Add(segment.Array!);
                if (!payloadArrays.Contains(segment.Array!))
                {
                    metadataLength = Math.Max(metadataLength, segment.Offset + segment.Count);
                }
            }

            await Assert.That(frame.Length).IsEqualTo(expected.Length);
            await Assert.That(actual.WrittenSpan.ToArray()).IsEquivalentTo(expected, CollectionOrdering.Matching);
            foreach (byte[] payloadArray in expectedPayloadArrays)
            {
                await Assert.That(referencedArrays.Contains(payloadArray)).IsTrue();
            }

            foreach (byte[] payloadArray in copiedPayloadArrays ?? [])
            {
                await Assert.That(referencedArrays.Contains(payloadArray)).IsFalse();
            }

            if (maximumMetadataLength is int maximum)
            {
                await Assert.That(metadataLength)
                    .IsLessThanOrEqualTo(maximum)
                    .Because("the metadata ranges fit the initial rental without growing");
            }
        }
        catch
        {
            frame.Return();
            throw;
        }

        if (returnFrame)
        {
            frame.Return();
        }

        return frame;
    }

    private static byte[] SerializeContiguous(ProduceRequest request, short apiVersion, int correlationId, string? clientId)
    {
        var body = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(body);
        new RequestHeader
        {
            ApiKey = ApiKey.Produce,
            ApiVersion = apiVersion,
            CorrelationId = correlationId,
            ClientId = clientId,
            HeaderVersion = KafkaMessageMetadata<ProduceRequest, ProduceResponse>.GetRequestHeaderVersion(apiVersion)
        }.Write(ref writer);
        request.Write(ref writer, apiVersion);
        byte[] frame = new byte[sizeof(int) + writer.BytesWritten];
        BinaryPrimitives.WriteInt32BigEndian(frame, writer.BytesWritten);
        body.WrittenSpan.CopyTo(frame.AsSpan(sizeof(int)));
        return frame;
    }

    private static byte[] CreatePayload(int length, int seed)
    {
        // Random bytes stay large after compression, so compressed payloads also cross the threshold.
        byte[] payload = new byte[length];
        new Random(seed).NextBytes(payload);
        return payload;
    }

    private static RecordBatch CreateBatchShell()
    {
        return new RecordBatch
        {
            BaseOffset = 17,
            PartitionLeaderEpoch = 3,
            LastOffsetDelta = 0,
            BaseTimestamp = 1234,
            MaxTimestamp = 1234,
            ProducerId = 42,
            ProducerEpoch = 2,
            BaseSequence = 7,
            Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
        };
    }

    private static RecordBatch CreatePreparedBatch(byte[] payload, CompressionType compression)
    {
        RecordBatch batch = CreateBatchShell();
        batch.SetPreEncodedRecords(payload);
        if (compression != CompressionType.None)
        {
            batch.PreCompress(compression, null);
        }

        return batch;
    }

    private static byte[] GetEncodedArray(RecordBatch batch, byte[] payload)
    {
        return batch.PreCompressedRecords ?? payload;
    }

    private static ProduceRequestPartitionData CreatePartition(
        int index,
        CompressionType compression,
        params RecordBatch[] batches)
    {
        return new ProduceRequestPartitionData
        {
            Index = index,
            Records = batches,
            Compression = compression
        };
    }

    private static ProduceRequest CreateScratchRequest(
        (string Name, ProduceRequestPartitionData[] Partitions)[] topics)
    {
        var topicData = new ProduceRequestTopicData[topics.Length];
        for (int i = 0; i < topics.Length; i++)
        {
            var topic = new ProduceRequestTopicData
            {
                Name = topics[i].Name,
                TopicId = new Guid(i + 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11)
            };
            topic.SetPartitionDataScratch(topics[i].Partitions, 0, topics[i].Partitions.Length);
            topicData[i] = topic;
        }

        var request = new ProduceRequest
        {
            TransactionalId = "tx-id",
            Acks = -1,
            TimeoutMs = 30_000
        };
        request.SetTopicDataScratch(topicData, topicData.Length);
        return request;
    }

    private static ProduceRequest CreateFireAndForgetRequest(RecordBatch batch)
    {
        return new ProduceRequest
        {
            Acks = 0,
            TimeoutMs = 30_000,
            TopicData =
            [
                new ProduceRequestTopicData
                {
                    Name = "dispose-topic",
                    PartitionData = [CreatePartition(0, CompressionType.None, batch)]
                }
            ]
        };
    }
}
