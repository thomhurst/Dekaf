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
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Processes one batch, and retries it in a new transaction until it is committed or the partition
    /// has moved. Throws if a record cannot be read, which ends the loop.
    /// </summary>
    /// <param name="consumer">The consumer that returned the batch.</param>
    /// <param name="producer">A producer with initialized transactions.</param>
    /// <param name="batch">The batch to process.</param>
    /// <param name="outputTopic">The topic that receives one upper-case value per input record.</param>
    /// <param name="cancellationToken">Cancels the processing.</param>
    /// <param name="afterProcessing">
    /// Runs after the last record, before the ownership check. Receives the attempt number, from 0.
    /// </param>
    /// <param name="afterOwnershipCheck">
    /// Runs between the ownership check and the offset commit. Receives the attempt number, from 0.
    /// </param>
    /// <returns>The number of records whose output was committed, and the failure of each failed attempt.</returns>
    public static async Task<(int Committed, IReadOnlyList<Exception> Failures)> ProcessAsync(
        IKafkaConsumer<string, string> consumer,
        IKafkaProducer<string, string> producer,
        ConsumeBatch<string, string> batch,
        string outputTopic,
        CancellationToken cancellationToken,
        Func<int, Task>? afterProcessing = null,
        Func<int, Task>? afterOwnershipCheck = null)
    {
        var messages = batch.ToList();
        var failures = new List<Exception>();

        for (int attempt = 0; ; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(s_retryDelay, cancellationToken);

                if (!batch.TryGetNextOffset(out _))
                {
                    return (0, failures);
                }
            }

            await using ITransaction<string, string> transaction = producer.BeginTransaction();

            try
            {
                foreach (ConsumeResult<string, string> message in messages)
                {
                    await transaction.ProduceAsync(outputTopic, message.Key, message.Value.ToUpperInvariant(), cancellationToken);
                }

                if (afterProcessing is not null)
                {
                    await afterProcessing(attempt);
                }

                ConsumerGroupMetadata? groupMetadata = consumer.ConsumerGroupMetadata;
                if (groupMetadata is null || !batch.TryGetNextOffset(out TopicPartitionOffset nextOffset))
                {
                    return (0, failures);
                }

                if (afterOwnershipCheck is not null)
                {
                    await afterOwnershipCheck(attempt);
                }

                await transaction.SendOffsetsToTransactionAsync([nextOffset], groupMetadata, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return (messages.Count, failures);
            }
            catch (Exception exception) when (exception is not FatalTransactionException and not OperationCanceledException)
            {
                failures.Add(exception);
            }
        }
    }
}
