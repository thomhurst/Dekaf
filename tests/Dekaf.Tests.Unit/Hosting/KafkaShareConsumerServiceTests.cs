using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Retry;
using Dekaf.ShareConsumer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
using StringSet = System.Collections.Generic.IReadOnlySet<string>;

namespace Dekaf.Tests.Unit.Hosting;

public sealed partial class KafkaShareConsumerServiceTests
{
    public enum PollFailureKind
    {
        JoinTimeout,
        Retriable,
        Authorization,
        UnclassifiedTimeout
    }

    [Test]
    [Arguments(PollFailureKind.JoinTimeout, false)]
    [Arguments(PollFailureKind.JoinTimeout, true)]
    [Arguments(PollFailureKind.Retriable, false)]
    [Arguments(PollFailureKind.Retriable, true)]
    [Arguments(PollFailureKind.Authorization, false)]
    [Arguments(PollFailureKind.Authorization, true)]
    [Arguments(PollFailureKind.UnclassifiedTimeout, false)]
    [Arguments(PollFailureKind.UnclassifiedTimeout, true)]
    public async Task PollFailure_RestartsDisposedIteratorAndProcessesRecords(PollFailureKind kind, bool afterRecord)
    {
        KafkaException error = kind switch
        {
            PollFailureKind.JoinTimeout => new KafkaTimeoutException("join timed out") { TimeoutKind = TimeoutKind.Rebalance },
            PollFailureKind.Retriable => new KafkaException(ErrorCode.CoordinatorLoadInProgress, "coordinator loading"),
            // An ACL that is not granted yet heals without a restart of the process.
            PollFailureKind.Authorization => new KafkaException(ErrorCode.GroupAuthorizationFailed, "denied"),
            _ => (KafkaException)new KafkaTimeoutException("unclassified timeout"),
        };
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            PollFailure = error,
            FailPollAfterRecords = afterRecord ? 1 : 0
        };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) });

        await RunAsync(service);

        await Assert.That(consumer.PollAttempts).IsEqualTo(2);
        await Assert.That(consumer.DisposedPolls).IsEqualTo(2);
        await Assert.That(consumer.Delivered).IsEqualTo(2);
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(error);
        await Assert.That(consumer.Acknowledgements.Select(x => x.Type))
            .IsEquivalentTo([AcknowledgeType.Accept, AcknowledgeType.Accept]);
    }

    [Test]
    public async Task ShutdownDuringPollBackoff_CancelsDelayWithoutAnotherPoll()
    {
        var consumer = new TestConsumer
        {
            PollFailure = new KafkaTimeoutException("join timed out")
            {
                TimeoutKind = TimeoutKind.Rebalance
            }
        };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions
            {
                PollRetryBackoff = TimeSpan.FromHours(1),
                MaxPollRetryBackoff = TimeSpan.FromHours(1)
            });
        await service.StartAsync(default);
        await service.ErrorObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.PollAttempts).IsEqualTo(1);
        await Assert.That(consumer.DisposedPolls).IsEqualTo(1);
        await Assert.That(consumer.Events.Contains("close")).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task NonTransientPollFailure_RemainsTerminal(int kind)
    {
        Exception error = kind switch
        {
            0 => new ObjectDisposedException("consumer"),
            1 => new InvalidOperationException("misconfigured"),
            2 => new KafkaException(ErrorCode.UnsupportedVersion, "unsupported"),
            3 => new AuthenticationException("bad credentials"),
            _ => new SerializationException("poison record"),
        };
        var consumer = new TestConsumer { PollFailure = error };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) });
        await Assert.That(async () => await RunAsync(service)).Throws<Exception>();
        await Assert.That(consumer.PollAttempts).IsEqualTo(1);
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(error);
    }

    [Test]
    public async Task InitializationFailure_RestartsUntilInitializedThenSubscribesOnce()
    {
        var first = new KafkaTimeoutException("broker unreachable");
        var second = new TimeoutException("metadata timed out");
        var consumer = new TestConsumer(Record(0)) { InitializeFailures = new([first, second]) };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) });

        await RunAsync(service);

        await Assert.That(consumer.Events.Count(e => e == "initialize")).IsEqualTo(3);
        await Assert.That(consumer.Events.Count(e => e == "subscribe")).IsEqualTo(1);
        await Assert.That(service.Errors).IsEquivalentTo(new Exception[] { first, second });
        await Assert.That(consumer.Delivered).IsEqualTo(1);
    }

    [Test]
    public async Task RepeatedRestartFailures_LogStackTraceOncePerCauseThenRecovery()
    {
        // Every backoff used to log the failure at Error with its stack trace, for as long as it lasted.
        var first = new KafkaTimeoutException("broker unreachable");
        var second = new KafkaTimeoutException("broker unreachable");
        var third = new KafkaTimeoutException("broker unreachable");
        var consumer = new TestConsumer(Record(0)) { InitializeFailures = new([first, second, third]) };
        var logger = new CapturingLogger();
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) },
            logger: logger)
        {
            CallBaseOnError = true
        };

        await RunAsync(service);

        (LogLevel Level, string Message)[] messages = [.. logger.Messages];
        await Assert.That(messages.Count(m => m.Level >= LogLevel.Error)).IsEqualTo(0);
        await Assert.That(messages.Count(m => m.Level == LogLevel.Warning && m.Message.Contains("restart attempt 1", StringComparison.Ordinal)))
            .IsEqualTo(1);
        await Assert.That(messages.Count(m => m.Level == LogLevel.Debug && m.Message.Contains("failed again", StringComparison.Ordinal)))
            .IsEqualTo(2);
        await Assert.That(messages.Count(m => m.Level == LogLevel.Information && m.Message.Contains("recovered after 3 failed attempts", StringComparison.Ordinal)))
            .IsEqualTo(1);
        await Assert.That(service.Errors).IsEquivalentTo(new Exception[] { first, second, third });
    }

    [Test]
    public async Task DefaultOnError_StillLogsProcessingFailureAtError()
    {
        var failure = new InvalidOperationException("processing failed");
        var consumer = new TestConsumer(Record(0));
        var logger = new CapturingLogger();
        await using var service = new TestService(consumer,
            process: (_, _) => throw failure,
            logger: logger)
        {
            CallBaseOnError = true,
            Disposition = MessageFailureDisposition.Discard
        };

        await RunAsync(service);

        await Assert.That(service.Errors).Contains(failure);
        await Assert.That(logger.Messages.Count(m => m.Level == LogLevel.Error && m.Message.Contains("operation failed for orders", StringComparison.Ordinal)))
            .IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task ShutdownDuringInitializationBackoff_SkipsCommitAndClose()
    {
        var consumer = new TestConsumer { InitializeFailures = new([new KafkaTimeoutException("broker unreachable")]) };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions
            {
                PollRetryBackoff = TimeSpan.FromHours(1),
                MaxPollRetryBackoff = TimeSpan.FromHours(1)
            });
        await service.StartAsync(default);
        await service.ErrorObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.PollAttempts).IsEqualTo(0);
        await Assert.That(consumer.Events.Contains("commit")).IsFalse();
        await Assert.That(consumer.Events.Contains("close")).IsFalse();
    }

    [Test]
    [Arguments(1L)]
    [Arguments(4_294_967_294L)]
    public async Task ValidShutdownTimeout_IsAccepted(long milliseconds)
    {
        var consumer = new TestConsumer();
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(milliseconds) });

        await Assert.That(consumer.PollAttempts).IsEqualTo(0);
    }

    [Test]
    [Arguments(0L)]
    [Arguments((long)Timeout.Infinite)]
    [Arguments(-2L)]
    [Arguments(4_294_967_295L)]
    public async Task InvalidShutdownTimeout_IsRejected(long milliseconds)
    {
        await Assert.That(() => new TestService(new TestConsumer(),
            options: new KafkaShareConsumerServiceOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(milliseconds) }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(1L)]
    [Arguments(2_147_483_646L)]
    public async Task ValidRenewalInterval_IsAccepted(long milliseconds)
    {
        var consumer = new TestConsumer();
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(milliseconds) });

        await Assert.That(consumer.PollAttempts).IsEqualTo(0);
    }

    [Test]
    [Arguments(0L)]
    [Arguments((long)Timeout.Infinite)]
    [Arguments(-2L)]
    [Arguments(2_147_483_647L)]
    public async Task InvalidRenewalInterval_IsRejected(long milliseconds)
    {
        await Assert.That(() => new TestService(new TestConsumer(),
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(milliseconds) }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(2_147_483_646L)]
    public async Task ValidMaxPollRetryBackoff_IsAccepted(long milliseconds)
    {
        var consumer = new TestConsumer();
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { MaxPollRetryBackoff = TimeSpan.FromMilliseconds(milliseconds) });

        await Assert.That(consumer.PollAttempts).IsEqualTo(0);
    }

    [Test]
    [Arguments(2_147_483_647L)]
    public async Task InvalidMaxPollRetryBackoff_IsRejected(long milliseconds)
    {
        await Assert.That(() => new TestService(new TestConsumer(),
            options: new KafkaShareConsumerServiceOptions { MaxPollRetryBackoff = TimeSpan.FromMilliseconds(milliseconds) }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task MaxPollRetryBackoffBelowPollRetryBackoff_IsRejected()
    {
        await Assert.That(() => new TestService(new TestConsumer(),
            options: new KafkaShareConsumerServiceOptions
            {
                PollRetryBackoff = TimeSpan.FromSeconds(5),
                MaxPollRetryBackoff = TimeSpan.FromSeconds(1)
            }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task RetriableProcessingFailure_IsReleasedAndNotRetriedAsPollFailure()
    {
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer,
            (_, _) => throw new KafkaException(ErrorCode.CoordinatorLoadInProgress, "handler failed"));
        await Assert.That(async () => await RunAsync(service)).Throws<KafkaException>();
        await Assert.That(consumer.PollAttempts).IsEqualTo(1);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    [Arguments(5)]
    [Arguments(6)]
    [Arguments(7)]
    public async Task RecoverableAcknowledgementFailure_DoesNotStopService(int kind)
    {
        // The consumer keeps transient failures pending for retry, and the broker redelivers
        // records acquired by a member or share session that no longer exists.
        Exception error = kind switch
        {
            0 => new KafkaException(ErrorCode.CoordinatorLoadInProgress, "coordinator loading"),
            1 => new KafkaException(ErrorCode.NetworkException, "Connection closed by remote peer (EOF)", isRetriable: true),
            2 => new KafkaException(ErrorCode.UnknownMemberId, "member expired"),
            3 => new KafkaException(ErrorCode.FencedMemberEpoch, "member fenced"),
            4 => new KafkaException(ErrorCode.ShareSessionNotFound, "session gone"),
            5 => new KafkaException(ErrorCode.InvalidShareSessionEpoch, "stale session epoch"),
            6 => new TimeoutException("request timed out"),
            // A pooled connection retired between lease and write (#3594 CI).
            _ => new ObjectDisposedException("KafkaConnection"),
        };
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            InlineFailure = error,
            FinalCommitFailure = new KafkaException("CommitAsync partially failed", error),
            ReportCommitFailure = true,
            ThrowCommitFailure = true
        };
        int processed = 0;
        await using var service = new TestService(consumer, (_, _) =>
        {
            processed++;
            return ValueTask.CompletedTask;
        });
        await RunAsync(service);
        await Assert.That(processed).IsEqualTo(2);
        await Assert.That(consumer.Acknowledgements.Select(x => x.Type)).IsEquivalentTo([AcknowledgeType.Accept, AcknowledgeType.Accept]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
        await Assert.That(service.Errors).IsEmpty();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task AcknowledgementFailureThrownByPoll_RestartsPoll(int kind)
    {
        // A poll sends the previous record's acknowledgement before fetching. After the member or
        // share session is lost, it reports the per-partition failure and then throws the
        // code-less CommitAsync wrapper, which is not retriable by itself (#3586).
        Exception error = kind switch
        {
            0 => new KafkaException(ErrorCode.ShareSessionNotFound, "session gone", isRetriable: true),
            1 => new KafkaException(ErrorCode.UnknownMemberId, "member expired"),
            2 => new KafkaException(ErrorCode.InvalidRecordState, "acquisition lost"),
            _ => new ConnectionSetupExhaustedException(3),
        };
        var wrapper = new KafkaException("CommitAsync partially failed", error);
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            InlineFailure = error,
            PollFailure = wrapper,
            FailPollAfterRecords = 1
        };
        await using var service = new TestService(consumer,
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(1) });

        await RunAsync(service);

        await Assert.That(consumer.PollAttempts).IsEqualTo(2);
        await Assert.That(consumer.Delivered).IsEqualTo(2);
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(wrapper);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    public async Task NonRecoverableAcknowledgementFailure_RemainsTerminal(int kind)
    {
        Exception error = kind switch
        {
            0 => new KafkaException(ErrorCode.UnsupportedVersion, "unsupported"),
            1 => new KafkaException(ErrorCode.GroupAuthorizationFailed, "denied"),
            _ => new KafkaException("CommitAsync partially failed",
                new KafkaException(ErrorCode.UnsupportedVersion, "unsupported")),
        };
        var consumer = new TestConsumer(Record(0)) { InlineFailure = error };
        await using var service = new TestService(consumer);
        await Assert.That(async () => await RunAsync(service)).Throws<KafkaException>();
        await Assert.That(consumer.PollAttempts).IsEqualTo(1);
        await Assert.That(service.Errors.Single()).IsSameReferenceAs(error);
    }

    [Test]
    [Arguments(0d)]
    [Arguments(-1d)]
    [Arguments(0.5d)]
    [Arguments(2147483647d)]
    public async Task InvalidPollRetryBackoff_IsRejected(double milliseconds)
    {
        await Assert.That(() => new TestService(new TestConsumer(),
            options: new KafkaShareConsumerServiceOptions { PollRetryBackoff = TimeSpan.FromMilliseconds(milliseconds) }))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Success_AcceptsCommitsClosesAndDisposes()
    {
        var consumer = new TestConsumer(Record(0), Record(1));
        int calls = 0;
        await using (var service = new TestService(consumer, (_, _) =>
        {
            calls++;
            return ValueTask.CompletedTask;
        }))
        {
            await RunAsync(service);
        }

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(consumer.Acknowledgements.Select(x => x.Type)).IsEquivalentTo([AcknowledgeType.Accept, AcknowledgeType.Accept]);
        await Assert.That(consumer.Events).IsEquivalentTo(["initialize", "subscribe", "commit", "close", "dispose"]);
    }

    [Test]
    public async Task TerminalRetry_ReleasesFailedRecordAndStopsBeforeNext()
    {
        var consumer = new TestConsumer(Record(0), Record(1));
        var error = new InvalidOperationException("processing failed");
        await using var service = new TestService(consumer, (_, _) => throw error);
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
        await Assert.That(service.FailureContext!.Value.ProcessingException).IsSameReferenceAs(error);
        await Assert.That(service.FailureContext.Value.Result.Offset).IsEqualTo(0);
        await Assert.That(consumer.Delivered).IsEqualTo(1);
    }

    [Test]
    public async Task Discard_RejectsAndContinues()
    {
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer, (record, _) => record.Offset == 0
            ? ValueTask.FromException(new InvalidOperationException()) : ValueTask.CompletedTask)
        {
            Disposition = MessageFailureDisposition.Discard
        };
        await RunAsync(service);
        await Assert.That(consumer.Acknowledgements.Select(x => x.Type)).IsEquivalentTo([AcknowledgeType.Reject, AcknowledgeType.Accept]);
    }

    [Test]
    public async Task DefaultDisposition_ReleasesAndContinues()
    {
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer, (record, _) => record.Offset == 0
            ? ValueTask.FromException(new InvalidOperationException()) : ValueTask.CompletedTask)
        {
            Disposition = null
        };
        await RunAsync(service);
        await Assert.That(consumer.Acknowledgements.Select(x => x.Type)).IsEquivalentTo([AcknowledgeType.Release, AcknowledgeType.Accept]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task Redeliver_ReleasesAndContinues()
    {
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer, (record, _) => record.Offset == 0
            ? ValueTask.FromException(new InvalidOperationException()) : ValueTask.CompletedTask)
        {
            Disposition = MessageFailureDisposition.Redeliver
        };
        await RunAsync(service);
        await Assert.That(consumer.Acknowledgements.Select(x => x.Type)).IsEquivalentTo([AcknowledgeType.Release, AcknowledgeType.Accept]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task RetryPolicy_RetriesSameRecordBeforeAcceptance()
    {
        var consumer = new TestConsumer(Record(0));
        IRetryPolicy retry = Substitute.For<IRetryPolicy>();
        retry.GetNextDelay(1, Arg.Any<Exception>()).Returns(TimeSpan.Zero);
        int calls = 0;
        await using var service = new TestService(consumer, (_, _) => ++calls == 1
            ? ValueTask.FromException(new InvalidOperationException()) : ValueTask.CompletedTask, retryPolicy: retry);
        await RunAsync(service);
        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Accept);
    }

    [Test]
    public async Task ImplicitAcknowledgements_AreRejectedBeforeInitialization()
    {
        var consumer = new TestConsumer { AcknowledgementMode = ShareAcknowledgementMode.Implicit };
        await using var service = new TestService(consumer);
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(consumer.Events).IsEmpty();
    }

    [Test]
    public async Task UnknownAcknowledgementConfiguration_IsRejected()
    {
        IKafkaShareConsumer<string, string> consumer = Substitute.For<IKafkaShareConsumer<string, string>>();
        await using var service = new TestService(consumer);
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await consumer.DidNotReceive().InitializeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task FireAndForgetRouting_IsRejected()
    {
        var consumer = new TestConsumer(Record(0));
        await using var service = new TestService(consumer, deadLetterOptions: new DeadLetterOptions { AwaitDelivery = false });
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(consumer.Events).IsEmpty();
    }

    [Test]
    public async Task DeadLetterRouting_AcceptsOnlyAfterDurableDeliveryAndPreservesTombstone()
    {
        var consumer = new TestConsumer(Record(0)) { RawValue = null };
        var delivered = new TaskCompletionSource<RecordMetadata>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource routing = Signal();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        ProducerMessage<byte[]?, byte[]?>? sent = null;
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent = call.ArgAt<ProducerMessage<byte[]?, byte[]?>>(0);
                routing.SetResult();
                return new(delivered.Task);
            });
        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException("failed"),
            deadLetterOptions: new DeadLetterOptions())
        {
            Producer = producer
        };
        await service.StartAsync(default);
        await routing.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Acknowledgements).IsEmpty();
        delivered.SetResult(default);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(sent!.Topic).IsEqualTo("orders.DLQ");
        await Assert.That(sent.Value).IsNull();
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Accept);
        await producer.Received(1).FlushAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task RoutingFailure_PreservesRecordAndProvidesFailureContext()
    {
        ShareConsumeResult<string, string> record = Record(0);
        var consumer = new TestConsumer(record);
        var routingError = new InvalidOperationException("broker failure");
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<RecordMetadata>(routingError));
        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException("process failure"),
            deadLetterOptions: new DeadLetterOptions())
        {
            Producer = producer
        };
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(service.DeadLetterRoutingFailures).Count().IsEqualTo(1);
        await Assert.That(service.DeadLetterRoutingFailures[0].Exception).IsSameReferenceAs(routingError);
        await Assert.That(service.DeadLetterRoutingFailures[0].Result).IsSameReferenceAs(record);
        await Assert.That(service.RetryTopicRoutingFailures).IsEmpty();
        await Assert.That(service.FailureContext!.Value.RoutingException).IsSameReferenceAs(routingError);
        await Assert.That(service.FailureContext.Value.Stage).IsEqualTo(MessageFailureStage.DeadLetterRouting);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    public async Task RetryTopicRoutingFailure_DefaultDisposition_ReportsFailureAndReleasesRecord()
    {
        ShareConsumeResult<string, string> record = Record(0);
        var consumer = new TestConsumer(record);
        var processingError = new InvalidOperationException("process failure");
        var routingError = new InvalidOperationException("broker failure");
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<RecordMetadata>(routingError));
        // One failure is below MaxFailures, so the record does not qualify for the dead-letter topic.
        await using var service = new TestService(consumer, (_, _) => throw processingError,
            deadLetterOptions: new DeadLetterOptions
            {
                MaxFailures = 3,
                RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] }
            })
        {
            Producer = producer,
            Disposition = null
        };

        await RunAsync(service);

        await producer.Received(1).ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        await Assert.That(service.RetryTopicRoutingFailures).Count().IsEqualTo(1);
        await Assert.That(service.RetryTopicRoutingFailures[0].Exception).IsSameReferenceAs(routingError);
        await Assert.That(service.RetryTopicRoutingFailures[0].Result).IsSameReferenceAs(record);
        await Assert.That(service.DeadLetterRoutingFailures).IsEmpty();
        await Assert.That(service.FailureContext!.Value.Stage).IsEqualTo(MessageFailureStage.RetryTopicRouting);
        await Assert.That(service.FailureContext.Value.RoutingException).IsSameReferenceAs(routingError);
        await Assert.That(service.FailureContext.Value.ProcessingException).IsSameReferenceAs(processingError);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    [Arguments("orders")]
    [Arguments("spoofed")]
    public async Task RetryTopic_RoutesThenExhaustionFallsBackToDeadLetter(string claimedSource)
    {
        Dekaf.Serialization.Headers headers = new Dekaf.Serialization.Headers().Add(RetryTopicHeaders.FailureCountKey, "1")
            .Add(RetryTopicHeaders.SourceTopicKey, claimedSource);
        var consumer = new TestConsumer(Record(0), Record(1, "orders-retry-1s", headers));
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        var topics = new List<string>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                topics.Add(call.ArgAt<ProducerMessage<byte[]?, byte[]?>>(0).Topic!);
                return new(default(RecordMetadata));
            });
        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException(),
            deadLetterOptions: new DeadLetterOptions { RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] } })
        {
            Producer = producer
        };
        await RunAsync(service);
        await Assert.That(topics).IsEquivalentTo(["orders-retry-1s", "orders.DLQ"]);
        await Assert.That(consumer.Subscription).IsEquivalentTo(["orders", "orders-retry-1s"]);
        await Assert.That(consumer.Acknowledgements.All(x => x.Type == AcknowledgeType.Accept)).IsTrue();
    }

    [Test]
    [Arguments("4102444800000", false)]
    [Arguments("9223372036854775807", false)]
    [Arguments("4102444800000", true)]
    public async Task SourceRetryHeaders_DoNotDelayProcessing(string dueTimestamp, bool explicitRetryNamedSource)
    {
        Dekaf.Serialization.Headers headers = new Dekaf.Serialization.Headers().Add(RetryTopicHeaders.DueTimestampMsKey, dueTimestamp);
        TaskCompletionSource processed = Signal();
        var consumer = new TestConsumer(Record(0, explicitRetryNamedSource ? "orders-retry-1s" : "orders", headers));
        await using var service = new TestService(consumer, (_, _) =>
        {
            processed.TrySetResult();
            return ValueTask.CompletedTask;
        }, deadLetterOptions: new DeadLetterOptions
        {
            RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] }
        })
        {
            Producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>(),
            SourceTopics = explicitRetryNamedSource ? ["orders", "orders-retry-1s"] : ["orders"]
        };

        await service.StartAsync(default);
        await processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Accept);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceRetryHeaders_CannotRedirectRoutingOrSkipRetries(bool retryTopicsEnabled)
    {
        Dekaf.Serialization.Headers headers = new Dekaf.Serialization.Headers()
            .Add(RetryTopicHeaders.SourceTopicKey, "spoofed")
            .Add(RetryTopicHeaders.SourcePartitionKey, "99")
            .Add(RetryTopicHeaders.SourceOffsetKey, "999")
            .Add(RetryTopicHeaders.FailureCountKey, "2147483647")
            .Add(RetryTopicHeaders.DelayMsKey, "999999")
            .Add("application", "preserved");
        var consumer = new TestConsumer(Record(7, headers: headers));
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        ProducerMessage<byte[]?, byte[]?>? sent = null;
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                sent = call.ArgAt<ProducerMessage<byte[]?, byte[]?>>(0);
                return new(default(RecordMetadata));
            });
        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException(),
            deadLetterOptions: new DeadLetterOptions
            {
                RetryTopics = retryTopicsEnabled ? new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] } : null
            })
        {
            Producer = producer
        };

        await RunAsync(service);

        await Assert.That(sent!.Topic).IsEqualTo(retryTopicsEnabled ? "orders-retry-1s" : "orders.DLQ");
        string sourceKey = retryTopicsEnabled ? RetryTopicHeaders.SourceTopicKey : DeadLetterHeaders.SourceTopicKey;
        string partitionKey = retryTopicsEnabled ? RetryTopicHeaders.SourcePartitionKey : DeadLetterHeaders.SourcePartitionKey;
        string offsetKey = retryTopicsEnabled ? RetryTopicHeaders.SourceOffsetKey : DeadLetterHeaders.SourceOffsetKey;
        string countKey = retryTopicsEnabled ? RetryTopicHeaders.FailureCountKey : DeadLetterHeaders.FailureCountKey;
        Dekaf.Serialization.Headers sentHeaders = sent.Headers!;
        await Assert.That(sentHeaders.First(h => h.Key == sourceKey).GetValueAsString()).IsEqualTo("orders");
        await Assert.That(sentHeaders.First(h => h.Key == partitionKey).GetValueAsString()).IsEqualTo("0");
        await Assert.That(sentHeaders.First(h => h.Key == offsetKey).GetValueAsString()).IsEqualTo("7");
        await Assert.That(sentHeaders.First(h => h.Key == countKey).GetValueAsString()).IsEqualTo("1");
        await Assert.That(sentHeaders.First(h => h.Key == "application").GetValueAsString()).IsEqualTo("preserved");
        await Assert.That(RetryTopicHeaders.GetSourceTopic(headers)).IsEqualTo("spoofed");
    }

    [Test]
    public async Task CancellationDuringProcessing_ReleasesWithoutAccepting()
    {
        TaskCompletionSource entered = Signal();
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer, async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, options: new KafkaShareConsumerServiceOptions { DrainOnShutdown = false });
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await Assert.That(consumer.Delivered).IsEqualTo(1);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CancellationDuringRouting_ReleasesWithoutAcceptingOrReportingFailure(bool retryTopics)
    {
        TaskCompletionSource entered = Signal();
        var consumer = new TestConsumer(Record(0));
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<RecordMetadata>(WaitForRoutingCancellationAsync(call.ArgAt<CancellationToken>(1))));

        async Task<RecordMetadata> WaitForRoutingCancellationAsync(CancellationToken token)
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return default;
        }

        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException(),
            options: new KafkaShareConsumerServiceOptions { DrainOnShutdown = false },
            deadLetterOptions: retryTopics
                ? new DeadLetterOptions { RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] } }
                : new DeadLetterOptions())
        {
            Producer = producer
        };
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
        await producer.Received(1).ProduceAsync(
            Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
                message != null && message.Topic == (retryTopics ? "orders-retry-1s" : "orders.DLQ")),
            Arg.Any<CancellationToken>());
        await Assert.That(service.RetryTopicRoutingFailures).IsEmpty();
        await Assert.That(service.DeadLetterRoutingFailures).IsEmpty();
    }

    [Test]
    public async Task Drain_FinishesCurrentRecordWithoutPollingAnother()
    {
        TaskCompletionSource entered = Signal();
        TaskCompletionSource finish = Signal();
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer, async (_, token) =>
        {
            entered.SetResult();
            await finish.Task.WaitAsync(token);
        });
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task stop = service.StopAsync(default);
        await Assert.That(stop.IsCompleted).IsFalse();
        finish.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Delivered).IsEqualTo(1);
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Accept);
    }

    [Test]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task Shutdown_FinalAcknowledgementFailureFaultsExecution(bool reportCallback, bool throwFromCommit)
    {
        var failure = new InvalidOperationException("Final acknowledgement failed.");
        var consumer = new TestConsumer(Record(0))
        {
            FinalCommitFailure = failure,
            ReportCommitFailure = reportCallback,
            ThrowCommitFailure = throwFromCommit
        };
        await using var service = new TestService(consumer);
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(consumer.Events.Contains("close")).IsTrue();
        await Assert.That(service.ExecuteTask!.Exception!.InnerException).IsSameReferenceAs(failure);
    }

    [Test]
    public async Task Shutdown_RequestBudgetRemainsActiveUntilCallerDeadline()
    {
        TaskCompletionSource entered = Signal();
        var consumer = new TestConsumer(Record(0));
        await using var service = new TestService(consumer, async (_, token) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        using var shutdown = new CancellationTokenSource();
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task stop = service.StopAsync(shutdown.Token);
        try
        {
            await Assert.That(consumer.RequestCancellationToken.CanBeCanceled).IsTrue();
            await Assert.That(consumer.RequestCancellationToken.IsCancellationRequested).IsFalse();
        }
        finally
        {
            await shutdown.CancelAsync();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.RequestCancellationToken.IsCancellationRequested).IsTrue();
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    public async Task Shutdown_UnconfirmedAcknowledgementCancellationRemainsFailure()
    {
        TaskCompletionSource entered = Signal();
        TaskCompletionSource finish = Signal();
        var consumer = new TestConsumer(Record(0));
        await using var service = new TestService(consumer, async (_, token) =>
        {
            entered.SetResult();
            await finish.Task.WaitAsync(token);
        });
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task stop = service.StopAsync(default);
        consumer.ReportAcknowledgementFailure(new OperationCanceledException("Acknowledgement response unavailable."));
        finish.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ShutdownBudget_CancelsCurrentWorkAndDoesNotRaceDisposal()
    {
        TaskCompletionSource entered = Signal();
        TaskCompletionSource cancelled = Signal();
        TaskCompletionSource finish = Signal();
        var consumer = new TestConsumer(Record(0), Record(1));
        await using var service = new TestService(consumer, async (_, token) =>
        {
            entered.SetResult();
            using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
            await finish.Task;
            token.ThrowIfCancellationRequested();
        }, options: new KafkaShareConsumerServiceOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(50) });
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Task disposal = service.DisposeAsync().AsTask();
        await Assert.That(disposal.IsCompleted).IsFalse();
        await Assert.That(consumer.Events.Contains("dispose")).IsFalse();
        finish.SetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Release);
        await Assert.That(consumer.Events.Last()).IsEqualTo("dispose");
    }

    [Test]
    public async Task LongProcessing_RenewsBeforeAccepting()
    {
        var consumer = new TestConsumer(Record(0));
        await using var service = new TestService(consumer, async (_, token) =>
            await consumer.Renewed.Task.WaitAsync(token),
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await RunAsync(service);
        await Assert.That(consumer.Acknowledgements.First().Type).IsEqualTo(AcknowledgeType.Renew);
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(AcknowledgeType.Accept);
    }

    [Test]
    public async Task RecoverableRenewalFailure_KeepsProcessingAndAccepts()
    {
        // Every commit, including the renewal, fails with a transport error the consumer retries.
        var consumer = new TestConsumer(Record(0))
        {
            CommitFailure = new KafkaException(ErrorCode.NetworkException, "Connection closed by remote peer (EOF)", isRetriable: true),
            CommitFailurePartitions = [0]
        };
        await using var service = new TestService(consumer, async (_, token) =>
            await consumer.Renewed.Task.WaitAsync(token),
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await RunAsync(service);
        await Assert.That(consumer.Acknowledgements.First().Type).IsEqualTo(AcknowledgeType.Renew);
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(AcknowledgeType.Accept);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
        await Assert.That(service.Errors).IsEmpty();
    }

    [Test]
    public async Task RenewalFailure_CancelsProcessingAndReleases()
    {
        var consumer = new TestConsumer(Record(0)) { FailCommit = true };
        await using var service = new TestService(consumer, async (_, token) =>
            await Task.Delay(Timeout.InfiniteTimeSpan, token),
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(consumer.Acknowledgements.Any(x => x.Type == AcknowledgeType.Accept)).IsFalse();
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    public async Task AsyncDisposal_WaitsForConsumerCleanupAndRunsOnce()
    {
        var consumer = new TestConsumer { DisposalGate = Signal() };
        var service = new TestService(consumer);
        await RunAsync(service);
        Task first = service.DisposeAsync().AsTask();
        Task second = service.DisposeAsync().AsTask();
        await Assert.That(first.IsCompleted).IsFalse();
        await Assert.That(second.IsCompleted).IsFalse();
        consumer.DisposalGate.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Events.Count(x => x == "dispose")).IsEqualTo(1);
    }

    [Test]
    public async Task ExpiredAcquisition_IsAbandonedBeforeProcessingAndServiceContinues()
    {
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            AcquisitionTimestamp = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency * 2,
            AcquisitionLockTimeoutMs = 100
        };
        bool processed = false;
        await using var service = new TestService(consumer, (_, _) =>
        {
            processed = true;
            return ValueTask.CompletedTask;
        });
        await RunAsync(service);
        await Assert.That(processed).IsFalse();
        // Any acknowledgement would be rejected by the broker, which already redelivers the records.
        await Assert.That(consumer.Acknowledgements).IsEmpty();
        await Assert.That(consumer.Abandoned).IsEquivalentTo([0L, 1L]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task AcquisitionExpiringDuringProcessing_IsAbandonedAndServiceContinues()
    {
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "acquisition expired");
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            AcquisitionLockTimeoutMs = 100,
            CommitFailure = stale
        };
        await using var service = new TestService(consumer, async (record, token) =>
        {
            if (record.Offset == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            }
        }, options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await RunAsync(service);
        await Assert.That(consumer.Abandoned).IsEquivalentTo([0L]);
        await Assert.That(consumer.Acknowledgements.Where(x => x.Type != AcknowledgeType.Renew).Select(x => (x.Record.Offset, x.Type)))
            .IsEquivalentTo([(1L, AcknowledgeType.Accept)]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task AcquisitionExpiringBeforeProcessingFails_SkipsRetriesAndRouting()
    {
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "acquisition expired");
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            AcquisitionLockTimeoutMs = 100,
            CommitFailure = stale
        };
        IRetryPolicy retry = Substitute.For<IRetryPolicy>();
        retry.GetNextDelay(Arg.Any<int>(), Arg.Any<Exception>()).Returns(TimeSpan.Zero);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        int calls = 0;
        await using var service = new TestService(consumer, async (record, token) =>
        {
            if (record.Offset != 0)
            {
                return;
            }

            calls++;
            await Task.Delay(TimeSpan.FromMilliseconds(500), token);
            throw new InvalidOperationException("failed after the lock lapsed");
        }, options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) },
            retryPolicy: retry, deadLetterOptions: new DeadLetterOptions())
        {
            Producer = producer
        };
        await RunAsync(service);
        // The broker already redelivers the record: no in-place retry, no routed copy, no disposition.
        await Assert.That(calls).IsEqualTo(1);
        await producer.DidNotReceive().ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        await Assert.That(service.FailureContext).IsNull();
        await Assert.That(consumer.Abandoned).IsEquivalentTo([0L]);
        await Assert.That(consumer.Acknowledgements.Where(x => x.Type != AcknowledgeType.Renew).Select(x => (x.Record.Offset, x.Type)))
            .IsEquivalentTo([(1L, AcknowledgeType.Accept)]);
    }

    [Test]
    public async Task StaleRenewalBeforeLocalDeadline_SkipsRetriesRoutingAndAcknowledgement()
    {
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "acquisition expired");
        var consumer = new TestConsumer(Record(0), Record(1)) { CommitFailure = stale, CommitFailurePartitions = [0] };
        IRetryPolicy retry = Substitute.For<IRetryPolicy>();
        retry.GetNextDelay(Arg.Any<int>(), Arg.Any<Exception>()).Returns(TimeSpan.Zero);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        int calls = 0;
        await using var service = new TestService(consumer, async (record, token) =>
        {
            if (record.Offset != 0)
            {
                return;
            }

            calls++;
            // The 30 second local deadline is far away; only the broker's rejection marks the lock lost.
            await consumer.Renewed.Task.WaitAsync(token);
            await Task.Delay(TimeSpan.FromMilliseconds(50), token);
            throw new InvalidOperationException("failed after the broker rejected the renewal");
        }, options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) },
            retryPolicy: retry, deadLetterOptions: new DeadLetterOptions())
        {
            Producer = producer
        };
        await RunAsync(service);
        await Assert.That(calls).IsEqualTo(1);
        await producer.DidNotReceive().ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        await Assert.That(service.FailureContext).IsNull();
        await Assert.That(consumer.Abandoned).IsEquivalentTo([0L]);
        await Assert.That(consumer.Acknowledgements.Where(x => x.Type != AcknowledgeType.Renew).Select(x => (x.Record.Offset, x.Type)))
            .IsEquivalentTo([(1L, AcknowledgeType.Accept)]);
    }

    [Test]
    public async Task AcquisitionLostDuringRetryTopicRouting_DoesNotStartDeadLetterRouting()
    {
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "acquisition expired");
        var consumer = new TestConsumer(Record(0)) { CommitFailure = stale, CommitFailurePartitions = [0] };
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        var topics = new List<string>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                topics.Add(call.ArgAt<ProducerMessage<byte[]?, byte[]?>>(0).Topic!);
                return new ValueTask<RecordMetadata>(FailAfterRenewalAsync());
            });

        async Task<RecordMetadata> FailAfterRenewalAsync()
        {
            // The renewal during this write is rejected, so the broker is redelivering the record.
            await consumer.Renewed.Task;
            await Task.Delay(50);
            throw new InvalidOperationException("retry topic unavailable");
        }

        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException("failed"),
            options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) },
            deadLetterOptions: new DeadLetterOptions { RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] } })
        {
            Producer = producer
        };
        await RunAsync(service);
        await Assert.That(topics).IsEquivalentTo(["orders-retry-1s"]);
        await Assert.That(service.FailureContext).IsNull();
        await Assert.That(consumer.Abandoned).IsEquivalentTo([0L]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task StaleCommitForAnotherPartition_DoesNotLoseCurrentAcquisition()
    {
        // The renewal commit flushes another partition's rejected acknowledgements while this
        // record's renewal succeeds: the record keeps its lock and is accepted.
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "another partition expired");
        var consumer = new TestConsumer(Record(0), Record(1))
        {
            CommitFailure = stale,
            CommitFailurePartitions = [5],
            CommitSuccessPartitions = [0]
        };
        await using var service = new TestService(consumer, async (record, token) =>
        {
            if (record.Offset == 0)
            {
                await consumer.Renewed.Task.WaitAsync(token);
                await Task.Delay(TimeSpan.FromMilliseconds(50), token);
            }
        }, options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await RunAsync(service);
        await Assert.That(consumer.Abandoned).IsEmpty();
        await Assert.That(consumer.Acknowledgements.Where(x => x.Type != AcknowledgeType.Renew).Select(x => (x.Record.Offset, x.Type)))
            .IsEquivalentTo([(0L, AcknowledgeType.Accept), (1L, AcknowledgeType.Accept)]);
    }

    [Test]
    public async Task DecoratedConsumer_LapsedRenewedAcquisition_IsReleasedToClearReplayState()
    {
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "acquisition expired");
        var inner = new TestConsumer(Record(0), Record(1)) { CommitFailure = stale };
        await using var service = new TestService(new DecoratedConsumer(inner), async (record, token) =>
        {
            if (record.Offset == 0)
            {
                await inner.Renewed.Task.WaitAsync(token);
                await Task.Delay(TimeSpan.FromMilliseconds(50), token);
            }
        }, options: new KafkaShareConsumerServiceOptions { RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await RunAsync(service);
        // A decorator cannot forward abandonment, so the renewed record gets a terminal Release.
        await Assert.That(inner.Abandoned).IsEmpty();
        await Assert.That(inner.Acknowledgements.Where(x => x.Type != AcknowledgeType.Renew).Select(x => (x.Record.Offset, x.Type)))
            .IsEquivalentTo([(0L, AcknowledgeType.Release), (1L, AcknowledgeType.Accept)]);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task StaleAcquisitionAcknowledgementFailure_DoesNotStopService()
    {
        var stale = new KafkaException(ErrorCode.InvalidRecordState, "acquisition expired");
        var consumer = new TestConsumer(Record(0))
        {
            InlineFailure = stale,
            FinalCommitFailure = new KafkaException("CommitAsync partially failed", stale),
            ReportCommitFailure = true,
            ThrowCommitFailure = true
        };
        bool processed = false;
        await using var service = new TestService(consumer, (_, _) =>
        {
            processed = true;
            return ValueTask.CompletedTask;
        });
        await RunAsync(service);
        await Assert.That(processed).IsTrue();
        await Assert.That(consumer.Acknowledgements.Single().Type).IsEqualTo(AcknowledgeType.Accept);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
        await Assert.That(service.Errors).IsEmpty();
    }

    [Test]
    public async Task InlineAcknowledgementFailure_StopsBeforeProcessingNewRecords()
    {
        var consumer = new TestConsumer(Record(0)) { InlineFailure = new InvalidOperationException("inline acknowledgement failed") };
        bool processed = false;
        await using var service = new TestService(consumer, (_, _) =>
        {
            processed = true;
            return ValueTask.CompletedTask;
        });
        await Assert.That(async () => await RunAsync(service)).Throws<InvalidOperationException>();
        await Assert.That(processed).IsFalse();
        await Assert.That(consumer.Acknowledgements.Any(x => x.Type == AcknowledgeType.Accept)).IsFalse();
    }

    [Test]
    public async Task RetryTopicDelay_RenewsAndReleasesOnCancellationWithoutProcessingEarly()
    {
        Dekaf.Serialization.Headers headers = new Dekaf.Serialization.Headers().Add(RetryTopicHeaders.DueTimestampMsKey,
            DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var consumer = new TestConsumer(Record(0, "orders-retry-1s", headers));
        bool processed = false;
        await using var service = new TestService(consumer, (_, _) =>
        {
            processed = true;
            return ValueTask.CompletedTask;
        },
            options: new KafkaShareConsumerServiceOptions { DrainOnShutdown = false, RenewalInterval = TimeSpan.FromMilliseconds(5) },
            deadLetterOptions: new DeadLetterOptions { RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] } })
        {
            Producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>()
        };
        await service.StartAsync(default);
        await consumer.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await Assert.That(processed).IsFalse();
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    public async Task RetryDelay_RenewsAndCancelsWithoutAcceptance()
    {
        var consumer = new TestConsumer(Record(0));
        IRetryPolicy policy = Substitute.For<IRetryPolicy>();
        policy.GetNextDelay(Arg.Any<int>(), Arg.Any<Exception>()).Returns(TimeSpan.FromHours(1));
        await using var service = new TestService(consumer, (_, _) => throw new InvalidOperationException(), retryPolicy: policy,
            options: new KafkaShareConsumerServiceOptions { DrainOnShutdown = false, RenewalInterval = TimeSpan.FromMilliseconds(5) });
        await service.StartAsync(default);
        await consumer.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default);
        await Assert.That(consumer.Acknowledgements.Any(x => x.Type == AcknowledgeType.Accept)).IsFalse();
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(AcknowledgeType.Release);
    }

    [Test]
    public async Task ProducerDisposalFailure_DoesNotSkipConsumerDisposal()
    {
        var consumer = new TestConsumer();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.DisposeAsync().Returns(ValueTask.FromException(new InvalidOperationException("dispose failed")));
        var service = new TestService(consumer, deadLetterOptions: new DeadLetterOptions()) { Producer = producer };
        await RunAsync(service);
        await service.DisposeAsync();
        await producer.Received(1).DisposeAsync();
        await Assert.That(consumer.Events.Last()).IsEqualTo("dispose");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SingleUseValueTask_IsRegisteredAndConsumedOnce(bool cancel)
    {
        var consumer = new TestConsumer(Record(0));
        var pending = new PendingProcessing();
        await using var service = new TestService(consumer, (_, _) => pending.Operation,
            options: new KafkaShareConsumerServiceOptions
            {
                DrainOnShutdown = !cancel,
                ShutdownTimeout = TimeSpan.FromMilliseconds(50),
                RenewalInterval = TimeSpan.FromMilliseconds(5)
            });
        await service.StartAsync(default);
        await pending.Registered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (cancel)
        {
            await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await consumer.Renewed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        pending.Complete();
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(pending.Registrations).IsEqualTo(1);
        await Assert.That(pending.Consumptions).IsEqualTo(1);
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(cancel ? AcknowledgeType.Release : AcknowledgeType.Accept);
    }

    [Test]
    public async Task ThrowingApplicationCancellationCallback_DoesNotPreventCleanup()
    {
        TaskCompletionSource entered = Signal();
        var consumer = new TestConsumer(Record(0));
        await using var service = new TestService(consumer, async (_, token) =>
        {
            using CancellationTokenRegistration registration = token.Register(static () => throw new InvalidOperationException("callback failed"));
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }, options: new KafkaShareConsumerServiceOptions { DrainOnShutdown = false });
        await service.StartAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(consumer.Acknowledgements.Last().Type).IsEqualTo(AcknowledgeType.Release);
        await Assert.That(consumer.Events.Contains("close")).IsTrue();
    }

    private sealed class PendingProcessing : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _source;
        internal readonly TaskCompletionSource Registered = Signal();
        internal int Registrations;
        internal int Consumptions;
        internal ValueTask Operation => new(this, _source.Version);
        internal void Complete()
        {
            _source.SetResult(true);
        }
        public void GetResult(short token)
        {
            Consumptions++;
            _source.GetResult(token);
        }
        public ValueTaskSourceStatus GetStatus(short token)
        {
            return _source.GetStatus(token);
        }
        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        {
            if (++Registrations != 1)
            {
                throw new InvalidOperationException("A second ValueTask continuation was registered.");
            }

            _source.OnCompleted(continuation, state, token, flags);
            Registered.TrySetResult();
        }
    }

    private static async Task RunAsync(TestService service)
    {
        await service.StartAsync(default);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
    }

    internal static TaskCompletionSource Signal()
    {
        return new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    internal static ShareConsumeResult<string, string> Record(long offset, string topic = "orders",
        IReadOnlyList<Dekaf.Serialization.Header>? headers = null)
    {
        return new()
        {
            Topic = topic,
            Partition = 0,
            Offset = offset,
            Key = "key",
            Value = "value",
            DeliveryCount = 1,
            Headers = headers ?? []
        };
    }

    internal sealed class TestConsumer(params ShareConsumeResult<string, string>[] records) :
        IKafkaShareConsumer<string, string>, IShareConsumerConfiguration, IRawShareRecordAccessor, IHostedShareConsumer
    {
        public readonly List<string> Events = [];
        public readonly List<(ShareConsumeResult<string, string> Record, AcknowledgeType Type)> Acknowledgements = [];
        public readonly List<long> Abandoned = [];
        public readonly TaskCompletionSource Renewed = Signal();
        public TaskCompletionSource? DisposalGate
        {
            get; init;
        }
        public ShareAcknowledgementMode AcknowledgementMode
        {
            get; init;
        } = ShareAcknowledgementMode.Explicit;
        public bool FailCommit
        {
            get; init;
        }
        public Exception? CommitFailure
        {
            get; init;
        }
        // Reports CommitFailure for these partitions through the acknowledgement observer, as the
        // built-in consumer does before CommitAsync throws; other partitions report success.
        public int[]? CommitFailurePartitions
        {
            get; init;
        }
        public int[] CommitSuccessPartitions
        {
            get; init;
        } = [];
        public Exception? FinalCommitFailure
        {
            get; init;
        }
        public bool ReportCommitFailure
        {
            get; init;
        }
        public bool ThrowCommitFailure
        {
            get; init;
        }
        public byte[]? RawValue
        {
            get; init;
        } = [1, 2, 3];
        public Exception? PollFailure
        {
            get; init;
        }
        public int FailPollAfterRecords
        {
            get; init;
        }
        // Thrown instead of delivering the record at the offset, as the built-in consumer does.
        public Dictionary<long, RecordDeserializationException> Undeserializable
        {
            get; init;
        } = [];
        public int PollAttempts
        {
            get; private set;
        }
        public int DisposedPolls
        {
            get; private set;
        }
        public int Delivered
        {
            get; private set;
        }
        public StringSet Subscription
        {
            get; private set;
        } = new HashSet<string>();
        public PartitionSet Assignment => new HashSet<TopicPartition>();
        public string? MemberId => "test-member";
        public int? AcquisitionLockTimeoutMs
        {
            get; init;
        } = 30_000;
        public long? AcquisitionTimestamp
        {
            get; init;
        }
        public long AcquisitionStartedTimestamp => AcquisitionTimestamp ?? System.Diagnostics.Stopwatch.GetTimestamp();
        public Exception? InlineFailure
        {
            get; init;
        }
        private ShareAcknowledgementCommitCallback? _observer;
        public CancellationToken RequestCancellationToken
        {
            get; private set;
        }
        public void ObserveAcknowledgements(ShareAcknowledgementCommitCallback observer)
        {
            ObserveAcknowledgements(observer, default);
        }
        public void ObserveAcknowledgements(ShareAcknowledgementCommitCallback observer,
            CancellationToken requestCancellationToken)
        {
            _observer = observer;
            RequestCancellationToken = requestCancellationToken;
        }
        internal void ReportAcknowledgementFailure(Exception exception)
        {
            _observer?.Invoke([new ShareAcknowledgementCommitResult(new TopicPartition("orders", 0), default, exception)]);
        }
        public Queue<Exception> InitializeFailures
        {
            get; init;
        } = new();
        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("initialize");
            return InitializeFailures.TryDequeue(out Exception? failure) ? ValueTask.FromException(failure) : ValueTask.CompletedTask;
        }
        public IKafkaShareConsumer<string, string> Subscribe(params string[] topics)
        {
            Subscription = topics.ToHashSet();
            Events.Add("subscribe");
            return this;
        }
        public IKafkaShareConsumer<string, string> Unsubscribe()
        {
            return this;
        }
        public async IAsyncEnumerable<ShareConsumeResult<string, string>> PollAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            PollAttempts++;
            try
            {
                await Task.CompletedTask;
                if (InlineFailure is not null)
                {
                    _observer?.Invoke([new ShareAcknowledgementCommitResult(new TopicPartition("orders", 0), default, InlineFailure)]);
                }

                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (PollAttempts == 1 && Delivered == FailPollAfterRecords && PollFailure is not null)
                    {
                        throw PollFailure;
                    }

                    if (Delivered == records.Length)
                    {
                        yield break;
                    }

                    ShareConsumeResult<string, string> next = records[Delivered++];
                    if (Undeserializable.TryGetValue(next.Offset, out RecordDeserializationException? failure))
                    {
                        throw failure;
                    }

                    yield return next;
                }
            }
            finally
            {
                DisposedPolls++;
            }
        }

        public void Acknowledge(ShareConsumeResult<string, string> record, AcknowledgeType type = AcknowledgeType.Accept)
        {
            Acknowledgements.Add((record, type));
            if (type == AcknowledgeType.Renew)
            {
                Renewed.TrySetResult();
            }
        }
        public void AbandonAcquisition(TopicPartition partition, long offset, Dekaf.Metadata.TopicInfo? acquisitionTopic)
        {
            Abandoned.Add(offset);
        }
        public ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("commit");
            if (FinalCommitFailure is { } failure)
            {
                if (ReportCommitFailure)
                {
                    ReportAcknowledgementFailure(failure);
                }

                if (ThrowCommitFailure)
                {
                    return ValueTask.FromException(failure);
                }
            }

            if (CommitFailure is not null)
            {
                if (CommitFailurePartitions is { } failed)
                {
                    var results = new List<ShareAcknowledgementCommitResult>();
                    foreach (int partition in failed)
                    {
                        results.Add(new ShareAcknowledgementCommitResult(new TopicPartition("orders", partition), default, CommitFailure));
                    }

                    foreach (int partition in CommitSuccessPartitions)
                    {
                        results.Add(new ShareAcknowledgementCommitResult(new TopicPartition("orders", partition), default, null));
                    }

                    _observer?.Invoke(results.ToArray());
                }

                return ValueTask.FromException(CommitFailure);
            }

            return FailCommit ? ValueTask.FromException(new InvalidOperationException("acknowledgement failed")) : ValueTask.CompletedTask;
        }
        public ValueTask CloseAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("close");
            return ValueTask.CompletedTask;
        }
        public async ValueTask DisposeAsync()
        {
            Events.Add("dispose");
            if (DisposalGate is not null)
            {
                await DisposalGate.Task;
            }
        }
        public void EnableRawRecordTracking()
        {
        }
        public bool TryGetRawRecord(TopicPartitionOffset record, out byte[]? key, out byte[]? value)
        {
            key = [];
            value = RawValue;
            return true;
        }
    }

    // Exposes only public capabilities, like an application decorator outside the Dekaf assembly.
    private sealed class DecoratedConsumer(TestConsumer inner) : IKafkaShareConsumer<string, string>, IShareConsumerConfiguration
    {
        public ShareAcknowledgementMode AcknowledgementMode => inner.AcknowledgementMode;
        public StringSet Subscription => inner.Subscription;
        public PartitionSet Assignment => inner.Assignment;
        public string? MemberId => inner.MemberId;
        public int? AcquisitionLockTimeoutMs => inner.AcquisitionLockTimeoutMs;
        public ValueTask InitializeAsync(CancellationToken cancellationToken = default)
        {
            return inner.InitializeAsync(cancellationToken);
        }
        public IKafkaShareConsumer<string, string> Subscribe(params string[] topics)
        {
            inner.Subscribe(topics);
            return this;
        }
        public IKafkaShareConsumer<string, string> Unsubscribe()
        {
            inner.Unsubscribe();
            return this;
        }
        public IAsyncEnumerable<ShareConsumeResult<string, string>> PollAsync(CancellationToken cancellationToken = default)
        {
            return inner.PollAsync(cancellationToken);
        }
        public void Acknowledge(ShareConsumeResult<string, string> record, AcknowledgeType type = AcknowledgeType.Accept)
        {
            inner.Acknowledge(record, type);
        }
        public ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            return inner.CommitAsync(cancellationToken);
        }
        public ValueTask CloseAsync(CancellationToken cancellationToken = default)
        {
            return inner.CloseAsync(cancellationToken);
        }
        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }

    internal sealed class TestService(
        IKafkaShareConsumer<string, string> consumer,
        Func<ShareConsumeResult<string, string>, CancellationToken, ValueTask>? process = null,
        KafkaShareConsumerServiceOptions? options = null, IRetryPolicy? retryPolicy = null,
        DeadLetterOptions? deadLetterOptions = null, ILogger? logger = null) : KafkaShareConsumerService<string, string>(consumer,
            logger ?? NullLogger.Instance, deadLetterOptions, retryPolicy, options)
    {
        /// <summary>Also runs the default <see cref="OnErrorAsync"/>, which logs.</summary>
        public bool CallBaseOnError
        {
            get; init;
        }
        public MessageFailureDisposition? Disposition
        {
            get; init;
        } = MessageFailureDisposition.Retry;
        public ShareMessageFailureContext<string, string>? FailureContext
        {
            get; private set;
        }
        public List<(Exception Exception, ShareConsumeResult<string, string> Result)> RetryTopicRoutingFailures
        {
            get;
        } = [];
        public List<(Exception Exception, ShareConsumeResult<string, string> Result)> DeadLetterRoutingFailures
        {
            get;
        } = [];
        public List<Exception> Errors
        {
            get;
        } = [];
        public List<ShareConsumeResult<string, string>?> ErrorResults
        {
            get;
        } = [];
        public TaskCompletionSource ErrorObserved
        {
            get;
        } = Signal();
        protected override ValueTask OnErrorAsync(Exception exception, ShareConsumeResult<string, string>? result, CancellationToken token)
        {
            Errors.Add(exception);
            ErrorResults.Add(result);
            ErrorObserved.TrySetResult();
            return CallBaseOnError ? base.OnErrorAsync(exception, result, token) : ValueTask.CompletedTask;
        }
        public IKafkaProducer<byte[]?, byte[]?>? Producer
        {
            get; init;
        }
        public string[] SourceTopics
        {
            get; init;
        } = ["orders"];
        protected override IEnumerable<string> Topics => SourceTopics;
        protected override ValueTask ProcessAsync(ShareConsumeResult<string, string> result, CancellationToken token)
        {
            return process?.Invoke(result, token) ?? ValueTask.CompletedTask;
        }
        protected override ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(ShareMessageFailureContext<string, string> context, CancellationToken token)
        {
            FailureContext = context;
            return Disposition is { } disposition ? new(disposition) : base.GetFailureDispositionAsync(context, token);
        }
        protected override ValueTask OnRetryTopicRoutingFailedAsync(Exception exception, ShareConsumeResult<string, string> result, CancellationToken token)
        {
            RetryTopicRoutingFailures.Add((exception, result));
            return ValueTask.CompletedTask;
        }
        protected override ValueTask OnDeadLetterRoutingFailedAsync(Exception exception, ShareConsumeResult<string, string> result, CancellationToken token)
        {
            DeadLetterRoutingFailures.Add((exception, result));
            return ValueTask.CompletedTask;
        }
        protected override IKafkaProducer<byte[]?, byte[]?> CreateDeadLetterProducer()
        {
            return Producer!;
        }
    }
}
