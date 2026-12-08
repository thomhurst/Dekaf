using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Retry;

namespace Dekaf.ShareConsumer;

// Hosting capabilities are opt-in. Record payload capture reuses storage per poll round;
// ordinary share consumers retain their existing record allocation and acknowledgement paths.
internal sealed partial class KafkaShareConsumer<TKey, TValue>
{
    private long _acquisitionStartedTimestamp;
    private bool _hostedProcessing;
    private CancellationToken _hostedRequestCancellationToken;
    private Dictionary<int, KafkaRequestWriteContext>? _hostedRequestContexts;
    long IHostedShareConsumer.AcquisitionStartedTimestamp => _acquisitionStartedTimestamp;

    // Legacy hosts do not supply a separate shutdown budget. Keep their per-call cancellation.
    void IHostedShareConsumer.ObserveAcknowledgements(ShareAcknowledgementCommitCallback observer)
    {
        ((IHostedShareConsumer)this).ObserveAcknowledgements(observer, default);
    }

    void IHostedShareConsumer.ObserveAcknowledgements(ShareAcknowledgementCommitCallback observer,
        CancellationToken requestCancellationToken)
    {
        _hostedProcessing = true;
        _hostedRequestCancellationToken = requestCancellationToken;
        ShareAcknowledgementCommitCallback? applicationCallback = _acknowledgementCommitCallback;
        _acknowledgementCommitCallback = results =>
        {
            observer(results);
            applicationCallback?.Invoke(results);
        };
    }

    void IHostedShareConsumer.AbandonAcquisition(TopicPartition partition, long offset, Dekaf.Metadata.TopicInfo? acquisitionTopic)
    {
        ThrowIfDisposed();
        // Explicit mode tracks only acknowledged records, and the release of one that was not deserialized.
        RemoveRenewedRecord(new AcquiredPartition(partition, acquisitionTopic), offset);
        _ackTracker.Discard(partition, offset, acquisitionTopic);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private KafkaRequestWriteContext? GetHostedRequestContext(int brokerId)
    {
        if (!_hostedRequestCancellationToken.CanBeCanceled)
        {
            return null;
        }

        Dictionary<int, KafkaRequestWriteContext> contexts = _hostedRequestContexts ??= [];
        if (!contexts.TryGetValue(brokerId, out KafkaRequestWriteContext? context))
        {
            context = new KafkaRequestWriteContext(_hostedRequestCancellationToken);
            contexts.Add(brokerId, context);
        }

        return context;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask<TResponse> SendHostedRequestAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        IKafkaConnection connection, TRequest request, short version,
        KafkaRequestWriteContext? context, CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        if (context is not null && context.ResponseCancellationToken.CanBeCanceled)
        {
            if (connection is IKafkaRequestCancellationConnection controlled)
            {
                return controlled.SendWithResponseCancellationAsync<TRequest, TResponse>(
                    request, version, context, cancellationToken);
            }

            // Custom connections without response-cancellation support use the caller's token.
            context.MarkWriteStarted();
            return connection.SendAsync<TRequest, TResponse>(request, version, cancellationToken);
        }

        return SendObservedRequestAsync<TRequest, TResponse>(connection, request, version, context, cancellationToken);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask<TResponse> SendObservedRequestAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        IKafkaConnection connection, TRequest request, short version,
        KafkaRequestWriteContext? context, CancellationToken cancellationToken)
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        if (context is not null && connection is IKafkaRequestWriteObserverConnection observed)
        {
            return observed.SendWithWriteObservationAsync<TRequest, TResponse>(
                request, version, context.WriteStartedCallback, cancellationToken);
        }

        // Custom connections cannot prove their write boundary. Keep caller cancellation and
        // treat a failure after handing them the request as potentially submitted.
        context?.MarkWriteStarted();
        return connection.SendAsync<TRequest, TResponse>(request, version, cancellationToken);
    }

    private Dictionary<TopicPartitionOffset, (int Start, int KeyLength, int ValueLength)>? _rawRecords;
    private System.Buffers.ArrayBufferWriter<byte>? _rawBuffer;

    public ShareAcknowledgementMode AcknowledgementMode => _options.AcknowledgementMode;
    IRetryPolicy? IProcessingRetryPolicySource.RetryPolicy => _options.RetryPolicy;

    void IRawShareRecordAccessor.EnableRawRecordTracking()
    {
        _rawRecords ??= [];
        _rawBuffer ??= new System.Buffers.ArrayBufferWriter<byte>();
    }

    bool IRawShareRecordAccessor.TryGetRawRecord(TopicPartitionOffset record, out byte[]? key, out byte[]? value)
    {
        if (_rawRecords is not null && _rawRecords.TryGetValue(record, out (int Start, int KeyLength, int ValueLength) raw))
        {
            key = raw.KeyLength < 0 ? null : _rawBuffer!.WrittenMemory.Slice(raw.Start, raw.KeyLength).ToArray();
            value = raw.ValueLength < 0 ? null : _rawBuffer!.WrittenMemory
                .Slice(raw.Start + Math.Max(0, raw.KeyLength), raw.ValueLength).ToArray();
            return true;
        }

        key = null;
        value = null;
        return false;
    }

    private void CaptureRawRecord(TopicPartitionOffset record, ReadOnlyMemory<byte>? key, ReadOnlyMemory<byte>? value)
    {
        // Reuse scratch storage per poll round. Successful processing allocates no raw arrays;
        // only a failed record requesting a durable copy materializes its key and value.
        int start = _rawBuffer!.WrittenCount;
        int length = (key?.Length ?? 0) + (value?.Length ?? 0);
        Span<byte> destination = _rawBuffer.GetSpan(length);
        key.GetValueOrDefault().Span.CopyTo(destination);
        value.GetValueOrDefault().Span.CopyTo(destination[(key?.Length ?? 0)..]);
        _rawBuffer.Advance(length);
        _rawRecords![record] = (start, key?.Length ?? -1, value?.Length ?? -1);
    }
}
