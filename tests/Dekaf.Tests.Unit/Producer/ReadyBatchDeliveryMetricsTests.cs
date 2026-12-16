using System.Buffers;
using System.Diagnostics.Metrics;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Pins the per-batch producer counter emission in <see cref="ReadyBatch.CompleteSend"/>:
/// every delivered batch adds its record count to <c>messaging.client.sent.messages</c> and
/// its encoded wire bytes to <c>dekaf.producer.sent.bytes</c> exactly once, including
/// fire-and-forget batches that never touch the awaited-operation metrics path.
/// </summary>
public sealed class ReadyBatchDeliveryMetricsTests
{
    private static readonly string[] s_sentInstrumentNames =
        ["messaging.client.sent.messages", "dekaf.producer.sent.bytes"];

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NotInParallel] // Other listeners can allocate inline on the recording thread.
    public async Task RecordBatchDelivered_WithCountersAndHistograms_UsesSeparateTagsWithoutAllocating(bool hasOwner)
    {
        const string ClientId = "allocation-client";
        await using RecordAccumulator? owner = hasOwner
            ? new RecordAccumulator(new ProducerOptions { BootstrapServers = ["localhost:9092"], ClientId = ClientId })
            : null;
        string expectedClientId = hasOwner ? ClientId : ProducerOptions.DefaultClientId;
        int samples = 0;
        using MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            [.. s_sentInstrumentNames, "dekaf.producer.batch.size", "dekaf.producer.batch.records"],
            onLong: (instrument, _, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingDestinationName) != "allocation-test")
                {
                    return;
                }

                bool valid = instrument is Histogram<long>
                    ? tags.Length == 2 && AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingClientId) == expectedClientId
                    : tags.Length == 3 && AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingSystem) == "kafka"
                        && AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingOperationName) == "send";
                if (valid)
                {
                    samples++;
                }
            });

        DekafMetrics.RecordBatchDelivered("allocation-test", 3, 4096, owner);
        samples = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            DekafMetrics.RecordBatchDelivered("allocation-test", 3, 4096, owner);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        await Assert.That(samples).IsEqualTo(4000);
        await Assert.That(allocated).IsEqualTo(0);
    }

    [Test]
    public async Task CompleteSend_HistogramsAlone_RecordOneSamplePerDelivery()
    {
        string topic = $"batch-{Guid.NewGuid():N}";
        var samples = new List<(string Name, long Value)>();
        using MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            ["dekaf.producer.batch.size", "dekaf.producer.batch.records"],
            onLong: (instrument, value, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingDestinationName) == topic)
                {
                    samples.Add((instrument.Name, value));
                }
            });

        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        (ReadyBatch batch, Task<RecordMetadata> delivery) = CreateBatch(pool, topic, recordCount: 3, encodedSize: 4096);
        batch.CompleteSend(7, DateTimeOffset.UnixEpoch);
        batch.CompleteSend(7, DateTimeOffset.UnixEpoch);
        await delivery;

        await Assert.That(samples.Count).IsEqualTo(2);
        await Assert.That(samples).Contains(("dekaf.producer.batch.size", 4096L));
        await Assert.That(samples).Contains(("dekaf.producer.batch.records", 3L));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompleteSend_EmitsRecordCountAndEncodedBytes_OncePerBatch(bool previouslyRejected)
    {
        string topic = $"delivery-metrics-{Guid.NewGuid():N}";
        (MeterListener listener, SentCounters counters) = CreateSentCounterListener(topic);
        using MeterListener _ = listener;

        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        (ReadyBatch batch, Task<RecordMetadata> _) = CreateBatch(pool, topic, recordCount: 3, encodedSize: 4096);
        if (previouslyRejected)
        {
            batch.BrokerRejectionGeneration = batch.Generation;
        }

        batch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
        // Second call must hit the completion guard — no double count.
        batch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);

        await Assert.That(counters.Messages).IsEqualTo(3);
        await Assert.That(counters.Bytes).IsEqualTo(4096);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Fail_CountsOnlyBrokerRejectedRecords_OnceWithoutDeliveredBytes(bool rejected)
    {
        string topic = $"failure-metrics-{Guid.NewGuid():N}";
        (MeterListener listener, SentCounters counters) = CreateSentCounterListener(topic);
        using MeterListener _ = listener;

        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        (ReadyBatch batch, Task<RecordMetadata> delivery) = CreateBatch(pool, topic, recordCount: 3, encodedSize: 512);
        if (rejected)
        {
            batch.BrokerRejectionGeneration = batch.Generation;
        }

        var failure = new InvalidOperationException("delivery failed");
        batch.Fail(failure);
        batch.Fail(failure);

        await Assert.That(async () => await delivery.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<InvalidOperationException>();
        await Assert.That(counters.Messages).IsEqualTo(rejected ? 3L : 0L);
        await Assert.That(counters.Bytes).IsEqualTo(0L);
    }

    [Test]
    public async Task CompleteSend_FireAndForgetBatch_NoCompletionSources_StillEmits()
    {
        string topic = $"delivery-metrics-fnf-{Guid.NewGuid():N}";
        (MeterListener listener, SentCounters counters) = CreateSentCounterListener(topic);
        using MeterListener _ = listener;

        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition(topic, 0),
            new RecordBatch { Records = Array.Empty<Record>() },
            completionSourcesArray: null,
            completionSourcesCount: 0,
            recordCount: 5,
            dataSize: 100);
        batch.TrySetMemoryReleased();
        batch.SetEncodedSize(2048);

        // Fire-and-forget acks=0 path completes with baseOffset -1.
        batch.CompleteSend(baseOffset: -1, DateTimeOffset.UtcNow);

        await Assert.That(counters.Messages).IsEqualTo(5);
        await Assert.That(counters.Bytes).IsEqualTo(2048);
    }

    [Test]
    public async Task CompleteSend_ThrowingMetricsListener_StillCompletesAwaiters()
    {
        // A listener callback is user (or exporter) code running inline inside Counter.Add,
        // after CompleteSend has claimed the once-only completion guard. If it escaped, the
        // batch would retire with its awaiters unsignalled and every later Fail would
        // short-circuit on the same guard — ProduceAsync callers would wait forever.
        string topic = $"delivery-metrics-throw-{Guid.NewGuid():N}";
        (MeterListener listener, SentCounters _) = CreateSentCounterListener(
            topic, onMeasurement: () => throw new InvalidOperationException("exporter blew up"));
        using MeterListener _1 = listener;

        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        (ReadyBatch batch, Task<RecordMetadata> delivery) = CreateBatch(pool, topic, recordCount: 1, encodedSize: 512);

        batch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);

        RecordMetadata metadata = await delivery.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(metadata.Offset).IsEqualTo(7);
    }

    [Test]
    public async Task Fail_ThrowingMetricsListener_StillFaultsAwaiters()
    {
        // Same hazard on the failure path: the unobserved-error counter is emitted after the
        // guard is claimed but before the completion sources receive the exception.
        string topic = $"delivery-metrics-fail-throw-{Guid.NewGuid():N}";
        using MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            ["dekaf.producer.send.errors"],
            onLong: (_, _, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingDestinationName) == topic)
                {
                    throw new InvalidOperationException("exporter blew up");
                }
            });

        await using var pool = new ValueTaskSourcePool<RecordMetadata>();
        // 3 records, 1 awaiter — the other two are unobserved, so the error counter fires.
        (ReadyBatch batch, Task<RecordMetadata> delivery) = CreateBatch(pool, topic, recordCount: 3, encodedSize: 512);

        batch.Fail(new InvalidOperationException("delivery failed"));

        await Assert.That(async () => await delivery.WaitAsync(TimeSpan.FromSeconds(5)))
            .Throws<InvalidOperationException>();
    }

    private sealed class SentCounters
    {
        public long Messages;
        public long Bytes;
    }

    private static (MeterListener Listener, SentCounters Counters) CreateSentCounterListener(
        string topic, Action? onMeasurement = null)
    {
        var counters = new SentCounters();
        MeterListener listener = AccumulatorTestHelpers.StartMeterListener(
            s_sentInstrumentNames,
            onLong: (instrument, measurement, tags, _) =>
            {
                if (AccumulatorTestHelpers.GetTag(tags, DekafDiagnostics.MessagingDestinationName) != topic)
                {
                    return;
                }

                onMeasurement?.Invoke();

                if (instrument.Name == "messaging.client.sent.messages")
                {
                    counters.Messages += measurement;
                }
                else
                {
                    counters.Bytes += measurement;
                }
            });

        return (listener, counters);
    }

    private static (ReadyBatch Batch, Task<RecordMetadata> Delivery) CreateBatch(
        ValueTaskSourcePool<RecordMetadata> pool, string topic, int recordCount, int encodedSize)
    {
        var batch = new ReadyBatch();
        PooledValueTaskSource<RecordMetadata>[] sources = ArrayPool<PooledValueTaskSource<RecordMetadata>>.Shared.Rent(1);
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();
        sources[0] = source;
        Task<RecordMetadata> delivery = source.Task.AsTask();

        batch.Initialize(
            new TopicPartition(topic, 0),
            new RecordBatch { Records = Array.Empty<Record>() },
            sources,
            completionSourcesCount: 1,
            recordCount: recordCount,
            dataSize: 100);
        batch.TrySetMemoryReleased();
        batch.SetEncodedSize(encodedSize);
        return (batch, delivery);
    }
}
