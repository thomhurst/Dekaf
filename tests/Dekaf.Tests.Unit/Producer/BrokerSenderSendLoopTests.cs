using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using System.Threading.Channels;
using System.Threading.Tasks.Sources;
using Dekaf.Compression;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Security.Sasl;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Behavioral tests for BrokerSender's send loop, verifying:
/// - Response completion wakes the send loop (via event channel, not Task.WhenAny)
/// - In-flight request limiting via _pendingResponses.Count
/// - Fire-and-forget (Acks.None) path doesn't track in-flight
/// - Faulted responses wake the send loop
///
/// These tests use controllable mock connections to verify send loop timing behavior.
/// Synchronization uses deterministic TCS signals from mock callbacks, not Task.Delay.
/// </summary>
public sealed class BrokerSenderSendLoopTests : ScriptedProduceResponseFixture
{
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_AuthenticationFailure_FailsBatchWithoutRetry(
        CancellationToken cancellationToken)
    {
        var authenticationFailure = new AuthenticationException(
            ErrorCode.SaslAuthenticationFailed,
            "revoked credential");
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
                ValueTask.FromException<IKafkaConnection>(authenticationFailure));
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
                ValueTask.FromException<IKafkaConnection>(authenticationFailure));

        ProducerOptions options = CreateOptions(
            deliveryTimeoutMs: 20_000,
            requestTimeoutMs: 5_000,
            saslMechanism: SaslMechanism.ScramSha256);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledgement = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) => acknowledgement.TrySetResult(error));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception? observed = await acknowledgement.Task.WaitAsync(cancellationToken);
            await Assert.That(observed).IsSameReferenceAs(authenticationFailure);
            await pool.Received(1).GetConnectionAsync(1, Arg.Any<CancellationToken>());
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TlsAuthenticationFailure_FailsBatchWithoutRetry(
        CancellationToken cancellationToken)
    {
        var authenticationFailure = AuthenticationException.FromTlsHandshake(
            "TLS handshake failed: certificate chain validation failed",
            new System.Security.Authentication.AuthenticationException("certificate rejected"));
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
                ValueTask.FromException<IKafkaConnection>(authenticationFailure));
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IKafkaConnection>>(_ =>
                ValueTask.FromException<IKafkaConnection>(authenticationFailure));

        ProducerOptions options = CreateOptions(
            deliveryTimeoutMs: 20_000,
            requestTimeoutMs: 5_000,
            useTls: true);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledgement = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) => acknowledgement.TrySetResult(error));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception? observed = await acknowledgement.Task.WaitAsync(cancellationToken);
            await Assert.That(observed).IsSameReferenceAs(authenticationFailure);
            await pool.Received(1).GetConnectionAsync(1, Arg.Any<CancellationToken>());
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendLoop_SteadyStateTraceMarkers_FollowDeliveryDiagnosticsOption(
        bool enableDeliveryDiagnostics,
        CancellationToken cancellationToken)
    {
        // The per-batch C/S/W/R lifecycle markers cost an Interlocked increment each, so the
        // sender records them only when delivery diagnostics are enabled.
        var response = new TaskCompletionSource<ProduceResponse>();
        response.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
        var connection = new TestKafkaConnection();
        ScriptedProduceResponses scripted = RegisterScript(new Queue<TaskCompletionSource<ProduceResponse>>([response]));
        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted.Dequeue());
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions(
            acks: Acks.Leader,
            enableIdempotence: false,
            enableDeliveryDiagnostics: enableDeliveryDiagnostics);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        ReadyBatch batch = CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0);
        var traceAtAcknowledgement = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) => traceAtAcknowledgement.TrySetResult(batch.DiagTrace),
            traceBatchLifecycle: null);
        CancellationToken guarded = GuardUnscriptedSends(cancellationToken);

        try
        {
            await Assert.That(sender.TraceBatchLifecycle).IsEqualTo(enableDeliveryDiagnostics);

            sender.Enqueue(batch);
            string trace = await traceAtAcknowledgement.Task.WaitAsync(guarded);

            if (enableDeliveryDiagnostics)
            {
                await Assert.That(trace).Contains("C");
                await Assert.That(trace).Contains("S");
                await Assert.That(trace).Contains("W");
                await Assert.That(trace).Contains("R");
            }
            else
            {
                await Assert.That(trace.IndexOfAny(['C', 'S', 'G', 'W', 'R'])).IsEqualTo(-1);
            }
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task AuthenticationFailure_FromSaslOverTls_RemainsRetriable()
    {
        var authenticationFailure = new AuthenticationException("OAuth token has expired");
        ProducerOptions options = CreateOptions(
            saslMechanism: SaslMechanism.OAuthBearer,
            useTls: true);

        bool isFatal = BrokerSender.IsFatalAuthenticationFailure(authenticationFailure, options);

        await Assert.That(isFatal).IsFalse();
    }

    [Test]
    public async Task DeliveryLatencyOrigin_SealWithinLinger_UsesSealNotCreation()
    {
        // Sealing within the configured linger: the origin stays the seal, so opted-in
        // batching delay never reads as queueing to the window governor. Keep the deadline
        // far beyond any scheduler pause so suite load cannot change the branch under test.
        ReadyBatch readyBatch = CreateReadyBatchSealedAfter(
            creationAgeTicks: Stopwatch.Frequency / 10,
            lingerMs: 60_000);

        try
        {
            long originTimestamp = BrokerSender.GetOldestBatchOriginTimestamp([readyBatch], 1);

            await Assert.That(readyBatch.GovernedOriginTicks)
                .IsEqualTo(readyBatch.StopwatchSealedTicks);
            await Assert.That(originTimestamp).IsEqualTo(readyBatch.StopwatchSealedTicks);
        }
        finally
        {
            readyBatch.TrySetMemoryReleased();
            readyBatch.Fail(new InvalidOperationException("test cleanup"));
        }
    }

    [Test]
    public async Task DeliveryLatencyOrigin_SealStalledPastLinger_UsesLingerDeadline()
    {
        // Sealing stalled past the linger deadline (admission-flush stall, drain starvation):
        // the overrun is delay the caller pays, so the origin becomes the linger deadline
        // rather than the late seal that would hide it from the window governor.
        const int LingerMs = 10;
        ReadyBatch readyBatch = CreateReadyBatchSealedAfter(
            creationAgeTicks: Stopwatch.Frequency / 10,
            LingerMs);
        long lingerTicks = LingerMs * Stopwatch.Frequency / 1_000;

        try
        {
            long originTimestamp = BrokerSender.GetOldestBatchOriginTimestamp([readyBatch], 1);

            await Assert.That(originTimestamp)
                .IsEqualTo(readyBatch.StopwatchCreatedTicks + lingerTicks);
            await Assert.That(originTimestamp).IsLessThan(readyBatch.StopwatchSealedTicks);
        }
        finally
        {
            readyBatch.TrySetMemoryReleased();
            readyBatch.Fail(new InvalidOperationException("test cleanup"));
        }
    }

    private static ReadyBatch CreateReadyBatchSealedAfter(long creationAgeTicks, int lingerMs)
    {
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            LingerMs = lingerMs,
            DeliveryLatencyTargetMs = 10
        };
        var partitionBatch = new PartitionBatch(new TopicPartition("test-topic", 0), options);
        long simulatedCreationTimestamp = Stopwatch.GetTimestamp() - creationAgeTicks;
        typeof(PartitionBatch)
            .GetField("_createdStopwatchTimestamp", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(partitionBatch, simulatedCreationTimestamp);
        RecordAppendResult appendResult = partitionBatch.TryAppendFromSpans(
            timestamp: 0,
            keyData: ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            valueData: [1],
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            estimatedSize: 1);
        if (!appendResult.Success)
        {
            throw new InvalidOperationException("Test batch append failed.");
        }

        return partitionBatch.Complete()!;
    }

    private sealed class TrackingPipelinedResponseSource : IPipelinedResponseSource<ProduceResponse>
    {
        public int AbandonCalls;

        public void Abandon(short token)
        {
            Interlocked.Increment(ref AbandonCalls);
        }

        public ProduceResponse GetResult(short token)
        {
            throw new InvalidOperationException();
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return ValueTaskSourceStatus.Pending;
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendFailure_AfterPipelinedResponseAcquired_IsAbandoned(
        CancellationToken cancellationToken)
    {
        var responseSource = new TrackingPipelinedResponseSource();
        var connection = new TestKafkaConnection { PipelinedResponseSource = responseSource };
        (IConnectionPool pool, TaskCompletionSource<int> _) = CreateScaleTrackingPool(connection);
        ProducerOptions options = CreateOptions(retryBackoffMs: 60_000, retryBackoffMaxMs: 60_000);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            onPipelinedResponseAcquired: () => throw new InvalidOperationException("test"));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            await WaitUntilAsync(
                () => Volatile.Read(ref responseSource.AbandonCalls) == 1,
                cancellationToken);

            await Assert.That(Volatile.Read(ref responseSource.AbandonCalls)).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task ShouldMicroLinger_TransactionalAwaitedBatch_ReturnsFalse()
    {
        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition("test-topic", 0),
            new RecordBatch(),
            completionSourcesArray: null,
            completionSourcesCount: 1,
            dataSize: 1,
            recordCount: 1);

        bool shouldLinger = BrokerSender.ShouldMicroLinger([batch], 1, isTransactional: true);

        await Assert.That(shouldLinger).IsFalse();
    }

    [Test]
    public async Task ShouldMicroLinger_FireAndForgetOrPlainProducer_ReturnsTrue()
    {
        var fireAndForget = new ReadyBatch();
        fireAndForget.Initialize(
            new TopicPartition("test-topic", 0),
            new RecordBatch(),
            completionSourcesArray: null,
            completionSourcesCount: 0,
            dataSize: 1,
            recordCount: 1);
        var awaited = new ReadyBatch();
        awaited.Initialize(
            new TopicPartition("test-topic", 1),
            new RecordBatch(),
            completionSourcesArray: null,
            completionSourcesCount: 1,
            dataSize: 1,
            recordCount: 1);

        await Assert.That(BrokerSender.ShouldMicroLinger([fireAndForget], 1, isTransactional: true))
            .IsTrue();
        await Assert.That(BrokerSender.ShouldMicroLinger([awaited], 1, isTransactional: false))
            .IsTrue();
        await Assert.That(BrokerSender.ShouldMicroLinger([awaited, awaited], 2, isTransactional: true))
            .IsTrue();
    }

    [Test]
    public async Task IsMatchingResponsePartition_RequiresExactTopicPartition()
    {
        var expected = new TopicPartition("test-topic", 2);
        var topicId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

        await Assert.That(BrokerSender.IsMatchingResponsePartition(
            expected,
            apiVersion: 12,
            expectedTopicId: Guid.Empty,
            responseTopic: new ProduceResponseTopicData { Name = "test-topic" },
            responsePartition: 2)).IsTrue();
        await Assert.That(BrokerSender.IsMatchingResponsePartition(
            expected,
            apiVersion: 12,
            expectedTopicId: Guid.Empty,
            responseTopic: new ProduceResponseTopicData { Name = "test-topic" },
            responsePartition: 3)).IsFalse();
        await Assert.That(BrokerSender.IsMatchingResponsePartition(
            expected,
            apiVersion: 12,
            expectedTopicId: Guid.Empty,
            responseTopic: new ProduceResponseTopicData { Name = "other-topic" },
            responsePartition: 2)).IsFalse();
        await Assert.That(BrokerSender.IsMatchingResponsePartition(
            expected,
            apiVersion: 13,
            expectedTopicId: topicId,
            responseTopic: new ProduceResponseTopicData { TopicId = topicId },
            responsePartition: 2)).IsTrue();
    }

    [Test]
    public async Task ShouldPublishResponseReadyEvent_DepthOneUsesDirectSignalOnly()
    {
        await Assert.That(BrokerSender.ShouldPublishResponseReadyEvent(totalMaxInFlight: 1))
            .IsFalse();
        await Assert.That(BrokerSender.ShouldPublishResponseReadyEvent(totalMaxInFlight: 2))
            .IsTrue();
    }

    [Test]
    public async Task SelectPendingResponseWaitMs_UsesRequestDeadline()
    {
        await Assert.That(BrokerSender.SelectPendingResponseWaitMs(nextWakeupMs: 30_000))
            .IsEqualTo(30_000);
        await Assert.That(BrokerSender.SelectPendingResponseWaitMs(nextWakeupMs: 0))
            .IsEqualTo(1);
    }

    [Test]
    public async Task SenderRetryReady_WakesNoPendingCarryOverWait(CancellationToken cancellationToken)
    {
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(
            Substitute.For<IConnectionPool>(),
            options,
            accumulator,
            static (_, _, _, _, _) =>
            {
            });

        try
        {
            MethodInfo waitMethod = typeof(BrokerSender).GetMethod(
                "WaitForNoPendingCarryOverAsync",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var senderRetryReady = (Action)typeof(BrokerSender).GetField(
                "_senderRetryReadyCallback",
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
            var wait = (ValueTask)waitMethod.Invoke(
                sender,
                [10_000, cancellationToken])!;
            Task waitTask = wait.AsTask();

            await Assert.That(waitTask.IsCompleted).IsFalse();

            senderRetryReady();

            await waitTask;
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task FailedSenderSplit_PreSerializationFailure_ReleasesPipelineAccounting()
    {
        const string Topic = "failed-sender-split";
        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            BatchSize = 1_000,
            BufferMemory = 1024 * 1024,
            CompressionType = CompressionType.Gzip,
            LingerMs = 0
        };
        var codecs = new CompressionCodecRegistry();
        codecs.Register(new ThrowingCompressionCodec());
        var accumulator = new RecordAccumulator(options, codecs);
        BrokerSender sender = CreateSender(
            Substitute.For<IConnectionPool>(),
            options,
            accumulator,
            static (_, _, _, _, _) =>
            {
            });
        var sourceBuilder = new PartitionBatch(new TopicPartition(Topic, 0), options);
        sourceBuilder.SetSplitBatchSizeLimit(4_096);
        for (int i = 0; i < 8; i++)
        {
            byte[] value = new byte[120];
            value.AsSpan().Fill((byte)i);
            RecordAppendResult appended = sourceBuilder.TryAppendFromSpans(
                timestamp: 1_000 + i,
                keyData: default,
                keyIsNull: true,
                valueData: value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                completionSource: null,
                callback: null,
                estimatedSize: PartitionBatch.EstimateRecordSize(0, value.Length, null, 0));
            if (!appended.Success)
            {
                throw new InvalidOperationException("Test record did not fit.");
            }
        }

        ReadyBatch source = sourceBuilder.Complete()!;
        source.MarkAsSplitBatch(maxRecordSize: 128, isRetry: true);
        source.MarkPreSerialized();
        source.TrySetMemoryReleased();

        try
        {
            List<ReadyBatch> children = accumulator.SplitForSenderRetry(
                source,
                source.Generation,
                static () =>
                {
                })!;
            int[] generations = children.Select(static child => child.Generation).ToArray();
            foreach (ReadyBatch child in children)
            {
                child.WaitForPreSerializationIfStarted();
            }

            await Assert.That(children).Count().IsGreaterThan(1);
            await Assert.That(children.All(static child => child.IsSendCompleted)).IsTrue();
            await Assert.That(accumulator.BufferedBytes).IsGreaterThan(0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(children.Count);

            MethodInfo acquireMethod = typeof(BrokerSender).GetMethod(
                "AcquireResourcePins",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            ReadyBatch[] batches = children.ToArray();
            int acquired = (int)acquireMethod.Invoke(
                sender,
                [batches, generations, batches.Length])!;

            await Assert.That(acquired).IsEqualTo(0);
            await Assert.That(children.All(static child => child.IsReturnedToPool)).IsTrue();
            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
            await Assert.That(accumulator.InFlightBatchCount).IsEqualTo(0);
            await Assert.That(accumulator.HasPendingWork()).IsFalse();
            await accumulator.FlushAsync(CancellationToken.None);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    public async Task SelectWaveCoalesceBounds_ScalesWithLingerAndRetainsHardCaps()
    {
        (int QuietMicroseconds, int MaximumMicroseconds) zeroLinger = BrokerSender.SelectWaveCoalesceBounds(lingerMs: 0);
        (int QuietMicroseconds, int MaximumMicroseconds) oneMillisecondLinger = BrokerSender.SelectWaveCoalesceBounds(lingerMs: 1);
        (int QuietMicroseconds, int MaximumMicroseconds) configuredLinger = BrokerSender.SelectWaveCoalesceBounds(lingerMs: 5);
        (int QuietMicroseconds, int MaximumMicroseconds) longLinger = BrokerSender.SelectWaveCoalesceBounds(lingerMs: 20);

        await Assert.That(zeroLinger.QuietMicroseconds).IsEqualTo(75);
        await Assert.That(zeroLinger.MaximumMicroseconds).IsEqualTo(500);
        await Assert.That(oneMillisecondLinger.QuietMicroseconds).IsEqualTo(200);
        await Assert.That(oneMillisecondLinger.MaximumMicroseconds).IsEqualTo(400);
        await Assert.That(configuredLinger.QuietMicroseconds).IsEqualTo(1_000);
        await Assert.That(configuredLinger.MaximumMicroseconds).IsEqualTo(2_000);
        await Assert.That(longLinger.QuietMicroseconds).IsEqualTo(1_000);
        await Assert.That(longLinger.MaximumMicroseconds).IsEqualTo(2_000);
    }

    [Test]
    public async Task SelectWaveCoalesceTailTicks_AdaptsOnlyAfterWaveCadenceIsEstablished()
    {
        await Assert.That(BrokerSender.SelectWaveCoalesceTailTicks(
                configuredQuietTicks: 1_000,
                maximumArrivalGapTicks: 100,
                additionalBatchCount: 1))
            .IsEqualTo(1_000);
        await Assert.That(BrokerSender.SelectWaveCoalesceTailTicks(1_000, 100, 2))
            .IsEqualTo(500);
        await Assert.That(BrokerSender.SelectWaveCoalesceTailTicks(1_000, 300, 2))
            .IsEqualTo(600);
        await Assert.That(BrokerSender.SelectWaveCoalesceTailTicks(1_000, 800, 3))
            .IsEqualTo(1_000);
    }

    [Test]
    public async Task SelectWaveCoalesceTailTicks_ExcludesInitialDiscoveryDelay()
    {
        const long ConfiguredQuietTicks = 1_000;
        long previousArrival = 0L;
        long maximumSiblingGap = 0L;
        int additionalBatchCount = 0;

        BrokerSender.RecordWaveArrival(
            now: 800,
            ref previousArrival,
            ref maximumSiblingGap,
            ref additionalBatchCount);
        BrokerSender.RecordWaveArrival(
            now: 801,
            ref previousArrival,
            ref maximumSiblingGap,
            ref additionalBatchCount);
        long tailTicks = BrokerSender.SelectWaveCoalesceTailTicks(
            ConfiguredQuietTicks,
            maximumSiblingGap,
            additionalBatchCount);

        await Assert.That(maximumSiblingGap).IsEqualTo(1);
        await Assert.That(tailTicks).IsEqualTo(500);
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_WaveCoalesce_RearmsAfterIdleWaitAtDefaultLinger(
        CancellationToken cancellationToken)
    {
        var connection = new TestKafkaConnection
        {
            SendProduceFireAndForgetWithCallerTimeout = () => ValueTask.CompletedTask
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            enableIdempotence: false,
            lingerMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        int idleWaitCount = 0;
        BrokerSender? sender = null;
        sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            onWaveCoalesceStarted: () =>
            {
                sender!.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1));

                // Expire both zero-linger deadlines after the sibling is queued.
                long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 1_000;
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    Thread.SpinWait(32);
                }
            },
            onIdleWaitStarted: () => Interlocked.Increment(ref idleWaitCount));

        SeedKnownPartitions(
            sender,
            new TopicPartition("test-topic", 0),
            new TopicPartition("test-topic", 1));

        try
        {
            await WaitUntilAsync(() => Volatile.Read(ref idleWaitCount) > 0, cancellationToken);

            int expectedIdleWaitCount = Volatile.Read(ref idleWaitCount) + 1;
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await WaitUntilAsync(
                () => accumulator.GetDeliveryDiagnosticsSnapshot()
                    .ProduceRequestCount == 1
                    && Volatile.Read(ref connection.SendFireAndForgetWithCallerTimeoutCalls) == 1
                    && Volatile.Read(ref idleWaitCount) >= expectedIdleWaitCount,
                cancellationToken);

            // Sender is fully idle again. Next event must re-arm wave coalescing.
            expectedIdleWaitCount = Volatile.Read(ref idleWaitCount) + 1;
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await WaitUntilAsync(
                () => accumulator.GetDeliveryDiagnosticsSnapshot()
                    .ProduceRequestCount == 2
                    && Volatile.Read(ref connection.SendFireAndForgetWithCallerTimeoutCalls) == 2
                    && Volatile.Read(ref idleWaitCount) >= expectedIdleWaitCount,
                cancellationToken);

            ProducerDeliveryDiagnosticsSnapshot diagnostic = accumulator.GetDeliveryDiagnosticsSnapshot();
            await Assert.That(connection.SendFireAndForgetWithCallerTimeoutCalls).IsEqualTo(2);
            await Assert.That(diagnostic.CoalesceWidthHistogram
                    .Single(bucket => bucket.MinimumWidth == 2).RequestCount)
                .IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_FireAndForgetWriteFailsDuringIdleWait_RetriesWithoutFurtherEvents(
        CancellationToken cancellationToken)
    {
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleAwaitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection();
        connection.SendProduceFireAndForgetWithCallerTimeout = () =>
            Volatile.Read(ref connection.SendFireAndForgetWithCallerTimeoutCalls) == 1
                ? new ValueTask(firstWrite.Task)
                : ValueTask.CompletedTask;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            enableIdempotence: false,
            retryBackoffMs: 10,
            retryBackoffMaxMs: 10);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            onIdlePendingSendAwaitStarted: () => idleAwaitEntered.TrySetResult());

        try
        {
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) produced = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
            // Carry-over only re-drains wire-ready batches, as every accumulator batch is.
            produced.Batch.MarkPreSerialized();
            sender.Enqueue(produced.Batch);

            // Fail the write only once the loop has passed its retry-queue checks and awaits
            // the write in the idle branch, the window the fix closes.
            await idleAwaitEntered.Task.WaitAsync(cancellationToken);
            await Assert.That(Volatile.Read(ref connection.SendFireAndForgetWithCallerTimeoutCalls))
                .IsEqualTo(1);
            firstWrite.SetException(new IOException("connection reset during flush"));

            // No further event is posted: the retry must run from the failed write alone.
            await produced.Delivery.WaitAsync(cancellationToken);
            await Assert.That(Volatile.Read(ref connection.SendFireAndForgetWithCallerTimeoutCalls))
                .IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_FatalWriteFailureWakeConsumedBeforeIdleWait_UnmutesPartition(
        CancellationToken cancellationToken)
    {
        // A fire-and-forget write that fails fatally defers its partition's unmute to the loop
        // and posts a wake event. When an earlier step of the same iteration consumed that event,
        // the loop must still drain the deferral before its untimed idle wait, or the partition
        // stays muted with nothing left to wake the loop.
        var writeFailure = new AuthenticationException(
            ErrorCode.SaslAuthenticationFailed,
            "revoked credential");
        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wakeConsumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection();
        connection.SendProduceFireAndForgetWithCallerTimeout = () =>
            Volatile.Read(ref connection.SendFireAndForgetWithCallerTimeoutCalls) == 1
                ? new ValueTask(firstWrite.Task)
                : ValueTask.CompletedTask;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        // Disable the periodic routing recheck, so the idle wait is untimed.
        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            enableIdempotence: false,
            saslMechanism: SaslMechanism.ScramSha256,
            connectionsMaxIdleMs: -1);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        (ReadyBatch Batch, Task<RecordMetadata> Delivery) produced = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
        FieldInfo eventChannelField = typeof(BrokerSender).GetField(
            "_eventChannel", BindingFlags.Instance | BindingFlags.NonPublic)!;
        BrokerSender? sender = null;
        sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            onIdlePendingSendAwaitStarted: () =>
            {
                if (wakeConsumed.Task.IsCompleted)
                {
                    return;
                }

                // On the send loop, about to await the write: fail it fatally, wait until its
                // catch block has deferred the unmute and failed the batch, then consume the
                // wake event, as an earlier step of this iteration would have.
                firstWrite.SetException(writeFailure);
                ((IAsyncResult)produced.Delivery).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(20));
                ChannelReader<BrokerSender.SendLoopEvent> reader = ((Channel<BrokerSender.SendLoopEvent>)eventChannelField.GetValue(sender)!).Reader;
                while (reader.TryRead(out _))
                {
                }

                wakeConsumed.TrySetResult();
            });

        try
        {
            TopicPartition partition = produced.Batch.TopicPartition;
            produced.Batch.MarkPreSerialized();
            sender.Enqueue(produced.Batch);

            await wakeConsumed.Task.WaitAsync(cancellationToken);
            // Await the delivery, rather than only checking IsFaulted, so its exception is observed
            // and does not surface later as an unobserved task exception.
            AuthenticationException? deliveryFailure = await Assert.That(async () => await produced.Delivery)
                .Throws<AuthenticationException>();
            await Assert.That(deliveryFailure).IsSameReferenceAs(writeFailure);

            await WaitUntilAsync(() => !accumulator.IsMuted(partition), cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_UnexpectedExit_TerminatesEverySurvivingDelivery(
        CancellationToken cancellationToken)
    {
        var connection = new TestKafkaConnection
        {
            SendProduceFireAndForgetWithCallerTimeout = () => ValueTask.CompletedTask
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            enableIdempotence: false,
            lingerMs: 0);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var injectedFailure = new InvalidOperationException("injected send-loop failure");
        var allRerouted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reroutedCount = 0;
        int crashEnabled = 0;
        ReadyBatch? queuedDuringCrash = null;
        BrokerSender? sender = null;
        sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            rerouteBatch: (batch, _) =>
            {
                batch.Fail(injectedFailure);
                if (Interlocked.Increment(ref reroutedCount) == 2)
                {
                    allRerouted.TrySetResult();
                }
            },
            onWaveCoalesceStarted: () =>
            {
                if (Interlocked.Exchange(ref crashEnabled, 0) == 0)
                {
                    return;
                }

                sender!.Enqueue(queuedDuringCrash!);
                throw injectedFailure;
            });

        try
        {
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) primeFirst = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) primeSecond = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 1);
            sender.EnqueueBulk([primeFirst.Batch, primeSecond.Batch]);
            await Task.WhenAll(primeFirst.Delivery, primeSecond.Delivery).WaitAsync(cancellationToken);

            (ReadyBatch Batch, Task<RecordMetadata> Delivery) coalesced = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) queued = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 1);
            queuedDuringCrash = queued.Batch;
            Volatile.Write(ref crashEnabled, 1);

            sender.Enqueue(coalesced.Batch);
            await allRerouted.Task.WaitAsync(cancellationToken);

            await Assert.That(sender.IsAlive).IsFalse();
            await Assert.That(Volatile.Read(ref reroutedCount)).IsEqualTo(2);
            await Assert.That(async () => await coalesced.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
            await Assert.That(async () => await queued.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_UnexpectedExit_RedeliversPendingIdempotentBatches(
        CancellationToken cancellationToken)
    {
        var pendingResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([pendingResponse]);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses);
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: true, lingerMs: 0);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var injectedFailure = new InvalidOperationException("injected pending-response failure");
        var allRerouted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coalesceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCoalesce = new ManualResetEventSlim();
        var reroutedSequences = new ConcurrentQueue<int>();
        int reroutedCount = 0;
        int crashEnabled = 0;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            rerouteBatch: (batch, _) =>
            {
                reroutedSequences.Enqueue(batch.RecordBatch.BaseSequence);
                batch.Fail(injectedFailure);
                if (Interlocked.Increment(ref reroutedCount) == 3)
                {
                    allRerouted.TrySetResult();
                }
            },
            onWaveCoalesceStarted: () =>
            {
                if (Interlocked.Exchange(ref crashEnabled, 0) != 0)
                {
                    throw injectedFailure;
                }

                coalesceStarted.TrySetResult();
                releaseCoalesce.Wait(cancellationToken);
            });

        try
        {
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) pendingFirst = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) pendingSecond = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 1);
            SeedKnownPartitions(sender, pendingFirst.Batch.TopicPartition, pendingSecond.Batch.TopicPartition);
            sender.Enqueue(pendingFirst.Batch);
            await coalesceStarted.Task.WaitAsync(cancellationToken);

            sender.Enqueue(pendingSecond.Batch);
            releaseCoalesce.Set();
            await WaitUntilAsync(() => GetPendingResponseCount(sender) == 1, cancellationToken);
            await Assert.That(pendingFirst.Batch.RecordBatch.BaseSequence).IsGreaterThanOrEqualTo(0);
            await Assert.That(pendingSecond.Batch.RecordBatch.BaseSequence).IsGreaterThanOrEqualTo(0);

            (ReadyBatch Batch, Task<RecordMetadata> Delivery) coalesced = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
            Volatile.Write(ref crashEnabled, 1);
            sender.Enqueue(coalesced.Batch);
            await allRerouted.Task.WaitAsync(cancellationToken);

            await Assert.That(sender.IsAlive).IsFalse();
            await Assert.That(Volatile.Read(ref reroutedCount)).IsEqualTo(3);
            await Assert.That(reroutedSequences.Count(sequence => sequence >= 0)).IsEqualTo(2);
            await Assert.That(async () => await pendingFirst.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
            await Assert.That(async () => await pendingSecond.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
            await Assert.That(async () => await coalesced.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
        }
        finally
        {
            releaseCoalesce.Set();
            pendingResponse.TrySetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task ResponseProcessingFailure_WithOtherEntriesPending_CleansUpAllEntries(
        CancellationToken cancellationToken)
    {
        // Regression test for #2195: ProcessCompletedResponses claims the completed entry,
        // then throws partway through processing it while ANOTHER entry is still pending in
        // the same connection's list. The claimed entry must be tombstoned (never observed
        // again by exit cleanup — its pooled arrays were already returned), the surviving
        // entry must be redelivered, and the pending-response counters must return to zero.
        TaskCompletionSource<ProduceResponse>[] responses = new[]
        {
            new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(new Queue<TaskCompletionSource<ProduceResponse>>(responses));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 2, enableIdempotence: true, lingerMs: 0);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var injectedFailure = new InvalidOperationException("injected response-processing failure");
        int throwOnThrottleObservation = 0;
        var allRerouted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reroutedCount = 0;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            rerouteBatch: (batch, _) =>
            {
                batch.Fail(injectedFailure);
                if (Interlocked.Increment(ref reroutedCount) == 2)
                {
                    allRerouted.TrySetResult();
                }
            },
            onBrokerThrottle: _ =>
            {
                if (Volatile.Read(ref throwOnThrottleObservation) != 0)
                {
                    throw injectedFailure;
                }
            });

        try
        {
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) first = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 0);
            sender.Enqueue(first.Batch);
            await WaitUntilAsync(() => GetPendingResponseCount(sender) == 1, cancellationToken);

            (ReadyBatch Batch, Task<RecordMetadata> Delivery) second = CreateTestBatchWithDelivery(valueTaskSourcePool, "test-topic", 1);
            sender.Enqueue(second.Batch);
            await WaitUntilAsync(() => GetPendingResponseCount(sender) == 2, cancellationToken);

            // Completing the first response makes ProcessCompletedResponses claim its entry
            // and throw from within processing (via the throttle-observation callback) while
            // the second entry is still pending in the same connection's list.
            Volatile.Write(ref throwOnThrottleObservation, 1);
            responses[0].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
            await allRerouted.Task.WaitAsync(cancellationToken);

            await Assert.That(sender.IsAlive).IsFalse();
            await Assert.That(Volatile.Read(ref reroutedCount)).IsEqualTo(2);
            await Assert.That(GetPendingResponseCount(sender)).IsEqualTo(0);
            await Assert.That(GetDeferredPendingResponseCleanupCount(sender)).IsEqualTo(0);
            await Assert.That(async () => await first.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
            await Assert.That(async () => await second.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<InvalidOperationException>()
                .WithMessage(injectedFailure.Message);
        }
        finally
        {
            responses[1].TrySetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 0));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_WaveCoalesce_RearmsWhileResponseIsInFlight(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse]);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(responses);
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            acks: Acks.All,
            maxInFlight: 5,
            enableIdempotence: false,
            lingerMs: 0,
            enableDeliveryDiagnostics: true);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender? sender = null;
        sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            onWaveCoalesceStarted: () =>
                sender!.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1)));

        SeedKnownPartitions(
            sender,
            new TopicPartition("test-topic", 0),
            new TopicPartition("test-topic", 1));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await WaitUntilAsync(
                () => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 1
                    && accumulator.GetDeliveryDiagnosticsSnapshot().CoalesceWidthHistogram
                        .Single(bucket => bucket.MinimumWidth == 2).RequestCount == 1,
                cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await WaitUntilAsync(
                () => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 2
                    && accumulator.GetDeliveryDiagnosticsSnapshot().CoalesceWidthHistogram
                        .Single(bucket => bucket.MinimumWidth == 2).RequestCount == 2,
                cancellationToken);

            await Assert.That(firstResponse.Task.IsCompleted).IsFalse();
            ProducerDeliveryDiagnosticsSnapshot diagnostic = accumulator.GetDeliveryDiagnosticsSnapshot();
            await Assert.That(diagnostic.CoalesceWidthHistogram
                    .Single(bucket => bucket.MinimumWidth == 2).RequestCount)
                .IsEqualTo(2);

            firstResponse.SetResult(CreateSuccessResponseForPartitions("test-topic", 2));
            secondResponse.SetResult(CreateSuccessResponseForPartitions("test-topic", 2));
        }
        finally
        {
            firstResponse.TrySetResult(CreateSuccessResponseForPartitions("test-topic", 2));
            secondResponse.TrySetResult(CreateSuccessResponseForPartitions("test-topic", 2));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    private static ProducerOptions CreateOptions(Acks acks = Acks.All, int maxInFlight = 1,
        int retryBackoffMs = 100, int retryBackoffMaxMs = 1000,
        int deliveryTimeoutMs = 30_000, int requestTimeoutMs = 30_000,
        int? responseTimeoutMs = null,
        int connectionsPerBroker = 1, bool enableAdaptiveConnections = true,
        bool enableIdempotence = true, int batchSize = 1_048_576,
        long? unackedByteBudgetCapOverride = null, long? scaleCooldownMsOverride = null,
        string? transactionalId = null, int lingerMs = 0,
        bool enableDeliveryDiagnostics = false,
        SaslMechanism saslMechanism = SaslMechanism.None,
        bool useTls = false, int? connectionsMaxIdleMs = null,
        int retries = int.MaxValue)
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            Retries = retries,
            MaxInFlightRequestsPerConnection = maxInFlight,
            ConnectionsPerBroker = connectionsPerBroker,
            EnableAdaptiveConnections = enableAdaptiveConnections,
            EnableIdempotence = enableIdempotence,
            Acks = acks,
            DeliveryTimeoutMs = deliveryTimeoutMs,
            RetryBackoffMs = retryBackoffMs,
            RetryBackoffMaxMs = retryBackoffMaxMs,
            RequestTimeoutMs = requestTimeoutMs,
            ResponseTimeoutMs = responseTimeoutMs,
            BatchSize = batchSize,
            LingerMs = lingerMs,
            EnableDeliveryDiagnostics = enableDeliveryDiagnostics,
            UnackedByteBudgetCapOverride = unackedByteBudgetCapOverride,
            ScaleCooldownMsOverride = scaleCooldownMsOverride,
            TransactionalId = transactionalId,
            SaslMechanism = saslMechanism,
            UseTls = useTls,
            ConnectionsMaxIdleMs = connectionsMaxIdleMs ?? ConnectionOptions.DefaultConnectionsMaxIdleMs
        };
    }

    private sealed class ThrowingCompressionCodec : ICompressionCodec
    {
        public CompressionType Type => CompressionType.Gzip;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new InvalidOperationException("Injected compression failure.");
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// Creates a mock connection pool that returns a controllable mock connection.
    /// The mock connection queues response tasks so each SendPipelinedAfterWriteAsync call
    /// returns the next TaskCompletionSource's task from the queue. An unscripted (extra)
    /// send parks the sender and fails the test with a named diagnostic instead of feeding
    /// BrokerSender's retry loop forever (#2187).
    /// The optional onSend callback fires each time SendPipelinedAfterWriteAsync is called,
    /// enabling deterministic synchronization without Task.Delay.
    /// </summary>
    private (IConnectionPool pool, TestKafkaConnection connection) CreateMockConnection(
        Queue<TaskCompletionSource<ProduceResponse>> responseQueue,
        Action? onSend = null)
    {
        var connection = new TestKafkaConnection();
        ScriptedProduceResponses scripted = RegisterScript(responseQueue, onSend);

        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted.Dequeue());

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        pool.GetConnectionByIndexAsync(
                Arg.Any<int>(),
                Arg.Any<int>(),
                Arg.Any<CancellationToken>())
            .Returns(connection);

        return (pool, connection);
    }

    /// <summary>
    /// Creates a mock pool whose ScaleConnectionGroupAsync resolves the requested width and
    /// signals the returned TCS — shared by the scale-up trigger tests.
    /// </summary>
    private static (IConnectionPool pool, TaskCompletionSource<int> scaleRequested) CreateScaleTrackingPool(
        TestKafkaConnection connection)
    {
        var scaleRequested = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        pool.ScaleConnectionGroupAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                int targetCount = (int)callInfo[1]!;
                scaleRequested.TrySetResult(targetCount);
                return new ValueTask<int>(targetCount);
            });

        return (pool, scaleRequested);
    }

    private static (ReadyBatch Batch, Task<RecordMetadata> Delivery) CreateTestBatchWithDelivery(
        ValueTaskSourcePool<RecordMetadata> pool,
        string topic,
        int partition)
    {
        var batch = new ReadyBatch();
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();
        Task<RecordMetadata> delivery = source.Task.AsTask();
        PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
        sources[0] = source;
        batch.Initialize(
            new TopicPartition(topic, partition),
            new RecordBatch { Records = Array.Empty<Record>() },
            sources,
            completionSourcesCount: 1,
            recordCount: 1,
            dataSize: 100);
        batch.TrySetMemoryReleased();
        return (batch, delivery);
    }

    private static ProduceResponse CreateErrorResponse(string topic, int partition, ErrorCode errorCode)
    {
        return new()
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = topic,
                    PartitionCount = 1,
                    PartitionResponses =
                    [
                        new ProduceResponsePartitionData
                        {
                            Index = partition,
                            ErrorCode = errorCode,
                            BaseOffset = -1
                        }
                    ]
                }
            ]
        };
    }

    private static ProduceResponse CreateSuccessResponseForPartitions(string topic, int partitionCount)
    {
        return new()
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    Name = topic,
                    PartitionCount = partitionCount,
                    PartitionResponses = Enumerable.Range(0, partitionCount)
                        .Select(partition => new ProduceResponsePartitionData
                        {
                            Index = partition,
                            ErrorCode = ErrorCode.None,
                            BaseOffset = partition + 1
                        }).ToArray()
                }
            ]
        };
    }

    private static MetadataResponse CreateLeaderMetadataResponse(
        string topic,
        int leaderId,
        int leaderEpoch,
        int partitionCount = 1,
        Guid topicId = default)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 },
                new BrokerMetadata { NodeId = 2, Host = "broker-2", Port = 9094 }
            ],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = topic,
                    TopicId = topicId,
                    Partitions = Enumerable.Range(0, partitionCount)
                        .Select(partition => new PartitionMetadata
                        {
                            ErrorCode = ErrorCode.None,
                            PartitionIndex = partition,
                            LeaderId = leaderId,
                            LeaderEpoch = leaderEpoch,
                            ReplicaNodes = [1, 2],
                            IsrNodes = [1, 2]
                        }).ToArray()
                }
            ]
        };
    }

    private static ProduceResponse CreateTopicIdResponse(
        Guid topicId,
        int partition,
        ErrorCode errorCode,
        long baseOffset = -1)
    {
        return new()
        {
            TopicCount = 1,
            Responses =
            [
                new ProduceResponseTopicData
                {
                    TopicId = topicId,
                    PartitionCount = 1,
                    PartitionResponses =
                    [
                        new ProduceResponsePartitionData
                        {
                            Index = partition,
                            ErrorCode = errorCode,
                            BaseOffset = baseOffset
                        }
                    ]
                }
            ]
        };
    }

    [Test]
    [MethodDataSource(nameof(TopicIdRetryErrorCodes))]
    [Timeout(120_000)]
    public async Task SendLoop_ProduceV13_TopicIdMismatchRetriesWithRefreshedId(
        ErrorCode topicIdError,
        CancellationToken cancellationToken)
    {
        const string Topic = "topic-id-retry";
        var oldTopicId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var newTopicId = Guid.Parse("10213243-5465-7687-98a9-bacbdcedfe0f");
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var retryResponse = new TaskCompletionSource<ProduceResponse>();
        TaskCompletionSource[] sends = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, retryResponse]),
            () => sends[Interlocked.Increment(ref sendCount) - 1].TrySetResult());
        connection.CaptureProduceRequests = true;
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(retryBackoffMs: 0, retryBackoffMaxMs: 0);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateLeaderMetadataResponse(Topic, 1, 1, topicId: oldTopicId));
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<(TopicPartition TopicPartition, long Offset, Exception? Error)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (topicPartition, offset, _, _, error) =>
                acknowledged.TrySetResult((topicPartition, offset, error)),
            metadataManager,
            produceApiVersion: 13);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, Topic, partition: 0));
            await sends[0].Task.WaitAsync(cancellationToken);

            metadataManager.Metadata.Update(
                CreateLeaderMetadataResponse(Topic, 1, 2, topicId: newTopicId));
            firstResponse.SetResult(CreateTopicIdResponse(
                oldTopicId, partition: 0, topicIdError));

            await sends[1].Task.WaitAsync(cancellationToken);
            retryResponse.SetResult(CreateTopicIdResponse(
                newTopicId, partition: 0, ErrorCode.None, baseOffset: 42));

            (TopicPartition TopicPartition, long Offset, Exception? Error) result = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(result.TopicPartition).IsEqualTo(new TopicPartition(Topic, 0));
            await Assert.That(result.Offset).IsEqualTo(42);
            await Assert.That(result.Error).IsNull();
            await Assert.That(connection.CapturedProduceRequests.Count).IsEqualTo(2);
            await Assert.That(connection.CapturedProduceRequests[0].ApiVersion).IsEqualTo((short)13);
            await Assert.That(connection.CapturedProduceRequests[0].Topics[0].TopicId).IsEqualTo(oldTopicId);
            await Assert.That(connection.CapturedProduceRequests[1].Topics[0].TopicId).IsEqualTo(newTopicId);
            await Assert.That(topicIdError.IsRetriable()).IsTrue();
            await Assert.That(topicIdError.RequiresMetadataRefresh()).IsTrue();
        }
        finally
        {
            firstResponse.TrySetResult(CreateTopicIdResponse(oldTopicId, 0, ErrorCode.None));
            retryResponse.TrySetResult(CreateTopicIdResponse(newTopicId, 0, ErrorCode.None));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    public static IEnumerable<ErrorCode> TopicIdRetryErrorCodes()
    {
        yield return ErrorCode.UnknownTopicId;
        yield return ErrorCode.InconsistentTopicId;
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ProduceV13_LocalTopicIdMissPreservesPinnedConnection(
        CancellationToken cancellationToken)
    {
        const string Topic = "local-topic-id-miss";
        var topicId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var response = new TaskCompletionSource<ProduceResponse>();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([response]),
            () => sent.TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(retryBackoffMs: 0, retryBackoffMaxMs: 0);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateLeaderMetadataResponse(Topic, 1, 1, topicId: Guid.Empty));
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) => acknowledged.TrySetResult(error),
            metadataManager,
            produceApiVersion: 13);
        ReadyBatch batch = CreateTestBatch(valueTaskSourcePool, Topic, partition: 0);

        try
        {
            sender.Enqueue(batch);
            await WaitUntilAsync(() => batch.DiagTrace.Contains('Z'), cancellationToken);

            await Assert.That(GetPinnedConnection(sender, 0)).IsSameReferenceAs(connection);

            metadataManager.Metadata.Update(CreateLeaderMetadataResponse(Topic, 1, 2, topicId: topicId));
            await sent.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateTopicIdResponse(topicId, 0, ErrorCode.None, baseOffset: 42));

            await Assert.That(await acknowledged.Task.WaitAsync(cancellationToken)).IsNull();
            await Assert.That(GetPinnedConnection(sender, 0)).IsSameReferenceAs(connection);
            await Assert.That(connection.SendPipelinedAfterWriteCalls).IsEqualTo(1);
        }
        finally
        {
            response.TrySetResult(CreateTopicIdResponse(topicId, 0, ErrorCode.None));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ProduceV12_FallsBackToTopicNames(
        CancellationToken cancellationToken)
    {
        const string Topic = "produce-v12-fallback";
        var response = new TaskCompletionSource<ProduceResponse>();
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([response]),
            sent.SetResult);
        connection.CaptureProduceRequests = true;
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) => acknowledged.TrySetResult(error),
            produceApiVersion: 12);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, Topic, partition: 0));
            await sent.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateSuccessResponse(Topic, partition: 0, baseOffset: 42));

            await Assert.That(await acknowledged.Task.WaitAsync(cancellationToken)).IsNull();
            await Assert.That(connection.CapturedProduceRequests.Count).IsEqualTo(1);
            await Assert.That(connection.CapturedProduceRequests[0].ApiVersion).IsEqualTo((short)12);
            await Assert.That(connection.CapturedProduceRequests[0].Topics[0].Name).IsEqualTo(Topic);
        }
        finally
        {
            response.TrySetResult(CreateSuccessResponse(Topic, 0, baseOffset: 42));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        while (!predicate())
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_UnsupportedTv2ProduceVersion_FailsWithoutRetry(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(
            responses,
            () => Interlocked.Increment(ref sendCount));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion - 1,
            isTransactional: true,
            usesTransactionV2: true);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception? exception = await acknowledged.Task.WaitAsync(cancellationToken);

            await Assert.That(exception).IsTypeOf<BrokerVersionException>();
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(0);
        }
        finally
        {
            response.TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 42));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(120_000)]
    public async Task SendLoop_ConcurrentTransactions_RetriesOnlyForTv2(
        bool usesTransactionV2,
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var retryResponse = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, retryResponse]);
        TaskCompletionSource[] sends = Enumerable.Range(0, 2).Select(_ => new TaskCompletionSource()).ToArray();
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => sends[Interlocked.Increment(ref sendCount) - 1].TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: usesTransactionV2);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await sends[0].Task.WaitAsync(cancellationToken);
            firstResponse.SetResult(CreateErrorResponse(
                "test-topic", partition: 0, ErrorCode.ConcurrentTransactions));

            Task next = await Task.WhenAny(sends[1].Task, acknowledged.Task)
                .WaitAsync(cancellationToken);
            if (usesTransactionV2)
            {
                await Assert.That(next).IsSameReferenceAs(sends[1].Task);
                retryResponse.SetResult(
                    CreateSuccessResponse("test-topic", partition: 0, baseOffset: 42));
                await Assert.That(await acknowledged.Task.WaitAsync(cancellationToken)).IsNull();
                await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);
            }
            else
            {
                await Assert.That(next).IsSameReferenceAs(acknowledged.Task);
                await Assert.That(await acknowledged.Task.WaitAsync(cancellationToken)).IsNotNull();
                await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
            }
        }
        finally
        {
            retryResponse.TrySetResult(
                CreateSuccessResponse("test-topic", partition: 0, baseOffset: 42));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// A transactional producer has no epoch-bump recovery: a fence or a sequence error on a
    /// produce response cannot be cured by resending the same stamp. The batch fails at once with
    /// the typed transaction exception (Java: ProducerFenced is fatal, the others abort the
    /// transaction), and the producer's transaction state is told before the caller resumes.
    /// Previously these were re-queued with the same epoch until the delivery timeout.
    /// </summary>
    [Test]
    [Arguments(ErrorCode.ProducerFenced, true)]
    [Arguments(ErrorCode.InvalidProducerEpoch, false)]
    [Arguments(ErrorCode.OutOfOrderSequenceNumber, false)]
    [Arguments(ErrorCode.UnknownProducerId, false)]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionalFenceOrSequenceError_FailsBatchWithoutRetry(
        ErrorCode errorCode,
        bool fatal,
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
        {
            Interlocked.Increment(ref sendCount);
            sent.TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var reported = new TaskCompletionSource<(long ProducerId, short Epoch, ErrorCode ErrorCode)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource<(Exception? Exception, bool ReportedFirst)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult((exception, reported.Task.IsCompleted)),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);
        accumulator.OnTransactionalBatchFailed = (producerId, epoch, code, _) =>
        {
            reported.TrySetResult((producerId, epoch, code));
            return true;
        };

        try
        {
            ReadyBatch batch = CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator);
            batch.RecordBatch.ProducerId = 4242;
            batch.RecordBatch.ProducerEpoch = 7;
            sender.Enqueue(batch);
            await sent.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, errorCode));

            (Exception? exception, bool reportedFirst) = await acknowledged.Task.WaitAsync(cancellationToken);

            if (fatal)
            {
                await Assert.That(exception).IsTypeOf<FatalTransactionException>();
            }
            else
            {
                await Assert.That(exception).IsTypeOf<AbortableTransactionException>();
            }

            var transactionException = (TransactionException)exception!;
            await Assert.That(transactionException.ErrorCode).IsEqualTo(errorCode);
            await Assert.That(transactionException.TransactionalId).IsEqualTo("test-transaction");
            await Assert.That(reportedFirst).IsTrue();
            await Assert.That(await reported.Task.WaitAsync(cancellationToken))
                .IsEqualTo((4242L, (short)7, errorCode));
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// A produce error that the producer's transaction state treats as fatal, other than a fence,
    /// must reach the caller as the fatal transaction exception too, with the typed broker error
    /// kept as its cause. Before, these fell through to <c>KafkaException.FromErrorCode</c>, so
    /// the caller saw an authorization error for a producer that had already become fatal.
    /// </summary>
    [Test]
    [Arguments(ErrorCode.TransactionalIdAuthorizationFailed, true)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed, true)]
    [Arguments(ErrorCode.InvalidProducerIdMapping, false)]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionalFatalProduceError_FailsBatchWithFatalTransactionException(
        ErrorCode errorCode,
        bool authorizationCause,
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
        {
            Interlocked.Increment(ref sendCount);
            sent.TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);
        accumulator.OnTransactionalBatchFailed = static (_, _, _, _) => true;

        try
        {
            ReadyBatch batch = CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator);
            batch.RecordBatch.ProducerId = 4242;
            batch.RecordBatch.ProducerEpoch = 7;
            sender.Enqueue(batch);
            await sent.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, errorCode));

            Exception? exception = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(exception).IsTypeOf<FatalTransactionException>();
            var fatal = (FatalTransactionException)exception!;
            await Assert.That(fatal.ErrorCode).IsEqualTo(errorCode);
            await Assert.That(fatal.TransactionalId).IsEqualTo("test-transaction");
            if (authorizationCause)
            {
                await Assert.That(fatal.InnerException).IsTypeOf<AuthorizationException>();
            }

            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// An abort bumped the producer epoch while the batch was in flight, so the broker's
    /// ProducerFenced answers the old stamp of a transaction that has already ended. The producer
    /// ignores that report and stays usable, so the caller must not be told to close it: the batch
    /// fails with the non-fatal transaction exception.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionalFenceForAnEarlierEpoch_FailsBatchWithoutAFatalError(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => sent.TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        accumulator.ProducerId = 4242;
        accumulator.ProducerEpoch = 7;
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);
        accumulator.OnTransactionalBatchFailed = static (_, _, _, _) => false;

        try
        {
            ReadyBatch batch = CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator);
            batch.RecordBatch.ProducerId = 4242;
            batch.RecordBatch.ProducerEpoch = 7;
            sender.Enqueue(batch);
            await sent.Task.WaitAsync(cancellationToken);

            // The abort completes and installs the bumped epoch before the answer arrives.
            accumulator.ProducerEpoch = 8;
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.ProducerFenced));

            Exception? exception = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(exception).IsTypeOf<AbortableTransactionException>();
            await Assert.That(((TransactionException)exception!).ErrorCode).IsEqualTo(ErrorCode.ProducerFenced);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// Authorization and producer-ID-mapping failures are producer-wide: even for a batch stamped
    /// with an identity an abort has since replaced, the caller must be told the producer is fatal
    /// (only a fence is scoped to the batch's epoch).
    /// </summary>
    [Test]
    [Arguments(ErrorCode.TransactionalIdAuthorizationFailed)]
    [Arguments(ErrorCode.ClusterAuthorizationFailed)]
    [Arguments(ErrorCode.InvalidProducerIdMapping)]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionalProducerWideFatalErrorForAnEarlierEpoch_StaysFatal(
        ErrorCode errorCode,
        CancellationToken cancellationToken)
    {
        Exception? exception = await FailTransactionalBatchAsync(
            errorCode,
            epochWhenAnswered: 8,
            reportAccepted: true,
            cancellationToken);

        await Assert.That(exception).IsTypeOf<FatalTransactionException>();
        await Assert.That(((TransactionException)exception!).ErrorCode).IsEqualTo(errorCode);
    }

    /// <summary>
    /// The sender picked the fatal exception (the stamp was current when the answer arrived), but
    /// an abort replaced the identity before the failure report, which ignores the batch and
    /// fails its records with the non-fatal exception. The acknowledgement callback must see that
    /// same exception, not the fatal one: an interceptor would otherwise close a usable producer.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_FailureReportReplacesTheException_AcknowledgementSeesTheDeliveredOne(
        CancellationToken cancellationToken)
    {
        Exception? exception = await FailTransactionalBatchAsync(
            ErrorCode.ProducerFenced,
            epochWhenAnswered: 7,
            reportAccepted: false,
            cancellationToken);

        await Assert.That(exception).IsTypeOf<AbortableTransactionException>();
        await Assert.That(((TransactionException)exception!).ErrorCode).IsEqualTo(ErrorCode.ProducerFenced);
    }

    /// <summary>
    /// Sends one transactional batch stamped 4242/7, moves the accumulator's identity to
    /// <paramref name="epochWhenAnswered"/>, answers with <paramref name="errorCode"/> and returns
    /// the exception the acknowledgement callback saw. The failure observer returns
    /// <paramref name="reportAccepted"/>.
    /// </summary>
    private async Task<Exception?> FailTransactionalBatchAsync(
        ErrorCode errorCode,
        short epochWhenAnswered,
        bool reportAccepted,
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => sent.TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        accumulator.ProducerId = 4242;
        accumulator.ProducerEpoch = 7;
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);
        accumulator.OnTransactionalBatchFailed = (_, _, _, _) => reportAccepted;

        try
        {
            ReadyBatch batch = CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator);
            batch.RecordBatch.ProducerId = 4242;
            batch.RecordBatch.ProducerEpoch = 7;
            sender.Enqueue(batch);
            await sent.Task.WaitAsync(cancellationToken);

            accumulator.ProducerEpoch = epochWhenAnswered;
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, errorCode));

            return await acknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// A transaction abort can close the accumulator after the send loop's carry-over check but
    /// before the coalesced batches are written (here, from the enrollment step that runs between
    /// coalescing and the write). The write commit point checks again, so the retried batch is
    /// failed with TransactionAborted instead of going out as a new request the abort would then
    /// have to wait for.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionAbortAfterCoalescingBeforeTheWrite_FailsTheBatchWithoutSending(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
        {
            Interlocked.Increment(ref sendCount);
            sent.TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int closeOnNextEnrollment = 0;

        TransactionPartitionEnrollmentResult TryEnsure(
            ReadyBatch[] batches,
            int count,
            Action<Exception?> completed,
            HashSet<TopicPartition> pendingPartitions,
            HashSet<TopicPartition> failedPartitions)
        {
            // Runs after the carry-over check, between coalescing and the write.
            if (Volatile.Read(ref closeOnNextEnrollment) == 1)
            {
                accumulator.CloseTransactionalAppends();
            }

            return TransactionPartitionEnrollmentResult.Enrolled;
        }

        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            isTransactional: true,
            tryEnsurePartitionsInTransaction: TryEnsure);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await sent.Task.WaitAsync(cancellationToken);
            Volatile.Write(ref closeOnNextEnrollment, 1);
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.NotEnoughReplicas));

            Exception? exception = await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await Assert.That(exception).IsTypeOf<ProduceException>();
            await Assert.That(((ProduceException)exception!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
        }
        finally
        {
            accumulator.ReopenTransactionalAppends();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// While another request is outstanding, the send loop waits on the response signal rather
    /// than its event channel. The abort's wake must interrupt that wait too, so a batch waiting
    /// in carry-over is failed promptly instead of when the unrelated response or its timeout
    /// arrives.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionAbortWhileWaitingOnAnotherResponse_FailsCarryOverPromptly(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]);
        int sendCount = 0;
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
        {
            if (Interlocked.Increment(ref sendCount) == 1)
            {
                firstSent.TrySetResult();
            }
            else
            {
                secondSent.TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 60_000,
            retryBackoffMaxMs: 60_000,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var partitionZeroAcknowledged = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (topicPartition, _, _, _, exception) =>
            {
                if (topicPartition.Partition == 0)
                {
                    partitionZeroAcknowledged.TrySetResult(exception);
                }
            },
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);

        try
        {
            ReadyBatch retried = CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0);
            sender.Enqueue(retried);
            await firstSent.Task.WaitAsync(cancellationToken);
            firstResponse.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.NotEnoughReplicas));
            await WaitUntilAsync(() => retried.IsRetry, cancellationToken);

            // Another request goes out and stays unanswered: the loop now waits on responses.
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 1));
            await secondSent.Task.WaitAsync(cancellationToken);
            // Let the loop settle into its response wait (bounded by the 30 s request timeout).
            // With the fix the outcome does not depend on this: a loop that has not started
            // waiting yet sees the closed accumulator on its next pass anyway.
            await Task.Delay(500, cancellationToken);

            accumulator.CloseTransactionalAppends();
            sender.WakeForTransactionAbort();

            Exception? exception = await partitionZeroAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await Assert.That(exception).IsTypeOf<ProduceException>();
            await Assert.That(((ProduceException)exception!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);
        }
        finally
        {
            secondResponse.TrySetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 1));
            accumulator.ReopenTransactionalAppends();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// A transactional batch waiting in carry-over for a resend (here after a retriable error with
    /// a long backoff) has no request outstanding. When a transaction abort closes the accumulator
    /// and wakes the sender, the send loop fails it with TransactionAborted instead of resending
    /// it until the delivery timeout while the abort waits for it.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionAbortWhileABatchWaitsInCarryOver_FailsItWithoutResending(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
        {
            Interlocked.Increment(ref sendCount);
            sent.TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 60_000,
            retryBackoffMaxMs: 60_000,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);

        try
        {
            ReadyBatch batch = CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0);
            sender.Enqueue(batch);
            await sent.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.NotEnoughReplicas));
            await WaitUntilAsync(() => batch.IsRetry, cancellationToken);

            accumulator.CloseTransactionalAppends();
            typeof(BrokerSender).GetMethod(
                    "WakeForTransactionAbort",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.Invoke(sender, null);

            Exception? exception = await acknowledged.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            await Assert.That(exception).IsTypeOf<ProduceException>();
            await Assert.That(((ProduceException)exception!).Kind).IsEqualTo(ProduceErrorKind.TransactionAborted);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
        }
        finally
        {
            accumulator.ReopenTransactionalAppends();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// Any other non-retriable produce error keeps its own exception for the caller, but the
    /// failed records are not part of the transaction, so it must not commit: the producer's
    /// transaction state is told about the failure too.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionalNonRetriableError_ReportsFailedBatchToTransaction(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => sent.TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var reported = new TaskCompletionSource<ErrorCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);
        accumulator.OnTransactionalBatchFailed = (_, _, code, _) =>
        {
            reported.TrySetResult(code);
            return true;
        };

        try
        {
            sender.Enqueue(CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator));
            await sent.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.MessageTooLarge));

            Exception? exception = await acknowledged.Task.WaitAsync(cancellationToken);

            await Assert.That(exception).IsTypeOf<ProduceException>();
            await Assert.That(await reported.Task.WaitAsync(cancellationToken))
                .IsEqualTo(ErrorCode.MessageTooLarge);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    /// <summary>
    /// A batch the sender fails for its own reasons (here the delivery timeout expiring while the
    /// batch waits to retry a retriable error) is reported to the transaction as well.
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionalBatchDeliveryTimeout_ReportsFailedBatchToTransaction(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => sent.TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            deliveryTimeoutMs: 200,
            requestTimeoutMs: 30_000,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var reported = new TaskCompletionSource<ErrorCode>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true);
        accumulator.OnTransactionalBatchFailed = (_, _, code, _) =>
        {
            reported.TrySetResult(code);
            return true;
        };

        try
        {
            sender.Enqueue(CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator));
            await sent.Task.WaitAsync(cancellationToken);
            // Answer only after the batch's delivery deadline has passed, with a retriable error:
            // the retry path finds the deadline spent and fails the batch.
            await Task.Delay(400, cancellationToken);
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.NotEnoughReplicas));

            Exception? exception = await acknowledged.Task.WaitAsync(cancellationToken);

            await Assert.That(exception).IsTypeOf<KafkaTimeoutException>();
            await Assert.That(await reported.Task.WaitAsync(cancellationToken))
                .IsEqualTo(ErrorCode.RequestTimedOut);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task DisposeAsync_PendingPipelinedResponse_IsAbandoned(
        CancellationToken cancellationToken)
    {
        var responseSource = new TrackingPipelinedResponseSource();
        var connection = new TestKafkaConnection { PipelinedResponseSource = responseSource };
        (IConnectionPool pool, TaskCompletionSource<int> _) = CreateScaleTrackingPool(connection);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await WaitUntilAsync(
                () => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 1,
                cancellationToken);

            await sender.DisposeAsync();

            await Assert.That(Volatile.Read(ref responseSource.AbandonCalls)).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_AckedBatch_EmitsSentCountersThroughRealSendPath(
        CancellationToken cancellationToken)
    {
        // The original defect (#2529) was counters wired onto a path production traffic never
        // took, so this drives the real send loop end to end rather than calling CompleteSend
        // directly: enqueue -> serialize -> scripted ack -> per-batch counter emission.
        const string Topic = "sent-counter-real-path-topic";
        // Resolve instrument names before the listener starts (static-initializer re-entry
        // landmine — see FireAndForgetDeliveryErrorMetricTests).
        string messagesSentName = DekafMetrics.MessagesSent.Name;
        string bytesSentName = DekafMetrics.BytesSent.Name;
        long messagesSent = 0L;
        long bytesSent = 0L;
        using MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            [messagesSentName, bytesSentName],
            onLong: (instrument, measurement, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingDestinationName) != Topic)
                {
                    return;
                }

                if (instrument.Name == messagesSentName)
                {
                    Interlocked.Add(ref messagesSent, measurement);
                }
                else
                {
                    Interlocked.Add(ref bytesSent, measurement);
                }
            });

        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(
                Task.FromResult(CreateSuccessResponseForPartitions(Topic, partitionCount: 1)))
        };
        (IConnectionPool pool, TaskCompletionSource<int> _) = CreateScaleTrackingPool(connection);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, Topic, partition: 0, messageCount: 3));

            // The listener receives messages and bytes in separate callbacks.
            await WaitUntilAsync(
                () => Volatile.Read(ref messagesSent) >= 3 && Volatile.Read(ref bytesSent) > 0,
                cancellationToken);

            await Assert.That(Volatile.Read(ref messagesSent)).IsEqualTo(3L);

            // Bytes are the batch's encoded wire size, stamped during serialization.
            await Assert.That(Volatile.Read(ref bytesSent)).IsGreaterThan(0);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [NotInParallel("MeterListener")]
    public async Task DeferredPendingResponseCleanup_ReportsDeferredAndRecoveredMetrics()
    {
        // Resolve instrument names before the listener starts (static-initializer re-entry
        // landmine — see FireAndForgetDeliveryErrorMetricTests).
        string deferredName = DekafMetrics.PendingResponseCleanupDeferred.Name;
        string recoveredName = DekafMetrics.PendingResponseCleanupRecovered.Name;
        long deferredCount = 0L;
        long recoveredCount = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == DekafDiagnostics.MeterName
                && (instrument.Name == deferredName || instrument.Name == recoveredName))
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if (instrument.Name == deferredName)
            {
                Interlocked.Add(ref deferredCount, measurement);
            }
            else if (instrument.Name == recoveredName)
            {
                Interlocked.Add(ref recoveredCount, measurement);
            }
        });
        listener.Start();

        var connection = new TestKafkaConnection();
        (IConnectionPool pool, TaskCompletionSource<int> _) = CreateScaleTrackingPool(connection);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            typeof(BrokerSender).GetMethod(
                "RecordDeferredPendingResponseCleanup",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, [3]);

            await Assert.That(Volatile.Read(ref deferredCount)).IsEqualTo(3);
            await Assert.That(Volatile.Read(ref recoveredCount)).IsEqualTo(0);
            await Assert.That(GetDeferredPendingResponseCleanupCount(sender)).IsEqualTo(3);

            typeof(BrokerSender).GetMethod(
                "RecordDeferredPendingResponseCleanupRecovered",
                BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(sender, null);

            await Assert.That(Volatile.Read(ref recoveredCount)).IsEqualTo(3);
            await Assert.That(GetDeferredPendingResponseCleanupCount(sender)).IsEqualTo(0);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    [Timeout(120_000)]
    public async Task SendLoopPressure_ScalesConnections_WhenCoalescingBacklogPersists(
        bool enableAdaptiveConnections, CancellationToken cancellationToken)
    {
        const int PartitionCount = 8;
        const int BatchCount = 512;

        ProducerOptions options = CreateOptions(maxInFlight: 1,
            enableAdaptiveConnections: enableAdaptiveConnections, scaleCooldownMsOverride: 0);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var firstWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstWrite = new TaskCompletionSource<Task<ProduceResponse>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var allAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection();
        int sendCount = 0;
        int acknowledgedCount = 0;
        connection.SendProducePipelinedAfterWrite = () =>
        {
            if (Interlocked.Increment(ref sendCount) == 1)
            {
                firstWriteStarted.TrySetResult();
                return new ValueTask<Task<ProduceResponse>>(releaseFirstWrite.Task);
            }

            return new ValueTask<Task<ProduceResponse>>(
                Task.FromResult(CreateSuccessResponseForPartitions("test-topic", PartitionCount)));
        };

        (IConnectionPool pool, TaskCompletionSource<int> scaleRequested) = CreateScaleTrackingPool(connection);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, count, error) =>
        {
            if (error is not null)
            {
                allAcknowledged.TrySetException(error);
            }
            else if (Interlocked.Add(ref acknowledgedCount, count) == BatchCount)
            {
                allAcknowledged.TrySetResult();
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", partition: 0));
            await firstWriteStarted.Task.WaitAsync(cancellationToken);

            // Hold the first write until the entire backlog is queued. With maxInFlight=1,
            // coalescing consumes at most four batches per pass, so 511 queued batches
            // sustain more than the 100 pressure observations required for scaling.
            for (int i = 1; i < BatchCount; i++)
            {
                sender.Enqueue(CreateTestBatch(vtPool, "test-topic", i % PartitionCount));
            }

            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
            await Assert.That(scaleRequested.Task.IsCompleted).IsFalse();
            releaseFirstWrite.SetResult(Task.FromResult(
                CreateSuccessResponseForPartitions("test-topic", PartitionCount)));

            await allAcknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(Volatile.Read(ref acknowledgedCount)).IsEqualTo(BatchCount);
            if (enableAdaptiveConnections)
            {
                int targetCount = await scaleRequested.Task.WaitAsync(cancellationToken);
                await Assert.That(targetCount).IsGreaterThan(1);
            }
            else
            {
                await Assert.That(scaleRequested.Task.IsCompleted).IsFalse();
            }
        }
        finally
        {
            releaseFirstWrite.TrySetResult(Task.FromResult(
                CreateSuccessResponseForPartitions("test-topic", PartitionCount)));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_PipelinedProduce_UsesConnectionOwnedTimeoutsForConcurrentSends(CancellationToken cancellationToken)
    {
        var tcs1 = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var tcs2 = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 5);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        int acknowledgedCount = 0;
        var allAcknowledged = new TaskCompletionSource();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, ex) =>
        {
            if (ex is null && Interlocked.Increment(ref acknowledgedCount) == 2)
            {
                allAcknowledged.TrySetResult();
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", 0));

            await sendSignals[0].Task.WaitAsync(cancellationToken);
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", 1));
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            await Assert.That(Volatile.Read(ref connection.SendPipelinedAfterWriteCalls)).IsEqualTo(2);
            await Assert.That(Volatile.Read(ref connection.SendPipelinedWithCallerTimeoutCalls)).IsEqualTo(0);
            await Assert.That(Volatile.Read(ref connection.SendPipelinedWithCallerTimeoutAfterWriteCalls)).IsEqualTo(0);
            await Assert.That(Volatile.Read(ref connection.SendPipelinedCalls)).IsEqualTo(0);

            tcs1.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));
            tcs2.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 43));
            await allAcknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionEnrollmentPending_SendsAlreadyEnrolledPartition(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]);
        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            if (index < sendSignals.Length)
            {
                sendSignals[index].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 2, transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskPool = new ValueTaskSourcePool<RecordMetadata>();
        var enrollmentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Exception?>? completeEnrollment = null;
        bool partitionZeroEnrolled = false;

        TransactionPartitionEnrollmentResult TryEnsure(
            ReadyBatch[] batches,
            int count,
            Action<Exception?> completed,
            HashSet<TopicPartition> pendingPartitions,
            HashSet<TopicPartition> failedPartitions)
        {
            for (int i = 0; i < count; i++)
            {
                if (batches[i].TopicPartition.Partition == 0 && !partitionZeroEnrolled)
                {
                    pendingPartitions.Add(batches[i].TopicPartition);
                    completeEnrollment = completed;
                    enrollmentStarted.TrySetResult();
                    return TransactionPartitionEnrollmentResult.Pending;
                }
            }

            return TransactionPartitionEnrollmentResult.Enrolled;
        }

        int acknowledged = 0;
        var allAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) =>
            {
                if (exception is null && Interlocked.Increment(ref acknowledged) == 2)
                {
                    allAcknowledged.TrySetResult();
                }
            },
            isTransactional: true,
            tryEnsurePartitionsInTransaction: TryEnsure);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskPool, "test-topic", partition: 0));
            await enrollmentStarted.Task.WaitAsync(cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskPool, "test-topic", partition: 1));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            firstResponse.SetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 10));
            partitionZeroEnrolled = true;
            completeEnrollment!(null);

            await sendSignals[1].Task.WaitAsync(cancellationToken);
            secondResponse.SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 11));
            await allAcknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            firstResponse.TrySetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 10));
            secondResponse.TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 11));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionEnrollmentReset_FailsParkedBatch(
        CancellationToken cancellationToken)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskPool = new ValueTaskSourcePool<RecordMetadata>();
        var enrollmentStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acknowledgedError = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Exception?>? completeEnrollment = null;

        TransactionPartitionEnrollmentResult TryEnsure(
            ReadyBatch[] batches,
            int count,
            Action<Exception?> completed,
            HashSet<TopicPartition> pendingPartitions,
            HashSet<TopicPartition> failedPartitions)
        {
            pendingPartitions.Add(batches[0].TopicPartition);
            completeEnrollment = completed;
            enrollmentStarted.TrySetResult();
            return TransactionPartitionEnrollmentResult.Pending;
        }

        BrokerSender sender = CreateSender(
            connectionPool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledgedError.TrySetResult(exception),
            isTransactional: true,
            tryEnsurePartitionsInTransaction: TryEnsure);

        try
        {
            ReadyBatch batch = CreateTestBatch(valueTaskPool, "test-topic", partition: 0);
            ValueTask<bool> completion = batch.DoneTask;
            sender.Enqueue(batch);
            await enrollmentStarted.Task.WaitAsync(cancellationToken);

            var enrollmentError = new TransactionException(
                "Transaction partition enrollment was reset before completion.");
            completeEnrollment!(enrollmentError);

            await Assert.That(await completion.AsTask().WaitAsync(cancellationToken)).IsFalse();
            await Assert.That(await acknowledgedError.Task.WaitAsync(cancellationToken))
                .IsSameReferenceAs(enrollmentError);
            await connectionPool.DidNotReceiveWithAnyArgs()
                .GetConnectionAsync(default, default);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskPool.DisposeAsync();
        }
    }

    /// <summary>
    /// A loop that holds enrollment-pending carry-over with no request in flight waits on the
    /// response signal (up to 100 ms), not on the event channel. Enrollment completion must signal
    /// it too, or the parked batch waits out that poll after its partition is ready (#5072).
    /// </summary>
    [Test]
    [Timeout(30_000)]
    public async Task TransactionEnrollmentCompleted_SignalsTheCarryOverWait(CancellationToken cancellationToken)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        BrokerSender sender = CreateSender(
            connectionPool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            isTransactional: true);

        try
        {
            var enrollmentCompleted = (Action<Exception?>)typeof(BrokerSender)
                .GetField("_transactionEnrollmentCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(sender)!;
            var carryOverWait = (Dekaf.Internal.AsyncAutoResetSignal)typeof(BrokerSender)
                .GetField("_anyResponseCompleted", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(sender)!;

            enrollmentCompleted(null);

            // An idle loop waits on the channel, so the signal is still set for this check.
            await Assert.That(await carryOverWait.WaitAsync(0).AsTask().WaitAsync(cancellationToken)).IsTrue();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    public enum EnrollingRequestOutcome
    {
        Success,
        Error,
        Timeout,
        Disconnect
    }

    /// <summary>
    /// The leader whose produce enrolls new transaction partitions (TV2) holds the producer's
    /// enrollment lease until that request is answered. Every way the request can end must
    /// release it, or the other leaders' new partitions wait until their delivery timeout (#5075).
    /// </summary>
    [Test]
    [Timeout(30_000)]
    [Arguments(EnrollingRequestOutcome.Success)]
    [Arguments(EnrollingRequestOutcome.Error)]
    [Arguments(EnrollingRequestOutcome.Timeout)]
    [Arguments(EnrollingRequestOutcome.Disconnect)]
    public async Task ImplicitEnrollmentLease_IsReleasedWhenTheEnrollingRequestEnds(
        EnrollingRequestOutcome outcome,
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var retryResponse = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>(
            outcome == EnrollingRequestOutcome.Disconnect ? [response, retryResponse] : [response]);
        int sends = 0;
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(
            responses,
            () => (Interlocked.Increment(ref sends) == 1 ? sent : resent).TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        // A timed-out request past its delivery deadline fails instead of being sent again.
        ProducerOptions options = outcome == EnrollingRequestOutcome.Timeout
            ? CreateOptions(transactionalId: "test-transaction", deliveryTimeoutMs: 1_000, requestTimeoutMs: 1_000)
            : CreateOptions(transactionalId: "test-transaction", retryBackoffMs: 1, retryBackoffMaxMs: 1);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        int releases = 0;
        int enrollments = 0;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, exception) => acknowledged.TrySetResult(exception),
            produceApiVersion: ProduceRequest.ImplicitTransactionPartitionEnrollmentVersion,
            isTransactional: true,
            usesTransactionV2: true,
            brokerId: 7,
            tryEnsurePartitionsInTransaction: (_, _, _, _, _) => Interlocked.Increment(ref enrollments) == 1
                ? TransactionPartitionEnrollmentResult.EnrolledWithLease
                : TransactionPartitionEnrollmentResult.Enrolled,
            releaseTransactionEnrollmentLease: brokerId =>
            {
                Interlocked.Increment(ref releases);
                released.TrySetResult(brokerId);
            });
        accumulator.OnTransactionalBatchFailed = static (_, _, _, _) => true;

        try
        {
            sender.Enqueue(CreateTestBatch(
                valueTaskSourcePool, "test-topic", partition: 0, failureObserver: accumulator));
            await sent.Task.WaitAsync(cancellationToken);

            // The pass is over, but its request is still unanswered.
            await Assert.That(released.Task.IsCompleted).IsFalse();

            switch (outcome)
            {
                case EnrollingRequestOutcome.Success:
                    response.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 1));
                    break;
                case EnrollingRequestOutcome.Error:
                    response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.MessageTooLarge));
                    break;
                case EnrollingRequestOutcome.Disconnect:
                    response.SetException(new IOException("connection reset"));
                    break;
            }

            await Assert.That(await released.Task.WaitAsync(cancellationToken)).IsEqualTo(7);

            if (outcome == EnrollingRequestOutcome.Disconnect)
            {
                // The retry sends an enrolled partition, so it takes no lease.
                await resent.Task.WaitAsync(cancellationToken);
                retryResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 1));
            }

            Exception? exception = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(exception is null).IsEqualTo(
                outcome is EnrollingRequestOutcome.Success or EnrollingRequestOutcome.Disconnect);
            await Assert.That(Volatile.Read(ref releases)).IsEqualTo(1);
        }
        finally
        {
            response.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionEnrollmentFailure_FailsAffectedBatch(
        CancellationToken cancellationToken)
    {
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskPool = new ValueTaskSourcePool<RecordMetadata>();
        var enrollmentError = new TransactionException(
            ErrorCode.ProducerFenced,
            "Transaction partition enrollment failed.");
        BrokerSender sender = CreateSender(
            connectionPool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            isTransactional: true,
            tryEnsurePartitionsInTransaction: (batches, _, _, _, failedPartitions) =>
            {
                failedPartitions.Add(batches[0].TopicPartition);
                return TransactionPartitionEnrollmentResult.Failed(enrollmentError);
            });

        try
        {
            ReadyBatch batch = CreateTestBatch(valueTaskPool, "test-topic", partition: 0);
            ValueTask<bool> completion = batch.DoneTask;

            sender.Enqueue(batch);

            await Assert.That(await completion.AsTask().WaitAsync(cancellationToken)).IsFalse();
            await connectionPool.DidNotReceiveWithAnyArgs()
                .GetConnectionAsync(default, default);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionEnrollmentFailure_DoesNotFailLaterPendingPartition(
        CancellationToken cancellationToken)
    {
        var response = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>([response]);
        var sendStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool connectionPool, TestKafkaConnection _) = CreateMockConnection(responses, sendStarted.SetResult);
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskPool = new ValueTaskSourcePool<RecordMetadata>();
        int enrollmentCalls = 0;
        var firstPartitionPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var twoPartitionsPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Exception?>? enrollmentCompleted = null;
        var failedAcknowledgement = new TaskCompletionSource<Exception?>();
        var successfulAcknowledgement = new TaskCompletionSource<Exception?>();
        var enrollmentError = new TransactionException("Partition enrollment failed.");

        TransactionPartitionEnrollmentResult TryEnsure(
            ReadyBatch[] batches,
            int count,
            Action<Exception?> completed,
            HashSet<TopicPartition> pendingPartitions,
            HashSet<TopicPartition> failedPartitions)
        {
            int call = Interlocked.Increment(ref enrollmentCalls);
            if (call <= 2)
            {
                pendingPartitions.Add(batches[0].TopicPartition);
                enrollmentCompleted = completed;
                if (call == 1)
                {
                    firstPartitionPending.TrySetResult();
                }
                else
                {
                    twoPartitionsPending.TrySetResult();
                }

                return TransactionPartitionEnrollmentResult.Pending;
            }

            if (call == 3)
            {
                var failedPartition = new TopicPartition("test-topic", 0);
                var laterPartition = new TopicPartition("test-topic", 1);
                failedPartitions.Add(failedPartition);
                pendingPartitions.Add(laterPartition); // Simulates the long-lived pending accumulator.
                return TransactionPartitionEnrollmentResult.Failed(enrollmentError);
            }

            return TransactionPartitionEnrollmentResult.Enrolled;
        }

        BrokerSender sender = CreateSender(
            connectionPool,
            options,
            accumulator,
            (topicPartition, _, _, _, exception) =>
            {
                TaskCompletionSource<Exception?> completion = topicPartition.Partition == 0
                    ? failedAcknowledgement
                    : successfulAcknowledgement;
                completion.TrySetResult(exception);
            },
            isTransactional: true,
            tryEnsurePartitionsInTransaction: TryEnsure);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskPool, "test-topic", partition: 0));
            await firstPartitionPending.Task.WaitAsync(cancellationToken);
            sender.Enqueue(CreateTestBatch(valueTaskPool, "test-topic", partition: 1));
            await twoPartitionsPending.Task.WaitAsync(cancellationToken);
            enrollmentCompleted!(null);

            await Assert.That(await failedAcknowledgement.Task.WaitAsync(cancellationToken))
                .IsSameReferenceAs(enrollmentError);
            await sendStarted.Task.WaitAsync(cancellationToken);
            response.SetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 42));
            await Assert.That(await successfulAcknowledgement.Task.WaitAsync(cancellationToken)).IsNull();
        }
        finally
        {
            response.TrySetResult(CreateSuccessResponse("test-topic", partition: 1, baseOffset: 42));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionEnrollmentFailure_UnmutesRetryPartition(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse]);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        int sendCount = 0;
        (IConnectionPool connectionPool, TestKafkaConnection _) = CreateMockConnection(responses, () =>
            sendSignals[Interlocked.Increment(ref sendCount) - 1].TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskPool = new ValueTaskSourcePool<RecordMetadata>();
        TaskCompletionSource<Exception?>[] acknowledgements = new[]
        {
            new TaskCompletionSource<Exception?>(),
            new TaskCompletionSource<Exception?>()
        };
        int acknowledgementCount = 0;
        int enrollmentAttempts = 0;
        var enrollmentError = new TransactionException("Partition enrollment failed.");

        TransactionPartitionEnrollmentResult TryEnsure(
            ReadyBatch[] batches,
            int count,
            Action<Exception?> completed,
            HashSet<TopicPartition> pendingPartitions,
            HashSet<TopicPartition> failedPartitions)
        {
            if (Interlocked.Increment(ref enrollmentAttempts) != 2)
            {
                return TransactionPartitionEnrollmentResult.Enrolled;
            }

            failedPartitions.Add(batches[0].TopicPartition);
            return TransactionPartitionEnrollmentResult.Failed(enrollmentError);
        }

        BrokerSender sender = CreateSender(
            connectionPool,
            options,
            accumulator,
            (_, _, _, _, exception) =>
            {
                int index = Interlocked.Increment(ref acknowledgementCount) - 1;
                acknowledgements[index].TrySetResult(exception);
            },
            isTransactional: true,
            tryEnsurePartitionsInTransaction: TryEnsure);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskPool, "test-topic", partition: 0));
            await sendSignals[0].Task.WaitAsync(cancellationToken);
            firstResponse.SetResult(CreateErrorResponse(
                "test-topic", partition: 0, ErrorCode.NotLeaderOrFollower));
            await Assert.That(await acknowledgements[0].Task.WaitAsync(cancellationToken))
                .IsSameReferenceAs(enrollmentError);

            sender.Enqueue(CreateTestBatch(valueTaskPool, "test-topic", partition: 0));
            await sendSignals[1].Task.WaitAsync(cancellationToken);
            secondResponse.SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 42));
            await Assert.That(await acknowledgements[1].Task.WaitAsync(cancellationToken)).IsNull();
        }
        finally
        {
            firstResponse.TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 41));
            secondResponse.TrySetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 42));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_TransactionEnrollmentFailure_FailsEntireCarriedOverBacklog(
        CancellationToken cancellationToken)
    {
        // Regression test for the FailPendingTransactionEnrollmentBatches drain: a partition
        // whose enrollment stays pending accumulates a multi-entry carry-over backlog, and a
        // late enrollment failure must fail EVERY queued batch (not just the head) and leave
        // the send loop alive.
        IConnectionPool connectionPool = Substitute.For<IConnectionPool>();
        ProducerOptions options = CreateOptions(transactionalId: "test-transaction");
        var accumulator = new RecordAccumulator(options);
        var valueTaskPool = new ValueTaskSourcePool<RecordMetadata>();
        var enrollmentError = new TransactionException("Partition enrollment failed.");
        var partitionPending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Exception?>? enrollmentCompleted = null;

        BrokerSender sender = CreateSender(
            connectionPool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            isTransactional: true,
            tryEnsurePartitionsInTransaction: (batches, _, completed, pendingPartitions, _) =>
            {
                pendingPartitions.Add(batches[0].TopicPartition);
                enrollmentCompleted = completed;
                partitionPending.TrySetResult();
                return TransactionPartitionEnrollmentResult.Pending;
            });

        try
        {
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) first = CreateTestBatchWithDelivery(valueTaskPool, "test-topic", 0);
            sender.Enqueue(first.Batch);
            await partitionPending.Task.WaitAsync(cancellationToken);

            // Later batches for the pending partition divert straight to carry-over
            // ('O' diag) without another enrollment attempt, building the backlog.
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) second = CreateTestBatchWithDelivery(valueTaskPool, "test-topic", 0);
            (ReadyBatch Batch, Task<RecordMetadata> Delivery) third = CreateTestBatchWithDelivery(valueTaskPool, "test-topic", 0);
            sender.Enqueue(second.Batch);
            sender.Enqueue(third.Batch);
            await WaitUntilAsync(
                () => second.Batch.DiagTrace.Contains('O') && third.Batch.DiagTrace.Contains('O'),
                cancellationToken);

            enrollmentCompleted!(enrollmentError);

            await Assert.That(async () => await first.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<TransactionException>()
                .WithMessage(enrollmentError.Message);
            await Assert.That(async () => await second.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<TransactionException>()
                .WithMessage(enrollmentError.Message);
            await Assert.That(async () => await third.Delivery.WaitAsync(cancellationToken))
                .ThrowsExactly<TransactionException>()
                .WithMessage(enrollmentError.Message);
            await Assert.That(sender.IsAlive).IsTrue();
            await connectionPool.DidNotReceiveWithAnyArgs()
                .GetConnectionAsync(default, default);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_NonIdempotent_ErrorMutesUntilSamePartitionPipelineDrains(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var firstRetryResponse = new TaskCompletionSource<ProduceResponse>();
        var secondRetryResponse = new TaskCompletionSource<ProduceResponse>();
        var thirdResponse = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse, firstRetryResponse, secondRetryResponse, thirdResponse]);
        TaskCompletionSource[] sends = Enumerable.Range(0, 5).Select(_ => new TaskCompletionSource()).ToArray();
        int sendCount = 0;
        ReadyBatch? thirdBatch = null;
        bool thirdSentBeforeLastRetry = false;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            if (index == 3)
            {
                // Runs on the send loop, so the loop cannot start another send during this read.
                thirdSentBeforeLastRetry = Volatile.Read(ref thirdBatch)!.DiagTrace.Contains('S');
            }

            if (index < sends.Length)
            {
                sends[index].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 5,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        int acknowledged = 0;
        var allAcknowledged = new TaskCompletionSource();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
        {
            if (exception is null && Interlocked.Increment(ref acknowledged) == 3)
            {
                allAcknowledged.TrySetResult();
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await sends[0].Task.WaitAsync(cancellationToken);
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await sends[1].Task.WaitAsync(cancellationToken);

            firstResponse.SetResult(CreateErrorResponse("test-topic", 0, ErrorCode.RequestTimedOut));
            await WaitUntilAsync(
                () => accumulator.IsMuted(new TopicPartition("test-topic", 0)),
                cancellationToken);

            // Put the loop in its response-only wait before enqueueing. Enqueue alone
            // cannot wake that wait while the test withholds the second response.
            await WaitUntilAsync(() => sender.HasResponseWaiterForTesting, cancellationToken);
            thirdBatch = CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0);
            sender.Enqueue(thirdBatch);
            sender.WakeForTransactionAbort();

            await WaitUntilAsync(() => thirdBatch.DiagTrace.Contains('O'), cancellationToken);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);

            secondResponse.SetResult(CreateErrorResponse("test-topic", 0, ErrorCode.RequestTimedOut));
            await sends[2].Task.WaitAsync(cancellationToken);
            await Assert.That(accumulator.IsMuted(thirdBatch.TopicPartition)).IsTrue();

            firstRetryResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));
            await sends[3].Task.WaitAsync(cancellationToken);

            // Sending the last retry lifts the mute, so the third batch may already be pipelined
            // behind it. Only their order is guaranteed, not that the third batch is still unsent.
            await Assert.That(thirdSentBeforeLastRetry).IsFalse();

            secondRetryResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 43));
            await sends[4].Task.WaitAsync(cancellationToken);
            thirdResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 44));
            await allAcknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_NonIdempotent_EarlierError_RetriesAfterLaterSuccess(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var retryResponse = new TaskCompletionSource<ProduceResponse>();
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse, retryResponse]);
        TaskCompletionSource[] sends = Enumerable.Range(0, 3).Select(_ => new TaskCompletionSource()).ToArray();
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => sends[Interlocked.Increment(ref sendCount) - 1].TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 5,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        int acknowledged = 0;
        var allAcknowledged = new TaskCompletionSource();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
        {
            if (exception is null && Interlocked.Increment(ref acknowledged) == 2)
            {
                allAcknowledged.TrySetResult();
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await sends[0].Task.WaitAsync(cancellationToken);
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await sends[1].Task.WaitAsync(cancellationToken);

            firstResponse.SetResult(CreateErrorResponse(
                "test-topic", partition: 0, ErrorCode.RequestTimedOut));
            secondResponse.SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 42));

            // The later request may already be appended. The retry waits for it to drain,
            // then writes afterward: this is Kafka's non-idempotent retry-reordering trade-off.
            await sends[2].Task.WaitAsync(cancellationToken);
            retryResponse.SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 43));
            await allAcknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_PipelinedProduce_ReleasesBufferMemoryOnlyAfterWriteCompletes(CancellationToken cancellationToken)
    {
        var responseTcs = new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCanComplete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var connection = new TestKafkaConnection();

        async ValueTask<Task<ProduceResponse>> CompleteAfterWriteGate()
        {
            writeStarted.TrySetResult();
            await writeCanComplete.Task.ConfigureAwait(false);
            return responseTcs.Task;
        }

        connection.SendProducePipelinedAfterWrite = CompleteAfterWriteGate;

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var acknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, ex) =>
        {
            if (ex is null)
            {
                acknowledged.TrySetResult();
            }
        });

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0, markMemoryReleased: false, dataSize: 0);
            await Assert.That(batch.MemoryReleased).IsFalse();

            sender.Enqueue(batch);
            await writeStarted.Task.WaitAsync(cancellationToken);

            await Assert.That(batch.MemoryReleased).IsFalse();
            await Assert.That(acknowledged.Task.IsCompleted).IsFalse();

            writeCanComplete.SetResult();
            await WaitUntilAsync(() => batch.MemoryReleased, cancellationToken);

            await Assert.That(acknowledged.Task.IsCompleted).IsFalse();

            responseTcs.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));
            await acknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ConnectionSetupSlowerThanSendBudget_IsNotRestarted(
        CancellationToken cancellationToken)
    {
        // A TCP/TLS/SASL setup slower than the 1.5s send budget used to be cancelled by the
        // send that gave up waiting, and the retry started another one from scratch: a broker
        // that needs longer than the budget could never be reached.
        var responseTcs = new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(responseTcs);
        var connection = new TestKafkaConnection();
        ScriptedProduceResponses scripted = RegisterScript(responseQueue);
        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted.Dequeue());
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        var setupCompletes = new TaskCompletionSource<IKafkaConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken setupToken = CancellationToken.None;
        int setupCalls = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                Interlocked.Increment(ref setupCalls);
                setupToken = callInfo.Arg<CancellationToken>();
                return new ValueTask<IKafkaConnection>(setupCompletes.Task.WaitAsync(setupToken));
            });

        ProducerOptions options = CreateOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, ex) => acknowledged.TrySetResult(ex));

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            // The first send gives up after the send budget and re-enqueues the batch.
            await WaitUntilAsync(() => batch.RetryFailureCount >= 1, cancellationToken);
            await Assert.That(Volatile.Read(ref setupCalls)).IsEqualTo(1);
            await Assert.That(setupToken.IsCancellationRequested).IsFalse();
            await Assert.That(acknowledged.Task.IsCompleted).IsFalse();

            setupCompletes.SetResult(connection);
            await WaitUntilAsync(() => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 1, cancellationToken);
            responseTcs.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));

            await Assert.That(await acknowledged.Task.WaitAsync(cancellationToken)).IsNull();
            await Assert.That(Volatile.Read(ref setupCalls)).IsEqualTo(1);
        }
        finally
        {
            setupCompletes.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ConnectionSetupFailsAfterSendGaveUp_ReportsFailureAndRetries(
        CancellationToken cancellationToken)
    {
        var responseTcs = new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(responseTcs);
        var connection = new TestKafkaConnection();
        ScriptedProduceResponses scripted = RegisterScript(responseQueue);
        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted.Dequeue());
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        var setupFailure = new KafkaException(ErrorCode.RequestTimedOut, "Connection setup timeout after 30000ms to broker 1 (broker-a:9092)");
        var firstSetup = new TaskCompletionSource<IKafkaConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        int setupCalls = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                int call = Interlocked.Increment(ref setupCalls);
                return call == 1
                    ? new ValueTask<IKafkaConnection>(firstSetup.Task.WaitAsync(callInfo.Arg<CancellationToken>()))
                    : new ValueTask<IKafkaConnection>(connection);
            });

        ProducerOptions options = CreateOptions(retryBackoffMs: 1, retryBackoffMaxMs: 1);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, ex) => acknowledged.TrySetResult(ex));

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            await WaitUntilAsync(() => batch.RetryFailureCount >= 1, cancellationToken);
            await Assert.That(Volatile.Read(ref setupCalls)).IsEqualTo(1);

            // The pending setup fails after the first send gave up on it; the send that
            // picks the failure up reports it and starts a new setup.
            firstSetup.SetException(setupFailure);
            await WaitUntilAsync(() => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 1, cancellationToken);
            responseTcs.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));

            await Assert.That(await acknowledged.Task.WaitAsync(cancellationToken)).IsNull();
            await Assert.That(Volatile.Read(ref setupCalls)).IsEqualTo(2);
        }
        finally
        {
            firstSetup.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ResponseCompletion_WakesSendLoopAndProcessesBatch(CancellationToken cancellationToken)
    {
        // Verifies that when a response task completes, the response completion callback
        // pushes a ResponseCompleted event to the unified channel, waking the send loop.

        var tcs = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs);

        var requestSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () => requestSent.TrySetResult());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var acknowledged = new TaskCompletionSource<(long offset, int count)>();

        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, count, ex) =>
        {
            if (ex is null)
            {
                acknowledged.TrySetResult((offset, count));
            }
        });

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            // Wait for the send loop to actually send the request
            await requestSent.Task.WaitAsync(cancellationToken);

            // Complete the response — UnsafeOnCompleted callback pushes event, send loop wakes and processes
            tcs.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 42));

            // Wait for acknowledgement (with timeout to detect missed wakeup)
            (long offset, int count) result = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(result.offset).IsEqualTo(42);
            await Assert.That(result.count).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_InFlightLimitEnforced_SecondBatchWaitsForFirstResponse(CancellationToken cancellationToken)
    {
        // Publish batch 2 while the send loop is deliberately held at the coalescing gate.
        // EnqueueBulk writes separate channel events, so relying on two consecutive writes
        // allowed caller preemption to split the wave and strand the unused scripted response.
        var response = new TaskCompletionSource<ProduceResponse>();
        var requestSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var coalesceStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseCoalesce = new ManualResetEventSlim();
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([response]),
            onSend: () =>
            {
                Interlocked.Increment(ref sendCount);
                requestSent.TrySetResult();
            });
        connection.CaptureProduceRequests = true;
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 1);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            static (_, _, _, _, _) =>
            {
            },
            onWaveCoalesceStarted: () =>
            {
                coalesceStarted.TrySetResult();
                releaseCoalesce.Wait(cancellationToken);
            });
        (ReadyBatch batch1, Task<RecordMetadata> delivery1) = CreateTestBatchWithDelivery(vtPool, "test-topic", 0);
        (ReadyBatch batch2, Task<RecordMetadata> delivery2) = CreateTestBatchWithDelivery(vtPool, "test-topic", 1);
        Task<RecordMetadata[]> deliveries = Task.WhenAll(delivery1, delivery2);
        Task deliveryCompletion = deliveries;
        bool batch1Enqueued = false;
        bool batch2Enqueued = false;

        try
        {
            SeedKnownPartitions(sender, batch1.TopicPartition, batch2.TopicPartition);
            sender.Enqueue(batch1);
            batch1Enqueued = true;
            await coalesceStarted.Task.WaitAsync(cancellationToken);

            sender.Enqueue(batch2);
            batch2Enqueued = true;
            releaseCoalesce.Set();
            await requestSent.Task.WaitAsync(cancellationToken);

            response.SetResult(new ProduceResponse
            {
                TopicCount = 1,
                Responses =
                [
                    new ProduceResponseTopicData
                    {
                        Name = "test-topic",
                        PartitionCount = 2,
                        PartitionResponses =
                        [
                            new ProduceResponsePartitionData
                            {
                                Index = 0,
                                ErrorCode = ErrorCode.None,
                                BaseOffset = 100
                            },
                            new ProduceResponsePartitionData
                            {
                                Index = 1,
                                ErrorCode = ErrorCode.None,
                                BaseOffset = 200
                            }
                        ]
                    }
                ]
            });

            RecordMetadata[] metadata = await deliveries.WaitAsync(cancellationToken);
            await Assert.That(metadata[0].Offset).IsEqualTo(100);
            await Assert.That(metadata[1].Offset).IsEqualTo(200);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);
            await Assert.That(connection.CapturedProduceRequests.Count).IsEqualTo(1);
            await Assert.That(connection.CapturedProduceRequests[0].Topics.Count).IsEqualTo(2);
        }
        finally
        {
            releaseCoalesce.Set();
            response.TrySetCanceled(CancellationToken.None);
            if (!batch1Enqueued || !batch2Enqueued)
            {
                var failure = new OperationCanceledException("Batch was not enqueued before test cleanup.");
                if (!batch1Enqueued)
                {
                    batch1.Fail(failure);
                }

                if (!batch2Enqueued)
                {
                    batch2.Fail(failure);
                }
            }

            await sender.DisposeAsync();
            await deliveryCompletion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_SequentialRequests_SecondSendsAfterFirstResponseCompletes(CancellationToken cancellationToken)
    {
        // With maxInFlight=1, enqueue batches sequentially so each becomes its own
        // request. The second request can only be sent after the first response completes.
        // This verifies the in-flight wait loop correctly uses _pendingResponses.Count
        // and wakes via the event channel.

        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 1);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var allAcknowledged = new TaskCompletionSource();
        int ackCount = 0;

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, ex) =>
        {
            if (ex is null && Interlocked.Increment(ref ackCount) >= 2)
            {
                allAcknowledged.TrySetResult();
            }
        });

        try
        {
            // Enqueue first batch — send loop sends it immediately
            ReadyBatch batch1 = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch1);

            // Wait for first request to be sent (deterministic, no Task.Delay)
            await sendSignals[0].Task.WaitAsync(cancellationToken);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);

            // Enqueue second batch while first is still in-flight
            ReadyBatch batch2 = CreateTestBatch(vtPool, "test-topic", 1);
            sender.Enqueue(batch2);

            // Second request should NOT have been sent yet (in-flight limit).
            // Give a brief moment for the send loop to process, then verify.
            await Task.Delay(50, cancellationToken);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);

            // Complete first response — frees in-flight slot
            tcs1.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));

            // Wait for second request to be sent (deterministic)
            await sendSignals[1].Task.WaitAsync(cancellationToken);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);

            // Complete second response
            tcs2.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));

            await allAcknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_InFlightByteBudget_SecondLargeRequestWaitsForFirstResponse(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse]);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        int sendCount = 0;

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 100,
            enableAdaptiveConnections: false,
            enableIdempotence: false,
            batchSize: 100);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1, dataSize: 5_000));

            var observationWindow = Task.Delay(100, cancellationToken);
            Task firstCompleted = await Task.WhenAny(sendSignals[1].Task, observationWindow);
            await Assert.That(firstCompleted).IsSameReferenceAs(observationWindow);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(1);

            firstResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));
            await sendSignals[1].Task.WaitAsync(cancellationToken);
            secondResponse.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_InFlightByteBudget_DoesNotBlockIdleConnection(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse]);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        int sendCount = 0;

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 100,
            connectionsPerBroker: 2,
            enableAdaptiveConnections: false,
            enableIdempotence: false,
            batchSize: 100);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1, dataSize: 5_000));
            await sendSignals[1].Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            firstResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));
            secondResponse.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_BlockedBucket_DoesNotPreventFreshWorkOnIdleConnection(
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<ProduceResponse>[] responses = new[]
        {
            new TaskCompletionSource<ProduceResponse>(),
            new TaskCompletionSource<ProduceResponse>(),
            new TaskCompletionSource<ProduceResponse>(),
            new TaskCompletionSource<ProduceResponse>()
        };
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(responses);
        TaskCompletionSource[] sendSignals = new[]
        {
            new TaskCompletionSource(),
            new TaskCompletionSource(),
            new TaskCompletionSource(),
            new TaskCompletionSource()
        };
        int sendCount = 0;

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 100,
            connectionsPerBroker: 2,
            enableAdaptiveConnections: false,
            enableIdempotence: false,
            batchSize: 100);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var blockedBucketRequeued = new TaskCompletionSource();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            onBlockedBucketRequeued: () => blockedBucketRequeued.TrySetResult());

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            // Partition 2 shares the saturated connection with partition 0. Partition 1
            // can send immediately, and partition 3 must remain serviceable afterward.
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 2, dataSize: 5_000));
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1, dataSize: 10));
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            await blockedBucketRequeued.Task.WaitAsync(cancellationToken);
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 3, dataSize: 10));
            await sendSignals[2].Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

            responses[0].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));
            responses[1].SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));
            responses[2].SetResult(CreateSuccessResponse("test-topic", 3, baseOffset: 300));
            await sendSignals[3].Task.WaitAsync(cancellationToken);
            responses[3].SetResult(CreateSuccessResponse("test-topic", 2, baseOffset: 400));
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_BlockedBucket_KeepsRetryAheadOfNewerRetryOfItsPartition(
        CancellationToken cancellationToken)
    {
        // #3798: a retry coalesced into a bucket whose connection is saturated goes back to
        // carry-over. It must keep its retry state, so the partition's older retry is sent
        // before the newer one when the connection frees up.
        TaskCompletionSource<ProduceResponse>[] responses = Enumerable.Range(0, 5)
            .Select(_ => new TaskCompletionSource<ProduceResponse>())
            .ToArray();
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>(responses));
        connection.CaptureProduceRequests = true;
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 5,
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            connectionsPerBroker: 2,
            enableAdaptiveConnections: false,
            batchSize: 100);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        int blockedBucketRequeues = 0;
        int requeuesAfterSecondFailure = 0;
        ReadyBatch? second = null;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            onBlockedBucketRequeued: () =>
            {
                Interlocked.Increment(ref blockedBucketRequeues);
                // Runs on the send loop, which records the failure, so this read is current.
                // A pass after the second failure holds both retries of the partition.
                if (Volatile.Read(ref second) is { RetryFailureCount: > 0 })
                {
                    Interlocked.Increment(ref requeuesAfterSecondFailure);
                }
            });

        object[] SentBatches(int request)
        {
            lock (connection.CapturedProduceRequests)
            {
                return connection.CapturedProduceRequests[request].RecordBatches.ToArray();
            }
        }

        Task WaitForAsync(Func<bool> condition, string step)
        {
            return TestWait.UntilAsync(
                condition,
                TimeSpan.FromSeconds(30),
                () => $"{step}: requests={connection.CapturedProduceRequestCount}, " +
                    $"blockedRequeues={Volatile.Read(ref blockedBucketRequeues)}, " +
                    $"requeuesAfterSecondFailure={Volatile.Read(ref requeuesAfterSecondFailure)}",
                cancellationToken,
                pollInterval: TimeSpan.FromMilliseconds(1));
        }

        try
        {
            // Partitions 0 and 2 share connection 0.
            ReadyBatch first = CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 10);
            second = CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 10);
            RecordBatch firstRecords = first.RecordBatch;
            RecordBatch secondRecords = second.RecordBatch;
            sender.Enqueue(first);
            await WaitForAsync(() => connection.CapturedProduceRequestCount == 1, "first request");
            sender.Enqueue(second);
            await WaitForAsync(() => connection.CapturedProduceRequestCount == 2, "second request");

            // Fill connection 0's in-flight byte budget.
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 2, dataSize: 5_000));
            await WaitForAsync(() => connection.CapturedProduceRequestCount == 3, "saturating request");

            responses[0].SetResult(CreateErrorResponse("test-topic", 0, ErrorCode.NotEnoughReplicas));
            await WaitForAsync(() => Volatile.Read(ref blockedBucketRequeues) >= 1, "first retry blocked");
            responses[1].SetResult(CreateErrorResponse("test-topic", 0, ErrorCode.NotEnoughReplicas));
            await WaitForAsync(
                () => Volatile.Read(ref requeuesAfterSecondFailure) >= 1, "both retries blocked");

            responses[2].SetResult(CreateSuccessResponse("test-topic", 2, baseOffset: 300));
            // Idempotent retries pipeline, so the second retry may already be written.
            await WaitForAsync(() => connection.CapturedProduceRequestCount >= 4, "first retry sent");
            object[] firstRetry = SentBatches(3);
            responses[3].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));
            await WaitForAsync(() => connection.CapturedProduceRequestCount == 5, "second retry sent");
            object[] secondRetry = SentBatches(4);
            responses[4].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 101));

            await Assert.That(firstRetry.Length).IsEqualTo(1);
            await Assert.That(ReferenceEquals(firstRetry[0], firstRecords)).IsTrue();
            await Assert.That(secondRetry.Length).IsEqualTo(1);
            await Assert.That(ReferenceEquals(secondRetry[0], secondRecords)).IsTrue();
        }
        finally
        {
            foreach (TaskCompletionSource<ProduceResponse> response in responses)
            {
                response.TrySetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
            }

            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_StaleAfterWrite_ByteAccountingSkipsNulledBatch(
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<ProduceResponse>[] responses = new[]
        {
            new TaskCompletionSource<ProduceResponse>(),
            new TaskCompletionSource<ProduceResponse>()
        };
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(responses);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        ReadyBatch? staleBatch = null;
        int sendCount = 0;

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            if (index == 0)
            {
                Interlocked.Exchange(ref staleBatch!._returnedToPool, 1);
            }

            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 100,
            enableAdaptiveConnections: false,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var acknowledged = new TaskCompletionSource();
        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, _, _, _, ex) =>
        {
            if (tp.Partition == 1 && ex is null)
            {
                acknowledged.TrySetResult();
            }
        });

        try
        {
            staleBatch = CreateTestBatch(valueTaskSourcePool, "test-topic", 0);
            sender.Enqueue(staleBatch);
            await sendSignals[0].Task.WaitAsync(cancellationToken);
            responses[0].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1));
            await sendSignals[1].Task.WaitAsync(cancellationToken);
            responses[1].SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));
            await acknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_FaultedResponse_WakesSendLoopAndRetries(CancellationToken cancellationToken)
    {
        // When a response task faults (e.g., connection error), the response completion callback
        // pushes a ResponseCompleted event. The send loop processes it and retries the batch.

        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2); // For the retry

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var acknowledged = new TaskCompletionSource<long>();

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                acknowledged.TrySetResult(offset);
            }
        });

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            // Wait for first send (deterministic)
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            // Fault the response — send loop should wake and retry
            tcs1.SetException(new IOException("Connection reset"));

            // Wait for retry send (deterministic — send loop retries after backoff)
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            // Complete the retry response
            tcs2.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 99));

            // Batch should eventually be acknowledged
            long offset = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(offset).IsEqualTo(99);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_SendFailure_RefreshesMetadataAndReroutes(CancellationToken cancellationToken)
    {
        const string Topic = "test-topic";
        var staleConnection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
                ValueTask.FromException<Task<ProduceResponse>>(new IOException("Leader connection closed"))
        };
        IKafkaConnection metadataConnection = Substitute.For<IKafkaConnection>();
        int metadataRequests = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
            .Returns(
                new ValueTask<IKafkaConnection>(staleConnection),
                new ValueTask<IKafkaConnection>(metadataConnection));
        metadataConnection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        metadataConnection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref metadataRequests);
                return new ValueTask<MetadataResponse>(CreateLeaderMetadataResponse(Topic, leaderId: 2, leaderEpoch: 2));
            });

        ProducerOptions options = CreateOptions(retryBackoffMs: 10, retryBackoffMaxMs: 10);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateLeaderMetadataResponse(Topic, leaderId: 1, leaderEpoch: 1));
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var rerouted = new TaskCompletionSource<ReadyBatch>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: (_, _, _, _, _) =>
            {
            },
            metadataManager,
            rerouteBatch: (batch, _) => rerouted.TrySetResult(batch));

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, Topic, partition: 0);
            sender.Enqueue(batch);

            ReadyBatch reroutedBatch = await rerouted.Task.WaitAsync(cancellationToken);

            await Assert.That(reroutedBatch).IsSameReferenceAs(batch);
            await Assert.That(Volatile.Read(ref metadataRequests)).IsEqualTo(1);
            await Assert.That(metadataManager.Metadata.GetPartitionLeader(Topic, 0)!.NodeId).IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_SingleRequestWaveFailure_RefreshesMetadataOncePerTopic(
        CancellationToken cancellationToken)
    {
        const string Topic = "test-topic";
        var staleConnection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
                ValueTask.FromException<Task<ProduceResponse>>(new IOException("Leader connection closed"))
        };
        IKafkaConnection metadataConnection = Substitute.For<IKafkaConnection>();
        int metadataRequests = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
            .Returns(
                new ValueTask<IKafkaConnection>(staleConnection),
                new ValueTask<IKafkaConnection>(metadataConnection));
        metadataConnection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        metadataConnection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref metadataRequests);
                return new ValueTask<MetadataResponse>(CreateLeaderMetadataResponse(
                    Topic, leaderId: 2, leaderEpoch: 2, partitionCount: 2));
            });

        ProducerOptions options = CreateOptions(retryBackoffMs: 10, retryBackoffMaxMs: 10);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateLeaderMetadataResponse(
            Topic, leaderId: 1, leaderEpoch: 1, partitionCount: 2));
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var rerouted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int reroutedCount = 0;
        ReadyBatch firstBatch = CreateTestBatch(valueTaskSourcePool, Topic, partition: 0);
        ReadyBatch secondBatch = CreateTestBatch(valueTaskSourcePool, Topic, partition: 1);
        using var waveCoalesceStarted = new ManualResetEventSlim();
        using var bulkPublishCompleted = new ManualResetEventSlim();
        var eventChannel = new FirstWriteBlockingChannel<BrokerSender.SendLoopEvent>(
            () => waveCoalesceStarted.Wait(cancellationToken));
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: (_, _, _, _, _) =>
            {
            },
            metadataManager,
            rerouteBatch: (_, _) =>
            {
                if (Interlocked.Increment(ref reroutedCount) == 2)
                {
                    rerouted.TrySetResult();
                }
            },
            onWaveCoalesceStarted: () =>
            {
                waveCoalesceStarted.Set();
                bulkPublishCompleted.Wait(cancellationToken);
            },
            eventChannel: eventChannel);

        // Model producer-thread preemption after publishing the first of two bulk events.
        // Pre-seeding the known wave width makes the sender enter its coalescing hook; the
        // hook then deterministically publishes the sibling before the request is sealed.
        var knownPartitions = (HashSet<TopicPartition>)typeof(BrokerSender).GetField(
            "_knownPartitions",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        knownPartitions.Add(new TopicPartition(Topic, 0));
        knownPartitions.Add(new TopicPartition(Topic, 1));

        try
        {
            var bulkPublish = Task.Run(
                () =>
                {
                    try
                    {
                        sender.EnqueueBulk([firstBatch, secondBatch]);
                    }
                    finally
                    {
                        bulkPublishCompleted.Set();
                    }
                },
                CancellationToken.None);

            await rerouted.Task.WaitAsync(cancellationToken);
            await bulkPublish.WaitAsync(cancellationToken);

            await Assert.That(staleConnection.SendPipelinedAfterWriteCalls).IsEqualTo(1);
            await Assert.That(Volatile.Read(ref metadataRequests)).IsEqualTo(1);
            await Assert.That(accumulator.IsMuted(firstBatch.TopicPartition)).IsFalse();
            await Assert.That(accumulator.IsMuted(secondBatch.TopicPartition)).IsFalse();
        }
        finally
        {
            waveCoalesceStarted.Set();
            bulkPublishCompleted.Set();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    private sealed class FirstWriteBlockingChannel<T> : Channel<T>
    {
        internal FirstWriteBlockingChannel(Action afterFirstWrite)
        {
            var inner = Channel.CreateUnbounded<T>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false
            });
            Reader = inner.Reader;
            Writer = new FirstWriteBlockingWriter(inner.Writer, afterFirstWrite);
        }

        private sealed class FirstWriteBlockingWriter(
            ChannelWriter<T> inner,
            Action afterFirstWrite) : ChannelWriter<T>
        {
            private Action? _afterFirstWrite = afterFirstWrite;

            public override bool TryComplete(Exception? error = null)
            {
                return inner.TryComplete(error);
            }

            public override bool TryWrite(T item)
            {
                bool written = inner.TryWrite(item);
                if (written)
                {
                    Interlocked.Exchange(ref _afterFirstWrite, null)?.Invoke();
                }

                return written;
            }

            public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default)
            {
                return inner.WaitToWriteAsync(cancellationToken);
            }
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_ParallelSendFailures_RefreshMetadataOncePerTopic(
        CancellationToken cancellationToken)
    {
        const string Topic = "test-topic";
        var firstFailedConnection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
                ValueTask.FromException<Task<ProduceResponse>>(new IOException("First leader connection closed"))
        };
        var secondFailedConnection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
                ValueTask.FromException<Task<ProduceResponse>>(new IOException("Second leader connection closed"))
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(firstFailedConnection));
        pool.GetConnectionByIndexAsync(1, 1, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(secondFailedConnection));

        IKafkaConnection metadataConnection = Substitute.For<IKafkaConnection>();
        int metadataRequests = 0;
        var duplicateMetadataRequest = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(metadataConnection));
        metadataConnection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        metadataConnection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref metadataRequests) > 1)
                {
                    duplicateMetadataRequest.TrySetResult();
                }

                return new ValueTask<MetadataResponse>(CreateLeaderMetadataResponse(
                    Topic, leaderId: 2, leaderEpoch: 2, partitionCount: 2));
            });

        ProducerOptions options = CreateOptions(
            maxInFlight: 2,
            retryBackoffMs: 500,
            retryBackoffMaxMs: 500,
            connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateLeaderMetadataResponse(
            Topic, leaderId: 1, leaderEpoch: 1, partitionCount: 2));
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var allRerouted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reroutedBatches = new ConcurrentQueue<ReadyBatch>();
        int reroutedCount = 0;
        ReadyBatch firstBatch = CreateTestBatch(valueTaskSourcePool, Topic, partition: 0);
        ReadyBatch secondBatch = CreateTestBatch(valueTaskSourcePool, Topic, partition: 1);
        using var waveCoalesceStarted = new ManualResetEventSlim();
        using var bulkPublishCompleted = new ManualResetEventSlim();
        var eventChannel = new FirstWriteBlockingChannel<BrokerSender.SendLoopEvent>(
            () => waveCoalesceStarted.Wait(cancellationToken));
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            onAcknowledgement: (_, _, _, _, _) =>
            {
            },
            metadataManager,
            rerouteBatch: (batch, _) =>
            {
                reroutedBatches.Enqueue(batch);
                if (Interlocked.Increment(ref reroutedCount) == 2)
                {
                    allRerouted.TrySetResult();
                }
            },
            onWaveCoalesceStarted: () =>
            {
                waveCoalesceStarted.Set();
                bulkPublishCompleted.Wait(cancellationToken);
            },
            eventChannel: eventChannel);

        var knownPartitions = (HashSet<TopicPartition>)typeof(BrokerSender).GetField(
            "_knownPartitions",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        knownPartitions.Add(firstBatch.TopicPartition);
        knownPartitions.Add(secondBatch.TopicPartition);

        try
        {
            var bulkPublish = Task.Run(
                () =>
                {
                    try
                    {
                        sender.EnqueueBulk([firstBatch, secondBatch]);
                    }
                    finally
                    {
                        bulkPublishCompleted.Set();
                    }
                },
                CancellationToken.None);

            Task firstResult = await Task.WhenAny(allRerouted.Task, duplicateMetadataRequest.Task)
                .WaitAsync(cancellationToken);
            await bulkPublish.WaitAsync(cancellationToken);

            await Assert.That(firstResult).IsSameReferenceAs(allRerouted.Task);
            await Assert.That(Volatile.Read(ref metadataRequests)).IsEqualTo(1);
            await Assert.That(reroutedBatches.Any(batch => ReferenceEquals(batch, firstBatch))).IsTrue();
            await Assert.That(reroutedBatches.Any(batch => ReferenceEquals(batch, secondBatch))).IsTrue();
        }
        finally
        {
            waveCoalesceStarted.Set();
            bulkPublishCompleted.Set();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_ParallelSendFailure_MutesPartitionBeforeSiblingWriteCompletes(
        CancellationToken cancellationToken)
    {
        const string Topic = "test-topic";
        var failedConnection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
                ValueTask.FromException<Task<ProduceResponse>>(new IOException("Leader connection closed"))
        };
        var siblingWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSiblingWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var siblingConnection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = async () =>
            {
                siblingWriteStarted.TrySetResult();
                await releaseSiblingWrite.Task;
                return Task.FromResult(CreateSuccessResponse(Topic, partition: 1, baseOffset: 0));
            }
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionByIndexAsync(1, 0, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(failedConnection));
        pool.GetConnectionByIndexAsync(1, 1, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(siblingConnection));
        IKafkaConnection metadataConnection = Substitute.For<IKafkaConnection>();
        var metadataRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.GetConnectionAsync(1, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(metadataConnection));
        metadataConnection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        metadataConnection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                metadataRefreshStarted.TrySetResult();
                return new ValueTask<MetadataResponse>(CreateLeaderMetadataResponse(
                    Topic, leaderId: 2, leaderEpoch: 2));
            });

        ProducerOptions options = CreateOptions(
            maxInFlight: 2,
            retryBackoffMs: 10_000,
            retryBackoffMaxMs: 10_000,
            connectionsPerBroker: 2);
        var accumulator = new RecordAccumulator(options);
        await using var metadataManager = new MetadataManager(pool, options.BootstrapServers);
        metadataManager.Metadata.Update(CreateLeaderMetadataResponse(Topic, leaderId: 1, leaderEpoch: 1));
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            metadataManager);

        try
        {
            ReadyBatch failedBatch = CreateTestBatch(vtPool, Topic, partition: 0);
            ReadyBatch siblingBatch = CreateTestBatch(vtPool, Topic, partition: 1);
            sender.EnqueueBulk([failedBatch, siblingBatch]);

            await siblingWriteStarted.Task.WaitAsync(cancellationToken);
            await metadataRefreshStarted.Task.WaitAsync(cancellationToken);

            await Assert.That(accumulator.IsMuted(failedBatch.TopicPartition)).IsTrue();
            await Assert.That(failedBatch.RetryNotBefore).IsGreaterThan(0);
        }
        finally
        {
            releaseSiblingWrite.TrySetResult();
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_MultipleInFlight_AllResponsesProcessed(CancellationToken cancellationToken)
    {
        // With maxInFlight=5, multiple requests can be in-flight simultaneously.
        // Completing responses in any order should work because each response
        // pushes a ResponseCompleted event to the unified channel.

        const int BatchCount = 3;
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        var tcsList = new List<TaskCompletionSource<ProduceResponse>>();
        for (int i = 0; i < BatchCount; i++)
        {
            var tcs = new TaskCompletionSource<ProduceResponse>();
            tcsList.Add(tcs);
            responseQueue.Enqueue(tcs);
        }

        int sendCount = 0;
        var allSent = new TaskCompletionSource();

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            // Batches may coalesce into fewer requests, so signal when all TCSs are dequeued
            if (Interlocked.Increment(ref sendCount) >= 1)
            {
                allSent.TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 5);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackOffsets = new List<long>();
        var allAcknowledged = new TaskCompletionSource();

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackOffsets)
                {
                    ackOffsets.Add(offset);
                    if (ackOffsets.Count >= BatchCount)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            // Enqueue batches on different partitions
            for (int i = 0; i < BatchCount; i++)
            {
                ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", i);
                sender.Enqueue(batch);
            }

            // Wait for at least one send to occur (deterministic)
            await allSent.Task.WaitAsync(cancellationToken);

            // Complete responses. Batches may coalesce into fewer requests, so each
            // response must include ALL partition data. Complete in reverse order to
            // verify order-independent processing.
            //
            // Each TCS gets its OWN ProduceResponse instance. The send loop returns every
            // processed response to a shared pool (ProduceResponse.Return resets TopicCount
            // to 0). When the batches are sent as more than one request — a legal, timing-
            // dependent coalescing outcome — sharing a single instance across the TCSs would
            // let the first processed request blank the data before later requests read it,
            // leaving their batches unacknowledged and hanging the test.
            static ProduceResponse CreateCombinedResponse(int batchCount)
            {
                return new()
                {
                    TopicCount = 1,
                    Responses =
                    [
                        new ProduceResponseTopicData
                        {
                            Name = "test-topic",
                            PartitionCount = batchCount,
                            PartitionResponses = Enumerable.Range(0, batchCount)
                                .Select(i => new ProduceResponsePartitionData
                                {
                                    Index = i,
                                    ErrorCode = ErrorCode.None,
                                    BaseOffset = (i + 1) * 100
                                }).ToArray()
                        }
                    ]
                };
            }

            for (int i = BatchCount - 1; i >= 0; i--)
            {
                tcsList[i].TrySetResult(CreateCombinedResponse(BatchCount));
            }

            await allAcknowledged.Task.WaitAsync(cancellationToken);

            await Assert.That(ackOffsets).Contains(100L);
            await Assert.That(ackOffsets).Contains(200L);
            await Assert.That(ackOffsets).Contains(300L);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_FireAndForget_CompletesWithoutPendingResponse(CancellationToken cancellationToken)
    {
        // With Acks.None, the send loop uses SendFireAndForgetAsync and completes
        // batches synchronously without adding to _pendingResponses.
        // Verifies fire-and-forget path works with UnsafeOnCompleted response callbacks.

        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.BrokerId.Returns(1);
        CancellationToken senderShutdownToken = default;
        connection.SendFireAndForgetWithCallerTimeoutAsync<ProduceRequest, ProduceResponse>(
                Arg.Any<ProduceRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                senderShutdownToken = call.Arg<ProduceRequest>().SenderShutdownToken;
                return ValueTask.CompletedTask;
            });

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions(acks: Acks.None);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var acknowledged = new TaskCompletionSource<long>();

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) => acknowledged.TrySetResult(offset));

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            // Fire-and-forget should complete quickly without waiting for a response
            long offset = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(offset).IsEqualTo(-1); // Fire-and-forget offset is -1

            // The connection needs this token to tell a shutdown from an expired send deadline.
            await Assert.That(senderShutdownToken.CanBeCanceled).IsTrue();
            await Assert.That(senderShutdownToken.IsCancellationRequested).IsFalse();
            await sender.DisposeAsync();
            await Assert.That(senderShutdownToken.IsCancellationRequested).IsTrue();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_FireAndForget_StartsSecondWriteBeforeFirstFlushCompletes(CancellationToken cancellationToken)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.IsConnected.Returns(true);
        connection.BrokerId.Returns(1);

        var firstWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sendCount = 0;
        BrokerSender? sender = null;

        ProducerOptions options = CreateOptions(
            acks: Acks.None,
            maxInFlight: 5,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        ReadyBatch secondBatch = CreateTestBatch(vtPool, "test-topic", 1);

        connection.SendFireAndForgetWithCallerTimeoutAsync<ProduceRequest, ProduceResponse>(
                Arg.Any<ProduceRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                int current = Interlocked.Increment(ref sendCount);
                if (current == 1)
                {
                    sender!.Enqueue(secondBatch);
                    return new ValueTask(firstWrite.Task);
                }

                if (current == 2)
                {
                    secondWriteStarted.TrySetResult();
                    return new ValueTask(secondWrite.Task);
                }

                return ValueTask.CompletedTask;
            });

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        int acknowledgedCount = 0;
        var allAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        sender = CreateSender(pool, options, accumulator, (_, _, _, _, ex) =>
        {
            if (ex is null && Interlocked.Increment(ref acknowledgedCount) == 2)
            {
                allAcknowledged.TrySetResult();
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", 0));

            await secondWriteStarted.Task.WaitAsync(cancellationToken);

            await Assert.That(firstWrite.Task.IsCompleted).IsFalse();
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);

            firstWrite.SetResult();
            secondWrite.SetResult();

            await allAcknowledged.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            if (sender is not null)
            {
                await sender.DisposeAsync();
            }

            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_FaultedResponseDuringInFlightWait_RetryBatchSurvivesCarryOverSwap(CancellationToken cancellationToken)
    {
        // Regression test for the carry-over list swap bug:
        // With maxInFlight=1, batch A is sent (fills the slot). Batch B arrives in the
        // next iteration, gets coalesced, and enters the in-flight capacity wait (line 529).
        // When batch A's response faults during the wait, ProcessCompletedResponses adds
        // the retry batch to a carry-over list. The bug was using pendingCarryOver (already
        // cleared at line 492) instead of newCarryOver — the retry batch was silently lost.
        //
        // This test verifies the retry batch survives: we should see 3 sends
        // (batch A, batch B after slot freed, batch A retry) and both partitions acknowledged.

        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var tcs3 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1); // Batch A — will fault
        responseQueue.Enqueue(tcs2); // Batch B — sent after slot freed
        responseQueue.Enqueue(tcs3); // Batch A retry

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 1, retryBackoffMs: 0, retryBackoffMaxMs: 0);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackPartitions = new List<int>();
        var allAcknowledged = new TaskCompletionSource();

        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackPartitions)
                {
                    ackPartitions.Add(tp.Partition);
                    if (ackPartitions.Count >= 2)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            // Enqueue batch A (partition 0) — send loop sends it immediately
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchA);

            // Wait for batch A to be sent (fills in-flight slot)
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            // Enqueue batch B (partition 1) — send loop reads it, coalesces it,
            // but enters in-flight capacity wait (1 in-flight >= maxInFlight=1).
            // Fault batch A's response immediately after enqueue — the send loop
            // will either find it already faulted when entering the capacity wait
            // (ProcessCompletedResponses handles it inline), or wake up from the
            // fault if already waiting. Both paths exercise the carry-over fix.
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 1);
            sender.Enqueue(batchB);
            tcs1.SetException(new IOException("Connection reset"));

            // Wait for batch B to be sent (slot freed by processing faulted response)
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            // Complete batch B's response
            tcs2.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));

            // Wait for batch A retry to be sent (survives carry-over swap)
            await sendSignals[2].Task.WaitAsync(cancellationToken);

            // Complete the retry response
            tcs3.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));

            // Both partitions should be acknowledged
            await allAcknowledged.Task.WaitAsync(cancellationToken);

            await Assert.That(ackPartitions).Contains(0);
            await Assert.That(ackPartitions).Contains(1);

            // Verify all 3 sends occurred (batch A, batch B, batch A retry)
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(3);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_AlreadyCompletedResponse_ProcessedViaSynchronousFastPath(CancellationToken cancellationToken)
    {
        // Verifies the `if (responseTask.IsCompleted)` fast path in the send loop.
        // When the mock connection returns a Task that is already completed (via Task.FromResult),
        // the send loop should process the response synchronously without scheduling an
        // UnsafeOnCompleted callback. The batch should be acknowledged successfully.

        ProduceResponse successResponse = CreateSuccessResponse("test-topic", 0, baseOffset: 77);

        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(Task.FromResult(successResponse))
        };

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        ProducerOptions options = CreateOptions();
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var acknowledged = new TaskCompletionSource<(long offset, int count)>();

        BrokerSender sender = CreateSender(pool, options, accumulator, (tp, offset, _, count, ex) =>
        {
            if (ex is null)
            {
                acknowledged.TrySetResult((offset, count));
            }
        });

        try
        {
            ReadyBatch batch = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch);

            // The response is already complete, so acknowledgement should happen very quickly
            (long offset, int count) result = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(result.offset).IsEqualTo(77);
            await Assert.That(result.count).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_PipeliningEnabled_SendsSecondBatchBeforeFirstResponse(CancellationToken cancellationToken)
    {
        // With maxInFlight=2, after sending batch A (in-flight=1), the canPipeline guard
        // evaluates to true (sentThisIteration=true, carryOver empty, 1 < 2). The send loop
        // waits on the event channel instead of WaitForAnyResponseAsync. When batch B arrives
        // via a NewBatch event, the loop wakes and sends B immediately — before A's response
        // arrives. This verifies the pipelining optimization introduced in PR #704.

        var tcs1 = new TaskCompletionSource<ProduceResponse>();
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 2);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var ackOffsets = new List<long>();
        var allAcknowledged = new TaskCompletionSource();

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) =>
        {
            if (ex is null)
            {
                lock (ackOffsets)
                {
                    ackOffsets.Add(offset);
                    if (ackOffsets.Count >= 2)
                    {
                        allAcknowledged.TrySetResult();
                    }
                }
            }
        });

        try
        {
            // Send batch A (partition 0) — in-flight count becomes 1
            ReadyBatch batchA = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batchA);
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            // Batch A's response is still pending. canPipeline = true because:
            // sentThisIteration=true, carryOver.Count=0, waitPendingCount(1) < _totalMaxInFlight(2).
            // The send loop is now waiting on the event channel (not WaitForAnyResponseAsync).

            // Enqueue batch B (partition 1) — this pushes a NewBatch event to the channel,
            // waking the send loop. It should send B immediately without waiting for A's response.
            ReadyBatch batchB = CreateTestBatch(vtPool, "test-topic", 1);
            sender.Enqueue(batchB);

            // Wait for batch B to be sent — this proves pipelining worked: B was sent
            // while A's response was still pending.
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            // Both requests are now in-flight. Verify A's response hasn't arrived yet.
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);

            // Complete both responses
            tcs1.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 100));
            tcs2.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 200));

            await allAcknowledged.Task.WaitAsync(cancellationToken);

            await Assert.That(ackOffsets).Contains(100L);
            await Assert.That(ackOffsets).Contains(200L);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(30_000)]
    public async Task SendLoop_HungResponse_TimesOutAfterResponseTimeoutAndKeepsBrokerTimeout(
        CancellationToken cancellationToken)
    {
        // The response timeout (1s) bounds the client's wait for a response; the request
        // timeout (60s) is only the broker-side timeout_ms in the ProduceRequest. A hung
        // response must fail the batch after the response timeout; waiting for the request
        // timeout would exceed this test's 30s limit.
        var hungResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(hungResponse);

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            responseQueue,
            onSend: () => sent.TrySetResult());
        connection.CaptureProduceRequests = true;
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        ProducerOptions options = CreateOptions(
            maxInFlight: 1,
            deliveryTimeoutMs: 1_000,
            requestTimeoutMs: 60_000,
            responseTimeoutMs: 1_000);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();
        var failed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, error) => failed.TrySetResult(error));

        try
        {
            sender.Enqueue(CreateTestBatch(vtPool, "test-topic", 0));
            await sent.Task.WaitAsync(cancellationToken);

            Exception? error = await failed.Task.WaitAsync(cancellationToken);

            await Assert.That(error).IsNotNull();
            await Assert.That(connection.CapturedProduceRequests[0].TimeoutMs).IsEqualTo(60_000);
        }
        finally
        {
            hungResponse.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_HungResponseWithExpiredBatches_FreesCapacitySlot(CancellationToken cancellationToken)
    {
        // Regression test: when a response task never completes (hung connection),
        // HandleTimedOutRequests (v4) directly processes all batches from _pendingResponses
        // and clears the list — freeing the capacity slot without relying on connection
        // disposal. The response task is orphaned (nobody polls it).
        //
        // Scenario: maxInFlight=1, batch A is sent, response hangs. Request timeout
        // fires (1s). HandleTimedOutRequests processes batch A directly (delivery timeout
        // also exceeded → permanently failed), clears _pendingResponses. Second batch B
        // should then be sendable.

        var tcs1 = new TaskCompletionSource<ProduceResponse>(); // Simulates hung connection
        var tcs2 = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        responseQueue.Enqueue(tcs1);
        responseQueue.Enqueue(tcs2);

        int sendCount = 0;
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int idx = Interlocked.Increment(ref sendCount) - 1;
            if (idx < sendSignals.Length)
            {
                sendSignals[idx].TrySetResult();
            }
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        // Short request timeout (1s) so HandleTimedOutRequests fires quickly.
        // Delivery timeout also 1s so the batch is permanently failed rather than retried.
        ProducerOptions options = CreateOptions(maxInFlight: 1, deliveryTimeoutMs: 1_000, requestTimeoutMs: 1_000);
        var accumulator = new RecordAccumulator(options);
        var vtPool = new ValueTaskSourcePool<RecordMetadata>();

        var batch1Failed = new TaskCompletionSource();
        var acknowledged = new TaskCompletionSource<long>();

        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, ex) =>
        {
            if (ex is not null)
            {
                batch1Failed.TrySetResult();
            }
            else
            {
                acknowledged.TrySetResult(offset);
            }
        });

        try
        {
            // Send first batch — response will hang
            ReadyBatch batch1 = CreateTestBatch(vtPool, "test-topic", 0);
            sender.Enqueue(batch1);
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            // Wait for HandleTimedOutRequests to process batch1 (request timeout 1s +
            // delivery timeout 1s exceeded → permanently failed). Uses deterministic
            // signal instead of Task.Delay to avoid flakiness on slow CI runners.
            await batch1Failed.Task.WaitAsync(cancellationToken);

            // Send second batch on different partition — should not hang
            // (HandleTimedOutRequests cleared _pendingResponses, freeing the capacity slot)
            ReadyBatch batch2 = CreateTestBatch(vtPool, "test-topic", 1);
            sender.Enqueue(batch2);

            // Second batch should be sent (send loop freed the capacity slot)
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            // Complete second response and verify acknowledgement
            tcs2.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 42));
            long offset = await acknowledged.Task.WaitAsync(cancellationToken);
            await Assert.That(offset).IsEqualTo(42);
        }
        finally
        {
            // tcs1 is orphaned (HandleTimedOutRequests doesn't await it), cancel to avoid
            // unobserved task exception during test cleanup.
            tcs1.TrySetCanceled(CancellationToken.None);
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await vtPool.DisposeAsync();
        }
    }

    [Test]
    [Arguments(5, 100, 5)]
    [Arguments(20, 100, 20)]
    [Arguments(250, 100, 100)]
    [Arguments(20, 7, 7)]
    public async Task ComputeThrottledResponseWaitMs_BoundsEveryDeadline(
        int throttleDelayMs,
        int batchDeadlineMs,
        int expectedWaitMs)
    {
        int waitMs = BrokerSender.ComputeThrottledResponseWaitMs(
            throttleDelayMs,
            batchDeadlineMs);

        await Assert.That(waitMs).IsEqualTo(expectedWaitMs);
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ThrottleObservedDuringConnectionCapacityWait_DelaysRemainingBucket(
        CancellationToken cancellationToken)
    {
        const int ThrottleTimeMs = 250;

        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var thirdResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, secondResponse, thirdResponse]);
        TaskCompletionSource[] sendSignals = new[]
        {
            new TaskCompletionSource(),
            new TaskCompletionSource(),
            new TaskCompletionSource()
        };
        int sendCount = 0;
        ScriptedProduceResponses scripted0 = RegisterScript(responseQueue, () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        var connection0 = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted0.Dequeue())
        };
        var connection1 = new TestKafkaConnection();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection0);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => new ValueTask<IKafkaConnection>(
                (int)callInfo[1]! == 0 ? connection0 : connection1));

        ProducerOptions options = CreateOptions(
            maxInFlight: 2,
            connectionsPerBroker: 2,
            enableAdaptiveConnections: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var throttleWaitStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseThrottleWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // ReadyBatch creation uses Stopwatch timestamps; keep the frozen clock in that domain.
        long timestamp = Stopwatch.GetTimestamp();
        var acknowledgements = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acknowledgementCount = 0;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) =>
            {
                if (error is null && Interlocked.Increment(ref acknowledgementCount) == 3)
                {
                    acknowledgements.TrySetResult();
                }
            },
            getTimestamp: () => Volatile.Read(ref timestamp),
            delayForThrottle: (delayMs, token) =>
            {
                throttleWaitStarted.TrySetResult(delayMs);
                return new ValueTask(releaseThrottleWait.Task.WaitAsync(token));
            });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await sendSignals[0].Task.WaitAsync(cancellationToken);
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 2));
            await sendSignals[1].Task.WaitAsync(cancellationToken);

            ReadyBatch delayedBatch = CreateTestBatch(valueTaskSourcePool, "test-topic", 4);
            delayedBatch.EnableDeliveryDiagnostics();
            sender.Enqueue(delayedBatch);
            await WaitUntilAsync(() => delayedBatch.DiagTrace.Contains('S'), cancellationToken);

            firstResponse.SetResult(CreateSuccessResponse(
                "test-topic", 0, baseOffset: 10, ThrottleTimeMs));
            secondResponse.SetResult(CreateSuccessResponse("test-topic", 2, baseOffset: 11));

            Task firstProgress = await Task.WhenAny(throttleWaitStarted.Task, sendSignals[2].Task)
                .WaitAsync(cancellationToken);
            await Assert.That(firstProgress).IsSameReferenceAs(throttleWaitStarted.Task);
            await Assert.That(await throttleWaitStarted.Task).IsEqualTo(ThrottleTimeMs);
            await Assert.That(sendSignals[2].Task.IsCompleted).IsFalse();

            Volatile.Write(ref timestamp, timestamp + Stopwatch.Frequency);
            releaseThrottleWait.SetResult();

            await sendSignals[2].Task.WaitAsync(cancellationToken);
            thirdResponse.SetResult(CreateSuccessResponse("test-topic", 4, baseOffset: 12));
            await acknowledgements.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_PositiveBrokerThrottle_DelaysNextRequestWithoutDeliveryErrors(
        CancellationToken cancellationToken)
    {
        const int ThrottleTimeMs = 250;

        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        ProducerOptions options = CreateOptions(maxInFlight: 1);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var throttleWaitStarted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseThrottleWait = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedThrottleTimes = new List<int>();
        // ReadyBatch creation uses Stopwatch timestamps; keep the frozen clock in that domain.
        long timestamp = Stopwatch.GetTimestamp();
        var acknowledgements = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acknowledgementCount = 0;

        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) =>
            {
                if (error is null && Interlocked.Increment(ref acknowledgementCount) == 2)
                {
                    acknowledgements.TrySetResult();
                }
            },
            onBrokerThrottle: observedThrottleTimes.Add,
            getTimestamp: () => Volatile.Read(ref timestamp),
            delayForThrottle: (delayMs, token) =>
            {
                throttleWaitStarted.TrySetResult(delayMs);
                return new ValueTask(releaseThrottleWait.Task.WaitAsync(token));
            });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1));
            firstResponse.SetResult(CreateSuccessResponse(
                "test-topic", 0, baseOffset: 10, ThrottleTimeMs));

            int requestedDelayMs = await throttleWaitStarted.Task.WaitAsync(cancellationToken);
            await Assert.That(requestedDelayMs).IsEqualTo(ThrottleTimeMs);
            await Assert.That(sendSignals[1].Task.IsCompleted).IsFalse();

            Volatile.Write(ref timestamp, timestamp + Stopwatch.Frequency);
            releaseThrottleWait.SetResult();

            await sendSignals[1].Task.WaitAsync(cancellationToken);
            secondResponse.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 11));
            await acknowledgements.Task.WaitAsync(cancellationToken);

            await Assert.That(observedThrottleTimes).IsEquivalentTo([ThrottleTimeMs, 0]);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_ZeroBrokerThrottle_DoesNotDelayNextRequest(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        ProducerOptions options = CreateOptions(maxInFlight: 1);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        bool throttleDelayCalled = false;
        var observedThrottleTimes = new List<int>();
        var acknowledgements = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int acknowledgementCount = 0;

        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, error) =>
            {
                if (error is null && Interlocked.Increment(ref acknowledgementCount) == 2)
                {
                    acknowledgements.TrySetResult();
                }
            },
            onBrokerThrottle: observedThrottleTimes.Add,
            delayForThrottle: (_, _) =>
            {
                throttleDelayCalled = true;
                return ValueTask.CompletedTask;
            });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1));
            firstResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 20));

            await sendSignals[1].Task.WaitAsync(cancellationToken);
            secondResponse.SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 21));
            await acknowledgements.Task.WaitAsync(cancellationToken);

            await Assert.That(throttleDelayCalled).IsFalse();
            await Assert.That(observedThrottleTimes).IsEquivalentTo([0, 0]);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_InjectedClockControlsThrottleWakeupAndDeliveryExpiry(
        CancellationToken cancellationToken)
    {
        const int DeliveryTimeoutMs = 10_000;
        const int ThrottleTimeMs = 20_000;

        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]);
        TaskCompletionSource[] sendSignals = new[] { new TaskCompletionSource(), new TaskCompletionSource() };
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        ProducerOptions options = CreateOptions(maxInFlight: 1, deliveryTimeoutMs: DeliveryTimeoutMs);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        ReadyBatch expiringBatch = CreateTestBatch(valueTaskSourcePool, "test-topic", 1);
        long fakeTimestamp = expiringBatch.StopwatchCreatedTicks + options.DeliveryTimeoutTicks / 2;
        var firstDelayRequested = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpectedSecondDelay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondDelayGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveryFailure = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        int delayCount = 0;

        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (topicPartition, _, _, _, error) =>
            {
                if (topicPartition.Partition == 1 && error is not null)
                {
                    deliveryFailure.TrySetResult(error);
                }
            },
            getTimestamp: () => Volatile.Read(ref fakeTimestamp),
            delayForThrottle: (delayMs, token) =>
            {
                if (Interlocked.Increment(ref delayCount) == 1)
                {
                    firstDelayRequested.TrySetResult(delayMs);
                    Volatile.Write(
                        ref fakeTimestamp,
                        expiringBatch.StopwatchCreatedTicks + options.DeliveryTimeoutTicks);
                    return ValueTask.CompletedTask;
                }

                unexpectedSecondDelay.TrySetResult();
                return new ValueTask(secondDelayGate.Task.WaitAsync(token));
            });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            sender.Enqueue(expiringBatch);
            firstResponse.SetResult(CreateSuccessResponse(
                "test-topic", 0, baseOffset: 10, ThrottleTimeMs));

            await Assert.That(await firstDelayRequested.Task.WaitAsync(cancellationToken))
                .IsEqualTo(DeliveryTimeoutMs / 2);

            Task progress = await Task.WhenAny(deliveryFailure.Task, unexpectedSecondDelay.Task)
                .WaitAsync(cancellationToken);
            await Assert.That(progress).IsSameReferenceAs(deliveryFailure.Task);
            await Assert.That(await deliveryFailure.Task).IsTypeOf<KafkaTimeoutException>();
            await Assert.That(sendSignals[1].Task.IsCompleted).IsFalse();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task Constructor_AppliesCapWithoutInflatingCongestionWindow()
    {
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue);
        ProducerOptions options = CreateOptions(unackedByteBudgetCapOverride: 4_096);
        var accumulator = new RecordAccumulator(options);
        var budget = new BrokerUnackedByteBudget(targetSeconds: 0.010, floorBytes: 100, initialCapBytes: 1);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            unackedBudget: budget
        );

        try
        {
            // Raising the safety cap must not manufacture congestion-window headroom.
            await Assert.That(budget.BudgetBytes).IsEqualTo(100);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task ProcessCompletedResponses_FeedsAckedBytesIntoUnackedBudget(
        CancellationToken cancellationToken)
    {
        const int BatchCount = 1;
        const int DataSize = 5_000;

        TaskCompletionSource<ProduceResponse>[] responses = Enumerable.Range(0, BatchCount)
            .Select(_ => new TaskCompletionSource<ProduceResponse>())
            .ToArray();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(responses);
        TaskCompletionSource[] sendSignals = Enumerable.Range(0, BatchCount)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
            .ToArray();
        int sendCount = 0;

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);

        // One successful request must feed logical bytes and request RTT into the budget.
        ProducerOptions options = CreateOptions(maxInFlight: 1, unackedByteBudgetCapOverride: 1_000_000);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var budget = new BrokerUnackedByteBudget(targetSeconds: 0.000001, floorBytes: 200, initialCapBytes: 1);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            unackedBudget: budget);

        try
        {
            for (int i = 0; i < BatchCount; i++)
            {
                ReadyBatch batch = CreateTestBatch(
                    valueTaskSourcePool,
                    "test-topic",
                    0,
                    dataSize: DataSize);
                batch.SetEncodedSize(500);
                sender.Enqueue(batch);
            }

            for (int i = 0; i < BatchCount; i++)
            {
                await sendSignals[i].Task.WaitAsync(cancellationToken);
                responses[i].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: i * 10));
            }

            await WaitUntilAsync(() => budget.MinimumRttMicros > 0, cancellationToken);
            long[] requestSizes = budget.CopyRequestSizeHistogram();
            await Assert.That(requestSizes[4]).IsEqualTo(1);
            await Assert.That(requestSizes.Sum()).IsEqualTo(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task RttAnchor_PrecedesWrite_SynchronousResponseCannotYieldMicrosecondRtt(
        CancellationToken cancellationToken)
    {
        // The mock write takes ~20ms and hands back an already-completed response — the
        // pathological localhost shape where the response arrives before the write await
        // resumes. An RTT anchor stamped after that await measured poll-loop latency here
        // (microseconds), disabling the budget's RTT safety floor (#1941). The pre-write
        // anchor includes the write time, so the observed minimum cannot undercut it.
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(new Queue<TaskCompletionSource<ProduceResponse>>());
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        var responseSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.SendProducePipelinedAfterWrite = async () =>
        {
            await Task.Delay(20);
            responseSent.TrySetResult();
            return Task.FromResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
        };

        ProducerOptions options = CreateOptions(maxInFlight: 1, unackedByteBudgetCapOverride: 1_000_000);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var budget = new BrokerUnackedByteBudget(targetSeconds: 0.010, floorBytes: 200, initialCapBytes: 1_000_000);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            unackedBudget: budget);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));

            await responseSent.Task.WaitAsync(cancellationToken);
            await WaitUntilAsync(() => budget.MinimumRttMicros > 0, cancellationToken);

            // Half the injected write delay keeps this robust on slow runners while still
            // catching a post-write anchor, which reads single-digit microseconds.
            await Assert.That(budget.MinimumRttMicros).IsGreaterThanOrEqualTo(10_000);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task DeliverySnapshot_SecondPipelinedRequest_IsNotAppLimited(
        CancellationToken cancellationToken)
    {
        TaskCompletionSource<ProduceResponse>[] responses = new[]
        {
            new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource<ProduceResponse>(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>(responses));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 2, unackedByteBudgetCapOverride: 1_000_000);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var budget = new BrokerUnackedByteBudget(
            targetSeconds: 0.010,
            floorBytes: 200,
            initialCapBytes: 1_000_000);
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (_, _, _, _, _) =>
            {
            },
            unackedBudget: budget);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));
            await WaitUntilAsync(() => GetPendingResponseCount(sender) == 1, cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1, dataSize: 5_000));
            await WaitUntilAsync(() => GetPendingResponseCount(sender) == 2, cancellationToken);

            await Assert.That(GetDeliverySnapshot(sender, 0).AppLimited).IsTrue();
            await Assert.That(GetDeliverySnapshot(sender, 1).AppLimited).IsFalse();
            await Assert.That(GetDeliverySnapshot(sender, 0).OldestBatchTimestamp).IsGreaterThan(0);
            await Assert.That(GetDeliverySnapshot(sender, 1).OldestBatchTimestamp).IsGreaterThan(0);

            responses[0].SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
            responses[1].SetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 1));
        }
        finally
        {
            responses[0].TrySetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
            responses[1].TrySetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 1));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task SendLoop_ResponseCompletingDuringCoalescing_IsProcessedWithoutWaitingForAnotherWake(
        CancellationToken cancellationToken)
    {
        // The first response completes after the loop has polled for responses but while it is
        // still coalescing, so the coalescing step reads its ResponseReady event as a plain
        // wake-up. The loop then sends the second request and parks on the event channel. The
        // first response must still be processed now, not when the second response or the
        // request timeout next wakes the loop.
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var secondResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        (IConnectionPool pool, TestKafkaConnection connection) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([firstResponse, secondResponse]));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            maxInFlight: 5,
            enableIdempotence: false,
            enableAdaptiveConnections: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var firstAcknowledged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResponseCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waveCoalesceCount = 0;
        BrokerSender sender = CreateSender(
            pool,
            options,
            accumulator,
            (topicPartition, _, _, _, ex) =>
            {
                if (ex is null && topicPartition.Partition == 0)
                {
                    firstAcknowledged.TrySetResult();
                }
            },
            onWaveCoalesceStarted: () =>
            {
                // The second wave is coalescing the partition 1 batch. Completing the response
                // here runs its completion callback inline on the send loop, after this
                // iteration's response poll and before the spin reads the channel.
                if (Interlocked.Increment(ref waveCoalesceCount) == 2)
                {
                    firstResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
                    firstResponseCompleted.TrySetResult();
                }
            });

        try
        {
            SeedKnownPartitions(
                sender,
                new TopicPartition("test-topic", 0),
                new TopicPartition("test-topic", 1),
                new TopicPartition("test-topic", 2));

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0));
            await WaitUntilAsync(
                () => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 1,
                cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 1));
            await firstResponseCompleted.Task.WaitAsync(cancellationToken);
            await WaitUntilAsync(
                () => Volatile.Read(ref connection.SendPipelinedAfterWriteCalls) == 2,
                cancellationToken);

            // Far below the 30 s request timeout, which was the next wake-up before the fix.
            await firstAcknowledged.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }
        finally
        {
            firstResponse.TrySetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 0));
            secondResponse.TrySetResult(CreateSuccessResponse("test-topic", 1, baseOffset: 0));
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    private static int GetPendingResponseCount(BrokerSender sender)
    {
        return (int)typeof(BrokerSender).GetField(
            "_totalPendingResponseCount",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
    }

    private static IKafkaConnection? GetPinnedConnection(BrokerSender sender, int connectionIndex)
    {
        return ((IKafkaConnection?[])typeof(BrokerSender).GetField(
            "_pinnedConnections",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!)[connectionIndex];
    }

    private static int GetDeferredPendingResponseCleanupCount(BrokerSender sender)
    {
        return (int)typeof(BrokerSender).GetField(
            "_deferredPendingResponseCleanupCount",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
    }

    private static BrokerUnackedByteBudget.DeliverySnapshot GetDeliverySnapshot(
        BrokerSender sender,
        int index)
    {
        var pendingByConnection = (Array)typeof(BrokerSender).GetField(
            "_pendingResponsesByConnection",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!;
        object pending = pendingByConnection.GetValue(0)!;
        object item = pending.GetType().GetProperty("Item")!.GetValue(pending, [index])!;
        return (BrokerUnackedByteBudget.DeliverySnapshot)item.GetType()
            .GetProperty("DeliverySnapshotAtSend")!.GetValue(item)!;
    }

    [Test]
    [Timeout(120_000)]
    public async Task FaultedResponses_DoNotFeedUnackedBudgetDrainRate(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var retryResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, retryResponse]);
        TaskCompletionSource[] sendSignals = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        int sendCount = 0;

        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 1, unackedByteBudgetCapOverride: 1_000_000);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var budget = new BrokerUnackedByteBudget(targetSeconds: 0.5, floorBytes: 200, initialCapBytes: 1);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            unackedBudget: budget);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            firstResponse.SetException(new IOException("connection reset"));

            // The retry send proves the faulted response was fully processed. Faulted
            // responses must not enter controller samples or diagnostics.
            await sendSignals[1].Task.WaitAsync(cancellationToken);
            await Assert.That(budget.MaxRateBytesPerSecond).IsEqualTo(0);
            await Assert.That(budget.CopyRequestSizeHistogram().Sum()).IsEqualTo(0);

            retryResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 10));
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task PartitionErrors_DoNotFeedUnackedBudgetDrainRate(
        CancellationToken cancellationToken)
    {
        var firstResponse = new TaskCompletionSource<ProduceResponse>();
        var retryResponse = new TaskCompletionSource<ProduceResponse>();
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>(
            [firstResponse, retryResponse]);
        TaskCompletionSource[] sendSignals = new[]
        {
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responseQueue, onSend: () =>
        {
            int index = Interlocked.Increment(ref sendCount) - 1;
            sendSignals[index].TrySetResult();
        });
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(maxInFlight: 1, retryBackoffMs: 0,
            unackedByteBudgetCapOverride: 1_000_000);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var budget = new BrokerUnackedByteBudget(targetSeconds: 0.5, floorBytes: 200, initialCapBytes: 1);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            unackedBudget: budget);

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", 0, dataSize: 5_000));
            await sendSignals[0].Task.WaitAsync(cancellationToken);

            firstResponse.SetResult(CreateErrorResponse("test-topic", 0, ErrorCode.RequestTimedOut));

            // Retry proves the partition error was processed. It must not establish a
            // successful goodput sample from the failed request.
            await sendSignals[1].Task.WaitAsync(cancellationToken);
            await Assert.That(budget.MaxRateBytesPerSecond).IsEqualTo(0);
            await Assert.That(budget.CopyRequestSizeHistogram().Sum()).IsEqualTo(0);

            retryResponse.SetResult(CreateSuccessResponse("test-topic", 0, baseOffset: 10));
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task AdmissionBlockPressure_TriggersScaleUp_WithoutBufferUtilization(
        CancellationToken cancellationToken)
    {
        const int PartitionCount = 4;

        ProducerOptions options = CreateOptions(maxInFlight: 1,
            unackedByteBudgetCapOverride: 1_000_000, scaleCooldownMsOverride: 0);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var connection = new TestKafkaConnection();
        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(
            Task.FromResult(CreateSuccessResponseForPartitions("test-topic", PartitionCount)));

        (IConnectionPool pool, TaskCompletionSource<int> scaleRequested) = CreateScaleTrackingPool(connection);

        var budget = new BrokerUnackedByteBudget(targetSeconds: 0.010, floorBytes: 200, initialCapBytes: 1);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, _) =>
        {
        },
            unackedBudget: budget);

        try
        {
            // Simulate a workload throttled by the admission gate: buffer utilization stays
            // near zero, but blocked admissions accumulate. This alone must trigger scale-up.
            for (int i = 0; i < 200; i++)
            {
                budget.RecordAdmissionBlock();
            }

            // Keep the send loop iterating so it reaches the scale check.
            for (int i = 0; i < 32; i++)
            {
                sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", i % PartitionCount));
            }

            int targetCount = await scaleRequested.Task.WaitAsync(cancellationToken);
            await Assert.That(targetCount).IsGreaterThan(1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Arguments(0)]
    [Arguments(2)]
    [Timeout(120_000)]
    public async Task SendLoop_RetriableErrors_FailBatchAfterConfiguredRetries(
        int retries, CancellationToken cancellationToken)
    {
        // Every attempt is answered with a retriable error: the batch is sent once plus
        // `retries` resends, then fails with the broker's last error instead of retrying
        // until the delivery timeout (#4103).
        var responses = new Queue<TaskCompletionSource<ProduceResponse>>();
        for (int i = 0; i <= retries; i++)
        {
            var response = new TaskCompletionSource<ProduceResponse>();
            response.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.RequestTimedOut));
            responses.Enqueue(response);
        }

        int sendCount = 0;
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(responses, () => Interlocked.Increment(ref sendCount));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            enableIdempotence: false,
            retries: retries);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var failed = new TaskCompletionSource<Exception>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
        {
            if (exception is not null)
            {
                failed.TrySetResult(exception);
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception exception = await failed.Task.WaitAsync(cancellationToken);

            await Assert.That(exception).IsTypeOf<ProduceException>();
            var produceException = (ProduceException)exception;
            await Assert.That(produceException.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
            await Assert.That(produceException.Topic).IsEqualTo("test-topic");
            await Assert.That(produceException.Partition).IsEqualTo(0);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(retries + 1);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_RetriableErrorWithinConfiguredRetries_Delivers(
        CancellationToken cancellationToken)
    {
        var errorResponse = new TaskCompletionSource<ProduceResponse>();
        errorResponse.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.RequestTimedOut));
        var successResponse = new TaskCompletionSource<ProduceResponse>();
        successResponse.SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 7));
        (IConnectionPool pool, TestKafkaConnection _) = CreateMockConnection(
            new Queue<TaskCompletionSource<ProduceResponse>>([errorResponse, successResponse]));
        cancellationToken = GuardUnscriptedSends(cancellationToken);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            enableIdempotence: false,
            retries: 1);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var completed = new TaskCompletionSource<(long Offset, Exception? Exception)>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, exception) =>
            completed.TrySetResult((offset, exception)));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            (long Offset, Exception? Exception) result = await completed.Task.WaitAsync(cancellationToken);

            await Assert.That(result.Exception).IsNull();
            await Assert.That(result.Offset).IsEqualTo(7);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task SendLoop_SendThatNeverReachedTheBroker_DoesNotConsumeRetries(
        CancellationToken cancellationToken)
    {
        // A request that fails before it is written is not a retry of a broker attempt, so
        // Retries = 0 still lets it be sent once the connection works.
        int sendCount = 0;
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => Interlocked.Increment(ref sendCount) == 1
                ? throw new IOException("Connection refused")
                : new ValueTask<Task<ProduceResponse>>(
                    Task.FromResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 11)))
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            enableIdempotence: false,
            retries: 0);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var completed = new TaskCompletionSource<(long Offset, Exception? Exception)>();
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, offset, _, _, exception) =>
            completed.TrySetResult((offset, exception)));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            (long Offset, Exception? Exception) result = await completed.Task.WaitAsync(cancellationToken);

            await Assert.That(result.Exception).IsNull();
            await Assert.That(result.Offset).IsEqualTo(11);
            await Assert.That(Volatile.Read(ref sendCount)).IsEqualTo(2);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendLoop_DeliveryTimeoutWhileBrokerRefusesConnections_CarriesTheTransportFailure(
        bool setupTimesOut,
        CancellationToken cancellationToken)
    {
        // A broker that went down after the producer connected: every connection attempt is
        // refused, or its setup times out, so the delivery timeout must say there was no usable
        // connection (#4800). The connection pool raises a setup timeout as RequestTimedOut.
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(CreateSetupFailure(setupTimesOut)));
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<IKafkaConnection>(CreateSetupFailure(setupTimesOut)));
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 10,
            retryBackoffMaxMs: 10,
            deliveryTimeoutMs: 300,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
            completed.TrySetResult(exception));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception? exception = await completed.Task.WaitAsync(cancellationToken);

            KafkaTimeoutException timeout = (await Assert.That(exception).IsTypeOf<KafkaTimeoutException>())!;
            await Assert.That(timeout.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
            if (setupTimesOut)
            {
                KafkaException inner = (await Assert.That(timeout.InnerException).IsTypeOf<KafkaException>())!;
                await Assert.That(inner.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
            }
            else
            {
                await Assert.That(timeout.InnerException).IsTypeOf<System.Net.Sockets.SocketException>();
            }

            await Assert.That(timeout.Message).Contains("No usable connection to broker");
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }

        static Exception CreateSetupFailure(bool setupTimesOut)
        {
            return setupTimesOut
                ? new KafkaException(
                    ErrorCode.RequestTimedOut,
                    "Connection setup timeout after 1000ms to broker 1 (localhost:9092)")
                : new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task SendLoop_DeliveryTimeoutAfterConnectionLostMidRequest_CarriesTheTransportFailure(
        CancellationToken cancellationToken)
    {
        // The broker stopped while a request was in flight: the response is lost with the
        // connection, and the retries are lost the same way until the delivery deadline.
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(
                Task.FromException<ProduceResponse>(new IOException("Connection reset by peer")))
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 50,
            retryBackoffMaxMs: 50,
            deliveryTimeoutMs: 300,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
            completed.TrySetResult(exception));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception? exception = await completed.Task.WaitAsync(cancellationToken);

            KafkaTimeoutException timeout = (await Assert.That(exception).IsTypeOf<KafkaTimeoutException>())!;
            await Assert.That(timeout.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
            await Assert.That(timeout.InnerException).IsTypeOf<IOException>();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SendLoop_DeliveryTimeoutAfterRequestTimeoutsOnALiveConnection_HasNoTransportFailure(
        bool receiveTimeout,
        CancellationToken cancellationToken)
    {
        // The broker accepted the connection and the request but never answered in time. It was
        // reached, so the delivery timeout must not claim there was no usable connection (#4800).
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(
                Task.FromException<ProduceResponse>(receiveTimeout
                    ? new KafkaException(ErrorCode.RequestTimedOut, "Receive timeout after 1000ms - connection to broker 1 failed")
                    : new TimeoutException("Request Produce (correlation 1) timed out after 1s waiting for response")))
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 50,
            retryBackoffMaxMs: 50,
            deliveryTimeoutMs: 300,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
            completed.TrySetResult(exception));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));

            Exception? exception = await completed.Task.WaitAsync(cancellationToken);

            KafkaTimeoutException timeout = (await Assert.That(exception).IsTypeOf<KafkaTimeoutException>())!;
            await Assert.That(timeout.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
            await Assert.That(timeout.InnerException).IsNull();
            await Assert.That(sender.LastTransportFailure).IsNull();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    public async Task IsConnectionFailure_CountsSetupFailuresAndLostConnectionsButNotRequestTimeouts()
    {
        var setupTimeout = new TimeoutException("Connection setup did not complete");
        var refused = new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
        var closedByPeer = new KafkaException(ErrorCode.NetworkException, "Connection closed by remote peer (EOF)");
        var receiveTimeout = new KafkaException(ErrorCode.RequestTimedOut, "Receive timeout");
        var poolSetupTimeout = new KafkaException(
            ErrorCode.RequestTimedOut,
            "Connection setup timeout after 1000ms to broker 1 (localhost:9092)");
        var tokenEndpointUnavailable = AuthenticationException.FromTemporaryTokenEndpointFailure(
            "OAuth token request failed with status ServiceUnavailable: ");
        var invalidClient = new AuthenticationException("OAuth token request failed with status BadRequest: invalid_client");

        await Assert.That(BrokerSender.IsConnectionFailure(setupTimeout, duringConnectionSetup: true)).IsTrue();
        await Assert.That(BrokerSender.IsConnectionFailure(setupTimeout, duringConnectionSetup: false)).IsFalse();
        await Assert.That(BrokerSender.IsConnectionFailure(refused, duringConnectionSetup: true)).IsTrue();
        await Assert.That(BrokerSender.IsConnectionFailure(new IOException("reset"), duringConnectionSetup: false)).IsTrue();
        await Assert.That(BrokerSender.IsConnectionFailure(closedByPeer, duringConnectionSetup: false)).IsTrue();
        await Assert.That(BrokerSender.IsConnectionFailure(receiveTimeout, duringConnectionSetup: false)).IsFalse();
        await Assert.That(BrokerSender.IsConnectionFailure(poolSetupTimeout, duringConnectionSetup: true)).IsTrue();
        await Assert.That(BrokerSender.IsConnectionFailure(tokenEndpointUnavailable, duringConnectionSetup: true)).IsTrue();
        await Assert.That(BrokerSender.IsConnectionFailure(tokenEndpointUnavailable, duringConnectionSetup: false)).IsFalse();
        await Assert.That(BrokerSender.IsConnectionFailure(invalidClient, duringConnectionSetup: true)).IsFalse();
        await Assert.That(BrokerSender.IsConnectionFailure(new ObjectDisposedException("connection"), duringConnectionSetup: false)).IsFalse();
        await Assert.That(BrokerSender.IsConnectionFailure(new OperationCanceledException(), duringConnectionSetup: true)).IsFalse();
    }

    [Test]
    [Timeout(60_000)]
    public async Task SendLoop_DeliveryTimeoutAfterTheBrokerAnswers_HasNoTransportFailure(
        CancellationToken cancellationToken)
    {
        // The first send cannot reach the broker, but the retry gets a response: the broker is
        // reachable, so the delivery timeout that follows must not blame the transport.
        int sendCount = 0;
        var answer = new TaskCompletionSource<ProduceResponse>();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
            {
                if (Interlocked.Increment(ref sendCount) == 1)
                {
                    throw new IOException("Connection refused");
                }

                answered.TrySetResult();
                return new ValueTask<Task<ProduceResponse>>(answer.Task);
            }
        };
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(connection);
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);
        ProducerOptions options = CreateOptions(
            retryBackoffMs: 0,
            retryBackoffMaxMs: 0,
            deliveryTimeoutMs: 300,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var completed = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (_, _, _, _, exception) =>
            completed.TrySetResult(exception));

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await answered.Task.WaitAsync(cancellationToken);

            // Answer after the delivery deadline with a retriable error: the retry path finds the
            // deadline spent and fails the batch.
            await Task.Delay(400, cancellationToken);
            answer.SetResult(CreateErrorResponse("test-topic", partition: 0, ErrorCode.NotEnoughReplicas));

            Exception? exception = await completed.Task.WaitAsync(cancellationToken);

            KafkaTimeoutException timeout = (await Assert.That(exception).IsTypeOf<KafkaTimeoutException>())!;
            await Assert.That(timeout.TimeoutKind).IsEqualTo(TimeoutKind.Delivery);
            await Assert.That(timeout.InnerException).IsNull();
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    [Test]
    [Timeout(60_000)]
    public async Task SendLoop_ResponseAfterATransportFailure_ClearsTheFailureWithoutReconnecting(
        CancellationToken cancellationToken)
    {
        // One request is in flight when the next send loses its connection. The in-flight
        // response then proves the broker is reachable, so it alone must clear the failure,
        // before any retry acquires a connection again (#4800).
        int sendCount = 0;
        var firstSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstResponse = new TaskCompletionSource<ProduceResponse>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new TestKafkaConnection
        {
            SendProducePipelinedAfterWrite = () =>
            {
                int send = Interlocked.Increment(ref sendCount);
                if (send == 1)
                {
                    firstSent.TrySetResult();
                    return new ValueTask<Task<ProduceResponse>>(firstResponse.Task);
                }

                if (send == 2)
                {
                    throw new IOException("Connection reset by peer");
                }

                return new ValueTask<Task<ProduceResponse>>(
                    new TaskCompletionSource<ProduceResponse>().Task);
            }
        };
        int acquisitions = 0;
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref acquisitions);
            return new ValueTask<IKafkaConnection>(connection);
        });
        pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            Interlocked.Increment(ref acquisitions);
            return new ValueTask<IKafkaConnection>(connection);
        });
        // The long backoff keeps the failed batch from retrying, and so from reconnecting,
        // while the test runs.
        ProducerOptions options = CreateOptions(
            maxInFlight: 2,
            retryBackoffMs: 30_000,
            retryBackoffMaxMs: 30_000,
            deliveryTimeoutMs: 60_000,
            enableIdempotence: false);
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        var firstAcknowledged = new TaskCompletionSource<Exception?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        BrokerSender sender = CreateSender(pool, options, accumulator, (topicPartition, _, _, _, exception) =>
        {
            if (topicPartition.Partition == 0)
            {
                firstAcknowledged.TrySetResult(exception);
            }
        });

        try
        {
            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 0));
            await firstSent.Task.WaitAsync(cancellationToken);

            sender.Enqueue(CreateTestBatch(valueTaskSourcePool, "test-topic", partition: 1));
            await WaitUntilAsync(() => sender.LastTransportFailure is IOException, cancellationToken);
            int acquisitionsBeforeResponse = Volatile.Read(ref acquisitions);

            firstResponse.SetResult(CreateSuccessResponse("test-topic", partition: 0, baseOffset: 0));

            await Assert.That(await firstAcknowledged.Task.WaitAsync(cancellationToken)).IsNull();
            await Assert.That(sender.LastTransportFailure).IsNull();
            await Assert.That(Volatile.Read(ref acquisitions)).IsEqualTo(acquisitionsBeforeResponse);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }
}
