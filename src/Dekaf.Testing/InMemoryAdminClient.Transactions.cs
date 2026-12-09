using System.Text.RegularExpressions;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient
{
    public async ValueTask<ListTransactionsResult> ListTransactionsAsync(
        ListTransactionsOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        options ??= new ListTransactionsOptions();
        var states = new HashSet<InMemoryCoordinatorState>();
        var unknownStates = new HashSet<string>(StringComparer.Ordinal);
        foreach (string stateFilter in options.StateFilters ?? [])
        {
            // The broker compares the names with their case. Enum.TryParse also accepts numbers.
            if (Enum.TryParse(stateFilter, out InMemoryCoordinatorState state) && state.ToString() == stateFilter)
            {
                states.Add(state);
            }
            else
            {
                unknownStates.Add(stateFilter);
            }
        }

        Regex? pattern = CreateTransactionalIdRegex(options.TransactionalIdPattern);
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return new ListTransactionsResult
        {
            UnknownStateFilters = [.. unknownStates],
            Transactions = _cluster.ListTransactions(Matches)
        };

        // Like the broker, a filter with only unknown states matches nothing, a transaction must be open for longer
        // than the duration, and an ID without a transaction (start time -1) matches every duration.
        bool Matches(string transactionalId, InMemoryCoordinatorState state, long producerId, long startTimeMs)
        {
            return (options.ProducerIdFilters is not { Count: > 0 } producerIds || producerIds.Contains(producerId)) &&
                   (options.StateFilters is not { Count: > 0 } || states.Contains(state)) &&
                   (options.DurationFilterMs < 0 || nowMs - startTimeMs > options.DurationFilterMs) &&
                   pattern?.IsMatch(transactionalId) != false;
        }
    }

    public async ValueTask<IReadOnlyDictionary<string, TransactionDescription>> DescribeTransactionsAsync(
        IEnumerable<string> transactionalIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transactionalIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string[] ids = transactionalIds.ToArray();
        ValidateNames(ids, nameof(transactionalIds), requireDistinct: true);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return ids.ToDictionary(
            transactionalId => transactionalId,
            transactionalId => _cluster.DescribeTransaction(transactionalId) ?? new TransactionDescription
            {
                TransactionalId = transactionalId,
                ErrorCode = ErrorCode.TransactionalIdNotFound,
                TransactionState = "Unknown",
                TransactionTimeoutMs = 0,
                TransactionStartTimeMs = -1,
                ProducerId = -1,
                ProducerEpoch = -1,
                CoordinatorId = 0,
                TopicPartitions = []
            },
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Describes the producers that wrote to the partitions in a transaction.
    /// The in-memory cluster does not track producers that write outside a transaction.
    /// </summary>
    public async ValueTask<IReadOnlyDictionary<TopicPartition, DescribeProducersResultInfo>> DescribeProducersAsync(
        IEnumerable<TopicPartition> partitions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        TopicPartition[] partitionList = partitions.ToArray();
        for (int index = 0; index < partitionList.Length; index++)
        {
            ValidateTopicPartition(partitionList[index]);
        }

        ValidateDistinct(partitionList, nameof(partitions));

        if (partitionList.Length == 0)
        {
            await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);
        }

        for (int index = 0; index < partitionList.Length; index++)
        {
            TopicPartition partition = partitionList[index];
            await ApplyAdminFaultAsync(
                cancellationToken,
                partition.Topic,
                partition.Partition).ConfigureAwait(false);
        }

        return partitionList.ToDictionary(
            partition => partition,
            partition => new DescribeProducersResultInfo
            {
                TopicPartition = partition,
                ErrorCode = ErrorCode.None,
                // The real client fails the whole call when it finds no leader for a partition.
                ActiveProducers = _cluster.DescribeTransactionalProducers(partition)
                    ?? throw new KafkaException(
                        ErrorCode.LeaderNotAvailable,
                        $"No leader available for {partition.Topic}-{partition.Partition}")
            });
    }

    public async ValueTask<IReadOnlyDictionary<string, FenceProducersResultInfo>> FenceProducersAsync(
        IEnumerable<string> transactionalIds,
        FenceProducersOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transactionalIds);
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        string[] ids = transactionalIds.ToArray();
        ValidateNames(ids, nameof(transactionalIds), requireDistinct: true);
        options ??= new FenceProducersOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(options.TimeoutMs);
        await ApplyAdminFaultAsync(cancellationToken).ConfigureAwait(false);

        return ids.ToDictionary(
            transactionalId => transactionalId,
            transactionalId => _cluster.FenceProducer(transactionalId, options.TimeoutMs),
            StringComparer.Ordinal);
    }

    private static Regex? CreateTransactionalIdRegex(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
        {
            return null;
        }

        try
        {
            // The broker uses RE2/J: the match time is linear, and lookarounds and backreferences are invalid.
            const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

            // Check the pattern on its own first: the group could turn an invalid one into a valid one.
            _ = new Regex(pattern, Options);
            return new Regex($@"\A(?:{pattern})\z", Options);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new KafkaException(
                ErrorCode.InvalidRegularExpression,
                $"ListTransactions failed: {ErrorCode.InvalidRegularExpression}",
                exception);
        }
    }
}
