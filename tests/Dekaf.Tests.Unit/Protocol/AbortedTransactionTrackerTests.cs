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

    [Test]
    public async Task ManyInterleavedProducers_MatchTheConsumersPerProducerQueues()
    {
        // Producer IDs out of order in the list, so the tracker's producer index must not assume sorted IDs.
        long[] producers = [9, 3, 7, 5];
        var random = new Random(4904);
        var log = new List<(RecordBatchAttributes Attributes, long ProducerId, long BaseOffset)>();
        var abortedList = new List<AbortedTransaction>();
        var open = new Dictionary<long, bool>();
        long offset = 0;
        for (int step = 0; step < 2000; step++)
        {
            long producerId = producers[random.Next(producers.Length)];
            bool inTransaction = open.TryGetValue(producerId, out bool aborting);
            if (inTransaction && random.Next(3) == 0)
            {
                log.Add((Marker, producerId, offset++));
                open.Remove(producerId);
                continue;
            }

            if (!inTransaction)
            {
                aborting = random.Next(2) == 0;
                open[producerId] = aborting;
                if (aborting)
                {
                    abortedList.Add(Aborted(producerId, offset));
                }
            }

            RecordBatchAttributes attributes = random.Next(8) == 0 ? RecordBatchAttributes.None : Data;
            log.Add((attributes, producerId, offset++));
        }

        // The consumer's rule: per producer, a queue of first offsets in list order.
        var queues = new Dictionary<long, Queue<long>>();
        foreach (AbortedTransaction transaction in abortedList)
        {
            if (!queues.TryGetValue(transaction.ProducerId, out Queue<long>? queue))
            {
                queues[transaction.ProducerId] = queue = new Queue<long>();
            }

            queue.Enqueue(transaction.FirstOffset);
        }

        using var tracker = AbortedTransactionTracker.Create(abortedList);
        int mismatches = 0;
        int abortedBatches = 0;
        foreach ((RecordBatchAttributes attributes, long producerId, long baseOffset) in log)
        {
            bool control = (attributes & RecordBatchAttributes.IsControlBatch) != 0;
            bool expected = false;
            if (queues.TryGetValue(producerId, out Queue<long>? queue) && queue.Count > 0 && baseOffset >= queue.Peek())
            {
                if (control)
                {
                    queue.Dequeue();
                }
                else
                {
                    expected = (attributes & RecordBatchAttributes.IsTransactional) != 0;
                }
            }

            bool actual = tracker.IsAbortedDataBatch(attributes, producerId, baseOffset);
            mismatches += actual == expected ? 0 : 1;
            abortedBatches += expected ? 1 : 0;
        }

        await Assert.That(mismatches).IsEqualTo(0);
        await Assert.That(abortedBatches).IsGreaterThan(100);
    }

    private static AbortedTransaction Aborted(long producerId, long firstOffset)
    {
        return new AbortedTransaction { ProducerId = producerId, FirstOffset = firstOffset };
    }
}
