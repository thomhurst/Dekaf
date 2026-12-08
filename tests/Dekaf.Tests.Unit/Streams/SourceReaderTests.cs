using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Streams.Internal.Runtime;
using NSubstitute;

namespace Dekaf.Tests.Unit.Streams;

public sealed class SourceReaderTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AssignmentChange_EndsThePendingReadFirst(bool assign)
    {
        var source = new BlockedSource();
        var reader = new SourceReader(source.Consumer);
        Task<bool> first = reader.ReadAsync(CancellationToken.None);
        await Assert.That(source.ActiveReads).IsEqualTo(1);

        ValueTask change = assign
            ? reader.AssignAsync([new TopicPartitionOffset("topic", 0, 0)])
            : reader.UnassignAsync([new TopicPartition("topic", 0)]);

        // The read has been cancelled but has not ended, so the assignment must not change yet.
        await source.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Assert.That(source.ReadsAtChange).IsEmpty();
        source.Release.SetResult();
        await change;

        int activeReads = await Assert.That(source.ReadsAtChange).HasSingleItem();
        await Assert.That(activeReads).IsEqualTo(0);
        await Assert.That(first.IsCompleted).IsTrue();

        Task<bool> second = reader.ReadAsync(CancellationToken.None);
        await Assert.That(ReferenceEquals(second, first)).IsFalse();
        await Assert.That(source.ActiveReads).IsEqualTo(1);
        await reader.DisposeAsync();
        await Assert.That(source.ActiveReads).IsEqualTo(0);
    }

    [Test]
    public async Task Read_ReturnsThePendingReadUntilItIsTaken()
    {
        var source = new BlockedSource();
        source.Release.SetResult();
        var reader = new SourceReader(source.Consumer);

        Task<bool> first = reader.ReadAsync(CancellationToken.None);

        await Assert.That(ReferenceEquals(reader.ReadAsync(CancellationToken.None), first)).IsTrue();
        await reader.DisposeAsync();
    }

    private sealed class BlockedSource
    {
        private int _activeReads;

        public BlockedSource()
        {
            Consumer = Substitute.For<IKafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>>();
            IConsumerPartitions partitions = Substitute.For<IConsumerPartitions>();
            Consumer.Partitions.Returns(partitions);
            Consumer.ConsumeRawBatchAsync(Arg.Any<CancellationToken>()).Returns(call => ReadAsync(call.Arg<CancellationToken>()));
            partitions.When(static p => p.IncrementalAssign(Arg.Any<IEnumerable<TopicPartitionOffset>>())).Do(_ => ReadsAtChange.Add(ActiveReads));
            partitions.When(static p => p.IncrementalUnassign(Arg.Any<IEnumerable<TopicPartition>>())).Do(_ => ReadsAtChange.Add(ActiveReads));
        }

        public IKafkaConsumer<ReadOnlyMemory<byte>, ReadOnlyMemory<byte>> Consumer
        {
            get;
        }

        public TaskCompletionSource Cancelled
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release
        {
            get;
        } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<int> ReadsAtChange
        {
            get;
        } = [];

        public int ActiveReads => Volatile.Read(ref _activeReads);

        private async IAsyncEnumerable<ConsumeRawBatch> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _activeReads);
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                Cancelled.TrySetResult();
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
            }
            finally
            {
                Interlocked.Decrement(ref _activeReads);
            }

            yield break;
        }
    }
}
