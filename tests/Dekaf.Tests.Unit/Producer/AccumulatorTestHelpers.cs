using System.Diagnostics.Metrics;
using System.Reflection;
using Dekaf.Diagnostics;
using Dekaf.Metadata;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Shared reflection helpers for tests that drive RecordAccumulator internals.
/// RecordAccumulatorTests and KafkaProducerFastPathTests carry older private copies of
/// the same batch-sealing dance; new tests should use this instead of adding a fourth.
/// </summary>
internal static class AccumulatorTestHelpers
{
    /// <summary>
    /// Suppresses the app-limited immediate-seal bypass (#2510) for the accumulator's
    /// remaining lifetime by holding it in a bulk produce scope (the scope is deliberately
    /// never disposed). Tests that use a sole awaited append as setup and then reach into
    /// the still-open CurrentBatch (or expect the linger loop to own the seal) call this
    /// right after constructing the accumulator; without it the bypass seals the batch at
    /// append and CurrentBatch is already null.
    /// </summary>
    public static void KeepBatchesOpenDespiteAppLimitedBypass(RecordAccumulator accumulator)
    {
        _ = accumulator.EnterBulkProduceScope();
    }

    /// <summary>
    /// Fails the batches a test leaves queued or drained. Call it before disposing an accumulator
    /// that has no sender: nothing else takes a drained batch out of the pipeline, so disposal
    /// would wait its full 5 s for it. Slow tests also lengthen Stryker's per-mutant timeouts,
    /// which are based on the summed duration of the covering tests (#4593).
    /// </summary>
    public static void PurgeUndelivered(RecordAccumulator accumulator)
    {
        accumulator.Purge(
            PurgeOptions.Queue | PurgeOptions.InFlight,
            new ObjectDisposedException(nameof(RecordAccumulator)));
    }

    /// <summary>
    /// Appends one null-key/null-value record carrying a freshly rented completion source
    /// (an awaited produce). Returns the append result.
    /// </summary>
    public static bool AppendAwaitedNullRecord(
        RecordAccumulator accumulator,
        ValueTaskSourcePool<RecordMetadata> pool,
        string topic,
        int partition = 0)
    {
        return accumulator.TryAppendWithCompletion(
            topic,
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            pool.Rent());
    }

    /// <summary>
    /// Reads a private instance field via reflection.
    /// </summary>
    public static T GetPrivateField<T>(object instance, string fieldName)
    {
        FieldInfo field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {instance.GetType().Name}.");
        return (T)field.GetValue(instance)!;
    }

    /// <summary>
    /// Appends one null-key/null-value record. Returns the raw ValueTask so callers can
    /// either await it or inspect IsCompleted (a pending result means the append queued
    /// behind BufferMemory backpressure).
    /// </summary>
    public static ValueTask<bool> AppendNullRecordAsync(
        RecordAccumulator accumulator,
        string topic,
        int partition = 0,
        int partitionCount = 1)
    {
        return accumulator.AppendAsync(
            topic,
            partition,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PooledMemory.Null,
            PooledMemory.Null,
            headers: null,
            headerCount: 0,
            completionSource: null,
            callback: null,
            CancellationToken.None,
            partitionCount);
    }

    /// <summary>
    /// Writes a private instance field via reflection.
    /// </summary>
    public static void SetPrivateField(object instance, string fieldName, object? value)
    {
        FieldInfo field = instance.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {instance.GetType().Name}.");
        field.SetValue(instance, value);
    }

    /// <summary>
    /// Runs the accumulator's flush-mode batch sweep without waiting for delivery.
    /// </summary>
    public static ValueTask SealAllAsync(RecordAccumulator accumulator)
    {
        MethodInfo method = typeof(RecordAccumulator).GetMethod(
            "SealBatchesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("SealBatchesAsync was not found.");
        return (ValueTask)method.Invoke(accumulator, [true, CancellationToken.None])!;
    }

    /// <summary>
    /// Seals the partition's current batch via reflection and returns the ReadyBatch.
    /// </summary>
    public static ReadyBatch CompleteCurrentBatch(RecordAccumulator accumulator, string topic, int partition = 0)
    {
        var topicPartition = new TopicPartition(topic, partition);

        FieldInfo? dequesField = typeof(RecordAccumulator).GetField("_partitionDeques",
            BindingFlags.NonPublic | BindingFlags.Instance);
        object deques = dequesField!.GetValue(accumulator)!;

        MethodInfo? tryGetValueMethod = deques.GetType().GetMethod("TryGetValue");
        object[] parameters = new object[] { topicPartition, null! };
        tryGetValueMethod!.Invoke(deques, parameters);
        object partitionDeque = parameters[1]
            ?? throw new InvalidOperationException($"No partition deque exists for {topicPartition}; append a record first.");
        FieldInfo? currentBatchField = partitionDeque.GetType().GetField("CurrentBatch");
        object partitionBatch = currentBatchField!.GetValue(partitionDeque)
            ?? throw new InvalidOperationException($"Partition deque for {topicPartition} has no current batch.");

        MethodInfo? completeMethod = partitionBatch.GetType().GetMethod("Complete");
        return (ReadyBatch)completeMethod!.Invoke(partitionBatch, null)!;
    }

    /// <summary>
    /// Creates a MetadataManager with a single broker leading every partition of the topic.
    /// </summary>
    public static MetadataManager CreateMetadataManager(string topic, int partitionCount, int nodeId = 1)
    {
        var manager = new MetadataManager(connectionPool: null!, bootstrapServers: ["localhost:9092"]);

        var partitions = new List<PartitionMetadata>();
        for (int i = 0; i < partitionCount; i++)
        {
            partitions.Add(new PartitionMetadata
            {
                ErrorCode = ErrorCode.None,
                PartitionIndex = i,
                LeaderId = nodeId,
                ReplicaNodes = [nodeId],
                IsrNodes = [nodeId]
            });
        }

        manager.Metadata.Update(new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = nodeId, Host = "localhost", Port = 9092 }],
            Topics =
            [
                new TopicMetadata
                {
                    ErrorCode = ErrorCode.None,
                    Name = topic,
                    Partitions = partitions
                }
            ]
        });
        return manager;
    }

    /// <summary>
    /// Starts a <see cref="MeterListener"/> subscribed to the named Dekaf instruments only.
    /// Callers own disposal. Listeners are process-wide, so concurrent tests' measurements reach
    /// the callbacks: filter them by an instance-unique tag (topic, client id). A test that asserts
    /// exact values of an instrument without such a filter must be <c>[NotInParallel("MeterListener")]</c>.
    /// </summary>
    public static MeterListener StartMeterListener(
        string[] instrumentNames,
        MeasurementCallback<long>? onLong = null,
        MeasurementCallback<double>? onDouble = null)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, meterListener) =>
            {
                if (instrument.Meter.Name == DekafDiagnostics.MeterName &&
                    Array.IndexOf(instrumentNames, instrument.Name) >= 0)
                {
                    meterListener.EnableMeasurementEvents(instrument);
                }
            }
        };

        if (onLong is not null)
        {
            listener.SetMeasurementEventCallback(onLong);
        }

        if (onDouble is not null)
        {
            listener.SetMeasurementEventCallback(onDouble);
        }

        listener.Start();
        return listener;
    }

    /// <summary>
    /// Extracts a tag value from a metric measurement's tag span by key.
    /// </summary>
    public static string? GetTag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
    {
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            if (tag.Key == key)
            {
                return tag.Value?.ToString();
            }
        }

        return null;
    }
}
