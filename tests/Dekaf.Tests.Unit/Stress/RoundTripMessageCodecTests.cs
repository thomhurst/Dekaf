using System.Diagnostics;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Serialization;
using Dekaf.StressTests.Metrics;
using Dekaf.StressTests.Reporting;
using Dekaf.StressTests.Scenarios;
using NSubstitute;
using ConfluentKafka = Confluent.Kafka;

namespace Dekaf.Tests.Unit.Stress;

public class RoundTripMessageCodecTests
{
    [Test]
    public async Task ScenarioRegistry_RegistersSteadyStateRoundTripPerClient()
    {
        (string Name, string Client)[] scenarios = Dekaf.StressTests.Program.CreateAllScenarios()
            .Where(scenario => scenario.Name.StartsWith("producer-roundtrip", StringComparison.Ordinal))
            .Select(scenario => (scenario.Name, scenario.Client))
            .ToArray();

        await Assert.That(scenarios).IsEquivalentTo(new[]
        {
            ("producer-roundtrip-steady", "Dekaf"),
            ("producer-roundtrip-steady", "Confluent")
        });
    }

    [Test]
    [Arguments(0, 59_999, false)]
    [Arguments(0, 60_000, true)]
    [Arguments(3_999_999_999, 0, false)]
    [Arguments(4_000_000_000, 0, true)]
    public async Task ProduceLimit_EndsAtDurationOrLogByteBudget(
        long estimatedLogBytes,
        int elapsedMilliseconds,
        bool expected)
    {
        var options = new StressTestOptions
        {
            BootstrapServers = "unused",
            Topic = "unused",
            DurationMinutes = 15,
            MessageSizeBytes = 128,
            RoundTripSteadySeconds = 60,
            ProgressWatchdog = null!
        };

        bool reached = RoundTripScenarioHelpers.HasReachedProduceLimit(
            options,
            estimatedLogBytes,
            TimeSpan.FromMilliseconds(elapsedMilliseconds));

        await Assert.That(reached).IsEqualTo(expected);
    }

    [Test]
    public async Task EstimateLogBytes_ExceedsKeyAndValueSize()
    {
        var factory = new RoundTripMessageFactory("test-run", partitionCount: 6, payloadSize: 128);
        RoundTripMessage message = factory.Create(partition: 0);

        long estimate = RoundTripScenarioHelpers.EstimateLogBytes(message);

        // The estimate must upper-bound the broker's real per-record log cost (key +
        // value + ~12 bytes of framing measured on the CI broker) or the log budget
        // cannot guarantee the produce phase fits the log dir.
        await Assert.That(estimate).IsGreaterThan((long)(message.Key.Length + message.Value.Length + 12));
    }

    [Test]
    public async Task ExpectedPartition_MatchesJavaMurmur2Vector()
    {
        await Assert.That(RoundTripMessageCodec.GetExpectedPartition("user-123", partitionCount: 10))
            .IsEqualTo(8);
    }

    [Test]
    public async Task CreateAndDecode_RoundTripsMetadataAtRequestedSize()
    {
        const int PartitionCount = 6;
        const int PayloadSize = 256;
        var factory = new RoundTripMessageFactory("test-run", PartitionCount, PayloadSize);

        RoundTripMessage message = factory.Create(partition: 4);
        bool decoded = RoundTripMessageCodec.TryDecode(message.Key, message.Value, out RoundTripMessageMetadata metadata);

        await Assert.That(decoded).IsTrue();
        await Assert.That(message.Value).Count().IsEqualTo(PayloadSize);
        await Assert.That(message.ExpectedPartition).IsEqualTo(4);
        await Assert.That(RoundTripMessageCodec.GetExpectedPartition(message.Key, PartitionCount)).IsEqualTo(4);
        await Assert.That(metadata.Partition).IsEqualTo(4);
        await Assert.That(metadata.Sequence).IsEqualTo(0);
        await Assert.That(metadata.Ordinal).IsEqualTo(4);
        await Assert.That(factory.ExpectedPerPartition.Sum()).IsEqualTo(1);
        await Assert.That(factory.ExpectedPerPartition[4]).IsEqualTo(1);
    }

    [Test]
    public async Task Factory_Create_ReusesPartitionBufferWithFreshSequence()
    {
        var factory = new RoundTripMessageFactory("reuse-run", partitionCount: 2, payloadSize: 128);

        RoundTripMessage first = factory.Create(partition: 0);
        RoundTripMessage firstCopy = first.Retain();
        RoundTripMessage otherPartition = factory.Create(partition: 1);
        RoundTripMessage second = factory.Create(partition: 0);

        // Same partition reuses the same buffer; other partitions never alias it.
        await Assert.That(ReferenceEquals(first.Value, second.Value)).IsTrue();
        await Assert.That(ReferenceEquals(first.Value, otherPartition.Value)).IsFalse();

        await Assert.That(RoundTripMessageCodec.TryDecode(second.Key, second.Value, out RoundTripMessageMetadata secondMetadata)).IsTrue();
        await Assert.That(secondMetadata.Sequence).IsEqualTo(1);
        await Assert.That(RoundTripMessageCodec.TryDecode(firstCopy.Key, firstCopy.Value, out RoundTripMessageMetadata firstMetadata)).IsTrue();
        await Assert.That(firstMetadata.Sequence).IsEqualTo(0);
    }

    [Test]
    public async Task Factory_Create_SteadyState_IsAllocationFreePerMessage()
    {
        // The produce loop runs factory.Create per message inside the lane's measured
        // GC window; a fresh 128-byte payload here was 152 B/msg of the 306 B/msg
        // reported in #2472. Guard the zero-allocation contract directly.
        // GC.GetAllocatedBytesForCurrentThread is exact, so one warmup pass retires
        // JIT/static-init allocations and any per-message allocation is decisive.
        var factory = new RoundTripMessageFactory("alloc-run", partitionCount: 2, payloadSize: 128);
        for (int i = 0; i < 16; i++)
        {
            _ = factory.Create(i % 2);
        }

        const int Iterations = 5_000;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Iterations; i++)
        {
            _ = factory.Create(i % 2);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task Validator_Record_SteadyState_IsAllocationFreePerMessage()
    {
        // Record runs per consumed message inside the measured GC window at ~1M msg/s;
        // it must never allocate (no boxing, strings, or growing collections).
        const int PartitionCount = 2;
        const int MessagesPerPartition = 500;
        var factory = new RoundTripMessageFactory("validator-alloc", PartitionCount, payloadSize: 128);
        var messages = new RoundTripMessage[PartitionCount * MessagesPerPartition];
        for (int i = 0; i < messages.Length; i++)
        {
            messages[i] = factory.Create(i % PartitionCount).Retain();
        }

        var validator = new RoundTripValidator(factory.ExpectedPerPartition);
        long[] offsets = new long[PartitionCount];
        // Warm every Record path (decode, key partition hash, bitmap) before measuring.
        validator.Record(messages[0].Key, messages[0].Value, messages[0].ExpectedPartition, offsets[messages[0].ExpectedPartition]++);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 1; i < messages.Length; i++)
        {
            RoundTripMessage message = messages[i];
            validator.Record(message.Key, message.Value, message.ExpectedPartition, offsets[message.ExpectedPartition]++);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut: false);
        await Assert.That(allocated).IsEqualTo(0);
        await Assert.That(snapshot.ConsumedMessages).IsEqualTo(messages.Length);
        await Assert.That(snapshot.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Validator_DetectsDuplicateBeyondFirstBitmapWord()
    {
        // The seen-set is a ulong bitmap; make sure duplicate detection works past the
        // first 64 sequences of a partition (cross-word indexing).
        const int Total = 100;
        var factory = new RoundTripMessageFactory("bitmap-run", partitionCount: 1, payloadSize: 128);
        var messages = new RoundTripMessage[Total];
        for (int i = 0; i < Total; i++)
        {
            messages[i] = factory.Create(partition: 0).Retain();
        }

        var validator = new RoundTripValidator(factory.ExpectedPerPartition);
        for (int i = 0; i < Total; i++)
        {
            validator.Record(messages[i].Key, messages[i].Value, actualPartition: 0, actualOffset: i);
        }

        validator.Record(messages[70].Key, messages[70].Value, actualPartition: 0, actualOffset: Total);

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut: false);
        await Assert.That(snapshot.DuplicateMessages).IsEqualTo(1);
        await Assert.That(snapshot.MissingMessages).IsEqualTo(0);
        await Assert.That(snapshot.ConsumedMessages).IsEqualTo(Total + 1);
    }

    [Test]
    public async Task TryDecode_WhenPayloadOrKeyChanges_RejectsMessage()
    {
        var factory = new RoundTripMessageFactory("test-run", partitionCount: 3, payloadSize: 128);
        RoundTripMessage message = factory.Create(partition: 2);
        byte[] corruptedValue = message.Value.ToArray();
        corruptedValue[RoundTripMessageCodec.HeaderSize] ^= 0x5a;

        bool valueDecoded = RoundTripMessageCodec.TryDecode(message.Key, corruptedValue, out _);
        bool keyDecoded = RoundTripMessageCodec.TryDecode($"{message.Key}-changed", message.Value, out _);

        await Assert.That(valueDecoded).IsFalse();
        await Assert.That(keyDecoded).IsFalse();
    }

    [Test]
    public async Task Validator_ReportsGapsDuplicatesReorderingAndMispartitioning()
    {
        var factory = new RoundTripMessageFactory("validator-run", partitionCount: 2, payloadSize: 128);
        RoundTripMessage sequenceZero = factory.Create(partition: 0).Retain();
        RoundTripMessage sequenceOne = factory.Create(partition: 0).Retain();
        _ = factory.Create(partition: 0);
        RoundTripMessage sequenceThree = factory.Create(partition: 0).Retain();
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);

        validator.Record(sequenceOne.Key, sequenceOne.Value, actualPartition: 0, actualOffset: 0);
        validator.Record(sequenceZero.Key, sequenceZero.Value, actualPartition: 0, actualOffset: 1);
        validator.Record(sequenceOne.Key, sequenceOne.Value, actualPartition: 0, actualOffset: 2);
        validator.Record(sequenceThree.Key, sequenceThree.Value, actualPartition: 1, actualOffset: 0);

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut: false);

        await Assert.That(snapshot.ExpectedMessages).IsEqualTo(4);
        await Assert.That(snapshot.ConsumedMessages).IsEqualTo(4);
        await Assert.That(snapshot.MissingMessages).IsEqualTo(1);
        await Assert.That(snapshot.DuplicateMessages).IsEqualTo(1);
        await Assert.That(snapshot.OutOfOrderMessages).IsEqualTo(1);
        await Assert.That(snapshot.MispartitionedMessages).IsEqualTo(1);
        await Assert.That(snapshot.IsSuccess).IsFalse();
    }

    [Test]
    public async Task Validator_AcceptsEverySequenceExactlyOnceInOffsetOrder()
    {
        var factory = new RoundTripMessageFactory("complete-run", partitionCount: 3, payloadSize: 128);
        RoundTripMessage[] messages = Enumerable.Range(0, 3)
            .SelectMany(_ => Enumerable.Range(0, 3).Select(partition => factory.Create(partition).Retain()))
            .ToArray();
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);
        long[] offsets = new long[3];

        foreach (RoundTripMessage message in messages)
        {
            validator.Record(
                message.Key,
                message.Value,
                message.ExpectedPartition,
                offsets[message.ExpectedPartition]++);
        }

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut: false);

        await Assert.That(snapshot.ExpectedMessages).IsEqualTo(9);
        await Assert.That(snapshot.ConsumedMessages).IsEqualTo(9);
        await Assert.That(snapshot.MissingMessages).IsEqualTo(0);
        await Assert.That(snapshot.IsSuccess).IsTrue();
    }

    [Test]
    public async Task Validator_WhenOrdinalDoesNotMatchPartitionSequence_ReportsCorruption()
    {
        var factory = new RoundTripMessageFactory("ordinal-run", partitionCount: 2, payloadSize: 128);
        RoundTripMessage message = factory.Create(partition: 0);
        byte[] payload = new byte[128];
        RoundTripMessageCodec.EncodeInto(payload, message.Key, partition: 0, sequence: 0, ordinal: 9);
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);

        validator.Record(message.Key, payload, actualPartition: 0, actualOffset: 0);

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut: false);
        await Assert.That(snapshot.CorruptMessages).IsEqualTo(1);
        await Assert.That(snapshot.MissingMessages).IsEqualTo(1);
        await Assert.That(snapshot.IsSuccess).IsFalse();
    }

    [Test]
    public async Task Validator_RecordUnexpected_CountsOutOfWindowRecordAsFailure()
    {
        var factory = new RoundTripMessageFactory("unexpected-run", partitionCount: 1, payloadSize: 128);
        _ = factory.Create(partition: 0);
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);

        validator.RecordUnexpected();

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut: false);
        await Assert.That(snapshot.ConsumedMessages).IsEqualTo(1);
        await Assert.That(snapshot.UnexpectedMessages).IsEqualTo(1);
        await Assert.That(snapshot.MissingMessages).IsEqualTo(1);
        await Assert.That(snapshot.IsSuccess).IsFalse();
    }

    [Test]
    public async Task CompletionTracker_HandlesEmptyRangesAndUnexpectedPartitions()
    {
        var tracker = new RoundTripCompletionTracker(
            startOffsets: [0, 5],
            endOffsets: [0, 7]);

        await Assert.That(tracker.RemainingPartitions).IsEqualTo(1);
        await Assert.That(tracker.Record(partition: 9, offset: 0)).IsFalse();
        await Assert.That(tracker.Record(partition: 1, offset: 4)).IsFalse();
        await Assert.That(tracker.Record(partition: 1, offset: 5)).IsTrue();
        await Assert.That(tracker.IsComplete).IsFalse();
        await Assert.That(tracker.Record(partition: 1, offset: 6)).IsTrue();
        await Assert.That(tracker.IsComplete).IsTrue();
    }

    [Test]
    public async Task TryRecordProduceTimeout_WhenDeadlineExpires_RecordsHardError()
    {
        var throughput = new ThroughputTracker();

        bool timedOut = RoundTripScenarioHelpers.TryRecordProduceTimeout(
            true,
            throughput,
            client: "Dekaf",
            ordinal: 42,
            cancellationToken: CancellationToken.None);

        await Assert.That(timedOut).IsTrue();
        await Assert.That(throughput.ErrorCount).IsEqualTo(1);
        await Assert.That(throughput.GetSnapshot().ErrorSamples.Single().Message)
            .IsEqualTo("Dekaf round-trip produce phase exceeded its timeout.");
    }

    [Test]
    public async Task TryRecordProduceTimeout_BeforeDeadline_DoesNothing()
    {
        var throughput = new ThroughputTracker();

        bool timedOut = RoundTripScenarioHelpers.TryRecordProduceTimeout(
            false,
            throughput,
            client: "Dekaf",
            ordinal: 0,
            cancellationToken: CancellationToken.None);

        await Assert.That(timedOut).IsFalse();
        await Assert.That(throughput.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task TryRecordProduceTimeout_WhenRunIsCancelled_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var throughput = new ThroughputTracker();

        await Assert.That(() => RoundTripScenarioHelpers.TryRecordProduceTimeout(
                true,
                throughput,
                client: "Dekaf",
                ordinal: 42,
                cancellationToken: cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(throughput.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task TryQueryEndOffsets_WhenQueryFails_RecordsErrorAndReturnsNull()
    {
        var throughput = new ThroughputTracker();

        long[]? offsets = await RoundTripScenarioHelpers.TryQueryEndOffsetsAsync(
            _ => Task.FromException<long[]>(new InvalidOperationException("query failed")),
            throughput,
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        ThroughputErrorSample error = throughput.GetSnapshot().ErrorSamples.Single();
        await Assert.That(offsets).IsNull();
        await Assert.That(throughput.ErrorCount).IsEqualTo(1);
        await Assert.That(error.Operation).IsEqualTo("Round-trip end offset query");
        await Assert.That(error.Message).IsEqualTo("query failed");
    }

    [Test]
    public async Task TryQueryEndOffsets_WhenQueryHangs_RecordsTimeoutAndReturnsNull()
    {
        var throughput = new ThroughputTracker();
        var neverCompletes = new TaskCompletionSource<long[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        long[]? offsets = await RoundTripScenarioHelpers.TryQueryEndOffsetsAsync(
                _ => neverCompletes.Task,
                throughput,
                TimeSpan.Zero,
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        ThroughputErrorSample error = throughput.GetSnapshot().ErrorSamples.Single();
        await Assert.That(offsets).IsNull();
        await Assert.That(throughput.ErrorCount).IsEqualTo(1);
        await Assert.That(error.ExceptionType).IsEqualTo(typeof(TimeoutException).FullName);
        await Assert.That(error.Operation).IsEqualTo("Round-trip end offset query");
    }

    [Test]
    public async Task TryQueryEndOffsets_WhenRunIsCancelled_PropagatesCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var throughput = new ThroughputTracker();

        await Assert.That(async () => await RoundTripScenarioHelpers.TryQueryEndOffsetsAsync(
                async token =>
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return [];
                },
                throughput,
                TimeSpan.FromSeconds(1),
                cancellation.Token))
            .Throws<OperationCanceledException>();
        await Assert.That(throughput.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task StartSampler_WhenOperationThrows_StopsSamplerAndRethrows()
    {
        var throughput = new ThroughputTracker();
        throughput.Start();

        Task runTask = RunFailingOperationAsync(throughput);

        await Assert.That(async () => await runTask.WaitAsync(TimeSpan.FromSeconds(2)))
            .Throws<InvalidOperationException>()
            .WithMessage("operation failed");

        static async Task RunFailingOperationAsync(ThroughputTracker throughput)
        {
            await using StressTestHelpers.ThroughputSampler sampler = StressTestHelpers.StartSampler(throughput, CancellationToken.None);
            await Task.Yield();
            throw new InvalidOperationException("operation failed");
        }
    }

    // The Confluent round-trip producer no longer attaches a per-message delivery-report
    // handler (fairness: librdkafka would invoke the managed delegate for every message,
    // work the Dekaf error-only listener never does). Loss is caught by the consume-side
    // completion tracker + CRC validation instead, so there is no handler left to test.

    [Test]
    public async Task DekafDeliveryMetricFailure_CountsAsRoundTripDeliveryError()
    {
        var throughput = new ThroughputTracker();
        string topic = $"delivery-errors-{Guid.NewGuid():N}";
        using DekafDeliveryErrorListener listener = ProducerRoundTripStressTest.CreateDeliveryErrorListener(throughput, topic);

        DekafMetrics.ProduceErrors.Add(1, new TagList
        {
            { DekafDiagnostics.MessagingDestinationName, "unrelated-topic" }
        });
        DekafMetrics.ProduceErrors.Add(2, new TagList
        {
            { DekafDiagnostics.MessagingDestinationName, topic }
        });

        await Assert.That(throughput.DeliveryErrorCount).IsEqualTo(2);
        await Assert.That(throughput.ErrorCount).IsEqualTo(0);
    }

    [Test]
    public async Task DekafConsumeFailure_IsRecordedWithoutAbortingTheResult()
    {
        IKafkaConsumer<string, byte[]> consumer = Substitute.For<IKafkaConsumer<string, byte[]>>();
        consumer.Partitions.Returns(Substitute.For<IConsumerPartitions>());
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(ThrowConsumeFailure());
        var throughput = new ThroughputTracker();
        var validator = new RoundTripValidator([1]);
        var options = new StressTestOptions
        {
            BootstrapServers = "localhost:9092",
            Topic = "roundtrip-consume-failure",
            Partitions = 1,
            DurationMinutes = 1,
            MessageSizeBytes = 128,
            ProgressWatchdog = null!
        };

        bool timedOut = await ProducerRoundTripStressTest.ConsumeAndValidateAsync(
            consumer,
            options,
            startOffsets: [0],
            endOffsets: [1],
            validator,
            throughput,
            CancellationToken.None);

        ThroughputErrorSample error = throughput.GetSnapshot().ErrorSamples.Single();
        await Assert.That(timedOut).IsFalse();
        await Assert.That(throughput.ErrorCount).IsEqualTo(1);
        await Assert.That(error.Operation).IsEqualTo("Round-trip consume");
        await Assert.That(error.Message).IsEqualTo("consume failed");
    }

    [Test]
    public async Task DekafConsume_UntrackedPartition_RecordsUnexpectedWithoutDecoding()
    {
        var factory = new RoundTripMessageFactory("untracked-partition", partitionCount: 1, payloadSize: 128);
        RoundTripMessage message = factory.Create(partition: 0);
        IKafkaConsumer<string, byte[]> consumer = Substitute.For<IKafkaConsumer<string, byte[]>>();
        consumer.Partitions.Returns(Substitute.For<IConsumerPartitions>());
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateConsumeResults(
                CreateConsumeResult(message, partition: 1, offset: 0),
                CreateConsumeResult(message, partition: 0, offset: 0)));
        var validator = new RoundTripValidator(factory.ExpectedPerPartition);
        var options = new StressTestOptions
        {
            BootstrapServers = "localhost:9092",
            Topic = "roundtrip-untracked-partition",
            Partitions = 1,
            DurationMinutes = 1,
            MessageSizeBytes = 128,
            ProgressWatchdog = null!
        };

        bool timedOut = await ProducerRoundTripStressTest.ConsumeAndValidateAsync(
            consumer,
            options,
            startOffsets: [0],
            endOffsets: [1],
            validator,
            new ThroughputTracker(),
            CancellationToken.None);

        RoundTripValidationSnapshot snapshot = validator.CreateSnapshot(timedOut);
        await Assert.That(timedOut).IsFalse();
        await Assert.That(snapshot.ConsumedMessages).IsEqualTo(2);
        await Assert.That(snapshot.UnexpectedMessages).IsEqualTo(1);
        await Assert.That(snapshot.DuplicateMessages).IsEqualTo(0);
        await Assert.That(snapshot.MispartitionedMessages).IsEqualTo(0);
        await Assert.That(snapshot.MissingMessages).IsEqualTo(0);
    }

    private static async IAsyncEnumerable<ConsumeResult<string, byte[]>> ThrowConsumeFailure()
    {
        await Task.FromException(new InvalidOperationException("consume failed"));
        yield break;
    }

    private static async IAsyncEnumerable<ConsumeResult<string, byte[]>> CreateConsumeResults(
        params ConsumeResult<string, byte[]>[] records)
    {
        foreach (ConsumeResult<string, byte[]> record in records)
        {
            yield return record;
            await Task.Yield();
        }
    }

    private static ConsumeResult<string, byte[]> CreateConsumeResult(
        RoundTripMessage message,
        int partition,
        long offset)
    {
        return new(
            topic: "roundtrip-untracked-partition",
            partition,
            offset,
            keyData: Encoding.UTF8.GetBytes(message.Key),
            isKeyNull: false,
            valueData: message.Value,
            isValueNull: false,
            headers: null,
            timestampMs: 0,
            timestampType: TimestampType.CreateTime,
            leaderEpoch: null,
            keyDeserializer: Serializers.String,
            valueDeserializer: Serializers.ByteArray);
    }

    [Test]
    public async Task RoundTripResult_ConfiguresDiagnosticsAndMessageBound()
    {
        var options = new StressTestOptions
        {
            BootstrapServers = "localhost:9092",
            Topic = "roundtrip-diagnostics",
            DurationMinutes = 1,
            MessageSizeBytes = 128,
            EnableProducerDeliveryDiagnostics = true,
            ProgressWatchdog = null!
        };
        ProducerBuilder<string, byte[]> builder = Kafka.CreateProducer<string, byte[]>()
            .WithBootstrapServers(options.BootstrapServers);
        StressTestHelpers.ConfigureProducerDeliveryDiagnostics(builder, options);

        await using Dekaf.Producer.IKafkaProducer<string, byte[]> producer = builder.Build();
        Dekaf.Producer.ProducerDeliveryDiagnosticsSnapshot? snapshot = StressTestHelpers.CaptureProducerDeliveryDiagnostics(producer, options);

        await Assert.That(snapshot).IsNotNull();
        await Assert.That(snapshot!.DiagnosticsEnabled).IsTrue();

        using var gcStats = new GcStats();
        StressTestResult result = RoundTripScenarioHelpers.CreateResult(
            "producer-roundtrip-steady",
            "Dekaf",
            options,
            DateTime.UtcNow,
            new ThroughputTracker(),
            gcStats,
            delivered: 0,
            new RoundTripValidationSnapshot
            {
                ExpectedMessages = 0,
                ConsumedMessages = 0,
                MissingMessages = 0,
                DuplicateMessages = 0,
                CorruptMessages = 0,
                OutOfOrderMessages = 0,
                MispartitionedMessages = 0,
                UnexpectedMessages = 0,
                TimedOut = false
            },
            RoundTripScenarioHelpers.CreatePhaseSnapshot(
                producedMessages: 200,
                produceElapsed: TimeSpan.FromSeconds(2),
                consumedMessages: 200,
                consumeElapsed: TimeSpan.FromSeconds(4)),
            snapshot);

        await Assert.That(result.ProducerDeliveryDiagnostics).IsSameReferenceAs(snapshot);
        await Assert.That(result.RoundTripSteadySeconds).IsEqualTo(options.RoundTripSteadySeconds);
        await Assert.That(result.RoundTripPhases!.ProduceMessagesPerSecond).IsEqualTo(100);
        await Assert.That(result.RoundTripPhases.ConsumeMessagesPerSecond).IsEqualTo(50);
    }

    [Test]
    public async Task RoundTripPhaseSnapshot_SerializesPhaseCountsDurationsAndRates()
    {
        RoundTripPhaseSnapshot phases = RoundTripScenarioHelpers.CreatePhaseSnapshot(
            producedMessages: 250_000,
            produceElapsed: TimeSpan.FromSeconds(2),
            consumedMessages: 250_000,
            consumeElapsed: TimeSpan.FromSeconds(0.25));

        StressTestResult result = CreateRoundTripResult(phases);
        string json = result.ToJson();
        var restored = StressTestResult.FromJson(json);

        await Assert.That(json).Contains("\"roundTripPhases\"");
        await Assert.That(json).Contains("\"produceMessagesPerSecond\": 125000");
        await Assert.That(json).Contains("\"consumeMessagesPerSecond\": 1000000");
        await Assert.That(restored!.RoundTripPhases!.ProducedMessages).IsEqualTo(250_000);
        await Assert.That(restored.RoundTripPhases.ProduceElapsedSeconds).IsEqualTo(2);
        await Assert.That(restored.RoundTripPhases.ConsumedMessages).IsEqualTo(250_000);
        await Assert.That(restored.RoundTripPhases.ConsumeElapsedSeconds).IsEqualTo(0.25);
    }

    [Test]
    public async Task RoundTripPhaseSnapshot_ZeroDurationReportsZeroRate()
    {
        RoundTripPhaseSnapshot phases = RoundTripScenarioHelpers.CreatePhaseSnapshot(
            producedMessages: 1,
            produceElapsed: TimeSpan.Zero,
            consumedMessages: 1,
            consumeElapsed: TimeSpan.Zero);

        await Assert.That(phases.ProduceMessagesPerSecond).IsEqualTo(0);
        await Assert.That(phases.ConsumeMessagesPerSecond).IsEqualTo(0);
    }

    [Test]
    public async Task RoundTripReport_ShowsProduceAndConsumePhaseRates()
    {
        StressTestResult resultWithoutValidation = CreateRoundTripResult(RoundTripScenarioHelpers.CreatePhaseSnapshot(
            producedMessages: 250_000,
            produceElapsed: TimeSpan.FromSeconds(2),
            consumedMessages: 250_000,
            consumeElapsed: TimeSpan.FromSeconds(0.25)));
        StressTestResult result = WithValidation(resultWithoutValidation);
        DateTime now = DateTime.UtcNow;

        string markdown = MarkdownReporter.Generate(new StressTestResults
        {
            RunStartedAtUtc = now,
            RunCompletedAtUtc = now.AddSeconds(2.25),
            MachineName = "test",
            ProcessorCount = 1,
            Results = [result]
        });

        await Assert.That(markdown).Contains("| Produce msg/s | Consume msg/s |");
        await Assert.That(markdown).Contains("125,000");
        await Assert.That(markdown).Contains("1,000,000");
        await Assert.That(markdown).Contains("(up to 60s producer window, 128B messages)");

        static StressTestResult WithValidation(StressTestResult source)
        {
            return new()
            {
                Scenario = source.Scenario,
                Client = source.Client,
                DurationMinutes = source.DurationMinutes,
                MessageSizeBytes = source.MessageSizeBytes,
                StartedAtUtc = source.StartedAtUtc,
                CompletedAtUtc = source.CompletedAtUtc,
                Throughput = source.Throughput,
                GcStats = source.GcStats,
                RoundTripPhases = source.RoundTripPhases,
                RoundTripSteadySeconds = source.RoundTripSteadySeconds,
                RoundTripValidation = new RoundTripValidationSnapshot
                {
                    ExpectedMessages = 250_000,
                    ConsumedMessages = 250_000,
                    MissingMessages = 0,
                    DuplicateMessages = 0,
                    CorruptMessages = 0,
                    OutOfOrderMessages = 0,
                    MispartitionedMessages = 0,
                    UnexpectedMessages = 0,
                    TimedOut = false
                }
            };
        }
    }

    [Test]
    public async Task RoundTripResult_ExcludesProducerOnlyMedianRate()
    {
        // Round-trip results sample only their producer phase while the headline rate
        // includes validation, so the partial-window median must not be exposed.
        StressTestResult result = CreateRoundTripResult(RoundTripScenarioHelpers.CreatePhaseSnapshot(
            producedMessages: 1_000,
            produceElapsed: TimeSpan.FromSeconds(10),
            consumedMessages: 1_000,
            consumeElapsed: TimeSpan.FromSeconds(20)));

        await Assert.That(result.MedianIntervalMessagesPerSecond).IsNull();
    }

    [Test]
    public async Task RoundTripResult_ExcludesProducerOnlyIntraRunTrend()
    {
        // A log budget can end the sampled producer phase after a few seconds; a warm-up
        // ramp over that window extrapolates to a multi-hundred-percent per-minute slope.
        StressTestResult result = CreateRoundTripResult(
            RoundTripScenarioHelpers.CreatePhaseSnapshot(
                producedMessages: 1_000,
                produceElapsed: TimeSpan.FromSeconds(9),
                consumedMessages: 1_000,
                consumeElapsed: TimeSpan.FromSeconds(140)),
            samples: [100_000, 400_000, 800_000, 1_600_000, 2_400_000, 2_400_000]);

        await Assert.That(result.ThroughputSlopePercentPerMinute).IsNull();
        await Assert.That(result.IntraRunDriftPercent).IsNull();
        await Assert.That(result.SteadyStatePeakRatio).IsNull();
        await Assert.That(result.IntraRunThroughputThresholdBreached).IsFalse();
    }

    private static StressTestResult CreateRoundTripResult(RoundTripPhaseSnapshot phases, List<double>? samples = null)
    {
        DateTime now = DateTime.UtcNow;
        return new StressTestResult
        {
            Scenario = "producer-roundtrip-steady",
            Client = "Dekaf",
            DurationMinutes = 1,
            MessageSizeBytes = 128,
            StartedAtUtc = now,
            CompletedAtUtc = now.AddSeconds(2.25),
            Throughput = new ThroughputSnapshot
            {
                TotalMessages = 250_000,
                TotalBytes = 32_000_000,
                TotalErrors = 0,
                ElapsedSeconds = 2.25,
                AverageMessagesPerSecond = 111_111.11,
                AverageMegabytesPerSecond = 13.56,
                MessagesPerSecondSamples = samples ?? [100_000, 120_000],
                ErrorSamples = []
            },
            GcStats = new GcSnapshot
            {
                Gen0Collections = 0,
                Gen1Collections = 0,
                Gen2Collections = 0,
                AllocatedBytes = 0
            },
            RoundTripPhases = phases,
            RoundTripSteadySeconds = 60
        };
    }
}
