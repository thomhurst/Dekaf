using System.Reflection;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Telemetry;

namespace Dekaf.Tests.Unit.Builder;

public sealed class ApplicationTelemetryBuilderTests
{
    [Test]
    public async Task ProducerBuilder_RegistersApplicationMetrics()
    {
        ApplicationTelemetryMetric metric = Metric("com.example.producer.depth");
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>();

        ProducerBuilder<string, string> result = builder.RegisterMetricForSubscription(metric);
        await Assert.That(result).IsSameReferenceAs(builder);

        await using IKafkaProducer<string, string> producer = builder
            .WithBootstrapServers("localhost:9092")
            .Build();
        ProducerOptions options = GetPrivateField<ProducerOptions>(producer, "_options");

        await Assert.That(options.ApplicationMetrics.Count).IsEqualTo(1);
        await Assert.That(options.ApplicationMetrics[0]).IsSameReferenceAs(metric);
    }

    [Test]
    public async Task ConsumerBuilder_RegistersAndUnregistersApplicationMetrics()
    {
        ApplicationTelemetryMetric kept = Metric("com.example.consumer.kept");
        ApplicationTelemetryMetric removed = Metric("com.example.consumer.removed");
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>();

        ConsumerBuilder<string, string> registered = builder.RegisterMetricForSubscription(kept);
        ConsumerBuilder<string, string> unregistered = builder
            .RegisterMetricForSubscription(removed)
            .UnregisterMetricFromSubscription(removed.Name);
        await Assert.That(registered).IsSameReferenceAs(builder);
        await Assert.That(unregistered).IsSameReferenceAs(builder);

        await using IKafkaConsumer<string, string> consumer = builder
            .WithBootstrapServers("localhost:9092")
            .Build();
        ConsumerOptions options = GetPrivateField<ConsumerOptions>(consumer, "_options");

        await Assert.That(options.ApplicationMetrics.Count).IsEqualTo(1);
        await Assert.That(options.ApplicationMetrics[0]).IsSameReferenceAs(kept);
    }

    [Test]
    public async Task AdminClientBuilder_RegistersApplicationMetrics()
    {
        ApplicationTelemetryMetric first = Metric("com.example.admin.depth", () => 1);
        ApplicationTelemetryMetric replacement = Metric("com.example.admin.depth", () => 2);
        var builder = new AdminClientBuilder();

        AdminClientBuilder result = builder.RegisterMetricForSubscription(first)
            .RegisterMetricForSubscription(replacement);
        await Assert.That(result).IsSameReferenceAs(builder);

        await using IAdminClient client = builder
            .WithBootstrapServers("localhost:9092")
            .Build();
        AdminClientOptions options = GetPrivateField<AdminClientOptions>(client, "_options");

        await Assert.That(options.ApplicationMetrics.Count).IsEqualTo(1);
        await Assert.That(options.ApplicationMetrics[0]).IsSameReferenceAs(replacement);
    }

    [Test]
    public async Task RegisterMetricForSubscription_Null_ThrowsArgumentNullException()
    {
        await Assert.That(() => Kafka.CreateProducer<string, string>()
                .RegisterMetricForSubscription(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => Kafka.CreateConsumer<string, string>()
                .RegisterMetricForSubscription(null!))
            .Throws<ArgumentNullException>();
        await Assert.That(() => new AdminClientBuilder()
                .RegisterMetricForSubscription(null!))
            .Throws<ArgumentNullException>();
    }

    [Test]
    public async Task ClientMetricRegistration_AfterDispose_ThrowsObjectDisposedException()
    {
        ApplicationTelemetryMetric metric = Metric("com.example.disposed");

        IKafkaProducer<string, string> producer = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await producer.DisposeAsync();

        IKafkaConsumer<string, string> consumer = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await consumer.DisposeAsync();

        IAdminClient admin = new AdminClientBuilder()
            .WithBootstrapServers("localhost:9092")
            .Build();
        await admin.DisposeAsync();

        await Assert.That(() => producer.RegisterMetricForSubscription(metric))
            .Throws<ObjectDisposedException>();
        await Assert.That(() => producer.UnregisterMetricFromSubscription(metric.Name))
            .Throws<ObjectDisposedException>();
        await Assert.That(() => consumer.RegisterMetricForSubscription(metric))
            .Throws<ObjectDisposedException>();
        await Assert.That(() => consumer.UnregisterMetricFromSubscription(metric.Name))
            .Throws<ObjectDisposedException>();
        await Assert.That(() => admin.RegisterMetricForSubscription(metric))
            .Throws<ObjectDisposedException>();
        await Assert.That(() => admin.UnregisterMetricFromSubscription(metric.Name))
            .Throws<ObjectDisposedException>();
    }

    private static ApplicationTelemetryMetric Metric(string name, Func<double>? observe = null)
    {
        return new(name, ApplicationTelemetryMetricKind.Gauge, observe ?? (() => 1));
    }

    private static TField GetPrivateField<TField>(object target, string fieldName)
    {
        FieldInfo field = target.GetType().GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Could not find {fieldName} field.");
        return (TField)field.GetValue(target)!;
    }
}
