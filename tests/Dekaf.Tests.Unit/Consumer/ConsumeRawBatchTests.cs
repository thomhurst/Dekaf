using System.Text;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public class ConsumeRawBatchTests
{
    [Test]
    public async Task ConsumeRawRecord_Default_HasNoLeaderEpoch()
    {
        await Assert.That(default(ConsumeRawRecord).LeaderEpoch).IsNull();
    }

    [Test]
    public async Task ConsumeRawBatch_EnumeratesAllRecords()
    {
        // Arrange
        using PendingFetchData pending = CreatePendingFetchData("test-topic", partitionIndex: 0, baseOffset: 0, messageCount: 5);
        var batch = new ConsumeRawBatch(pending);

        // Act
        var results = new List<ConsumeRawRecord>();
        foreach (ConsumeRawRecord result in batch)
        {
            results.Add(result);
        }

        // Assert
        await Assert.That(results.Count).IsEqualTo(5);
    }

    [Test]
    public async Task ConsumeRawBatch_TopicAndPartition_AreCorrect()
    {
        using PendingFetchData pending = CreatePendingFetchData("my-topic", partitionIndex: 7, baseOffset: 100, messageCount: 1);
        var batch = new ConsumeRawBatch(pending);

        await Assert.That(batch.Topic).IsEqualTo("my-topic");
        await Assert.That(batch.Partition).IsEqualTo(7);
        await Assert.That(batch.TopicPartition).IsEqualTo(new TopicPartition("my-topic", 7));
    }

    [Test]
    public async Task ConsumeRawBatch_Count_MatchesRecordCount()
    {
        using PendingFetchData pending = CreatePendingFetchData("test-topic", partitionIndex: 0, baseOffset: 0, messageCount: 3);
        var batch = new ConsumeRawBatch(pending);

        // Enumerate to populate the count
        foreach (ConsumeRawRecord _ in batch)
        {
        }

        await Assert.That(batch.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ConsumeRawBatch_Records_HaveCorrectOffsets()
    {
        using PendingFetchData pending = CreatePendingFetchData("test-topic", partitionIndex: 0, baseOffset: 42, messageCount: 3);
        var batch = new ConsumeRawBatch(pending);

        var offsets = new List<long>();
        foreach (ConsumeRawRecord result in batch)
        {
            offsets.Add(result.Offset);
        }

        await Assert.That(offsets.Count).IsEqualTo(3);
        await Assert.That(offsets[0]).IsEqualTo(42);
        await Assert.That(offsets[1]).IsEqualTo(43);
        await Assert.That(offsets[2]).IsEqualTo(44);
    }

    [Test]
    public async Task ConsumeRawBatch_Records_HaveRawBytesWithoutDeserialization()
    {
        using PendingFetchData pending = CreatePendingFetchData("test-topic", partitionIndex: 0, baseOffset: 0, messageCount: 2);
        var batch = new ConsumeRawBatch(pending);

        var results = new List<ConsumeRawRecord>();
        foreach (ConsumeRawRecord result in batch)
        {
            results.Add(result);
        }

        // Verify raw bytes match what was put in
        await Assert.That(Encoding.UTF8.GetString(results[0].Key.Span)).IsEqualTo("key-0");
        await Assert.That(Encoding.UTF8.GetString(results[0].Value.Span)).IsEqualTo("value-0");
        await Assert.That(Encoding.UTF8.GetString(results[1].Key.Span)).IsEqualTo("key-1");
        await Assert.That(Encoding.UTF8.GetString(results[1].Value.Span)).IsEqualTo("value-1");
        await Assert.That(results[0].IsKeyNull).IsFalse();
        await Assert.That(results[0].IsValueNull).IsFalse();
    }

    [Test]
    public async Task ConsumeRawBatch_Records_ExposeZeroCopyHeadersAndLeaderEpoch()
    {
        byte[] expectedValue = "trace-value"u8.ToArray();
        Header[] headers = new[]
        {
            new Header("trace-id", expectedValue),
            new Header("nullable", value: null)
        };
        Record[] records = new[]
        {
            new Record
            {
                OffsetDelta = 0,
                Key = "key"u8.ToArray(),
                Value = "value"u8.ToArray(),
                Headers = headers,
                HeaderCount = headers.Length
            }
        };
        var recordBatch = new RecordBatch
        {
            BaseOffset = 10,
            PartitionLeaderEpoch = 7,
            Records = records
        };
        using var pending = PendingFetchData.Create("test-topic", 0, [recordBatch]);
        pending.EagerParseAll();
        var batch = new ConsumeRawBatch(pending);

        using ConsumeRawBatch.Enumerator enumerator = batch.GetEnumerator();
        await Assert.That(enumerator.MoveNext()).IsTrue();
        ConsumeRawRecord record = enumerator.Current;

        await Assert.That(record.LeaderEpoch).IsEqualTo(7);
        await Assert.That(record.Headers.Length).IsEqualTo(2);
        await Assert.That(record.Headers.Span[0].Key).IsEqualTo("trace-id");
        await Assert.That(record.Headers.Span[0].Value.Span.SequenceEqual(expectedValue)).IsTrue();
        await Assert.That(record.Headers.Span[1].IsValueNull).IsTrue();
    }

    [Test]
    public async Task ConsumeRawBatch_PartitionEofMarker_IsEmptyAndCarriesOffset()
    {
        using var pending = PendingFetchData.CreatePartitionEof("test-topic", 3, 42);
        var batch = new ConsumeRawBatch(pending);

        await Assert.That(batch.TopicPartition).IsEqualTo(new TopicPartition("test-topic", 3));
        await Assert.That(batch.IsPartitionEof).IsTrue();
        await Assert.That(batch.PartitionEofOffset).IsEqualTo(42);
        using ConsumeRawBatch.Enumerator records = batch.GetEnumerator();
        await Assert.That(records.MoveNext()).IsFalse();
    }

    [Test]
    public async Task ConsumeRawBatch_EmptyBatch_YieldsNoRecords()
    {
        using var pending = PendingFetchData.Create("test-topic", 0, Array.Empty<RecordBatch>());
        pending.EagerParseAll();

        var batch = new ConsumeRawBatch(pending);

        int count = 0;
        foreach (ConsumeRawRecord _ in batch)
        {
            count++;
        }

        await Assert.That(count).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumeRawBatch_NullKeyAndValue_FlagsAreCorrect()
    {
        Record[] records = new[]
        {
            new Record
            {
                OffsetDelta = 0,
                TimestampDelta = 0,
                Key = ReadOnlyMemory<byte>.Empty,
                Value = ReadOnlyMemory<byte>.Empty,
                IsKeyNull = true,
                IsValueNull = true,
                Headers = null,
                HeaderCount = 0,
            }
        };

        var recordBatch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Records = records,
        };

        using var pending = PendingFetchData.Create("test-topic", 0, new List<RecordBatch> { recordBatch });
        pending.EagerParseAll();

        var batch = new ConsumeRawBatch(pending);

        var results = new List<ConsumeRawRecord>();
        foreach (ConsumeRawRecord result in batch)
        {
            results.Add(result);
        }

        await Assert.That(results.Count).IsEqualTo(1);
        await Assert.That(results[0].IsKeyNull).IsTrue();
        await Assert.That(results[0].IsValueNull).IsTrue();
        await Assert.That(results[0].Key.Length).IsEqualTo(0);
        await Assert.That(results[0].Value.Length).IsEqualTo(0);
    }

    [Test]
    public async Task ConsumeRawBatch_RemainsCompletedAfterPartitionReturns()
    {
        using PendingFetchData pending = CreatePendingFetchData("test-topic", partitionIndex: 0, baseOffset: 0, messageCount: 3);
        var assignmentEpoch = new BatchIterationEpoch();
        bool canContinue = true;
        var batch = new ConsumeRawBatch(
            pending,
            new BatchIterationGuard(assignmentEpoch, assignmentEpoch.Version,
                _ => canContinue ? BatchIterationStatus.Continue : BatchIterationStatus.Stopped));

        using ConsumeRawBatch.Enumerator enumerator = batch.GetEnumerator();

        await Assert.That(enumerator.MoveNext()).IsTrue();
        canContinue = false;
        assignmentEpoch.Invalidate();

        await Assert.That(enumerator.MoveNext()).IsFalse();
        canContinue = true;
        assignmentEpoch.Invalidate();
        await Assert.That(enumerator.MoveNext()).IsFalse();
        await Assert.That(batch.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumeRawBatch_ChecksPartitionMembershipOncePerEnumeration()
    {
        using PendingFetchData pending = CreatePendingFetchData(
            "test-topic",
            partitionIndex: 0,
            baseOffset: 0,
            messageCount: 3);
        var assignmentEpoch = new BatchIterationEpoch();
        int membershipChecks = 0;
        var batch = new ConsumeRawBatch(
            pending,
            new BatchIterationGuard(
                assignmentEpoch,
                assignmentEpoch.Version,
                _ =>
                {
                    membershipChecks++;
                    return BatchIterationStatus.Continue;
                }));

        foreach (ConsumeRawRecord _ in batch)
        {
        }

        await Assert.That(batch.Count).IsEqualTo(3);
        await Assert.That(membershipChecks).IsEqualTo(1);
    }

    [Test]
    public async Task ConsumeRawBatch_UnrelatedEpochChange_DoesNotDropRecord()
    {
        using PendingFetchData pending = CreatePendingFetchData(
            "test-topic",
            partitionIndex: 0,
            baseOffset: 0,
            messageCount: 2);
        var assignmentEpoch = new BatchIterationEpoch();
        int membershipChecks = 0;
        var batch = new ConsumeRawBatch(
            pending,
            new BatchIterationGuard(
                assignmentEpoch,
                assignmentEpoch.Version,
                _ =>
                {
                    membershipChecks++;
                    return BatchIterationStatus.Continue;
                }));
        using ConsumeRawBatch.Enumerator enumerator = batch.GetEnumerator();

        await Assert.That(enumerator.MoveNext()).IsTrue();
        assignmentEpoch.Invalidate();

        await Assert.That(enumerator.MoveNext()).IsTrue();
        await Assert.That(enumerator.Current.Offset).IsEqualTo(1);
        await Assert.That(batch.Count).IsEqualTo(2);
        await Assert.That(membershipChecks).IsEqualTo(2);
    }

    /// <summary>
    /// Creates a PendingFetchData with a single RecordBatch containing the specified number of records.
    /// </summary>
    private static PendingFetchData CreatePendingFetchData(string topic, int partitionIndex, long baseOffset, int messageCount)
    {
        var records = new Record[messageCount];
        for (int i = 0; i < messageCount; i++)
        {
            byte[] key = Encoding.UTF8.GetBytes($"key-{i}");
            byte[] value = Encoding.UTF8.GetBytes($"value-{i}");

            records[i] = new Record
            {
                OffsetDelta = i,
                TimestampDelta = i * 1000,
                Key = key,
                Value = value,
                IsKeyNull = false,
                IsValueNull = false,
                Headers = null,
                HeaderCount = 0,
            };
        }

        var recordBatch = new RecordBatch
        {
            BaseOffset = baseOffset,
            BaseTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Records = records,
        };

        var pending = PendingFetchData.Create(topic, partitionIndex, new List<RecordBatch> { recordBatch });
        pending.EagerParseAll();
        return pending;
    }
}
