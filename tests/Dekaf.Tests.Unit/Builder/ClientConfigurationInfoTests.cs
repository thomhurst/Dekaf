using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;

namespace Dekaf.Tests.Unit.Builder;

public class ClientConfigurationInfoTests
{
    [Test]
    public async Task AdminClient_ExposesBuiltConfiguration()
    {
        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("broker1:9092,broker2:9092")
            .WithClientId("browser")
            .Build();

        var info = (IAdminClientConfigurationInfo)admin;

        await Assert.That(info.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(info.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(info.BootstrapServers[1]).IsEqualTo("broker2:9092");
        await Assert.That(info.BootstrapControllers.Count).IsEqualTo(0);
        await Assert.That(info.ClientId).IsEqualTo("browser");
        await Assert.That(info.AllowAutoTopicCreation).IsFalse();
    }

    [Test]
    public async Task AdminClientBuilder_WithAllowAutoTopicCreation_EnablesAutoCreation()
    {
        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithAllowAutoTopicCreation(true)
            .Build();

        await Assert.That(((IAdminClientConfigurationInfo)admin).AllowAutoTopicCreation).IsTrue();
    }

    [Test]
    public async Task AdminClientBuilder_WithRequestTimeout_SetsRequestTimeout()
    {
        await using IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .WithRequestTimeout(TimeSpan.FromSeconds(7))
            .Build();

        System.Reflection.FieldInfo optionsField = typeof(AdminClient).GetField(
            "_options",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find _options field");
        var options = (AdminClientOptions)optionsField.GetValue(admin)!;
        await Assert.That(options.RequestTimeoutMs).IsEqualTo(7000);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task AdminClientBuilder_WithRequestTimeout_RejectsNonPositive(int milliseconds)
    {
        var builder = new AdminClientBuilder();

        await Assert.That(() => builder.WithRequestTimeout(TimeSpan.FromMilliseconds(milliseconds)))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task KafkaClient_CreatedAdminBuilder_RejectsRequestTimeoutAndAutoCreationOverrides()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092");

        await Assert.That(() => client.CreateAdminClient().WithRequestTimeout(TimeSpan.FromSeconds(1)))
            .Throws<InvalidOperationException>();
        await Assert.That(() => client.CreateAdminClient().WithAllowAutoTopicCreation(false))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task KafkaClient_CreatedClients_ReportTheSharedClientId()
    {
        await using KafkaClient client = Kafka.Connect("localhost:9092", builder => builder.WithClientId("shared-root"));
        await using IAdminClient admin = client.CreateAdminClient().Build();
        await using IKafkaProducer<string, string> producer = client.CreateProducer<string, string>().Build();
        await using IKafkaConsumer<string, string> consumer = client.CreateConsumer<string, string>().Build();

        await Assert.That(((IAdminClientConfigurationInfo)admin).ClientId).IsEqualTo("shared-root");
        await Assert.That(((IProducerConfigurationInfo)producer).ClientId).IsEqualTo("shared-root");
        await Assert.That(((IConsumerConfigurationInfo)consumer).ClientId).IsEqualTo("shared-root");
    }

    [Test]
    public async Task Producer_ExposesBuiltConfiguration()
    {
        await using IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("broker1:9092,broker2:9092")
            .WithClientId("billing")
            .Build();

        var info = (IProducerConfigurationInfo)producer;

        await Assert.That(info.BootstrapServers.Count).IsEqualTo(2);
        await Assert.That(info.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(info.BootstrapServers[1]).IsEqualTo("broker2:9092");
        await Assert.That(info.ClientId).IsEqualTo("billing");
    }

    [Test]
    public async Task Consumer_WithoutGroupInterceptorsOrFilter_ReportsNone()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("broker1:9092")
            .WithClientId("browser")
            .Build();

        var info = (IConsumerConfigurationInfo)consumer;

        await Assert.That(info.BootstrapServers.Count).IsEqualTo(1);
        await Assert.That(info.BootstrapServers[0]).IsEqualTo("broker1:9092");
        await Assert.That(info.ClientId).IsEqualTo("browser");
        await Assert.That(info.GroupId).IsNull();
        await Assert.That(info.HasInterceptors).IsFalse();
        await Assert.That(info.HasRecordFilter).IsFalse();
    }

    [Test]
    public async Task Consumer_WithGroupInterceptorAndFilter_ReportsThem()
    {
        await using IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("broker1:9092")
            .WithGroupId("group-a")
            .AddInterceptor(new PassThroughInterceptor())
            .WithRecordFilter(new AcceptAllFilter())
            .Build();

        var info = (IConsumerConfigurationInfo)consumer;

        await Assert.That(info.GroupId).IsEqualTo("group-a");
        await Assert.That(info.HasInterceptors).IsTrue();
        await Assert.That(info.HasRecordFilter).IsTrue();
    }

    private sealed class PassThroughInterceptor : IConsumerInterceptor<string, string>
    {
        public ConsumeResult<string, string> OnConsume(ConsumeResult<string, string> result)
        {
            return result;
        }

        public void OnCommit(IReadOnlyList<TopicPartitionOffset> offsets)
        {
        }
    }

    private sealed class AcceptAllFilter : IConsumerRecordFilter
    {
        public bool ShouldDeserialize(scoped in ConsumerRecordFilterContext context)
        {
            return true;
        }
    }
}
