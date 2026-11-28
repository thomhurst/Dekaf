namespace Dekaf.Tests.Integration;

[Category("Transaction")]
public sealed class TransactionCoordinatorTestGateTests
{
    [Test]
    public async Task Gate_IsLimitedAndScopedPerKafkaFixture()
    {
        await using var firstFixture = new StubKafkaTestContainer("first");
        await using var secondFixture = new StubKafkaTestContainer("second");

        SemaphoreSlim firstGate = TransactionCoordinatorTestGate.Get(firstFixture);
        SemaphoreSlim sameFixtureGate = TransactionCoordinatorTestGate.Get(firstFixture);
        SemaphoreSlim secondFixtureGate = TransactionCoordinatorTestGate.Get(secondFixture);

        await Assert.That(firstGate.CurrentCount)
            .IsEqualTo(TransactionCoordinatorTestGate.MaximumConcurrencyPerFixture);
        await Assert.That(ReferenceEquals(firstGate, sameFixtureGate)).IsTrue();
        await Assert.That(ReferenceEquals(firstGate, secondFixtureGate)).IsFalse();
    }

    private sealed class StubKafkaTestContainer(string name) : KafkaTestContainer
    {
        public override string ContainerName => name;
        public override int Version => 0;
    }
}
