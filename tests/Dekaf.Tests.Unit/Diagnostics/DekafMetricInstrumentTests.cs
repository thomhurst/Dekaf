using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Dekaf.Diagnostics;
using Dekaf.Outbox;
using Dekaf.Streams.Internal.Runtime;

namespace Dekaf.Tests.Unit.Diagnostics;

public sealed class DekafMetricInstrumentTests
{
    [Test]
    public async Task DeliveredBatchHistograms_AdviseByteAndRecordBuckets()
    {
        await Assert.That(DekafMetrics.BatchSize.Unit).IsEqualTo("By");
        await Assert.That(DekafMetrics.BatchRecords.Unit).IsEqualTo("{record}");
        await Assert.That(DekafMetrics.BatchSize.Advice!.HistogramBucketBoundaries!).Contains(16384L);
        await Assert.That(DekafMetrics.BatchRecords.Advice!.HistogramBucketBoundaries!).Contains(1L);
    }

    [Test]
    public async Task MetricInstruments_HaveCorrectNames()
    {
        // Parallel tests can publish instruments from their own threads while this one listens.
        var instrumentNames = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, _) =>
        {
            if (instrument.Meter.Name == DekafDiagnostics.MeterName)
            {
                instrumentNames.Enqueue(instrument.Name);
            }
        };
        listener.Start();

        // Force instrument creation by touching them. ConsumerLag is an observable
        // gauge, so listening to the meter publishes it without a measurement call.
        DekafMetrics.MessagesSent.Add(0);
        DekafMetrics.BytesSent.Add(0);
        DekafMetrics.OperationDuration.Record(0);
        DekafMetrics.ProduceErrors.Add(0);
        DekafMetrics.Retries.Add(0);
        DekafMetrics.BatchSplits.Add(0);
        DekafMetrics.InlineContinuationExceptions.Add(0);
        DekafMetrics.CompletionSourceFaults.Add(0);
        DekafMetrics.PendingResponseCleanupDeferred.Add(0);
        DekafMetrics.PendingResponseCleanupRecovered.Add(0);
        DekafMetrics.MessagesReceived.Add(0);
        DekafMetrics.BytesReceived.Add(0);
        DekafMetrics.RebalanceDuration.Record(0);
        DekafMetrics.FetchDuration.Record(0);
        BrokerMetrics.ConnectionAttempts.Add(0);

        await Assert.That(instrumentNames).Contains("messaging.client.sent.messages");
        await Assert.That(instrumentNames).Contains("dekaf.producer.sent.bytes");
        await Assert.That(instrumentNames).Contains("messaging.client.operation.duration");
        await Assert.That(instrumentNames).Contains("dekaf.producer.send.errors");
        await Assert.That(instrumentNames).Contains("dekaf.producer.send.retries");
        await Assert.That(instrumentNames).Contains("dekaf.producer.batch.splits");
        await Assert.That(instrumentNames).Contains("dekaf.producer.inline_continuation.exceptions");
        await Assert.That(instrumentNames).Contains("dekaf.producer.completion_source.faults");
        await Assert.That(instrumentNames).Contains("dekaf.producer.pending_response.cleanup.deferred");
        await Assert.That(instrumentNames).Contains("dekaf.producer.pending_response.cleanup.recovered");
        await Assert.That(instrumentNames).Contains("messaging.client.consumed.messages");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.consumed.bytes");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.rebalance.duration");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.fetch.duration");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.offset_resets");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.lag");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.partition.fetch_state");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.partition.time_since_last_fetch");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.partition.record.buffered");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.partition.buffer.size");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.partition.committed_offset");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.partition.leader.id");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.fetch_buffer.used_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.fetch_buffer.free_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.fetch_buffer.depleted_percent");
        await Assert.That(instrumentNames).Contains("dekaf.consumer.fetch_buffer.depleted_duration");

        // Producer internal-state gauges (observable — published by listening alone)
        await Assert.That(instrumentNames).Contains("dekaf.producer.buffer.used_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.producer.buffer.limit_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.producer.buffer.pressure_events");
        await Assert.That(instrumentNames).Contains("dekaf.producer.record.pending");
        await Assert.That(instrumentNames).Contains("dekaf.producer.epoch_bumps");
        await Assert.That(instrumentNames).Contains("dekaf.producer.id");
        await Assert.That(instrumentNames).Contains("dekaf.producer.epoch");
        await Assert.That(instrumentNames).Contains("dekaf.producer.partition.record.queued");
        await Assert.That(instrumentNames).Contains("dekaf.producer.partition.queue.size");
        await Assert.That(instrumentNames).Contains("dekaf.producer.partition.record.in_flight");
        await Assert.That(instrumentNames).Contains("dekaf.producer.partition.leader.id");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.budget_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.unacked_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.min_rtt");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.max_delivery_rate");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.queue_latency_ewma");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.latency_budget_scale");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.admission_blocks");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.capacity_probe.successes");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.capacity_probe.failures");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.connections");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.in_flight_bytes");
        await Assert.That(instrumentNames).Contains("dekaf.producer.broker.in_flight_requests");

        // Connection and request health, shared by every client type
        await Assert.That(instrumentNames).Contains("dekaf.broker.connection.attempts");
        await Assert.That(instrumentNames).Contains("dekaf.broker.disconnects");
        await Assert.That(instrumentNames).Contains("dekaf.broker.request.failures");
        await Assert.That(instrumentNames).Contains("dekaf.broker.throttle.duration");
        await Assert.That(instrumentNames).Contains("dekaf.broker.requests");
        await Assert.That(instrumentNames).Contains("dekaf.broker.request.duration");
    }

    [Test]
    public async Task ConsumerPartitionBuffers_AreUpDownCountersWithUnits()
    {
        // Assigning to Instrument keeps the runtime type: a gauge would not be summed by backends.
        Instrument records = DekafMetrics.ConsumerPartitionBufferedRecords;
        Instrument size = DekafMetrics.ConsumerPartitionBufferedBytes;
        Instrument leader = DekafMetrics.ConsumerPartitionLeaderId;

        await Assert.That(records).IsTypeOf<ObservableUpDownCounter<long>>();
        await Assert.That(records.Unit).IsEqualTo("{record}");
        await Assert.That(size).IsTypeOf<ObservableUpDownCounter<long>>();
        await Assert.That(size.Unit).IsEqualTo("By");
        await Assert.That(leader).IsTypeOf<ObservableGauge<long>>();
    }

    [Test]
    public async Task DurationHistograms_AdviseBucketsInSeconds()
    {
        double[] conventionBuckets = [0.005, 0.01, 0.025, 0.05, 0.075, 0.1, 0.25, 0.5, 0.75, 1, 2.5, 5, 7.5, 10];
        double[] longBuckets = [.. conventionBuckets, 30, 60, 120, 300];

        await AssertBucketsAsync(DekafMetrics.OperationDuration, conventionBuckets);
        await AssertBucketsAsync(DekafMetrics.FetchDuration, conventionBuckets);
        await AssertBucketsAsync(DekafMetrics.RebalanceDuration, longBuckets);
        // Starts below the conventions' first bucket: a nearby broker answers within a millisecond.
        await AssertBucketsAsync(
            BrokerMetrics.RequestDuration,
            [0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60]);
        await AssertBucketsAsync(OutboxMetrics.PublishDuration, conventionBuckets);
        await AssertBucketsAsync(OutboxMetrics.CycleDuration, longBuckets);
        await AssertBucketsAsync(StreamsMetrics.CommitDuration, conventionBuckets);
    }

    [Test]
    public async Task ClientMetricTags_UseTheCurrentMessagingSystemAttribute()
    {
        var tags = DekafDiagnostics.ClientMetricTags(DekafDiagnostics.OperationNameSend, "orders")
            .ToDictionary(static tag => tag.Key, static tag => tag.Value);

        await Assert.That(tags.Count).IsEqualTo(3);
        await Assert.That(tags["messaging.system.name"]).IsEqualTo("kafka");
        await Assert.That(tags["messaging.operation.name"]).IsEqualTo("send");
        await Assert.That(tags["messaging.destination.name"]).IsEqualTo("orders");
    }

    private static async Task AssertBucketsAsync(Histogram<double> histogram, double[] expected)
    {
        await Assert.That(histogram.Unit).IsEqualTo("s");
        await Assert.That(histogram.Advice?.HistogramBucketBoundaries?.SequenceEqual(expected) ?? false).IsTrue();
    }
}
