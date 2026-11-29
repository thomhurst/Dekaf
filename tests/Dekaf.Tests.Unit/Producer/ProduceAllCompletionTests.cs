using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

public class ProduceAllCompletionTests
{
    private static RecordMetadata Metadata(int offset)
    {
        return new()
        {
            Topic = "test-topic",
            Partition = 0,
            Offset = offset,
            Timestamp = DateTimeOffset.UnixEpoch
        };
    }

    [Test]
    public async Task AllSynchronousCompletions_ReturnsResultsInOrder()
    {
        var completion = ProduceAllCompletion.Rent(3);

        for (int i = 0; i < 3; i++)
        {
            completion.Register(i, new ValueTask<RecordMetadata>(Metadata(i)));
        }

        RecordMetadata[] results = await completion.WaitAsync();

        await Assert.That(results.Length).IsEqualTo(3);
        for (int i = 0; i < 3; i++)
        {
            await Assert.That(results[i].Offset).IsEqualTo(i);
        }
    }

    [Test]
    public async Task AsynchronousCompletions_OutOfOrder_ResultsInInputOrder()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var completion = ProduceAllCompletion.Rent(3);

        var sources = new PooledValueTaskSource<RecordMetadata>[3];
        for (int i = 0; i < 3; i++)
        {
            sources[i] = pool.Rent();
            completion.Register(i, sources[i].Task);
        }

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        // Complete in reverse order
        sources[2].SetResult(Metadata(2));
        sources[1].SetResult(Metadata(1));
        sources[0].SetResult(Metadata(0));

        RecordMetadata[] results = await aggregate;

        await Assert.That(results.Length).IsEqualTo(3);
        for (int i = 0; i < 3; i++)
        {
            await Assert.That(results[i].Offset).IsEqualTo(i);
        }
    }

    [Test]
    public async Task MixedSyncAndAsyncCompletions_ResultsInInputOrder()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var completion = ProduceAllCompletion.Rent(4);

        PooledValueTaskSource<RecordMetadata> pendingA = pool.Rent();
        PooledValueTaskSource<RecordMetadata> pendingB = pool.Rent();

        completion.Register(0, new ValueTask<RecordMetadata>(Metadata(0)));
        completion.Register(1, pendingA.Task);
        completion.Register(2, new ValueTask<RecordMetadata>(Metadata(2)));
        completion.Register(3, pendingB.Task);

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        pendingB.SetResult(Metadata(3));
        pendingA.SetResult(Metadata(1));

        RecordMetadata[] results = await aggregate;

        for (int i = 0; i < 4; i++)
        {
            await Assert.That(results[i].Offset).IsEqualTo(i);
        }
    }

    [Test]
    public async Task Failure_SmallestIndexWins()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var completion = ProduceAllCompletion.Rent(3);

        var sources = new PooledValueTaskSource<RecordMetadata>[3];
        for (int i = 0; i < 3; i++)
        {
            sources[i] = pool.Rent();
            completion.Register(i, sources[i].Task);
        }

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        // Later-index failure completes first; earlier index must still win.
        sources[2].SetException(new InvalidOperationException("index-2"));
        sources[1].SetException(new InvalidOperationException("index-1"));
        sources[0].SetResult(Metadata(0));

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await aggregate);
        await Assert.That(thrown!.Message).IsEqualTo("index-1");
    }

    [Test]
    public async Task Failure_FaultBeatsLowerIndexCancellation()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var completion = ProduceAllCompletion.Rent(3);

        var sources = new PooledValueTaskSource<RecordMetadata>[3];
        for (int i = 0; i < 3; i++)
        {
            sources[i] = pool.Rent();
            completion.Register(i, sources[i].Task);
        }

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        // A cancelled operation at a lower index must not mask a real delivery fault,
        // matching Task.WhenAll: any faulted child faults the aggregate.
        sources[0].SetException(new OperationCanceledException());
        sources[1].SetResult(Metadata(1));
        sources[2].SetException(new InvalidOperationException("delivery-failure"));

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await aggregate);
        await Assert.That(thrown!.Message).IsEqualTo("delivery-failure");
    }

    [Test]
    public async Task Failure_LowerIndexCancellationDoesNotReplaceRecordedFault()
    {
        var completion = ProduceAllCompletion.Rent(2);

        // Fault is recorded first; the later-arriving cancellation at a smaller index loses.
        completion.RecordFailure(1, new InvalidOperationException("fault"));
        completion.RecordFailure(0, new OperationCanceledException());
        completion.AbortRegistration(2);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await completion.WaitAsync());
        await Assert.That(thrown!.Message).IsEqualTo("fault");
    }

    [Test]
    public async Task Failure_AllCancellations_SurfacesCancellation()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var completion = ProduceAllCompletion.Rent(2);

        PooledValueTaskSource<RecordMetadata> first = pool.Rent();
        PooledValueTaskSource<RecordMetadata> second = pool.Rent();
        completion.Register(0, first.Task);
        completion.Register(1, second.Task);

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        first.SetException(new OperationCanceledException());
        second.SetException(new OperationCanceledException());

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await aggregate);
    }

    [Test]
    public async Task RecordFailure_SynchronousThrow_SurfacesFromAggregate()
    {
        var completion = ProduceAllCompletion.Rent(2);

        completion.Register(0, new ValueTask<RecordMetadata>(Metadata(0)));
        completion.RecordFailure(1, new ObjectDisposedException("producer"));
        completion.AbortRegistration(1);

        ObjectDisposedException? thrown = await Assert.ThrowsAsync<ObjectDisposedException>(
            async () => await completion.WaitAsync());
        await Assert.That(thrown).IsNotNull();
    }

    [Test]
    public async Task AbortRegistration_MidLoop_WaitsForInFlightThenFaults()
    {
        // Simulates a sync produce throw at index 1 of 4: index 0 is still in flight,
        // indices 1-3 never register. The aggregate must wait for index 0, then fault.
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> inFlight = pool.Rent();

        var completion = ProduceAllCompletion.Rent(4);
        completion.Register(0, inFlight.Task);
        completion.RecordFailure(1, new InvalidOperationException("sync-throw"));
        completion.AbortRegistration(3);

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();
        await Assert.That(aggregate.IsCompleted).IsFalse();

        inFlight.SetResult(Metadata(0));

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await aggregate);
        await Assert.That(thrown!.Message).IsEqualTo("sync-throw");
    }

    [Test]
    public async Task PooledReuse_SecondUseAfterFirstAwait_Works()
    {
        var first = ProduceAllCompletion.Rent(1);
        first.Register(0, new ValueTask<RecordMetadata>(Metadata(7)));
        RecordMetadata[] firstResults = await first.WaitAsync();
        await Assert.That(firstResults[0].Offset).IsEqualTo(7);

        // The pool should hand back the same reset instance; either way it must behave freshly.
        var second = ProduceAllCompletion.Rent(2);
        second.Register(0, new ValueTask<RecordMetadata>(Metadata(10)));
        second.Register(1, new ValueTask<RecordMetadata>(Metadata(11)));
        RecordMetadata[] secondResults = await second.WaitAsync();

        await Assert.That(secondResults.Length).IsEqualTo(2);
        await Assert.That(secondResults[0].Offset).IsEqualTo(10);
        await Assert.That(secondResults[1].Offset).IsEqualTo(11);
    }

    [Test]
    public async Task ManyConcurrentCompletions_AllHarvested()
    {
        const int Count = 1000;
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        var completion = ProduceAllCompletion.Rent(Count);

        var sources = new PooledValueTaskSource<RecordMetadata>[Count];
        for (int i = 0; i < Count; i++)
        {
            sources[i] = pool.Rent();
            completion.Register(i, sources[i].Task);
        }

        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        Parallel.For(0, Count, i => sources[i].SetResult(Metadata(i)));

        RecordMetadata[] results = await aggregate;

        await Assert.That(results.Length).IsEqualTo(Count);
        for (int i = 0; i < Count; i++)
        {
            await Assert.That(results[i].Offset).IsEqualTo(i);
        }
    }

    [Test]
    public async Task InlineContinuations_CompleteOnSettingThread()
    {
        // ProduceAllAsync rents per-message sources with RunContinuationsAsynchronously = false;
        // the harvest continuation must complete the aggregate synchronously on the acking thread.
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();
        source.SetRunContinuationsAsynchronously(false);

        var completion = ProduceAllCompletion.Rent(1);
        completion.Register(0, source.Task);
        ValueTask<RecordMetadata[]> aggregate = completion.WaitAsync();

        source.SetResult(Metadata(1));

        // No other thread involved: the aggregate must already be completed.
        await Assert.That(aggregate.IsCompleted).IsTrue();
        RecordMetadata[] results = await aggregate;
        await Assert.That(results[0].Offset).IsEqualTo(1);
    }
}
