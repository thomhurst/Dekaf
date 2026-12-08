using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.RealWorld;

/// <summary>
/// The loop body of the exactly-once examples in docs/docs/producer/transactions.md, with hooks that
/// let a test act at a fixed point. Keep it in step with the guide.
/// </summary>
internal static class TransactionsGuideLoop
{
    /// <summary>
    /// Processes one batch in one transaction. Throws if a record cannot be read, which ends the loop.
    /// </summary>
    /// <param name="consumer">The consumer that returned the batch.</param>
    /// <param name="producer">A producer with initialized transactions.</param>
    /// <param name="batch">The batch to process.</param>
    /// <param name="outputTopic">The topic that receives one upper-case value per input record.</param>
    /// <param name="cancellationToken">Cancels the processing.</param>
    /// <param name="afterProcessing">Runs after the last record, before the ownership check.</param>
    /// <param name="afterOwnershipCheck">Runs between the ownership check and the offset commit.</param>
    /// <returns>The number of records whose output was committed, and the failure, if any.</returns>
    public static async Task<(int Committed, Exception? Failure)> ProcessAsync(
        IKafkaConsumer<string, string> consumer,
        IKafkaProducer<string, string> producer,
        ConsumeBatch<string, string> batch,
        string outputTopic,
        CancellationToken cancellationToken,
        Func<Task>? afterProcessing = null,
        Func<Task>? afterOwnershipCheck = null)
    {
        List<ConsumeResult<string, string>> messages = batch.ToList();
        await using ITransaction<string, string> transaction = producer.BeginTransaction();

        try
        {
            foreach (ConsumeResult<string, string> message in messages)
            {
                await transaction.ProduceAsync(outputTopic, message.Key, message.Value.ToUpperInvariant(), cancellationToken);
            }

            if (afterProcessing is not null)
            {
                await afterProcessing();
            }

            ConsumerGroupMetadata? groupMetadata = consumer.ConsumerGroupMetadata;
            if (groupMetadata is null || !batch.TryGetNextOffset(out TopicPartitionOffset nextOffset))
            {
                return (0, null);
            }

            if (afterOwnershipCheck is not null)
            {
                await afterOwnershipCheck();
            }

            await transaction.SendOffsetsToTransactionAsync([nextOffset], groupMetadata, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return (messages.Count, null);
        }
        catch (Exception exception) when (exception is not FatalTransactionException and not OperationCanceledException)
        {
            if (messages.Count > 0 && batch.TryGetNextOffset(out _))
            {
                consumer.Seek(new TopicPartitionOffset(messages[0].Topic, messages[0].Partition, messages[0].Offset));
            }

            return (0, exception);
        }
    }
}
