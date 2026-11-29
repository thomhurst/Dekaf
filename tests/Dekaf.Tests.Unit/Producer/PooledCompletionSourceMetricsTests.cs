using System.Diagnostics.Metrics;
using System.Reflection;
using System.Threading.Tasks.Sources;
using Dekaf.Diagnostics;
using Dekaf.Producer;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Producer;

[NotInParallel("MeterListener")]
public sealed class PooledCompletionSourceMetricsTests
{
    [Test]
    [Arguments(CompletionKind.Result)]
    [Arguments(CompletionKind.Exception)]
    [Arguments(CompletionKind.Canceled)]
    public async Task AsynchronousCompletionSourceFault_IsIsolatedAndRecorded(CompletionKind completionKind)
    {
        long inlineExceptions = 0;
        long sourceFaults = 0;
        using MeterListener listener = CreateCompletionExceptionListener((instrument, measurement) =>
        {
            if (instrument == "dekaf.producer.inline_continuation.exceptions")
            {
                Interlocked.Add(ref inlineExceptions, measurement);
            }
            else if (instrument == "dekaf.producer.completion_source.faults")
            {
                Interlocked.Add(ref sourceFaults, measurement);
            }
        });

        await using var pool = new ValueTaskSourcePool<RecordMetadata>(maxPoolSize: 1);
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();
        CompleteCoreWithoutUpdatingSourceState(source);

        bool completed = Complete(source, completionKind);
        listener.Dispose();

        await Assert.That(completed).IsFalse();
        await Assert.That(Volatile.Read(ref inlineExceptions)).IsEqualTo(0);
        await Assert.That(Volatile.Read(ref sourceFaults)).IsEqualTo(1);
    }

    [Test]
    public async Task ThrowingInlineContinuation_RecordsReleaseMetric()
    {
        long recordedExceptions = 0;
        using MeterListener listener = CreateCompletionExceptionListener((instrument, measurement) =>
        {
            if (instrument == "dekaf.producer.inline_continuation.exceptions")
            {
                Interlocked.Add(ref recordedExceptions, measurement);
            }
        });

        await using var pool = new ValueTaskSourcePool<RecordMetadata>(maxPoolSize: 1);
        PooledValueTaskSource<RecordMetadata> source = pool.Rent();
        source.SetRunContinuationsAsynchronously(false);
        System.Runtime.CompilerServices.ValueTaskAwaiter<RecordMetadata> awaiter = source.Task.GetAwaiter();
        awaiter.UnsafeOnCompleted(static () => throw new InvalidOperationException("expected"));

        bool completed = PooledCompletionSource.TrySetResult(source, new RecordMetadata
        {
            Topic = "test-topic",
            Partition = 0,
            Offset = 0,
            Timestamp = DateTimeOffset.UnixEpoch
        });

        listener.Dispose();

        await Assert.That(completed).IsTrue();
        await Assert.That(Volatile.Read(ref recordedExceptions)).IsEqualTo(1);
        _ = awaiter.GetResult();
    }

    [Test]
    public async Task CompletionExceptionListener_IgnoresOtherThreads()
    {
        long inlineExceptions = 0;
        long sourceFaults = 0;
        using MeterListener listener = CreateCompletionExceptionListener((instrument, measurement) =>
        {
            if (instrument == "dekaf.producer.inline_continuation.exceptions")
            {
                Interlocked.Add(ref inlineExceptions, measurement);
            }
            else if (instrument == "dekaf.producer.completion_source.faults")
            {
                Interlocked.Add(ref sourceFaults, measurement);
            }
        });

        // An ungrouped producer test can emit the same process-wide instruments
        // while this listener is active. Emit deterministically on another thread.
        var otherThread = new Thread(static () =>
        {
            DekafMetrics.InlineContinuationExceptions.Add(100);
            DekafMetrics.CompletionSourceFaults.Add(100);
        })
        {
            IsBackground = true
        };
        otherThread.Start();
        bool joined = otherThread.Join(TimeSpan.FromSeconds(10));

        DekafMetrics.InlineContinuationExceptions.Add(1);
        DekafMetrics.CompletionSourceFaults.Add(1);
        listener.Dispose();

        await Assert.That(joined).IsTrue();
        await Assert.That(Volatile.Read(ref inlineExceptions)).IsEqualTo(1);
        await Assert.That(Volatile.Read(ref sourceFaults)).IsEqualTo(1);
    }

    private static MeterListener CreateCompletionExceptionListener(Action<string, long> onMeasurement)
    {
        // These counters are emitted synchronously by the completion call. Scope
        // observations to this thread; other producer tests also emit them.
        int measurementThreadId = Environment.CurrentManagedThreadId;
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == DekafDiagnostics.MeterName
                && instrument.Name is "dekaf.producer.inline_continuation.exceptions"
                    or "dekaf.producer.completion_source.faults")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, measurement, _, _) =>
        {
            if (Environment.CurrentManagedThreadId == measurementThreadId)
            {
                onMeasurement(instrument.Name, measurement);
            }
        });
        listener.Start();
        return listener;
    }

    private static void CompleteCoreWithoutUpdatingSourceState(PooledValueTaskSource<RecordMetadata> source)
    {
        FieldInfo coreField = typeof(PooledValueTaskSource<RecordMetadata>).GetField(
            "_core",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var core = (ManualResetValueTaskSourceCore<RecordMetadata>)coreField.GetValue(source)!;
        core.SetResult(default!);
        coreField.SetValue(source, core);
    }

    private static bool Complete(
        PooledValueTaskSource<RecordMetadata> source,
        CompletionKind completionKind)
    {
        return completionKind switch
        {
            CompletionKind.Result => PooledCompletionSource.TrySetResult(source, new RecordMetadata
            {
                Topic = "test-topic",
                Partition = 0,
                Offset = 0,
                Timestamp = DateTimeOffset.UnixEpoch
            }),
            CompletionKind.Exception => PooledCompletionSource.TrySetException(
                source,
                new InvalidOperationException("expected source failure")),
            CompletionKind.Canceled => PooledCompletionSource.TrySetCanceled(source, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(completionKind))
        };
    }

    public enum CompletionKind
    {
        Result,
        Exception,
        Canceled
    }
}
