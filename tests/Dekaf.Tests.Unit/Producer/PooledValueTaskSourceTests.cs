using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks.Sources;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Producer;

public class PooledValueTaskSourceTests
{
    [Test]
    public async Task SetResult_CompletesWithValue()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        source.SetResult(42);

        int result = await source.Task.ConfigureAwait(false);
        await Assert.That(result).IsEqualTo(42);
    }

    [Test]
    public async Task SetException_ThrowsOnAwait()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        var expected = new InvalidOperationException("Test error");
        source.SetException(expected);

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.Task.ConfigureAwait(false));

        await Assert.That(thrown!.Message).IsEqualTo("Test error");
    }

    [Test]
    public async Task TrySetCanceled_ThrowsOperationCanceledOnAwait()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();
        var cts = new CancellationTokenSource();
        cts.Cancel();

        source.TrySetCanceled(cts.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await source.Task.ConfigureAwait(false));
    }

    [Test]
    public async Task TrySetResult_ReturnsTrue_WhenNotCompleted()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        bool result = source.TrySetResult(42);

        await Assert.That(result).IsTrue();
    }

    [Test]
    public async Task TrySetResult_ReturnsFalse_WhenAlreadyCompleted()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();
        source.SetResult(1);

        bool result = source.TrySetResult(2);

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task TrySetException_ReturnsTrue_WhenNotCompleted()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        bool result = source.TrySetException(new InvalidOperationException("Test"));

        await Assert.That(result).IsTrue();
    }

    [Test]
    public async Task TrySetException_ReturnsFalse_WhenAlreadyCompleted()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();
        source.SetResult(1);

        bool result = source.TrySetException(new InvalidOperationException("Test"));

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task TrySetCanceled_ReturnsTrue_WhenNotCompleted()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        bool result = source.TrySetCanceled(CancellationToken.None);

        await Assert.That(result).IsTrue();
    }

    [Test]
    public async Task TrySetCanceled_ReturnsFalse_WhenAlreadyCompleted()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();
        source.SetResult(1);

        bool result = source.TrySetCanceled(CancellationToken.None);

        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task RegisterCancellation_CancelsSource()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();
        using var cts = new CancellationTokenSource();

        source.RegisterCancellation(cts.Token);
        cts.Cancel();

        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(async () => await source.Task.ConfigureAwait(false));

        await Assert.That(exception!.CancellationToken).IsEqualTo(cts.Token);
    }

    [Test]
    public async Task RegisterCancellation_PreCanceledToken_IsNotReturnedToPool()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        PooledValueTaskSource<int> source = pool.Rent();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        source.RegisterCancellation(cts.Token);

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await source.Task.ConfigureAwait(false));

        PooledValueTaskSource<int> next = pool.Rent();
        await Assert.That(next).IsNotSameReferenceAs(source);
        next.SetResult(42);
        await Assert.That(await next.Task.ConfigureAwait(false)).IsEqualTo(42);
    }

    [Test]
    public async Task RegisterCancellation_LateHolderCompletion_IsNoOpAfterAwait()
    {
        // Issue #3716: a batch that still holds the source completes it after the caller's
        // cancellation was observed. That completion must not reach any later rental.
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        PooledValueTaskSource<int> source = pool.Rent();
        using var cts = new CancellationTokenSource();

        source.RegisterCancellation(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await source.Task.ConfigureAwait(false));

        PooledValueTaskSource<int> next = pool.Rent();

        await Assert.That(source.TrySetResult(1)).IsFalse();
        await Assert.That(source.TrySetException(new InvalidOperationException())).IsFalse();
        await Assert.That(source.TrySetCanceled(CancellationToken.None)).IsFalse();
        await Assert.That(((IValueTaskSource<int>)next).GetStatus(next.Version))
            .IsEqualTo(ValueTaskSourceStatus.Pending);

        next.SetResult(2);
        await Assert.That(await next.Task.ConfigureAwait(false)).IsEqualTo(2);
    }

    [Test]
    public async Task RegisterCancellation_HolderCompletesFirst_ReturnsToPool()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        PooledValueTaskSource<int> source = pool.Rent();
        using var cts = new CancellationTokenSource();

        source.RegisterCancellation(cts.Token);
        source.SetResult(1);
        cts.Cancel();

        await Assert.That(await source.Task.ConfigureAwait(false)).IsEqualTo(1);
        await Assert.That(pool.Rent()).IsSameReferenceAs(source);
    }

    [Test]
    public async Task RegisterCancellation_DisposesRegistrationBeforeReuse()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        PooledValueTaskSource<int> source = pool.Rent();
        using var cts = new CancellationTokenSource();

        source.RegisterCancellation(cts.Token);
        source.SetResult(1);
        await source.Task.ConfigureAwait(false);

        PooledValueTaskSource<int> reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(source);

        cts.Cancel();

        reused.SetResult(2);
        int result = await reused.Task.ConfigureAwait(false);

        await Assert.That(result).IsEqualTo(2);
    }

    [Test]
    public async Task Source_ResetsAfterAwait_CanBeReused()
    {
        // Create a pool with max size 1 to ensure reuse
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        // First use
        PooledValueTaskSource<int> source1 = pool.Rent();
        source1.SetResult(1);
        int result1 = await source1.Task.ConfigureAwait(false);

        // After await, source should be returned to pool and reset
        // Rent again - should get same instance
        PooledValueTaskSource<int> source2 = pool.Rent();

        // Should be able to complete again with different value
        source2.SetResult(2);
        int result2 = await source2.Task.ConfigureAwait(false);

        await Assert.That(result1).IsEqualTo(1);
        await Assert.That(result2).IsEqualTo(2);
        await Assert.That(source1).IsSameReferenceAs(source2);
    }

    [Test]
    public async Task Version_ChangesAfterReset()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();
        short version1 = source.Version;

        source.SetResult(42);
        await source.Task.ConfigureAwait(false);

        // After await, the source is reset and returned to pool
        // Rent again to get the same instance
        PooledValueTaskSource<int> sameSource = pool.Rent();
        short version2 = sameSource.Version;

        await Assert.That(source).IsSameReferenceAs(sameSource);
        await Assert.That(version2).IsNotEqualTo(version1);
    }

    [Test]
    public async Task DeliveryHandler_InvokedOnSuccess()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();

        RecordMetadata receivedMetadata = default;
        Exception? receivedException = null;

        source.SetDeliveryHandler((metadata, ex) =>
        {
            receivedMetadata = metadata;
            receivedException = ex;
        });

        var expectedMetadata = new RecordMetadata
        {
            Topic = "test",
            Partition = 0,
            Offset = 42,
            Timestamp = DateTimeOffset.UtcNow
        };

        source.SetResult(expectedMetadata);
        await source.Task.ConfigureAwait(false);

        await Assert.That(receivedMetadata.Topic).IsEqualTo("test");
        await Assert.That(receivedMetadata.Offset).IsEqualTo(42);
        await Assert.That(receivedException).IsNull();
    }

    [Test]
    public async Task DeliveryHandler_InvokedOnException()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();

        RecordMetadata receivedMetadata = default;
        Exception? receivedException = null;

        source.SetDeliveryHandler((metadata, ex) =>
        {
            receivedMetadata = metadata;
            receivedException = ex;
        });

        var expectedException = new InvalidOperationException("Test error");
        source.SetException(expectedException);

        try
        {
            await source.Task.ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Expected
        }

        // On exception, the handler receives default (empty struct) for the metadata
        await Assert.That(receivedMetadata.Topic).IsNull();
        await Assert.That(receivedMetadata.Offset).IsEqualTo(0);
        await Assert.That(receivedException).IsNotNull();
        await Assert.That(receivedException).IsSameReferenceAs(expectedException);
    }

    [Test]
    public async Task DeliveryHandler_ClearedAfterInvocation()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>(maxPoolSize: 1);
        int invocationCount = 0;

        PooledValueTaskSource<RecordMetadata> source = pool.Rent();
        source.SetDeliveryHandler((_, _) => invocationCount++);
        source.SetResult(new RecordMetadata
        {
            Topic = "test",
            Partition = 0,
            Offset = 1,
            Timestamp = DateTimeOffset.UtcNow
        });
        await source.Task.ConfigureAwait(false);

        // Handler should have been invoked once
        await Assert.That(invocationCount).IsEqualTo(1);

        // Get the same instance back
        PooledValueTaskSource<RecordMetadata> sameSource = pool.Rent();
        sameSource.SetResult(new RecordMetadata
        {
            Topic = "test",
            Partition = 0,
            Offset = 2,
            Timestamp = DateTimeOffset.UtcNow
        });
        await sameSource.Task.ConfigureAwait(false);

        // Handler should NOT have been invoked again (it was cleared)
        await Assert.That(invocationCount).IsEqualTo(1);
    }

    [Test]
    public async Task Task_ReturnsValueTaskBoundToSource()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        ValueTask<int> task = source.Task;

        source.SetResult(42);
        int result = await task.ConfigureAwait(false);

        await Assert.That(result).IsEqualTo(42);
    }

    [Test]
    public async Task MultipleCompletionTypes_WorkCorrectly()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        // Success
        PooledValueTaskSource<int> source1 = pool.Rent();
        source1.SetResult(1);
        int result1 = await source1.Task.ConfigureAwait(false);
        await Assert.That(result1).IsEqualTo(1);

        // Exception (reusing same instance)
        PooledValueTaskSource<int> source2 = pool.Rent();
        source2.SetException(new InvalidOperationException("test"));
        try
        {
            await source2.Task.ConfigureAwait(false);
            Assert.Fail("Should have thrown");
        }
        catch (InvalidOperationException ex) when (ex.Message == "test")
        {
            // Expected
        }

        // Success again
        PooledValueTaskSource<int> source3 = pool.Rent();
        source3.SetResult(3);
        int result3 = await source3.Task.ConfigureAwait(false);
        await Assert.That(result3).IsEqualTo(3);
    }

    [Test]
    public async Task ConcurrentTrySetResult_OnlyOneSucceeds()
    {
        // Test that concurrent TrySetResult calls are safe and only one wins
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        int threadCount = Math.Max(2, Environment.ProcessorCount);
        int successCount = 0;
        var barrier = new Barrier(threadCount);
        var tasks = new List<Task>();

        for (int i = 0; i < threadCount; i++)
        {
            int value = i;
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait(); // Ensure all threads start simultaneously
                if (source.TrySetResult(value))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Only one thread should succeed
        await Assert.That(successCount).IsEqualTo(1);

        // The task should complete with a value
        int result = await source.Task.ConfigureAwait(false);
        await Assert.That(result).IsGreaterThanOrEqualTo(0);
        await Assert.That(result).IsLessThan(threadCount);
    }

    [Test]
    public async Task ConcurrentTrySetResult_AndTrySetException_OnlyOneSucceeds()
    {
        // Test mixed concurrent completion attempts
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        int successCount = 0;
        var barrier = new Barrier(4);
        var tasks = new List<Task>();

        // 2 threads try SetResult
        for (int i = 0; i < 2; i++)
        {
            int value = i;
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait();
                if (source.TrySetResult(value))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        // 2 threads try SetException
        for (int i = 0; i < 2; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                barrier.SignalAndWait();
                if (source.TrySetException(new InvalidOperationException("test")))
                {
                    Interlocked.Increment(ref successCount);
                }
            }));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);

        // Only one should succeed
        await Assert.That(successCount).IsEqualTo(1);
    }

    [Test]
    public async Task GetStatus_ReturnsPending_BeforeCompletion()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        // Access via interface to test GetStatus
        var valueTaskSource = (IValueTaskSource<int>)source;
        ValueTaskSourceStatus status = valueTaskSource.GetStatus(source.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Pending);
    }

    [Test]
    public async Task GetStatus_ReturnsSucceeded_AfterSetResult()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        source.SetResult(42);

        var valueTaskSource = (IValueTaskSource<int>)source;
        ValueTaskSourceStatus status = valueTaskSource.GetStatus(source.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Succeeded);
    }

    [Test]
    public async Task GetStatus_ReturnsFaulted_AfterSetException()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        source.SetException(new InvalidOperationException("test"));

        var valueTaskSource = (IValueTaskSource<int>)source;
        ValueTaskSourceStatus status = valueTaskSource.GetStatus(source.Version);

        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Faulted);
    }

    [Test]
    public async Task GetStatus_ReturnsCanceled_AfterTrySetCanceled()
    {
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        source.TrySetCanceled(new CancellationToken(true));

        var valueTaskSource = (IValueTaskSource<int>)source;
        ValueTaskSourceStatus status = valueTaskSource.GetStatus(source.Version);

        // ManualResetValueTaskSourceCore correctly detects OperationCanceledException as Canceled
        await Assert.That(status).IsEqualTo(ValueTaskSourceStatus.Canceled);
    }

    [Test]
    public async Task DeliveryHandler_ExceptionInHandler_DoesNotPreventCompletion()
    {
        var pool = new ValueTaskSourcePool<RecordMetadata>();
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();

        source.SetDeliveryHandler((_, _) => throw new InvalidOperationException("Handler error"));

        var metadata = new RecordMetadata
        {
            Topic = "test",
            Partition = 0,
            Offset = 1,
            Timestamp = DateTimeOffset.UtcNow
        };

        source.SetResult(metadata);

        // The handler exception should propagate (not swallowed)
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await source.Task.ConfigureAwait(false));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DeliveryHandler_Throws_InvokedOnceAndSourceReused(bool succeeds)
    {
        await using var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        using var cts = new CancellationTokenSource();
        PooledValueTaskSource<int> source = pool.Rent();
        source.RegisterCancellation(cts.Token);
        var operationException = new InvalidOperationException("Operation failed");
        var callbackException = new InvalidOperationException("Callback failed");
        var secondCallbackException = new InvalidOperationException("Callback invoked twice");
        int calls = 0;
        int receivedValue = -1;
        Exception? receivedException = null;
        source.SetDeliveryHandler((value, error) =>
        {
            calls++;
            receivedValue = value;
            receivedException = error;
            throw calls == 1 ? callbackException : secondCallbackException;
        });

        if (succeeds)
        {
            source.SetResult(42);
        }
        else
        {
            source.SetException(operationException);
        }

        InvalidOperationException? thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await source.Task.ConfigureAwait(false));

        await Assert.That(thrown).IsSameReferenceAs(callbackException);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(receivedValue).IsEqualTo(succeeds ? 42 : 0);
        await Assert.That(receivedException).IsSameReferenceAs(succeeds ? null : operationException);

        PooledValueTaskSource<int> reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(source);
        cts.Cancel();
        await Assert.That(reused.Task.IsCompleted).IsFalse();
        reused.SetResult(43);
        await Assert.That(await reused.Task.ConfigureAwait(false)).IsEqualTo(43);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    [Arguments(true, true)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(false, false)]
    public async Task ObserveForFireAndForget_ThrowingHandler_InvokedOnceAndSourceReused(
        bool succeeds, bool completeBeforeObservation)
    {
        await using var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        using var cts = new CancellationTokenSource();
        PooledValueTaskSource<int> source = pool.Rent();
        source.RegisterCancellation(cts.Token);
        var operationException = new InvalidOperationException("Operation failed");
        var handlerRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        int receivedValue = -1;
        Exception? receivedException = null;
        source.SetDeliveryHandler((value, error) =>
        {
            calls++;
            receivedValue = value;
            receivedException = error;
            handlerRan.TrySetResult();
            throw new InvalidOperationException("Callback failed");
        });

        if (!completeBeforeObservation)
        {
            source.ObserveForFireAndForget();
        }

        if (succeeds)
        {
            source.SetResult(42);
        }
        else
        {
            source.SetException(operationException);
        }

        if (completeBeforeObservation)
        {
            source.ObserveForFireAndForget();
        }

        await handlerRan.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        // Pool publication happens after the callback and cleanup, so reuse also synchronizes
        // with the complete callback sequence on the asynchronous observation path.
        PooledValueTaskSource<int> reused = await RentUntilReusedAsync(pool, source).ConfigureAwait(false);
        await Assert.That(reused).IsSameReferenceAs(source);
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(receivedValue).IsEqualTo(succeeds ? 42 : 0);
        await Assert.That(receivedException).IsSameReferenceAs(succeeds ? null : operationException);
        cts.Cancel();
        await Assert.That(reused.Task.IsCompleted).IsFalse();
        reused.SetResult(43);
        await Assert.That(await reused.Task.ConfigureAwait(false)).IsEqualTo(43);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task DeliveryHandler_WorksWithNonRecordMetadataType()
    {
        // Test that generic delivery handler works with any type (not just RecordMetadata)
        var pool = new ValueTaskSourcePool<int>();
        PooledValueTaskSource<int> source = pool.Rent();

        int? receivedValue = null;
        Exception? receivedException = null;

        source.SetDeliveryHandler((value, ex) =>
        {
            receivedValue = value;
            receivedException = ex;
        });

        source.SetResult(42);
        int result = await source.Task.ConfigureAwait(false);

        await Assert.That(result).IsEqualTo(42);
        await Assert.That(receivedValue).IsEqualTo(42);
        await Assert.That(receivedException).IsNull();
    }

    [Test]
    public async Task DeliveryHandler_WorksWithNonRecordMetadataType_OnException()
    {
        // Test that generic delivery handler works with any type on exception
        var pool = new ValueTaskSourcePool<string>();
        PooledValueTaskSource<string> source = pool.Rent();

        string? receivedValue = null;
        Exception? receivedException = null;

        source.SetDeliveryHandler((value, ex) =>
        {
            receivedValue = value;
            receivedException = ex;
        });

        var expectedException = new InvalidOperationException("Test error");
        source.SetException(expectedException);

        try
        {
            await source.Task.ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // Expected
        }

        await Assert.That(receivedValue).IsNull();
        await Assert.That(receivedException).IsSameReferenceAs(expectedException);
    }

    [Test]
    public async Task SourceWithoutPool_CompletesSuccessfully()
    {
        // Create a source directly without going through pool
        var source = new PooledValueTaskSource<int>();

        source.SetResult(42);
        int result = await source.Task.ConfigureAwait(false);

        await Assert.That(result).IsEqualTo(42);
        // No pool to return to - should not throw
    }

    [Test]
    public async Task HasCompleted_ResetAfterAwait()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();

        // First completion
        await Assert.That(source.TrySetResult(1)).IsTrue();
        await source.Task.ConfigureAwait(false);

        // Get the same instance back
        PooledValueTaskSource<int> sameSource = pool.Rent();
        await Assert.That(source).IsSameReferenceAs(sameSource);

        // Should be able to complete again (hasCompleted was reset)
        await Assert.That(sameSource.TrySetResult(2)).IsTrue();
        int result = await sameSource.Task.ConfigureAwait(false);
        await Assert.That(result).IsEqualTo(2);
    }

    [Test]
    public async Task ObserveForFireAndForget_ReturnsToPool_WhenCompletedImmediately()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();

        // Complete before observing
        source.SetResult(42);
        source.ObserveForFireAndForget();

        // Already-completed observation returns synchronously, so rent again immediately
        // to verify the returned source is reusable deterministically.
        PooledValueTaskSource<int> sameSource = pool.Rent();

        await Assert.That(source).IsSameReferenceAs(sameSource);
        sameSource.SetResult(43);
        await sameSource.Task.ConfigureAwait(false);
    }

    [Test]
    public async Task ObserveForFireAndForget_ReturnsToPool_WhenCompletedAsynchronously()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();

        // The fire-and-forget continuation runs GetResult on a pool thread, and the delivery
        // handler is its last observable step before the finally block returns the source.
        var continuationRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetDeliveryHandler((_, _) => continuationRan.TrySetResult());

        // Observe before completing (registers continuation)
        source.ObserveForFireAndForget();

        // Complete after observing - should trigger continuation
        source.SetResult(42);

        await continuationRan.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

        PooledValueTaskSource<int> returned = await RentUntilReusedAsync(pool, source).ConfigureAwait(false);
        await Assert.That(returned).IsSameReferenceAs(source);
        returned.SetResult(43);
        await returned.Task.ConfigureAwait(false);
    }

    [Test]
    public async Task ObserveForFireAndForget_HandlesException_WithoutThrowing()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();

        source.SetException(new InvalidOperationException("Test"));
        source.ObserveForFireAndForget();

        PooledValueTaskSource<int> reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(source);
        reused.SetResult(42);
        await reused.Task.ConfigureAwait(false);
    }

    [Test]
    public async Task ObserveForFireAndForget_InvokesDeliveryHandler()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();
        int? receivedValue = null;
        Exception? receivedException = null;

        source.SetDeliveryHandler((value, ex) =>
        {
            receivedValue = value;
            receivedException = ex;
        });

        source.SetResult(42);
        source.ObserveForFireAndForget();

        await Task.Yield();

        await Assert.That(receivedValue).IsEqualTo(42);
        await Assert.That(receivedException).IsNull();
    }

    [Test]
    public async Task ObserveForFireAndForget_InvokesDeliveryHandler_OnException()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);

        PooledValueTaskSource<int> source = pool.Rent();
        int? receivedValue = null;
        Exception? receivedException = null;

        source.SetDeliveryHandler((value, ex) =>
        {
            receivedValue = value;
            receivedException = ex;
        });

        var expectedException = new InvalidOperationException("Test");
        source.SetException(expectedException);
        source.ObserveForFireAndForget();

        await Task.Yield();

        await Assert.That(receivedValue).IsEqualTo(default(int));
        await Assert.That(receivedException).IsSameReferenceAs(expectedException);
    }

    [Test]
    public async Task RunContinuationsAsynchronously_SurvivesResetAndReuse()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        PooledValueTaskSource<int> source = pool.Rent();

        source.SetResult(1);
        await source.Task.ConfigureAwait(false);

        PooledValueTaskSource<int> reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(source);

        int result = await CompleteWithoutRunningContinuationInlineAsync(
            reused.Task,
            () => reused.SetResult(2)).ConfigureAwait(false);

        await Assert.That(result).IsEqualTo(2);
    }

    [Test]
    public async Task InlineContinuationMode_ResetsToAsynchronousWhenReused()
    {
        var pool = new ValueTaskSourcePool<int>(maxPoolSize: 1);
        PooledValueTaskSource<int> source = pool.Rent();
        source.SetRunContinuationsAsynchronously(false);
        System.Runtime.CompilerServices.ValueTaskAwaiter<int> awaiter = source.Task.GetAwaiter();
        bool continuationRan = false;
        awaiter.UnsafeOnCompleted(() => continuationRan = true);

        source.SetResult(1);

        await Assert.That(continuationRan).IsTrue();
        await Assert.That(awaiter.GetResult()).IsEqualTo(1);

        PooledValueTaskSource<int> reused = pool.Rent();
        await Assert.That(reused).IsSameReferenceAs(source);
        int result = await CompleteWithoutRunningContinuationInlineAsync(
            reused.Task,
            () => reused.SetResult(2)).ConfigureAwait(false);

        await Assert.That(result).IsEqualTo(2);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReadyBatch_ThrowingInlineContinuation_DoesNotStrandLaterCompletions(bool succeeds)
    {
        await using var pool = new ValueTaskSourcePool<RecordMetadata>(maxPoolSize: 2);
        PooledValueTaskSource<RecordMetadata> first = pool.Rent();
        PooledValueTaskSource<RecordMetadata> second = pool.Rent();
        first.SetRunContinuationsAsynchronously(false);
        second.SetRunContinuationsAsynchronously(false);
        System.Runtime.CompilerServices.ValueTaskAwaiter<RecordMetadata> firstAwaiter = first.Task.GetAwaiter();
        ValueTask<RecordMetadata> secondTask = second.Task;
        firstAwaiter.UnsafeOnCompleted(static () => throw new InvalidOperationException("expected"));
        PooledValueTaskSource<RecordMetadata>[] sources = ProducerContainerPools.CompletionSources.Rent(2);
        sources[0] = first;
        sources[1] = second;
        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition("test-topic", 0),
            new RecordBatch { Records = Array.Empty<Record>() },
            sources,
            completionSourcesCount: 2,
            recordCount: 2,
            dataSize: 0);
        ValueTask<bool> doneTask = batch.DoneTask;

        if (succeeds)
        {
            batch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
            await Assert.That(firstAwaiter.GetResult().Offset).IsEqualTo(7);
            await Assert.That((await secondTask.ConfigureAwait(false)).Offset).IsEqualTo(8);
        }
        else
        {
            batch.Fail(new InvalidOperationException("delivery failed"));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                _ = firstAwaiter.GetResult();
                await Task.CompletedTask;
            });
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await secondTask.ConfigureAwait(false));
        }

        await Assert.That(await doneTask.ConfigureAwait(false)).IsEqualTo(succeeds);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReadyBatch_AsynchronousSourceFault_DoesNotStrandSiblingCompletions(bool succeeds)
    {
        await using var pool = new ValueTaskSourcePool<RecordMetadata>(maxPoolSize: 3);
        PooledValueTaskSource<RecordMetadata> first = pool.Rent();
        PooledValueTaskSource<RecordMetadata> faulted = pool.Rent();
        PooledValueTaskSource<RecordMetadata> third = pool.Rent();
        ValueTask<RecordMetadata> firstTask = first.Task;
        ValueTask<RecordMetadata> faultedTask = faulted.Task;
        ValueTask<RecordMetadata> thirdTask = third.Task;
        CompleteCoreWithoutUpdatingSourceState(faulted);

        PooledValueTaskSource<RecordMetadata>[] sources = ProducerContainerPools.CompletionSources.Rent(3);
        sources[0] = first;
        sources[1] = faulted;
        sources[2] = third;
        var batch = new ReadyBatch();
        batch.Initialize(
            new TopicPartition("test-topic", 0),
            new RecordBatch { Records = Array.Empty<Record>() },
            sources,
            completionSourcesCount: 3,
            recordCount: 3,
            dataSize: 0);

        if (succeeds)
        {
            batch.CompleteSend(baseOffset: 7, DateTimeOffset.UtcNow);
            await Assert.That((await firstTask.ConfigureAwait(false)).Offset).IsEqualTo(7);
            _ = await faultedTask.ConfigureAwait(false);
            await Assert.That((await thirdTask.ConfigureAwait(false)).Offset).IsEqualTo(9);
        }
        else
        {
            var expected = new InvalidOperationException("delivery failed");
            batch.Fail(expected);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await firstTask.ConfigureAwait(false));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await faultedTask.ConfigureAwait(false));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await thirdTask.ConfigureAwait(false));
        }
    }

    private static void CompleteCoreWithoutUpdatingSourceState(
        PooledValueTaskSource<RecordMetadata> source)
    {
        FieldInfo coreField = typeof(PooledValueTaskSource<RecordMetadata>).GetField(
            "_core",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var core = (ManualResetValueTaskSourceCore<RecordMetadata>)coreField.GetValue(source)!;
        core.SetResult(default!);
        coreField.SetValue(source, core);
    }

    [Test]
    public async Task ReadyBatchDoneTask_RunContinuationsAsynchronously_SurvivesResetAndReuse()
    {
        var batch = new ReadyBatch();

        InitializeBatch(batch);
        ValueTask<bool> firstTask = batch.DoneTask;
        batch.CompleteDelivery();
        await firstTask.ConfigureAwait(false);
        batch.Reset();

        InitializeBatch(batch);
        bool result = await CompleteWithoutRunningContinuationInlineAsync(
            batch.DoneTask,
            batch.CompleteDelivery).ConfigureAwait(false);

        await Assert.That(result).IsTrue();

        batch.Reset();
    }

    [Test]
    public async Task ReadyBatchDoneTask_ResetBeforeContinuationConsumesResult_RemainsValid()
    {
        var batch = new ReadyBatch();
        InitializeBatch(batch);

        using var continuationStarted = new ManualResetEventSlim();
        using var releaseContinuation = new ManualResetEventSlim();
        using var continuationFinished = new ManualResetEventSlim();
        System.Runtime.CompilerServices.ValueTaskAwaiter<bool> awaiter = batch.DoneTask.GetAwaiter();
        Exception? continuationException = null;
        bool result = false;

        awaiter.UnsafeOnCompleted(() =>
        {
            continuationStarted.Set();
            releaseContinuation.Wait();
            try
            {
                result = awaiter.GetResult();
            }
            catch (Exception exception)
            {
                continuationException = exception;
            }
            finally
            {
                continuationFinished.Set();
            }
        });

        try
        {
            batch.CompleteDelivery();
            await Assert.That(continuationStarted.Wait(TimeSpan.FromSeconds(5))).IsTrue();

            // Pool return resets ReadyBatch before an asynchronous DoneTask continuation
            // necessarily consumes the result. The captured task must remain independent.
            batch.Reset();
            releaseContinuation.Set();

            await Assert.That(continuationFinished.Wait(TimeSpan.FromSeconds(5))).IsTrue();
            if (continuationException is not null)
            {
                ExceptionDispatchInfo.Capture(continuationException).Throw();
            }

            await Assert.That(result).IsTrue();
        }
        finally
        {
            releaseContinuation.Set();
            batch.Reset();
        }
    }

    [Test]
    public async Task ReadyBatchDoneTask_RegistrationIntentRace_CapturesStartedLifecycle()
    {
        var batch = new ReadyBatch();
        InitializeBatch(batch);

        using var observerIntentPublished = new ManualResetEventSlim();
        using var continueGetter = new ManualResetEventSlim();
        using var lifecycleStarted = new ManualResetEventSlim();
        batch.AfterDoneTaskObserverIntentPublishedForTest = () =>
        {
            observerIntentPublished.Set();
            continueGetter.Wait();
        };

        Task<ValueTask<bool>> getterTask = Task.Run(() => batch.DoneTask);
        try
        {
            await Assert.That(observerIntentPublished.Wait(TimeSpan.FromSeconds(5))).IsTrue();

            var lifecycleTask = Task.Run(() =>
            {
                lifecycleStarted.Set();
                batch.Fail(new InvalidOperationException("expected"));
                batch.Reset();
                InitializeBatch(batch);
                batch.CompleteDelivery();
                batch.Reset();
                InitializeBatch(batch);
            });

            await Assert.That(lifecycleStarted.Wait(TimeSpan.FromSeconds(5))).IsTrue();
            await Task.WhenAny(lifecycleTask, Task.Delay(TimeSpan.FromSeconds(1))).ConfigureAwait(false);

            continueGetter.Set();
            await lifecycleTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            ValueTask<bool> capturedTask = await getterTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            bool result = await capturedTask.AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

            await Assert.That(result).IsFalse();
        }
        finally
        {
            batch.AfterDoneTaskObserverIntentPublishedForTest = null;
            continueGetter.Set();
            batch.CompleteDelivery();
            batch.Reset();
        }
    }

    [Test]
    public async Task ReadyBatchDoneTask_SourcePublicationRacesWithMultipleReuses_CompletesCapturedLifecycle()
    {
        var batch = new ReadyBatch();
        InitializeBatch(batch);

        using var observerRegistered = new ManualResetEventSlim();
        using var continueGetter = new ManualResetEventSlim();
        batch.AfterDoneTaskObserverRegisteredForTest = () =>
        {
            observerRegistered.Set();
            continueGetter.Wait();
        };

        Task<ValueTask<bool>> getterTask = Task.Run(() => batch.DoneTask);
        try
        {
            await Assert.That(observerRegistered.Wait(TimeSpan.FromSeconds(5))).IsTrue();

            batch.Fail(new InvalidOperationException("expected"));
            batch.Reset();
            InitializeBatch(batch);
            batch.CompleteDelivery();
            batch.Reset();
            InitializeBatch(batch);
            batch.AfterDoneTaskObserverRegisteredForTest = null;

            continueGetter.Set();
            ValueTask<bool> capturedTask = await getterTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            bool result = await capturedTask.AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);

            await Assert.That(result).IsFalse();
        }
        finally
        {
            batch.AfterDoneTaskObserverRegisteredForTest = null;
            continueGetter.Set();
            batch.CompleteDelivery();
            batch.Reset();
        }
    }

    private static async Task<T> CompleteWithoutRunningContinuationInlineAsync<T>(
        ValueTask<T> valueTask,
        Action complete)
    {
        System.Runtime.CompilerServices.ValueTaskAwaiter<T> awaiter = valueTask.GetAwaiter();
        var releaseContinuation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continuationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        awaiter.UnsafeOnCompleted(() =>
        {
            try
            {
                releaseContinuation.Task.GetAwaiter().GetResult();
                continuationFinished.SetResult();
            }
            catch (Exception ex)
            {
                continuationFinished.SetException(ex);
            }
        });

        Exception? completionException = null;
        var completionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completionReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completionThread = new Thread(() =>
        {
            try
            {
                completionStarted.SetResult();
                complete();
            }
            catch (Exception ex)
            {
                completionException = ex;
            }
            finally
            {
                completionReturned.SetResult();
            }
        })
        {
            IsBackground = true,
            Name = "ValueTaskSource completion probe"
        };

        completionThread.Start();
        if (!completionStarted.Task.Wait(TimeSpan.FromSeconds(5)))
        {
            throw new TimeoutException("Completion probe thread did not start.");
        }

        bool completedBeforeRelease = completionReturned.Task.Wait(TimeSpan.FromSeconds(2));

        releaseContinuation.SetResult();

        if (!completionReturned.Task.Wait(TimeSpan.FromSeconds(30)))
        {
            throw new TimeoutException("Completion did not return after releasing continuation.");
        }

        if (completionException is not null)
        {
            ExceptionDispatchInfo.Capture(completionException).Throw();
        }

        await continuationFinished.Task.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);

        await Assert.That(completedBeforeRelease).IsTrue();
        return awaiter.GetResult();
    }

    /// <summary>
    /// Rents until <paramref name="expected"/> comes back. Call it only after the continuation
    /// that returns <paramref name="expected"/> has been observed, so the remaining window is
    /// the tail of that continuation's GetResult. Sources rented in the meantime are held,
    /// never completed or returned: a single-slot pool would otherwise retain the stray source
    /// and reject <paramref name="expected"/>'s return, so this loop would never terminate.
    /// </summary>
    private static async Task<PooledValueTaskSource<int>> RentUntilReusedAsync(
        ValueTaskSourcePool<int> pool,
        PooledValueTaskSource<int> expected)
    {
        long deadline = Environment.TickCount64 + 30_000;
        while (true)
        {
            PooledValueTaskSource<int> source = pool.Rent();
            if (ReferenceEquals(source, expected))
            {
                return source;
            }

            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("The expected source was not returned to the pool.");
            }

            await Task.Yield();
        }
    }

    private static void InitializeBatch(ReadyBatch batch)
    {
        batch.Initialize(
            new TopicPartition("test-topic", 0),
            new RecordBatch { Records = Array.Empty<Record>() },
            completionSourcesArray: null,
            completionSourcesCount: 0,
            recordCount: 0,
            dataSize: 0);
    }
}
