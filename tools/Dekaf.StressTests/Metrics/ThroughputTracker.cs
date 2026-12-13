using System.Diagnostics;
using Dekaf.StressTests.Scenarios;

namespace Dekaf.StressTests.Metrics;

/// <summary>
/// Thread-safe throughput tracker for stress tests.
/// Uses atomic operations for lock-free counting.
/// </summary>
internal sealed class ThroughputTracker
{
    private const int MaxErrorSamples = 5;

    private long _messageCount;
    private long _byteCount;
    private long _errorCount;
    private long _deliveryErrorCount;
    private readonly Stopwatch _stopwatch = new();
    private readonly List<double> _messagesPerSecondSamples = [];
    private readonly List<ThroughputIntervalSample> _intervalSamples = [];
    private readonly object _samplesLock = new();
    private readonly List<ThroughputErrorSample> _errorSamples = [];
    private readonly object _errorsLock = new();
    // Lock-free fast path once the sample list is full, so error storms don't contend
    // the produce loop just to discard samples.
    private volatile bool _errorSamplesFull;
    private long _lastSampleMessageCount;
    private long _lastSampleTimestamp;
    private double _sampledElapsedSeconds;
    private TimeSpan _cpuTimeStart;
    private double _cpuTimeSeconds;
    private int _startGen0Collections;
    private int _startGen1Collections;
    private int _startGen2Collections;
    private double _startGcPauseDurationMs;
    private RuntimeObservation? _runtimeStart;
    private RuntimeObservation? _runtimeEnd;

    internal Action<DateTimeOffset>? IntervalObserver
    {
        get; set;
    }

    internal ProducerWarmupSnapshot? Warmup
    {
        get; set;
    }

    public long MessageCount => Interlocked.Read(ref _messageCount);
    public long ByteCount => Interlocked.Read(ref _byteCount);
    public long ErrorCount => Interlocked.Read(ref _errorCount);
    public long DeliveryErrorCount => Interlocked.Read(ref _deliveryErrorCount);
    public TimeSpan Elapsed => _stopwatch.Elapsed;

    /// <summary>
    /// Process CPU time consumed over the Start/Stop window (valid after Stop).
    /// CPU cost per message differentiates client efficiency even when the broker
    /// caps throughput.
    /// </summary>
    public double CpuTimeSeconds => _cpuTimeSeconds;

    public void Start()
    {
        _runtimeStart = RuntimeObservation.Capture();
        _stopwatch.Start();
        _cpuTimeStart = Environment.CpuUsage.TotalTime;
        _lastSampleTimestamp = Stopwatch.GetTimestamp();
        _lastSampleMessageCount = 0;
        _sampledElapsedSeconds = 0;
        _startGen0Collections = GC.CollectionCount(0);
        _startGen1Collections = GC.CollectionCount(1);
        _startGen2Collections = GC.CollectionCount(2);
        _startGcPauseDurationMs = GC.GetTotalPauseDuration().TotalMilliseconds;
    }

    public void Stop()
    {
        _stopwatch.Stop();
        _cpuTimeSeconds = (Environment.CpuUsage.TotalTime - _cpuTimeStart).TotalSeconds;
        _runtimeEnd = RuntimeObservation.Capture();
    }

    public void RecordMessage(int bytes)
    {
        Interlocked.Increment(ref _messageCount);
        Interlocked.Add(ref _byteCount, bytes);
    }

    public void RecordMessages(long count, long bytes)
    {
        Interlocked.Add(ref _messageCount, count);
        Interlocked.Add(ref _byteCount, bytes);
    }

    public void RecordError()
    {
        RecordErrorCore(errorType: null, message: null, details: null, operation: null, messageIndex: null);
    }

    public void RecordError(Exception exception, string? operation = null, long? messageIndex = null)
    {
        AddErrorSample(Interlocked.Increment(ref _errorCount), exception, operation, messageIndex);
    }

    public void RecordError(string errorType, string? message, string? operation = null, long? messageIndex = null)
    {
        RecordErrorCore(errorType, message, details: null, operation, messageIndex);
    }

    /// <summary>
    /// Records broker-side delivery failures of messages this client had already accepted
    /// (i.e. counted in <see cref="MessageCount"/>). Kept separate from <see cref="RecordError"/>:
    /// loop errors happen before a message is accepted, delivery errors after — the distinction
    /// is what lets undelivered loss be computed as accepted - delivered - deliveryErrors.
    /// Count-only overload for metric listeners that observe failures in bulk (per batch).
    /// </summary>
    public void RecordDeliveryErrors(long count)
    {
        Interlocked.Add(ref _deliveryErrorCount, count);
    }

    /// <summary>
    /// Records a single delivery failure with exception detail for the failure report.
    /// </summary>
    public void RecordDeliveryError(string errorType, string? message, string? operation = null, long? messageIndex = null)
    {
        AddErrorSample(Interlocked.Increment(ref _deliveryErrorCount), errorType, message, details: null, operation, messageIndex);
    }

    /// <summary>
    /// Records exception detail for a delivery failure whose count is already tracked
    /// elsewhere (e.g. via the producer's error metric), without double-counting.
    /// </summary>
    public void RecordDeliveryErrorDetail(Exception exception, string? operation = null, long? messageIndex = null)
    {
        AddErrorSample(DeliveryErrorCount, exception, operation, messageIndex);
    }

    private void RecordErrorCore(
        string? errorType,
        string? message,
        string? details,
        string? operation,
        long? messageIndex)
    {
        long errorNumber = Interlocked.Increment(ref _errorCount);
        AddErrorSample(errorNumber, errorType, message, details, operation, messageIndex);
    }

    private void AddErrorSample(long errorNumber, Exception exception, string? operation, long? messageIndex)
    {
        // Checked before formatting: rendering a stack trace per message during an
        // error storm would contend the produce loop for nothing once samples are full.
        if (_errorSamplesFull)
        {
            return;
        }

        AddErrorSample(
            errorNumber,
            exception.GetType().FullName ?? exception.GetType().Name,
            exception.Message,
            exception.ToString(),
            operation,
            messageIndex);
    }

    private void AddErrorSample(
        long errorNumber,
        string? errorType,
        string? message,
        string? details,
        string? operation,
        long? messageIndex)
    {
        if (_errorSamplesFull)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(errorType) && string.IsNullOrWhiteSpace(message) && string.IsNullOrWhiteSpace(details))
        {
            return;
        }

        lock (_errorsLock)
        {
            if (_errorSamples.Count >= MaxErrorSamples)
            {
                _errorSamplesFull = true;
                return;
            }

            _errorSamples.Add(new ThroughputErrorSample
            {
                ErrorNumber = errorNumber,
                OccurredAtUtc = DateTime.UtcNow,
                ElapsedSeconds = _stopwatch.Elapsed.TotalSeconds,
                AcceptedMessagesAtError = MessageCount,
                MessageIndex = messageIndex,
                Operation = string.IsNullOrWhiteSpace(operation) ? null : operation,
                ExceptionType = string.IsNullOrWhiteSpace(errorType) ? "Unknown" : errorType,
                Message = string.IsNullOrWhiteSpace(message) ? null : message,
                Details = string.IsNullOrWhiteSpace(details) ? null : details
            });
        }
    }

    public void TakeSample()
    {
        long now = Stopwatch.GetTimestamp();
        long currentCount = MessageCount;

        double elapsedSeconds = Stopwatch.GetElapsedTime(_lastSampleTimestamp, now).TotalSeconds;
        if (elapsedSeconds > 0)
        {
            long messagesInInterval = currentCount - _lastSampleMessageCount;
            double rate = messagesInInterval / elapsedSeconds;

            DateTimeOffset capturedAtUtc = DateTimeOffset.UtcNow;
            IntervalObserver?.Invoke(capturedAtUtc);
            lock (_samplesLock)
            {
                _messagesPerSecondSamples.Add(rate);
                _intervalSamples.Add(new ThroughputIntervalSample
                {
                    CapturedAtUtc = capturedAtUtc,
                    ElapsedSeconds = _stopwatch.Elapsed.TotalSeconds,
                    MessagesPerSecond = rate,
                    AcceptedMessages = currentCount,
                    Runtime = RuntimeObservation.Capture(),
                    Gen0Collections = GC.CollectionCount(0) - _startGen0Collections,
                    Gen1Collections = GC.CollectionCount(1) - _startGen1Collections,
                    Gen2Collections = GC.CollectionCount(2) - _startGen2Collections,
                    GcPauseDurationMs = Math.Max(
                        0,
                        GC.GetTotalPauseDuration().TotalMilliseconds - _startGcPauseDurationMs)
                });
                _sampledElapsedSeconds += elapsedSeconds;
            }
        }

        _lastSampleTimestamp = now;
        _lastSampleMessageCount = currentCount;
    }

    public double GetAverageMessagesPerSecond()
    {
        if (_stopwatch.Elapsed.TotalSeconds == 0)
        {
            return 0;
        }

        return MessageCount / _stopwatch.Elapsed.TotalSeconds;
    }

    public double GetAverageBytesPerSecond()
    {
        if (_stopwatch.Elapsed.TotalSeconds == 0)
        {
            return 0;
        }

        return ByteCount / _stopwatch.Elapsed.TotalSeconds;
    }

    public double GetAverageMegabytesPerSecond()
    {
        return GetAverageBytesPerSecond() / (1024.0 * 1024.0);
    }

    public ThroughputSnapshot GetSnapshot()
    {
        List<double> samplesCopy;
        List<ThroughputIntervalSample> intervalSamplesCopy;
        double sampledElapsedSeconds;
        lock (_samplesLock)
        {
            samplesCopy = [.. _messagesPerSecondSamples];
            intervalSamplesCopy = [.. _intervalSamples];
            sampledElapsedSeconds = _sampledElapsedSeconds;
        }

        List<ThroughputErrorSample> errorSamplesCopy;
        lock (_errorsLock)
        {
            errorSamplesCopy = [.. _errorSamples];
        }

        return new ThroughputSnapshot
        {
            TotalMessages = MessageCount,
            TotalBytes = ByteCount,
            TotalErrors = ErrorCount,
            TotalDeliveryErrors = DeliveryErrorCount,
            ElapsedSeconds = _stopwatch.Elapsed.TotalSeconds,
            AverageMessagesPerSecond = GetAverageMessagesPerSecond(),
            AverageMegabytesPerSecond = GetAverageMegabytesPerSecond(),
            MessagesPerSecondSamples = samplesCopy,
            IntervalSamples = intervalSamplesCopy,
            SampledElapsedSeconds = sampledElapsedSeconds,
            ErrorSamples = errorSamplesCopy,
            Warmup = Warmup,
            RuntimeStart = _runtimeStart,
            RuntimeEnd = _runtimeEnd
        };
    }
}

internal sealed class ThroughputSnapshot
{
    public ProducerWarmupSnapshot? Warmup
    {
        get; init;
    }
    public RuntimeObservation? RuntimeStart
    {
        get; init;
    }
    public RuntimeObservation? RuntimeEnd
    {
        get; init;
    }
    public required long TotalMessages
    {
        get; init;
    }
    public required long TotalBytes
    {
        get; init;
    }
    public required long TotalErrors
    {
        get; init;
    }

    /// <summary>
    /// Broker-side delivery failures of accepted messages. Absent from older result
    /// files, so it defaults to zero on deserialization.
    /// </summary>
    public long TotalDeliveryErrors
    {
        get; init;
    }

    public required double ElapsedSeconds
    {
        get; init;
    }
    public required double AverageMessagesPerSecond
    {
        get; init;
    }
    public required double AverageMegabytesPerSecond
    {
        get; init;
    }
    public required List<double> MessagesPerSecondSamples
    {
        get; init;
    }
    public List<ThroughputIntervalSample> IntervalSamples
    {
        get; init;
    } = [];

    /// <summary>
    /// Sum of intervals represented by <see cref="MessagesPerSecondSamples"/>. Excludes
    /// unsampled work after sampler shutdown, such as a producer's final flush.
    /// </summary>
    public double SampledElapsedSeconds
    {
        get; init;
    }

    public List<ThroughputErrorSample> ErrorSamples
    {
        get; init;
    } = [];
}

internal sealed class ThroughputIntervalSample
{
    public long AcceptedMessages
    {
        get; init;
    }
    public RuntimeObservation? Runtime
    {
        get; init;
    }
    public required DateTimeOffset CapturedAtUtc
    {
        get; init;
    }
    public required double ElapsedSeconds
    {
        get; init;
    }
    public required double MessagesPerSecond
    {
        get; init;
    }
    public int Gen0Collections
    {
        get; init;
    }
    public int Gen1Collections
    {
        get; init;
    }
    public int Gen2Collections
    {
        get; init;
    }
    public double GcPauseDurationMs
    {
        get; init;
    }
}

internal sealed class ThroughputErrorSample
{
    public required long ErrorNumber
    {
        get; init;
    }
    public required DateTime OccurredAtUtc
    {
        get; init;
    }
    public required double ElapsedSeconds
    {
        get; init;
    }
    public required long AcceptedMessagesAtError
    {
        get; init;
    }
    public long? MessageIndex
    {
        get; init;
    }
    public string? Operation
    {
        get; init;
    }
    public required string ExceptionType
    {
        get; init;
    }
    public string? Message
    {
        get; init;
    }
    public string? Details
    {
        get; init;
    }
}
