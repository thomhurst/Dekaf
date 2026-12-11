using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Dekaf.Consumer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Tests for the <see cref="MpscFetchBuffer"/> multi-producer single-consumer ring buffer.
/// Validates write/read semantics, capacity enforcement, wait behavior, completion signaling,
/// and concurrent producer/consumer correctness.
/// </summary>
public class MpscFetchBufferTests
{
    private static PendingFetchData CreateDummy(string topic = "test-topic", int partition = 0)
    {
        return PendingFetchData.Create(topic, partition, Array.Empty<RecordBatch>());
    }

    #region TryWrite / TryRead basic operations

    [Test]
    public async Task TryWrite_TryRead_SingleItem_RoundTrips()
    {
        var buffer = new MpscFetchBuffer(4);
        PendingFetchData item = CreateDummy();

        bool written = buffer.TryWrite(item);
        await Assert.That(written).IsTrue();

        bool read = buffer.TryRead(out PendingFetchData? result);
        await Assert.That(read).IsTrue();
        await Assert.That(result).IsEqualTo(item);

        // Cleanup
        item.Dispose();
    }

    [Test]
    public async Task TryRead_EmptyBuffer_ReturnsFalse()
    {
        var buffer = new MpscFetchBuffer(4);

        bool read = buffer.TryRead(out PendingFetchData? result);
        await Assert.That(read).IsFalse();
        await Assert.That(result).IsNull();
    }

    [Test]
    public async Task TryWrite_FullBuffer_ReturnsFalse()
    {
        // Capacity rounds up to power of 2, so capacity=2 gives size=2
        var buffer = new MpscFetchBuffer(2);

        PendingFetchData item1 = CreateDummy("topic", 0);
        PendingFetchData item2 = CreateDummy("topic", 1);
        PendingFetchData item3 = CreateDummy("topic", 2);

        await Assert.That(buffer.TryWrite(item1)).IsTrue();
        await Assert.That(buffer.TryWrite(item2)).IsTrue();
        await Assert.That(buffer.TryWrite(item3)).IsFalse();

        // Cleanup
        buffer.TryRead(out _);
        buffer.TryRead(out _);
        item1.Dispose();
        item2.Dispose();
        item3.Dispose();
    }

    [Test]
    public async Task TryWrite_AfterRead_FreesSlot()
    {
        var buffer = new MpscFetchBuffer(2);

        PendingFetchData item1 = CreateDummy("topic", 0);
        PendingFetchData item2 = CreateDummy("topic", 1);
        PendingFetchData item3 = CreateDummy("topic", 2);

        buffer.TryWrite(item1);
        buffer.TryWrite(item2);

        // Full — read one to free a slot
        buffer.TryRead(out _);

        bool written = buffer.TryWrite(item3);
        await Assert.That(written).IsTrue();

        // Cleanup
        buffer.TryRead(out _);
        buffer.TryRead(out _);
        item1.Dispose();
        item2.Dispose();
        item3.Dispose();
    }

    [Test]
    public async Task TryDrain_ReadsInOrderUpToTheBound()
    {
        var buffer = new MpscFetchBuffer(8);
        PendingFetchData[] items = [CreateDummy("topic", 0), CreateDummy("topic", 1), CreateDummy("topic", 2)];
        foreach (PendingFetchData item in items)
        {
            await Assert.That(buffer.TryWrite(item)).IsTrue();
        }

        var sink = new ListSink([]);
        int firstDrain = buffer.TryDrain(2, ref sink);
        int secondDrain = buffer.TryDrain(8, ref sink);
        int emptyDrain = buffer.TryDrain(8, ref sink);

        await Assert.That(firstDrain).IsEqualTo(2);
        await Assert.That(secondDrain).IsEqualTo(1);
        await Assert.That(emptyDrain).IsEqualTo(0);
        await Assert.That(sink.Items.SequenceEqual(items)).IsTrue();
        await Assert.That(buffer.Count).IsEqualTo(0);

        // Freed slots are reusable after the batched tail update.
        await Assert.That(buffer.TryWrite(items[0])).IsTrue();
        await Assert.That(buffer.TryRead(out PendingFetchData? reread)).IsTrue();
        await Assert.That(reread).IsSameReferenceAs(items[0]);
        foreach (PendingFetchData item in items)
        {
            item.Dispose();
        }
    }

    [Test]
    public async Task TryDrain_ReleasesOneSlotPerWaitingProducer()
    {
        var buffer = new MpscFetchBuffer(2);
        PendingFetchData first = CreateDummy("topic", 0);
        PendingFetchData second = CreateDummy("topic", 1);
        await Assert.That(buffer.TryWrite(first)).IsTrue();
        await Assert.That(buffer.TryWrite(second)).IsTrue();

        // Driven by the semaphore permits the drain releases, not by a deadline.
        Task waiter1 = buffer.WaitToWriteAsync(CancellationToken.None).AsTask();
        Task waiter2 = buffer.WaitToWriteAsync(CancellationToken.None).AsTask();
        await TestWait.UntilAsync(() => buffer.ProducerWaiterCount == 2, TimeSpan.FromSeconds(10));

        var sink = new ListSink([]);
        await Assert.That(buffer.TryDrain(2, ref sink)).IsEqualTo(2);

        // One drain freed two slots, so both producers wake.
        await Task.WhenAll(waiter1, waiter2);
        await Assert.That(GetSpaceAvailableSignalCount(buffer)).IsEqualTo(0);
        first.Dispose();
        second.Dispose();
    }

    private struct ListSink(List<PendingFetchData> items) : IFetchBufferDrainSink
    {
        public readonly List<PendingFetchData> Items = items;

        public readonly void Add(PendingFetchData item)
        {
            Items.Add(item);
        }
    }

    #endregion

    #region WaitToWrite

    [Test]
    public async Task WaitToWriteAsync_MultipleWaiters_RemainSignaled()
    {
        var buffer = new MpscFetchBuffer(1);
        PendingFetchData first = CreateDummy("topic", 0);
        await Assert.That(buffer.TryWrite(first)).IsTrue();

        // No wall-clock deadline: waiter completion is driven deterministically by the
        // SemaphoreSlim releases from TryRead below. A short cts previously flaked under
        // CI thread-pool starvation, which could delay the release continuations past the
        // deadline. A genuinely stuck waiter is caught by the suite-level hang dump.
        Task waiter1 = buffer.WaitToWriteAsync(CancellationToken.None).AsTask();
        Task waiter2 = buffer.WaitToWriteAsync(CancellationToken.None).AsTask();

        await TestWait.UntilAsync(() => buffer.ProducerWaiterCount == 2, TimeSpan.FromSeconds(10));

        await Assert.That(buffer.TryRead(out PendingFetchData? readFirst)).IsTrue();
        readFirst!.Dispose();

        // First read frees one slot -> exactly one waiter is released.
        Task firstReleased = await Task.WhenAny(waiter1, waiter2);
        await Assert.That(firstReleased.IsCompletedSuccessfully).IsTrue();
        int completedWaiterCount =
            (waiter1.IsCompletedSuccessfully ? 1 : 0) +
            (waiter2.IsCompletedSuccessfully ? 1 : 0);
        await Assert.That(completedWaiterCount).IsEqualTo(1);

        PendingFetchData second = CreateDummy("topic", 1);
        await Assert.That(buffer.TryWrite(second)).IsTrue();
        await Assert.That(buffer.TryRead(out PendingFetchData? readSecond)).IsTrue();
        readSecond!.Dispose();

        // Second read frees the remaining slot -> both waiters are released.
        await Task.WhenAll(waiter1, waiter2);
    }

    [Test]
    public async Task WaitToWriteAsync_RecheckDrainsAllReleasedPermits()
    {
        PendingFetchData? readFirst = null;
        PendingFetchData? readSecond = null;
        MpscFetchBuffer? buffer = null;
        int callbackCount = 0;

        buffer = new MpscFetchBuffer(2, afterProducerWaiterCountIncrementedForTesting: () =>
        {
            if (Interlocked.Increment(ref callbackCount) != 1)
            {
                return;
            }

            if (!buffer!.TryRead(out readFirst))
            {
                throw new InvalidOperationException("Expected first read to free a slot.");
            }

            if (!buffer.TryRead(out readSecond))
            {
                throw new InvalidOperationException("Expected second read to free a slot.");
            }
        });

        PendingFetchData first = CreateDummy("topic", 0);
        PendingFetchData second = CreateDummy("topic", 1);
        await Assert.That(buffer.TryWrite(first)).IsTrue();
        await Assert.That(buffer.TryWrite(second)).IsTrue();

        // No wall-clock deadline: the read callback above frees slots and releases the
        // waiter deterministically. A short cts previously flaked under CI thread-pool
        // starvation delaying the release continuation; the suite hang dump is the backstop.
        await buffer.WaitToWriteAsync(CancellationToken.None).AsTask();

        await Assert.That(callbackCount).IsEqualTo(1);
        await Assert.That(GetSpaceAvailableSignalCount(buffer)).IsEqualTo(0);

        readFirst!.Dispose();
        readSecond!.Dispose();
    }

    #endregion

    #region WaitToRead

    [Test]
    public async Task WaitToRead_DataAlreadyAvailable_ReturnsImmediately()
    {
        var buffer = new MpscFetchBuffer(4);
        PendingFetchData item = CreateDummy();
        buffer.TryWrite(item);

        bool result = buffer.WaitToRead(1000, CancellationToken.None);
        await Assert.That(result).IsTrue();

        // Cleanup
        buffer.TryRead(out _);
        item.Dispose();
    }

    [Test]
    public async Task TryWrite_WithOnlyAnAsyncReader_LeavesTheSynchronousEventUnset()
    {
        var buffer = new MpscFetchBuffer(4);
        ValueTask<bool> wait = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None);
        PendingFetchData item = CreateDummy();
        await Assert.That(buffer.TryWrite(item)).IsTrue();

        await Assert.That(await wait).IsTrue();
        var dataAvailable = (ManualResetEventSlim)typeof(MpscFetchBuffer)
            .GetField("_dataAvailable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(buffer)!;
        await Assert.That(dataAvailable.IsSet).IsFalse();

        buffer.TryRead(out _);
        item.Dispose();
    }

    [Test]
    public async Task WaitToRead_DataArrivesAfterDelay_ReturnsTrue()
    {
        var buffer = new MpscFetchBuffer(4);
        PendingFetchData item = CreateDummy();

        // Use a dedicated thread (not thread pool) to avoid starvation on CI
        var writerThread = new Thread(() =>
        {
            Thread.Sleep(50);
            buffer.TryWrite(item);
        })
        {
            IsBackground = true
        };
        writerThread.Start();

        try
        {
            bool result = buffer.WaitToRead(30_000, CancellationToken.None);
            await Assert.That(result).IsTrue();
        }
        finally
        {
            writerThread.Join();
            buffer.TryRead(out _);
            item.Dispose();
        }
    }

    [Test]
    public async Task WaitToRead_CompletedEmptyBuffer_ReturnsFalse()
    {
        var buffer = new MpscFetchBuffer(4);
        buffer.Complete();

        bool result = buffer.WaitToRead(1000, CancellationToken.None);
        await Assert.That(result).IsFalse();
    }

    [Test]
    public async Task WaitToRead_CompletedWithError_ThrowsError()
    {
        var buffer = new MpscFetchBuffer(4);
        var expectedException = new InvalidOperationException("test error");
        buffer.Complete(expectedException);

        Func<bool> act = () => buffer.WaitToRead(1000, CancellationToken.None);
        await Assert.That(act).Throws<InvalidOperationException>()
            .WithMessage("test error");
    }

    [Test]
    public async Task WaitToRead_Cancelled_ThrowsOperationCancelled()
    {
        var buffer = new MpscFetchBuffer(4);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        Func<bool> act = () => buffer.WaitToRead(5000, cts.Token);
        await Assert.That(act).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task WaitToReadAsync_EmptyBuffer_ReturnsWithoutBlockingCaller()
    {
        var buffer = new MpscFetchBuffer(4);
        using var cts = new CancellationTokenSource();

        // The synchronous call returns a pending wait without blocking the caller;
        // IsCompleted == false proves that without a flaky wall-clock measurement.
        Task<bool> waitTask = buffer.WaitToReadAsync(30_000, cts.Token).AsTask();

        await Assert.That(waitTask.IsCompleted).IsFalse();

        await cts.CancelAsync();
        await Assert.That(async () => await waitTask).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task WaitToReadAsync_ConcurrentWait_DoesNotInvalidateActiveWait()
    {
        var buffer = new MpscFetchBuffer(4);
        PendingFetchData item = CreateDummy();
        ValueTask<bool> firstWait = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None);

        try
        {
            ValueTask<bool> overlappingWait = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None);
            await Assert.That(await overlappingWait).IsFalse();
            await Assert.That(firstWait.IsCompleted).IsFalse();

            await Assert.That(buffer.TryWrite(item)).IsTrue();
            await Assert.That(await firstWait).IsTrue();
            await Assert.That(buffer.TryRead(out PendingFetchData? read)).IsTrue();
            await Assert.That(read).IsSameReferenceAs(item);
        }
        finally
        {
            item.Dispose();
            buffer.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_ConcurrentWaitAfterCompletion_DoesNotResetUnconsumedWait()
    {
        var buffer = new MpscFetchBuffer(4);
        ValueTask<bool> firstWait = buffer.WaitToReadAsync(30_000, CancellationToken.None);

        try
        {
            TriggerConsumerTimeout(buffer);
            await TestWait.UntilAsync(() => firstWait.IsCompleted, TimeSpan.FromSeconds(5));

            ValueTask<bool> overlappingWait = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None);
            await Assert.That(await overlappingWait).IsFalse();

            await Assert.That(await firstWait).IsFalse();

            ValueTask<bool> nextWait = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None);
            await Assert.That(nextWait.IsCompleted).IsFalse();
            buffer.Complete();
            await Assert.That(await nextWait).IsFalse();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_ConcurrentWait_DoesNotReplaceActiveCancellation()
    {
        var buffer = new MpscFetchBuffer(4);
        using var firstCts = new CancellationTokenSource();
        using var secondCts = new CancellationTokenSource();
        ValueTask<bool> firstWait = buffer.WaitToReadAsync(Timeout.Infinite, firstCts.Token);

        try
        {
            ValueTask<bool> overlappingWait = buffer.WaitToReadAsync(Timeout.Infinite, secondCts.Token);
            await Assert.That(await overlappingWait).IsFalse();

            await firstCts.CancelAsync();
            await Assert.That(async () => await firstWait)
                .Throws<OperationCanceledException>();
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_DataArrivesBeforePark_SkipsWaiter()
    {
        PendingFetchData item = CreateDummy();
        MpscFetchBuffer? buffer = null;
        buffer = new MpscFetchBuffer(
            4,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerWaitSpinForTesting: () => buffer!.TryWrite(item));

        try
        {
            bool result = await buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None);

            await Assert.That(result).IsTrue();
            await Assert.That(GetConsumerWaiting(buffer)).IsEqualTo(0);
            await Assert.That(IsReadWaiterActive(buffer)).IsFalse();
            await Assert.That(buffer.TryRead(out PendingFetchData? read)).IsTrue();
            await Assert.That(read).IsSameReferenceAs(item);
        }
        finally
        {
            item.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_Timeout_ReturnsFalseAndClearsWaiterState()
    {
        var buffer = new MpscFetchBuffer(4);

        // The 25ms argument is the buffer's own timeout under test; it completes the wait
        // deterministically. The previous outer .WaitAsync(cts) cap raced that release
        // continuation under CI thread-pool starvation. The suite hang dump is the backstop.
        bool timedOut = await buffer.WaitToReadAsync(25, CancellationToken.None).AsTask();

        await Assert.That(timedOut).IsFalse();
        await Assert.That(GetConsumerWaiting(buffer)).IsEqualTo(0);
        await Assert.That(IsReadWaiterActive(buffer)).IsFalse();

        Task<bool> waitTask = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None).AsTask();
        await Assert.That(waitTask.IsCompleted).IsFalse();

        buffer.Complete();

        await Assert.That(await waitTask).IsFalse();
        await Assert.That(GetConsumerWaiting(buffer)).IsEqualTo(0);
        await Assert.That(IsReadWaiterActive(buffer)).IsFalse();
    }

    [Test]
    public async Task WaitToReadAsync_StaleTimeoutCannotCompleteNextWait()
    {
        var timeoutEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTimeout = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutThreadFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffer = new MpscFetchBuffer(
            capacity: 4,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerTimeoutForTesting: () =>
            {
                timeoutEntered.TrySetResult();
                releaseTimeout.Task.GetAwaiter().GetResult();
            },
            afterConsumerTimeoutForTesting: () => timeoutExited.TrySetResult());
        PendingFetchData item = CreateDummy();
        Thread? timeoutThread = null;

        try
        {
            // Keep the real timer dormant and run its callback on a dedicated thread so
            // the stale-timeout gate cannot occupy or starve a ThreadPool worker.
            Task<bool> firstWait = buffer.WaitToReadAsync(30_000, CancellationToken.None).AsTask();
            timeoutThread = new Thread(() =>
            {
                try
                {
                    TriggerConsumerTimeout(buffer);
                    timeoutThreadFinished.TrySetResult();
                }
                catch (Exception exception)
                {
                    timeoutThreadFinished.TrySetException(exception);
                }
            })
            {
                IsBackground = true
            };
            timeoutThread.Start();

            await timeoutEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(buffer.TryWrite(item)).IsTrue();
            await Assert.That(await firstWait).IsTrue();
            await Assert.That(buffer.TryRead(out PendingFetchData? read)).IsTrue();
            await Assert.That(read).IsSameReferenceAs(item);

            Task<bool> nextWait = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None).AsTask();
            releaseTimeout.TrySetResult();
            await timeoutExited.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await timeoutThreadFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(nextWait.IsCompleted).IsFalse();

            buffer.Complete();
            await Assert.That(await nextWait).IsFalse();
        }
        finally
        {
            releaseTimeout.TrySetResult();
            try
            {
                if (timeoutThread is not null)
                {
                    await timeoutThreadFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                item.Dispose();
                buffer.Dispose();
            }
        }
    }

    [Test]
    public async Task WaitToReadAsync_TimeoutCompletionDoesNotHoldWaiterLock()
    {
        using var cancellationStarted = new ManualResetEventSlim();
        using var cancellationFinished = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        Thread? cancellationThread = null;
        bool cancellationFinishedBeforeCompletion = false;
        var buffer = new MpscFetchBuffer(
            capacity: 4,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerTimeoutCompletionForTesting: () =>
            {
                cancellationThread = new Thread(() =>
                {
                    cancellationStarted.Set();
                    cts.Cancel();
                    cancellationFinished.Set();
                });
                cancellationThread.Start();
                cancellationStarted.Wait();
                cancellationFinishedBeforeCompletion = cancellationFinished.Wait(TimeSpan.FromSeconds(5));
            });

        try
        {
            bool result = await buffer.WaitToReadAsync(1, cts.Token);

            await Assert.That(result).IsFalse();
            await Assert.That(cancellationFinishedBeforeCompletion).IsTrue();
        }
        finally
        {
            cancellationThread?.Join();
            buffer.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_TimeoutDoesNotRunContinuationInline()
    {
        var continuationFinished = new TaskCompletionSource<(bool RanInline, bool Result)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var timeoutCallbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int timeoutThreadId = 0;
        int timeoutCallbackActive = 0;
        Exception? failure = null;
        Exception? timeoutThreadException = null;
        Thread? timeoutThread = null;
        var buffer = new MpscFetchBuffer(
            capacity: 4,
            afterProducerWaiterCountIncrementedForTesting: null,
            beforeConsumerTimeoutForTesting: () =>
            {
                Volatile.Write(ref timeoutThreadId, Environment.CurrentManagedThreadId);
                Volatile.Write(ref timeoutCallbackActive, 1);
            },
            afterConsumerTimeoutForTesting: () =>
            {
                Volatile.Write(ref timeoutCallbackActive, 0);
                timeoutCallbackExited.TrySetResult();
            });

        try
        {
            // Keep the real timer dormant and invoke its callback on a dedicated thread.
            // ThreadPool starvation must not decide whether this continuation contract passes.
            System.Runtime.CompilerServices.ValueTaskAwaiter<bool> awaiter = buffer.WaitToReadAsync(30_000, CancellationToken.None).GetAwaiter();
            awaiter.UnsafeOnCompleted(() =>
            {
                bool ranInline = Volatile.Read(ref timeoutCallbackActive) != 0
                    && Environment.CurrentManagedThreadId == Volatile.Read(ref timeoutThreadId);
                try
                {
                    continuationFinished.TrySetResult((ranInline, awaiter.GetResult()));
                }
                catch (Exception exception)
                {
                    continuationFinished.TrySetException(exception);
                }
            });

            timeoutThread = new Thread(() =>
            {
                try
                {
                    TriggerConsumerTimeout(buffer);
                }
                // lgtm[cs/catch-of-all-exceptions] Transfer arbitrary callback failures to the test thread.
                catch (Exception exception)
                {
                    timeoutThreadException = exception;
                    continuationFinished.TrySetException(exception);
                    timeoutCallbackExited.TrySetException(exception);
                }
            })
            {
                IsBackground = true
            };
            timeoutThread.Start();
            // The dedicated thread triggers completion deterministically, but delivery
            // still uses a ThreadPool worker. Allow startup under worker starvation,
            // but fail with a bounded timeout if completion is genuinely lost.
            (bool RanInline, bool Result) completion = await continuationFinished.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await timeoutCallbackExited.Task.WaitAsync(TimeSpan.FromSeconds(60));

            await Assert.That(completion.RanInline).IsFalse();
            await Assert.That(completion.Result).IsFalse();
        }
        // lgtm[cs/catch-of-all-exceptions] Defer arbitrary test failures until the timeout thread is joined.
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            if (timeoutThread is not null && !timeoutThread.Join(TimeSpan.FromSeconds(5)))
            {
                failure = new TimeoutException("The consumer-timeout callback thread did not exit.", failure);
            }
            else
            {
                buffer.Dispose();
                failure = timeoutThreadException ?? failure;
            }
        }

        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [Test]
    public async Task WaitToReadAsync_ResetCancellationSource_ReRegistersCallback()
    {
        var buffer = new MpscFetchBuffer(4);
        PendingFetchData item = CreateDummy();
        using var cts = new CancellationTokenSource();

        try
        {
            Task<bool> firstWait = buffer.WaitToReadAsync(Timeout.Infinite, cts.Token).AsTask();
            await Assert.That(buffer.TryWrite(item)).IsTrue();
            await Assert.That(await firstWait).IsTrue();
            await Assert.That(buffer.TryRead(out PendingFetchData? read)).IsTrue();
            await Assert.That(read).IsSameReferenceAs(item);

            await Assert.That(cts.TryReset()).IsTrue();
            Task<bool> nextWait = buffer.WaitToReadAsync(Timeout.Infinite, cts.Token).AsTask();
            await cts.CancelAsync();

            await Assert.That(async () => await nextWait).Throws<OperationCanceledException>();
        }
        finally
        {
            item.Dispose();
            buffer.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_Dispose_CompletesActiveWait()
    {
        var buffer = new MpscFetchBuffer(4);
        using var cts = new CancellationTokenSource();
        Task<bool> waitTask = buffer.WaitToReadAsync(30_000, cts.Token).AsTask();

        await Assert.That(waitTask.IsCompleted).IsFalse();

        buffer.Dispose();

        await Assert.That(await waitTask).IsFalse();
        await Assert.That(GetConsumerWaiting(buffer)).IsEqualTo(0);
        await Assert.That(IsReadWaiterActive(buffer)).IsFalse();
    }

    [Test]
    [Timeout(120_000)]
    public async Task WaitToReadAsync_DisposeAfterCancellationRegistration_DoesNotReactivateWaiter(
        CancellationToken cancellationToken)
    {
        var registrationCompleted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWaiter = new ManualResetEventSlim();
        using var cts = new CancellationTokenSource();
        var buffer = new MpscFetchBuffer(
            capacity: 4,
            afterProducerWaiterCountIncrementedForTesting: null,
            afterConsumerCancellationRegisteredForTesting: () =>
            {
                registrationCompleted.TrySetResult();
                releaseWaiter.Wait(cancellationToken);
            });

        Task<bool> waitTask = Task.Factory.StartNew(
            () => buffer.WaitToReadAsync(Timeout.Infinite, cts.Token).AsTask().GetAwaiter().GetResult(),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

        try
        {
            await registrationCompleted.Task.WaitAsync(cancellationToken);

            buffer.Dispose();
            releaseWaiter.Set();

            await Assert.That(await waitTask.WaitAsync(cancellationToken)).IsFalse();
            await Assert.That(GetConsumerWaiting(buffer)).IsEqualTo(0);
            await Assert.That(IsReadWaiterActive(buffer)).IsFalse();
        }
        finally
        {
            buffer.Dispose();
            releaseWaiter.Set();
            Task waitObservation = waitTask;
            await waitObservation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    [Test]
    public async Task Dispose_PrefetchProducerCanCompleteAfterBestEffortShutdown()
    {
        var buffer = new MpscFetchBuffer(4);
        var producerCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        buffer.Dispose(producerCompletion.Task);
        buffer.Complete();

        await Assert.That(buffer.IsCompleted).IsTrue();
        await Assert.That(buffer.ProducerSignalsDisposedForTesting).IsFalse();

        producerCompletion.SetResult();
        await TestWait.UntilAsync(
            () => buffer.ProducerSignalsDisposedForTesting,
            TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task Dispose_PrefetchProducerCanObserveReleasedSpaceAfterBestEffortShutdown()
    {
        var buffer = new MpscFetchBuffer(1);
        PendingFetchData item = CreateDummy();
        var producerCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            await Assert.That(buffer.TryWrite(item)).IsTrue();
            Task producerWait = buffer.WaitToWriteAsync(CancellationToken.None).AsTask();
            await TestWait.UntilAsync(() => buffer.ProducerWaiterCount == 1, TimeSpan.FromSeconds(5));

            buffer.Dispose(producerCompletion.Task);
            await Assert.That(buffer.TryRead(out PendingFetchData? read)).IsTrue();
            await producerWait;

            await Assert.That(read).IsSameReferenceAs(item);
            await Assert.That(buffer.ProducerSignalsDisposedForTesting).IsFalse();

            producerCompletion.SetResult();
            await TestWait.UntilAsync(
                () => buffer.ProducerSignalsDisposedForTesting,
                TimeSpan.FromSeconds(5));
        }
        finally
        {
            producerCompletion.TrySetResult();
            item.Dispose();
            buffer.Dispose();
        }
    }

    [Test]
    public async Task WaitToReadAsync_AlreadyCompletedWithError_ThrowsError()
    {
        var buffer = new MpscFetchBuffer(4);
        var expectedException = new InvalidOperationException("test error");
        buffer.Complete(expectedException);

        await Assert.That(async () => await buffer.WaitToReadAsync(1000, CancellationToken.None))
            .Throws<InvalidOperationException>()
            .WithMessage("test error");
    }

    [Test]
    public async Task WaitToReadAsync_CompletedWithErrorWhileWaiting_ThrowsError()
    {
        var buffer = new MpscFetchBuffer(4);
        var expectedException = new InvalidOperationException("test error");

        // Complete(error) releases the waiter deterministically; the previous 10s cts cap
        // raced the completion continuation under CI thread-pool starvation.
        Task<bool> waitTask = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None).AsTask();
        await Assert.That(waitTask.IsCompleted).IsFalse();

        buffer.Complete(expectedException);

        await Assert.That(async () => await waitTask)
            .Throws<InvalidOperationException>()
            .WithMessage("test error");
        await Assert.That(GetConsumerWaiting(buffer)).IsEqualTo(0);
        await Assert.That(IsReadWaiterActive(buffer)).IsFalse();
    }

    [Test]
    public async Task WaitToReadAsync_DataArrivesAfterWait_ReturnsTrue()
    {
        var buffer = new MpscFetchBuffer(4);
        PendingFetchData item = CreateDummy();

        // No wall-clock deadline: the wait is released deterministically by TryWrite's
        // signal below. A short cts previously flaked under CI thread-pool starvation,
        // which could delay the RunContinuationsAsynchronously waiter continuation past
        // the deadline even though the data was already written. A genuinely missed
        // signal is caught by the suite-level hang dump.
        Task<bool> waitTask = buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None).AsTask();
        await Assert.That(waitTask.IsCompleted).IsFalse();

        await Assert.That(buffer.TryWrite(item)).IsTrue();

        await Assert.That(await waitTask).IsTrue();
        await Assert.That(buffer.TryRead(out PendingFetchData? result)).IsTrue();
        await Assert.That(result).IsEqualTo(item);

        item.Dispose();
    }

    [Test]
    public async Task WaitToReadAsync_ManyIdleBuffers_CompleteUnblocksAll()
    {
        const int BufferCount = 32;
        MpscFetchBuffer[] buffers = Enumerable.Range(0, BufferCount)
            .Select(_ => new MpscFetchBuffer(4))
            .ToArray();

        // No wall-clock caps: Complete() below releases every waiter deterministically.
        // The previous 10s cts + elapsed<1s assertions raced the RunContinuationsAsynchronously
        // waiter continuations under CI thread-pool starvation (this test still flaked after
        // #1113 deflaked its siblings). The suite hang dump is the backstop for a real hang.
        Task<bool>[] waitTasks = buffers
            .Select(buffer => buffer.WaitToReadAsync(Timeout.Infinite, CancellationToken.None).AsTask())
            .ToArray();

        await Assert.That(waitTasks.All(task => !task.IsCompleted)).IsTrue();

        foreach (MpscFetchBuffer buffer in buffers)
        {
            buffer.Complete();
        }

        bool[] results = await Task.WhenAll(waitTasks);

        await Assert.That(results.All(result => !result)).IsTrue();
    }

    #endregion

    #region Completion

    [Test]
    public async Task IsCompleted_InitiallyFalse()
    {
        var buffer = new MpscFetchBuffer(4);
        await Assert.That(buffer.IsCompleted).IsFalse();
    }

    [Test]
    public async Task IsCompleted_AfterComplete_IsTrue()
    {
        var buffer = new MpscFetchBuffer(4);
        buffer.Complete();
        await Assert.That(buffer.IsCompleted).IsTrue();
    }

    [Test]
    public async Task Complete_IsIdempotent_FirstErrorPreserved()
    {
        var buffer = new MpscFetchBuffer(4);
        var error = new InvalidOperationException("fatal prefetch error");

        buffer.Complete(error);
        buffer.Complete(null); // Second call should be ignored

        await Assert.That(buffer.IsCompleted).IsTrue();

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
            buffer.WaitToRead(100, CancellationToken.None));
        await Assert.That(ex.Message).IsEqualTo("fatal prefetch error");
    }

    #endregion

    #region Concurrent producer/consumer

    [Test]
    public async Task ConcurrentProducerConsumer_AllItemsTransferred()
    {
        const int ItemCount = 10_000;
        var buffer = new MpscFetchBuffer(64);
        var consumed = new List<int>();

        // Producer: writes itemCount items
        var producerTask = Task.Run(() =>
        {
            for (int i = 0; i < ItemCount; i++)
            {
                PendingFetchData item = CreateDummy("topic", i);
                while (!buffer.TryWrite(item))
                {
                    GcSafeSpin.Pause(100);
                }
            }

            buffer.Complete();
        });

        // Consumer: reads until completed
        var consumerTask = Task.Run(() =>
        {
            while (true)
            {
                if (buffer.TryRead(out PendingFetchData? item))
                {
                    consumed.Add(item.PartitionIndex);
                    item.Dispose();
                }
                else if (buffer.IsCompleted)
                {
                    // Drain remaining
                    while (buffer.TryRead(out PendingFetchData? remaining))
                    {
                        consumed.Add(remaining.PartitionIndex);
                        remaining.Dispose();
                    }

                    break;
                }
                else
                {
                    GcSafeSpin.Pause(10);
                }
            }
        });

        await Task.WhenAll(producerTask, consumerTask);

        await Assert.That(consumed).Count().IsEqualTo(ItemCount);

        // Single producer: ordering is preserved (FIFO within one producer)
        for (int i = 0; i < ItemCount; i++)
        {
            await Assert.That(consumed[i]).IsEqualTo(i);
        }
    }

    [Test]
    public async Task MultipleProducers_SingleConsumer_AllItemsTransferred()
    {
        const int ProducerCount = 4;
        const int ItemsPerProducer = 2_500;
        const int TotalItems = ProducerCount * ItemsPerProducer;
        var buffer = new MpscFetchBuffer(64);
        var consumed = new ConcurrentBag<int>();

        // Multiple producers write concurrently (simulates multi-broker prefetch)
        var producerTasks = new Task[ProducerCount];
        for (int p = 0; p < ProducerCount; p++)
        {
            int producerId = p;
            producerTasks[p] = Task.Run(() =>
            {
                for (int i = 0; i < ItemsPerProducer; i++)
                {
                    PendingFetchData item = CreateDummy("topic", producerId * ItemsPerProducer + i);
                    while (!buffer.TryWrite(item))
                    {
                        GcSafeSpin.Pause(100);
                    }
                }
            });
        }

        // Single consumer
        var consumerTask = Task.Run(() =>
        {
            int count = 0;
            while (count < TotalItems)
            {
                if (buffer.TryRead(out PendingFetchData? item))
                {
                    consumed.Add(item.PartitionIndex);
                    item.Dispose();
                    count++;
                }
                else
                {
                    GcSafeSpin.Pause(10);
                }
            }
        });

        await Task.WhenAll(producerTasks);
        await consumerTask;

        await Assert.That(consumed).Count().IsEqualTo(TotalItems);

        // All items should be unique (no duplicates or lost items)
        var sorted = consumed.OrderBy(x => x).ToList();
        await Assert.That(sorted.Distinct().Count()).IsEqualTo(TotalItems);
    }

    [Test]
    [Timeout(120_000)]
    public async Task LaterProducer_DoesNotWaitForEarlierReservedSlotToCommit(
        CancellationToken cancellationToken)
    {
        var firstReserved = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowFirstCommit = new ManualResetEventSlim();
        var buffer = new MpscFetchBuffer(
            capacity: 2,
            afterProducerWaiterCountIncrementedForTesting: null,
            afterProducerSlotReservedForTesting: sequence =>
            {
                if (sequence == 0)
                {
                    firstReserved.TrySetResult();
                    allowFirstCommit.Wait(cancellationToken);
                }
            });
        PendingFetchData first = CreateDummy("topic", 1);
        PendingFetchData second = CreateDummy("topic", 2);

        Task<bool> firstWrite = StartDedicatedWrite(buffer, first);
        using var readableCts = new CancellationTokenSource();
        Task<bool>? secondWrite = null;
        Task<bool>? waitForReadable = null;
        Exception? firstWriteFailure = null;
        Exception? secondWriteFailure = null;
        bool firstWritten = false;
        try
        {
            try
            {
                await firstReserved.Task.WaitAsync(cancellationToken);
                // Keep the buffer timeout out of the ordering proof. Under full-suite load the
                // test continuation may be delayed while slot 0 is intentionally blocked, so a
                // wall-clock timeout can win before finally releases the producer.
                waitForReadable = buffer.WaitToReadAsync(Timeout.Infinite, readableCts.Token).AsTask();
                await TestWait.UntilAsync(
                    () => GetConsumerWaiting(buffer) == 1 && IsReadWaiterActive(buffer),
                    cancellationToken);

                secondWrite = StartDedicatedWrite(buffer, second);
                await Assert.That(await secondWrite.WaitAsync(cancellationToken)).IsTrue();
                await Assert.That(buffer.Count).IsEqualTo(2);
                await Assert.That(waitForReadable.IsCompleted).IsFalse();
            }
            finally
            {
                allowFirstCommit.Set();
                (firstWritten, firstWriteFailure) = await ObserveDedicatedWriteAsync(
                    firstWrite,
                    cancellationToken);

                if (secondWrite is not null)
                {
                    (_, secondWriteFailure) = await ObserveDedicatedWriteAsync(
                        secondWrite,
                        cancellationToken);
                }
            }

            if (firstWriteFailure is not null)
            {
                ExceptionDispatchInfo.Capture(firstWriteFailure).Throw();
            }

            if (secondWriteFailure is not null)
            {
                ExceptionDispatchInfo.Capture(secondWriteFailure).Throw();
            }

            await Assert.That(firstWritten).IsTrue();
            // firstWrite completion proves slot 0 was published and its reader wake was queued.
            // Bound only the subsequent completion observation so a product wake bug still fails.
            await Assert.That(await waitForReadable!.WaitAsync(
                TimeSpan.FromSeconds(30),
                CancellationToken.None)).IsTrue();
            await Assert.That(buffer.TryRead(out PendingFetchData? firstRead)).IsTrue();
            await Assert.That(firstRead!.PartitionIndex).IsEqualTo(1);
            firstRead.Dispose();
            await Assert.That(buffer.TryRead(out PendingFetchData? secondRead)).IsTrue();
            await Assert.That(secondRead!.PartitionIndex).IsEqualTo(2);
            secondRead.Dispose();
        }
        finally
        {
            readableCts.Cancel();
            if (waitForReadable is not null)
            {
                Task readableObservation = waitForReadable;
                await readableObservation.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

            buffer.Dispose(secondWrite is null ? firstWrite : Task.WhenAll(firstWrite, secondWrite));
        }
    }

    private static Task<bool> StartDedicatedWrite(
        MpscFetchBuffer buffer,
        PendingFetchData item)
    {
        return Task.Factory.StartNew(
            () => buffer.TryWrite(item),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private static async Task<(bool Result, Exception? Failure)> ObserveDedicatedWriteAsync(
        Task<bool> write,
        CancellationToken cancellationToken)
    {
        try
        {
            return (await write.WaitAsync(cancellationToken), null);
        }
        catch (Exception exception)
        {
            return (false, exception);
        }
    }

    #endregion

    #region Capacity rounding

    [Test]
    public async Task Capacity_RoundsUpToPowerOfTwo()
    {
        // Capacity 3 should round up to 4
        var buffer = new MpscFetchBuffer(3);
        await Assert.That(buffer.Capacity).IsEqualTo(4);

        var items = new List<PendingFetchData>();
        for (int i = 0; i < 4; i++)
        {
            PendingFetchData item = CreateDummy("topic", i);
            items.Add(item);
            await Assert.That(buffer.TryWrite(item)).IsTrue();
        }

        // 5th item should fail (capacity is 4)
        PendingFetchData extra = CreateDummy("topic", 4);
        await Assert.That(buffer.TryWrite(extra)).IsFalse();

        // Cleanup
        foreach (PendingFetchData item in items)
        {
            buffer.TryRead(out _);
            item.Dispose();
        }

        extra.Dispose();
    }

    #endregion

    private static int GetSpaceAvailableSignalCount(MpscFetchBuffer buffer)
    {
        FieldInfo field = typeof(MpscFetchBuffer).GetField(
            "_spaceAvailable",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var semaphore = (SemaphoreSlim)field.GetValue(buffer)!;
        return semaphore.CurrentCount;
    }

    private static int GetConsumerWaiting(MpscFetchBuffer buffer)
    {
        FieldInfo field = typeof(MpscFetchBuffer).GetField(
            "_consumerWaiting",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (int)field.GetValue(buffer)!;
    }

    private static bool IsReadWaiterActive(MpscFetchBuffer buffer)
    {
        FieldInfo field = typeof(MpscFetchBuffer).GetField(
            "_readWaiterActive",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        return (bool)field.GetValue(buffer)!;
    }

    private static void TriggerConsumerTimeout(MpscFetchBuffer buffer)
    {
        FieldInfo readWaiterField = typeof(MpscFetchBuffer).GetField(
            "_readWaiter",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        object readWaiter = readWaiterField.GetValue(buffer)!;
        FieldInfo timeoutDeadlineField = readWaiter.GetType().GetField(
            "_timeoutDeadline",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        MethodInfo onTimeout = readWaiter.GetType().GetMethod(
            "OnTimeout",
            BindingFlags.NonPublic | BindingFlags.Instance)!;

        timeoutDeadlineField.SetValue(readWaiter, Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        onTimeout.Invoke(readWaiter, null);
    }
}
