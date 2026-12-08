using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.SchemaRegistry;
using Dekaf.Serialization;
using Dekaf.Tests.Unit.SchemaRegistry;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Dekaf.Tests.Unit.Hosting;

/// <summary>Records that the consumer cannot deserialize, so they never reach ProcessAsync.</summary>
public sealed partial class KafkaConsumerServiceTests
{
    private static readonly byte[] s_malformedKey = [1, 2];
    private static readonly byte[] s_malformedValue = [0, 128, 255];
    private static readonly long[] s_offsetPastRecord = [43];

    [Test]
    public async Task UndeserializableRecord_RoutedAtFirstFailure_ServiceContinuesPastIt()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(CreateMalformed(41), CreateResult("orders", 0, 42));
        ProducerMessage<byte[]?, byte[]?>? sent = null;
        IKafkaProducer<byte[]?, byte[]?> producer = CreateRoutingProducer();
        await producer.ProduceAsync(
            Arg.Do<ProducerMessage<byte[]?, byte[]?>>(message => sent = message), Arg.Any<CancellationToken>());
        producer.ClearReceivedCalls();
        IDeadLetterPolicy<string, string> policy = Substitute.For<IDeadLetterPolicy<string, string>>();
        policy.GetDeadLetterTopic("orders").Returns("poison");
        // Neither the failure threshold, the retry topic nor the policy's decision applies.
        await using var service = new UndeserializableService(consumer, new DeadLetterOptions
        {
            MaxFailures = 5,
            RetryTopics = new RetryTopicOptions { Delays = [TimeSpan.FromSeconds(1)] }
        }, policy);
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        await service.Processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        await producer.Received(1).ProduceAsync(
            Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        await Assert.That(sent!.Topic).IsEqualTo("poison");
        await Assert.That(sent.Key!.SequenceEqual(s_malformedKey)).IsTrue();
        await Assert.That(sent.Value!.SequenceEqual(s_malformedValue)).IsTrue();
        await Assert.That(sent.Headers!.GetFirstAsString("trace-id")).IsEqualTo("abc");
        await Assert.That(sent.Headers!.GetFirstAsString(DeadLetterHeaders.SourceOffsetKey)).IsEqualTo("41");
        await Assert.That(sent.Headers!.GetFirstAsString(DeadLetterHeaders.FailureCountKey)).IsEqualTo("1");
        policy.DidNotReceive().ShouldDeadLetter(
            Arg.Any<ConsumeResult<string, string>>(), Arg.Any<Exception>(), Arg.Any<int>());
        consumer.Positions.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 42));
        await Assert.That(service.Errors.Count).IsEqualTo(1);
        await Assert.That(service.Errors[0].Exception).IsTypeOf<RecordDeserializationException>();
        await Assert.That(service.Errors[0].HasResult).IsFalse();
    }

    [Test]
    [Arguments(MessageFailureDisposition.Redeliver)]
    [Arguments(MessageFailureDisposition.Discard)]
    [Arguments(MessageFailureDisposition.Retry)]
    public async Task UndeserializableRecord_DeadLetterWriteFails_SkippedOnlyWhenDiscarded(
        MessageFailureDisposition disposition)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(CreateMalformed(41), CreateResult("orders", 1, 7));
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        // Transient: with Retry, the service must not restart its loop past the failed record.
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException("dead-letter write"));
        await using var service = new UndeserializableService(consumer, new DeadLetterOptions())
        {
            Disposition = disposition
        };
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        if (disposition == MessageFailureDisposition.Retry)
        {
            await Assert.That(async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)))
                .Throws<TimeoutException>();
        }
        else
        {
            await service.Processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        await service.StopAsync(CancellationToken.None);

        await Assert.That(service.Contexts.Count).IsEqualTo(1);
        await Assert.That(service.Contexts[0].Stage).IsEqualTo(MessageFailureStage.DeadLetterRouting);
        await Assert.That(service.Contexts[0].Result.Offset).IsEqualTo(41L);
        await Assert.That(service.Contexts[0].ProcessingException).IsTypeOf<RecordDeserializationException>();
        consumer.Positions.Received(disposition == MessageFailureDisposition.Discard ? 1 : 0)
            .Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 42));
        consumer.Positions.Received(disposition == MessageFailureDisposition.Redeliver ? 1 : 0)
            .Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 41));
        consumer.Partitions.Received(disposition == MessageFailureDisposition.Redeliver ? 1 : 0)
            .Pause(Arg.Is<TopicPartition[]>(partitions => partitions[0] == new TopicPartition("orders", 0)));
    }

    [Test]
    public async Task UndeserializableRecord_WithoutDeadLetterQueue_FaultsService()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(CreateMalformed(41), CreateResult("orders", 0, 42));
        await using var service = new UndeserializableService(consumer, deadLetterOptions: null);

        await service.StartAsync(CancellationToken.None);
        await Assert.That(async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<RecordDeserializationException>();

        consumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
    }

    [Test]
    [Arguments("401")]
    [Arguments("403")]
    [Arguments("404")]
    [Arguments("token rejected")]
    [Arguments("token html")]
    [Arguments("rule handler missing")]
    [Arguments("rule action missing")]
    public async Task UndeserializableRecord_DependencyFailureNeedsOperator_FaultsServiceWithoutRouting(string failure)
    {
        Exception cause = failure switch
        {
            "rule handler missing" => SchemaRegistryRuleFailureTests.FailMissingHandler(),
            "rule action missing" => SchemaRegistryRuleFailureTests.FailMissingAction(),
            "token rejected" or "token html" =>
                await SchemaRegistryTokenFailureTests.GetFailureAsync(failure["token ".Length..]),
            _ => new SchemaRegistryException(int.Parse(failure, CultureInfo.InvariantCulture), "refused")
        };

        // Wrong credentials or a wrong URL would otherwise move every readable record to the dead-letter topic.
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(
            CreateMalformed(41, cause), CreateResult("orders", 0, 42));
        IKafkaProducer<byte[]?, byte[]?> producer = CreateRoutingProducer();
        await using var service = new UndeserializableService(consumer, new DeadLetterOptions(), options: s_fastRestartOptions);
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        await Assert.That(async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<RecordDeserializationException>();

        consumer.Received(1).ConsumeAsync(Arg.Any<CancellationToken>());
        await producer.DidNotReceive().ProduceAsync(
            Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        consumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
    }

    [Test]
    [Arguments(HttpStatusCode.ServiceUnavailable, true)]
    [Arguments(HttpStatusCode.Forbidden, false)]
    // No KMS provider is registered, so there is no response.
    [Arguments(null, false)]
    public async Task KmsFailure_IsNotDeadLettered_AndTemporaryOneIsReadAgain(HttpStatusCode? status, bool temporary)
    {
        Exception cause = status is { } response
            ? await SchemaRegistryKmsFailureTests.FailAwsUnwrapAsync(response)
            : await SchemaRegistryKmsFailureTests.FailMissingProviderAsync();
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(
            CreateMalformed(41, cause), CreateResult("orders", 0, 41));
        IKafkaProducer<byte[]?, byte[]?> producer = CreateRoutingProducer();
        await using var service = new UndeserializableService(consumer, new DeadLetterOptions(), options: s_fastRestartOptions);
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        if (temporary)
        {
            await service.Processed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        else
        {
            await Assert.That(async () => await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10)))
                .Throws<RecordDeserializationException>();
        }

        consumer.Received(temporary ? 2 : 1).ConsumeAsync(Arg.Any<CancellationToken>());
        consumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        await producer.DidNotReceive().ProduceAsync(
            Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        if (temporary)
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task TransientDependencyFailure_RecordIsReadAgain_NotSkippedCommittedOrRouted(
        [Matrix("unavailable", "refused", "timeout", "token unavailable")] string failure, [Matrix(true, false)] bool deadLetterQueue)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(
            failure == "token unavailable"
                ? CreateMalformed(41, await SchemaRegistryTokenFailureTests.GetFailureAsync("unavailable"))
                : CreateTransientReadFailure(failure),
            CreateResult("orders", 0, 41));
        IKafkaProducer<byte[]?, byte[]?> producer = CreateRoutingProducer();
        await using var service = new UndeserializableService(
            consumer, deadLetterQueue ? new DeadLetterOptions() : null, options: s_fastRestartOptions);
        if (deadLetterQueue)
        {
            SetDlqProducer(service, producer);
        }

        await service.StartAsync(CancellationToken.None);
        await service.Processed.Task.WaitAsync(TimeSpan.FromSeconds(10));

        consumer.Received(2).ConsumeAsync(Arg.Any<CancellationToken>());
        consumer.Received(1).Subscribe(Arg.Any<string[]>());
        consumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
        await producer.DidNotReceive().ProduceAsync(
            Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        await service.StopAsync(CancellationToken.None);
        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    [Arguments("unavailable")]
    [Arguments("refused")]
    [Arguments("timeout")]
    public async Task TransientDependencyFailure_ThrownByProcessing_FaultsWithoutRestart(string failure)
    {
        // The delivered record failed: a new stream would prove it processed and let it be committed.
        Exception exception = CreateTransientReadFailure(failure);
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(call =>
            YieldOneThenWait(CreateResult("orders", 0, 41), call.ArgAt<CancellationToken>(0)));
        await using var service = new UndeserializableService(consumer, deadLetterOptions: null, options: s_fastRestartOptions)
        {
            Disposition = MessageFailureDisposition.Retry,
            ProcessingFailure = exception
        };

        await service.StartAsync(CancellationToken.None);
        Exception? thrown = null;
        try
        {
            await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception caught)
        {
            thrown = caught;
        }

        await Assert.That(thrown).IsSameReferenceAs(exception);
        consumer.Received(1).ConsumeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TransientDependencyFailure_StopDuringWait_CompletesWithoutFault()
    {
        // The default test options wait for an hour.
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            failed.TrySetResult();
            return FailReading(CreateTransientReadFailure("unavailable"));
        });
        await using var service = new UndeserializableService(consumer, deadLetterOptions: null);

        await service.StartAsync(CancellationToken.None);
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(service.ExecuteTask!.IsCompletedSuccessfully).IsTrue();
        await Assert.That(service.Processed.Task.IsCompleted).IsFalse();
        consumer.Received(1).ConsumeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UndeserializableRecord_ShutdownCancelsDeadLetterWrite_RecordIsNotSkippedOrCommitted()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerReading(CreateMalformed(41), CreateResult("orders", 0, 42));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<RecordMetadata>(
                BlockUntilCancelledAsync(started, call.ArgAt<CancellationToken>(1))));
        await using var service = new UndeserializableService(consumer, new DeadLetterOptions());
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        consumer.Positions.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
        await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UndeserializableRecord_DuringShutdownDrain_RoutedAndDrainContinues()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        // A service stopped before it initialized has nothing to drain.
        var consuming = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            consuming.TrySetResult();
            return WaitForCancellation(call.ArgAt<CancellationToken>(0));
        });
        int reads = 0;
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++reads switch
            {
                1 => throw CreateMalformed(41),
                2 => new ValueTask<ConsumeResult<string, string>?>(CreateResult("orders", 0, 42)),
                _ => new ValueTask<ConsumeResult<string, string>?>((ConsumeResult<string, string>?)null)
            });
        IKafkaProducer<byte[]?, byte[]?> producer = CreateRoutingProducer();
        await using var service = new UndeserializableService(consumer, new DeadLetterOptions());
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        await consuming.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        await Assert.That(service.Processed.Task.IsCompletedSuccessfully).IsTrue();
        await producer.Received(1).ProduceAsync(
            Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
        consumer.Positions.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset => offset.Offset == 42));
        await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("owned", 43L)]
    [Arguments("movedByApplication", 7L)]
    [Arguments("revocationPending", 42L)]
    [Arguments("reassigned", 0L)]
    public async Task SkipIfOwned_MovesOnlyAnOwnedPartitionThatIsStillAtTheRecord(string state, long expectedPosition)
    {
        await using KafkaConsumer<string, string> consumer = CreateGroupConsumer();
        AssignAndInitialize(consumer, s_fetchedPartition);
        var ownership = (IConsumerRecordOwnership<string, string>)(object)consumer;
        RecordDeserializationException exception;
        using (var fetch = PendingFetchData.Create(
                   s_fetchedPartition.Topic, s_fetchedPartition.Partition, Array.Empty<RecordBatch>()))
        {
            exception = new RecordDeserializationException(
                DeserializationExceptionOrigin.Value, s_fetchedPartition, 42, 0, TimestampType.CreateTime,
                s_malformedKey, s_malformedValue, headers: null, new JsonException())
            {
                FetchGeneration = fetch.HeaderGeneration
            };
        }

        var record = ConsumeResult<string, string>.CreateUndeserialized(exception);
        // As the failed delivery leaves the partition.
        InvokeConsumer(consumer, "SetPosition", s_fetchedPartition, 42L, false);
        switch (state)
        {
            case "movedByApplication":
                consumer.Seek(new TopicPartitionOffset(s_fetchedPartition.Topic, s_fetchedPartition.Partition, 7));
                break;
            case "revocationPending":
                SetCoordinatorAssignment(consumer);
                break;
            case "reassigned":
                RevokeBySync(consumer, s_fetchedPartition);
                AssignAndInitialize(consumer, s_fetchedPartition);
                break;
        }

        RecordOwnership found = ownership.SkipIfOwned(in record);

        await Assert.That(found).IsEqualTo(state switch
        {
            "revocationPending" => RecordOwnership.RevocationPending,
            "reassigned" => RecordOwnership.Ended,
            _ => RecordOwnership.Owned
        });
        await Assert.That(consumer.GetPosition(s_fetchedPartition)).IsEqualTo(expectedPosition);
        // The consumer does not store offsets itself: only the skip stages one.
        await Assert.That(GetDirtyStoredOffsets(consumer).Values.ToArray())
            .IsEquivalentTo(state == "owned" ? s_offsetPastRecord : []);
    }

    [Test]
    [MatrixDataSource]
    public async Task UndeserializableRecord_ApplicationStoresOffsets_StagedOnlyWhenApplicationDidNotSeek(
        [Matrix(true, false)] bool decorated,
        [Matrix(true, false)] bool deadLetterWriteFails,
        [Matrix("none", "offset", "beginning")] string seek)
    {
        await using KafkaConsumer<string, string> inner = CreateGroupConsumer();
        AssignAndInitialize(inner, s_fetchedPartition);
        InvokeConsumer(inner, "SetPosition", s_fetchedPartition, 42L, false);
        RecordDeserializationException exception;
        using (var fetch = PendingFetchData.Create(
                   s_fetchedPartition.Topic, s_fetchedPartition.Partition, Array.Empty<RecordBatch>()))
        {
            exception = new RecordDeserializationException(
                DeserializationExceptionOrigin.Value, s_fetchedPartition, 42, 0, TimestampType.CreateTime,
                s_malformedKey, s_malformedValue, headers: null, new JsonException())
            {
                FetchGeneration = fetch.HeaderGeneration
            };
        }

        IKafkaProducer<byte[]?, byte[]?> producer = CreateRoutingProducer();
        if (deadLetterWriteFails)
        {
            producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new TimeoutException("dead-letter write"));
        }

        await using var service = new UndeserializableService(
            decorated ? Decorate(inner) : inner, new DeadLetterOptions())
        {
            Disposition = MessageFailureDisposition.Discard,
            DuringError = () =>
            {
                switch (seek)
                {
                    case "offset":
                        inner.Seek(new TopicPartitionOffset(s_fetchedPartition.Topic, s_fetchedPartition.Partition, 7));
                        break;
                    case "beginning":
                        inner.SeekToBeginning(s_fetchedPartition);
                        break;
                }
            }
        };
        SetDlqProducer(service, producer);

        MethodInfo deadLetter = typeof(KafkaConsumerService<string, string>).GetMethod(
            "DeadLetterUndeserializableRecordAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (ValueTask)deadLetter.Invoke(service, [exception, CancellationToken.None])!;

        await Assert.That(service.Contexts.Count).IsEqualTo(deadLetterWriteFails ? 1 : 0);
        await Assert.That(inner.GetPosition(s_fetchedPartition)).IsEqualTo(seek switch
        {
            "none" => 43L,
            "offset" => 7L,
            _ => null
        });
        // A commit past the record would skip the replay the application asked for.
        await Assert.That(GetDirtyStoredOffsets(inner).Values.ToArray())
            .IsEquivalentTo(seek == "none" ? s_offsetPastRecord : []);
    }

    [Test]
    [MethodDataSource(nameof(DeserializationCauses))]
    public async Task DeserializationFailure_TellsMalformedRecordsFromUnavailableDependencies(
        Exception cause, bool causedByRecord)
    {
        await Assert.That(DeserializationFailure.IsCausedByRecord(CreateMalformed(0, cause))).IsEqualTo(causedByRecord);
        await Assert.That(DeserializationFailure.IsCausedByRecord(
            CreateMalformed(0, new InvalidOperationException("wrapped", cause)))).IsEqualTo(causedByRecord);
    }

    public static IEnumerable<Func<(Exception Cause, bool CausedByRecord)>> DeserializationCauses()
    {
        yield return () => (new JsonException(), true);
        yield return () => (new EndOfStreamException(), true);
        yield return () => (new InvalidOperationException(), true);
        yield return () => (new SchemaRegistryException(404, "wrong URL"), false);
        yield return () => (new SchemaRegistryException(40403, "schema not found"), true);
        yield return () => (new SchemaRegistryException(42201, "invalid schema"), true);
        yield return () => (new SchemaRegistryException(0, "no response"), false);
        yield return () => (new SchemaRegistryException(401, "unauthorized"), false);
        yield return () => (new SchemaRegistryException(503, "unavailable"), false);
        yield return () => (new SchemaRegistryException(50001, "backend store"), false);
        yield return () => (new HttpRequestException(), false);
        yield return () => (new SocketException(), false);
        yield return () => (new TimeoutException(), false);
        yield return () => (new KafkaException(ErrorCode.NotLeaderOrFollower, "retriable"), false);
    }

    /// <summary>What the consumer throws when the schema registry client fails temporarily.</summary>
    private static Exception CreateTransientReadFailure(string failure)
    {
        return failure switch
        {
            "unavailable" => CreateMalformed(41, new SchemaRegistryException(503, "unavailable")),
            "refused" => CreateMalformed(41, new HttpRequestException(
                HttpRequestError.ConnectionError, "refused", new SocketException((int)SocketError.ConnectionRefused))),
            // The consumer does not wrap a cancellation.
            "timeout" => new TaskCanceledException("HttpClient.Timeout elapsed", new TimeoutException()),
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
    }

    private static RecordDeserializationException CreateMalformed(long offset, Exception? cause = null)
    {
        return new RecordDeserializationException(
            DeserializationExceptionOrigin.Value,
            new TopicPartition("orders", 0),
            offset,
            timestampMs: 0,
            TimestampType.CreateTime,
            s_malformedKey,
            s_malformedValue,
            [new Header("trace-id", "abc"u8.ToArray())],
            cause ?? new JsonException());
    }

    /// <summary>The first stream fails at a record; the next one delivers <paramref name="next"/>.</summary>
    private static IKafkaConsumer<string, string> CreateConsumerReading(
        Exception failure, ConsumeResult<string, string> next)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        int streams = 0;
        consumer.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(call => ++streams == 1
            ? FailReading(failure)
            : YieldOneThenWait(next, call.ArgAt<CancellationToken>(0)));
        return consumer;
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> FailReading(
        Exception failure,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        if (failure is not null)
        {
            throw failure;
        }

        yield break;
    }

    private sealed class UndeserializableService(
        IKafkaConsumer<string, string> consumer,
        DeadLetterOptions? deadLetterOptions,
        IDeadLetterPolicy<string, string>? policy = null,
        KafkaConsumerServiceOptions? options = null)
        : TestableKafkaConsumerService(
            consumer,
            ["orders"],
            // Long enough that no delayed resume runs while a test asserts.
            options ?? new KafkaConsumerServiceOptions
            {
                PollRetryBackoff = TimeSpan.FromHours(1),
                MaxPollRetryBackoff = TimeSpan.FromHours(1)
            },
            deadLetterOptions,
            deadLetterPolicy: policy)
    {
        public TaskCompletionSource Processed
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<(Exception Exception, bool HasResult)> Errors
        {
            get;
        } = [];

        public List<MessageFailureContext<string, string>> Contexts
        {
            get;
        } = [];

        public Exception? ProcessingFailure
        {
            get; init;
        }

        public Action? DuringError
        {
            get; init;
        }

        public MessageFailureDisposition Disposition
        {
            get; init;
        } = MessageFailureDisposition.Redeliver;

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            if (ProcessingFailure is not null)
            {
                return ValueTask.FromException(ProcessingFailure);
            }

            Processed.TrySetResult();
            return ValueTask.CompletedTask;
        }

        protected override ValueTask OnErrorAsync(
            Exception exception, ConsumeResult<string, string>? result, CancellationToken cancellationToken)
        {
            Errors.Add((exception, result.HasValue));
            DuringError?.Invoke();
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
            MessageFailureContext<string, string> context, CancellationToken cancellationToken)
        {
            Contexts.Add(context);
            return new(Disposition);
        }
    }
}
