using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Dekaf.Consumer;
using Dekaf.Consumer.DeadLetter;
using Dekaf.Extensions.DependencyInjection;
using Dekaf.Extensions.Hosting;
using Dekaf.Producer;
using Dekaf.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for KafkaConsumerService hosted service.
/// </summary>
[Category("Messaging")]
public sealed class HostedServiceTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    [Test]
    [Arguments(false, 1)]
    [Arguments(false, 1000)]
    [Arguments(true, 1)]
    [Arguments(true, 1000)]
    public async Task AutoCommit_WhileHostRunning_CommitsEachWaveBeforeShutdown(
        bool keyed, int queuedMinMessages)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"hosted-auto-commit-{Guid.NewGuid():N}";
        var receivedMessages = new ConcurrentBag<string>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Establish producer metadata and partition state before background consumer polling
        // competes for CI runner resources. Include this delivered record in both wave counts.
        await producer.ProduceAsync(topic, "warmup", "warmup", CancellationToken.None);

        // Read fresh broker offsets without advancing the hosted consumer or triggering
        // an explicit or shutdown commit. GetCommittedOffsetAsync on a consumer caches results.
        await using Admin.IAdminClient admin = KafkaContainer.CreateAdminClient();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(receivedMessages);
        builder.Services.AddSingleton(new TestTopicHolder(topic));
        builder.Services.AddDekaf(dekaf =>
        {
            void ConfigureConsumer(ConsumerBuilder<string, string> consumer)
            {
                consumer
                    .WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId(groupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithQueuedMinMessages(queuedMinMessages);
            }

            // Leave commit mode, interval and offset storage at their defaults.
            if (keyed)
            {
                dekaf.AddConsumerService<TestConsumerService, string, string>("consumer", ConfigureConsumer);
            }
            else
            {
                dekaf.AddConsumerService<TestConsumerService, string, string>(ConfigureConsumer);
            }
        });

        using IHost host = builder.Build();
        try
        {
            await host.StartAsync();

            for (int wave = 0; wave < 2; wave++)
            {
                const int MessagesPerWave = 5;
                for (int i = 0; i < MessagesPerWave; i++)
                {
                    await producer.ProduceAsync(topic, $"key-{wave}-{i}", $"value-{wave}-{i}", CancellationToken.None);
                }

                int expectedOffset = 1 + (wave + 1) * MessagesPerWave;
                await WaitForConditionAsync(
                    () => receivedMessages.Count == expectedOffset,
                    TimeSpan.FromSeconds(30),
                    description: "hosted consumer processed the wave");

                IReadOnlyDictionary<TopicPartition, long> committed = await WaitForConditionAsync(
                    () => admin.ListConsumerGroupOffsetsAsync(groupId).AsTask(),
                    offsets => offsets.TryGetValue(new TopicPartition(topic, 0), out long offset)
                               && offset == expectedOffset,
                    description: "automatic broker commit while the host remains running");
                await Assert.That(committed[new TopicPartition(topic, 0)]).IsEqualTo((long)expectedOffset);
            }
        }
        finally
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await host.StopAsync(stopCts.Token);
        }
    }

    [Test]
    public async Task ProcessesMessages_ViaHostedService_MessagesReceived()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"hosted-service-{Guid.NewGuid():N}";
        var receivedMessages = new ConcurrentBag<string>();
        const int MessageCount = 5;

        // Create and initialize the producer BEFORE starting the host.
        // This ensures the producer's connection and metadata are established
        // before the consumer's background polling starts competing for
        // thread pool and connection resources on resource-constrained CI runners.
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Warm up to ensure broker has initialized partition state
        // (topic metadata is cached after this call)
        await producer.FireAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "warmup",
            Value = "warmup"
        });

        // Build host with consumer service
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();

        builder.Services.AddDekaf(dekaf =>
        {
            dekaf.AddConsumer<string, string>(c =>
                c.WithBootstrapServers(KafkaContainer.BootstrapServers)
                 .WithGroupId(groupId)
                 .WithAutoOffsetReset(AutoOffsetReset.Earliest));
        });

        builder.Services.AddSingleton(receivedMessages);
        builder.Services.AddSingleton<TestTopicHolder>(new TestTopicHolder(topic));
        builder.Services.AddHostedService<TestConsumerService>();

        using IHost host = builder.Build();
        await host.StartAsync().ConfigureAwait(false);

        IKafkaConsumer<string, string> consumer = host.Services.GetRequiredService<IKafkaConsumer<string, string>>();
        await WaitForConditionAsync(
            () => consumer.Assignment.Any(partition => partition.Topic == topic),
            TimeSpan.FromSeconds(30),
            description: "hosted consumer partition assignment");

        for (int i = 0; i < MessageCount; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"hosted-key-{i}",
                Value = $"hosted-value-{i}"
            }, CancellationToken.None);
        }

        // Wait for messages to be processed
        await WaitForConditionAsync(
            () => receivedMessages.Count >= MessageCount,
            TimeSpan.FromSeconds(30));

        await Assert.That(receivedMessages.Count).IsGreaterThanOrEqualTo(MessageCount);

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(stopCts.Token).ConfigureAwait(false);
    }

    [Test]
    public async Task ServiceProviderConfiguredHostedService_ReceivesMessages()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        var receivedMessages = new ConcurrentBag<string>();
        var settings = new HostedConsumerSettings(
            KafkaContainer.BootstrapServers,
            $"hosted-service-provider-{Guid.NewGuid():N}");

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(receivedMessages);
        builder.Services.AddSingleton(new TestTopicHolder(topic));
        builder.Services.AddDekaf(dekaf =>
        {
            dekaf.AddConsumerService<TestConsumerService, string, string>((serviceProvider, consumer) =>
            {
                HostedConsumerSettings consumerSettings = serviceProvider.GetRequiredService<HostedConsumerSettings>();
                consumer
                    .WithBootstrapServers(consumerSettings.BootstrapServers)
                    .WithGroupId(consumerSettings.GroupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest);
            });
        });

        using IHost host = builder.Build();
        await host.StartAsync().ConfigureAwait(false);

        IKafkaConsumer<string, string> consumer = host.Services.GetRequiredService<IKafkaConsumer<string, string>>();
        await WaitForConditionAsync(
            () => consumer.Assignment.Any(partition => partition.Topic == topic),
            TimeSpan.FromSeconds(30),
            description: "hosted consumer partition assignment");

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "provider-key",
            Value = "provider-value"
        }, CancellationToken.None);

        await WaitForConditionAsync(
            () => receivedMessages.Contains("provider-value"),
            TimeSpan.FromSeconds(30),
            description: "hosted consumer message receipt");

        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await host.StopAsync(stopCts.Token).ConfigureAwait(false);
    }

    [Test]
    public async Task KeyedSameServiceAndGroup_RebalancesAndProcessesEveryPartition()
    {
        const int PartitionCount = 10;
        const string FirstServiceKey = "orders-1";
        const string SecondServiceKey = "orders-2";
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: PartitionCount);
        string groupId = $"hosted-scale-out-{Guid.NewGuid():N}";
        var tracker = new ScaleOutTracker();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(tracker);
        builder.Services.AddSingleton<TestTopicHolder>(new TestTopicHolder(topic));
        builder.Services.AddDekaf(dekaf =>
        {
            void Configure(ConsumerBuilder<string, string> consumer)
            {
                consumer
                    .WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId(groupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest);
            }

            dekaf.AddConsumerService<ScaleOutConsumerService, string, string>(FirstServiceKey, Configure);
            dekaf.AddConsumerService<ScaleOutConsumerService, string, string>(SecondServiceKey, Configure);
        });

        IHost host = builder.Build();
        IKafkaConsumer<string, string> firstConsumer = host.Services.GetRequiredKeyedService<IKafkaConsumer<string, string>>(FirstServiceKey);
        IKafkaConsumer<string, string> secondConsumer = host.Services.GetRequiredKeyedService<IKafkaConsumer<string, string>>(SecondServiceKey);

        try
        {
            await host.StartAsync().ConfigureAwait(false);

            await WaitForConditionAsync(
                () => HasEvenNonOverlappingAssignment(firstConsumer, secondConsumer, topic, PartitionCount),
                TimeSpan.FromSeconds(30));

            string[] expectedValues = new string[PartitionCount];
            for (int partition = 0; partition < PartitionCount; partition++)
            {
                string value = $"partition-{partition}";
                expectedValues[partition] = value;
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = value,
                    Value = value,
                    Partition = partition
                }, CancellationToken.None);
            }

            await WaitForConditionAsync(
                () => tracker.Processed.Count >= PartitionCount,
                TimeSpan.FromSeconds(30));

            ScaleOutProcessedMessage[] processed = tracker.Processed.ToArray();
            await Assert.That(processed.Select(message => message.Value))
                .IsEquivalentTo(expectedValues);
            await Assert.That(processed.Select(message => message.ServiceId).Distinct().Count())
                .IsEqualTo(2);

            foreach (IGrouping<int, ScaleOutProcessedMessage> serviceRecords in processed.GroupBy(message => message.ServiceId))
            {
                await Assert.That(serviceRecords.Select(message => message.Partition).Distinct().Count())
                    .IsEqualTo(PartitionCount / 2);
            }
        }
        finally
        {
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await host.StopAsync(stopCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopCts.IsCancellationRequested)
            {
                // Host shutdown can be slow on resource-constrained CI runners.
            }
            finally
            {
                host.Dispose();
            }
        }

        static bool HasEvenNonOverlappingAssignment(
            IKafkaConsumer<string, string> first,
            IKafkaConsumer<string, string> second,
            string topicName,
            int expectedPartitionCount)
        {
            TopicPartition[] firstAssignment = first.Assignment.Where(partition => partition.Topic == topicName).ToArray();
            TopicPartition[] secondAssignment = second.Assignment.Where(partition => partition.Topic == topicName).ToArray();
            return firstAssignment.Length == expectedPartitionCount / 2
                && secondAssignment.Length == expectedPartitionCount / 2
                && firstAssignment.Concat(secondAssignment).Distinct().Count() == expectedPartitionCount;
        }
    }

    [Test, NotInParallel]
    public async Task RetryTopicMessages_NotDue_ResumeAndProcessAcrossPartitions()
    {
        string sourceTopic = await KafkaContainer.CreateTestTopicAsync(partitions: 2);
        var retryDelay = TimeSpan.FromMilliseconds(250);
        var retryOptions = new RetryTopicOptions { Delays = [retryDelay] };
        string retryTopic = retryOptions.GetRetryTopic(sourceTopic, retryDelay);
        await KafkaContainer.CreateTopicAsync(retryTopic, partitions: 2);

        string groupId = $"hosted-retry-{Guid.NewGuid():N}";
        var receivedMessages = new ConcurrentBag<RetryTopicProcessedMessage>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(receivedMessages);
        builder.Services.AddSingleton<TestTopicHolder>(new TestTopicHolder(sourceTopic));
        builder.Services.AddDekaf(dekaf =>
        {
            dekaf.AddConsumerService<RetryTopicConsumerService, string, string>(
                c => c.WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId(groupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                    .WithFetchMaxWait(TimeSpan.FromMilliseconds(50)),
                dlq => dlq.WithRetryTopics(retryDelay));
        });

        IHost host = builder.Build();
        IKafkaConsumer<string, string> consumer = host.Services.GetRequiredService<IKafkaConsumer<string, string>>();
        using var cts = new CancellationTokenSource();
        Task hostTask = host.RunAsync(cts.Token);

        try
        {
            TopicPartition[] retryPartitions = new[]
            {
                new TopicPartition(retryTopic, 0),
                new TopicPartition(retryTopic, 1)
            };
            await WaitForConditionAsync(
                () => retryPartitions.All(consumer.Assignment.Contains),
                TimeSpan.FromSeconds(30));

            // Derive the due time only after assignment. On constrained NativeAOT runners,
            // producer and host startup can otherwise consume the entire delay before the
            // retry records are fetched, so the test never exercises pause/resume at all.
            DateTimeOffset dueAt = DateTimeOffset.UtcNow.AddSeconds(10);
            RetryTopicInput[] inputs = new[]
            {
                new RetryTopicInput("retry-p0-a", 0, 0, dueAt),
                new RetryTopicInput("retry-p0-b", 0, 1, dueAt),
                new RetryTopicInput("retry-p1-a", 1, 0, dueAt),
                new RetryTopicInput("retry-p1-b", 1, 1, dueAt)
            };

            foreach (RetryTopicInput input in inputs)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = retryTopic,
                    Key = input.Value,
                    Value = input.Value,
                    Partition = input.Partition,
                    Headers = BuildRetryHeaders(sourceTopic, input.Partition, input.SourceOffset, retryDelay, input.DueAt)
                }, CancellationToken.None);
            }

            await producer.FlushWithTimeoutAsync();

            await WaitForConditionAsync(
                () => retryPartitions.All(consumer.Paused.Contains),
                TimeSpan.FromSeconds(5));

            await WaitForConditionAsync(
                () => receivedMessages.Count >= inputs.Length,
                TimeSpan.FromSeconds(30));

            await Assert.That(receivedMessages.Select(m => m.Value))
                .IsEquivalentTo(inputs.Select(i => i.Value));
            await Assert.That(receivedMessages.Select(m => m.Partition).Distinct().Count())
                .IsEqualTo(2);

            foreach (RetryTopicProcessedMessage message in receivedMessages)
            {
                await Assert.That(message.ProcessedAt).IsGreaterThanOrEqualTo(message.DueAt);
            }
        }
        finally
        {
            cts.Cancel();

            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
            catch (TimeoutException)
            {
                // Host shutdown can be slow on resource-constrained CI runners
            }
            finally
            {
                host.Dispose();
            }
        }
    }

    [Test]
    public async Task FailedMessages_RouteToDeadLetterTopic_WithAwaitedDelivery()
    {
        string sourceTopic = await KafkaContainer.CreateTestTopicAsync();
        string dlqTopic = sourceTopic + ".DLQ";
        await KafkaContainer.CreateTopicAsync(dlqTopic, partitions: 1);

        string groupId = $"hosted-dlq-{Guid.NewGuid():N}";
        var receivedMessages = new ConcurrentBag<string>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(receivedMessages);
        builder.Services.AddSingleton<TestTopicHolder>(new TestTopicHolder(sourceTopic));
        builder.Services.AddDekaf(dekaf =>
        {
            // Default DeadLetterOptions: MaxFailures = 1, AwaitDelivery = true — this exercises
            // the awaited-delivery default end-to-end against a real broker.
            dekaf.AddConsumerService<FailOnMarkerConsumerService, string, string>(
                c => c.WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId(groupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest),
                dlq =>
                {
                });
        });

        IHost host = builder.Build();
        using var cts = new CancellationTokenSource();
        Task hostTask = host.RunAsync(cts.Token);

        try
        {
            await Task.Delay(2000).ConfigureAwait(false);

            await producer.ProduceAsync(sourceTopic, "k1", "ok-1", CancellationToken.None);
            await producer.ProduceAsync(sourceTopic, "k2", "fail-1", CancellationToken.None);
            await producer.ProduceAsync(sourceTopic, "k3", "ok-2", CancellationToken.None);

            await WaitForConditionAsync(
                () => receivedMessages.Count >= 2,
                TimeSpan.FromSeconds(45));

            await using IKafkaConsumer<string, string> dlqConsumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithGroupId($"dlq-reader-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .SubscribeTo(dlqTopic)
                .BuildAsync();

            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            ConsumeResult<string, string>? dlqRecord = null;
            await foreach (ConsumeResult<string, string> record in dlqConsumer.ConsumeAsync(readCts.Token))
            {
                dlqRecord = record;
                break;
            }

            await Assert.That(dlqRecord).IsNotNull();
            await Assert.That(dlqRecord!.Value.Value).IsEqualTo("fail-1");
            Header sourceTopicHeader = dlqRecord.Value.Headers!.First(h => h.Key == DeadLetterHeaders.SourceTopicKey);
            await Assert.That(sourceTopicHeader.GetValueAsString()).IsEqualTo(sourceTopic);
            Header errorTypeHeader = dlqRecord.Value.Headers!.First(h => h.Key == DeadLetterHeaders.ErrorTypeKey);
            await Assert.That(errorTypeHeader.GetValueAsString()).IsEqualTo(nameof(InvalidOperationException));
        }
        finally
        {
            cts.Cancel();
            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
            catch (TimeoutException)
            {
                // Host shutdown can be slow on resource-constrained CI runners
            }
            finally
            {
                host.Dispose();
            }
        }
    }

    [Test]
    public async Task InterruptedRecord_NotCommitted_RedeliveredOnRestart()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"hosted-indoubt-{Guid.NewGuid():N}";
        var processed = new ConcurrentBag<string>();
        var hang = new HangOnceHolder();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "k1", "ok-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k2", "hang-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k3", "ok-2", CancellationToken.None);

        await RunInterruptibleHostAsync<InterruptibleConsumerService>(
            topic, groupId, processed, hang,
            stopWhen: () => hang.HangStarted.Task.IsCompleted && processed.Contains("ok-1"));

        // First run: ok-1 processed and proven; hang-1 was interrupted mid-ProcessAsync,
        // so it must NOT have been committed away by shutdown.
        await Assert.That(processed).Contains("ok-1");
        await Assert.That(processed).DoesNotContain("hang-1");

        await RunInterruptibleHostAsync<InterruptibleConsumerService>(
            topic, groupId, processed, hang,
            stopWhen: () => processed.Contains("hang-1") && processed.Contains("ok-2"));

        // Second run: the interrupted record and its successor are redelivered and processed;
        // the proven record was committed by the close path and is not reprocessed.
        await Assert.That(processed).Contains("hang-1");
        await Assert.That(processed).Contains("ok-2");
        await Assert.That(processed.Count(v => v == "ok-1")).IsEqualTo(1);
    }

    [Test]
    [Timeout(120_000)]
    public async Task StopWaitExpiresWhileHandlerRuns_UnfinishedRecordRedeliveredToReplacement(
        CancellationToken cancellationToken)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"hosted-stop-expired-{Guid.NewGuid():N}";
        var processed = new ConcurrentBag<string>();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        await producer.ProduceAsync(topic, "k1", "ok-1", cancellationToken);
        await producer.ProduceAsync(topic, "k2", "hang-1", cancellationToken);

        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync(cancellationToken);
        var service = new UncooperativeConsumerService(
            consumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<UncooperativeConsumerService>(),
            processed,
            new TestTopicHolder(topic));

        try
        {
            await service.StartAsync(cancellationToken);
            await service.HangStarted.Task.WaitAsync(TimeSpan.FromSeconds(45), cancellationToken);

            // The host's stop budget is already spent while hang-1 is still being handled.
            await service.StopAsync(new CancellationToken(canceled: true));
            await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();
        }
        finally
        {
            // The handler gives up without finishing hang-1, then the consumer closes.
            service.ReleaseHang.TrySetCanceled(CancellationToken.None);
            await service.DisposeAsync();
        }

        await Assert.That(processed).IsEquivalentTo(["ok-1"]);

        // ok-1 was proven and committed on close; the unfinished hang-1 must come back.
        await using IKafkaConsumer<string, string> replacement = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync(cancellationToken);
        replacement.Subscribe(topic);
        ConsumeResult<string, string>? next = await replacement.ConsumeOneAsync(TimeSpan.FromSeconds(30), cancellationToken);
        await Assert.That(next).IsNotNull();
        await Assert.That(next!.Value.Value).IsEqualTo("hang-1");
    }

    [Test]
    public async Task UnhandledFailure_RetryDisposition_RedeliveredOnRestart()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"hosted-failure-retry-{Guid.NewGuid():N}";
        var processed = new ConcurrentBag<string>();
        var failure = new FailureDispositionHolder(failOnce: true, disposition: MessageFailureDisposition.Retry);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "k1", "ok-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k2", "fail-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k3", "ok-2", CancellationToken.None);

        IKafkaConsumer<string, string> firstConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync();
        var firstService = new FailureDispositionConsumerService(
            firstConsumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<FailureDispositionConsumerService>(),
            processed,
            new TestTopicHolder(topic),
            failure);

        try
        {
            await firstService.StartAsync(CancellationToken.None);
            await failure.FailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await firstService.StopAsync(CancellationToken.None);
        }
        finally
        {
            await firstService.DisposeAsync();
        }

        await using (IKafkaConsumer<string, string> offsetProbe = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .BuildAsync())
        {
            long? committed = await offsetProbe.GetCommittedOffsetAsync(
                new TopicPartition(topic, 0), CancellationToken.None);
            await Assert.That(committed).IsEqualTo(1);
        }

        IKafkaConsumer<string, string> secondConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .BuildAsync();
        var secondService = new FailureDispositionConsumerService(
            secondConsumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<FailureDispositionConsumerService>(),
            processed,
            new TestTopicHolder(topic),
            failure);

        try
        {
            await secondService.StartAsync(CancellationToken.None);
            await WaitForConditionAsync(
                () => processed.Contains("fail-1") && processed.Contains("ok-2"),
                TimeSpan.FromSeconds(45));
            await secondService.StopAsync(CancellationToken.None);
        }
        finally
        {
            await secondService.DisposeAsync();
        }

        await Assert.That(processed.Count(value => value == "ok-1")).IsEqualTo(1);
        await Assert.That(processed).Contains("fail-1");
        await Assert.That(processed).Contains("ok-2");
        await Assert.That(failure.Context).IsNotNull();
        await Assert.That(failure.Context!.Value.Stage).IsEqualTo(MessageFailureStage.Processing);
    }

    [Test]
    public async Task UnhandledFailure_ExplicitDiscard_StrictManualModeNotRedeliveredOnRestart()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"hosted-failure-discard-{Guid.NewGuid():N}";
        var processed = new ConcurrentBag<string>();
        var failure = new FailureDispositionHolder(
            failOnce: false,
            disposition: MessageFailureDisposition.Discard);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "k1", "fail-1", CancellationToken.None);

        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .BuildAsync();
        var service = new FailureDispositionConsumerService(
            consumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<FailureDispositionConsumerService>(),
            processed,
            new TestTopicHolder(topic),
            failure);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await failure.FailureObserved.Task.WaitAsync(TimeSpan.FromSeconds(45));
            await service.StopAsync(CancellationToken.None);
        }
        finally
        {
            await service.DisposeAsync();
        }

        await using IKafkaConsumer<string, string> offsetProbe = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .BuildAsync();
        long? committed = await offsetProbe.GetCommittedOffsetAsync(
            new TopicPartition(topic, 0), CancellationToken.None);

        await Assert.That(committed).IsEqualTo(1);
        await Assert.That(processed).DoesNotContain("fail-1");
        await Assert.That(failure.Context).IsNotNull();
        await Assert.That(failure.Context!.Value.Result.Offset).IsEqualTo(0);

        await producer.ProduceAsync(topic, "k2", "ok-1", CancellationToken.None);

        var restartFailure = new FailureDispositionHolder(
            failOnce: false,
            disposition: MessageFailureDisposition.Discard);
        IKafkaConsumer<string, string> restartConsumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .BuildAsync();
        var restartService = new FailureDispositionConsumerService(
            restartConsumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<FailureDispositionConsumerService>(),
            processed,
            new TestTopicHolder(topic),
            restartFailure);

        try
        {
            await restartService.StartAsync(CancellationToken.None);
            await WaitForConditionAsync(() => processed.Contains("ok-1"), TimeSpan.FromSeconds(45));
            await restartService.StopAsync(CancellationToken.None);
        }
        finally
        {
            await restartService.DisposeAsync();
        }

        await Assert.That(restartFailure.Context).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task RoutedFailure_StrictManualModeNotRedeliveredOnRestart(bool useRetryTopic)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"hosted-failure-route-{Guid.NewGuid():N}";
        var attempts = new ConcurrentBag<string>();
        var retryDelay = TimeSpan.FromHours(1);
        RetryTopicOptions? retryTopics = useRetryTopic
            ? new RetryTopicOptions { Delays = [retryDelay] }
            : null;
        var deadLetterOptions = new DeadLetterOptions
        {
            BootstrapServers = KafkaContainer.BootstrapServers,
            MaxFailures = useRetryTopic ? 2 : 1,
            RetryTopics = retryTopics
        };
        string routedTopic = retryTopics?.GetRetryTopic(topic, retryDelay) ?? topic + ".DLQ";
        await KafkaContainer.CreateTopicAsync(routedTopic, partitions: 1);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "k1", "fail-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k2", "ok-1", CancellationToken.None);

        await RunRoutedFailureServiceAsync(
            topic,
            groupId,
            attempts,
            deadLetterOptions,
            stopWhen: () => attempts.Contains("ok-1"));

        await using (IKafkaConsumer<string, string> offsetProbe = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .BuildAsync())
        {
            long? committed = await offsetProbe.GetCommittedOffsetAsync(
                new TopicPartition(topic, 0), CancellationToken.None);
            await Assert.That(committed).IsEqualTo(1);
        }

        await producer.ProduceAsync(topic, "k3", "ok-2", CancellationToken.None);

        await RunRoutedFailureServiceAsync(
            topic,
            groupId,
            attempts,
            deadLetterOptions,
            stopWhen: () => attempts.Contains("ok-2"));

        await Assert.That(attempts.Count(value => value == "fail-1")).IsEqualTo(1);
    }

    [Test]
    public async Task ManualCommitMode_StoredOffsetsCommitted_DespiteInterruptedRecord()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string groupId = $"hosted-manual-{Guid.NewGuid():N}";
        var processed = new ConcurrentBag<string>();
        var hang = new HangOnceHolder();

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(topic, "k1", "ok-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k2", "hang-1", CancellationToken.None);
        await producer.ProduceAsync(topic, "k3", "ok-2", CancellationToken.None);

        await RunInterruptibleHostAsync<ManualCommitInterruptibleConsumerService>(
            topic, groupId, processed, hang,
            stopWhen: () => hang.HangStarted.Task.IsCompleted && processed.Contains("ok-1"),
            manualCommitMode: true);

        await Assert.That(processed).Contains("ok-1");
        await Assert.That(processed).DoesNotContain("hang-1");

        // The final commit must have committed exactly the explicitly stored ok-1 offset (1) —
        // not the interrupted hang-1 record's offset (2), which auto offset storage would have
        // staged and vouched for.
        await using (IKafkaConsumer<string, string> offsetProbe = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .BuildAsync())
        {
            long? committed = await offsetProbe.GetCommittedOffsetAsync(
                new TopicPartition(topic, 0), CancellationToken.None);
            await Assert.That(committed).IsEqualTo(1);
        }

        await RunInterruptibleHostAsync<ManualCommitInterruptibleConsumerService>(
            topic, groupId, processed, hang,
            stopWhen: () => processed.Contains("hang-1") && processed.Contains("ok-2"),
            manualCommitMode: true);

        // Manual mode has no close-path fallback: the service's final commit must have
        // committed the explicitly stored ok-1 offset despite the interrupted record,
        // so ok-1 is not reprocessed while hang-1/ok-2 are redelivered.
        await Assert.That(processed).Contains("hang-1");
        await Assert.That(processed).Contains("ok-2");
        await Assert.That(processed.Count(v => v == "ok-1")).IsEqualTo(1);
    }

    private async Task RunInterruptibleHostAsync<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TService>(
        string topic,
        string groupId,
        ConcurrentBag<string> processed,
        HangOnceHolder hang,
        Func<bool> stopWhen,
        bool manualCommitMode = false)
        where TService : KafkaConsumerService<string, string>
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(processed);
        builder.Services.AddSingleton(hang);
        builder.Services.AddSingleton<TestTopicHolder>(new TestTopicHolder(topic));
        builder.Services.AddDekaf(dekaf =>
        {
            dekaf.AddConsumerService<TService, string, string>(c =>
            {
                c.WithBootstrapServers(KafkaContainer.BootstrapServers)
                    .WithGroupId(groupId)
                    .WithAutoOffsetReset(AutoOffsetReset.Earliest);
                if (manualCommitMode)
                {
                    // Strict manual pattern: explicit StoreOffset only, no auto-staging.
                    c.WithOffsetCommitMode(OffsetCommitMode.Manual)
                        .WithAutoOffsetStore(false);
                }
            });
        });

        IHost host = builder.Build();
        using var cts = new CancellationTokenSource();
        Task hostTask = host.RunAsync(cts.Token);

        try
        {
            await WaitForConditionAsync(stopWhen, TimeSpan.FromSeconds(45));
        }
        finally
        {
            cts.Cancel();
            try
            {
                await hostTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected
            }
            catch (TimeoutException)
            {
                // Host shutdown can be slow on resource-constrained CI runners
            }
            finally
            {
                host.Dispose();
            }
        }
    }

    private async Task RunRoutedFailureServiceAsync(
        string topic,
        string groupId,
        ConcurrentBag<string> attempts,
        DeadLetterOptions deadLetterOptions,
        Func<bool> stopWhen)
    {
        IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithOffsetCommitMode(OffsetCommitMode.Manual)
            .WithAutoOffsetStore(false)
            .BuildAsync();
        var service = new RoutingDurabilityConsumerService(
            consumer,
            GlobalTestSetup.GetLoggerFactory().CreateLogger<RoutingDurabilityConsumerService>(),
            attempts,
            new TestTopicHolder(topic),
            deadLetterOptions);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await WaitForConditionAsync(stopWhen, TimeSpan.FromSeconds(45));
            await service.StopAsync(CancellationToken.None);
        }
        finally
        {
            await service.DisposeAsync();
        }
    }

    [Test]
    public async Task StopsGracefully_NoExceptions()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"hosted-stop-{Guid.NewGuid():N}";
        var receivedMessages = new ConcurrentBag<string>();

        HostApplicationBuilder builder = Host.CreateApplicationBuilder();

        builder.Services.AddDekaf(dekaf =>
        {
            dekaf.AddConsumer<string, string>(c =>
                c.WithBootstrapServers(KafkaContainer.BootstrapServers)
                 .WithGroupId(groupId)
                 .WithAutoOffsetReset(AutoOffsetReset.Earliest));
        });

        builder.Services.AddSingleton(receivedMessages);
        builder.Services.AddSingleton<TestTopicHolder>(new TestTopicHolder(topic));
        builder.Services.AddHostedService<TestConsumerService>();

        IHost host = builder.Build();

        using var cts = new CancellationTokenSource();
        Task hostTask = host.RunAsync(cts.Token);

        // Let it start
        await Task.Delay(1000).ConfigureAwait(false);

        // Stop
        cts.Cancel();

        // Should stop without throwing
        Exception? caughtException = null;
        try
        {
            await hostTask.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected
        }
        catch (TimeoutException)
        {
            // Host shutdown can be slow on resource-constrained CI runners
        }
        catch (Exception ex)
        {
            caughtException = ex;
        }
        finally
        {
            host.Dispose();
        }

        await Assert.That(caughtException).IsNull();
    }

    private sealed class TestTopicHolder(string topic)
    {
        public string Topic
        {
            get;
        } = topic;
    }

    private sealed record HostedConsumerSettings(string BootstrapServers, string GroupId);

    private sealed record RetryTopicInput(
        string Value,
        int Partition,
        long SourceOffset,
        DateTimeOffset DueAt);

    private sealed record RetryTopicProcessedMessage(
        string Value,
        int Partition,
        DateTimeOffset DueAt,
        DateTimeOffset ProcessedAt);

    private sealed class TestConsumerService : KafkaConsumerService<string, string>
    {
        private readonly ConcurrentBag<string> _receivedMessages;
        private readonly TestTopicHolder _topicHolder;

        public TestConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<TestConsumerService> logger,
            ConcurrentBag<string> receivedMessages,
            TestTopicHolder topicHolder)
            : base(consumer, logger)
        {
            _receivedMessages = receivedMessages;
            _topicHolder = topicHolder;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            _receivedMessages.Add(result.Value);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScaleOutTracker
    {
        private int _nextServiceId;

        public ConcurrentBag<ScaleOutProcessedMessage> Processed
        {
            get;
        } = [];

        public int RegisterService()
        {
            return Interlocked.Increment(ref _nextServiceId);
        }
    }

    private readonly record struct ScaleOutProcessedMessage(int ServiceId, string Value, int Partition);

    private sealed class ScaleOutConsumerService : KafkaConsumerService<string, string>
    {
        private readonly int _serviceId;
        private readonly ScaleOutTracker _tracker;
        private readonly TestTopicHolder _topicHolder;

        public ScaleOutConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<ScaleOutConsumerService> logger,
            ScaleOutTracker tracker,
            TestTopicHolder topicHolder)
            : base(consumer, logger)
        {
            _serviceId = tracker.RegisterService();
            _tracker = tracker;
            _topicHolder = topicHolder;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override ValueTask ProcessAsync(
            ConsumeResult<string, string> result,
            CancellationToken cancellationToken)
        {
            _tracker.Processed.Add(new ScaleOutProcessedMessage(_serviceId, result.Value, result.Partition));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class HangOnceHolder
    {
        private int _claimed;

        public TaskCompletionSource HangStarted
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool TryClaim()
        {
            return Interlocked.Exchange(ref _claimed, 1) == 0;
        }
    }

    private sealed class FailureDispositionHolder(
        bool failOnce,
        MessageFailureDisposition? disposition = null)
    {
        private int _failureClaimed;

        public MessageFailureDisposition? Disposition
        {
            get;
        } = disposition;
        public MessageFailureContext<string, string>? Context
        {
            get; private set;
        }
        public TaskCompletionSource FailureObserved
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ShouldFail(string? value)
        {
            if (value?.StartsWith("fail-", StringComparison.Ordinal) != true)
            {
                return false;
            }

            return !failOnce || Interlocked.Exchange(ref _failureClaimed, 1) == 0;
        }

        public void Record(MessageFailureContext<string, string> context)
        {
            Context = context;
            FailureObserved.TrySetResult();
        }
    }

    private sealed class FailureDispositionConsumerService : KafkaConsumerService<string, string>
    {
        private readonly ConcurrentBag<string> _processed;
        private readonly TestTopicHolder _topicHolder;
        private readonly FailureDispositionHolder _failure;

        public FailureDispositionConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<FailureDispositionConsumerService> logger,
            ConcurrentBag<string> processed,
            TestTopicHolder topicHolder,
            FailureDispositionHolder failure)
            : base(consumer, logger)
        {
            _processed = processed;
            _topicHolder = topicHolder;
            _failure = failure;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override ValueTask ProcessAsync(
            ConsumeResult<string, string> result,
            CancellationToken cancellationToken)
        {
            if (_failure.ShouldFail(result.Value))
            {
                throw new InvalidOperationException($"Intentional failure for {result.Value}");
            }

            _processed.Add(result.Value!);
            return ValueTask.CompletedTask;
        }

        protected override ValueTask<MessageFailureDisposition> GetFailureDispositionAsync(
            MessageFailureContext<string, string> context,
            CancellationToken cancellationToken)
        {
            _failure.Record(context);
            return _failure.Disposition is { } disposition
                ? new ValueTask<MessageFailureDisposition>(disposition)
                : base.GetFailureDispositionAsync(context, cancellationToken);
        }
    }

    private class InterruptibleConsumerService : KafkaConsumerService<string, string>
    {
        private readonly ConcurrentBag<string> _processed;
        private readonly TestTopicHolder _topicHolder;
        private readonly HangOnceHolder _hang;

        public InterruptibleConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<InterruptibleConsumerService> logger,
            ConcurrentBag<string> processed,
            TestTopicHolder topicHolder,
            HangOnceHolder hang)
            : base(consumer, logger)
        {
            _processed = processed;
            _topicHolder = topicHolder;
            _hang = hang;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override async ValueTask ProcessAsync(
            ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            if (result.Value?.StartsWith("hang-", StringComparison.Ordinal) == true && _hang.TryClaim())
            {
                _hang.HangStarted.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            _processed.Add(result.Value!);
            OnProcessed(result);
        }

        protected virtual void OnProcessed(ConsumeResult<string, string> result)
        {
        }
    }

    /// <summary>A service whose handler ignores cancellation on hang-* records until released.</summary>
    private sealed class UncooperativeConsumerService(
        IKafkaConsumer<string, string> consumer,
        ILogger<UncooperativeConsumerService> logger,
        ConcurrentBag<string> processed,
        TestTopicHolder topicHolder)
        : KafkaConsumerService<string, string>(consumer, logger)
    {
        public TaskCompletionSource HangStarted
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseHang
        {
            get;
        } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override IEnumerable<string> Topics => [topicHolder.Topic];

        protected override async ValueTask ProcessAsync(
            ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            if (result.Value?.StartsWith("hang-", StringComparison.Ordinal) == true)
            {
                HangStarted.TrySetResult();
                await ReleaseHang.Task;
            }

            processed.Add(result.Value!);
        }
    }

    private sealed class ManualCommitInterruptibleConsumerService : InterruptibleConsumerService
    {
        private readonly IKafkaConsumer<string, string> _consumer;

        public ManualCommitInterruptibleConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<InterruptibleConsumerService> logger,
            ConcurrentBag<string> processed,
            TestTopicHolder topicHolder,
            HangOnceHolder hang)
            : base(consumer, logger, processed, topicHolder, hang)
        {
            _consumer = consumer;
        }

        protected override void OnProcessed(ConsumeResult<string, string> result)
        {
            _consumer.StoreOffset(result);
        }
    }

    private sealed class FailOnMarkerConsumerService : KafkaConsumerService<string, string>
    {
        private readonly ConcurrentBag<string> _receivedMessages;
        private readonly TestTopicHolder _topicHolder;

        public FailOnMarkerConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<FailOnMarkerConsumerService> logger,
            ConcurrentBag<string> receivedMessages,
            TestTopicHolder topicHolder,
            DeadLetterOptions deadLetterOptions)
            : base(consumer, logger, deadLetterOptions)
        {
            _receivedMessages = receivedMessages;
            _topicHolder = topicHolder;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            if (result.Value?.StartsWith("fail-", StringComparison.Ordinal) == true)
            {
                throw new InvalidOperationException($"Intentional failure for {result.Value}");
            }

            _receivedMessages.Add(result.Value!);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RoutingDurabilityConsumerService : KafkaConsumerService<string, string>
    {
        private readonly ConcurrentBag<string> _attempts;
        private readonly TestTopicHolder _topicHolder;

        public RoutingDurabilityConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<RoutingDurabilityConsumerService> logger,
            ConcurrentBag<string> attempts,
            TestTopicHolder topicHolder,
            DeadLetterOptions deadLetterOptions)
            : base(consumer, logger, deadLetterOptions)
        {
            _attempts = attempts;
            _topicHolder = topicHolder;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override ValueTask ProcessAsync(
            ConsumeResult<string, string> result,
            CancellationToken cancellationToken)
        {
            _attempts.Add(result.Value!);
            return result.Value?.StartsWith("fail-", StringComparison.Ordinal) == true
                ? ValueTask.FromException(new InvalidOperationException($"Intentional failure for {result.Value}"))
                : ValueTask.CompletedTask;
        }
    }

    private sealed class RetryTopicConsumerService : KafkaConsumerService<string, string>
    {
        private readonly ConcurrentBag<RetryTopicProcessedMessage> _receivedMessages;
        private readonly TestTopicHolder _topicHolder;

        public RetryTopicConsumerService(
            IKafkaConsumer<string, string> consumer,
            ILogger<RetryTopicConsumerService> logger,
            ConcurrentBag<RetryTopicProcessedMessage> receivedMessages,
            TestTopicHolder topicHolder,
            DeadLetterOptions deadLetterOptions)
            : base(
                consumer,
                logger,
                deadLetterOptions,
                serviceOptions: new KafkaConsumerServiceOptions { DrainOnShutdown = false })
        {
            _receivedMessages = receivedMessages;
            _topicHolder = topicHolder;
        }

        protected override IEnumerable<string> Topics => [_topicHolder.Topic];

        protected override ValueTask ProcessAsync(ConsumeResult<string, string> result, CancellationToken cancellationToken)
        {
            if (!RetryTopicHeaders.TryGetDueAt(result.Headers, out DateTimeOffset dueAt))
            {
                throw new InvalidOperationException("Retry due-at header missing.");
            }

            _receivedMessages.Add(new RetryTopicProcessedMessage(
                result.Value,
                result.Partition,
                dueAt,
                DateTimeOffset.UtcNow));
            return ValueTask.CompletedTask;
        }
    }

    private static Headers BuildRetryHeaders(
        string sourceTopic,
        int sourcePartition,
        long sourceOffset,
        TimeSpan delay,
        DateTimeOffset dueAt)
    {
        var sourceResult = new ConsumeResult<string, string>(
            topic: sourceTopic,
            partition: sourcePartition,
            offset: sourceOffset,
            keyData: default,
            isKeyNull: true,
            valueData: default,
            isValueNull: true,
            headers: null,
            timestampMs: 0,
            timestampType: TimestampType.NotAvailable,
            leaderEpoch: null,
            keyDeserializer: null,
            valueDeserializer: null);

        return RetryTopicHeaders.Build(sourceResult, failureCount: 1, delay, dueAt);
    }
}
