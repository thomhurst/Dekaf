using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using BenchmarkDotNet.Attributes;
using Dekaf.Outbox;
using Dekaf.Outbox.DynamoDB;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Sequence reservations of the DynamoDB outbox writer against an in-memory counter client.
/// <see cref="Uncontended"/> reserves on an idle bucket, so each call sends its own counter
/// update. <see cref="Concurrent"/> starts <see cref="Callers"/> reservations on one bucket while
/// their counter updates are still pending, then completes the pending updates until every
/// caller has its number: the counter updates the writer sends for one burst of callers.
/// </summary>
[MemoryDiagnoser]
public class OutboxDynamoDbSequenceReservationBenchmarks
{
    private const int Callers = 16;
    private readonly Task<TransactWriteItem>[] _calls = new Task<TransactWriteItem>[Callers];
    private CounterClient _client = null!;
    private DynamoDbOutboxWriter _writer = null!;
    private OutboxMessage _message = null!;

    [GlobalSetup]
    public void Setup()
    {
        _client = new CounterClient();
        _writer = new DynamoDbOutboxWriter(_client, new DynamoDbOutboxOptions { TableName = "outbox" });
        _message = new OutboxMessage
        {
            MessageId = Guid.NewGuid(),
            Topic = "orders",
            Key = new byte[16],
            Value = new byte[128],
            Bucket = 3,
            CreatedAtUtc = DateTimeOffset.UnixEpoch
        };
    }

    [Benchmark]
    public async Task<TransactWriteItem> Uncontended()
    {
        _client.Pending = false;
        return await _writer.CreateTransactWriteItemAsync(_message).ConfigureAwait(false);
    }

    [Benchmark(OperationsPerInvoke = Callers)]
    public async Task<int> Concurrent()
    {
        _client.Pending = true;
        for (int index = 0; index < Callers; index++)
        {
            _calls[index] = _writer.CreateTransactWriteItemAsync(_message).AsTask();
        }

        int updates = 0;
        for (int index = 0; index < Callers; index++)
        {
            while (!_calls[index].IsCompleted)
            {
                // A queued caller's update starts when the earlier one completes, so its request
                // can arrive on another thread shortly after the previous release.
                if (_client.TryComplete())
                {
                    updates++;
                }
                else
                {
                    await Task.Yield();
                }
            }

            await _calls[index].ConfigureAwait(false);
        }

        return updates;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _client.Dispose();
    }

    /// <summary>
    /// Answers every counter update with the same counter value, either at once or when the
    /// benchmark completes it. Only <c>UpdateItemAsync</c> is called by sequence reservation.
    /// </summary>
    private sealed class CounterClient()
        : AmazonDynamoDBClient(new AnonymousAWSCredentials(), new AmazonDynamoDBConfig { ServiceURL = "http://localhost:1" })
    {
        private readonly Task<UpdateItemResponse> _completed = Task.FromResult(new UpdateItemResponse
        {
            Attributes = new Dictionary<string, AttributeValue> { ["Sequence"] = new() { N = "1000000000" } }
        });

        private readonly Queue<TaskCompletionSource<UpdateItemResponse>> _pending = new();

        public bool Pending
        {
            get; set;
        }

        public override Task<UpdateItemResponse> UpdateItemAsync(
            UpdateItemRequest request,
            CancellationToken cancellationToken = default)
        {
            if (!Pending)
            {
                return _completed;
            }

            var update = new TaskCompletionSource<UpdateItemResponse>();
            lock (_pending)
            {
                _pending.Enqueue(update);
            }

            return update.Task;
        }

        public bool TryComplete()
        {
            TaskCompletionSource<UpdateItemResponse>? update;
            lock (_pending)
            {
                if (!_pending.TryDequeue(out update))
                {
                    return false;
                }
            }

            update.SetResult(_completed.Result);
            return true;
        }
    }
}
