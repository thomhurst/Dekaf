using System.Reflection;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// <see cref="ProducerOptions.MaxRecordsPerBatch"/> caps the records in one batch, like librdkafka's
/// <c>batch.num.messages</c> (#4804).
/// </summary>
public class MaxRecordsPerBatchTests
{
    private static ProducerOptions CreateOptions(int maxRecordsPerBatch)
    {
        return new ProducerOptions
        {
            BootstrapServers = new[] { "localhost:9092" },
            ClientId = "test-producer",
            BufferMemory = ulong.MaxValue,
            BatchSize = 1_000_000,
            // Long enough that no batch is sealed by linger during the test.
            LingerMs = 60_000,
            MaxRecordsPerBatch = maxRecordsPerBatch
        };
    }

    [Test]
    public async Task PartitionBatch_RejectsRecordPastTheLimit()
    {
        var batch = new PartitionBatch(new TopicPartition("test-topic", 0), CreateOptions(maxRecordsPerBatch: 3));
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int estimatedSize = PartitionBatch.EstimateRecordSize(0, 1, null, 0);

        for (int i = 0; i < 3; i++)
        {
            await Assert.That(batch.IsAtRecordCountLimit).IsFalse();
            await Assert.That(batch.CanFitEstimatedRecord(estimatedSize)).IsTrue();
            await Assert.That(Append(batch, timestamp + i, estimatedSize).Success).IsTrue();
        }

        await Assert.That(batch.IsAtRecordCountLimit).IsTrue();
        await Assert.That(batch.CanFitEstimatedRecord(estimatedSize)).IsFalse();
        await Assert.That(Append(batch, timestamp + 3, estimatedSize).Success).IsFalse();
        await Assert.That(batch.RecordCount).IsEqualTo(3);

        ReadyBatch? readyBatch = batch.Complete();
        await Assert.That(readyBatch!.RecordCount).IsEqualTo(3);
        readyBatch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
    }

    [Test]
    public async Task PartitionBatch_WithoutLimit_IsNeverAtRecordCountLimit()
    {
        var batch = new PartitionBatch(new TopicPartition("test-topic", 0), CreateOptions(maxRecordsPerBatch: 0));
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        int estimatedSize = PartitionBatch.EstimateRecordSize(0, 1, null, 0);

        for (int i = 0; i < 100; i++)
        {
            await Assert.That(Append(batch, timestamp + i, estimatedSize).Success).IsTrue();
        }

        await Assert.That(batch.IsAtRecordCountLimit).IsFalse();
        await Assert.That(batch.CanFitEstimatedRecord(estimatedSize)).IsTrue();

        ReadyBatch? readyBatch = batch.Complete();
        readyBatch!.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
    }

    [Test]
    public async Task Accumulator_SealsBatchAtLimit_WithoutWaitingForLinger()
    {
        await using var accumulator = new RecordAccumulator(CreateOptions(maxRecordsPerBatch: 3));
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        byte[] value = [1, 2, 3, 4];

        for (int i = 0; i < 7; i++)
        {
            bool appended = await accumulator.AppendFromSpansAsync(
                "test-topic",
                partition: 0,
                timestamp + i,
                ReadOnlySpan<byte>.Empty,
                keyIsNull: true,
                value,
                valueIsNull: false,
                headers: null,
                headerCount: 0,
                callback: null,
                CancellationToken.None,
                partitionCount: 1);
            await Assert.That(appended).IsTrue();
        }

        // Two full batches are ready; the seventh record waits in the open batch for linger.
        var sealedRecordCounts = new List<int>();
        while (accumulator.TryDrainBatch(out ReadyBatch? batch))
        {
            sealedRecordCounts.Add(batch.RecordCount);
            batch.CompleteSend(baseOffset: 0, DateTimeOffset.UtcNow);
        }

        await Assert.That(sealedRecordCounts).IsEquivalentTo([3, 3]);
        await Assert.That(accumulator.TryGetBatch("test-topic", 0, out PartitionBatch? openBatch)).IsTrue();
        await Assert.That(openBatch!.RecordCount).IsEqualTo(1);

        AccumulatorTestHelpers.PurgeUndelivered(accumulator);
    }

    [Test]
    public async Task Options_RejectNegativeValue()
    {
        await Assert.That(() => CreateOptions(maxRecordsPerBatch: -1)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task Builder_RejectsValueBelowOne(int maxRecordsPerBatch)
    {
        await Assert.That(() => Kafka.CreateProducer<string, string>().WithMaxRecordsPerBatch(maxRecordsPerBatch))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task Builder_SetsOption_AndDefaultsToNoLimit()
    {
        await using IKafkaProducer<string, string> limited = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithMaxRecordsPerBatch(200)
            .Build();
        await using IKafkaProducer<string, string> unlimited = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        await Assert.That(GetOptions(limited).MaxRecordsPerBatch).IsEqualTo(200);
        await Assert.That(GetOptions(unlimited).MaxRecordsPerBatch).IsEqualTo(0);
    }

    private static RecordAppendResult Append(PartitionBatch batch, long timestamp, int estimatedSize)
    {
        return batch.TryAppendFromSpans(
            timestamp,
            ReadOnlySpan<byte>.Empty,
            keyIsNull: true,
            new byte[] { 1 },
            valueIsNull: false,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            estimatedSize);
    }

    private static ProducerOptions GetOptions(IKafkaProducer<string, string> producer)
    {
        FieldInfo field = producer.GetType().GetField("_options", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find _options on {producer.GetType()}");
        return (ProducerOptions)field.GetValue(producer)!;
    }
}
