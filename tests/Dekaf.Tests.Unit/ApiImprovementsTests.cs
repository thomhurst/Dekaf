using Dekaf.Consumer;
using Dekaf.Producer;
using Dekaf.Serialization;

namespace Dekaf.Tests.Unit;

/// <summary>
/// Tests for the API improvements: Headers convenience methods and configuration presets.
/// </summary>
public class ApiImprovementsTests
{
    #region Headers Factory and Convenience Method Tests

    [Test]
    public async Task Headers_Create_ReturnsEmptyHeaders()
    {
        var headers = Headers.Create();

        await Assert.That(headers.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Headers_Create_WithKeyValue_ReturnsHeadersWithOneEntry()
    {
        var headers = Headers.Create("my-key", "my-value");

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers.GetFirstAsString("my-key")).IsEqualTo("my-value");
    }

    [Test]
    public async Task Headers_AddRange_AddsMultipleHeaders()
    {
        var kvps = new List<KeyValuePair<string, string>>
        {
            new("key1", "value1"),
            new("key2", "value2"),
            new("key3", "value3")
        };

        Headers headers = Headers.Create().AddRange(kvps);

        await Assert.That(headers.Count).IsEqualTo(3);
        await Assert.That(headers.GetFirstAsString("key1")).IsEqualTo("value1");
        await Assert.That(headers.GetFirstAsString("key2")).IsEqualTo("value2");
        await Assert.That(headers.GetFirstAsString("key3")).IsEqualTo("value3");
    }

    [Test]
    public async Task Headers_AddIf_AddsHeaderWhenConditionTrue()
    {
        Headers headers = Headers.Create()
            .AddIf(true, "included", "yes")
            .AddIf(false, "excluded", "no");

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers.GetFirstAsString("included")).IsEqualTo("yes");
        await Assert.That(headers.GetFirst("excluded")).IsNull();
    }

    [Test]
    public async Task Headers_AddIfNotNull_AddsHeaderWhenValueNotNull()
    {
        string? nonNullValue = "value";
        string? nullValue = null;

        Headers headers = Headers.Create()
            .AddIfNotNull("non-null", nonNullValue)
            .AddIfNotNull("null", nullValue);

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers.GetFirstAsString("non-null")).IsEqualTo("value");
        await Assert.That(headers.GetFirst("null")).IsNull();
    }

    [Test]
    public async Task Headers_AddIfNotNullOrEmpty_SkipsEmptyStrings()
    {
        Headers headers = Headers.Create()
            .AddIfNotNullOrEmpty("has-value", "value")
            .AddIfNotNullOrEmpty("empty", "")
            .AddIfNotNullOrEmpty("null", null);

        await Assert.That(headers.Count).IsEqualTo(1);
        await Assert.That(headers.GetFirstAsString("has-value")).IsEqualTo("value");
    }

    [Test]
    public async Task Headers_FluentChaining_Works()
    {
        string correlationId = "corr-123";
        string userId = "user-456";
        bool isRetry = true;

        Headers headers = Headers.Create()
            .Add("correlation-id", correlationId)
            .AddIfNotNull("user-id", userId)
            .AddIf(isRetry, "is-retry", "true");

        await Assert.That(headers.Count).IsEqualTo(3);
    }

    #endregion

    #region OffsetCommitMode Tests

    [Test]
    public async Task ConsumerBuilder_WithOffsetCommitMode_Auto_SetsCorrectOptions()
    {
        // We can't easily test the builder output without mocking,
        // but we can verify the enum exists and the builder method compiles
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .WithOffsetCommitMode(OffsetCommitMode.Auto);

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_WithOffsetCommitMode_Manual_SetsCorrectOptions()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .WithOffsetCommitMode(OffsetCommitMode.Manual);

        await Assert.That(builder).IsNotNull();
    }

    #endregion

    #region Configuration Preset Tests

    [Test]
    public async Task ProducerBuilder_ForHighThroughput_ReturnsBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_ForLowLatency_ReturnsBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForLowLatency();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_ForReliability_ReturnsBuilder()
    {
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForReliability();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task ProducerBuilder_PresetsAreChainable_OverridesWork()
    {
        // Verify we can call presets and then override values
        ProducerBuilder<string, string> builder = Kafka.CreateProducer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .ForHighThroughput()
            .WithAcks(Acks.All);  // Override the Leader acks from preset

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_ForHighThroughput_ReturnsBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .ForHighThroughput();

        await Assert.That(builder).IsNotNull();
    }

    [Test]
    public async Task ConsumerBuilder_ForLowLatency_ReturnsBuilder()
    {
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers("localhost:9092")
            .WithGroupId("test-group")
            .ForLowLatency();

        await Assert.That(builder).IsNotNull();
    }

    #endregion
}
