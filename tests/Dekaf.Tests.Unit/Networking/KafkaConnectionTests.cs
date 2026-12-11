using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks.Sources;
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Security;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Networking;

/// <summary>
/// Tests for KafkaConnection, particularly the IsConnected fix
/// that ensures disposed connections report as disconnected.
/// </summary>
public sealed partial class KafkaConnectionTests
{
    [Test]
    public async Task IsConnected_BeforeConnect_ReturnsFalse()
    {
        var connection = new KafkaConnection("localhost", 9092);

        // Before ConnectAsync is called, there is no socket
        bool isConnected = connection.IsConnected;

        await Assert.That(isConnected).IsFalse();
    }

    [Test]
    public async Task IsConnected_AfterDispose_ReturnsFalse()
    {
        var connection = new KafkaConnection("localhost", 9092);
        await connection.DisposeAsync();

        // After disposal, IsConnected must return false even if socket state is ambiguous
        bool isConnected = connection.IsConnected;

        await Assert.That(isConnected).IsFalse();
    }

    [Test]
    public async Task IsConnected_DisposeWithoutConnect_ReturnsFalse()
    {
        // Connection created but never connected, then disposed
        var connection = new KafkaConnection(1, "localhost", 9092);
        await connection.DisposeAsync();

        bool isConnected = connection.IsConnected;

        await Assert.That(isConnected).IsFalse();
    }

    [Test]
    public async Task DisposeAsync_CalledMultipleTimes_DoesNotThrow()
    {
        var connection = new KafkaConnection("localhost", 9092);

        await connection.DisposeAsync();
        await connection.DisposeAsync();
        await connection.DisposeAsync();
    }

    [Test]
    public async Task BrokerId_DefaultConstructor_IsNegativeOne()
    {
        var connection = new KafkaConnection("localhost", 9092);

        int brokerId = connection.BrokerId;

        await Assert.That(brokerId).IsEqualTo(-1);
    }

    [Test]
    public async Task BrokerId_WithExplicitId_ReturnsSetValue()
    {
        var connection = new KafkaConnection(42, "localhost", 9092);

        int brokerId = connection.BrokerId;

        await Assert.That(brokerId).IsEqualTo(42);
    }

    [Test]
    public async Task GetPreSerializeInitialCapacity_WithoutHint_ReturnsDefault()
    {
        var request = new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" };

        int capacity = KafkaConnection.GetPreSerializeInitialCapacity<ApiVersionsResponse>(request);

        await Assert.That(capacity).IsEqualTo(KafkaConnection.DefaultPreSerializeInitialCapacity);
    }

    // RentedBufferWriter rents capacity + the 4-byte size prefix. Assert the requested size rather
    // than the rented array's length: the shared pool may hand out a larger bucket's array.
    [Test]
    [Arguments(KafkaConnection.DefaultPreSerializeInitialCapacity, 4096)]
    [Arguments(KafkaConnection.SegmentedProduceMetadataInitialCapacity, 1024)]
    public async Task PreSerializeCapacity_PlusSizePrefix_IsExactlyOneBucket(int initialCapacity, int bucketSize)
    {
        await Assert.That(initialCapacity + sizeof(int)).IsEqualTo(bucketSize);
    }

    [Test]
    public async Task GetPreSerializeInitialCapacity_WithProduceHint_AddsHeaderSlack()
    {
        var request = new ProduceRequest
        {
            RequestBodySizeHint = 1_048_576
        };

        int capacity = KafkaConnection.GetPreSerializeInitialCapacity<ProduceResponse>(request);

        await Assert.That(capacity).IsEqualTo(1_048_704);
    }

    [Test]
    [Arguments(CompressionType.None, (short)7)]
    [Arguments(CompressionType.Gzip, (short)7)]
    [Arguments(CompressionType.None, (short)12)]
    [Arguments(CompressionType.Gzip, (short)12)]
    [Arguments(CompressionType.None, (short)13)]
    [Arguments(CompressionType.Gzip, (short)13)]
    public async Task SingleBatchProduceSegments_MatchContiguousSerialization(
        CompressionType compression,
        short apiVersion)
    {
        byte[] recordBytes = "arena-backed-records"u8.ToArray();
        var batch = new RecordBatch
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
        batch.SetPreEncodedRecords(recordBytes);
        batch.PreCompress(compression, null);
        byte[] encodedRecordsBackingArray = batch.PreCompressedRecords ?? recordBytes;

        var partition = new ProduceRequestPartitionData
        {
            Index = 5,
            Records = [batch],
            Compression = compression
        };
        var topic = new ProduceRequestTopicData
        {
            Name = "segment-topic",
            TopicId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff")
        };
        topic.SetPartitionDataScratch([partition], 0, 1);
        var request = new ProduceRequest
        {
            TransactionalId = "tx-id",
            Acks = -1,
            TimeoutMs = 30_000
        };
        request.SetTopicDataScratch([topic], 1);

        const int CorrelationId = 123;
        short headerVersion = KafkaMessageMetadata<ProduceRequest, ProduceResponse>
            .GetRequestHeaderVersion(apiVersion);
        var expectedBody = new ArrayBufferWriter<byte>();
        var expectedWriter = new KafkaProtocolWriter(expectedBody);
        new RequestHeader
        {
            ApiKey = ApiKey.Produce,
            ApiVersion = apiVersion,
            CorrelationId = CorrelationId,
            ClientId = "segment-client",
            HeaderVersion = headerVersion
        }.Write(ref expectedWriter);
        request.Write(ref expectedWriter, apiVersion);
        byte[] expected = new byte[sizeof(int) + expectedWriter.BytesWritten];
        BinaryPrimitives.WriteInt32BigEndian(expected, expectedWriter.BytesWritten);
        expectedBody.WrittenSpan.CopyTo(expected.AsSpan(sizeof(int)));

        var connection = new KafkaConnection("localhost", 9092, "segment-client");
        bool segmented = connection.TryPreSerializeSingleBatchProduceRequest(
            request,
            CorrelationId,
            apiVersion,
            headerVersion,
            out byte[] metadataArray,
            out int prefixLength,
            out ReadOnlySequence<byte> encodedRecords,
            out int suffixOffset,
            out int suffixLength);

        await Assert.That(segmented).IsTrue();
        try
        {
            int encodedRecordsLength = checked((int)encodedRecords.Length);
            byte[] actual = new byte[prefixLength + encodedRecordsLength + suffixLength];
            metadataArray.AsSpan(0, prefixLength).CopyTo(actual);
            encodedRecords.CopyTo(actual.AsSpan(prefixLength));
            metadataArray.AsSpan(suffixOffset, suffixLength)
                .CopyTo(actual.AsSpan(prefixLength + encodedRecordsLength));

            await Assert.That(actual).IsEquivalentTo(expected);
            await Assert.That(suffixOffset + suffixLength)
                .IsLessThanOrEqualTo(KafkaConnection.SegmentedProduceMetadataInitialCapacity + sizeof(int))
                .Because("the metadata prefix and suffix fit the 1 KiB rental without growing");
            MemoryMarshal.TryGetArray(encodedRecords.First, out ArraySegment<byte> firstRecordsSegment);
            await Assert.That(firstRecordsSegment.Array).IsSameReferenceAs(encodedRecordsBackingArray);
        }
        finally
        {
            DekafPools.SerializationBuffers.Return(metadataArray, clearArray: false);
            batch.ReturnPreCompressedBuffer();
        }
    }

    [Test]
    public async Task ScatterGatherSender_PartialSend_AdvancesAcrossWindowBoundary()
    {
        using var sender = new KafkaConnection.SocketScatterGatherSender();
        byte[][] buffers = Enumerable.Range(
                0,
                KafkaConnection.SocketScatterGatherSender.MaximumSegmentsPerSend + 2)
            .Select(_ => new byte[4])
            .ToArray();
        foreach (byte[] buffer in buffers)
        {
            sender.PendingSegments.Add(new ArraySegment<byte>(buffer));
        }

        sender.BeginPendingSend();
        sender.LoadSendWindow();
        await Assert.That(sender.Segments.Count)
            .IsEqualTo(KafkaConnection.SocketScatterGatherSender.MaximumSegmentsPerSend);

        sender.ConsumeSentBytes((15 * 4) + 2);
        sender.LoadSendWindow();

        await Assert.That(sender.Segments.Count).IsEqualTo(3);
        await Assert.That(sender.Segments[0].Array).IsSameReferenceAs(buffers[15]);
        await Assert.That(sender.Segments[0].Offset).IsEqualTo(2);
        await Assert.That(sender.Segments[0].Count).IsEqualTo(2);
        await Assert.That(sender.Segments[1].Array).IsSameReferenceAs(buffers[16]);
        await Assert.That(sender.Segments[2].Array).IsSameReferenceAs(buffers[17]);

        sender.ConsumeSentBytes(6);
        sender.LoadSendWindow();
        await Assert.That(sender.Segments.Count).IsEqualTo(1);
        await Assert.That(sender.Segments[0].Array).IsSameReferenceAs(buffers[17]);

        sender.ConsumeSentBytes(4);
        await Assert.That(sender.HasPendingSegments).IsFalse();
    }

    [Test]
    public async Task ScatterGatherSender_PreSizesChunkedPendingSegments()
    {
        const int ChunkedBatchSegmentCount = 66;

        using var sender = new KafkaConnection.SocketScatterGatherSender(
            ChunkedBatchSegmentCount);

        await Assert.That(sender.PendingSegments.Capacity)
            .IsGreaterThanOrEqualTo(ChunkedBatchSegmentCount);
    }

    [Test]
    public async Task SingleBatchProduceSegments_UnpreparedCompressedBatch_FallsBack()
    {
        var batch = new RecordBatch
        {
            Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
        };
        var request = new ProduceRequest
        {
            TopicData =
            [
                new ProduceRequestTopicData
                {
                    Name = "fallback-topic",
                    PartitionData =
                    [
                        new ProduceRequestPartitionData
                        {
                            Records = [batch],
                            Compression = CompressionType.Gzip
                        }
                    ]
                }
            ]
        };
        var connection = new KafkaConnection("localhost", 9092);

        bool segmented = connection.TryPreSerializeSingleBatchProduceRequest(
            request,
            correlationId: 1,
            apiVersion: 12,
            headerVersion: 2,
            out byte[] metadataArray,
            out _,
            out _,
            out _,
            out _);

        await Assert.That(segmented).IsFalse();
        await Assert.That(metadataArray).IsNull();
    }

    [Test]
    public async Task ParseFetchResponse_WhenParsingThrows_ReturnsPooledBuffer()
    {
        var pool = new ResponseBufferPool(1024);
        byte[] array = pool.Pool.Rent(16);
        Array.Clear(array);
        var buffer = new PooledResponseBuffer(array, 1, isPooled: true, pool: pool);

        await Assert.That(() => KafkaConnection.ParseFetchResponse<FetchRequest, FetchResponse>(buffer, 16))
            .ThrowsException();

        byte[] returned = pool.Pool.Rent(16);
        await Assert.That(returned).IsSameReferenceAs(array);
        pool.Pool.Return(returned);
    }

    [Test]
    public async Task Host_ReturnsConstructorValue()
    {
        var connection = new KafkaConnection("my-broker.example.com", 9092);

        string host = connection.Host;

        await Assert.That(host).IsEqualTo("my-broker.example.com");
    }

    [Test]
    public async Task Port_ReturnsConstructorValue()
    {
        var connection = new KafkaConnection("localhost", 19092);

        int port = connection.Port;

        await Assert.That(port).IsEqualTo(19092);
    }

    [Test]
    public async Task SendAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        var connection = new KafkaConnection("localhost", 9092);
        await connection.DisposeAsync();

        Func<Task> act = () => connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
            apiVersion: 3).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task SendAsync_AfterRetirementSealed_ThrowsObjectDisposedException()
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        var retirableConnection = (IRetirableKafkaConnection)connection;

        await Assert.That(retirableConnection.TryAcquireLease()).IsTrue();
        retirableConnection.BeginRetirement();
        await Assert.That(retirableConnection.TryAcquireLease()).IsFalse();
        retirableConnection.ReleaseLease();
        retirableConnection.CompleteRetirement();

        Func<Task> act = () => connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
            apiVersion: 3).AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
        await Assert.That(retirableConnection.ActiveOperationCount).IsEqualTo(0);
    }

    [Test]
    public async Task ConnectAsync_AfterDispose_ThrowsObjectDisposedException()
    {
        var connection = new KafkaConnection("localhost", 9092);
        await connection.DisposeAsync();

        Func<Task> act = () => connection.ConnectAsync().AsTask();

        await Assert.That(act).Throws<ObjectDisposedException>();
    }

    [Test]
    // Rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task SendPipelinedWithCallerTimeoutAsync_ResponseCancellation_ThrowsTimeoutException(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) });

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            using var callerTimeout = new CancellationTokenSource();

            Task<ApiVersionsResponse> sendTask = connection.SendPipelinedWithCallerTimeoutAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                callerTimeout.Token);

            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            await callerTimeout.CancelAsync();

            Func<Task<ApiVersionsResponse?>> act = async () => await sendTask;
            await Assert.That(act).Throws<TimeoutException>();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    // Asserts the static ApiVersions pipelined-response pool count.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task PipelinedResponse_AbandonRace_ReturnsOperationToPool(
        bool abandonBeforeCompletion,
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) });
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            using var callerTimeout = new CancellationTokenSource();

            PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)connection)
                .SendPipelinedWithCallerTimeoutAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    callerTimeout.Token);
            int expectedAfterReturn = KafkaConnection.GetPipelinedResponsePoolCount<
                ApiVersionsRequest,
                ApiVersionsResponse>() + 1;
            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);

            if (abandonBeforeCompletion)
            {
                response.Abandon();
            }

            await callerTimeout.CancelAsync();
            if (!abandonBeforeCompletion)
            {
                while (!response.IsCompleted)
                {
                    await Task.Yield();
                }

                response.Abandon();
            }

            while (KafkaConnection.GetPipelinedResponsePoolCount<
                       ApiVersionsRequest,
                       ApiVersionsResponse>() < expectedAfterReturn)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [NotInParallel]
    [Timeout(10_000)]
    public async Task PipelinedResponse_AbandonDuringPublication_ReturnsOperationToPool(
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var beforePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        KafkaConnection.PipelinedResponseBeforePublishTestHook = () =>
        {
            beforePublish.TrySetResult();
            releasePublish.Task.GetAwaiter().GetResult();
        };

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) });
            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            using var callerTimeout = new CancellationTokenSource();

            PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)connection)
                .SendPipelinedWithCallerTimeoutAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    callerTimeout.Token);
            int expectedAfterReturn = KafkaConnection.GetPipelinedResponsePoolCount<
                ApiVersionsRequest,
                ApiVersionsResponse>() + 1;
            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);

            Task cancelTask = callerTimeout.CancelAsync();
            await beforePublish.Task.WaitAsync(cancellationToken);
            response.Abandon();
            releasePublish.TrySetResult();
            await cancelTask.WaitAsync(cancellationToken);

            while (KafkaConnection.GetPipelinedResponsePoolCount<
                       ApiVersionsRequest,
                       ApiVersionsResponse>() < expectedAfterReturn)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }
        finally
        {
            releasePublish.TrySetResult();
            KafkaConnection.PipelinedResponseBeforePublishTestHook = null;
            listener.Stop();
        }
    }

    [Test]
    // Rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task PipelinedResponse_ContinuationRunsInlineInReceiveDispatch(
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

            PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)connection)
                .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    cancellationToken);
            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            var completion = new TaskCompletionSource<ApiVersionsResponse>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            bool ranInReceiveDispatch = false;
            response.UnsafeOnCompleted(() =>
            {
                StackFrame[] frames = new StackTrace().GetFrames();
                ranInReceiveDispatch = frames.Any(
                        static frame => frame.GetMethod()?.Name == "CompletePendingResponse"
                            && frame.GetMethod()?.DeclaringType?.Name.StartsWith(
                                "PooledPipelinedResponse",
                                StringComparison.Ordinal) == true)
                    && frames.Any(static frame => frame.GetMethod()?.Name == "DispatchResponse");

                try
                {
                    completion.TrySetResult(response.GetResult());
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            });

            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);
            ApiVersionsResponse parsed = await completion.Task.WaitAsync(cancellationToken);

            await Assert.That(ranInReceiveDispatch).IsTrue();
            await Assert.That(parsed.ErrorCode).IsEqualTo(ErrorCode.None);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    // Asserts the static ApiVersions pipelined-response pool count.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task PipelinedResponse_ParsesAndReturnsOperationToPool(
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

            PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)connection)
                .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    cancellationToken);
            int expectedAfterReturn = KafkaConnection.GetPipelinedResponsePoolCount<
                ApiVersionsRequest,
                ApiVersionsResponse>() + 1;
            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);

            while (!response.IsCompleted)
            {
                await Task.Yield();
            }

            ApiVersionsResponse parsed = response.GetResult();

            await Assert.That(parsed.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(parsed.ApiKeys).HasSingleItem();
            await Assert.That(KafkaConnection.GetPipelinedResponsePoolCount<
                ApiVersionsRequest,
                ApiVersionsResponse>()).IsEqualTo(expectedAfterReturn);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    // Asserts the static ApiVersions pipelined-response pool count.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task PipelinedResponse_ExternalOwner_DelaysPoolReturn(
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

            PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaPipelinedWriteCompletionConnection)connection)
                .SendPipelinedAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    cancellationToken);
            int expectedWhileRetained = KafkaConnection.GetPipelinedResponsePoolCount<
                ApiVersionsRequest,
                ApiVersionsResponse>();
            int expectedAfterReturn = expectedWhileRetained + 1;
            await Assert.That(response.TryRetainExternalOwner())
                .IsEqualTo(ExternalOwnershipClaimResult.Retained);
            await Assert.That(response.TryRetainExternalOwner())
                .IsEqualTo(ExternalOwnershipClaimResult.Rejected);

            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);

            while (!response.IsCompleted)
            {
                await Task.Yield();
            }

            ApiVersionsResponse parsed = response.GetResult();

            await Assert.That(parsed.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(KafkaConnection.GetPipelinedResponsePoolCount<
                ApiVersionsRequest,
                ApiVersionsResponse>()).IsEqualTo(expectedWhileRetained);

            using var releaseGate = new ManualResetEventSlim();
            Task<bool> firstRelease = Task.Run(() =>
            {
                releaseGate.Wait(cancellationToken);
                return response.TryReleaseExternalOwner();
            }, cancellationToken);
            Task<bool> secondRelease = Task.Run(() =>
            {
                releaseGate.Wait(cancellationToken);
                return response.TryReleaseExternalOwner();
            }, cancellationToken);
            releaseGate.Set();
            bool[] releaseResults = await Task.WhenAll(firstRelease, secondRelease);

            await Assert.That(releaseResults.Count(static released => released)).IsEqualTo(1);
            await Assert.That(response.TryReleaseExternalOwner()).IsFalse();
            while (KafkaConnection.GetPipelinedResponsePoolCount<
                       ApiVersionsRequest,
                       ApiVersionsResponse>() < expectedAfterReturn)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task PipelinedResponse_MaxOwnershipGeneration_RetiresWithoutReset()
    {
        const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.NonPublic;
        Type responseType = typeof(KafkaConnection)
            .GetNestedType("PooledPipelinedResponse`2", BindingFlags.NonPublic)!
            .MakeGenericType(typeof(ApiVersionsRequest), typeof(ApiVersionsResponse));
        object response = Activator.CreateInstance(responseType, nonPublic: true)!;
        FieldInfo generationField = responseType.GetField("_ownershipGeneration", InstanceFlags)!;
        int maxGeneration = (int)responseType
            .GetField("MaxOwnershipGeneration", StaticFlags)!
            .GetRawConstantValue()!;
        generationField.SetValue(response, maxGeneration);

        FieldInfo coreField = responseType.GetField("_core", InstanceFlags)!;
        short versionBefore = ((ManualResetValueTaskSourceCore<ApiVersionsResponse>)coreField
            .GetValue(response)!).Version;
        bool reset = (bool)responseType
            .GetMethod("TryResetForPooling", InstanceFlags)!
            .Invoke(response, null)!;
        short versionAfter = ((ManualResetValueTaskSourceCore<ApiVersionsResponse>)coreField
            .GetValue(response)!).Version;

        await Assert.That(reset).IsFalse();
        await Assert.That(generationField.GetValue(response)).IsEqualTo(maxGeneration);
        await Assert.That(versionAfter).IsEqualTo(versionBefore);
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendAsync_ResponseCancellation_PreservesCallerCancellationToken(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) });

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            using var callerCancellation = new CancellationTokenSource();

            Task<ApiVersionsResponse> sendTask = connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                callerCancellation.Token).AsTask();

            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            await callerCancellation.CancelAsync();

            OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await sendTask.ConfigureAwait(false));
            await Assert.That(thrown!.CancellationToken).IsEqualTo(callerCancellation.Token);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendWithWriteObservation_Success_InvokesCallbackOnce(CancellationToken cancellationToken)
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
            int callbackCount = 0;

            Task<ApiVersionsResponse> sendTask = ((IKafkaRequestWriteObserverConnection)connection)
                .SendWithWriteObservationAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    () => Interlocked.Increment(ref callbackCount),
                    cancellationToken)
                .AsTask();
            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);

            ApiVersionsResponse response = await sendTask.ConfigureAwait(false);
            await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(callbackCount).IsEqualTo(1);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    // Rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task SendPipelinedWithWriteObservation_Success_InvokesCallbackOnce(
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
            int callbackCount = 0;

            PipelinedResponse<ApiVersionsResponse> response = await ((IKafkaRequestWriteObserverConnection)connection)
                .SendPipelinedWithWriteObservationAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    () => Interlocked.Increment(ref callbackCount),
                    cancellationToken);
            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);

            while (!response.IsCompleted)
            {
                await Task.Yield();
            }

            ApiVersionsResponse parsed = response.GetResult();
            await Assert.That(parsed.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(callbackCount).IsEqualTo(1);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    // The pipelined case rents from the static ApiVersions pipelined-response pool whose count other tests assert.
    [NotInParallel("PipelinedApiVersionsPool")]
    [Timeout(10_000)]
    public async Task WriteObservation_CancellationWhileWaitingForWriteLock_DoesNotSignalWriteStart(
        bool pipelined,
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) });

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            SemaphoreSlim writeLock = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");
            await writeLock.WaitAsync(cancellationToken);

            try
            {
                bool requestWriteStarted = false;
                using var callerCancellation = new CancellationTokenSource();
                var writeObserverConnection = (IKafkaRequestWriteObserverConnection)connection;
                var request = new ApiVersionsRequest
                {
                    ClientSoftwareName = "test",
                    ClientSoftwareVersion = "1.0"
                };
                Task sendTask = pipelined
                    ? writeObserverConnection
                        .SendPipelinedWithWriteObservationAfterWriteAsync<ApiVersionsRequest, ApiVersionsResponse>(
                            request,
                            apiVersion: 3,
                            () => requestWriteStarted = true,
                            callerCancellation.Token)
                        .AsTask()
                    : writeObserverConnection
                        .SendWithWriteObservationAsync<ApiVersionsRequest, ApiVersionsResponse>(
                            request,
                            apiVersion: 3,
                            () => requestWriteStarted = true,
                            callerCancellation.Token)
                        .AsTask();

                bool requestReachedWriteWait = SpinWait.SpinUntil(
                    () => GetPrivateField<int>(connection, "_pendingRequestCount") == 1,
                    TimeSpan.FromSeconds(5));
                await Assert.That(requestReachedWriteWait).IsTrue();
                await Assert.That(requestWriteStarted).IsFalse();

                await callerCancellation.CancelAsync();
                await Assert.That(async () => await sendTask.ConfigureAwait(false))
                    .Throws<OperationCanceledException>();
                await Assert.That(requestWriteStarted).IsFalse();
            }
            finally
            {
                writeLock.Release();
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ReceiveLoop_IdleLongerThanRequestTimeout_RemainsConnected(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(1) });

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken);

            await Assert.That(connection.IsConnected).IsTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ReceiveLoop_FailureAfterCapabilityHandshake_LogsError(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var logger = new CapturingLogger<KafkaConnection>();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                logger: logger);

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            await WriteInvalidFrameAsync(serverClient.GetStream(), cancellationToken);

            await WaitForReceiveLoopFailureAsync(logger, cancellationToken);

            await Assert.That(logger.Entries.Any(entry =>
                entry.Level == LogLevel.Error &&
                entry.Message.Contains("Error in receive loop", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ReceiveLoop_FailureAfterFirstResponse_LogsError(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var logger = new CapturingLogger<KafkaConnection>();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                logger: logger);

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            Task<ApiVersionsResponse> responseTask = connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                cancellationToken).AsTask();
            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);
            await responseTask.ConfigureAwait(false);

            await WriteInvalidFrameAsync(serverClient.GetStream(), cancellationToken);
            await WaitForReceiveLoopFailureAsync(logger, cancellationToken);

            await Assert.That(logger.Entries.Any(entry =>
                entry.Level == LogLevel.Error &&
                entry.Message.Contains("Error in receive loop", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ReceiveLoop_FailureAfterLateCancelledResponse_LogsError(
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            var logger = new CapturingLogger<KafkaConnection>();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                logger: logger);

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            using var callerCancellation = new CancellationTokenSource();
            Task<ApiVersionsResponse> responseTask = connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                callerCancellation.Token).AsTask();
            byte[] requestFrame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4, 4));
            await callerCancellation.CancelAsync();
            _ = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
                await responseTask.ConfigureAwait(false));

            await serverClient.GetStream().WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken);
            while (!logger.Entries.Any(entry =>
                       entry.Message.Contains("late response", StringComparison.OrdinalIgnoreCase)))
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
            }

            await WriteInvalidFrameAsync(serverClient.GetStream(), cancellationToken);
            await WaitForReceiveLoopFailureAsync(logger, cancellationToken);

            await Assert.That(logger.Entries.Any(entry =>
                entry.Level == LogLevel.Error &&
                entry.Message.Contains("Error in receive loop", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(20_000)]
    public async Task SendAsync_FetchWaitingForBufferMemory_SurvivesRequestTimeoutAndCompletes(
        CancellationToken cancellationToken)
    {
        // Issue #3816: a fetch response the broker already sent waits for fetch-buffer
        // memory while the application drains records. Neither the connection receive
        // timeout nor the request timeout may treat that local backpressure as silence.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                clientId: null,
                new ConnectionOptions { RequestTimeout = s_unreachableRequestTimeout },
                logger: null,
                ResponseBufferPool.Default,
                responseMemoryAdmissionsEnabled: true);

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            NetworkStream serverStream = serverClient.GetStream();

            using var memoryPool = new FetchBufferMemoryPool(64);
            IResponseMemoryReservation buffered = await memoryPool.ReserveAsync(64, cancellationToken);
            var request = new FetchRequest { ResponseMemoryPool = memoryPool };
            Task<FetchResponse> sendTask = connection.SendAsync<FetchRequest, FetchResponse>(
                request,
                apiVersion: 16,
                cancellationToken).AsTask();

            byte[] requestFrame = await ReadRequestFrameAsync(serverStream, cancellationToken);
            await Assert.That(BinaryPrimitives.ReadInt16BigEndian(requestFrame)).IsEqualTo((short)ApiKey.Fetch);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(requestFrame.AsSpan(4));
            await serverStream.WriteAsync(BuildEmptyFetchV16ResponseFrame(correlationId), cancellationToken);

            await WaitForResponseAdmissionWaitAsync(connection, sendTask, cancellationToken);

            // Expire both timeouts while the frame waits for admission.
            await ExpireRequestTimeoutDuringAdmissionWaitAsync(connection, correlationId, sendTask, cancellationToken);
            await ExpireReceiveTimeoutDuringAdmissionWaitAsync(connection);
            await Assert.That(sendTask.IsCompleted).IsFalse();
            await Assert.That(connection.IsConnected).IsTrue();

            buffered.Dispose();

            FetchResponse response = await sendTask.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await Assert.That(response.ErrorCode).IsEqualTo(ErrorCode.None);
            await Assert.That(connection.IsConnected).IsTrue();
            await Assert.That(GetPrivateField<int>(connection, "_responseAdmissionWaiting")).IsEqualTo(0);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendAsync_CallerCanceledRequest_DoesNotFailIdleConnectionAfterRequestTimeout(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) });

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);
            using var callerCancellation = new CancellationTokenSource();

            Task<ApiVersionsResponse> sendTask = connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                callerCancellation.Token).AsTask();

            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            await callerCancellation.CancelAsync();

            OperationCanceledException? thrown = await Assert.ThrowsAsync<OperationCanceledException>(async () => await sendTask.ConfigureAwait(false));
            await Assert.That(thrown!.CancellationToken).IsEqualTo(callerCancellation.Token);

            // Completion of the cancelled send synchronously removes its pending request.
            // The response path no longer touches the timer, so the stamped deadline
            // survives; a late timer callback must observe zero pending requests, go
            // dormant without expiring, and leave the connection alive.
            await Assert.That(GetPrivateField<int>(connection, "_pendingRequestCount")).IsEqualTo(0);
            InvokeReceiveTimeout(connection);

            await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(0);
            await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutArmed")).IsEqualTo(0);
            await Assert.That(connection.IsConnected).IsTrue();

            // A send after the timer went dormant must re-arm it, and a firing with the
            // deadline still in the future must keep it armed without expiring.
            using var secondCancellation = new CancellationTokenSource();
            Task<ApiVersionsResponse> secondSend = connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                secondCancellation.Token).AsTask();
            await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);

            await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutArmed")).IsEqualTo(1);
            InvokeReceiveTimeout(connection);
            await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutExpired")).IsEqualTo(0);
            await Assert.That(GetPrivateField<int>(connection, "_receiveTimeoutArmed")).IsEqualTo(1);
            await Assert.That(connection.IsConnected).IsTrue();

            await secondCancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await secondSend.ConfigureAwait(false));
            await connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2), cancellationToken);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task IsConnected_StreamAssignedBeforeConnectionReady_ReturnsFalse(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            using var clientSocket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            ValueTask<Socket> acceptTask = listener.AcceptSocketAsync(cancellationToken);
            await clientSocket.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            using Socket serverSocket = await acceptTask.ConfigureAwait(false);
            await using var stream = new NetworkStream(clientSocket, ownsSocket: false);
            await using var connection = new KafkaConnection(IPAddress.Loopback.ToString(), port);

            SetPrivateField(connection, "_socket", clientSocket);
            SetPrivateField(connection, "_stream", stream);

            await Assert.That(connection.IsConnected).IsFalse();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task Send_ConnectionNotOpen_ReportsThatNothingWasSent()
    {
        await using var connection = new KafkaConnection(IPAddress.Loopback.ToString(), 9092);
        var request = new ApiVersionsRequest();

        await Assert.That(() => connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(request, 3).AsTask())
            .Throws<ConnectionClosedBeforeSendException>();
        await Assert.That(() => connection.SendFireAndForgetAsync<ApiVersionsRequest, ApiVersionsResponse>(request, 3).AsTask())
            .Throws<ConnectionClosedBeforeSendException>();
        await Assert.That(() => connection.SendPipelinedAsync<ApiVersionsRequest, ApiVersionsResponse>(request, 3))
            .Throws<ConnectionClosedBeforeSendException>();
    }

    [Test]
    [Timeout(10_000)]
    public async Task ConnectAsync_AfterPipeSetup_IsConnectedTrue(CancellationToken cancellationToken)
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

            await Assert.That(connection.IsConnected).IsTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task ConnectAsync_ConfiguresTcpKeepAlive(CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Task<TcpClient> acceptTask = AcceptAndCompleteHandshakeAsync(listener, cancellationToken);
            await using var connection = new KafkaConnection(
                IPAddress.Loopback.ToString(),
                port,
                options: new ConnectionOptions
                {
                    TcpKeepAliveTime = TimeSpan.FromSeconds(10),
                    TcpKeepAliveInterval = TimeSpan.FromSeconds(2),
                    TcpKeepAliveRetryCount = 2
                });

            await connection.ConnectAsync(cancellationToken);
            using TcpClient serverClient = await acceptTask.ConfigureAwait(false);

            Socket socket = GetPrivateField<Socket>(connection, "_socket");

            await Assert.That(IsKeepAliveEnabled(socket)).IsTrue();
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendFireAndForgetAsync_WritesFrameToStream(CancellationToken cancellationToken)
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

            await connection.SendFireAndForgetAsync<ApiVersionsRequest, ApiVersionsResponse>(
                new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                apiVersion: 3,
                cancellationToken);

            byte[] frame = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(frame.AsSpan(4, 4));

            await Assert.That(frame.Length).IsGreaterThan(8);
            await Assert.That(correlationId).IsGreaterThan(0);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendFireAndForgetAsync_SingleBatchProduce_WritesValidSegmentedFrame(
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

            var batch = new RecordBatch
            {
                BaseOffset = 9,
                LastOffsetDelta = 0,
                BaseTimestamp = 4567,
                MaxTimestamp = 4567,
                Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
            };
            batch.SetPreEncodedRecords("borrowed-record-data"u8.ToArray());
            var request = new ProduceRequest
            {
                Acks = 0,
                TimeoutMs = 30_000,
                TopicData =
                [
                    new ProduceRequestTopicData
                    {
                        Name = "socket-topic",
                        PartitionData =
                        [
                            new ProduceRequestPartitionData
                            {
                                Index = 2,
                                Records = [batch]
                            }
                        ]
                    }
                ]
            };

            const short ApiVersion = 12;
            await connection.SendFireAndForgetAsync<ProduceRequest, ProduceResponse>(
                request,
                ApiVersion,
                cancellationToken);

            byte[] actual = await ReadRequestFrameAsync(serverClient.GetStream(), cancellationToken);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(actual.AsSpan(4));
            var expectedBuffer = new ArrayBufferWriter<byte>();
            var expectedWriter = new KafkaProtocolWriter(expectedBuffer);
            new RequestHeader
            {
                ApiKey = ApiKey.Produce,
                ApiVersion = ApiVersion,
                CorrelationId = correlationId,
                HeaderVersion = KafkaMessageMetadata<ProduceRequest, ProduceResponse>
                    .GetRequestHeaderVersion(ApiVersion)
            }.Write(ref expectedWriter);
            request.Write(ref expectedWriter, ApiVersion);

            await Assert.That(actual).IsEquivalentTo(expectedBuffer.WrittenSpan.ToArray());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Arguments(-1)]
    [Arguments(1_048_577)]
    public async Task SendSaslMessageAsync_InvalidResponseFrameSize_ThrowsKafkaExceptionBeforeRent(int responseSize)
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        await using var stream = new SaslResponseStream(responseSize);
        SetPrivateField(connection, "_stream", stream);

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () => await InvokeSaslHandshakeAsync(connection, CancellationToken.None).ConfigureAwait(false));

        await Assert.That(exception!.Message).Contains($"Invalid response frame size {responseSize}");
        await Assert.That(stream.BytesWritten).IsGreaterThan(0);
        await Assert.That(stream.ReadCalls).IsEqualTo(1);
    }

    [Test]
    public async Task WriteFailure_DisposeAsyncRunsFullStreamCleanup()
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        var stream = new ThrowingWriteStream();
        SetPrivateField(connection, "_stream", stream);

        (Task writeTask, SemaphoreSlim writeLock) = await StartFrameWriteAsync(connection);

        await Assert.That(async () => await writeTask)
            .Throws<IOException>()
            .WithMessageContaining("write failed");

        // A faulted frame write may have left partial bytes on the wire: the connection
        // must abort itself and release the write lock.
        await Assert.That(GetPrivateField<int>(connection, "_disposed")).IsNotEqualTo(0);
        await Assert.That(writeLock.CurrentCount).IsEqualTo(1);

        await connection.DisposeAsync();

        await Assert.That(stream.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task FrameWrite_StreamAcceptsFrameSynchronously_CompletesWithoutSuspending()
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        var stream = new MemoryStream();
        SetPrivateField(connection, "_stream", stream);

        (Task writeTask, SemaphoreSlim writeLock) = await StartFrameWriteAsync(connection);

        // A frame the socket takes in one go must complete inline, so the send path can skip
        // the timeout and abandonment machinery (and its Task) entirely.
        await Assert.That(writeTask.IsCompletedSuccessfully).IsTrue();
        await Assert.That(stream.Length).IsEqualTo(4);
        await Assert.That(writeLock.CurrentCount).IsEqualTo(1);
        await Assert.That(GetPrivateField<int>(connection, "_disposed")).IsEqualTo(0);
    }

    [Test]
    public async Task AcquireWriteLock_CancelledTokenAndFreeLock_ThrowsWithoutTakingLock()
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        SemaphoreSlim writeLock = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.That(async () => await InvokeAcquireWriteLockAsync(connection, cts.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(writeLock.CurrentCount).IsEqualTo(1);
    }

    [Test]
    public async Task AcquireWriteLock_HeldLock_WaitsForReleaseOrCancellation()
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        SemaphoreSlim writeLock = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");

        await InvokeAcquireWriteLockAsync(connection, CancellationToken.None);
        await Assert.That(writeLock.CurrentCount).IsEqualTo(0);

        using var cts = new CancellationTokenSource();
        Task cancelledWait = InvokeAcquireWriteLockAsync(connection, cts.Token);
        Task releasedWait = InvokeAcquireWriteLockAsync(connection, CancellationToken.None);
        await Assert.That(cancelledWait.IsCompleted).IsFalse();
        await Assert.That(releasedWait.IsCompleted).IsFalse();

        cts.Cancel();
        await Assert.That(async () => await cancelledWait).Throws<OperationCanceledException>();
        await Assert.That(releasedWait.IsCompleted).IsFalse();

        writeLock.Release();
        await releasedWait;
        await Assert.That(writeLock.CurrentCount).IsEqualTo(0);
        writeLock.Release();
    }

    [Test]
    public async Task WriteTimeout_AbandonedWriteCompletes_ConnectionStaysUsable()
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        var stream = new PendingWriteStream();
        SetPrivateField(connection, "_stream", stream);

        (Task writeTask, SemaphoreSlim writeLock) = await StartFrameWriteAsync(connection);
        await Assert.That(writeTask.IsCompleted).IsFalse();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // The caller's timeout fires while the frame is in flight: the wait is abandoned,
        // but the socket write itself must never be cancelled mid-frame.
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await InvokeAwaitFrameWriteAsync(connection, writeTask, callerOwnsTimeout: true, cts.Token));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(exception.Message).Contains("Flush timeout");

        await Assert.That(writeTask.IsCompleted).IsFalse();
        await Assert.That(GetPrivateField<int>(connection, "_disposed")).IsEqualTo(0);

        // The stalled write drains after the caller gave up: the frame is intact, so the
        // connection stays frame-aligned and usable instead of being torn down.
        stream.CompletePendingWrite();
        await writeTask;

        await Assert.That(GetPrivateField<int>(connection, "_disposed")).IsEqualTo(0);
        await Assert.That(writeLock.CurrentCount).IsEqualTo(1);
    }

    [Test]
    [Arguments(AbandonedWriteReason.CallerOwnedTimeout)]
    [Arguments(AbandonedWriteReason.Cancellation)]
    [Arguments(AbandonedWriteReason.RequestTimeout)]
    public async Task WriteTimeout_AbandonedWriteCompletes_LateResponseIsNotLoggedAsUnknown(AbandonedWriteReason reason)
    {
        var logger = new CapturingLogger<KafkaConnection>();
        await using var connection = new KafkaConnection(
            "localhost",
            9092,
            clientId: null,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromMilliseconds(50) },
            logger: logger,
            responseBufferPool: ResponseBufferPool.Default,
            // Wait for the abandoned write itself, so the grace period cannot expire and abort
            // the connection before the test completes the write.
            waitForAbandonedWriteAsync: static (writeTask, _) => writeTask);
        var stream = new PendingWriteStream();
        SetPrivateField(connection, "_stream", stream);

        (Task writeTask, _) = await StartFrameWriteAsync(connection);
        using var cts = new CancellationTokenSource();
        if (reason != AbandonedWriteReason.RequestTimeout)
        {
            cts.Cancel();
        }

        // The caller gives up while its frame is still being written (correlation id 1). With
        // RequestTimeout the token stays live and the connection's own write timeout elapses.
        await Assert.That(async () =>
                await InvokeAwaitFrameWriteAsync(
                    connection,
                    writeTask,
                    callerOwnsTimeout: reason == AbandonedWriteReason.CallerOwnedTimeout,
                    cts.Token))
            .ThrowsException();

        // The frame still reaches the broker, which answers it after the caller is gone.
        stream.CompletePendingWrite();
        await writeTask;
        InvokeDispatchResponse(connection, correlationId: 1);

        await Assert.That(logger.Entries.Any(static entry =>
            entry.Level == LogLevel.Debug &&
            entry.Message.Contains("late response for cancelled/timed-out correlation ID 1", StringComparison.Ordinal))).IsTrue();
        await Assert.That(logger.Entries.Any(static entry =>
            entry.Message.Contains("unknown correlation ID", StringComparison.Ordinal))).IsFalse();
    }

    public enum AbandonedWriteReason
    {
        CallerOwnedTimeout,
        Cancellation,
        RequestTimeout,
    }

    [Test]
    public async Task DispatchResponse_CorrelationIdNeverIssued_LogsUnknownAtWarning()
    {
        var logger = new CapturingLogger<KafkaConnection>();
        await using var connection = new KafkaConnection("localhost", 9092, logger: logger);

        InvokeDispatchResponse(connection, correlationId: 42);

        await Assert.That(logger.Entries.Any(static entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("unknown correlation ID 42", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    [Timeout(10_000)]
    public async Task SendAsync_CancelledBeforeWriteStarts_DoesNotRememberCorrelationId(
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

            // Hold the write lock so the request is cancelled while waiting to write: no byte
            // of it reaches the broker, so no response can arrive for it.
            SemaphoreSlim writeLock = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");
            await writeLock.WaitAsync(cancellationToken);
            try
            {
                using var callerCancellation = new CancellationTokenSource();
                Task<ApiVersionsResponse> sendTask = connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    new ApiVersionsRequest { ClientSoftwareName = "test", ClientSoftwareVersion = "1.0" },
                    apiVersion: 3,
                    callerCancellation.Token).AsTask();
                await callerCancellation.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(async () => await sendTask.ConfigureAwait(false));
            }
            finally
            {
                writeLock.Release();
            }

            CancelledCorrelationIdTracker tracker =
                GetPrivateField<CancelledCorrelationIdTracker>(connection, "_cancelledCorrelationIds");
            await Assert.That(tracker.QueuedCount).IsEqualTo(0);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Timeout(5_000)]
    public async Task WriteTimeout_BorrowedWrite_AbortsAndWaitsForWriteCompletion(
        CancellationToken cancellationToken)
    {
        await using var connection = new KafkaConnection("localhost", 9092);
        var writeCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Task waitTask = InvokeAwaitBorrowedFrameWriteAsync(
                connection,
                writeCompletion.Task,
                callerOwnsTimeout: true,
                cts.Token)
            .AsTask();

        // Unlike a copied frame, a borrowed payload cannot outlive its producer resource pin.
        // The timeout aborts the connection immediately but stays pending until the send unwinds.
        await Assert.That(GetPrivateField<int>(connection, "_disposed")).IsNotEqualTo(0);
        await Assert.That(waitTask.IsCompleted).IsFalse();

        writeCompletion.SetResult();

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await waitTask.WaitAsync(cancellationToken));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(exception.Message).Contains("Flush timeout");
    }

    [Test]
    [Timeout(5_000)]
    public async Task WriteTimeout_AbandonedWriteStuckPastGracePeriod_AbortsConnectionAndReleasesWriteLock(
        CancellationToken cancellationToken)
    {
        var graceWaitStarted = new TaskCompletionSource();
        var expireGracePeriod = new TaskCompletionSource();
        await using var connection = new KafkaConnection(
            "localhost",
            9092,
            clientId: null,
            options: new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) },
            logger: null,
            responseBufferPool: ResponseBufferPool.Default,
            waitForAbandonedWriteAsync: (_, _) =>
            {
                graceWaitStarted.TrySetResult();
                return expireGracePeriod.Task;
            });
        var stream = new PendingWriteStream();
        SetPrivateField(connection, "_stream", stream);

        (Task writeTask, SemaphoreSlim writeLock) = await StartFrameWriteAsync(connection);
        await Assert.That(writeTask.IsCompleted).IsFalse();

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.That(async () =>
                await InvokeAwaitFrameWriteAsync(connection, writeTask, callerOwnsTimeout: true, cts.Token))
            .Throws<KafkaException>()
            .WithMessageContaining("Flush timeout");

        await graceWaitStarted.Task.WaitAsync(cancellationToken);
        expireGracePeriod.SetException(new TimeoutException("controlled grace-period expiry"));
        await stream.Disposed.WaitAsync(cancellationToken);
        await Assert.That(async () => await writeTask)
            .Throws<IOException>()
            .WithMessageContaining("write aborted");

        await Assert.That(GetPrivateField<int>(connection, "_disposed")).IsNotEqualTo(0);
        await Assert.That(stream.DisposeCount).IsEqualTo(1);
        await Assert.That(writeTask.IsFaulted).IsTrue();
        await Assert.That(writeLock.CurrentCount).IsEqualTo(1);
    }

    [Test]
    public async Task BuildRemoteCertificateValidationCallback_WhenHostNameValidationDisabled_IgnoresNameMismatchOnly()
    {
        await using var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions
            {
                TlsConfig = new TlsConfig
                {
                    ValidateServerCertificateHostName = false
                }
            });

        RemoteCertificateValidationCallback? callback = InvokeBuildRemoteCertificateValidationCallback(connection);

        await Assert.That(callback).IsNotNull();
        await Assert.That(callback!(connection, null, null, SslPolicyErrors.RemoteCertificateNameMismatch)).IsTrue();
        await Assert.That(callback(
                connection,
                null,
                null,
                SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors))
            .IsFalse();
    }

    [Test]
    public async Task DisposeFailedTlsStreamAsync_DisposesTlsAndInnerStreams()
    {
        var innerStream = new DisposeTrackingStream();
        var sslStream = new SslStream(innerStream, leaveInnerStreamOpen: false);

        await KafkaConnection.DisposeFailedTlsStreamAsync(sslStream);

        await Assert.That(innerStream.DisposeCount).IsEqualTo(1);
    }

    [Test]
    public async Task DisposeFailedTlsStreamAsync_DisposalFailureDoesNotReplaceHandshakeFailure()
    {
        var innerStream = new ThrowingDisposeStream();
        var sslStream = new SslStream(innerStream, leaveInnerStreamOpen: false);

        await KafkaConnection.DisposeFailedTlsStreamAsync(sslStream);

        await Assert.That(innerStream.DisposeAttempted).IsTrue();
    }

    [Test]
    public async Task BuildRemoteCertificateValidationCallback_WhenHostNameValidationEnabledWithoutCustomPolicy_ReturnsNull()
    {
        await using var connection = new KafkaConnection(
            "localhost",
            9092,
            options: new ConnectionOptions { TlsConfig = new TlsConfig() });

        RemoteCertificateValidationCallback? callback = InvokeBuildRemoteCertificateValidationCallback(connection);

        await Assert.That(callback).IsNull();
    }

    [Test]
    public async Task ApplyServerCertificateHostNamePolicy_WhenEnabled_PreservesNameMismatch()
    {
        const SslPolicyErrors Errors =
            SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors;

        SslPolicyErrors result = KafkaConnection.ApplyServerCertificateHostNamePolicy(
            Errors,
            validateServerCertificateHostName: true);

        await Assert.That(result).IsEqualTo(Errors);
    }

    [Test]
    public async Task ApplyServerCertificateHostNamePolicy_WhenDisabled_RemovesOnlyNameMismatch()
    {
        const SslPolicyErrors Errors =
            SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors;

        SslPolicyErrors result = KafkaConnection.ApplyServerCertificateHostNamePolicy(
            Errors,
            validateServerCertificateHostName: false);

        await Assert.That(result).IsEqualTo(SslPolicyErrors.RemoteCertificateChainErrors);
    }

    [Test]
    public async Task ApplyServerCertificateHostNamePolicy_WhenDisabled_AcceptsNameMismatchOnly()
    {
        SslPolicyErrors result = KafkaConnection.ApplyServerCertificateHostNamePolicy(
            SslPolicyErrors.RemoteCertificateNameMismatch,
            validateServerCertificateHostName: false);

        await Assert.That(result).IsEqualTo(SslPolicyErrors.None);
    }

    private static byte[] BuildEmptyFetchV16ResponseFrame(int correlationId)
    {
        var bodyBuffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(bodyBuffer);
        writer.WriteEmptyTaggedFields(); // response header v1
        writer.WriteInt32(0); // throttle_time_ms
        writer.WriteInt16((short)ErrorCode.None);
        writer.WriteInt32(0); // session_id
        writer.WriteUnsignedVarInt(1); // responses: empty compact array
        writer.WriteEmptyTaggedFields();

        byte[] frame = new byte[8 + bodyBuffer.WrittenCount];
        BinaryPrimitives.WriteInt32BigEndian(frame, frame.Length - 4);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), correlationId);
        bodyBuffer.WrittenSpan.CopyTo(frame.AsSpan(8));
        return frame;
    }

    internal static byte[] BuildApiVersionsV3ResponseFrame(int correlationId)
    {
        var bodyBuffer = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(bodyBuffer);
        writer.WriteInt16(0);
        writer.WriteUnsignedVarInt(2);
        writer.WriteInt16((short)ApiKey.ApiVersions);
        writer.WriteInt16(0);
        writer.WriteInt16(3);
        writer.WriteEmptyTaggedFields();
        writer.WriteInt32(0);
        writer.WriteEmptyTaggedFields();

        byte[] frame = new byte[8 + bodyBuffer.WrittenCount];
        BinaryPrimitives.WriteInt32BigEndian(frame, frame.Length - 4);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), correlationId);
        bodyBuffer.WrittenSpan.CopyTo(frame.AsSpan(8));
        return frame;
    }

    private static async Task<TcpClient> AcceptAndCompleteHandshakeAsync(
        TcpListener listener,
        CancellationToken cancellationToken)
    {
        TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NetworkStream stream = client.GetStream();
            byte[] request = await ReadRequestFrameAsync(stream, cancellationToken).ConfigureAwait(false);
            await Assert.That(BinaryPrimitives.ReadInt16BigEndian(request))
                .IsEqualTo((short)ApiKey.ApiVersions);
            int correlationId = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4));
            await stream.WriteAsync(
                BuildApiVersionsV3ResponseFrame(correlationId),
                cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async Task<byte[]> ReadRequestFrameAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        byte[] lengthBuffer = new byte[4];
        await stream.ReadExactlyAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);

        int frameLength = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
        byte[] frameBuffer = new byte[frameLength];
        await stream.ReadExactlyAsync(frameBuffer, cancellationToken).ConfigureAwait(false);
        return frameBuffer;
    }

    private static async Task WriteInvalidFrameAsync(
        NetworkStream stream,
        CancellationToken cancellationToken)
    {
        byte[] invalidLength = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(invalidLength, int.MaxValue);
        await stream.WriteAsync(invalidLength, cancellationToken).ConfigureAwait(false);
    }

    private static async Task WaitForReceiveLoopFailureAsync(
        CapturingLogger<KafkaConnection> logger,
        CancellationToken cancellationToken)
    {
        while (!logger.Entries.Any(entry =>
                   entry.Message.Contains("Error in receive loop", StringComparison.Ordinal) ||
                   entry.Message.Contains("before first response", StringComparison.Ordinal)))
        {
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly object _gate = new();
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get
            {
                lock (_gate)
                {
                    return _entries.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
            }
        }
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    [Test]
    public async Task DisposeAsync_ConcurrentCalls_DoesNotThrow()
    {
        var connection = new KafkaConnection("localhost", 9092);

        // Launch many concurrent disposal calls to exercise the atomic guard
        int threadCount = Math.Max(2, Environment.ProcessorCount);
        var tasks = new Task[threadCount];
        using var barrier = new Barrier(tasks.Length);

        for (int i = 0; i < tasks.Length; i++)
        {
            tasks[i] = Task.Run(async () =>
            {
                barrier.SignalAndWait();
                await connection.DisposeAsync();
            });
        }

        // All concurrent disposals should complete without throwing
        await Task.WhenAll(tasks);
    }

    private static void SetPrivateField<T>(KafkaConnection connection, string name, T value)
    {
        FieldInfo? field = typeof(KafkaConnection).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        if (field is null)
        {
            throw new InvalidOperationException($"Field '{name}' was not found.");
        }

        field.SetValue(connection, value);
    }

    private static async ValueTask InvokeSaslHandshakeAsync(KafkaConnection connection, CancellationToken cancellationToken)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "SendSaslMessageAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("SendSaslMessageAsync was not found.");
        }

        MethodInfo genericMethod = method.MakeGenericMethod(typeof(SaslHandshakeRequest), typeof(SaslHandshakeResponse));
        object? result = genericMethod.Invoke(connection,
        [
            new SaslHandshakeRequest { Mechanism = "PLAIN" },
            (short)1,
            cancellationToken
        ]);

        await ((ValueTask<SaslHandshakeResponse>)result!).ConfigureAwait(false);
    }

    private static async Task<(Task WriteTask, SemaphoreSlim WriteLock)> StartFrameWriteAsync(KafkaConnection connection)
    {
        // WriteFrameHoldingLockAsync expects the caller to have acquired the write lock;
        // it releases the lock and returns the pooled buffer itself.
        SemaphoreSlim writeLock = GetPrivateField<SemaphoreSlim>(connection, "_writeLock");
        await writeLock.WaitAsync();

        byte[] buffer = DekafPools.SerializationBuffers.Rent(16);
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "WriteFrameHoldingLockAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("WriteFrameHoldingLockAsync was not found.");
        }

        Task writeTask = ((ValueTask)method.Invoke(connection, [buffer, 4, false, null])!).AsTask();
        return (writeTask, writeLock);
    }

    private static Task InvokeAcquireWriteLockAsync(KafkaConnection connection, CancellationToken cancellationToken)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "AcquireWriteLockAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("AcquireWriteLockAsync was not found.");
        }

        try
        {
            return ((ValueTask)method.Invoke(connection, [cancellationToken])!).AsTask();
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            return Task.FromException(ex.InnerException);
        }
    }

    private static async ValueTask InvokeAwaitFrameWriteAsync(
        KafkaConnection connection,
        Task writeTask,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken,
        CancellationToken shutdownToken = default)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "AwaitFrameWriteAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("AwaitFrameWriteAsync was not found.");
        }

        object? result = method.Invoke(connection, [writeTask, 1, callerOwnsTimeout, cancellationToken, shutdownToken]);
        await ((ValueTask)result!).ConfigureAwait(false);
    }

    private static void InvokeDispatchResponse(KafkaConnection connection, int correlationId)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "DispatchResponse",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("DispatchResponse was not found.");
        }

        method.Invoke(connection, [correlationId, new PooledResponseBuffer([], 0, isPooled: false), null, false]);
    }

    private static async ValueTask InvokeAwaitBorrowedFrameWriteAsync(
        KafkaConnection connection,
        Task writeTask,
        bool callerOwnsTimeout,
        CancellationToken cancellationToken,
        CancellationToken shutdownToken = default)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "AwaitBorrowedFrameWriteAsync",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("AwaitBorrowedFrameWriteAsync was not found.");
        }

        object? result = method.Invoke(connection, [writeTask, 1, callerOwnsTimeout, cancellationToken, shutdownToken]);
        await ((ValueTask)result!).ConfigureAwait(false);
    }

    private static RemoteCertificateValidationCallback? InvokeBuildRemoteCertificateValidationCallback(
        KafkaConnection connection)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "BuildRemoteCertificateValidationCallback",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("BuildRemoteCertificateValidationCallback was not found.");
        }

        return (RemoteCertificateValidationCallback?)method.Invoke(connection, null);
    }

    private static void InvokeReceiveTimeout(KafkaConnection connection)
    {
        MethodInfo? method = typeof(KafkaConnection).GetMethod(
            "OnReceiveTimeout",
            BindingFlags.NonPublic | BindingFlags.Instance);
        if (method is null)
        {
            throw new InvalidOperationException("OnReceiveTimeout was not found.");
        }

        method.Invoke(connection, null);
    }

    private static T GetPrivateField<T>(KafkaConnection connection, string name)
    {
        FieldInfo? field = typeof(KafkaConnection).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
        if (field is null)
        {
            throw new InvalidOperationException($"Field '{name}' was not found.");
        }

        return (T)field.GetValue(connection)!;
    }

    private static bool IsKeepAliveEnabled(Socket socket)
    {
        object? option = socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive);
        return option switch
        {
            int value => value != 0,
            bool value => value,
            byte[] bytes when bytes.Length >= sizeof(int) => BitConverter.ToInt32(bytes) != 0,
            byte[] bytes when bytes.Length > 0 => bytes[0] != 0,
            _ => false
        };
    }

    private sealed class SaslResponseStream(int responseSize) : Stream
    {
        private readonly MemoryStream _response = CreateSizePrefixStream(responseSize);

        public int BytesWritten
        {
            get; private set;
        }
        public int ReadCalls
        {
            get; private set;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _response.Length;

        public override long Position
        {
            get
            {
                return _response.Position;
            }
            set
            {
                throw new NotSupportedException();
            }
        }

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            return _response.Read(buffer, offset, count);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadCalls++;
            return _response.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            BytesWritten += count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            BytesWritten += buffer.Length;
            return ValueTask.CompletedTask;
        }

        private static MemoryStream CreateSizePrefixStream(int responseSize)
        {
            byte[] buffer = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buffer, responseSize);
            return new MemoryStream(buffer);
        }
    }

    private sealed class PendingWriteStream : Stream
    {
        private readonly TaskCompletionSource _pendingWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public Task Disposed => _disposed.Task;

        public void CompletePendingWrite()
        {
            _pendingWrite.TrySetResult();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get
            {
                throw new NotSupportedException();
            }
            set
            {
                throw new NotSupportedException();
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            return _pendingWrite.Task;
        }

        // Deliberately ignores cancellationToken: models an in-flight socket send stalled
        // on a full TCP window, which the connection must never cancel mid-frame.
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return new(_pendingWrite.Task);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                Interlocked.Increment(ref _disposeCount);
                _pendingWrite.TrySetException(new IOException("write aborted"));
                _disposed.TrySetResult();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class DisposeTrackingStream : MemoryStream
    {
        public int DisposeCount
        {
            get; private set;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
            }

            base.Dispose(disposing);
        }
    }

    private sealed class ThrowingDisposeStream : MemoryStream
    {
        public bool DisposeAttempted
        {
            get; private set;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
            {
                DisposeAttempted = true;
                throw new IOException("dispose failed");
            }
        }

        public override async ValueTask DisposeAsync()
        {
            DisposeAttempted = true;
            await base.DisposeAsync();
            throw new IOException("dispose failed");
        }
    }

    private sealed class ThrowingWriteStream : Stream
    {
        public int DisposeCount
        {
            get; private set;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get
            {
                throw new NotSupportedException();
            }
            set
            {
                throw new NotSupportedException();
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            throw new IOException("write failed");
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromException(new IOException("write failed"));
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisposeCount++;
            }

            base.Dispose(disposing);
        }
    }
}
