using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Protocol;

/// <summary>
/// The fetch parser's aborted-transaction rule must match the consumer's batch skip, which reads the
/// same batches in the same order.
/// </summary>
public sealed class AbortedTransactionTrackerTests
{
    private const RecordBatchAttributes Data = RecordBatchAttributes.IsTransactional;
    private const RecordBatchAttributes Marker = RecordBatchAttributes.IsTransactional | RecordBatchAttributes.IsControlBatch;

    [Test]
    [Arguments(39L, false)] // before the transaction's first offset
    [Arguments(40L, true)]
    [Arguments(50L, true)]
    public async Task DataBatch_FromTheTransactionsFirstOffset_IsAborted(long baseOffset, bool expected)
    {
        using var tracker = AbortedTransactionTracker.Create([Aborted(7, 40)]);

        bool aborted = tracker.IsAbortedDataBatch(Data, 7, baseOffset);

        await Assert.That(aborted).IsEqualTo(expected);
    }

    [Test]
    public async Task NonTransactionalOrOtherProducersBatches_AreNotAborted()
    {
        using var tracker = AbortedTransactionTracker.Create([Aborted(7, 40)]);

        await Assert.That(tracker.IsAbortedDataBatch(RecordBatchAttributes.None, 7, 41)).IsFalse();
        await Assert.That(tracker.IsAbortedDataBatch(Data, 8, 42)).IsFalse();
        await Assert.That(tracker.IsAbortedDataBatch(Marker, 7, 43)).IsFalse();
    }

    [Test]
    public async Task WithoutAbortedTransactions_NothingIsAborted()
    {
        using var tracker = AbortedTransactionTracker.Create(null);
        using var empty = AbortedTransactionTracker.Create([]);

        await Assert.That(tracker.IsAbortedDataBatch(Data, 7, 40)).IsFalse();
        await Assert.That(empty.IsAbortedDataBatch(Data, 7, 40)).IsFalse();
    }

    [Test]
    public async Task AbortMarker_EndsTheTransaction_AndTheProducersNextOneStartsAtItsOwnOffset()
    {
        using var tracker = AbortedTransactionTracker.Create([Aborted(7, 40), Aborted(7, 50)]);

        bool[] aborted =
        [
            tracker.IsAbortedDataBatch(Data, 7, 40),
            tracker.IsAbortedDataBatch(Marker, 7, 42),
            tracker.IsAbortedDataBatch(Data, 7, 43), // committed transaction between the aborted ones
            tracker.IsAbortedDataBatch(Marker, 7, 45),
            tracker.IsAbortedDataBatch(Data, 7, 50),
            tracker.IsAbortedDataBatch(Marker, 7, 52),
            tracker.IsAbortedDataBatch(Data, 7, 53)
        ];

        await Assert.That(string.Join(",", aborted)).IsEqualTo("True,False,False,False,True,False,False");
    }

    [Test]
    public async Task CommitMarkerBeforeTheAbortedRange_DoesNotEndIt()
    {
        using var tracker = AbortedTransactionTracker.Create([Aborted(7, 40)]);

        bool[] aborted =
        [
            tracker.IsAbortedDataBatch(Data, 7, 30),
            tracker.IsAbortedDataBatch(Marker, 7, 35),
            tracker.IsAbortedDataBatch(Data, 7, 40)
        ];

        await Assert.That(string.Join(",", aborted)).IsEqualTo("False,False,True");
    }

    [Test]
    public async Task InterleavedProducers_AreTrackedIndependently()
    {
        using var tracker = AbortedTransactionTracker.Create([Aborted(7, 40), Aborted(8, 41)]);

        bool[] aborted =
        [
            tracker.IsAbortedDataBatch(Data, 7, 40),
            tracker.IsAbortedDataBatch(Data, 8, 41),
            tracker.IsAbortedDataBatch(Marker, 7, 42),
            tracker.IsAbortedDataBatch(Data, 8, 43),
            tracker.IsAbortedDataBatch(Data, 7, 44),
            tracker.IsAbortedDataBatch(Marker, 8, 45),
            tracker.IsAbortedDataBatch(Data, 8, 46)
        ];

        await Assert.That(string.Join(",", aborted)).IsEqualTo("True,True,False,True,False,False,False");
    }

    private static AbortedTransaction Aborted(long producerId, long firstOffset)
    {
        return new AbortedTransaction { ProducerId = producerId, FirstOffset = firstOffset };
    }
}
