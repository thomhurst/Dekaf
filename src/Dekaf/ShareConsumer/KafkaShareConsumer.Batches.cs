using System.Buffers;
using System.Runtime.CompilerServices;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Telemetry;

namespace Dekaf.ShareConsumer;

internal sealed partial class KafkaShareConsumer<TKey, TValue>
{
    private byte _consumptionMode;
    private ShareBatchAcknowledgements<TKey, TValue>? _batchAcknowledgements;
    private ShareConsumeBatch<TKey, TValue>? _activeShareBatch;
    private ShareBatchHeaderKeys? _batchHeaderKeys;

    private bool HasPendingAcknowledgements => _batchAcknowledgements?.HasPending ?? _ackTracker.HasPending;

    private Dictionary<TopicPartition, List<AcknowledgementBatchData>> FlushAcknowledgements(bool releaseImplicit = false)
    {
        return _batchAcknowledgements?.Flush(releaseImplicit) ?? _ackTracker.Flush(releaseImplicit);
    }

    private void SelectConsumptionMode(bool batch)
    {
        var mode = (byte)(batch ? 2 : 1);
        if (_consumptionMode != 0 && _consumptionMode != mode)
        {
            throw new InvalidOperationException("Use either PollAsync or PollBatchesAsync for a consumer instance.");
        }

        _consumptionMode = mode;
        if (batch)
        {
            _batchAcknowledgements ??= new ShareBatchAcknowledgements<TKey, TValue>(OnBatchRenewal, OnBatchReplay);
        }
    }

    private void OnBatchRenewal(TopicPartition partition, long offset)
    {
        Interlocked.Increment(ref _renewalRequestCount);
        LogRenewalRequested(partition.Topic, partition.Partition, offset);
    }

    private void OnBatchReplay()
    {
        Interlocked.Increment(ref _renewedRecordReplayCount);
    }

    public async IAsyncEnumerable<ShareConsumeBatch<TKey, TValue>> PollBatchesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ThrowIfNotInitialized();
        SelectConsumptionMode(batch: true);
        var acknowledgements = _batchAcknowledgements!;

        while (!cancellationToken.IsCancellationRequested)
        {
            // Checked every round, as in PollAsync: a pending Unsubscribe release and leave finish first.
            if (_pendingReleaseTask is not null)
            {
                await WaitForPendingReleaseAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_subscriptionSnapshot.Count == 0 || Volatile.Read(ref _closed) != 0 || Volatile.Read(ref _disposed) != 0)
            {
                yield break;
            }

            ShareMetrics?.PollStarted();
            var coordinationStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
            try
            {
                await _coordinator.EnsureActiveGroupAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                ShareMetrics?.PollWaitCompleted(coordinationStarted);
            }

            if (_subscriptionSnapshot.Count == 0)
            {
                yield break;
            }

            _assignmentSnapshot = _coordinator.Assignment;

            var assignment = _assignmentSnapshot;
            acknowledgements.RemoveOutsideAssignment(assignment);
            if (assignment.Count == 0)
            {
                var idleStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
                try
                {
                    await WaitForAssignmentChangeAsync(assignment, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ShareMetrics?.PollWaitCompleted(idleStarted);
                }

                continue;
            }

            // Replay successful renewals before requesting more records. Fresh traffic
            // cannot consume their poll budget or indefinitely retain their payloads.
            var replays = acknowledgements.GetReplays(_options.MaxPollRecords);
            if (replays is not null)
            {
                try
                {
                    // An unread renewal can remain eligible indefinitely. Send earlier
                    // replay dispositions before yielding another lease from that set.
                    if (acknowledgements.HasPending)
                    {
                        await CommitAsync(cancellationToken).ConfigureAwait(false);
                    }

                    foreach (var replay in replays)
                    {
                        try
                        {
                            _activeShareBatch = replay;
                            yield return replay;
                        }
                        finally
                        {
                            replay.Dispose();
                            _activeShareBatch = null;
                        }

                        if (Volatile.Read(ref _closed) != 0 || _subscriptionSnapshot.Count == 0)
                        {
                            yield break;
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                finally
                {
                    foreach (var replay in replays)
                    {
                        replay.Dispose();
                    }
                }

                continue;
            }

            var fetchWaitStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
            if (_detachedFetch is null)
            {
                await RefreshMetadataForPartitionErrorsAsync(cancellationToken).ConfigureAwait(false);
            }

            var detached = TakeDetachedFetch();
            List<Task<ShareFetchBrokerResult>> fetchTasks;
            Dictionary<TopicPartition, List<AcknowledgementBatchData>>? pendingAcks;
            int sentAcknowledgementPartitionCount;
            if (detached is null)
            {
                fetchTasks = StartPollFetch(assignment, cancellationToken,
                    out pendingAcks, out sentAcknowledgementPartitionCount);
            }
            else
            {
                // Resume the fetch an earlier cancelled poll stopped waiting for.
                fetchTasks = detached.Tasks;
                pendingAcks = detached.PendingAcks;
                sentAcknowledgementPartitionCount = detached.SentAcknowledgementPartitionCount;
            }
            // Keep response frames valid while parsing producer batches. Parsed
            // RecordBatch storage has its own lifetime, including renewal replay.
            using var responseScope = new PollFetchResponseScope(this, fetchTasks);
            ShareFetchBrokerResult[] fetchResults;
            try
            {
                fetchResults = detached?.Results ?? await AwaitPollFetchAsync(fetchTasks, pendingAcks,
                    sentAcknowledgementPartitionCount, detached is not null, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!IsDetached(fetchTasks))
            {
                // A broker task should normally return its failure in ShareFetchBrokerResult.
                // Preserve every drained acknowledgement if an unexpected fault escapes.
                RequeueAcknowledgements(pendingAcks);
                InvokeAcknowledgementCommitCallback(pendingAcks, ex);
                throw;
            }
            finally
            {
                ShareMetrics?.PollWaitCompleted(fetchWaitStarted);
            }

            // A fetch settled by a commit has already completed its bookkeeping.
            if (detached?.Results is null)
            {
                CompletePollFetch(fetchResults, pendingAcks, sentAcknowledgementPartitionCount);
            }

            if (fetchResults.Length == 0)
            {
                // No broker request provided long-poll back-pressure. Refresh missing
                // leaders and use the configured retry delay only if none is available.
                fetchWaitStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
                try
                {
                    await PrepareMissingLeaderRetryAsync(assignment, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    ShareMetrics?.PollWaitCompleted(fetchWaitStarted);
                }

                continue;
            }

            foreach (var result in fetchResults)
            {
                _activeTelemetryFetch = ShareMetrics?.GetFetchSample(result.BrokerId);
                var response = result.Response;
                if (response is null || response.ErrorCode != ErrorCode.None)
                {
                    continue;
                }

                foreach (var topic in response.Responses)
                {
                    var topicInfo = _metadataManager.Metadata.GetTopic(topic.TopicId);
                    if (topicInfo is null)
                    {
                        continue;
                    }

                    foreach (var partition in topic.Partitions)
                    {
                        // CompletePollFetch already handled partition errors once per response.
                        if (partition.ErrorCode != ErrorCode.None || partition.AcquiredRecords.Count == 0)
                        {
                            continue;
                        }
                        // The assignment can change while a fetch is detached. Like
                        // RemoveOutsideAssignment, leave revoked acquisitions to lock expiry.
                        if (detached is not null
                            && !assignment.Contains(new TopicPartition(topicInfo.Name, partition.PartitionIndex)))
                        {
                            continue;
                        }

                        var topicPartition = new TopicPartition(topicInfo.Name, partition.PartitionIndex);
                        var byteOffset = 0;
                        var acquiredIndex = 0;
                        var previousBatchOffset = long.MinValue;
                        // Acquired offsets below this cursor without a delivered record are gaps.
                        var nextGapOffset = 0L;
                        var gapRangeIndex = 0;
                        // Batch-optimized acquisition and independent broker responses may
                        // exceed the request budget. Drain every acquired batch while its
                        // response frame is owned, before starting another fetch.
                        while (TryReadBatch(partition.RecordBytes, ref byteOffset, out var source))
                        {
                            // Control batches (transaction markers) are never delivered.
                            if ((source!.Attributes & RecordBatchAttributes.IsControlBatch) != 0)
                            {
                                source.DisposeAndReturnUnownedConsumerBatch();
                                continue;
                            }
                            // Ordered batches share a cursor instead of revisiting every
                            // preceding acquisition range. Restart for an out-of-order batch.
                            if (source!.BaseOffset < previousBatchOffset)
                            {
                                acquiredIndex = 0;
                            }

                            previousBatchOffset = source.BaseOffset;
                            while (acquiredIndex < partition.AcquiredRecords.Count
                                && partition.AcquiredRecords[acquiredIndex].LastOffset < source.BaseOffset)
                            {
                                acquiredIndex++;
                            }

                            var batch = await ParseRecordBatchAsync(
                                topicPartition, source!, partition.AcquiredRecords, source!.UnparsedLazyRecordCount,
                                acquiredIndex, cancellationToken).ConfigureAwait(false);
                            try
                            {
                                if (batch.Count != 0)
                                {
                                    nextGapOffset = TrackBatchGaps(topicPartition, partition.AcquiredRecords,
                                        ref gapRangeIndex, batch.Storage, nextGapOffset);
                                }
                                // Offsets past a record cut short may hold data records, so no
                                // later acquired offset of this partition is a gap. Offsets
                                // below the cut batch were walked; an empty batch has not
                                // queued them yet.
                                if (batch.Storage.TruncatedRecords)
                                {
                                    if (batch.Count == 0 && nextGapOffset < batch.Storage.BaseOffset)
                                    {
                                        TrackAcquiredGaps(topicPartition, partition.AcquiredRecords,
                                            ref gapRangeIndex, nextGapOffset, batch.Storage.BaseOffset - 1);
                                    }

                                    nextGapOffset = long.MaxValue;
                                }

                                if (batch.Count == 0)
                                {
                                    continue;
                                }

                                acknowledgements.Register(batch);
                                _activeShareBatch = batch;
                                yield return batch;
                            }
                            finally
                            {
                                batch.Dispose();
                                _activeShareBatch = null;
                            }

                            if (Volatile.Read(ref _closed) != 0 || _subscriptionSnapshot.Count == 0)
                            {
                                yield break;
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        // Every complete batch is walked; the remaining acquired offsets below a
                        // truncated last batch have no data record.
                        var lastGap = LastTrailingGapOffset(partition.RecordBytes, byteOffset,
                            partition.AcquiredRecords[partition.AcquiredRecords.Count - 1].LastOffset);
                        if (nextGapOffset <= lastGap)
                        {
                            TrackAcquiredGaps(topicPartition, partition.AcquiredRecords, ref gapRangeIndex, nextGapOffset, lastGap);
                        }
                    }
                }
            }
        }
    }

    // Storage entries are the delivered records of one source batch, in offset order.
    // A contiguous batch needs no per-entry scan.
    private long TrackBatchGaps(TopicPartition partition, IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
        ref int rangeIndex, ShareBatchStorage<TKey, TValue> storage, long nextGapOffset)
    {
        var count = storage.Count;
        var baseOffset = storage.BaseOffset;
        var first = baseOffset + storage.Entries[0].Raw.OffsetDelta;
        var last = baseOffset + storage.Entries[count - 1].Raw.OffsetDelta;
        if (last < nextGapOffset)
        {
            return nextGapOffset;
        }

        if (first >= nextGapOffset && last - first + 1 == count)
        {
            if (first != nextGapOffset)
            {
                TrackAcquiredGaps(partition, acquiredRecords, ref rangeIndex, nextGapOffset, first - 1);
            }

            return last + 1;
        }

        for (var index = 0; index < count; index++)
        {
            var offset = baseOffset + storage.Entries[index].Raw.OffsetDelta;
            if (offset < nextGapOffset)
            {
                continue;
            }

            if (offset != nextGapOffset)
            {
                TrackAcquiredGaps(partition, acquiredRecords, ref rangeIndex, nextGapOffset, offset - 1);
            }

            nextGapOffset = offset + 1;
        }

        return nextGapOffset;
    }

    private bool TryReadBatch(ReadOnlyMemory<byte> bytes, ref int byteOffset, out RecordBatch? batch)
    {
        batch = null;
        if (byteOffset >= bytes.Length)
        {
            return false;
        }

        var reader = new KafkaProtocolReader(bytes[byteOffset..]);
        try
        {
            // No ResponseParsingContext is active here: RecordBatch owns a copy
            // (or decompressed buffer), so replay does not borrow the response frame.
            // Bounding by the remaining bytes reports a last batch the broker cut at the
            // response byte limit as InsufficientDataException instead of malformed data.
            batch = RecordBatch.Read(ref reader, _compressionCodecs, bytes.Length - byteOffset);
            byteOffset += checked((int)reader.Consumed);
            return true;
        }
        catch (InsufficientDataException)
        {
            return false;
        }
    }

    internal ValueTask<ShareConsumeBatch<TKey, TValue>> ParseRecordBatchAsync(
        TopicPartition partition,
        RecordBatch source,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
        int maxRecords,
        CancellationToken cancellationToken)
    {
        return ParseRecordBatchAsync(partition, source, acquiredRecords, maxRecords, 0, cancellationToken);
    }

#if NET
    [RuntimeAsyncMethodGeneration(false)]
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
#endif
    private async ValueTask<ShareConsumeBatch<TKey, TValue>> ParseRecordBatchAsync(
        TopicPartition partition,
        RecordBatch source,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
        int maxRecords,
        int acquiredIndex,
        CancellationToken cancellationToken)
    {
        ShareBatchStorage<TKey, TValue>? storage = null;
        var parsingStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
        var telemetryFetch = _activeTelemetryFetch;
        var state = new BorrowedParserState
        {
            PreviousOffsetDelta = -1,
            AcquiredIndex = acquiredIndex,
            MeasureBytes = telemetryFetch is not null
        };
        try
        {
            var data = source.GetUnparsedRecordData();
            var capacity = Math.Min(Math.Min(Math.Max(0, maxRecords), source.UnparsedLazyRecordCount),
                data.Length / Record.MinimumEncodedSize);
            storage = new ShareBatchStorage<TKey, TValue>(partition, source, capacity, _options.AcknowledgementMode);
            while (ParseBorrowedRecords(partition, source, storage, acquiredRecords, capacity,
                cancellationToken, ref state, out var pending))
            {
                var keyWasPending = pending.Context.Component == SerializationComponent.Key;
                if (keyWasPending)
                {
                    var keyPreparer = _keyDeserializerPreparer!;
                    var attempts = 0;
                    do
                    {
                        if (attempts++ == MaxDeserializerPreparationAttempts)
                        {
                            throw new InvalidOperationException("Deserializer remained unprepared after PrepareAsync completed.");
                        }

                        await PrepareDeserializerAsync(keyPreparer, pending.Raw.Key, pending.Context, pending.Routing, cancellationToken)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                    } while (!TryDeserializePrepared(keyPreparer, pending.Raw.Key, pending.Context, in pending.Routing, out pending.Key));
                }

                pending.Context.Component = SerializationComponent.Value;
                pending.Context.KeyData = SerializationContext.NormalizeKeyData(pending.Raw.Key, pending.Raw.IsKeyNull);
                pending.Context.IsNull = pending.Raw.IsValueNull;
                pending.Context.Headers = pending.Routing.ValueRequiresMaterializedHeaders ? _recordHeaderDeserializationHeaders : null;
                TValue value = default!;
                if (!pending.Raw.IsValueNull)
                {
                    if (_valueDeserializerPreparer is { } valuePreparer)
                    {
                        var prepared = keyWasPending
                            && TryDeserializePrepared(valuePreparer, pending.Raw.Value, pending.Context, in pending.Routing, out value);
                        var attempts = 0;
                        while (!prepared)
                        {
                            if (attempts++ == MaxDeserializerPreparationAttempts)
                            {
                                throw new InvalidOperationException("Deserializer remained unprepared after PrepareAsync completed.");
                            }

                            await PrepareDeserializerAsync(valuePreparer, pending.Raw.Value, pending.Context, pending.Routing, cancellationToken)
                                .ConfigureAwait(false);
                            cancellationToken.ThrowIfCancellationRequested();
                            prepared = TryDeserializePrepared(valuePreparer, pending.Raw.Value, pending.Context, in pending.Routing, out value);
                        }
                    }
                    else
                    {
                        value = RecordHeaderDeserializer.Deserialize(_valueDeserializer, pending.Raw.Value, pending.Context, in pending.Routing);
                    }
                }

                storage.Entries[storage.Count++] = new ShareBatchEntry<TKey, TValue>
                {
                    Raw = pending.Raw,
                    Key = pending.Key,
                    Value = value,
                    DeliveryCount = pending.DeliveryCount
                };
                if (telemetryFetch is not null)
                {
                    state.CompletedBytes += state.CurrentRecordBytes;
                }
            }

            storage.TruncatedRecords = state.ParsedCount < source.UnparsedLazyRecordCount;
            var batch = new ShareConsumeBatch<TKey, TValue>(storage);
            if (telemetryFetch is not null)
            {
                ShareMetrics!.Parsed(telemetryFetch, state.CompletedBytes, storage.Count);
            }

            return batch;
        }
        catch
        {
            if (storage is null)
            {
                source.DisposeAndReturnUnownedConsumerBatch();
            }
            else
            {
                storage.Release();
            }

            throw;
        }
        finally
        {
            ShareMetrics?.PollWaitCompleted(parsingStarted);
            if (state.Headers is not null)
            {
                ArrayPool<Header>.Shared.Return(state.Headers, clearArray: true);
            }
        }
    }

    // Parse prepared records synchronously. Only a cold preparer carries a record
    // across an await; normal records do not spill through an async state machine.
    private bool ParseBorrowedRecords(
        TopicPartition partition, RecordBatch source, ShareBatchStorage<TKey, TValue> storage,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords, int capacity,
        CancellationToken cancellationToken, ref BorrowedParserState state,
        out BorrowedRecordPreparation pending)
    {
        return state.MeasureBytes
            ? ParseBorrowedRecordsCore<RecordTelemetryEnabled>(partition, source, storage, acquiredRecords,
                capacity, cancellationToken, ref state, out pending)
            : ParseBorrowedRecordsCore<RecordTelemetryDisabled>(partition, source, storage, acquiredRecords,
                capacity, cancellationToken, ref state, out pending);
    }

    private bool ParseBorrowedRecordsCore<TRecordTelemetry>(
        TopicPartition partition, RecordBatch source, ShareBatchStorage<TKey, TValue> storage,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords, int capacity,
        CancellationToken cancellationToken, ref BorrowedParserState state,
        out BorrowedRecordPreparation pending)
        where TRecordTelemetry : struct
    {
        var data = source.GetUnparsedRecordData();
        var segmentOffset = state.ByteOffset;
        var reader = new KafkaProtocolReader(data[segmentOffset..]);
        while (!reader.End && storage.Count < capacity
            && state.ParsedCount < source.UnparsedLazyRecordCount)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ShareBatchRecordData raw;
            try
            {
                var startOffset = state.ByteOffset;
                raw = ShareBatchRecordReader.Read(ref reader);
                // Commit only complete records. A cold preparer resumes here with a new
                // reader; a truncated tail is still classified from the record's start.
                state.ByteOffset = segmentOffset + checked((int)reader.Consumed);
                if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
                {
                    state.CurrentRecordBytes = state.ByteOffset - startOffset;
                }
            }
            catch (Exception exception) when (RecordBatch.IsTruncatedRecordTail(
                exception, data[state.ByteOffset..]))
            {
                break;
            }

            if (raw.OffsetDelta <= state.PreviousOffsetDelta
                || source.BaseOffset > long.MaxValue - raw.OffsetDelta)
            {
                throw new MalformedProtocolDataException("Share batch offsets must be increasing and representable.");
            }

            // A LogAppendTime record takes the batch's max timestamp, so its delta is never added.
            if ((source.Attributes & RecordBatchAttributes.TimestampTypeLogAppendTime) == 0
                && ((raw.TimestampDelta > 0 && source.BaseTimestamp > long.MaxValue - raw.TimestampDelta)
                    || (raw.TimestampDelta < 0 && source.BaseTimestamp < long.MinValue - raw.TimestampDelta)))
            {
                throw new MalformedProtocolDataException("Share record timestamp cannot be represented.");
            }

            state.PreviousOffsetDelta = raw.OffsetDelta;
            state.ParsedCount++;
            var deliveryCount = FindDeliveryCount(acquiredRecords, source.BaseOffset + raw.OffsetDelta, ref state.AcquiredIndex);
            if (deliveryCount < 0)
            {
                continue;
            }

            var routing = PrepareBatchHeaderRouting(raw, ref state.Headers);
            if (_recordHeaderDeserializationHeaders is { } materializedHeaders)
            {
                routing.CopyTo(materializedHeaders);
            }

            var context = new SerializationContext
            {
                Topic = partition.Topic,
                Component = SerializationComponent.Key,
                IsNull = raw.IsKeyNull,
                Headers = routing.KeyRequiresMaterializedHeaders ? _recordHeaderDeserializationHeaders : null
            };
            TKey? key = default;
            if (!raw.IsKeyNull)
            {
                if (_keyDeserializerPreparer is { } keyPreparer)
                {
                    if (!TryDeserializePrepared(keyPreparer, raw.Key, context, in routing, out key))
                    {
                        pending = new(raw, routing, context, default, deliveryCount);
                        return true;
                    }
                }
                else
                {
                    key = RecordHeaderDeserializer.Deserialize(_keyDeserializer, raw.Key, context, in routing);
                }
            }

            context.Component = SerializationComponent.Value;
            context.KeyData = SerializationContext.NormalizeKeyData(raw.Key, raw.IsKeyNull);
            context.IsNull = raw.IsValueNull;
            context.Headers = routing.ValueRequiresMaterializedHeaders ? _recordHeaderDeserializationHeaders : null;
            TValue value = default!;
            if (!raw.IsValueNull)
            {
                if (_valueDeserializerPreparer is { } valuePreparer)
                {
                    if (!TryDeserializePrepared(valuePreparer, raw.Value, context, in routing, out value))
                    {
                        pending = new(raw, routing, context, key, deliveryCount);
                        return true;
                    }
                }
                else
                {
                    value = RecordHeaderDeserializer.Deserialize(_valueDeserializer, raw.Value, context, in routing);
                }
            }

            storage.Entries[storage.Count++] = new ShareBatchEntry<TKey, TValue>
            {
                Raw = raw,
                Key = key,
                Value = value,
                DeliveryCount = deliveryCount
            };
            if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
            {
                state.CompletedBytes += state.CurrentRecordBytes;
            }
        }

        pending = default;
        return false;
    }

    private struct BorrowedParserState
    {
        internal bool MeasureBytes;
        internal int CurrentRecordBytes;
        internal long CompletedBytes;
        internal int ByteOffset;
        internal int ParsedCount;
        internal int AcquiredIndex;
        internal int PreviousOffsetDelta;
        internal Header[]? Headers;
    }

    private struct BorrowedRecordPreparation(
        ShareBatchRecordData raw, RecordHeaderRoutingLookup routing, SerializationContext context,
        TKey? key, int deliveryCount)
    {
        internal readonly ShareBatchRecordData Raw = raw;
        internal readonly RecordHeaderRoutingLookup Routing = routing;
        internal SerializationContext Context = context;
        internal TKey? Key = key;
        internal readonly int DeliveryCount = deliveryCount;
    }

    // Keep records without routing or headers out of the materialization stack frame.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private RecordHeaderRoutingLookup PrepareBatchHeaderRouting(
        in ShareBatchRecordData raw, ref Header[]? headers)
    {
        if (_recordHeaderRoutingPlan is null)
        {
            return default;
        }

        if (raw.HeaderCount == 0)
        {
            return new RecordHeaderRoutingLookup(_recordHeaderRoutingPlan, null, 0, 0, 0,
                RecordHeaderRoutingPlan.FullyIndexedWithoutTail);
        }

        return MaterializeBatchHeaderRouting(in raw, ref headers);
    }

    private RecordHeaderRoutingLookup MaterializeBatchHeaderRouting(
        in ShareBatchRecordData raw, ref Header[]? headers)
    {
        var plan = _recordHeaderRoutingPlan!;

        var tailCapacity = plan.Count > 2
            ? plan.GetRoutingTailCapacity(raw.HeaderCount)
            : 0;
        var requiredCapacity = checked(raw.HeaderCount + tailCapacity);
        if (headers is null || headers.Length < requiredCapacity)
        {
            var larger = ArrayPool<Header>.Shared.Rent(requiredCapacity);
            if (headers is not null)
            {
                ArrayPool<Header>.Shared.Return(headers, clearArray: true);
            }

            headers = larger;
        }

        var reader = new KafkaProtocolReader(raw.HeaderBytes);
        if (plan.Count == 0)
        {
            for (var index = 0; index < raw.HeaderCount; index++)
            {
                headers[index] = HeaderProtocol.Read(ref reader, raw.HeaderBytes.Length);
            }
        }
        else
        {
            var keys = _batchHeaderKeys ??= new ShareBatchHeaderKeys(plan);
            for (var index = 0; index < raw.HeaderCount; index++)
            {
                var key = keys.Get(reader.ReadContiguousMemorySlice(reader.ReadVarInt()));
                var valueLength = reader.ReadVarInt();
                var value = valueLength < 0 ? ReadOnlyMemory<byte>.Empty : reader.ReadContiguousMemorySlice(valueLength);
                headers[index] = new Header(key, value, isNull: valueLength < 0);
            }
        }

        var record = new Record { Headers = headers, HeaderCount = raw.HeaderCount }
            .IndexPooledHeaders(plan);
        return record.CreateHeaderRoutingLookup(plan);
    }
}
