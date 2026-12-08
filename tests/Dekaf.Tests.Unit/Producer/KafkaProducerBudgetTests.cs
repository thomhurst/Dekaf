using Dekaf.Internal;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Producer;

// Full isolation (keyless NotInParallel): these tests assert exact shares of the
// process-global DekafMemoryBudget, which every producer/consumer Build() in the suite
// mutates. A constraint key only serializes the budget classes against each other, not
// against the hundreds of other tests that construct clients concurrently.
[NotInParallel]
public class KafkaProducerBudgetTests
{
    [Test]
    public async Task KafkaProducer_ImplementsIBudgetedInstance()
    {
        Type type = typeof(KafkaProducer<,>).MakeGenericType(typeof(string), typeof(string));
        bool implements = typeof(IBudgetedInstance).IsAssignableFrom(type);
        await Assert.That(implements).IsTrue();
    }

    // BufferMemory is share / ProducerOverheadDivisor. Budget chosen so per-instance math
    // divides cleanly by 6 and by 2, and the result stays above the 32 MiB floor.
    private const ulong TestBudget = 1536UL * 1024 * 1024; // 1.5 GiB
    private const int ProducerDivisor = DekafMemoryBudget.ProducerOverheadDivisor;

    [Test]
    public async Task ProducerBuilder_WithoutExplicitBufferMemory_UsesBudget()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();

        ulong maxBuffer = ((KafkaProducer<string, string>)producer).RecordAccumulator.MaxBufferMemory;
        await Assert.That(maxBuffer).IsEqualTo(TestBudget / ProducerDivisor);

        DekafMemoryBudget.ResetForTesting();
    }

    [Test]
    public async Task ProducerBuilder_WithExplicitBufferMemory_DoesNotUseBudget()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithBufferMemory(64UL * 1024 * 1024)
            .Build();

        ulong maxBuffer = ((KafkaProducer<string, string>)producer).RecordAccumulator.MaxBufferMemory;
        await Assert.That(maxBuffer).IsEqualTo(64UL * 1024 * 1024);

        DekafMemoryBudget.ResetForTesting();
    }

    [Test]
    public async Task TwoProducers_Built_RebalanceToHalfEach()
    {
        DekafMemoryBudget.ResetForTesting();
        DekafMemoryBudget.SetBudget(TestBudget);

        await using IKafkaProducer<string, string> p1 = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092").Build();
        ulong p1Limit1 = ((KafkaProducer<string, string>)p1).RecordAccumulator.MaxBufferMemory;
        await Assert.That(p1Limit1).IsEqualTo(TestBudget / ProducerDivisor);

        await using IKafkaProducer<string, string> p2 = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092").Build();

        ulong p1Limit2 = ((KafkaProducer<string, string>)p1).RecordAccumulator.MaxBufferMemory;
        ulong p2Limit = ((KafkaProducer<string, string>)p2).RecordAccumulator.MaxBufferMemory;
        await Assert.That(p1Limit2).IsEqualTo(TestBudget / 2 / ProducerDivisor);
        await Assert.That(p2Limit).IsEqualTo(TestBudget / 2 / ProducerDivisor);

        DekafMemoryBudget.ResetForTesting();
    }

    [Test]
    public async Task SetBudget_DoesNotChangeRootClientProducerLimit()
    {
        DekafMemoryBudget.ResetForTesting();

        try
        {
            await using KafkaClient client = Kafka.Connect("localhost:9092");
            await using IKafkaProducer<string, string> rootProducer = client.CreateProducer<string, string>().Build();
            await using IKafkaProducer<string, string> standaloneProducer = Kafka.CreateProducer<string, string>()
                .WithBootstrapServers("localhost:9092")
                .Build();

            RecordAccumulator rootAccumulator = ((KafkaProducer<string, string>)rootProducer).RecordAccumulator;
            RecordAccumulator standaloneAccumulator = ((KafkaProducer<string, string>)standaloneProducer).RecordAccumulator;
            ulong defaultLimit = rootAccumulator.MaxBufferMemory;

            // Twice the default limit, so the expected limits differ on any machine.
            DekafMemoryBudget.SetBudget(defaultLimit * 2 * ProducerDivisor);

            await using KafkaClient laterClient = Kafka.Connect("localhost:9092");
            await using IKafkaProducer<string, string> laterProducer = laterClient.CreateProducer<string, string>().Build();
            RecordAccumulator laterAccumulator = ((KafkaProducer<string, string>)laterProducer).RecordAccumulator;

            await Assert.That(standaloneAccumulator.MaxBufferMemory).IsEqualTo(defaultLimit * 2);
            await Assert.That(rootAccumulator.MaxBufferMemory).IsEqualTo(defaultLimit);
            await Assert.That(laterAccumulator.MaxBufferMemory).IsEqualTo(defaultLimit);
        }
        finally
        {
            DekafMemoryBudget.ResetForTesting();
        }
    }
}
