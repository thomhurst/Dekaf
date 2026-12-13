using Dekaf.Consumer.DeadLetter;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Unit.Consumer.DeadLetter;

public class DeadLetterQueueBuilderTests
{
    [Test]
    public async Task Build_WithDefaults_ReturnsDefaultOptions()
    {
        var builder = new DeadLetterQueueBuilder();
        DeadLetterOptions options = builder.Build();

        await Assert.That(options.TopicSuffix).IsEqualTo(".DLQ");
        await Assert.That(options.MaxFailures).IsEqualTo(1);
        await Assert.That(options.IncludeExceptionInHeaders).IsTrue();
        await Assert.That(options.AwaitDelivery).IsTrue();
    }

    [Test]
    public async Task Build_WithCustomSuffix_ReturnsCustomSuffix()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithTopicSuffix("-dead")
            .Build();

        await Assert.That(options.TopicSuffix).IsEqualTo("-dead");
    }

    [Test]
    public async Task WithTopicSuffix_Null_ThrowsArgumentNullException()
    {
        var builder = new DeadLetterQueueBuilder();

        await Assert.That(() => builder.WithTopicSuffix(null!)).Throws<ArgumentNullException>();
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    public async Task Build_WithBlankSuffixAndNoExplicitServers_Throws(string suffix)
    {
        DeadLetterQueueBuilder builder = new DeadLetterQueueBuilder()
            .WithTopicSuffix(suffix)
            .WithProducerConfig(producer => producer.WithBootstrapServers("other:9092"));

        await Assert.That(() => builder.Build())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("WithTopicSuffix");
    }

    [Test]
    public async Task Build_WithMaxFailures_ReturnsConfiguredValue()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithMaxFailures(5)
            .Build();

        await Assert.That(options.MaxFailures).IsEqualTo(5);
    }

    [Test]
    public async Task Build_WithAwaitDelivery_SetsFlag()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .AwaitDelivery()
            .Build();

        await Assert.That(options.AwaitDelivery).IsTrue();
    }

    [Test]
    public async Task Build_WithFireAndForget_ClearsFlag()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .FireAndForget()
            .Build();

        await Assert.That(options.AwaitDelivery).IsFalse();
    }

    [Test]
    public async Task Build_WithRetryTopics_ReturnsRetryTopicOptions()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithRetryTopics(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30))
            .Build();

        await Assert.That(options.RetryTopics).IsNotNull();
        await Assert.That(options.RetryTopics!.IsEnabled).IsTrue();
        await Assert.That(options.RetryTopics.GetRetryTopics("orders").ToArray())
            .IsEquivalentTo(["orders-retry-5s", "orders-retry-30s"], CollectionOrdering.Matching);
        await Assert.That(options.RetryTopics.Delays).IsEquivalentTo(
            [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)]);
        await Assert.That(options.RetryTopics.GetRetryTopic("orders", TimeSpan.FromSeconds(5)))
            .IsEqualTo("orders-retry-5s");
        await Assert.That(options.RetryTopics.GetRetryTopic("orders", TimeSpan.FromSeconds(30)))
            .IsEqualTo("orders-retry-30s");
    }

    [Test]
    public async Task Build_WithRetryTopicSuffixFormat_UsesCustomFormat()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithRetryTopics(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5))
            .WithRetryTopicSuffixFormat(".retry.{0}")
            .Build();

        await Assert.That(options.RetryTopics).IsNotNull();
        await Assert.That(options.RetryTopics!.GetRetryTopic("orders", TimeSpan.FromMinutes(1)))
            .IsEqualTo("orders.retry.1m");
        await Assert.That(options.RetryTopics.GetRetryTopics("orders").ToArray())
            .IsEquivalentTo(["orders.retry.1m", "orders.retry.5s"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task Build_ExcludeExceptionInHeaders_ClearsFlag()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .ExcludeExceptionFromHeaders()
            .Build();

        await Assert.That(options.IncludeExceptionInHeaders).IsFalse();
    }

    [Test]
    public async Task FluentChaining_AllMethodsReturnBuilder()
    {
        var builder = new DeadLetterQueueBuilder();

        DeadLetterQueueBuilder result = builder
            .WithTopicSuffix(".DLQ")
            .WithMaxFailures(3)
            .AwaitDelivery()
            .ExcludeExceptionFromHeaders();

        await Assert.That(result).IsEqualTo(builder);
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    public async Task WithRetryTopics_InvalidReplacement_PreservesSchedule(int invalidIndex)
    {
        TimeSpan[] original = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];
        DeadLetterQueueBuilder builder = new DeadLetterQueueBuilder().WithRetryTopics(original);
        TimeSpan[] replacement = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1)];
        replacement[invalidIndex] = TimeSpan.Zero;

        await Assert.That(() => builder.WithRetryTopics(replacement)).Throws<ArgumentOutOfRangeException>();

        await Assert.That(builder.Build().RetryTopics!.Delays).IsEquivalentTo(original, CollectionOrdering.Matching);
    }

    [Test]
    public async Task WithRetryTopics_InvalidLaterDelay_LeavesRetriesDisabled()
    {
        var builder = new DeadLetterQueueBuilder();

        await Assert.That(() => builder.WithRetryTopics(TimeSpan.FromSeconds(5), TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(builder.Build().RetryTopics).IsNull();
    }

    [Test]
    public async Task WithRetryTopics_ValidReplacement_PreservesTierOrderAndDelayLabels()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithRetryTopics(TimeSpan.FromSeconds(5))
            .WithRetryTopics(TimeSpan.FromDays(2), TimeSpan.FromMilliseconds(1500), TimeSpan.FromHours(3),
                TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1))
            .Build();

        await Assert.That(options.RetryTopics!.GetRetryTopics("orders").ToArray()).IsEquivalentTo(
            ["orders-retry-2d", "orders-retry-1500ms", "orders-retry-3h", "orders-retry-30s", "orders-retry-1m"],
            CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(11_000)]
    [Arguments(19_000)]
    public async Task RetryTopics_FractionalMilliseconds_RejectDelayInBuilderAndDirectOptions(int ticks)
    {
        var delay = TimeSpan.FromTicks(ticks);
        var builder = new DeadLetterQueueBuilder();
        var options = new RetryTopicOptions { Delays = [delay] };

        await Assert.That(() => builder.WithRetryTopics(delay))
            .Throws<ArgumentOutOfRangeException>()
            .WithMessageContaining("whole milliseconds");
        await Assert.That(() => options.GetRetryTopics("orders").ToArray())
            .Throws<ArgumentOutOfRangeException>()
            .WithMessageContaining("whole milliseconds");
    }

    [Test]
    public async Task WithRetryTopics_WithoutDelays_ThrowsArgumentException()
    {
        var builder = new DeadLetterQueueBuilder();

        await Assert.That(() => builder.WithRetryTopics()).Throws<ArgumentException>();
    }

    [Test]
    public async Task WithRetryTopics_WithNonPositiveDelay_ThrowsArgumentOutOfRangeException()
    {
        var builder = new DeadLetterQueueBuilder();

        await Assert.That(() => builder.WithRetryTopics(TimeSpan.Zero))
            .Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task GetRetryTopics_EscapedAndRepeatedPlaceholders_ExpandsOnlyActivePlaceholders()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithRetryTopics(TimeSpan.FromSeconds(5))
            .WithRetryTopicSuffixFormat("-{{0}}-{{{0}}}-{0}")
            .Build();

        await Assert.That(options.RetryTopics!.GetRetryTopics("orders").Single())
            .IsEqualTo("orders-{0}-{5s}-5s");
    }

    [Test]
    [Arguments("-retry")]
    [Arguments("-retry-{0}-{")]
    [Arguments("-retry-{0}-}")]
    [Arguments("-retry-{0}-{1}")]
    [Arguments("-retry-{{0}}")]
    public async Task InvalidRetryTopicSuffix_ThrowsArgumentExceptionForBuilderAndDirectOptions(string suffix)
    {
        var builder = new DeadLetterQueueBuilder();
        var options = new RetryTopicOptions
        {
            Delays = [TimeSpan.FromSeconds(5)],
            TopicSuffixFormat = suffix
        };

        await Assert.That(() => builder.WithRetryTopicSuffixFormat(suffix))
            .Throws<ArgumentException>();
        await Assert.That(() => options.GetRetryTopics("orders").ToArray())
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task WithDefaultBootstrapServers_SetsWhenNotExplicitlyConfigured()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithDefaultBootstrapServers("inherited:9092")
            .Build();

        await Assert.That(options.BootstrapServers).IsEqualTo("inherited:9092");
    }

    [Test]
    public async Task WithDefaultBootstrapServers_DoesNotOverrideExplicit()
    {
        DeadLetterOptions options = new DeadLetterQueueBuilder()
            .WithBootstrapServers("explicit:9092")
            .WithDefaultBootstrapServers("inherited:9092")
            .Build();

        await Assert.That(options.BootstrapServers).IsEqualTo("explicit:9092");
    }
}
