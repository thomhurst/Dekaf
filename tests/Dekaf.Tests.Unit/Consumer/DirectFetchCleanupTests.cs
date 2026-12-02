using Dekaf.Consumer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit.Consumer;

public sealed class DirectFetchCleanupTests
{
    [Test]
    public async Task DisposeCompletedFetchResults_FaultedPeer_DisposesSuccessfulResult()
    {
        var memory = new TrackingPooledMemory();
        var pending = PendingFetchData.Create(
            "topic",
            0,
            Array.Empty<RecordBatch>(),
            memoryOwner: memory);
        Task<List<PendingFetchData>?> completed = Task.FromResult<List<PendingFetchData>?>([pending]);
        Task<List<PendingFetchData>?> faulted = Task.FromException<List<PendingFetchData>?>(new InvalidOperationException("fatal"));

        await using var consumer = new KafkaConsumer<string, string>(
            new ConsumerOptions { BootstrapServers = ["localhost:9092"] },
            Serializers.String,
            Serializers.String);
        consumer.DisposeCompletedFetchResults([completed, faulted], 2);

        await Assert.That(memory.DisposeCount).IsEqualTo(1);
        // The direct-fetch caller observes faults through Task.WhenAll; observe this one here.
        await Assert.That(faulted.Exception).IsNotNull();
    }

    private sealed class TrackingPooledMemory : IPooledMemory
    {
        public ReadOnlyMemory<byte> Memory => ReadOnlyMemory<byte>.Empty;
        public int DisposeCount
        {
            get; private set;
        }
        public void Dispose()
        {
            DisposeCount++;
        }
    }
}
