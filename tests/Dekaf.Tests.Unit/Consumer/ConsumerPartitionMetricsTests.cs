using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>Per-partition fetch state, buffer, commit and leader gauges (#4402).</summary>
public sealed class ConsumerPartitionMetricsTests
{
    private const string Prefix = "dekaf.consumer.partition.";
    private const int RecordsPerFetch = 3;
    private const int BatchLength = 200;

    [Test]
    public async Task FetchWithRecords_ReportsActiveAndCountsTheRecordsUntilTheyAreReleased()
    {
        await using var harness = new Harness(() => CreateResponse(records: true));

        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.NotStarted);

        List<PendingFetchData> pendingItems = (await harness.FetchAsync())!;

        PartitionFetchSnapshot buffered = harness.Snapshot;
        await Assert.That(buffered.Status).IsEqualTo(PartitionFetchStatus.Active);
        await Assert.That(buffered.BufferedRecords).IsEqualTo(RecordsPerFetch);
        await Assert.That(buffered.BufferedBytes).IsEqualTo(BatchLength + 12);
        await Assert.That(buffered.LeaderId).IsEqualTo(1);

        // A second Dispose must not release the records twice.
        pendingItems[0].Dispose();
        pendingItems[0].Dispose();

        await Assert.That(harness.Snapshot.BufferedRecords).IsEqualTo(0);
        await Assert.That(harness.Snapshot.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    public async Task Prefetch_CountsRecordsWaitingInThePrefetchBuffer()
    {
        await using var harness = new Harness(() => CreateResponse(records: true));

        await harness.PrefetchAsync();

        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Active);
        await Assert.That(harness.Snapshot.BufferedRecords).IsEqualTo(RecordsPerFetch);

        harness.Consumer.Unassign();
        harness.Consumer.IncrementalAssign([new TopicPartitionOffset(harness.Topic, 0, 0)]);

        await Assert.That(harness.Snapshot.BufferedRecords).IsEqualTo(0);
    }

    [Test]
    public async Task RecordsOfAnEndedAssignment_AreNotReleasedFromTheNextOne()
    {
        await using var harness = new Harness(() => CreateResponse(records: true));
        List<PendingFetchData> oldItems = (await harness.FetchAsync())!;

        harness.Consumer.Unassign();
        await Assert.That(harness.Consumer.ObservePartitionFetchStates()).IsEmpty();

        harness.Consumer.IncrementalAssign([new TopicPartitionOffset(harness.Topic, 0, 0)]);
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.NotStarted);

        oldItems[0].Dispose();

        await Assert.That(harness.Snapshot.BufferedRecords).IsEqualTo(0);
        await Assert.That(harness.Snapshot.BufferedBytes).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task PartitionError_ReportsBackoffUntilAFetchSucceeds(bool prefetch)
    {
        ErrorCode error = ErrorCode.KafkaStorageError;
        await using var harness = new Harness(() => CreateResponse(error: error));

        await harness.FetchAsync(prefetch);
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Backoff);

        error = ErrorCode.None;
        await harness.FetchAsync(prefetch);
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Active);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task UnreachableLeader_ReportsBackoffAndTimeSinceLastFetchGrows(bool prefetch)
    {
        await using var harness = new Harness(static () => throw new IOException("broker is down"));
        TimeSpan before = harness.Snapshot.TimeSinceProgress;

        await harness.FetchWithErrorHandlingAsync(prefetch);

        PartitionFetchSnapshot after = harness.Snapshot;
        await Assert.That(after.Status).IsEqualTo(PartitionFetchStatus.Backoff);
        await Assert.That(after.TimeSinceProgress).IsGreaterThan(before);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RequestFailureOfAnEndedAssignment_IsNotReportedByTheNextOne(bool prefetch, bool incremental)
    {
        Harness? current = null;
        await using var harness = new Harness(() =>
        {
            // The partition is unassigned and assigned again while the request is in flight.
            if (incremental)
            {
                current!.Consumer.IncrementalUnassign([current.Partition]);
            }
            else
            {
                current!.Consumer.Unassign();
            }

            current.Consumer.IncrementalAssign([new TopicPartitionOffset(current.Topic, 0, 0)]);
            throw new IOException("broker is down");
        });
        current = harness;
        PartitionFetchState oldState = harness.GetState();

        await harness.FetchWithErrorHandlingAsync(prefetch);

        await Assert.That(harness.GetState()).IsNotSameReferenceAs(oldState);
        await Assert.That(harness.GetState().LastFetchFailed).IsFalse();
    }

    [Test]
    public async Task EmptyFetch_IsActiveButDoesNotResetTimeSinceLastFetch()
    {
        bool records = false;
        await using var harness = new Harness(() => CreateResponse(records: records));
        PartitionFetchState state = harness.GetState();
        FieldInfo progress = typeof(PartitionFetchState)
            .GetField("_lastProgressTimestamp", BindingFlags.NonPublic | BindingFlags.Instance)!;
        progress.SetValue(state, 0L);

        await harness.FetchAsync();
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Active);
        await Assert.That((long)progress.GetValue(state)!).IsEqualTo(0);

        records = true;
        (await harness.FetchAsync())![0].Dispose();
        await Assert.That((long)progress.GetValue(state)!).IsGreaterThan(0);
    }

    [Test]
    public async Task UnavailableLeader_ReportsWaitingForLeaderAndNoLeaderId()
    {
        await using var harness = new Harness(() => CreateResponse(), leaderId: -1);

        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.WaitingForLeader);
        await Assert.That(harness.Snapshot.LeaderId).IsEqualTo(-1);
    }

    [Test]
    public async Task PausedPartition_ReportsPausedUntilResumed()
    {
        await using var harness = new Harness(() => CreateResponse());
        await harness.FetchAsync();

        harness.Consumer.Pause(harness.Partition);
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Paused);

        harness.Consumer.Resume(harness.Partition);
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Active);
    }

    [Test]
    [Arguments(null)]
    [Arguments(-1L)]
    [Arguments(-2L)]
    public async Task UnknownFetchPosition_ReportsResolvingPosition(long? position)
    {
        await using var harness = new Harness(() => CreateResponse());
        ConcurrentDictionary<TopicPartition, long> positions = harness.GetField<ConcurrentDictionary<TopicPartition, long>>("_fetchPositions");
        positions.TryRemove(harness.Partition, out _);
        if (position is { } sentinel)
        {
            positions[harness.Partition] = sentinel;
        }

        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.ResolvingPosition);
    }

    [Test]
    public async Task PendingFetchClear_ReportsStoppingAndEpochResetTakesPrecedence()
    {
        await using var harness = new Harness(() => CreateResponse());
        harness.GetField<ConcurrentDictionary<TopicPartition, long>>("_coordinatorRevokedPartitionsPendingFetchClear")
            [harness.Partition] = 1;
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.Stopping);

        harness.GetField<ConcurrentDictionary<TopicPartition, (long EndOffset, int Epoch)>>("_pendingDivergingEpochResets")
            [harness.Partition] = (0, 1);
        await Assert.That(harness.Status).IsEqualTo(PartitionFetchStatus.ValidatingEpoch);
    }

    [Test]
    public async Task CommittedOffset_IsForgottenWithTheAssignmentOrTheReplacedLog()
    {
        await using var harness = new Harness(() => CreateResponse());
        harness.MarkCommitted(2);
        await Assert.That(harness.Snapshot.CommittedOffset).IsEqualTo(2);

        harness.GetState().ClearLogOffsets();
        await Assert.That(harness.Snapshot.CommittedOffset).IsNull();

        harness.MarkCommitted(3);
        harness.Consumer.Unassign();
        harness.Consumer.IncrementalAssign([new TopicPartitionOffset(harness.Topic, 0, 0)]);
        await Assert.That(harness.Snapshot.CommittedOffset).IsNull();
    }

    [Test]
    public async Task Gauges_ReportTaggedValuesAndStopAfterDispose()
    {
        // A commit is recorded by MarkOffsetCommitted; its integration test commits to a broker.
        await using var harness = new Harness(() => CreateResponse(records: true));
        var samples = new ConcurrentDictionary<string, double>();
        using MeterListener listener = CreateListener(harness.Topic, samples);
        List<PendingFetchData> pendingItems = (await harness.FetchAsync())!;

        listener.RecordObservableInstruments();
        await Assert.That(samples.ContainsKey(Prefix + "committed_offset")).IsFalse();

        harness.MarkCommitted(2);
        listener.RecordObservableInstruments();

        await Assert.That(samples[Prefix + "fetch_state"]).IsEqualTo(1);
        await Assert.That(samples[Prefix + "time_since_last_fetch"]).IsGreaterThanOrEqualTo(0);
        await Assert.That(samples[Prefix + "buffered_records"]).IsEqualTo(RecordsPerFetch);
        await Assert.That(samples[Prefix + "buffered_bytes"]).IsEqualTo(BatchLength + 12);
        await Assert.That(samples[Prefix + "committed_offset"]).IsEqualTo(2);
        await Assert.That(samples[Prefix + "leader_id"]).IsEqualTo(1);

        pendingItems[0].Dispose();
        await harness.Consumer.DisposeAsync();
        samples.Clear();
        listener.RecordObservableInstruments();
        await Assert.That(samples).IsEmpty();
    }

    private static MeterListener CreateListener(string topic, ConcurrentDictionary<string, double> samples)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = static (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName
                    && instrument.Name.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Add(instrument, value, tags));
        listener.Start();
        return listener;

        void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            bool topicMatches = false;
            bool partitionMatches = false;
            foreach (KeyValuePair<string, object?> tag in tags)
            {
                topicMatches |= tag.Key == "messaging.destination.name" && Equals(tag.Value, topic);
                partitionMatches |= tag.Key == "messaging.destination.partition.id" && Equals(tag.Value, "0");
            }

            if (topicMatches && partitionMatches)
            {
                samples[instrument.Name] = value;
            }
        }
    }

    private static FetchResponsePartition CreateResponse(bool records = false, ErrorCode error = ErrorCode.None)
    {
        return new FetchResponsePartition
        {
            PartitionIndex = 0,
            ErrorCode = error,
            HighWatermark = RecordsPerFetch,
            Records = records
                ?
                [
                    new RecordBatch
                    {
                        BaseOffset = 0,
                        BatchLength = BatchLength,
                        LastOffsetDelta = RecordsPerFetch - 1,
                        Records = Enumerable.Range(0, RecordsPerFetch)
                            .Select(static i => new Record { OffsetDelta = i, Value = "value"u8.ToArray() })
                            .ToArray()
                    }
                ]
                : null
        };
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly MetadataManager _metadataManager;

        public Harness(Func<FetchResponsePartition> respond, int leaderId = 1)
        {
            IConnectionPool pool = Substitute.For<IConnectionPool>();
            IKafkaConnection connection = Substitute.For<IKafkaConnection>();
            connection.SendAsync<FetchRequest, FetchResponse>(
                    Arg.Any<FetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
                .Returns(_ => ValueTask.FromResult(new FetchResponse
                {
                    Responses = [new FetchResponseTopic { Topic = Topic, Partitions = [respond()] }]
                }));
            pool.GetConnectionByIndexAsync(1, Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(connection));

            _metadataManager = new MetadataManager(pool, ["localhost:9092"]);
            _metadataManager.SetApiVersion(
                ApiKey.Fetch, FetchRequest.LowestSupportedVersion, FetchRequest.HighestSupportedVersion);
            _metadataManager.Metadata.Update(new MetadataResponse
            {
                ClusterId = "test-cluster",
                ControllerId = 1,
                Brokers = [new BrokerMetadata { NodeId = 1, Host = "broker-1", Port = 9093 }],
                Topics =
                [
                    new TopicMetadata
                    {
                        ErrorCode = ErrorCode.None,
                        Name = Topic,
                        Partitions =
                        [
                            new PartitionMetadata
                            {
                                ErrorCode = ErrorCode.None,
                                PartitionIndex = 0,
                                LeaderId = leaderId,
                                LeaderEpoch = 5,
                                ReplicaNodes = [1],
                                IsrNodes = [1]
                            }
                        ]
                    }
                ]
            });
            Consumer = new KafkaConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    RetryBackoffMs = 1,
                    RetryBackoffMaxMs = 1
                },
                Serializers.String,
                Serializers.String,
                pool,
                _metadataManager);
            Consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        }

        // Unique, because the gauges report every consumer in the test process.
        public string Topic
        {
            get;
        } = $"partition-metrics-{Guid.NewGuid():N}";

        public TopicPartition Partition => new(Topic, 0);

        public KafkaConsumer<string, string> Consumer
        {
            get;
        }

        public PartitionFetchSnapshot Snapshot => Consumer.ObservePartitionFetchStates().Single();

        public PartitionFetchStatus Status => Snapshot.Status;

        public PartitionFetchState GetState()
        {
            return GetField<ConcurrentDictionary<TopicPartition, PartitionFetchState>>("_partitionFetchStates")[Partition];
        }

        public T GetField<T>(string name)
        {
            return (T)typeof(KafkaConsumer<string, string>)
                .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(Consumer)!;
        }

        public ValueTask<List<PendingFetchData>?> FetchAsync()
        {
            return (ValueTask<List<PendingFetchData>?>)Invoke(
                "FetchFromBrokerAsync", 1, Partitions, Epoch, CancellationToken.None);
        }

        public ValueTask PrefetchAsync()
        {
            return (ValueTask)Invoke(
                "PrefetchFromBrokerAsync", 1, Partitions, 0, 1, 0, Epoch, CancellationToken.None);
        }

        public async Task FetchAsync(bool prefetch)
        {
            if (prefetch)
            {
                await PrefetchAsync();
            }
            else
            {
                await FetchAsync();
            }
        }

        public Task FetchWithErrorHandlingAsync(bool prefetch)
        {
            return prefetch
                ? (Task)Invoke("PrefetchFromBrokerWithErrorHandlingAsync", 1, Partitions, 0, 1, 0, Epoch, CancellationToken.None, CancellationToken.None)
                : (Task)Invoke("FetchFromBrokerWithErrorHandlingAsync", 1, Partitions, Epoch, CancellationToken.None, CancellationToken.None);
        }

        public void MarkCommitted(long offset)
        {
            typeof(KafkaConsumer<string, string>)
                .GetMethod("MarkOffsetCommitted", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(Consumer, [Partition, 0L, offset, -1, null, -1L]);
        }

        public async ValueTask DisposeAsync()
        {
            await Consumer.DisposeAsync();
            await _metadataManager.DisposeAsync();
        }

        private List<TopicPartition> Partitions => [Partition];

        private int Epoch => GetField<int>("_fetchBufferEpoch");

        private object Invoke(string method, params object[] arguments)
        {
            return typeof(KafkaConsumer<string, string>)
                .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(Consumer, arguments)!;
        }
    }
}
