using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Dekaf.Compression;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Serialization;
using Dekaf.ShareConsumer;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Telemetry;

[NotInParallel]
public sealed partial class ClientTelemetryManagerTests
{
    [Test]
    public async Task StartAsync_FetchesSubscriptionAndStoresIds()
    {
        await using var context = new TelemetryTestContext();
        var clientInstanceId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 42, pushIntervalMs: 60000));

        await context.Manager.StartAsync();

        IReadOnlyList<GetTelemetrySubscriptionsRequest> requests = context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>();
        await Assert.That(requests.Count).IsEqualTo(1);
        await Assert.That(requests[0].ClientInstanceId).IsEqualTo(Guid.Empty);
        await Assert.That(context.Manager.ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(context.Manager.SubscriptionId).IsEqualTo(42);
        await Assert.That(context.Manager.IsStarted).IsTrue();
    }

    [Test]
    public async Task Disabled_StartAndStop_SendNoTelemetryRequests()
    {
        await using var context = new TelemetryTestContext(enabled: false);
        context.Connection.Enqueue(Subscription(Guid.NewGuid(), subscriptionId: 42, pushIntervalMs: 10));

        await context.Manager.StartAsync();
        await context.Manager.StopAsync(TimeSpan.FromSeconds(2));

        await Assert.That(context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>()).IsEmpty();
        await Assert.That(context.Connection.RequestsOfType<PushTelemetryRequest>()).IsEmpty();
        await Assert.That(context.Manager.IsDisabled).IsTrue();
        await Assert.That(context.Manager.IsStarted).IsFalse();
        await Assert.That(context.Manager.ClientInstanceId).IsNull();
    }

    [Test]
    public async Task WaitForPushInterval_NeverEndsBeforeTheIntervalPlusTheBrokerClockMargin()
    {
        // The broker throttles, and drops the deltas of, a push that arrives before its interval
        // has elapsed. Task.Delay alone can complete about a millisecond early on Linux.
        const int pushIntervalMs = 20;
        Task<TimeSpan>[] waits = Enumerable.Range(0, 8).Select(async _ =>
        {
            TimeSpan shortest = TimeSpan.MaxValue;
            for (int index = 0; index < 10; index++)
            {
                long started = Stopwatch.GetTimestamp();
                await ClientTelemetryManager.WaitForPushIntervalAsync(started, pushIntervalMs, CancellationToken.None);
                var elapsed = TimeSpan.FromSeconds((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);
                if (elapsed < shortest)
                {
                    shortest = elapsed;
                }
            }

            return shortest;
        }).ToArray();

        TimeSpan[] shortestWaits = await Task.WhenAll(waits);

        await Assert.That(shortestWaits.Min()).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(pushIntervalMs + 1));
    }

    [Test]
    public async Task BackgroundLoop_PushesTelemetryOnBrokerInterval()
    {
        await using var context = new TelemetryTestContext();
        var clientInstanceId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 7, pushIntervalMs: 10));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 1,
            timeout: TimeSpan.FromSeconds(2));

        await Assert.That(pushes[0].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(pushes[0].SubscriptionId).IsEqualTo(7);
        await Assert.That(pushes[0].Terminating).IsFalse();
    }

    [Test]
    public async Task BackgroundLoop_RefetchesSubscriptionOnUnknownSubscriptionId()
    {
        await using var context = new TelemetryTestContext();
        var clientInstanceId = Guid.Parse("33333333-3333-3333-3333-333333333333");
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 1, pushIntervalMs: 10));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.UnknownSubscriptionId });
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 2, pushIntervalMs: 10));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 2,
            timeout: TimeSpan.FromSeconds(2));
        IReadOnlyList<GetTelemetrySubscriptionsRequest> subscriptions = context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>();

        await Assert.That(subscriptions.Count).IsEqualTo(2);
        await Assert.That(subscriptions[1].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(pushes[0].SubscriptionId).IsEqualTo(1);
        await Assert.That(pushes[1].SubscriptionId).IsEqualTo(2);
        await Assert.That(context.Manager.SubscriptionId).IsEqualTo(2);
    }

    [Test]
    public async Task BackgroundLoop_RefetchesSubscriptionOnUnsupportedCompressionType()
    {
        await using var context = new TelemetryTestContext();
        var clientInstanceId = Guid.Parse("33333333-4444-3333-3333-333333333333");
        context.Connection.Enqueue(Subscription(
            clientInstanceId,
            subscriptionId: 1,
            pushIntervalMs: 10,
            acceptedCompressionTypes: [1]));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.UnsupportedCompressionType });
        context.Connection.Enqueue(Subscription(
            clientInstanceId,
            subscriptionId: 2,
            pushIntervalMs: 10,
            acceptedCompressionTypes: [0]));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 2,
            timeout: TimeSpan.FromSeconds(2));
        IReadOnlyList<GetTelemetrySubscriptionsRequest> subscriptions = context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>();

        await Assert.That(subscriptions.Count).IsEqualTo(2);
        await Assert.That(subscriptions[1].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(pushes[0].CompressionType).IsEqualTo((sbyte)1);
        await Assert.That(pushes[1].SubscriptionId).IsEqualTo(2);
        await Assert.That(pushes[1].CompressionType).IsEqualTo((sbyte)0);
        await Assert.That(context.Manager.IsDisabled).IsFalse();
    }

    [Test]
    public async Task StartAsync_TransientSubscriptionFailure_RetriesUntilSubscribedAndPushes()
    {
        await using var context = new TelemetryTestContext(subscriptionRetryBackoff: TimeSpan.FromMilliseconds(10));
        var clientInstanceId = Guid.Parse("33333333-5555-3333-3333-333333333333");
        context.Connection.Enqueue(new GetTelemetrySubscriptionsResponse { ErrorCode = ErrorCode.BrokerNotAvailable });
        context.Connection.Enqueue(new GetTelemetrySubscriptionsResponse { ErrorCode = ErrorCode.CoordinatorLoadInProgress });
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 3, pushIntervalMs: 10));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();

        await Assert.That(context.Manager.IsStarted).IsTrue();
        await Assert.That(context.Manager.IsDisabled).IsFalse();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 1,
            timeout: TimeSpan.FromSeconds(2));

        await Assert.That(context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>().Count).IsEqualTo(3);
        await Assert.That(pushes[0].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(pushes[0].SubscriptionId).IsEqualTo(3);
        await Assert.That(context.Manager.ClientInstanceId).IsEqualTo(clientInstanceId);
    }

    [Test]
    public async Task BackgroundLoop_FailedRefresh_RetriesWithoutPushingStaleSubscription()
    {
        await using var context = new TelemetryTestContext(subscriptionRetryBackoff: TimeSpan.FromMilliseconds(10));
        var clientInstanceId = Guid.Parse("33333333-6666-3333-3333-333333333333");
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 1, pushIntervalMs: 10));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.UnknownSubscriptionId });
        context.Connection.Enqueue(new GetTelemetrySubscriptionsResponse { ErrorCode = ErrorCode.BrokerNotAvailable });
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 2, pushIntervalMs: 10));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 2,
            timeout: TimeSpan.FromSeconds(2));
        IReadOnlyList<GetTelemetrySubscriptionsRequest> subscriptions = context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>();

        await Assert.That(subscriptions.Count).IsEqualTo(3);
        await Assert.That(subscriptions[1].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(subscriptions[2].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(pushes[0].SubscriptionId).IsEqualTo(1);
        await Assert.That(pushes[1].SubscriptionId).IsEqualTo(2);
    }

    [Test]
    public async Task ComputeStaggeredIntervalMs_StaysWithinHalfToOneAndAHalfIntervals()
    {
        for (int i = 0; i < 1000; i++)
        {
            int intervalMs = ClientTelemetryManager.ComputeStaggeredIntervalMs(1000);
            await Assert.That(intervalMs).IsBetween(500, 1500);
        }
    }

    [Test]
    [Arguments(1, 1000d)]
    [Arguments(2, 2000d)]
    [Arguments(3, 4000d)]
    [Arguments(5, 16000d)]
    [Arguments(6, 30000d)]
    [Arguments(1000, 30000d)]
    public async Task ComputeSubscriptionRetryDelay_DoublesUpToTheMaximumWithTwentyPercentJitter(
        int failedAttempts,
        double expectedMs)
    {
        for (int i = 0; i < 1000; i++)
        {
            TimeSpan delay = ClientTelemetryManager.ComputeSubscriptionRetryDelay(
                failedAttempts,
                TimeSpan.FromSeconds(1),
                TimeSpan.FromSeconds(30));
            await Assert.That(delay.TotalMilliseconds).IsBetween(expectedMs * 0.8, expectedMs * 1.2);
        }
    }

    [Test]
    [MethodDataSource(nameof(FatalPushErrors))]
    public async Task StartAsync_FatalSubscriptionError_DisablesTelemetry(ErrorCode errorCode)
    {
        await using var context = new TelemetryTestContext(subscriptionRetryBackoff: TimeSpan.FromMilliseconds(10));
        context.Connection.Enqueue(new GetTelemetrySubscriptionsResponse { ErrorCode = errorCode });

        await context.Manager.StartAsync();

        await Assert.That(context.Manager.IsDisabled).IsTrue();
        await Assert.That(context.Manager.IsStarted).IsFalse();
        await Assert.That(context.Connection.RequestsOfType<GetTelemetrySubscriptionsRequest>().Count).IsEqualTo(1);
    }

    [Test]
    public async Task StopAsync_SendsTerminatingPush()
    {
        await using var context = new TelemetryTestContext();
        var clientInstanceId = Guid.Parse("44444444-4444-4444-4444-444444444444");
        context.Connection.Enqueue(Subscription(clientInstanceId, subscriptionId: 99, pushIntervalMs: 60000));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();
        await context.Manager.StopAsync(TimeSpan.FromSeconds(2));

        IReadOnlyList<PushTelemetryRequest> pushes = context.Connection.RequestsOfType<PushTelemetryRequest>();
        await Assert.That(pushes.Count).IsEqualTo(1);
        await Assert.That(pushes[0].ClientInstanceId).IsEqualTo(clientInstanceId);
        await Assert.That(pushes[0].SubscriptionId).IsEqualTo(99);
        await Assert.That(pushes[0].Terminating).IsTrue();
    }

    [Test]
    public async Task StopAsync_DuringSubscriptionFetch_PreventsLoopStart()
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(
            Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"),
            subscriptionId: 16,
            pushIntervalMs: 60000));
        context.Connection.BlockNextRequest<GetTelemetrySubscriptionsRequest>();

        Task startTask = context.Manager.StartAsync().AsTask();
        await context.Connection.WaitForBlockedRequestAsync(TimeSpan.FromSeconds(2));

        Task stopTask = context.Manager.StopAsync(TimeSpan.FromSeconds(2)).AsTask();

        context.Connection.ReleaseBlockedRequest();
        await startTask.WaitAsync(TimeSpan.FromSeconds(2));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(context.Manager.IsStarted).IsFalse();
        await Assert.That(context.Connection.RequestsOfType<PushTelemetryRequest>().Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StopAsync_DuringSubscriptionFetch_BoundsStopAndSubsequentDispose(bool observeCancellation)
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(Guid.NewGuid(), subscriptionId: 20, pushIntervalMs: 60000));
        context.Connection.BlockNextRequest<GetTelemetrySubscriptionsRequest>(observeCancellation);

        Task startTask = context.Manager.StartAsync().AsTask();
        await context.Connection.WaitForBlockedRequestAsync(TimeSpan.FromSeconds(2));
        try
        {
            await context.Manager.StopAsync(TimeSpan.FromMilliseconds(50)).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2));
            await context.Manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));

            await Assert.That(context.Connection.BlockedRequestToken.IsCancellationRequested).IsTrue();
            await Assert.That(context.Manager.IsStarted).IsFalse();
            if (observeCancellation)
            {
                await startTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            else
            {
                await Assert.That(startTask.IsCompleted).IsFalse();
                await Assert.That(context.Connection.LeaseCount).IsEqualTo(1);
            }
        }
        finally
        {
            context.Connection.ReleaseBlockedRequest();
            await startTask.WaitAsync(TimeSpan.FromSeconds(2));
        }

        await context.Manager.StartAsync();
        await Assert.That(context.Manager.IsStarted).IsFalse();
        await Assert.That(context.Connection.LeaseCount).IsEqualTo(0);
        await Assert.That(context.Connection.RequestsOfType<PushTelemetryRequest>().Count).IsEqualTo(0);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StopAsync_DuringTerminatingPush_BoundsStopAndSubsequentDispose(bool observeCancellation)
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(Guid.NewGuid(), subscriptionId: 22, pushIntervalMs: 60000));
        await context.Manager.StartAsync();
        context.Connection.BlockNextRequest<PushTelemetryRequest>(observeCancellation);

        Task stopTask = context.Manager.StopAsync(TimeSpan.FromMilliseconds(50)).AsTask();
        await context.Connection.WaitForBlockedRequestAsync(TimeSpan.FromSeconds(2));
        try
        {
            await stopTask.WaitAsync(TimeSpan.FromSeconds(2));
            await context.Manager.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(context.Connection.BlockedRequestToken.IsCancellationRequested).IsTrue();
            if (!observeCancellation)
            {
                await Assert.That(context.Connection.LeaseCount).IsEqualTo(1);
            }
        }
        finally
        {
            context.Connection.ReleaseBlockedRequest();
            await context.Connection.WaitForLeasesDrainedAsync(TimeSpan.FromSeconds(2));
        }

        await Assert.That(context.Connection.LeaseCount).IsEqualTo(0);
    }

    [Test]
    public async Task StartAsync_CallerCancellationDuringSubscriptionFetch_RemainsRetryable()
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(Guid.NewGuid(), subscriptionId: 21, pushIntervalMs: 60000));
        context.Connection.BlockNextRequest<GetTelemetrySubscriptionsRequest>();
        using var cancellationSource = new CancellationTokenSource();

        Task startTask = context.Manager.StartAsync(cancellationSource.Token).AsTask();
        await context.Connection.WaitForBlockedRequestAsync(TimeSpan.FromSeconds(2));
        cancellationSource.Cancel();
        await Assert.That(async () => await startTask.WaitAsync(TimeSpan.FromSeconds(2)))
            .Throws<OperationCanceledException>();
        context.Connection.ReleaseBlockedRequest();

        await context.Manager.StartAsync();
        await Assert.That(context.Manager.IsStarted).IsTrue();
        await Assert.That(context.Manager.SubscriptionId).IsEqualTo(21);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StopAsync_CanceledWhileWaitingForStartLock_RemainsRetryable(bool cancelBeforeWait)
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(
            Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd"),
            subscriptionId: 18,
            pushIntervalMs: 60000));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });
        await context.Manager.StartAsync();

        var startLock = (SemaphoreSlim)typeof(ClientTelemetryManager)
            .GetField("_startLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(context.Manager)!;
        await startLock.WaitAsync();
        try
        {
            using var cancellationSource = new CancellationTokenSource();
            if (cancelBeforeWait)
            {
                cancellationSource.Cancel();
            }

            Task stopTask = context.Manager.StopAsync(TimeSpan.FromSeconds(2), cancellationSource.Token).AsTask();
            cancellationSource.Cancel();

            await Assert.That(async () => await stopTask.WaitAsync(TimeSpan.FromSeconds(2)))
                .Throws<OperationCanceledException>();
        }
        finally
        {
            startLock.Release();
        }

        await context.Manager.StopAsync(TimeSpan.FromSeconds(2));

        IReadOnlyList<PushTelemetryRequest> pushes = context.Connection.RequestsOfType<PushTelemetryRequest>();
        await Assert.That(pushes.Count).IsEqualTo(1);
        await Assert.That(pushes[0].Terminating).IsTrue();
    }

    [Test]
    public async Task DisposeAsync_DuringSubscriptionFetch_DoesNotDisposeStartLockUnderStart()
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(
            Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc"),
            subscriptionId: 17,
            pushIntervalMs: 60000));
        context.Connection.BlockNextRequest<GetTelemetrySubscriptionsRequest>();

        Task startTask = context.Manager.StartAsync().AsTask();
        await context.Connection.WaitForBlockedRequestAsync(TimeSpan.FromSeconds(2));

        Task disposeTask = context.Manager.DisposeAsync().AsTask();

        context.Connection.ReleaseBlockedRequest();
        await startTask.WaitAsync(TimeSpan.FromSeconds(2));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(context.Manager.IsStarted).IsFalse();
    }

    [Test]
    [Arguments(2_000)]
    [Arguments(Timeout.Infinite)]
    public async Task DisposeAsync_DuringStop_WaitsForStopCompletion(int timeoutMs)
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(Subscription(
            Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"),
            subscriptionId: 19,
            pushIntervalMs: 60000));
        context.Connection.BlockNextRequest<PushTelemetryRequest>();
        await context.Manager.StartAsync();

        Task stopTask = context.Manager.StopAsync(TimeSpan.FromMilliseconds(timeoutMs)).AsTask();
        await context.Connection.WaitForBlockedRequestAsync(TimeSpan.FromSeconds(2));

        Task disposeTask = context.Manager.DisposeAsync().AsTask();
        try
        {
            if (timeoutMs == Timeout.Infinite)
            {
                // The previous normalization imposed a five-second deadline. Keep the
                // request blocked beyond it to detect that deadline returning.
                await Assert.That(async () => await stopTask.WaitAsync(TimeSpan.FromSeconds(6)))
                    .Throws<TimeoutException>();
            }

            await Assert.That(disposeTask.IsCompleted).IsFalse();
        }
        finally
        {
            context.Connection.ReleaseBlockedRequest();
        }

        await stopTask.WaitAsync(TimeSpan.FromSeconds(2));
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task StopAsync_TerminatingPushIncludesApplicationMetrics()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RegisterMetricForSubscription(new ApplicationTelemetryMetric(
            "com.example.shutdown.depth",
            ApplicationTelemetryMetricKind.Gauge,
            () => 9));
        var payloadProvider = new CapturingPayloadProvider();
        await using var context = new TelemetryTestContext(
            metricCollector: collector,
            payloadProvider: payloadProvider);
        var clientInstanceId = Guid.Parse("99999999-9999-9999-9999-999999999999");
        context.Connection.Enqueue(Subscription(
            clientInstanceId,
            subscriptionId: 100,
            pushIntervalMs: 60000,
            requestedMetrics: ["com.example."]));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();
        await context.Manager.StopAsync(TimeSpan.FromSeconds(2));

        PayloadCall call = payloadProvider.Calls.Single();
        await Assert.That(call.Terminating).IsTrue();
        await Assert.That(call.Metrics.Metrics.Count).IsEqualTo(1);
        await Assert.That(call.Metrics.Metrics[0].Name).IsEqualTo("com.example.shutdown.depth");
        await Assert.That(call.Metrics.Metrics[0].Value).IsEqualTo(9.0);
    }

    [Test]
    public async Task StartAsync_SelectsFirstAcceptedSupportedCompression()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordConnectionCreated();
        await using var context = new TelemetryTestContext(
            metricCollector: collector,
            compressionCodecs: new CompressionCodecRegistry());
        var clientInstanceId = Guid.Parse("55555555-5555-5555-5555-555555555555");
        context.Connection.Enqueue(Subscription(
            clientInstanceId,
            subscriptionId: 11,
            pushIntervalMs: 10,
            acceptedCompressionTypes: [4, 1, 0],
            requestedMetrics: [string.Empty]));

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 1,
            timeout: TimeSpan.FromSeconds(2));

        await Assert.That(pushes[0].CompressionType).IsEqualTo((sbyte)1);
        await Assert.That(pushes[0].Metrics.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task StartAsync_DisablesTelemetryWhenNoAcceptedCompressionIsSupported()
    {
        await using var context = new TelemetryTestContext(compressionCodecs: new CompressionCodecRegistry());
        context.Connection.Enqueue(Subscription(
            Guid.Parse("66666666-6666-6666-6666-666666666666"),
            subscriptionId: 12,
            pushIntervalMs: 10,
            acceptedCompressionTypes: [4]));

        await context.Manager.StartAsync();

        await Assert.That(context.Manager.IsDisabled).IsTrue();
        await Assert.That(context.Manager.IsStarted).IsFalse();
    }

    [Test]
    public async Task PushTelemetry_DropsPayloadWhenTelemetryMaxBytesExceeded()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordConnectionCreated();
        await using var context = new TelemetryTestContext(metricCollector: collector);
        var clientInstanceId = Guid.Parse("77777777-7777-7777-7777-777777777777");
        context.Connection.Enqueue(Subscription(
            clientInstanceId,
            subscriptionId: 13,
            pushIntervalMs: 10,
            telemetryMaxBytes: 1,
            requestedMetrics: [string.Empty]));

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 1,
            timeout: TimeSpan.FromSeconds(2));

        await Assert.That(pushes[0].Metrics.Length).IsEqualTo(0);
        await Assert.That(pushes[0].CompressionType).IsEqualTo((sbyte)0);
    }

    [Test]
    public async Task PushTelemetry_RetriesWithEmptyPayloadWhenBrokerRejectsTelemetryTooLarge()
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordConnectionCreated();
        await using var context = new TelemetryTestContext(metricCollector: collector);
        var clientInstanceId = Guid.Parse("88888888-8888-8888-8888-888888888888");
        context.Connection.Enqueue(Subscription(
            clientInstanceId,
            subscriptionId: 14,
            pushIntervalMs: 10,
            requestedMetrics: [string.Empty]));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.TelemetryTooLarge });
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = ErrorCode.None });

        await context.Manager.StartAsync();

        IReadOnlyList<PushTelemetryRequest> pushes = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 2,
            timeout: TimeSpan.FromSeconds(2));

        await Assert.That(pushes[0].Metrics.Length).IsGreaterThan(0);
        await Assert.That(pushes[1].Metrics.Length).IsEqualTo(0);
        await Assert.That(pushes[1].CompressionType).IsEqualTo(pushes[0].CompressionType);
    }

    [Test]
    [MethodDataSource(nameof(FatalPushErrors))]
    public async Task PushTelemetry_DisablesBrokerPushTelemetryOnFatalPushError(ErrorCode errorCode)
    {
        var collector = new ClientTelemetryMetricCollector(ClientTelemetryClientRole.Producer);
        collector.RecordConnectionCreated();
        await using var context = new TelemetryTestContext(metricCollector: collector);
        context.Connection.Enqueue(Subscription(
            Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            subscriptionId: 15,
            pushIntervalMs: 10,
            requestedMetrics: [string.Empty]));
        context.Connection.Enqueue(new PushTelemetryResponse { ErrorCode = errorCode });

        await context.Manager.StartAsync();

        _ = await context.Connection.WaitForRequestsAsync<PushTelemetryRequest>(
            count: 1,
            timeout: TimeSpan.FromSeconds(2));
        await WaitUntilAsync(
            () => context.Manager.IsDisabled,
            TimeSpan.FromSeconds(2));

        await Assert.That(context.Manager.IsDisabled).IsTrue();
        await Assert.That(context.Connection.RequestsOfType<PushTelemetryRequest>().Count).IsEqualTo(1);
    }

    [Test]
    public async Task UnsupportedVersion_DisablesBrokerPushTelemetry()
    {
        await using var context = new TelemetryTestContext();
        context.Connection.Enqueue(new GetTelemetrySubscriptionsResponse
        {
            ErrorCode = ErrorCode.UnsupportedVersion
        });

        await context.Manager.StartAsync();

        await Assert.That(context.Manager.IsDisabled).IsTrue();
        await Assert.That(context.Manager.IsStarted).IsFalse();
        await Assert.That(context.Manager.ClientInstanceId).IsNull();
        await Assert.That(context.Connection.RequestsOfType<PushTelemetryRequest>().Count).IsEqualTo(0);
    }

    public static IEnumerable<ErrorCode> FatalPushErrors()
    {
        yield return ErrorCode.InvalidRequest;
        yield return ErrorCode.InvalidRecord;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        long started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) >= timeout)
            {
                throw new TimeoutException("Timed out waiting for condition.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }
    }

    private static GetTelemetrySubscriptionsResponse Subscription(
        Guid clientInstanceId,
        int subscriptionId,
        int pushIntervalMs,
        IReadOnlyList<sbyte>? acceptedCompressionTypes = null,
        int telemetryMaxBytes = 1024,
        bool deltaTemporality = true,
        IReadOnlyList<string>? requestedMetrics = null)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            ClientInstanceId = clientInstanceId,
            SubscriptionId = subscriptionId,
            AcceptedCompressionTypes = acceptedCompressionTypes ?? [0],
            PushIntervalMs = pushIntervalMs,
            TelemetryMaxBytes = telemetryMaxBytes,
            DeltaTemporality = deltaTemporality,
            RequestedMetrics = requestedMetrics ?? ["kafka."]
        };
    }

    private sealed class TelemetryTestContext : IAsyncDisposable
    {
        private readonly MetadataManager _metadataManager;
        private readonly TestConnectionPool _pool;

        public TelemetryTestContext(
            ClientTelemetryMetricCollector? metricCollector = null,
            CompressionCodecRegistry? compressionCodecs = null,
            IClientTelemetryPayloadProvider? payloadProvider = null,
            ShareConsumerOptions? shareConsumerOptions = null,
            TimeSpan? subscriptionRetryBackoff = null,
            bool enabled = true)
        {
            _pool = new TestConnectionPool();
            _metadataManager = new MetadataManager(_pool, ["localhost:9092"]);
            _metadataManager.SetApiVersion(ApiKey.GetTelemetrySubscriptions, 0, 0);
            _metadataManager.SetApiVersion(ApiKey.PushTelemetry, 0, 0);
            _metadataManager.Metadata.Update(new MetadataResponse
            {
                Brokers =
                [
                    new BrokerMetadata
                    {
                        NodeId = 0,
                        Host = "localhost",
                        Port = 9092
                    }
                ],
                ClusterId = "test-cluster",
                ControllerId = 0,
                Topics = []
            });

            if (shareConsumerOptions is null)
            {
                Manager = new ClientTelemetryManager(
                    _pool,
                    _metadataManager,
                    metricCollector: metricCollector,
                    compressionCodecs: compressionCodecs,
                    payloadProvider: payloadProvider,
                    enabled: enabled)
                {
                    SubscriptionRetryBackoff = subscriptionRetryBackoff ?? TimeSpan.FromSeconds(1)
                };
            }
            else
            {
                ShareConsumer = new KafkaShareConsumer<string, string>(
                    shareConsumerOptions, Serializers.String, Serializers.String, _pool, _metadataManager);
                Manager = (ClientTelemetryManager)typeof(KafkaShareConsumer<string, string>)
                    .GetField("_telemetryManager", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(ShareConsumer)!;
            }
        }

        public KafkaShareConsumer<string, string>? ShareConsumer
        {
            get;
        }
        public ClientTelemetryManager Manager
        {
            get;
        }
        public TestKafkaConnection Connection => _pool.Connection;

        public async ValueTask DisposeAsync()
        {
            if (ShareConsumer is not null)
            {
                await ShareConsumer.DisposeAsync();
            }

            await Manager.DisposeAsync().ConfigureAwait(false);
            await _metadataManager.DisposeAsync().ConfigureAwait(false);
            await _pool.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class CapturingPayloadProvider : IClientTelemetryPayloadProvider
    {
        private readonly ConcurrentQueue<PayloadCall> _calls = new();

        public IReadOnlyList<PayloadCall> Calls => _calls.ToArray();

        public ReadOnlyMemory<byte> Collect(
            ClientTelemetrySubscription subscription,
            ClientTelemetryMetricSnapshot metrics,
            bool terminating)
        {
            _calls.Enqueue(new PayloadCall(terminating, metrics));
            return new byte[] { 1 };
        }
    }

    private sealed record PayloadCall(
        bool Terminating,
        ClientTelemetryMetricSnapshot Metrics);

    private sealed class TestConnectionPool : IConnectionPool
    {
        public TestKafkaConnection Connection
        {
            get;
        } = new();

        public ValueTask<IKafkaConnection> GetConnectionAsync(int brokerId, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IKafkaConnection>(Connection);
        }

        public ValueTask<IKafkaConnection> GetConnectionByIndexAsync(int brokerId, int index, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IKafkaConnection>(Connection);
        }

        public ValueTask<IKafkaConnection> GetConnectionAsync(string host, int port, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IKafkaConnection>(Connection);
        }

        public void RegisterBroker(int brokerId, string host, int port)
        {
        }

        public ValueTask<int> ScaleConnectionGroupAsync(int brokerId, int newCount, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(newCount);
        }

        public ValueTask<IKafkaConnection?> ShrinkConnectionGroupAsync(int brokerId, int newCount, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult<IKafkaConnection?>(null);
        }

        public ValueTask RemoveConnectionAsync(int brokerId)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask CloseAllAsync()
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestKafkaConnection : IKafkaConnection, IRetirableKafkaConnection
    {
        private readonly ConcurrentQueue<object> _responses = new();
        private readonly ConcurrentQueue<object> _requests = new();
        private readonly SemaphoreSlim _requestSignal = new(0);
        private readonly object _blockLock = new();
        private Type? _blockedRequestType;
        private TaskCompletionSource? _blockedRequestSeen;
        private TaskCompletionSource? _blockedRequestRelease;
        private TaskCompletionSource? _leasesDrained;
        private bool _observeBlockedRequestCancellation;
        private int _leaseCount;

        public CancellationToken BlockedRequestToken
        {
            get; private set;
        }
        public int LeaseCount => Volatile.Read(ref _leaseCount);
        public int ActiveOperationCount => 0;

        public bool TryAcquireLease()
        {
            Interlocked.Increment(ref _leaseCount);
            return true;
        }

        public void ReleaseLease()
        {
            if (Interlocked.Decrement(ref _leaseCount) == 0)
            {
                _leasesDrained?.TrySetResult();
            }
        }
        public void BeginRetirement()
        {
        }
        public void CompleteRetirement()
        {
        }

        public Task WaitForLeasesDrainedAsync(TimeSpan timeout)
        {
            return _leasesDrained!.Task.WaitAsync(timeout);
        }

        public int BrokerId => 0;
        public string Host => "localhost";
        public int Port => 9092;
        public bool IsConnected => true;

        public void Enqueue<TResponse>(TResponse response)
            where TResponse : IKafkaResponse
        {
            _responses.Enqueue(response);
        }

        public IReadOnlyList<T> RequestsOfType<T>()
        {
            return _requests.ToArray().OfType<T>().ToArray();
        }

        public void BlockNextRequest<TRequest>(bool observeCancellation = true)
        {
            lock (_blockLock)
            {
                _blockedRequestType = typeof(TRequest);
                _observeBlockedRequestCancellation = observeCancellation;
                _blockedRequestSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _blockedRequestRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _leasesDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public async Task WaitForBlockedRequestAsync(TimeSpan timeout)
        {
            Task waitTask;
            lock (_blockLock)
            {
                waitTask = _blockedRequestSeen?.Task
                    ?? throw new InvalidOperationException("No blocked request was configured.");
            }

            await waitTask.WaitAsync(timeout).ConfigureAwait(false);
        }

        public void ReleaseBlockedRequest()
        {
            lock (_blockLock)
            {
                _blockedRequestRelease?.TrySetResult();
                _blockedRequestType = null;
                _blockedRequestSeen = null;
                _blockedRequestRelease = null;
            }
        }

        public async Task<IReadOnlyList<T>> WaitForRequestsAsync<T>(int count, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (true)
            {
                IReadOnlyList<T> requests = RequestsOfType<T>();
                if (requests.Count >= count)
                {
                    return requests;
                }

                try
                {
                    await _requestSignal.WaitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw new TimeoutException($"Timed out waiting for {count} {typeof(T).Name} request(s).");
                }
            }
        }

        public async ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            _requests.Enqueue(request);
            _requestSignal.Release();

            TaskCompletionSource? blockedRequestSeen = null;
            TaskCompletionSource? blockedRequestRelease = null;
            bool observeCancellation = true;
            lock (_blockLock)
            {
                if (_blockedRequestType == typeof(TRequest))
                {
                    blockedRequestSeen = _blockedRequestSeen;
                    blockedRequestRelease = _blockedRequestRelease;
                    observeCancellation = _observeBlockedRequestCancellation;
                    BlockedRequestToken = cancellationToken;
                    _blockedRequestType = null;
                }
            }

            if (blockedRequestRelease is not null)
            {
                blockedRequestSeen!.TrySetResult();
                await blockedRequestRelease.Task.WaitAsync(observeCancellation ? cancellationToken : default)
                    .ConfigureAwait(false);
            }

            if (!_responses.TryDequeue(out object? response))
            {
                if (typeof(TResponse) == typeof(PushTelemetryResponse))
                {
                    response = new PushTelemetryResponse { ErrorCode = ErrorCode.None };
                }
                else
                {
                    throw new InvalidOperationException($"No queued response for {typeof(TRequest).Name}.");
                }
            }

            return (TResponse)response;
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.CompletedTask;
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return Task.FromResult(default(TResponse)!);
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return ValueTask.CompletedTask;
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request,
            short apiVersion,
            CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return Task.FromResult(default(TResponse)!);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _requestSignal.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
