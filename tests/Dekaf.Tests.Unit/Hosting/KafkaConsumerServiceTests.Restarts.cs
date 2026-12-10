using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Hosting;

public sealed partial class KafkaConsumerServiceTests
{
    private static readonly KafkaConsumerServiceOptions s_fastRestartOptions = new()
    {
        DrainOnShutdown = false,
        PollRetryBackoff = TimeSpan.FromMilliseconds(1),
        MaxPollRetryBackoff = TimeSpan.FromMilliseconds(1)
    };

    [Test]
    public async Task ExecuteAsync_InitializationFails_RestartsUntilInitialized()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.InitializeAsync(Arg.Any<CancellationToken>()).Returns(
            ValueTask.FromException(new KafkaTimeoutException("Broker unreachable")),
            ValueTask.FromException(new TimeoutException("Metadata timed out")),
            ValueTask.CompletedTask);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateResults(("orders", 0, 0)));

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        await consumer.Received(3).InitializeAsync(Arg.Any<CancellationToken>());
        consumer.Received(1).Subscribe(Arg.Any<string[]>());
        await Assert.That(service.ProcessedMessages).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ExecuteAsync_PollFails_RestartsConsumeLoopWithoutResubscribing()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(
            ThrowAfterResults(new AuthorizationException("Group authorization failed"), ("orders", 0, 0)),
            CreateResults(("orders", 0, 1)));

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        consumer.Received(2).ConsumeAsync(Arg.Any<CancellationToken>());
        consumer.Received(1).Subscribe(Arg.Any<string[]>());
        await Assert.That(service.ProcessedMessages.Select(result => result.Offset)).IsEquivalentTo([0L, 1L]);
    }

    [Test]
    public async Task ExecuteAsync_ProcessingFailureWithRetryDisposition_FaultsWithoutRestart()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(_ => CreateResults(("orders", 0, 0)));

        var service = new FailingConsumerService(consumer, ["orders"], serviceOptions: s_fastRestartOptions,
            failureDisposition: MessageFailureDisposition.Retry);

        await service.StartAsync(CancellationToken.None);

        InvalidOperationException? caught = null;
        try
        {
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        consumer.Received(1).ConsumeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ExecuteAsync_SubscribeArgumentError_FaultsWithoutRestart()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        var failure = new ArgumentException("Invalid topic name");
        consumer.When(c => c.Subscribe(Arg.Any<string[]>())).Do(_ => throw failure);

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions);

        await service.StartAsync(CancellationToken.None);

        ArgumentException? caught = null;
        try
        {
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (ArgumentException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsSameReferenceAs(failure);
        consumer.Received(1).Subscribe(Arg.Any<string[]>());
        consumer.DidNotReceive().ConsumeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task ExecuteAsync_NonTransientPollFailure_FaultsWithoutRestart(int kind)
    {
        Exception failure = kind switch
        {
            0 => new ObjectDisposedException("consumer"),
            1 => new InvalidOperationException("misconfigured"),
            2 => new KafkaException(Dekaf.Protocol.ErrorCode.UnsupportedVersion, "unsupported"),
            3 => new AuthenticationException("bad credentials"),
            _ => new SerializationException("poison record"),
        };
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(_ => ThrowAfterResults(failure));

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions);

        await service.StartAsync(CancellationToken.None);

        Exception? caught = null;
        try
        {
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsSameReferenceAs(failure);
        consumer.Received(1).ConsumeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ExecuteAsync_ConcurrentInitializationFailures_RestartOnlyWhenAllAreTransient()
    {
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(new AggregateException(
            new KafkaTimeoutException("consumer"), new IOException("producer")))).IsTrue();
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(new AggregateException(
            new KafkaTimeoutException("consumer"), new InvalidOperationException("producer")))).IsFalse();
    }

    [Test]
    public async Task CanRestartAfter_AuthorizationErrorCode_IsTransient()
    {
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(new KafkaException(
            Dekaf.Protocol.ErrorCode.GroupAuthorizationFailed, "denied"))).IsTrue();
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(new KafkaException(
            Dekaf.Protocol.ErrorCode.CoordinatorLoadInProgress, "loading"))).IsTrue();
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(new KafkaException("unclassified"))).IsFalse();
    }

    [Test]
    public async Task CanRestartAfter_FatalError_FaultsTheService()
    {
        // A consumer whose fetching stopped rethrows the same error from every poll (#4799):
        // restarting on that consumer would retry forever.
        var denied = new AuthorizationException(Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed, "denied");
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(denied)).IsTrue();

        denied.MarkFatal();

        await Assert.That(ServiceRestartPolicy.CanRestartAfter(denied)).IsFalse();
        await Assert.That(ServiceRestartPolicy.CanRestartPollAfter(denied)).IsFalse();
        await Assert.That(ServiceRestartPolicy.CanRestartAfter(new AggregateException(
            new KafkaTimeoutException("consumer"), denied))).IsFalse();
    }

    [Test]
    public async Task StopAsync_DuringRestartDelay_CompletesWithoutFault()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        var initializeAttempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.InitializeAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            initializeAttempted.TrySetResult();
            return ValueTask.FromException(new KafkaTimeoutException("Broker unreachable"));
        });

        var service = new TestConsumerService(
            consumer,
            ["orders"],
            new KafkaConsumerServiceOptions
            {
                DrainOnShutdown = false,
                PollRetryBackoff = TimeSpan.FromMinutes(10),
                MaxPollRetryBackoff = TimeSpan.FromMinutes(10)
            });

        await service.StartAsync(CancellationToken.None);
        await initializeAttempted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
        await consumer.Received(1).InitializeAsync(Arg.Any<CancellationToken>());
        // Nothing was consumed, so shutdown neither drains nor commits.
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(1, 100)]
    [Arguments(2, 200)]
    [Arguments(3, 400)]
    [Arguments(5, 1000)]
    [Arguments(64, 1000)]
    [Arguments(int.MaxValue, 1000)]
    public async Task GetRestartDelay_DoublesUpToMaximum(int restartAttempt, int expectedMilliseconds)
    {
        TimeSpan delay = ServiceRestartPolicy.GetDelay(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(1),
            restartAttempt);

        await Assert.That(delay).IsEqualTo(TimeSpan.FromMilliseconds(expectedMilliseconds));
    }

    [Test]
    public async Task Constructor_PollRetryBackoffBelowOneMillisecond_Throws()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();

        await Assert.That(() => new TestConsumerService(
                consumer,
                ["orders"],
                new KafkaConsumerServiceOptions { PollRetryBackoff = TimeSpan.Zero }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Constructor_MaxPollRetryBackoffBelowPollRetryBackoff_Throws()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();

        await Assert.That(() => new TestConsumerService(
                consumer,
                ["orders"],
                new KafkaConsumerServiceOptions
                {
                    PollRetryBackoff = TimeSpan.FromSeconds(5),
                    MaxPollRetryBackoff = TimeSpan.FromSeconds(1)
                }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ExecuteAsync_RepeatedAuthorizationFailure_LogsErrorOnceThenRecovery()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(
            ThrowAfterResults(TopicAuthorizationFailure()),
            ThrowAfterResults(TopicAuthorizationFailure()),
            ThrowAfterResults(TopicAuthorizationFailure()),
            CreateResults(("orders", 0, 0)));
        var logger = new CapturingLogger();

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions, logger: logger);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        // The first failure carries the stack trace at Error; repeats stay at Debug; the
        // recovery is reported once, at Information.
        await Assert.That(logger.Messages.Count(m => m.Message.Contains("restart attempt 1 "))).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(m => m.Level == LogLevel.Error)).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(m => m.Level == LogLevel.Warning)).IsEqualTo(0);
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Debug && m.Message.StartsWith("Consumer service failed again", StringComparison.Ordinal))).IsEqualTo(2);
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Information && m.Message.StartsWith("Consumer service recovered after 3 failed attempts", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(service.ProcessedMessages).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ExecuteAsync_FailureCauseChanges_LogsEachCauseOnce()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(
            ThrowAfterResults(TopicAuthorizationFailure()),
            ThrowAfterResults(TopicAuthorizationFailure()),
            ThrowAfterResults(new KafkaTimeoutException("Coordinator timed out")),
            CreateResults(("orders", 0, 0)));
        var logger = new CapturingLogger();

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions, logger: logger);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(logger.Messages.Count(m => m.Level == LogLevel.Error)).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Warning && m.Message.Contains("restart attempt 3 "))).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Information && m.Message.StartsWith("Consumer service recovered after 3 failed attempts", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task ExecuteAsync_InitializationRecovers_LogsRecoveryOnce()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.InitializeAsync(Arg.Any<CancellationToken>()).Returns(
            ValueTask.FromException(new KafkaTimeoutException("Broker unreachable")),
            ValueTask.CompletedTask);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateResults(("orders", 0, 0)));
        var logger = new CapturingLogger();

        var service = new TestConsumerService(consumer, ["orders"], s_fastRestartOptions, logger: logger);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        // Initialization succeeding ends the episode; the first record does not report it again.
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Information && m.Message.StartsWith("Consumer service recovered after 1 failed attempts", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task StopAsync_DrainFailsWithReportedFailure_LogsDrainFailureAtDebug()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        int consumeCalls = 0;
        var failedTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref consumeCalls) >= 2)
            {
                failedTwice.TrySetResult();
            }

            return ThrowAfterResults(TopicAuthorizationFailure());
        });
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<ConsumeResult<string, string>?>(TopicAuthorizationFailure()));
        var logger = new CapturingLogger();

        var service = new TestConsumerService(
            consumer,
            ["orders"],
            new KafkaConsumerServiceOptions
            {
                DrainOnShutdown = true,
                PollRetryBackoff = TimeSpan.FromMilliseconds(1),
                MaxPollRetryBackoff = TimeSpan.FromMilliseconds(1)
            },
            logger: logger);

        await service.StartAsync(CancellationToken.None);
        await failedTwice.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await consumer.Received().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await Assert.That(logger.Messages.Count(m => m.Message.StartsWith("Error during drain", StringComparison.Ordinal))).IsEqualTo(0);
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Debug && m.Message.StartsWith("Drain of buffered messages stopped on the failure", StringComparison.Ordinal))).IsEqualTo(1);
    }

    [Test]
    public async Task StopAsync_DrainedRecordHookFailsWithReportedCause_LogsWarning()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        int consumeCalls = 0;
        var failedTwice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            if (Interlocked.Increment(ref consumeCalls) >= 2)
            {
                failedTwice.TrySetResult();
            }

            return ThrowAfterResults(TopicAuthorizationFailure());
        });
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult<ConsumeResult<string, string>?>(CreateResult("orders", 0, 5)));
        var logger = new CapturingLogger();

        var service = new HookFailingConsumerService(
            consumer,
            new KafkaConsumerServiceOptions
            {
                DrainOnShutdown = true,
                PollRetryBackoff = TimeSpan.FromMilliseconds(1),
                MaxPollRetryBackoff = TimeSpan.FromMilliseconds(1)
            },
            logger);

        await service.StartAsync(CancellationToken.None);
        await failedTwice.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // The error hook's failure has the tracked cause but is new: only a failed read repeats it.
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Warning && m.Message.StartsWith("Error during drain", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(m =>
            m.Message.StartsWith("Drain of buffered messages stopped on the failure", StringComparison.Ordinal))).IsEqualTo(0);
    }

    [Test]
    public async Task StopAsync_DrainFailsWithOtherFailure_LogsWarning()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<ConsumeResult<string, string>?>(TopicAuthorizationFailure()));
        var logger = new CapturingLogger();

        var service = new TestConsumerService(
            consumer, ["orders"], new KafkaConsumerServiceOptions { DrainOnShutdown = true }, logger: logger);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // Nothing reported this failure before, so the drain reports it.
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Warning && m.Message.StartsWith("Error during drain", StringComparison.Ordinal))).IsEqualTo(1);
    }

    private static AuthorizationException TopicAuthorizationFailure()
    {
        return new AuthorizationException(
            Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed,
            "ConsumerGroupHeartbeat failed: TopicAuthorizationFailed -");
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> ThrowAfterResults(
        Exception exception,
        params (string Topic, int Partition, long Offset)[] items)
    {
        foreach ((string topic, int partition, long offset) in items)
        {
            yield return CreateResult(topic, partition, offset);
        }

        await Task.CompletedTask;
        throw exception;
    }

    private sealed class HookFailingConsumerService : TestableKafkaConsumerService
    {
        public HookFailingConsumerService(
            IKafkaConsumer<string, string> consumer,
            KafkaConsumerServiceOptions options,
            ILogger logger)
            : base(consumer, ["orders"], options, logger: logger)
        {
        }

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Handler failed");
        }

        protected override ValueTask OnErrorAsync(
            Exception exception,
            ConsumeResult<string, string>? result,
            CancellationToken cancellationToken)
        {
            throw TopicAuthorizationFailure();
        }
    }
}
