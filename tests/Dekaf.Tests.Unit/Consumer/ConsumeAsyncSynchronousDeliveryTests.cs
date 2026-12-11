using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// The <c>ConsumeAsync</c> stream delivers every record after the first of a fetch without
/// resuming its async iterator (issue #5066). These tests cover each case where that synchronous
/// path hands control back to the iterator: a due poll refresh, a seek at the yield point, a
/// deserializer failure, and a record filter that rejects records. The poll refresh test also covers
/// asynchronous deserializers, which never take the synchronous path.
/// </summary>
public sealed class ConsumeAsyncSynchronousDeliveryTests
{
    private const string Topic = "fast-path-topic";
    private const int Partition = 0;

    [Test]
    public async Task ConsumeAsync_FetchLongerThanPollRefreshInterval_DeliversEveryRecordInOrder()
    {
        // 100 records cross the 32-record poll refresh three times.
        const int RecordCount = 100;
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            OffsetCommitMode.Auto,
            Serializers.String,
            recordFilter: null,
            CreateFetch(0, RecordCount));

        var offsets = new List<long>();
        var values = new List<string>();
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellation.Token))
        {
            offsets.Add(result.Offset);
            values.Add(result.Value);
            if (offsets.Count == RecordCount)
            {
                break;
            }
        }

        await Assert.That(offsets).IsEquivalentTo(Enumerable.Range(0, RecordCount).Select(i => (long)i));
        await Assert.That(values[57]).IsEqualTo("value-57");
        // The position follows every delivered record, including those the iterator never saw.
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, Partition))).IsEqualTo(RecordCount);
    }

    [Test]
    public async Task ConsumeAsync_SeekAtYieldPointMidFetch_StopsReadingTheClearedFetch()
    {
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            OffsetCommitMode.Manual,
            Serializers.String,
            recordFilter: null,
            CreateFetch(0, 10));

        var offsets = new List<long>();
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellation.Token))
        {
            offsets.Add(result.Offset);
            if (result.Offset == 3)
            {
                consumer.Seek(new TopicPartitionOffset(Topic, Partition, 42));
                cancellation.Cancel();
            }
        }

        await Assert.That(offsets).IsEquivalentTo([0L, 1L, 2L, 3L]);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, Partition))).IsEqualTo(42);
    }

    [Test]
    public async Task ConsumeAsync_DeserializerThrowsMidFetch_ThrowsAndRewindsToFailedRecord()
    {
        var valueDeserializer = new FailingAtValueDeserializer("value-5");
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            OffsetCommitMode.Manual,
            valueDeserializer,
            recordFilter: null,
            CreateFetch(0, 10));

        var offsets = new List<long>();
        RecordDeserializationException? failure = null;
        await using (IAsyncEnumerator<ConsumeResult<string, string>> enumerator = consumer.ConsumeAsync().GetAsyncEnumerator())
        {
            try
            {
                while (await enumerator.MoveNextAsync())
                {
                    offsets.Add(enumerator.Current.Offset);
                }
            }
            catch (RecordDeserializationException ex)
            {
                failure = ex;
            }

            // A failed stream is finished, as a compiler-generated iterator would be.
            await Assert.That(await enumerator.MoveNextAsync()).IsFalse();
        }

        await Assert.That(offsets).IsEquivalentTo([0L, 1L, 2L, 3L, 4L]);
        await Assert.That(failure).IsNotNull();
        await Assert.That(failure!.Offset).IsEqualTo(5);
        await Assert.That(consumer.GetPosition(new TopicPartition(Topic, Partition))).IsEqualTo(5);
    }

    [Test]
    public async Task ConsumeAsync_FilterRejectsRecordsMidFetch_DeliversOnlyAcceptedRecords()
    {
        // Rejecting every third record mid-fetch, across a poll refresh, hands each filtered
        // record back to the iterator.
        const int RecordCount = 70;
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            OffsetCommitMode.Auto,
            Serializers.String,
            new OffsetFilter(offset => offset % 3 != 1),
            CreateFetch(0, RecordCount));

        long[] expected = Enumerable.Range(0, RecordCount)
            .Where(i => i % 3 != 1)
            .Select(i => (long)i)
            .ToArray();
        var offsets = new List<long>();
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellation.Token))
        {
            offsets.Add(result.Offset);
            if (offsets.Count == expected.Length)
            {
                break;
            }
        }

        await Assert.That(offsets).IsEquivalentTo(expected);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ConsumeAsync_FetchLongerThanPollRefreshInterval_RefreshesThePollEveryInterval(bool asyncValueDeserializer)
    {
        // A grouped consumer must keep recording polls while it drains a long fetch, or it
        // exceeds MaxPollIntervalMs and loses its assignment while consuming continuously.
        const int RecordCount = 100;
        using var cancellation = new CancellationTokenSource();
        await using KafkaConsumer<string, string> consumer = CreateConsumer(
            OffsetCommitMode.Manual,
            Serializers.String,
            recordFilter: null,
            CreateFetch(0, RecordCount),
            groupId: "fast-path-group",
            asyncValueDeserializer: asyncValueDeserializer ? new AsyncStringDeserializer() : null);
        object coordinator = GetField(consumer, "_coordinator");
        long pollsBefore = GetPollVersion(coordinator);

        int delivered = 0;
        await foreach (ConsumeResult<string, string> result in consumer.ConsumeAsync(cancellation.Token))
        {
            await Assert.That(result.Value).IsEqualTo($"value-{delivered}");
            if (++delivered == RecordCount)
            {
                break;
            }
        }

        // One refresh per 32 records: at records 32, 64 and 96.
        await Assert.That(GetPollVersion(coordinator) - pollsBefore)
            .IsGreaterThanOrEqualTo(RecordCount / KafkaConsumer<string, string>.PollRefreshRecordInterval);
    }

    private static KafkaConsumer<string, string> CreateConsumer(
        OffsetCommitMode offsetCommitMode,
        IDeserializer<string> valueDeserializer,
        IConsumerRecordFilter? recordFilter,
        PendingFetchData fetch,
        string? groupId = null,
        IAsyncDeserializer<string>? asyncValueDeserializer = null)
    {
        var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions
            {
                BootstrapServers = ["localhost:9092"],
                GroupId = groupId,
                OffsetCommitMode = offsetCommitMode,
                QueuedMinMessages = 1,
                RecordFilter = recordFilter,
            },
            Serializers.String,
            valueDeserializer,
            asyncValueDeserializer: asyncValueDeserializer);

        consumer.Assign(new TopicPartition(Topic, Partition));
        SetField(consumer, "_initialized", true);
        var fetchPositions = (ConcurrentDictionary<TopicPartition, long>)GetField(consumer, "_fetchPositions");
        fetchPositions[new TopicPartition(Topic, Partition)] = 0;
        typeof(KafkaConsumer<string, string>)
            .GetMethod("EnqueuePendingFetch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(consumer, [fetch]);
        return consumer;
    }

    private static PendingFetchData CreateFetch(long baseOffset, int count)
    {
        var records = new Record[count];
        for (int index = 0; index < count; index++)
        {
            records[index] = new Record
            {
                OffsetDelta = index,
                TimestampDelta = 0,
                Key = Encoding.UTF8.GetBytes($"key-{index}"),
                IsKeyNull = false,
                Value = Encoding.UTF8.GetBytes($"value-{index}"),
                IsValueNull = false,
                Headers = null,
                HeaderCount = 0,
            };
        }

        var batch = new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = 1_700_000_000_000L,
            Attributes = 0,
            LastOffsetDelta = count - 1,
            Records = records,
        };
        return PendingFetchData.Create(Topic, Partition, [batch]);
    }

    private static object GetField(KafkaConsumer<string, string> consumer, string name)
    {
        return typeof(KafkaConsumer<string, string>)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(consumer)!;
    }

    private static long GetPollVersion(object coordinator)
    {
        return (long)coordinator.GetType()
            .GetField("_pollVersion", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(coordinator)!;
    }

    private static void SetField(KafkaConsumer<string, string> consumer, string name, object value)
    {
        typeof(KafkaConsumer<string, string>)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(consumer, value);
    }

    private sealed class FailingAtValueDeserializer(string failingValue) : IDeserializer<string>
    {
        public string Deserialize(ReadOnlyMemory<byte> data, SerializationContext context)
        {
            string value = Encoding.UTF8.GetString(data.Span);
            if (value == failingValue)
            {
                throw new InvalidOperationException("Expected deserializer failure.");
            }

            return value;
        }
    }

    private sealed class AsyncStringDeserializer : IAsyncDeserializer<string>
    {
        public ValueTask<string> DeserializeAsync(
            ReadOnlyMemory<byte> data,
            SerializationContext context,
            CancellationToken cancellationToken = default)
        {
            return new ValueTask<string>(Encoding.UTF8.GetString(data.Span));
        }
    }

    private sealed class OffsetFilter(Func<long, bool> accept) : IConsumerRecordFilter
    {
        public bool ShouldDeserialize(scoped in ConsumerRecordFilterContext context)
        {
            return accept(context.Offset);
        }
    }
}
