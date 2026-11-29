using System.Buffers;
using System.Threading.Tasks.Sources;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

using NSubstitute;

namespace Dekaf.Tests.Unit.Producer;

/// <summary>
/// Tests for the one-time-return ownership of PendingResponse's rented arrays and the
/// buffer-memory release invariant of the send pipeline.
///
/// Background (CI run 29594249742): a double return of a PendingResponse batches/generations
/// array poisons ArrayPool.Shared process-wide — the pool hands the same array to two renters,
/// letting one request's cleanup corrupt another's slots. The corrupted request then skips its
/// post-write memory release, permanently orphaning BufferMemory reservations: appends block
/// until max.block.ms with the buffer "full" while nothing is in flight.
/// </summary>
public sealed class PendingResponseArrayOwnershipTests : ScriptedProduceResponseFixture
{
    private static readonly TimeSpan s_waitTimeout = TimeSpan.FromSeconds(15);

    [Test]
    public async Task ArrayReturnGuard_FirstClaimWins_SecondIsRefused()
    {
        var guard = new BrokerSender.ArrayReturnGuard();

        await Assert.That(guard.TryClaim()).IsTrue();
        await Assert.That(guard.TryClaim()).IsFalse();
        await Assert.That(guard.TryClaim()).IsFalse();
    }

    [Test]
    public async Task ArrayReturnGuard_ConcurrentClaims_ExactlyOneWins()
    {
        var guard = new BrokerSender.ArrayReturnGuard();
        int winners = 0;
        IEnumerable<Task> tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(() =>
        {
            if (guard.TryClaim())
            {
                Interlocked.Increment(ref winners);
            }
        }));

        await Task.WhenAll(tasks);

        await Assert.That(winners).IsEqualTo(1);
    }

    [Test]
    public async Task PendingResponse_TryReturnArrays_SecondCallIsNoOp()
    {
        // Standalone struct, never attached to a live sender. The claim lives in the
        // reference-typed guard, so it is shared across every by-value copy — the second
        // call must no-op even from a different copy.
        var pending = BrokerSender.PendingResponse.Create(
            new PipelinedResponse<ProduceResponse>(Task.FromResult(new ProduceResponse())),
            ArrayPool<ReadyBatch>.Shared.Rent(1),
            ArrayPool<int>.Shared.Rent(1),
            topicIds: null,
            apiVersion: 12,
            count: 0,
            encodedBytes: 0,
            dataBytes: 0,
            requestStartTime: 0,
            default);
        BrokerSender.PendingResponse copy = pending;

        bool first = pending.TryReturnArrays();
        bool second = copy.TryReturnArrays();

        await Assert.That(first).IsTrue();
        await Assert.That(second).IsFalse();
    }

    [Test]
    public async Task PipelinedResponse_StaleGenerationCannotReleaseReusedSource()
    {
        var source = new GenerationOwnershipSource();
        var stale = new PipelinedResponse<ProduceResponse>(source, token: 0, ownershipGeneration: 0);
        await Assert.That(stale.TryRetainExternalOwner())
            .IsEqualTo(ExternalOwnershipClaimResult.Retained);

        source.Reset(generation: 1);
        var current = new PipelinedResponse<ProduceResponse>(source, token: 0, ownershipGeneration: 1);
        await Assert.That(current.TryRetainExternalOwner())
            .IsEqualTo(ExternalOwnershipClaimResult.Retained);

        await Assert.That(stale.TryReleaseExternalOwner()).IsFalse();
        await Assert.That(current.TryReleaseExternalOwner()).IsTrue();
    }

    [Test]
    public async Task PendingResponse_Create_RejectsFailedPooledOwnershipClaim()
    {
        var source = new GenerationOwnershipSource();
        source.Reset(generation: 1);
        var stale = new PipelinedResponse<ProduceResponse>(
            source,
            token: 0,
            ownershipGeneration: 0);

        await Assert.That(() => BrokerSender.PendingResponse.Create(
                stale,
                [],
                [],
                topicIds: null,
                apiVersion: 12,
                count: 1,
                encodedBytes: 0,
                dataBytes: 0,
                requestStartTime: 0,
                default))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Timeout(120_000)]
    public async Task BufferMemory_AckedWaves_AlwaysReleaseReservations(
        CancellationToken cancellationToken)
    {
        // Leak invariant: after every delivered wave the accumulator's buffered-byte counter
        // must return to zero. In run 29594249742 a delivered wave's reservations were never
        // released, so all subsequent appends starved for the full max.block.ms.
        const int Waves = 20;
        const int DataSize = 100;
        string topic = "test-topic";
        var responseQueue = new Queue<TaskCompletionSource<ProduceResponse>>();
        for (int i = 0; i < Waves; i++)
        {
            var response = new TaskCompletionSource<ProduceResponse>();
            response.SetResult(CreateSuccessResponse(topic, partition: 0, baseOffset: i));
            responseQueue.Enqueue(response);
        }

        var connection = new TestKafkaConnection();
        ScriptedProduceResponses scripted = RegisterScript(responseQueue);
        connection.SendProducePipelinedAfterWrite = () => new ValueTask<Task<ProduceResponse>>(scripted.Dequeue());
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(connection);

        var options = new ProducerOptions
        {
            BootstrapServers = ["localhost:9092"],
            Acks = Acks.Leader,
            EnableIdempotence = false,
            RetryBackoffMs = 0,
            RetryBackoffMaxMs = 0,
            LingerMs = 0
        };
        var accumulator = new RecordAccumulator(options);
        var valueTaskSourcePool = new ValueTaskSourcePool<RecordMetadata>();
        int acked = 0;
        BrokerSender sender = CreateSender(pool, options, accumulator,
            (_, _, _, _, _) => Interlocked.Increment(ref acked));
        CancellationToken guarded = GuardUnscriptedSends(cancellationToken);

        try
        {
            for (int wave = 0; wave < Waves; wave++)
            {
                await Assert.That(accumulator.TryReserveMemory(DataSize)).IsTrue();
                sender.Enqueue(CreateTestBatch(
                    valueTaskSourcePool, topic, partition: 0,
                    markMemoryReleased: false, dataSize: DataSize));

                int expectedAcks = wave + 1;
                await TestWait.UntilAsync(
                    () => Volatile.Read(ref acked) == expectedAcks
                        && accumulator.BufferedBytes == 0,
                    s_waitTimeout,
                    () => $"Wave {expectedAcks}: acked={Volatile.Read(ref acked)}, " +
                        $"bufferedBytes={accumulator.BufferedBytes} (expected 0 — orphaned reservation)",
                    guarded,
                    pollInterval: TimeSpan.FromMilliseconds(1));
            }

            await Assert.That(accumulator.BufferedBytes).IsEqualTo(0);
        }
        finally
        {
            await sender.DisposeAsync();
            await accumulator.DisposeAsync();
            await valueTaskSourcePool.DisposeAsync();
        }
    }

    private sealed class GenerationOwnershipSource :
        IPipelinedResponseSource<ProduceResponse>,
        IPipelinedResponseExternalOwnership
    {
        private const int Retained = 1;
        private const int Released = 2;
        private int _generation;
        private int _readiness;

        public void Reset(int generation)
        {
            _generation = generation;
            _readiness = 0;
        }

        public bool TryRetainExternalOwner(int generation)
        {
            return generation == Volatile.Read(ref _generation)
            && Interlocked.CompareExchange(ref _readiness, Retained, 0) == 0;
        }

        public bool TryReleaseExternalOwner(int generation)
        {
            return generation == Volatile.Read(ref _generation)
            && Interlocked.CompareExchange(ref _readiness, Released, Retained) == Retained;
        }

        public ProduceResponse GetResult(short token)
        {
            throw new NotSupportedException();
        }

        public ValueTaskSourceStatus GetStatus(short token)
        {
            return ValueTaskSourceStatus.Pending;
        }

        public void OnCompleted(
            Action<object?> continuation,
            object? state,
            short token,
            ValueTaskSourceOnCompletedFlags flags)
        {
            throw new NotSupportedException();
        }

        public void Abandon(short token)
        {
        }
    }
}
