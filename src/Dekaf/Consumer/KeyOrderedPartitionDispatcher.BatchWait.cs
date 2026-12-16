using System.Diagnostics;

namespace Dekaf.Consumer;

internal sealed partial class KeyOrderedPartitionDispatcher<TKey, TValue>
{
    // Only the trailing partial batch needs a deadline, even behind a busy worker
    // or several full batches. Equal wait durations keep deadlines in arrival order.
    private sealed class TimedLane : KeyLane
    {
        internal readonly LinkedListNode<TimedLane> Node;
        internal long Deadline;
        internal int Queued;

        internal TimedLane()
        {
            Node = new LinkedListNode<TimedLane>(this);
        }

        internal bool StillWaiting(int batchSize)
        {
            return Queued < batchSize && Node.List is not null;
        }

        internal void Schedule(Queue<KeyLane> ready)
        {
            if (!Scheduled)
            {
                Scheduled = true;
                ready.Enqueue(this);
            }
        }
    }

    private sealed class BatchWaitQueue(TimeSpan wait)
    {
        private readonly long _waitTicks = (long)Math.Ceiling(wait.TotalSeconds * Stopwatch.Frequency);
        private readonly LinkedList<TimedLane> _partial = new();

        internal int RemainingMilliseconds => _partial.First is { } first
            ? Remaining(first.Value) : Timeout.Infinite;

        private static int Remaining(TimedLane lane)
        {
            long ticks = lane.Deadline - Stopwatch.GetTimestamp();
            return ticks <= 0 ? 0 : (int)Math.Min(int.MaxValue, Math.Ceiling(ticks * 1000d / Stopwatch.Frequency));
        }

        internal void Append(TimedLane lane, int batchSize, Queue<KeyLane> ready)
        {
            int tailSize = ++lane.Queued % batchSize;
            if (tailSize == 1)
            {
                lane.Deadline = Stopwatch.GetTimestamp() + _waitTicks;
                Debug.Assert(_partial.Last is null || _partial.Last.Value.Deadline <= lane.Deadline);
                _partial.AddLast(lane.Node);
            }
            else if (tailSize == 0)
            {
                // An expired batch can still grow while waiting for a worker.
                if (lane.Node.List is not null)
                {
                    _partial.Remove(lane.Node);
                }

                lane.Schedule(ready);
            }
        }

        internal void ReleaseDue(Queue<KeyLane> ready, bool draining)
        {
            while (_partial.First is { } first && (draining || Stopwatch.GetTimestamp() >= first.Value.Deadline))
            {
                _partial.RemoveFirst();
                first.Value.Schedule(ready);
            }
        }
    }
}
