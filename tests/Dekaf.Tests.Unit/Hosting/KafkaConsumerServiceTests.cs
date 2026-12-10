using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Retry;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Dekaf.Tests.Unit.Hosting;

public sealed partial class KafkaConsumerServiceTests
{
    #region ExecuteAsync

    [Test]
    public async Task ExecuteAsync_SubscribesToTopics()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        var service = new TestConsumerService(consumer, ["topic-a", "topic-b"]);

        await service.StartAsync(CancellationToken.None);

        // Poll until Subscribe is called rather than using a fixed delay
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                consumer.Received(1).Subscribe(Arg.Is<string[]>(t => t != null && t.Length == 2 && t[0] == "topic-a" && t[1] == "topic-b"));
                break;
            }
            catch (NSubstitute.Exceptions.ReceivedCallsException)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_WithRetryTopics_SubscribesToSourceAndRetryTopics()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        var deadLetterOptions = new DeadLetterOptions
        {
            RetryTopics = new RetryTopicOptions
            {
                Delays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)]
            }
        };
        var service = new TestConsumerService(
            consumer,
            ["orders"],
            options: new KafkaConsumerServiceOptions { DrainOnShutdown = false },
            deadLetterOptions: deadLetterOptions);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        consumer.Received(1).Subscribe(Arg.Is<string[]>(topics =>
            topics != null && topics.Contains("orders") &&
            topics.Contains("orders-retry-5s") &&
            topics.Contains("orders-retry-30s") &&
            topics.Length == 3));
    }

    [Test]
    public async Task ExecuteAsync_ProcessesMessages()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateResults(("topic-a", 0, 0), ("topic-a", 0, 1)));

        var service = new TestConsumerService(consumer, ["topic-a"]);

        await service.StartAsync(CancellationToken.None);

        // Poll until messages are processed rather than using a fixed delay
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (service.ProcessedMessages.Count < 2 && !timeout.IsCancellationRequested)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        await service.StopAsync(CancellationToken.None);

        await Assert.That(service.ProcessedMessages).Count().IsEqualTo(2);
    }

    [Test]
    public async Task ExecuteAsync_OnProcessError_CallsOnErrorAsync()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateResults(("topic-a", 0, 0)));

        var service = new FailingConsumerService(
            consumer,
            ["topic-a"],
            failureDisposition: MessageFailureDisposition.Discard);

        await service.StartAsync(CancellationToken.None);

        // Poll until the error is recorded rather than using a fixed delay
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (service.Errors.Count == 0 && !timeout.IsCancellationRequested)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        await service.StopAsync(CancellationToken.None);

        await Assert.That(service.Errors).Count().IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task ProcessWithRetriesAsync_UnhandledFailure_RetryDispositionPreservesForRetry()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        var service = new FailingConsumerService(consumer, ["orders"],
            failureDisposition: MessageFailureDisposition.Retry);
        ConsumeResult<string, string> result = CreateResult("orders", partition: 1, offset: 42);

        InvalidOperationException? caught = null;
        try
        {
            await ProcessWithRetriesAsync(service, result, CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.Message).IsEqualTo("Processing failed");
        await Assert.That(service.FailureContexts).Count().IsEqualTo(1);

        MessageFailureContext<string, string> context = service.FailureContexts[0];
        await Assert.That(context.Result.Topic).IsEqualTo("orders");
        await Assert.That(context.Result.Partition).IsEqualTo(1);
        await Assert.That(context.Result.Offset).IsEqualTo(42);
        await Assert.That(context.ProcessingException).IsSameReferenceAs(caught);
        await Assert.That(context.AttemptNumber).IsEqualTo(1);
        await Assert.That(context.FailureCount).IsEqualTo(1);
        await Assert.That(context.Stage).IsEqualTo(MessageFailureStage.Processing);
        await Assert.That(context.RoutingException).IsNull();
    }

    [Test]
    public async Task ProcessWithRetriesAsync_UnhandledFailure_ExplicitDiscardContinues()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        ConfigureStrictManualOffsetStore(consumer);
        var service = new FailingConsumerService(
            consumer,
            ["orders"],
            failureDisposition: MessageFailureDisposition.Discard);
        ConsumeResult<string, string> result = CreateResult("orders", partition: 1, offset: 42);

        await ProcessWithRetriesAsync(
            service,
            result,
            CancellationToken.None);

        await Assert.That(service.FailureContexts).Count().IsEqualTo(1);
        await Assert.That(service.FailureContexts[0].Stage).IsEqualTo(MessageFailureStage.Processing);
        consumer.Received(1).StoreOffset(result);
    }

    [Test]
    public async Task ProcessWithRetriesAsync_DeadLetterRouted_StrictManualModeStoresOffset()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        ConfigureStrictManualOffsetStore(consumer);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<RecordMetadata>(default(RecordMetadata)));
        var service = new FailingConsumerService(
            consumer,
            ["orders"],
            deadLetterOptions: new DeadLetterOptions());
        SetDlqProducer(service, producer);
        ConsumeResult<string, string> result = CreateResult("orders", partition: 1, offset: 42);

        await ProcessWithRetriesAsync(service, result, CancellationToken.None);

        consumer.Received(1).StoreOffset(result);
    }

    [Test]
    public async Task ProcessWithRetriesAsync_RetryTopicRouted_StrictManualModeStoresOffset()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        ConfigureStrictManualOffsetStore(consumer);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<RecordMetadata>(default(RecordMetadata)));
        var service = new FailingConsumerService(
            consumer,
            ["orders"],
            deadLetterOptions: new DeadLetterOptions
            {
                MaxFailures = 2,
                RetryTopics = new RetryTopicOptions
                {
                    Delays = [TimeSpan.FromSeconds(5)]
                }
            });
        SetDlqProducer(service, producer);
        ConsumeResult<string, string> result = CreateResult("orders", partition: 1, offset: 42);

        await ProcessWithRetriesAsync(service, result, CancellationToken.None);

        consumer.Received(1).StoreOffset(result);
    }

    [Test]
    public async Task ProcessWithRetriesAsync_DeadLetterRoutingFails_RetryDispositionPreservesForRetry()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        var routingException = new InvalidOperationException("DLQ unavailable");
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<RecordMetadata>(routingException));

        var service = new FailingConsumerService(
            consumer,
            ["orders"],
            deadLetterOptions: new DeadLetterOptions(),
            failureDisposition: MessageFailureDisposition.Retry);
        SetDlqProducer(service, producer);
        // The copies written to other topics drop this header; the hook gets the record as consumed.
        ConsumeResult<string, string> result = CreateResult(
            "orders", partition: 1, offset: 42, headers: [StringHeader(RetryTopicHeaders.SourceTopicKey, "spoofed")]);

        InvalidOperationException? caught = null;
        try
        {
            await ProcessWithRetriesAsync(
                service,
                result,
                CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsSameReferenceAs(routingException);
        await Assert.That(service.FailureContexts).Count().IsEqualTo(1);

        MessageFailureContext<string, string> context = service.FailureContexts[0];
        await Assert.That(context.Stage).IsEqualTo(MessageFailureStage.DeadLetterRouting);
        await Assert.That(context.RoutingException).IsSameReferenceAs(routingException);
        await Assert.That(context.ProcessingException.Message).IsEqualTo("Processing failed");

        await Assert.That(service.DeadLetterRoutingFailures).Count().IsEqualTo(1);
        (Exception reported, ConsumeResult<string, string> reportedResult) = service.DeadLetterRoutingFailures[0];
        await Assert.That(reported).IsSameReferenceAs(routingException);
        await Assert.That((reportedResult.Topic, reportedResult.Partition, reportedResult.Offset)).IsEqualTo(("orders", 1, 42L));
        await Assert.That(CountHeaders(reportedResult.Headers, RetryTopicHeaders.SourceTopicKey)).IsEqualTo(1);
        await Assert.That(service.RetryTopicRoutingFailures).IsEmpty();
    }

    [Test]
    public async Task ProcessWithRetriesAsync_RetryTopicRoutingFails_RetryDispositionPreservesForRetry()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        var routingException = new InvalidOperationException("Retry topic unavailable");
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<RecordMetadata>(routingException));

        var service = new FailingConsumerService(
            consumer,
            ["orders"],
            deadLetterOptions: new DeadLetterOptions
            {
                MaxFailures = 3,
                RetryTopics = new RetryTopicOptions
                {
                    Delays = [TimeSpan.FromSeconds(5)]
                }
            },
            failureDisposition: MessageFailureDisposition.Retry);
        SetDlqProducer(service, producer);
        // The copies written to other topics drop this header; the hook gets the record as consumed.
        ConsumeResult<string, string> result = CreateResult(
            "orders", partition: 1, offset: 42, headers: [StringHeader(RetryTopicHeaders.SourceTopicKey, "spoofed")]);

        InvalidOperationException? caught = null;
        try
        {
            await ProcessWithRetriesAsync(
                service,
                result,
                CancellationToken.None);
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsSameReferenceAs(routingException);
        await Assert.That(service.FailureContexts).Count().IsEqualTo(1);

        MessageFailureContext<string, string> context = service.FailureContexts[0];
        await Assert.That(context.Stage).IsEqualTo(MessageFailureStage.RetryTopicRouting);
        await Assert.That(context.RoutingException).IsSameReferenceAs(routingException);
        await Assert.That(context.ProcessingException.Message).IsEqualTo("Processing failed");

        await Assert.That(service.RetryTopicRoutingFailures).Count().IsEqualTo(1);
        (Exception reported, ConsumeResult<string, string> reportedResult) = service.RetryTopicRoutingFailures[0];
        await Assert.That(reported).IsSameReferenceAs(routingException);
        await Assert.That((reportedResult.Topic, reportedResult.Partition, reportedResult.Offset)).IsEqualTo(("orders", 1, 42L));
        await Assert.That(CountHeaders(reportedResult.Headers, RetryTopicHeaders.SourceTopicKey)).IsEqualTo(1);
        await Assert.That(service.DeadLetterRoutingFailures).IsEmpty();
    }

    [Test]
    public async Task StartAsync_AtMostOnceProcessing_RejectsIncompatibleFailureRetry()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<
            IKafkaConsumer<string, string>,
            IConsumerOffsetStoreTimingConfiguration>();
        var configuration = (IConsumerOffsetStoreTimingConfiguration)consumer;
        configuration.OffsetCommitMode.Returns(OffsetCommitMode.Auto);
        configuration.EnableAutoOffsetStore.Returns(true);
        configuration.HasConsumerGroup.Returns(true);
        configuration.StoresOffsetsOnDelivery.Returns(true);
        var service = new TestConsumerService(consumer, ["orders"]);

        InvalidOperationException? caught = null;
        try
        {
            await service.StartAsync(CancellationToken.None);
            await service.ExecuteTask!;
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.Message).Contains("WithAtMostOnceProcessing");
        await consumer.DidNotReceive().InitializeAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StartAsync_HiddenOffsetTiming_RejectsBeforeConsuming()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>>();

        await AssertHiddenOffsetTimingRejectedAsync(consumer);
    }

    [Test]
    public async Task StartAsync_AutomaticCommitWithHiddenOffsetTiming_RejectsBeforeConsuming()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerCommitConfiguration>();
        var configuration = (IConsumerCommitConfiguration)consumer;
        configuration.OffsetCommitMode.Returns(OffsetCommitMode.Auto);
        configuration.EnableAutoOffsetStore.Returns(true);
        configuration.HasConsumerGroup.Returns(true);

        await AssertHiddenOffsetTimingRejectedAsync(consumer);
    }

    [Test]
    public async Task ExecuteAsync_RetryTopicMessageNotDue_PausesAndSeeksWithoutProcessing()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IConsumerPositions positions = Substitute.For<IConsumerPositions>();
        IConsumerPartitions partitions = Substitute.For<IConsumerPartitions>();
        consumer.Positions.Returns(positions);
        consumer.Partitions.Returns(partitions);

        ConsumeResult<string, string> source = CreateResult("orders", partition: 1, offset: 42);
        Headers retryHeaders = RetryTopicHeaders.Build(
            source,
            failureCount: 1,
            delay: TimeSpan.FromSeconds(5),
            dueAt: DateTimeOffset.UtcNow.AddMinutes(5));
        ConsumeResult<string, string> retryResult = CreateResult(
            "orders-retry-5s",
            partition: 3,
            offset: 99,
            headers: retryHeaders.ToList());
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateResults(retryResult));

        var deadLetterOptions = new DeadLetterOptions
        {
            RetryTopics = new RetryTopicOptions
            {
                Delays = [TimeSpan.FromSeconds(5)]
            }
        };
        var service = new TestConsumerService(
            consumer,
            ["orders"],
            options: new KafkaConsumerServiceOptions { DrainOnShutdown = false },
            deadLetterOptions: deadLetterOptions);

        await service.StartAsync(CancellationToken.None);
        await WaitForPauseAsync(partitions);
        await service.StopAsync(CancellationToken.None);

        await Assert.That(service.ProcessedMessages).IsEmpty();
        positions.Received(1).Seek(Arg.Is<TopicPartitionOffset>(offset =>
            offset.Topic == "orders-retry-5s" &&
            offset.Partition == 3 &&
            offset.Offset == 99));
        partitions.Received(1).Pause(Arg.Is<TopicPartition[]>(items =>
            items != null && items.Length == 1 &&
            items[0].Topic == "orders-retry-5s" &&
            items[0].Partition == 3));
    }

    [Test]
    public async Task ExecuteAsync_RetryTopicMessageWithLaterOffset_RewindsToPendingRecord()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IConsumerPositions positions = Substitute.For<IConsumerPositions>();
        IConsumerPartitions partitions = Substitute.For<IConsumerPartitions>();
        consumer.Positions.Returns(positions);
        consumer.Partitions.Returns(partitions);

        ConsumeResult<string, string> source = CreateResult("orders", partition: 1, offset: 42);
        Headers retryHeaders = RetryTopicHeaders.Build(
            source,
            failureCount: 1,
            delay: TimeSpan.FromSeconds(5),
            dueAt: DateTimeOffset.UtcNow.AddMinutes(5));
        ConsumeResult<string, string> firstRetryResult = CreateResult(
            "orders-retry-5s",
            partition: 3,
            offset: 99,
            headers: retryHeaders.ToList());
        ConsumeResult<string, string> secondRetryResult = CreateResult(
            "orders-retry-5s",
            partition: 3,
            offset: 100,
            headers: retryHeaders.ToList());
        var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(CreateResultsAndSignal(consumed, firstRetryResult, secondRetryResult));

        var deadLetterOptions = new DeadLetterOptions
        {
            RetryTopics = new RetryTopicOptions
            {
                Delays = [TimeSpan.FromSeconds(5)]
            }
        };
        var service = new TestConsumerService(
            consumer,
            ["orders"],
            options: new KafkaConsumerServiceOptions { DrainOnShutdown = false },
            deadLetterOptions: deadLetterOptions);

        await service.StartAsync(CancellationToken.None);
        await consumed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        await Assert.That(service.ProcessedMessages).IsEmpty();
        // The later record never moves the position past the pending one: both deliveries
        // rewind the partition to offset 99.
        positions.Received(2).Seek(Arg.Is<TopicPartitionOffset>(offset =>
            offset.Topic == "orders-retry-5s" &&
            offset.Partition == 3 &&
            offset.Offset == 99));
        positions.DidNotReceive().Seek(Arg.Is<TopicPartitionOffset>(offset =>
            offset.Topic == "orders-retry-5s" &&
            offset.Partition == 3 &&
            offset.Offset == 100));
        partitions.Received(2).Pause(Arg.Is<TopicPartition[]>(items =>
            items != null && items.Length == 1 &&
            items[0].Topic == "orders-retry-5s" &&
            items[0].Partition == 3));
    }

    [Test]
    public async Task RetryTopicDelay_WithLongDelay_WaitsInCancelableChunks()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Task waitTask = DelayUntilDueAsync(
            DateTimeOffset.UtcNow.AddDays(30),
            cts.Token);

        await Assert.That(async () => await waitTask).Throws<OperationCanceledException>();
    }

    [Test]
    public async Task ProcessWithRetriesAsync_RetryTopicsExhausted_RoutesToDeadLetterEvenBelowMaxFailures()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<RecordMetadata>(default(RecordMetadata)));

        ConsumeResult<string, string> source = CreateResult("orders", partition: 1, offset: 42);
        Headers retryHeaders = RetryTopicHeaders.Build(
            source,
            failureCount: 1,
            delay: TimeSpan.FromSeconds(5),
            dueAt: DateTimeOffset.UtcNow.AddSeconds(-1));
        ConsumeResult<string, string> retryResult = CreateResult(
            "orders-retry-5s",
            partition: 3,
            offset: 99,
            headers: retryHeaders.ToList());

        var deadLetterOptions = new DeadLetterOptions
        {
            MaxFailures = 3,
            RetryTopics = new RetryTopicOptions
            {
                Delays = [TimeSpan.FromSeconds(5)]
            }
        };
        var service = new FailingConsumerService(consumer, ["orders"], deadLetterOptions);
        SetDlqProducer(service, producer);

        await ProcessWithRetriesAsync(service, retryResult, CancellationToken.None);

        await producer.Received(1).ProduceAsync(Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
            message != null && message.Topic == "orders.DLQ" &&
            message.Headers!.GetFirstAsString(DeadLetterHeaders.FailureCountKey) == "2"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProcessWithRetriesAsync_RetryPolicy_UsesNextRetryTopicTierAfterLocalRetries()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<RecordMetadata>(default(RecordMetadata)));

        var deadLetterOptions = new DeadLetterOptions
        {
            MaxFailures = 10,
            RetryTopics = new RetryTopicOptions
            {
                Delays = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)]
            }
        };
        var retryPolicy = new FixedDelayRetryPolicy
        {
            Delay = TimeSpan.Zero,
            MaxAttempts = 1
        };
        var service = new FailingConsumerService(consumer, ["orders"], deadLetterOptions, retryPolicy);
        SetDlqProducer(service, producer);

        await ProcessWithRetriesAsync(service, CreateResult("orders", partition: 1, offset: 42), CancellationToken.None);

        await producer.Received(1).ProduceAsync(Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
            message != null && message.Topic == "orders-retry-5s" &&
            message.Headers!.GetFirstAsString(RetryTopicHeaders.FailureCountKey) == "1"),
            Arg.Any<CancellationToken>());
        await producer.DidNotReceive().ProduceAsync(Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
            message != null && message.Topic == "orders-retry-30s"),
            Arg.Any<CancellationToken>());
        await Assert.That(service.Errors).Count().IsEqualTo(2);
    }

    [Test]
    public async Task ProcessWithRetriesAsync_CustomDeadLetterPolicy_ControlsRoutingAndTopic()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<RecordMetadata>(default(RecordMetadata)));

        IDeadLetterPolicy<string, string> policy = Substitute.For<IDeadLetterPolicy<string, string>>();
        policy.ShouldDeadLetter(Arg.Any<ConsumeResult<string, string>>(), Arg.Any<Exception>(), Arg.Any<int>())
            .Returns(true);
        policy.GetDeadLetterTopic("orders").Returns("poison-messages");

        var service = new FailingConsumerService(
            consumer, ["orders"],
            deadLetterOptions: new DeadLetterOptions { MaxFailures = 100 },
            deadLetterPolicy: policy);
        SetDlqProducer(service, producer);

        await ProcessWithRetriesAsync(service, CreateResult("orders", partition: 1, offset: 42), CancellationToken.None);

        await producer.Received(1).ProduceAsync(Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
            message != null && message.Topic == "poison-messages"),
            Arg.Any<CancellationToken>());
        policy.Received(1).ShouldDeadLetter(Arg.Any<ConsumeResult<string, string>>(),
            Arg.Any<InvalidOperationException>(), 1);
    }

    [Test]
    public async Task ProcessWithRetriesAsync_FireAndForget_RoutesToDeadLetterViaFireAsync()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.FireAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>())
            .Returns(ValueTask.CompletedTask);

        var service = new FailingConsumerService(
            consumer, ["orders"],
            deadLetterOptions: new DeadLetterOptions { AwaitDelivery = false });
        SetDlqProducer(service, producer);

        await ProcessWithRetriesAsync(service, CreateResult("orders", partition: 1, offset: 42), CancellationToken.None);

        await producer.Received(1).FireAsync(Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
            message != null && message.Topic == "orders.DLQ"));
        await producer.DidNotReceive().ProduceAsync(
            Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ProcessWithRetriesAsync_ShutdownCancelsDlqWrite_PropagatesInsteadOfSwallowing()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        using var cts = new CancellationTokenSource();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                cts.Cancel();
                return ValueTask.FromCanceled<RecordMetadata>(cts.Token);
            });

        var service = new FailingConsumerService(
            consumer, ["orders"], deadLetterOptions: new DeadLetterOptions());
        SetDlqProducer(service, producer);

        OperationCanceledException? caught = null;
        try
        {
            await ProcessWithRetriesAsync(service, CreateResult("orders", partition: 1, offset: 42), cts.Token);
        }
        catch (OperationCanceledException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task StopAsync_ShutdownCancelsRoutingWrite_SkipsDrainSoInDoubtRecordIsNotCommitted(bool retryTopics)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => new ValueTask<RecordMetadata>(
                BlockUntilCancelledAsync(writeStarted, callInfo.ArgAt<CancellationToken>(1))));

        var service = new FailingConsumerService(
            consumer, ["orders"], deadLetterOptions: CreateRoutingOptions(retryTopics));
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        // Draining would prove the in-doubt record processed, and an explicit CommitAsync
        // vouches for the in-doubt record itself — both must be skipped so the record is
        // redelivered on restart instead of committed away without its routed copy.
        // (The consumer's own close path commits proven offsets only, during disposal.)
        await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());

        // A write that shutdown cancelled did not fail, so it must not raise an alert.
        await producer.Received(1).ProduceAsync(
            Arg.Is<ProducerMessage<byte[]?, byte[]?>>(message =>
                message != null && message.Topic == (retryTopics ? "orders-retry-1s" : "orders.DLQ")),
            Arg.Any<CancellationToken>());
        await Assert.That(service.RetryTopicRoutingFailures).IsEmpty();
        await Assert.That(service.DeadLetterRoutingFailures).IsEmpty();
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> YieldOneThenWait(
        ConsumeResult<string, string> result,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return result;
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    private static async Task<RecordMetadata> BlockUntilCancelledAsync(
        TaskCompletionSource started, CancellationToken cancellationToken)
    {
        started.TrySetResult();
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return default;
    }

    [Test]
    public async Task StopAsync_DrainTimeoutCancelsDlqWrite_SkipsFinalCommit()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        int consumeOneCalls = 0;
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref consumeOneCalls) == 1
                ? new ValueTask<ConsumeResult<string, string>?>(CreateResult("orders", partition: 1, offset: 42))
                : new ValueTask<ConsumeResult<string, string>?>((ConsumeResult<string, string>?)null));

        var dlqWriteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IKafkaProducer<byte[]?, byte[]?> producer = Substitute.For<IKafkaProducer<byte[]?, byte[]?>>();
        producer.ProduceAsync(Arg.Any<ProducerMessage<byte[]?, byte[]?>>(), Arg.Any<CancellationToken>())
            .Returns(callInfo => new ValueTask<RecordMetadata>(
                BlockUntilCancelledAsync(dlqWriteStarted, callInfo.ArgAt<CancellationToken>(1))));

        var service = new FailingConsumerService(
            consumer, ["orders"],
            deadLetterOptions: new DeadLetterOptions(),
            serviceOptions: new KafkaConsumerServiceOptions
            {
                DrainOnShutdown = true,
                ShutdownTimeout = TimeSpan.FromMilliseconds(500)
            });
        SetDlqProducer(service, producer);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        // The drain timeout cancelled the drained record's awaited DLQ write, so the final
        // explicit commit must not vouch for it — the record is redelivered on restart.
        await dlqWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await consumer.Received().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_InDoubtRecordUnderManualCommitMode_StillCommitsStoredOffsets()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerCommitConfiguration>();
        ((IConsumerCommitConfiguration)consumer).OffsetCommitMode.Returns(OffsetCommitMode.Manual);
        ((IConsumerCommitConfiguration)consumer).EnableAutoOffsetStore.Returns(false);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new BlockingProcessConsumerService(consumer, ["orders"]);

        await service.StartAsync(CancellationToken.None);
        await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        // Strict manual mode (Manual + auto-store off) has no close-path fallback commit and
        // CommitAsync covers only offsets the application explicitly stored, so the final
        // commit must still run: skipping it would lose ALL stored offsets. Draining is
        // still skipped (a pull would prove the in-doubt record).
        await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_InDoubtRecordUnderManualCommitWithAutoStore_SkipsFinalCommit()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerCommitConfiguration>();
        ((IConsumerCommitConfiguration)consumer).OffsetCommitMode.Returns(OffsetCommitMode.Manual);
        ((IConsumerCommitConfiguration)consumer).EnableAutoOffsetStore.Returns(true);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new BlockingProcessConsumerService(consumer, ["orders"]);

        await service.StartAsync(CancellationToken.None);
        await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        // Manual mode with auto offset storage stages delivered records, so the final commit
        // would vouch for the in-doubt record (verified against a real broker) — skip it.
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_ProcessAsyncCancelledMidRecord_SkipsDrainAndFinalCommit()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new BlockingProcessConsumerService(consumer, ["orders"]);

        await service.StartAsync(CancellationToken.None);
        await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        // Shutdown interrupted the record mid-ProcessAsync: per delivery semantics a record
        // whose processing threw must not be committed, so drain and the vouching commit are
        // both skipped and the record is redelivered on restart. (Proven offsets still commit
        // via the consumer's close path during disposal.)
        await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_SkipsDrainForInDoubtRecord_LogsAtInformation()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));
        var logger = new CapturingLogger();

        var service = new BlockingProcessConsumerService(consumer, ["orders"], logger);

        await service.StartAsync(CancellationToken.None);
        await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        // Skipping the drain is the designed safe path: the record is redelivered on restart.
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Information && m.Message.StartsWith("Skipping shutdown drain", StringComparison.Ordinal))).IsEqualTo(1);
        await Assert.That(logger.Messages.Count(m =>
            m.Level == LogLevel.Warning && m.Message.StartsWith("Skipping shutdown drain", StringComparison.Ordinal))).IsEqualTo(0);
    }

    [Test]
    public async Task StopAsync_StopWaitExpiresWhileHandlerRuns_SkipsDrainAndFinalCommit()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new UncooperativeProcessConsumerService(consumer, ["orders"]);
        try
        {
            await service.StartAsync(CancellationToken.None);
            await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // The host's stop budget is already spent: the base stop returns while the handler
            // still runs, so offset 42 is unfinished and nothing may vouch for it.
            await service.StopAsync(new CancellationToken(canceled: true));

            await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();
            await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            await consumer.DidNotReceive().CommitAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            service.ReleaseProcessing.TrySetResult();
            await service.DisposeAsync();
        }
    }

    [Test]
    public async Task StopAsync_StopWaitExpiresUnderStrictManualMode_StillCommitsStoredOffsets()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<IKafkaConsumer<string, string>, IConsumerCommitConfiguration>();
        ((IConsumerCommitConfiguration)consumer).OffsetCommitMode.Returns(OffsetCommitMode.Manual);
        ((IConsumerCommitConfiguration)consumer).EnableAutoOffsetStore.Returns(false);
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new UncooperativeProcessConsumerService(consumer, ["orders"]);
        try
        {
            await service.StartAsync(CancellationToken.None);
            await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await service.StopAsync(new CancellationToken(canceled: true));

            // Strict manual mode commits only explicitly stored offsets, which never include the
            // unfinished record, and has no close-path fallback: the commit must still run.
            await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
            await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
        }
        finally
        {
            service.ReleaseProcessing.TrySetResult();
            await service.DisposeAsync();
        }
    }

    [Test]
    public async Task DisposeAsync_HandlerStillRunning_WaitsForLoopBeforeDisposingConsumer()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new UncooperativeProcessConsumerService(consumer, ["orders"]);
        bool consumerDisposedWhileHandlerRan = false;
        consumer.DisposeAsync().Returns(_ =>
        {
            consumerDisposedWhileHandlerRan = !service.ReleaseProcessing.Task.IsCompleted;
            return ValueTask.CompletedTask;
        });

        await service.StartAsync(CancellationToken.None);
        await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await service.StopAsync(new CancellationToken(canceled: true));

        Task disposal = service.DisposeAsync().AsTask();
        await Assert.That(disposal.IsCompleted).IsFalse();

        service.ReleaseProcessing.TrySetResult();
        await disposal.WaitAsync(TimeSpan.FromSeconds(30));

        await consumer.Received(1).DisposeAsync();
        await Assert.That(consumerDisposedWhileHandlerRan).IsFalse();
        await Assert.That(service.ExecuteTask!.IsCompleted).IsTrue();
    }

    [Test]
    public async Task DisposeAsync_HandlerOutlivesShutdownTimeout_StillDisposesConsumer()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => YieldOneThenWait(
                CreateResult("orders", partition: 1, offset: 42),
                callInfo.ArgAt<CancellationToken>(0)));

        var service = new UncooperativeProcessConsumerService(
            consumer, ["orders"], new KafkaConsumerServiceOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(50) });
        try
        {
            await service.StartAsync(CancellationToken.None);
            await service.ProcessingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await service.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

            await consumer.Received(1).DisposeAsync();
        }
        finally
        {
            service.ReleaseProcessing.TrySetResult();
        }
    }

    /// <summary>A handler that ignores cancellation until the test releases it.</summary>
    private sealed class UncooperativeProcessConsumerService : TestableKafkaConsumerService
    {
        public TaskCompletionSource ProcessingStarted
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseProcessing
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UncooperativeProcessConsumerService(
            IKafkaConsumer<string, string> consumer, string[] topics, KafkaConsumerServiceOptions? options = null)
            : base(consumer, topics, options)
        {
        }

        protected override async ValueTask ProcessAsync(
            ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            ProcessingStarted.TrySetResult();
            await ReleaseProcessing.Task;
        }
    }

    private sealed class BlockingProcessConsumerService : TestableKafkaConsumerService
    {
        public TaskCompletionSource ProcessingStarted
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingProcessConsumerService(
            IKafkaConsumer<string, string> consumer, string[] topics, ILogger? logger = null)
            : base(consumer, topics, logger: logger)
        {
        }

        protected override async ValueTask ProcessAsync(
            ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            ProcessingStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [Test]
    public async Task Constructor_DeadLetterPolicyWithoutOptions_Throws()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        IDeadLetterPolicy<string, string> policy = Substitute.For<IDeadLetterPolicy<string, string>>();

        await Assert.That(() => new FailingConsumerService(
            consumer, ["orders"], deadLetterPolicy: policy)).Throws<ArgumentException>();
    }

    #endregion

    #region StopAsync

    [Test]
    public async Task StopAsync_CommitsOffsets()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        var options = new KafkaConsumerServiceOptions
        {
            DrainOnShutdown = false
        };
        var service = new TestConsumerService(consumer, ["topic-a"], options);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_CommitFails_DoesNotThrow()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));
        consumer.CommitAsync(Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("Commit failed"));

        // DrainOnShutdown = false: this test is about commit failure, not drain behavior
        var options = new KafkaConsumerServiceOptions { DrainOnShutdown = false };
        var service = new TestConsumerService(consumer, ["topic-a"], options);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);

        // StopAsync should not throw even if commit fails
        Func<Task> act = async () => await service.StopAsync(CancellationToken.None);

        await Assert.That(act).ThrowsNothing();
    }

    #endregion

    #region Graceful Shutdown

    [Test]
    public async Task StopAsync_DrainOnShutdownTrue_DrainsBufferedMessages()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        // Set up ConsumeOneAsync to return one message then null (buffer empty)
        int callCount = 0;
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                int count = Interlocked.Increment(ref callCount);
                if (count <= 2)
                {
                    return new ValueTask<ConsumeResult<string, string>?>(
                        new ConsumeResult<string, string>(
                            topic: "topic-a",
                            partition: 0,
                            offset: count - 1,
                            keyData: default,
                            isKeyNull: true,
                            valueData: default,
                            isValueNull: true,
                            headers: null,
                            timestampMs: 0,
                            timestampType: TimestampType.NotAvailable,
                            leaderEpoch: null,
                            keyDeserializer: null,
                            valueDeserializer: null));
                }

                return new ValueTask<ConsumeResult<string, string>?>((ConsumeResult<string, string>?)null);
            });

        var options = new KafkaConsumerServiceOptions
        {
            DrainOnShutdown = true,
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        };
        var service = new TestConsumerService(consumer, ["topic-a"], options);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        // The drain should have processed 2 messages via ConsumeOneAsync
        await Assert.That(service.ProcessedMessages).Count().IsEqualTo(2);
    }

    [Test]
    public async Task StopAsync_DrainOnShutdownTrue_StopsFetchingBeforeItEndsTheConsumeLoopAndDrains()
    {
        var events = new ConcurrentQueue<string>();
        var consumer = new RebalanceTestConsumer
        {
            Register = _ => Substitute.For<IDisposable>(),
            FetchingStopped = () => events.Enqueue("stop-fetching")
        };
        consumer.Inner.ConsumeAsync(Arg.Any<CancellationToken>()).Returns(callInfo =>
        {
            CancellationToken token = callInfo.ArgAt<CancellationToken>(0);
            token.Register(() => events.Enqueue("loop-cancelled"));
            return WaitForCancellation(token);
        });
        consumer.Inner.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            events.Enqueue("drain");
            return new ValueTask<ConsumeResult<string, string>?>((ConsumeResult<string, string>?)null);
        });
        var service = new TestConsumerService(consumer, ["topic-a"]);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer.Inner);
        await service.StopAsync(CancellationToken.None);

        string[] order = [.. events];
        await Assert.That(order[0]).IsEqualTo("stop-fetching");
        await Assert.That(order[^2]).IsEqualTo("stop-fetching");
        await Assert.That(order[^1]).IsEqualTo("drain");
    }

    [Test]
    public async Task StopAsync_DrainOnShutdownFalse_SkipsDrain()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        var options = new KafkaConsumerServiceOptions
        {
            DrainOnShutdown = false,
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        };
        var service = new TestConsumerService(consumer, ["topic-a"], options);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        // ConsumeOneAsync should never be called when drain is disabled
        await consumer.DidNotReceive().ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_DrainOnShutdown_CommitsOffsetsAfterDrain()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        // Buffer returns null immediately (no buffered messages)
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ConsumeResult<string, string>?>((ConsumeResult<string, string>?)null));

        var options = new KafkaConsumerServiceOptions
        {
            DrainOnShutdown = true,
            ShutdownTimeout = TimeSpan.FromSeconds(5)
        };
        var service = new TestConsumerService(consumer, ["topic-a"], options);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        // CommitAsync should be called once (the final commit after drain)
        await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task StopAsync_DrainTimeoutElapsed_CompletesAndCommits()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));

        // ConsumeOneAsync keeps returning messages indefinitely (buffer never empties)
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                callInfo.ArgAt<CancellationToken>(1).ThrowIfCancellationRequested();
                return new ValueTask<ConsumeResult<string, string>?>(
                    new ConsumeResult<string, string>(
                        topic: "topic-a",
                        partition: 0,
                        offset: 0,
                        keyData: default,
                        isKeyNull: true,
                        valueData: default,
                        isValueNull: true,
                        headers: null,
                        timestampMs: 0,
                        timestampType: TimestampType.NotAvailable,
                        leaderEpoch: null,
                        keyDeserializer: null,
                        valueDeserializer: null));
            });

        var options = new KafkaConsumerServiceOptions
        {
            DrainOnShutdown = true,
            // Use 100ms to avoid spinning CPU for a full second
            ShutdownTimeout = TimeSpan.FromMilliseconds(100)
        };
        var service = new TestConsumerService(consumer, ["topic-a"], options);

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);

        // StopAsync should complete within a reasonable time despite infinite messages
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task stopTask = service.StopAsync(CancellationToken.None);
        Task completedTask = await Task.WhenAny(stopTask, Task.Delay(Timeout.Infinite, timeoutCts.Token));

        await Assert.That(completedTask).IsEqualTo(stopTask);

        // Observe any exceptions from stopTask to prevent unobserved task exception
        await stopTask;

        // CommitAsync should still be called after drain times out
        await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task KafkaConsumerServiceOptions_DefaultValues()
    {
        var options = new KafkaConsumerServiceOptions();

        await Assert.That(options.ShutdownTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(options.DrainOnShutdown).IsTrue();
        await Assert.That(options.PollRetryBackoff).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(options.MaxPollRetryBackoff).IsEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task KafkaConsumerServiceOptions_CustomValues()
    {
        var options = new KafkaConsumerServiceOptions
        {
            ShutdownTimeout = TimeSpan.FromSeconds(10),
            DrainOnShutdown = false
        };

        await Assert.That(options.ShutdownTimeout).IsEqualTo(TimeSpan.FromSeconds(10));
        await Assert.That(options.DrainOnShutdown).IsFalse();
    }

    [Test]
    [Arguments(0L)]
    [Arguments(-1L)] // Timeout.InfiniteTimeSpan
    [Arguments(30_000L)]
    [Arguments(uint.MaxValue - 1L)]
    public async Task StopAsync_ValidShutdownTimeout_CommitsOffsets(long milliseconds)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        consumer.ConsumeAsync(Arg.Any<CancellationToken>())
            .Returns(callInfo => WaitForCancellation(callInfo.ArgAt<CancellationToken>(0)));
        consumer.ConsumeOneAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ConsumeResult<string, string>?>((ConsumeResult<string, string>?)null));

        await using var service = new TestConsumerService(
            consumer,
            ["topic-a"],
            new KafkaConsumerServiceOptions { ShutdownTimeout = TimeSpan.FromMilliseconds(milliseconds) });

        await service.StartAsync(CancellationToken.None);
        await WaitForSubscribeAsync(consumer);
        await service.StopAsync(CancellationToken.None);

        await consumer.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(-1L)] // One tick below zero, not Timeout.InfiniteTimeSpan
    [Arguments(-30 * TimeSpan.TicksPerSecond)]
    [Arguments(uint.MaxValue * TimeSpan.TicksPerMillisecond)]
    [Arguments(60 * TimeSpan.TicksPerDay)]
    [Arguments(long.MinValue)]
    [Arguments(long.MaxValue)]
    public async Task Constructor_InvalidShutdownTimeout_Throws(long ticks)
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();

        ArgumentOutOfRangeException? exception = await Assert.That(() => new TestConsumerService(
                consumer,
                ["topic-a"],
                new KafkaConsumerServiceOptions { ShutdownTimeout = TimeSpan.FromTicks(ticks) }))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(exception!.ParamName).Contains(nameof(KafkaConsumerServiceOptions.ShutdownTimeout));
    }

    #endregion

    #region Disposal

    [Test]
    public async Task DisposeAsync_AwaitsConsumerDisposal()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        var disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        consumer.DisposeAsync().Returns(_ => new ValueTask(disposal.Task));
        var service = new TestConsumerService(consumer, ["topic-a"]);

        Task disposeTask = service.DisposeAsync().AsTask();
        await Task.Yield();

        await Assert.That(disposeTask.IsCompleted).IsFalse();

        disposal.SetResult();
        await disposeTask;

        await consumer.Received(1).DisposeAsync();
    }

    [Test]
    public async Task Dispose_InvokesConsumerDisposal()
    {
        IKafkaConsumer<string, string> consumer = CreateConsumerSubstitute();
        var service = new TestConsumerService(consumer, ["topic-a"]);

        service.Dispose();

        await consumer.Received(1).DisposeAsync();
    }

    #endregion

    #region Helpers

    /// <summary>
    /// Polls until Subscribe() has been called on the mock consumer, indicating
    /// that ExecuteAsync has started. Uses deterministic synchronization instead
    /// of a fixed Task.Delay.
    /// </summary>
    private static async Task WaitForSubscribeAsync(IKafkaConsumer<string, string> consumer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                consumer.Received(1).Subscribe(Arg.Any<string[]>());
                return;
            }
            catch (NSubstitute.Exceptions.ReceivedCallsException)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        throw new TimeoutException("ExecuteAsync did not call Subscribe() within timeout");
    }

    private static async Task WaitForPauseAsync(IConsumerPartitions partitions)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                partitions.Received(1).Pause(Arg.Any<TopicPartition[]>());
                return;
            }
            catch (NSubstitute.Exceptions.ReceivedCallsException)
            {
                await Task.Delay(10, timeout.Token);
            }
        }

        throw new TimeoutException("Retry topic partition was not paused within timeout");
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> WaitForCancellation(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected - service is stopping
        }

        yield break;
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> CreateResults(
        params (string Topic, int Partition, long Offset)[] items)
    {
        foreach ((string topic, int partition, long offset) in items)
        {
            yield return CreateResult(topic, partition, offset);
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> CreateResults(
        params ConsumeResult<string, string>[] items)
    {
        foreach (ConsumeResult<string, string> item in items)
        {
            yield return item;
        }

        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<ConsumeResult<string, string>> CreateResultsAndSignal(
        TaskCompletionSource completion,
        params ConsumeResult<string, string>[] items)
    {
        foreach (ConsumeResult<string, string> item in items)
        {
            yield return item;
        }

        completion.TrySetResult();
        await Task.CompletedTask;
    }

    private static Task DelayUntilDueAsync(
        DateTimeOffset dueAt,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(Dekaf.Extensions.Hosting.KafkaConsumerService<string, string>).GetMethod(
            "DelayUntilDueAsync",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("DelayUntilDueAsync method not found.");

        return (Task)method.Invoke(null, [dueAt, cancellationToken])!;
    }

    private static ValueTask ProcessWithRetriesAsync(
        TestableKafkaConsumerService service,
        ConsumeResult<string, string> result,
        CancellationToken cancellationToken)
    {
        MethodInfo method = typeof(Dekaf.Extensions.Hosting.KafkaConsumerService<string, string>).GetMethod(
            "ProcessWithRetriesAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ProcessWithRetriesAsync method not found.");

        return (ValueTask)method.Invoke(service, [result, cancellationToken])!;
    }

    private static IKafkaConsumer<string, string> CreateConsumerSubstitute()
    {
        IKafkaConsumer<string, string> consumer = Substitute.For<
            IKafkaConsumer<string, string>,
            IConsumerOffsetStoreTimingConfiguration>();
        var configuration = (IConsumerOffsetStoreTimingConfiguration)consumer;
        configuration.OffsetCommitMode.Returns(OffsetCommitMode.Auto);
        configuration.EnableAutoOffsetStore.Returns(true);
        configuration.HasConsumerGroup.Returns(true);
        configuration.StoresOffsetsOnDelivery.Returns(false);
        // The service judges a consumer it cannot ask about record ownership by its assignment.
        consumer.Assignment.Returns(EveryPartition.Instance);
        return consumer;
    }

    /// <summary>An assignment that holds every partition the test's records come from.</summary>
    private sealed class EveryPartition : IReadOnlySet<TopicPartition>
    {
        public static readonly EveryPartition Instance = new();

        public int Count => 0;
        public bool Contains(TopicPartition item)
        {
            return true;
        }
        public bool IsProperSubsetOf(IEnumerable<TopicPartition> other)
        {
            return false;
        }
        public bool IsProperSupersetOf(IEnumerable<TopicPartition> other)
        {
            return true;
        }
        public bool IsSubsetOf(IEnumerable<TopicPartition> other)
        {
            return false;
        }
        public bool IsSupersetOf(IEnumerable<TopicPartition> other)
        {
            return true;
        }
        public bool Overlaps(IEnumerable<TopicPartition> other)
        {
            return other.Any();
        }
        public bool SetEquals(IEnumerable<TopicPartition> other)
        {
            return false;
        }
        public IEnumerator<TopicPartition> GetEnumerator()
        {
            return Enumerable.Empty<TopicPartition>().GetEnumerator();
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }
    }

    private static void ConfigureStrictManualOffsetStore(IKafkaConsumer<string, string> consumer)
    {
        var configuration = (IConsumerOffsetStoreTimingConfiguration)consumer;
        configuration.OffsetCommitMode.Returns(OffsetCommitMode.Manual);
        configuration.EnableAutoOffsetStore.Returns(false);
    }

    private static async Task AssertHiddenOffsetTimingRejectedAsync(
        IKafkaConsumer<string, string> consumer)
    {
        var service = new TestConsumerService(consumer, ["orders"]);

        InvalidOperationException? caught = null;
        try
        {
            await service.StartAsync(CancellationToken.None);
            await service.ExecuteTask!;
        }
        catch (InvalidOperationException ex)
        {
            caught = ex;
        }

        await Assert.That(caught).IsNotNull();
        await Assert.That(caught!.Message).Contains(nameof(IConsumerOffsetStoreTimingConfiguration));
        await consumer.DidNotReceive().InitializeAsync(Arg.Any<CancellationToken>());
    }

    private static void SetDlqProducer(
        TestableKafkaConsumerService service,
        IKafkaProducer<byte[]?, byte[]?> producer)
    {
        FieldInfo field = typeof(Dekaf.Extensions.Hosting.KafkaConsumerService<string, string>).GetField(
            "_dlqProducer",
            BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_dlqProducer field not found.");

        field.SetValue(service, producer);
    }

    private static ConsumeResult<string, string> CreateResult(
        string topic,
        int partition = 0,
        long offset = 0,
        IReadOnlyList<Header>? headers = null)
    {
        return new ConsumeResult<string, string>(
            topic: topic,
            partition: partition,
            offset: offset,
            keyData: default,
            isKeyNull: true,
            valueData: default,
            isValueNull: true,
            headers: headers,
            timestampMs: 0,
            timestampType: TimestampType.NotAvailable,
            leaderEpoch: null,
            keyDeserializer: null,
            valueDeserializer: null);
    }

    private sealed class TestConsumerService : TestableKafkaConsumerService
    {
        public List<ConsumeResult<string, string>> ProcessedMessages
        {
            get;
        } = [];

        public TestConsumerService(
            IKafkaConsumer<string, string> consumer,
            string[] topics,
            KafkaConsumerServiceOptions? options = null,
            DeadLetterOptions? deadLetterOptions = null,
            ILogger? logger = null)
            : base(consumer, topics, options, deadLetterOptions, logger: logger)
        {
        }

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            ProcessedMessages.Add(result);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailingConsumerService : TestableKafkaConsumerService
    {
        private readonly MessageFailureDisposition? _failureDisposition;

        public List<Exception> Errors
        {
            get;
        } = [];
        public List<MessageFailureContext<string, string>> FailureContexts
        {
            get;
        } = [];

        public List<(Exception Exception, ConsumeResult<string, string> Result)> RetryTopicRoutingFailures
        {
            get;
        } = [];
        public List<(Exception Exception, ConsumeResult<string, string> Result)> DeadLetterRoutingFailures
        {
            get;
        } = [];

        public FailingConsumerService(
            IKafkaConsumer<string, string> consumer,
            string[] topics,
            DeadLetterOptions? deadLetterOptions = null,
            IRetryPolicy? retryPolicy = null,
            IDeadLetterPolicy<string, string>? deadLetterPolicy = null,
            KafkaConsumerServiceOptions? serviceOptions = null,
            MessageFailureDisposition? failureDisposition = null)
            : base(consumer, topics, options: serviceOptions, deadLetterOptions: deadLetterOptions,
                retryPolicy: retryPolicy, deadLetterPolicy: deadLetterPolicy)
        {
            _failureDisposition = failureDisposition;
        }

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException("Processing failed");
        }

        protected override ValueTask OnErrorAsync(Exception exception, ConsumeResult<string, string>? result, CancellationToken cancellationToken)
        {
            Errors.Add(exception);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask OnRetryTopicRoutingFailedAsync(
            Exception exception, ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            RetryTopicRoutingFailures.Add((exception, result));
            return ValueTask.CompletedTask;
        }

        protected override ValueTask OnDeadLetterRoutingFailedAsync(
            Exception exception, ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            DeadLetterRoutingFailures.Add((exception, result));
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
            MessageFailureContext<string, string> context,
            CancellationToken cancellationToken)
        {
            FailureContexts.Add(context);
            return _failureDisposition is { } disposition
                ? new ValueTask<MessageFailureDisposition>(disposition)
                : base.GetFailureDispositionAsync(context, cancellationToken);
        }
    }

    private abstract class TestableKafkaConsumerService : Dekaf.Extensions.Hosting.KafkaConsumerService<string, string>
    {
        private readonly string[] _topics;

        protected TestableKafkaConsumerService(
            IKafkaConsumer<string, string> consumer,
            string[] topics,
            KafkaConsumerServiceOptions? options = null,
            DeadLetterOptions? deadLetterOptions = null,
            IRetryPolicy? retryPolicy = null,
            IDeadLetterPolicy<string, string>? deadLetterPolicy = null,
            ILogger? logger = null)
            : base(consumer, logger ?? NullLogger.Instance, deadLetterOptions, retryPolicy, options, deadLetterPolicy)
        {
            _topics = topics;
        }

        protected override IEnumerable<string> Topics => _topics;
    }

    #endregion
}
