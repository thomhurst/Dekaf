using System.Diagnostics;
using System.Net.Sockets;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Retry;
using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// The first produce to an uncached topic waits on a metadata fetch bounded by max.block.ms.
/// A cluster that resets or refuses connections during that fetch must be retried for the
/// whole budget and then reported as a produce timeout that names the transport cause, not
/// surfaced immediately as the metadata manager's raw exception.
/// </summary>
[Timeout(15_000)]
public sealed class ProducerMetadataResilienceTests
{
    private static readonly MetadataOptions s_fastRetryMetadataOptions = new()
    {
        EnableBackgroundRefresh = false,
        RetryBackoffMs = 1,
        RetryBackoffMaxMs = 5
    };

    [Test]
    public async Task ProduceAsync_ClusterUnreachableDuringMetadataFetch_ThrowsProduceExceptionAfterMaxBlock(
        CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 300);
        harness.Connect = (_, _) => ValueTask.FromException<IKafkaConnection>(
            new SocketException((int)SocketError.ConnectionRefused));
        await harness.Producer.InitializeAsync(cancellationToken);

        ProduceException? exception = await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<ProduceException>();

        await Assert.That(exception!.Topic).IsEqualTo("orders");
        await Assert.That(exception.InnerException).IsTypeOf<SocketException>();
        await Assert.That(harness.ConnectionAttempts.Count).IsGreaterThan(1);
    }

    [Test]
    public async Task ProduceAsync_UnresolvedBootstrapHostnameDuringMetadataFetch_ThrowsProduceExceptionAfterMaxBlock(
        CancellationToken cancellationToken)
    {
        // The harness has never completed a refresh, so a DNS miss on the bootstrap endpoint is
        // the "bootstrap resolution pending" state that the public refresh reports as fatal.
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 300);
        harness.Connect = (_, _) => ValueTask.FromException<IKafkaConnection>(
            new DnsResolutionException("localhost", 9092, new SocketException((int)SocketError.HostNotFound)));
        await harness.Producer.InitializeAsync(cancellationToken);

        ProduceException? exception = await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<ProduceException>();

        await Assert.That(exception!.Topic).IsEqualTo("orders");
        await Assert.That(exception.InnerException).IsTypeOf<DnsResolutionException>();
        await Assert.That(harness.ConnectionAttempts.Count).IsGreaterThan(1);
    }

    [Test]
    public async Task FireAsync_ClusterUnreachableDuringMetadataFetch_ThrowsMetadataTimeoutWithCause(
        CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 300);
        harness.Connect = (_, _) => ValueTask.FromException<IKafkaConnection>(
            new IOException("Connection reset by peer"));
        await harness.Producer.InitializeAsync(cancellationToken);

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.FireAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" }).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Metadata);
        await Assert.That(exception.InnerException).IsTypeOf<IOException>();
    }

    [Test]
    public async Task ProduceAsync_AuthenticationFailureDuringMetadataFetch_PropagatesWithoutWaiting(
        CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 10_000);
        harness.Connect = (_, _) => ValueTask.FromException<IKafkaConnection>(
            new AuthenticationException("Invalid credentials"));
        await harness.Producer.InitializeAsync(cancellationToken);
        long startedAt = Stopwatch.GetTimestamp();

        await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<AuthenticationException>();

        // Fatal failures are not retried for the max.block.ms budget.
        await Assert.That(Stopwatch.GetElapsedTime(startedAt)).IsLessThan(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task ProduceAsync_TopicStaysMissing_FailsAtPropagationTimeoutWithErrorCode(
        CancellationToken cancellationToken)
    {
        // The class timeout is far below this max.block.ms, so only the propagation timeout can end the wait.
        // A retry policy must not repeat a wait that already used its budget.
        IRetryPolicy retryPolicy = Substitute.For<IRetryPolicy>();
        retryPolicy.GetNextDelay(Arg.Any<int>(), Arg.Any<Exception>()).Returns(TimeSpan.Zero);
        await using ProducerInitializationHarness harness = CreateHarness(
            maxBlockMs: 60_000, topicMetadataPropagationTimeoutMs: 100, retryPolicy);
        AnswerTopicMissing(harness);
        await harness.Producer.InitializeAsync(cancellationToken);
        long startedAt = Stopwatch.GetTimestamp();

        ProduceException? exception = await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.Topic).IsEqualTo("orders");
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(Stopwatch.GetElapsedTime(startedAt)).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(80));
        retryPolicy.DidNotReceiveWithAnyArgs().GetNextDelay(default, default!);
    }

    [Test]
    [Arguments(0, 60_000)]
    [Arguments(100, 60_000)]
    [Arguments(null, 300)]
    public async Task FireAsync_TopicStaysMissing_ThrowsMetadataTimeoutWithErrorCode(
        int? propagationTimeoutMs, int maxBlockMs, CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs, propagationTimeoutMs);
        AnswerTopicMissing(harness);
        await harness.Producer.InitializeAsync(cancellationToken);
        var message = new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" };

        KafkaTimeoutException? exception = await Assert.That(() => harness.Producer.FireAsync(message).AsTask())
            .Throws<KafkaTimeoutException>();
        Exception? delivered = null;
        await harness.Producer.FireAsync(message, (_, error) => delivered = error);

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Metadata);
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.Configured)
            .IsEqualTo(TimeSpan.FromMilliseconds(propagationTimeoutMs ?? maxBlockMs));
        await Assert.That((delivered as KafkaTimeoutException)?.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }

    [Test]
    public async Task MaxBlockExpires_TopicStillMissing_ReportsErrorCode(CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 300);
        AnswerTopicMissing(harness);
        await harness.Producer.InitializeAsync(cancellationToken);

        ProduceException? produce = await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<ProduceException>();
        KafkaTimeoutException? partitions = await Assert.That(() =>
                harness.Producer.GetPartitionsForAsync("orders", cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(produce!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(produce.InnerException).IsNull();
        await Assert.That(partitions!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProduceAsync_ClusterUnreachable_IgnoresPropagationTimeoutAndHasNoErrorCode(
        bool topicReportedMissingFirst, CancellationToken cancellationToken)
    {
        // The missing answer comes first in one case: the outage that follows must replace it as the cause.
        await using ProducerInitializationHarness harness = CreateHarness(
            maxBlockMs: 1_000, topicMetadataPropagationTimeoutMs: 500);
        int answers = 0;
        AnswerTopicMissing(harness, () =>
        {
            if (!topicReportedMissingFirst || Interlocked.Increment(ref answers) > 1)
            {
                throw new IOException("Connection reset by peer");
            }
        });
        await harness.Producer.InitializeAsync(cancellationToken);

        ProduceException? exception = await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<ProduceException>();

        await Assert.That(exception!.ErrorCode).IsNull();
        await Assert.That(exception.InnerException).IsTypeOf<IOException>();
        await Assert.That(exception.Message).Contains("max.block.ms");
    }

    [Test]
    [Arguments(100)]
    [Arguments(null)]
    public async Task MaxBlockExpires_RequestStalledAfterMissingAnswer_HasNoErrorCode(
        int? propagationTimeoutMs, CancellationToken cancellationToken)
    {
        // A broker that stops answering gives no new failure, only silence. The missing answer before
        // it must not end the wait early, nor be reported as the cause when max.block.ms ends it.
        await using ProducerInitializationHarness harness = CreateHarness(
            maxBlockMs: 2_500, topicMetadataPropagationTimeoutMs: propagationTimeoutMs);
        await harness.Producer.InitializeAsync(cancellationToken);
        int requests = 0;
        AnswerMetadata(harness, async token =>
        {
            if (Interlocked.Increment(ref requests) > 1)
            {
                await Task.Delay(Timeout.Infinite, token);
            }

            return CreateResponse(exists: false);
        });

        ProduceException? produce = await Assert.That(() => harness.Producer.ProduceAsync(
                new ProducerMessage<string, string> { Topic = "orders", Key = "key", Value = "value" },
                cancellationToken).AsTask())
            .Throws<ProduceException>();
        int produceRequests = requests;
        requests = 0;
        KafkaTimeoutException? partitions = await Assert.That(() =>
                harness.Producer.GetPartitionsForAsync("orders", cancellationToken).AsTask())
            .Throws<KafkaTimeoutException>();

        await Assert.That(produceRequests).IsGreaterThanOrEqualTo(2);
        await Assert.That(requests).IsGreaterThanOrEqualTo(2);
        await Assert.That(produce!.ErrorCode).IsNull();
        await Assert.That(produce.Message).Contains("max.block.ms");
        await Assert.That(partitions!.ErrorCode).IsNull();
    }

    [Test]
    public async Task GetTopicMetadataAsync_PropagationTimeoutEndsDuringRequest_ItsAnswerDecides(
        CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 60_000);
        int requests = 0;
        var secondRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        AnswerMetadata(harness, token =>
        {
            if (Interlocked.Increment(ref requests) == 1)
            {
                return new ValueTask<MetadataResponse>(CreateResponse(exists: false));
            }

            secondRequest.TrySetResult();
            return new ValueTask<MetadataResponse>(inFlight.Task.WaitAsync(token));
        });

        Task<TopicInfo?> lookup = harness.Metadata.GetTopicMetadataAsync(
            "orders", missingTopicTimeoutMs: 100, cancellationToken).AsTask();
        await secondRequest.Task.WaitAsync(cancellationToken);
        await Task.Delay(300, cancellationToken);
        await Assert.That(lookup.IsCompleted).IsFalse();
        inFlight.SetResult(CreateResponse(exists: false));

        await Assert.That(() => lookup).Throws<MissingTopicException>();
    }

    [Test]
    public async Task GetTopicMetadataAsync_TopicCreatedWithinPropagationTimeout_ReturnsTheTopic(
        CancellationToken cancellationToken)
    {
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 60_000);
        int answers = 0;
        AnswerMetadata(harness, _ => new ValueTask<MetadataResponse>(
            CreateResponse(exists: Interlocked.Increment(ref answers) > 3)));

        TopicInfo? topic = await harness.Metadata.GetTopicMetadataAsync(
            "orders", missingTopicTimeoutMs: 60_000, cancellationToken);

        await Assert.That(topic!.PartitionCount).IsEqualTo(1);
        await Assert.That(answers).IsEqualTo(4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTopicMetadataAsync_JoinsFetchAfterMissingAnswer_WaitsForAFreshAnswer(
        bool inFlightAnswerIsMissing, CancellationToken cancellationToken)
    {
        // A resend after creating the topic can join a fetch that an earlier call keeps alive. Neither
        // the last answer nor the one in flight says anything about the topic after the resend began,
        // so neither may fail it, even when they share a clock tick with the resend.
        await using ProducerInitializationHarness harness = CreateHarness(maxBlockMs: 60_000);
        int requests = 0;
        var secondRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        AnswerMetadata(harness, token =>
        {
            int request = Interlocked.Increment(ref requests);
            if (request != 2)
            {
                return new ValueTask<MetadataResponse>(CreateResponse(exists: request > 2));
            }

            secondRequest.TrySetResult();
            return new ValueTask<MetadataResponse>(inFlight.Task.WaitAsync(token));
        });
        Task<TopicInfo?> first = harness.Metadata.GetTopicMetadataAsync("orders", cancellationToken).AsTask();
        await secondRequest.Task.WaitAsync(cancellationToken);

        Task<TopicInfo?> resend = harness.Metadata.GetTopicMetadataAsync(
            "orders", missingTopicTimeoutMs: 0, cancellationToken).AsTask();
        await Task.Delay(50, cancellationToken);
        await Assert.That(resend.IsCompleted).IsFalse();
        inFlight.SetResult(CreateResponse(exists: !inFlightAnswerIsMissing));

        await Assert.That((await resend)!.PartitionCount).IsEqualTo(1);
        await Assert.That((await first)!.PartitionCount).IsEqualTo(1);
    }

    private static void AnswerTopicMissing(ProducerInitializationHarness harness, Action? beforeAnswer = null)
    {
        AnswerMetadata(harness, _ =>
        {
            beforeAnswer?.Invoke();
            return new ValueTask<MetadataResponse>(CreateResponse(exists: false));
        });
    }

    private static void AnswerMetadata(
        ProducerInitializationHarness harness,
        Func<CancellationToken, ValueTask<MetadataResponse>> answer)
    {
        harness.Metadata.SetApiVersion(ApiKey.Metadata, 0, MetadataRequest.HighestSupportedVersion);
        IKafkaConnection connection = harness.Connections[1];
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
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
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => answer(call.ArgAt<CancellationToken>(2)));
        harness.Connect = (_, _) => ValueTask.FromResult(connection);
    }

    private static MetadataResponse CreateResponse(bool exists)
    {
        return new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    Name = "orders",
                    ErrorCode = exists ? ErrorCode.None : ErrorCode.UnknownTopicOrPartition,
                    Partitions = exists
                        ?
                        [
                            new PartitionMetadata
                            {
                                ErrorCode = ErrorCode.None,
                                PartitionIndex = 0,
                                LeaderId = 1,
                                ReplicaNodes = [1],
                                IsrNodes = [1]
                            }
                        ]
                        : []
                }
            ]
        };
    }

    private static ProducerInitializationHarness CreateHarness(
        int maxBlockMs,
        int? topicMetadataPropagationTimeoutMs = null,
        IRetryPolicy? retryPolicy = null)
    {
        return new(
            maxBlockMs: maxBlockMs,
            idempotent: false,
            metadataOptions: s_fastRetryMetadataOptions,
            topicMetadataPropagationTimeoutMs: topicMetadataPropagationTimeoutMs,
            retryPolicy: retryPolicy);
    }
}
