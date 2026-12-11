using System.Buffers;
using System.Runtime.CompilerServices;
using Dekaf.Compression;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Dekaf.Telemetry;
#if !NET9_0_OR_GREATER
using TopicPartitionSet = System.Collections.Generic.IReadOnlyCollection<Dekaf.TopicPartition>;
#else
using TopicPartitionSet = System.Collections.Generic.IReadOnlySet<Dekaf.TopicPartition>;
#endif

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
        byte mode = (byte)(batch ? 2 : 1);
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
        ShareBatchAcknowledgements<TKey, TValue> acknowledgements = _batchAcknowledgements!;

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
            long coordinationStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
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

            TopicPartitionSet assignment = _assignmentSnapshot;
            acknowledgements.RemoveOutsideAssignment(assignment);
            if (assignment.Count == 0)
            {
                long idleStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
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
            List<ShareConsumeBatch<TKey, TValue>>? replays = acknowledgements.GetReplays(_options.MaxPollRecords);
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

                    foreach (ShareConsumeBatch<TKey, TValue> replay in replays)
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
                    foreach (ShareConsumeBatch<TKey, TValue> replay in replays)
                    {
                        replay.Dispose();
                    }
                }

                continue;
            }

            long fetchWaitStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
            if (_detachedFetch is null)
            {
                await RefreshMetadataForPartitionErrorsAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (_detachedFetch.BatchCursor is not null && acknowledgements.HasPending)
            {
                // As in PollAsync, send the outcomes of a partly delivered fetch before its remaining
                // records. The fetch stays detached if this is cancelled or fails.
                try
                {
                    await CommitCoreAsync(cancellationToken, holdWithoutSession: true, reportPartitionErrors: true)
                        .ConfigureAwait(false);
                }
                catch
                {
                    ShareMetrics?.PollWaitCompleted(fetchWaitStarted);
                    throw;
                }
            }

            DetachedShareFetch? detached = TakeDetachedFetch();
            BatchFetchCursor? resume = detached?.BatchCursor;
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

            for (int brokerIndex = resume?.BrokerIndex ?? 0; brokerIndex < fetchResults.Length; brokerIndex++)
            {
                ShareFetchBrokerResult result = fetchResults[brokerIndex];
                _activeTelemetryFetch = ShareMetrics?.GetFetchSample(result.BrokerId);
                ShareFetchResponse? response = result.Response;
                if (response is null || response.ErrorCode != ErrorCode.None)
                {
                    continue;
                }

                for (int topicIndex = resume?.BrokerIndex == brokerIndex ? resume.TopicIndex : 0;
                    topicIndex < response.Responses.Count; topicIndex++)
                {
                    ShareFetchResponseTopic topic = response.Responses[topicIndex];
                    Metadata.TopicInfo? topicInfo = _metadataManager.Metadata.GetTopic(topic.TopicId);
                    if (topicInfo is null)
                    {
                        continue;
                    }

                    for (int partitionIndex = resume?.IsAt(brokerIndex, topicIndex) == true ? resume.PartitionIndex : 0;
                        partitionIndex < topic.Partitions.Count; partitionIndex++)
                    {
                        ShareFetchResponsePartition partition = topic.Partitions[partitionIndex];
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
                        int byteOffset = 0;
                        int acquiredIndex = 0;
                        long previousBatchOffset = long.MinValue;
                        // Acquired offsets below this cursor without a delivered record are gaps.
                        long nextGapOffset = 0L;
                        int gapRangeIndex = 0;
                        BatchParserPosition position = BatchParserPosition.Start;
                        if (resume?.IsAt(brokerIndex, topicIndex, partitionIndex) == true)
                        {
                            byteOffset = resume.BatchByteOffset;
                            position = resume.Position;
                            nextGapOffset = resume.NextGapOffset;
                            gapRangeIndex = resume.GapRangeIndex;
                            if (resume.UnreportedFailure is { } unreported)
                            {
                                ReleaseBatchDeserializationFailure(unreported, topicInfo);
                                DetachFetchAt(fetchTasks, fetchResults, resume with
                                {
                                    UnreportedFailure = null
                                });
                                throw unreported;
                            }
                        }

                        // Batch-optimized acquisition and independent broker responses may
                        // exceed the request budget. Drain every acquired batch while its
                        // response frame is owned, before starting another fetch.
                        while (TryReadBatch(partition.RecordBytes, ref byteOffset, out RecordBatch? source,
                            out UnreadableBatch? unreadable))
                        {
                            if (unreadable is { } skipped)
                            {
                                // The batches before it were delivered. Its own offsets are released, so the
                                // broker delivers them again without waiting for the lock to expire, and the
                                // next poll resumes after it.
                                nextGapOffset = TrackGapsBeforeFailure(topicPartition, topicInfo, partition.AcquiredRecords,
                                    ref gapRangeIndex, skipped.BaseOffset, nextGapOffset);
                                nextGapOffset = Math.Max(nextGapOffset, skipped.NextOffset);
                                ReleaseUnreadableBatch(topicPartition, topicInfo, partition.AcquiredRecords,
                                    skipped.BaseOffset, skipped.NextOffset - 1);
                                DetachFetchAt(fetchTasks, fetchResults, new BatchFetchCursor(brokerIndex, topicIndex,
                                    partitionIndex, byteOffset, BatchParserPosition.Start, nextGapOffset, gapRangeIndex));
                                throw ConsumeException.ForRecordBatchReadFailure(
                                    topicPartition.Topic, topicPartition.Partition, skipped.Error, canSeek: false);
                            }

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

                            // The parser and the batch lease own the source, so read its position first.
                            int batchByteOffset = byteOffset - RecordBatch.BatchBodyOffset - source.BatchLength;
                            int batchRecordCount = source.UnparsedLazyRecordCount;
                            ShareConsumeBatch<TKey, TValue> batch;
                            try
                            {
                                batch = await ParseRecordBatchAsync(
                                    topicPartition, source, partition.AcquiredRecords, batchRecordCount,
                                    acquiredIndex, position, cancellationToken).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                // Nothing of this batch was delivered. The next poll parses it again.
                                DetachFetchAt(fetchTasks, fetchResults, new BatchFetchCursor(brokerIndex, topicIndex,
                                    partitionIndex, batchByteOffset, position, nextGapOffset, gapRangeIndex));
                                throw;
                            }

                            position = BatchParserPosition.Start;
                            BatchDeserializationFailure? failure = TakeBatchDeserializationFailure();
                            // Stays set when the application leaves the loop while it holds the batch.
                            bool yielded = false;
                            try
                            {
                                if (batch.Count != 0)
                                {
                                    nextGapOffset = TrackBatchGaps(topicPartition, topicInfo, partition.AcquiredRecords,
                                        ref gapRangeIndex, batch.Storage, nextGapOffset);
                                }

                                if (failure is not null)
                                {
                                    nextGapOffset = TrackGapsBeforeFailure(topicPartition, topicInfo, partition.AcquiredRecords,
                                        ref gapRangeIndex, failure.Exception.Offset, nextGapOffset);
                                }
                                // Offsets past a record cut short may hold data records, so no
                                // later acquired offset of this partition is a gap. Offsets
                                // below the cut batch were walked; an empty batch has not
                                // queued them yet.
                                if (batch.Storage.TruncatedRecords)
                                {
                                    if (batch.Count == 0 && nextGapOffset < batch.Storage.BaseOffset)
                                    {
                                        TrackAcquiredGaps(topicPartition, topicInfo, partition.AcquiredRecords,
                                            ref gapRangeIndex, nextGapOffset, batch.Storage.BaseOffset - 1);
                                    }

                                    nextGapOffset = long.MaxValue;
                                }

                                if (batch.Count != 0)
                                {
                                    acknowledgements.Register(batch, topicInfo);
                                    _activeShareBatch = batch;
                                    yielded = true;
                                    yield return batch;
                                    yielded = false;
                                }
                                else if (failure is null)
                                {
                                    continue;
                                }
                            }
                            finally
                            {
                                batch.Dispose();
                                _activeShareBatch = null;
                                if (yielded)
                                {
                                    DetachUnreadFetch(fetchTasks, fetchResults, BatchFetchCursor.After(
                                        brokerIndex, topicIndex, partitionIndex, batchByteOffset, batchRecordCount,
                                        byteOffset, nextGapOffset, gapRangeIndex, failure) with
                                    {
                                        UnreportedFailure = failure?.Exception
                                    });
                                }
                            }

                            if (Volatile.Read(ref _closed) != 0 || _subscriptionSnapshot.Count == 0)
                            {
                                yield break;
                            }

                            if (failure is not null)
                            {
                                ReleaseBatchDeserializationFailure(failure.Exception, topicInfo);
                                DetachFetchAt(fetchTasks, fetchResults, BatchFetchCursor.After(
                                    brokerIndex, topicIndex, partitionIndex, batchByteOffset, batchRecordCount,
                                    byteOffset, nextGapOffset, gapRangeIndex, failure));
                                throw failure.Exception;
                            }

                            if (cancellationToken.IsCancellationRequested)
                            {
                                DetachUnreadFetch(fetchTasks, fetchResults, BatchFetchCursor.After(
                                    brokerIndex, topicIndex, partitionIndex, batchByteOffset, batchRecordCount,
                                    byteOffset, nextGapOffset, gapRangeIndex, failure: null));
                                cancellationToken.ThrowIfCancellationRequested();
                            }
                        }
                        // Every complete batch is walked; the remaining acquired offsets below a
                        // truncated last batch have no data record.
                        long lastGap = LastTrailingGapOffset(partition.RecordBytes, byteOffset,
                            partition.AcquiredRecords[partition.AcquiredRecords.Count - 1].LastOffset);
                        if (nextGapOffset <= lastGap)
                        {
                            TrackAcquiredGaps(topicPartition, topicInfo, partition.AcquiredRecords, ref gapRangeIndex, nextGapOffset, lastGap);
                        }
                    }
                }
            }
        }
    }

    // Storage entries are the delivered records of one source batch, in offset order.
    // A contiguous batch needs no per-entry scan.
    private long TrackBatchGaps(TopicPartition partition, Metadata.TopicInfo topicInfo, IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
        ref int rangeIndex, ShareBatchStorage<TKey, TValue> storage, long nextGapOffset)
    {
        int count = storage.Count;
        long baseOffset = storage.BaseOffset;
        long first = baseOffset + storage.Entries[0].Raw.OffsetDelta;
        long last = baseOffset + storage.Entries[count - 1].Raw.OffsetDelta;
        if (last < nextGapOffset)
        {
            return nextGapOffset;
        }

        if (first >= nextGapOffset && last - first + 1 == count)
        {
            if (first != nextGapOffset)
            {
                TrackAcquiredGaps(partition, topicInfo, acquiredRecords, ref rangeIndex, nextGapOffset, first - 1);
            }

            return last + 1;
        }

        for (int index = 0; index < count; index++)
        {
            long offset = baseOffset + storage.Entries[index].Raw.OffsetDelta;
            if (offset < nextGapOffset)
            {
                continue;
            }

            if (offset != nextGapOffset)
            {
                TrackAcquiredGaps(partition, topicInfo, acquiredRecords, ref rangeIndex, nextGapOffset, offset - 1);
            }

            nextGapOffset = offset + 1;
        }

        return nextGapOffset;
    }

    // A batch the consumer cannot decode (over the decompression limit, or with a codec that is not
    // registered) returns true with unreadable set and byteOffset past it.
    private bool TryReadBatch(ReadOnlyMemory<byte> bytes, ref int byteOffset, out RecordBatch? batch,
        out UnreadableBatch? unreadable)
    {
        batch = null;
        unreadable = null;
        if (byteOffset >= bytes.Length)
        {
            return false;
        }

        var reader = new KafkaProtocolReader(bytes[byteOffset..]);
        try
        {
            // RecordBatch owns a copy (or decompressed buffer) from the consumer's record buffer
            // pool, so replay does not borrow the response frame, and PollAsync reuses the same
            // arrays. Bounding by the remaining bytes reports a last batch the broker cut at the
            // response byte limit as InsufficientDataException instead of malformed data.
            batch = RecordBatch.ReadForShareConsumer(
                ref reader,
                _compressionCodecs,
                _recordBuffers ??= new ShareRecordBufferPool(_options.FetchMaxBytes),
                _options.MaxDecompressedBatchBytes);
            byteOffset += checked((int)reader.Consumed);
            return true;
        }
        catch (InsufficientDataException)
        {
            return false;
        }
        catch (DecompressedBatchTooLargeException ex)
        {
            // The whole batch was read before decompression failed.
            byteOffset += checked((int)reader.Consumed);
            unreadable = new UnreadableBatch(ex.BaseOffset, ex.NextOffset, ex);
            return true;
        }
        catch (CompressionCodecNotRegisteredException ex)
        {
            // The whole batch was read before its codec was looked up.
            long nextOffset = RecordBatch.ReadNextOffset(bytes.Span[byteOffset..], out long baseOffset);
            byteOffset += checked((int)reader.Consumed);
            unreadable = new UnreadableBatch(baseOffset, nextOffset, ex);
            return true;
        }
    }

    // A batch PollBatchesAsync steps past: the offsets it covers and why it could not be decoded.
    private readonly record struct UnreadableBatch(long BaseOffset, long NextOffset, Exception Error);

    internal ValueTask<ShareConsumeBatch<TKey, TValue>> ParseRecordBatchAsync(
        TopicPartition partition,
        RecordBatch source,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords,
        int maxRecords,
        CancellationToken cancellationToken)
    {
        return ParseRecordBatchAsync(partition, source, acquiredRecords, maxRecords, 0, BatchParserPosition.Start, cancellationToken);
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
        BatchParserPosition position,
        CancellationToken cancellationToken)
    {
        ShareBatchStorage<TKey, TValue>? storage = null;
        long parsingStarted = ShareMetrics?.Timestamp(ShareConsumerTelemetryMetrics.Groups.Poll) ?? -1;
        ShareConsumerTelemetryMetrics.FetchSample? telemetryFetch = _activeTelemetryFetch;
        var state = new BorrowedParserState
        {
            ByteOffset = position.ByteOffset,
            ParsedCount = position.ParsedCount,
            PreviousOffsetDelta = position.PreviousOffsetDelta,
            AcquiredIndex = acquiredIndex,
            MeasureBytes = telemetryFetch is not null
        };
        try
        {
            ReadOnlyMemory<byte> data = source.GetUnparsedRecordData();
            int capacity = Math.Min(Math.Min(Math.Max(0, maxRecords), source.UnparsedLazyRecordCount),
                data.Length / Record.MinimumEncodedSize);
            storage = new ShareBatchStorage<TKey, TValue>(partition, source, capacity, _options.AcknowledgementMode);
            while (ParseBorrowedRecords(partition, source, storage, acquiredRecords, capacity,
                cancellationToken, ref state, out BorrowedRecordPreparation pending))
            {
                TValue value = default!;
                try
                {
                    bool keyWasPending = pending.Context.Component == SerializationComponent.Key;
                    if (keyWasPending)
                    {
                        IAsyncDeserializerPreparer<TKey> keyPreparer = _keyDeserializerPreparer!;
                        int attempts = 0;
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
                    if (!pending.Raw.IsValueNull)
                    {
                        if (_valueDeserializerPreparer is { } valuePreparer)
                        {
                            bool prepared = keyWasPending
                                && TryDeserializePrepared(valuePreparer, pending.Raw.Value, pending.Context, in pending.Routing, out value);
                            int attempts = 0;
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
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    CaptureBatchDeserializationFailure(
                        pending.Context.Component, partition, source, in pending.Raw, in state, exception);
                    break;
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

            // A deserialization failure also stops early, but the records after it are intact.
            storage.TruncatedRecords = _batchDeserializationFailure is null
                && state.ParsedCount < source.UnparsedLazyRecordCount;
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
        // One handler per batch. Inside the record loop it would keep every record's locals on the stack.
        try
        {
            return state.MeasureBytes
                ? ParseBorrowedRecordsCore<RecordTelemetryEnabled>(partition, source, storage, acquiredRecords,
                    capacity, cancellationToken, ref state, out pending)
                : ParseBorrowedRecordsCore<RecordTelemetryDisabled>(partition, source, storage, acquiredRecords,
                    capacity, cancellationToken, ref state, out pending);
        }
        catch (Exception exception) when (state.Stage == BorrowedRecordStage.Read
            && RecordBatch.IsTruncatedRecordTail(exception, source.GetUnparsedRecordData().Length - state.ByteOffset))
        {
            // The records section ended inside a record: the batch ends after its complete records.
            pending = default;
            return false;
        }
        catch (Exception exception) when (state.Stage >= BorrowedRecordStage.Key
            && exception is not OperationCanceledException)
        {
            CaptureBatchDeserializationFailure(partition, source, in state, exception);
            pending = default;
            return false;
        }
    }

    private bool ParseBorrowedRecordsCore<TRecordTelemetry>(
        TopicPartition partition, RecordBatch source, ShareBatchStorage<TKey, TValue> storage,
        IReadOnlyList<ShareFetchAcquiredRecords> acquiredRecords, int capacity,
        CancellationToken cancellationToken, ref BorrowedParserState state,
        out BorrowedRecordPreparation pending)
        where TRecordTelemetry : struct
    {
        ReadOnlyMemory<byte> data = source.GetUnparsedRecordData();
        int segmentOffset = state.ByteOffset;
        var reader = new KafkaProtocolReader(data[segmentOffset..]);
        ActiveAcquiredRange acquiredRange = default;
        while (!reader.End && storage.Count < capacity
            && state.ParsedCount < source.UnparsedLazyRecordCount)
        {
            state.Stage = BorrowedRecordStage.Parse;
            cancellationToken.ThrowIfCancellationRequested();
            int startOffset = state.ByteOffset;
            state.RecordByteOffset = startOffset;
            // ParseBorrowedRecords ends the batch when this read finds a truncated tail.
            state.Stage = BorrowedRecordStage.Read;
            ShareBatchRecordData raw = ShareBatchRecordReader.Read(ref reader);
            state.Stage = BorrowedRecordStage.Parse;
            // Commit only complete records. A cold preparer resumes here with a new
            // reader; a truncated tail is still classified from the record's start.
            state.ByteOffset = segmentOffset + checked((int)reader.Consumed);
            if (typeof(TRecordTelemetry) == typeof(RecordTelemetryEnabled))
            {
                state.CurrentRecordBytes = state.ByteOffset - startOffset;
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
            int deliveryCount = acquiredRange.GetDeliveryCount(
                acquiredRecords, source.BaseOffset + raw.OffsetDelta, ref state.AcquiredIndex);
            if (deliveryCount < 0)
            {
                continue;
            }

            RecordHeaderRoutingLookup routing = PrepareBatchHeaderRouting(raw, ref state.Headers);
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
            state.Stage = BorrowedRecordStage.Key;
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
            state.Stage = BorrowedRecordStage.Value;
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

    // Tells a deserializer's exception from a parser's, and which component failed.
    private enum BorrowedRecordStage : byte
    {
        Parse,
        Read,
        Key,
        Value
    }

    private struct BorrowedParserState
    {
        internal BorrowedRecordStage Stage;
        internal int RecordByteOffset;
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
        RecordHeaderRoutingPlan plan = _recordHeaderRoutingPlan!;

        int tailCapacity = plan.Count > 2
            ? plan.GetRoutingTailCapacity(raw.HeaderCount)
            : 0;
        int requiredCapacity = checked(raw.HeaderCount + tailCapacity);
        if (headers is null || headers.Length < requiredCapacity)
        {
            Header[] larger = ArrayPool<Header>.Shared.Rent(requiredCapacity);
            if (headers is not null)
            {
                ArrayPool<Header>.Shared.Return(headers, clearArray: true);
            }

            headers = larger;
        }

        var reader = new KafkaProtocolReader(raw.HeaderBytes);
        if (plan.Count == 0)
        {
            for (int index = 0; index < raw.HeaderCount; index++)
            {
                headers[index] = HeaderProtocol.Read(ref reader, raw.HeaderBytes.Length);
            }
        }
        else
        {
            ShareBatchHeaderKeys keys = _batchHeaderKeys ??= new ShareBatchHeaderKeys(plan);
            for (int index = 0; index < raw.HeaderCount; index++)
            {
                string key = keys.Get(reader.ReadContiguousMemorySlice(reader.ReadVarInt()));
                int valueLength = reader.ReadVarInt();
                ReadOnlyMemory<byte> value = valueLength < 0 ? ReadOnlyMemory<byte>.Empty : reader.ReadContiguousMemorySlice(valueLength);
                headers[index] = new Header(key, value, isNull: valueLength < 0);
            }
        }

        Record record = new Record { Headers = headers, HeaderCount = raw.HeaderCount }
            .IndexPooledHeaders(plan);
        return record.CreateHeaderRoutingLookup(plan);
    }
}
