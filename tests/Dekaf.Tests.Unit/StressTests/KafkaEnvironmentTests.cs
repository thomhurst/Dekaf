using Dekaf.StressTests.Infrastructure;
using Testcontainers.Kafka;

namespace Dekaf.Tests.Unit.StressTests;

public sealed class KafkaEnvironmentTests
{
    [Test]
    public async Task StressBrokerConfiguration_UsesLatestKafka()
    {
        await Assert.That(KafkaEnvironment.KafkaImage)
            .IsEqualTo("apache/kafka:4.3.1");
        await Assert.That(KafkaEnvironment.SingleBrokerConsensusProtocol)
            .IsEqualTo(ConsensusProtocol.KRaft);
    }

    [Test]
    [Arguments("6g", 6L * 1024 * 1024 * 1024)]
    [Arguments("512m", 512L * 1024 * 1024)]
    [Arguments("64k", 64L * 1024)]
    [Arguments("1024b", 1024L)]
    [Arguments("1024", 1024L)]
    [Arguments(" 6G ", 6L * 1024 * 1024 * 1024)]
    public async Task ParseByteSize_AcceptsDockerTmpfsSizeGrammar(string value, long expected)
    {
        await Assert.That(KafkaEnvironment.ParseByteSize(value)).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("  ")]
    [Arguments("g")]
    [Arguments("-6g")]
    [Arguments("0g")]
    [Arguments("six gigs")]
    public async Task ParseByteSize_RejectsUnparseableValues(string? value)
    {
        await Assert.That(KafkaEnvironment.ParseByteSize(value)).IsNull();
    }

    [Test]
    public async Task MultiBrokerListeners_OnHostNetwork_GiveEveryNodeDistinctPorts()
    {
        string[] ports =
        [
            .. Enumerable.Range(1, 3)
                .SelectMany(id => KafkaEnvironment.MultiBrokerListeners(id, hostNetwork: true).Listeners.Split(','))
                .Select(listener => listener[(listener.LastIndexOf(':') + 1)..])
        ];

        await Assert.That(ports.Distinct().Count()).IsEqualTo(9);

        foreach (int id in Enumerable.Range(1, 3))
        {
            foreach (string listener in KafkaEnvironment.MultiBrokerListeners(id, hostNetwork: true).Listeners.Split(','))
            {
                // Empty bind host keeps Kafka on a dual-stack wildcard socket so ipv6#[::1]
                // connections from clients resolving "localhost" are not refused.
                await Assert.That(listener).Contains("://:");
            }
        }

        await Assert.That(KafkaEnvironment.MultiBrokerListeners(2, hostNetwork: true)).IsEqualTo((
            "PLAINTEXT://:29193,CONTROLLER://:29293,EXTERNAL://:29093",
            "PLAINTEXT://localhost:29193,EXTERNAL://localhost:29093"));
        await Assert.That(KafkaEnvironment.MultiBrokerQuorumVoters(3, hostNetwork: true))
            .IsEqualTo("1@localhost:29292,2@localhost:29293,3@localhost:29294");
        await Assert.That(KafkaEnvironment.MultiBrokerInternalBootstrap(hostNetwork: true)).IsEqualTo("localhost:29192");
    }

    [Test]
    public async Task MultiBrokerListeners_OnBridgeNetwork_ShareContainerPortsAndPublishClientPort()
    {
        await Assert.That(KafkaEnvironment.MultiBrokerListeners(2, hostNetwork: false)).IsEqualTo((
            "PLAINTEXT://0.0.0.0:9092,CONTROLLER://0.0.0.0:9093,EXTERNAL://0.0.0.0:29092",
            "PLAINTEXT://kafka-2:9092,EXTERNAL://localhost:29093"));
        await Assert.That(KafkaEnvironment.MultiBrokerQuorumVoters(3, hostNetwork: false))
            .IsEqualTo("1@kafka-1:9093,2@kafka-2:9093,3@kafka-3:9093");
        await Assert.That(KafkaEnvironment.MultiBrokerInternalBootstrap(hostNetwork: false)).IsEqualTo("kafka-1:9092");
        await Assert.That(KafkaEnvironment.MultiBrokerClientPort(2)).IsEqualTo(29093);
    }

    [Test]
    public async Task ParseEnvironmentFile_ReadsDockerEnvFileLines()
    {
        IReadOnlyList<KeyValuePair<string, string>> entries = KafkaEnvironment.ParseEnvironmentFile(
            ["# comment", "", "  KAFKA_A=1  ", "KAFKA_B=x=y"]);

        await Assert.That(entries).IsEquivalentTo(
            [new KeyValuePair<string, string>("KAFKA_A", "1"), new KeyValuePair<string, string>("KAFKA_B", "x=y")]);
    }

    [Test]
    public async Task ParseEnvironmentFile_RejectsLinesWithoutKey()
    {
        await Assert.That(() => KafkaEnvironment.ParseEnvironmentFile(["=1"])).Throws<FormatException>();
    }

    [Test]
    public async Task RetentionFile_IsCopiedWithTheHarnessAndKeepsTheTmpfsBounds()
    {
        IReadOnlyList<KeyValuePair<string, string>> entries = KafkaEnvironment.ParseEnvironmentFile(
            File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, KafkaEnvironment.RetentionConfigFileName)));
        var settings = entries.ToDictionary(entry => entry.Key, entry => entry.Value);

        // Without an early first sweep the broker fills its tmpfs before retention ever runs.
        await Assert.That(settings["KAFKA_LOG_INITIAL_TASK_DELAY_MS"]).IsEqualTo("1000");
        await Assert.That(settings["KAFKA_LOG_CLEANUP_POLICY"]).IsEqualTo("delete");
    }
}
