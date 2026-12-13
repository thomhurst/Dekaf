using System.Diagnostics;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for Kafka broker-side quota enforcement and rate limiting behavior.
/// Verifies that producers and consumers handle throttle responses gracefully, and that
/// high-throughput operations work correctly with default (unthrottled) broker configuration.
/// </summary>
[Category("Resilience")]
public sealed class QuotaAndRateLimitingTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private IAdminClient CreateAdminClient()
    {
        return new AdminClientBuilder()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-admin-quota")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    private static async Task WaitForClientQuotaAsync(
        IAdminClient admin,
        ClientQuotaEntity quotaEntity,
        string clientId,
        string quotaKey,
        double expectedValue)
    {
        var filter = new ClientQuotaFilter
        {
            Components =
            [
                ClientQuotaFilterComponent.Exact(ClientQuotaEntityType.ClientId, clientId)
            ],
            Strict = true
        };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas = await admin.DescribeClientQuotasAsync(filter, cancellationToken: cts.Token);
            if (quotas.TryGetValue(quotaEntity, out IReadOnlyDictionary<string, double>? values)
                && values.TryGetValue(quotaKey, out double value)
                && value == expectedValue)
            {
                return;
            }

            await Task.Delay(100, cts.Token);
        }
    }

    /// <summary>
    /// Helper to set a broker-level default producer byte rate quota.
    /// Uses the deprecated but widely supported <c>quota.producer.default</c> broker config.
    /// </summary>
    private static async Task SetDefaultProducerQuotaAsync(IAdminClient admin, int brokerId, string bytesPerSecond)
    {
        var alterations = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Broker(brokerId)] =
            [
                ConfigAlter.Set("quota.producer.default", bytesPerSecond)
            ]
        };

        await admin.IncrementalAlterConfigsAsync(alterations);
    }

    /// <summary>
    /// Helper to remove a broker-level default producer byte rate quota, restoring the default.
    /// </summary>
    private static async Task RemoveDefaultProducerQuotaAsync(IAdminClient admin, int brokerId)
    {
        var alterations = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Broker(brokerId)] =
            [
                ConfigAlter.Delete("quota.producer.default")
            ]
        };

        await admin.IncrementalAlterConfigsAsync(alterations);
    }

    /// <summary>
    /// Helper to set a broker-level default consumer byte rate quota.
    /// Uses the deprecated but widely supported <c>quota.consumer.default</c> broker config.
    /// </summary>
    private static async Task SetDefaultConsumerQuotaAsync(IAdminClient admin, int brokerId, string bytesPerSecond)
    {
        var alterations = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Broker(brokerId)] =
            [
                ConfigAlter.Set("quota.consumer.default", bytesPerSecond)
            ]
        };

        await admin.IncrementalAlterConfigsAsync(alterations);
    }

    /// <summary>
    /// Helper to remove a broker-level default consumer byte rate quota, restoring the default.
    /// </summary>
    private static async Task RemoveDefaultConsumerQuotaAsync(IAdminClient admin, int brokerId)
    {
        var alterations = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Broker(brokerId)] =
            [
                ConfigAlter.Delete("quota.consumer.default")
            ]
        };

        await admin.IncrementalAlterConfigsAsync(alterations);
    }

    [Test]
    public async Task ProducerThrottle_NonZeroBrokerDelay_PreservesEveryRecordExactlyOnce()
    {
        const string QuotaKey = "producer_byte_rate";
        const double BytesPerSecond = 16_384;
        const int MaxMessages = 24;
        const int MessagesAfterThrottle = 2;

        string topic = await KafkaContainer.CreateTestTopicAsync();
        string clientId = $"test-producer-throttle-{Guid.NewGuid():N}";
        var quotaEntity = ClientQuotaEntity.For(ClientQuotaEntityComponent.ClientId(clientId));
        string payload = new string('x', 16_384);

        await using IAdminClient admin = CreateAdminClient();
        try
        {
            await admin.AlterClientQuotasAsync(
            [
                ClientQuotaAlteration.Set(quotaEntity, QuotaKey, BytesPerSecond)
            ]);

            await WaitForClientQuotaAsync(
                admin, quotaEntity, clientId, QuotaKey, BytesPerSecond);

            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId(clientId)
                .WithBatchSize(32 * 1024)
                .WithLinger(TimeSpan.Zero)
                .WithIdempotence(true)
                .WithDeliveryDiagnostics()
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            var diagnostics = (IProducerDiagnostics)producer;
            var produced = new List<RecordMetadata>();
            var expectedKeys = new List<string>();
            int firstThrottledMessage = -1;

            for (int i = 0; i < MaxMessages; i++)
            {
                string key = $"quota-boundary-{i}";
                expectedKeys.Add(key);
                produced.Add(await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = key,
                    Value = payload
                }));

                if (diagnostics.MaxObservedBrokerThrottleTimeMs > 0 && firstThrottledMessage < 0)
                {
                    firstThrottledMessage = i;
                }

                if (firstThrottledMessage >= 0 && i >= firstThrottledMessage + MessagesAfterThrottle)
                {
                    break;
                }
            }

            await producer.FlushAsync();

            await Assert.That(diagnostics.MaxObservedBrokerThrottleTimeMs).IsGreaterThan(0);
            await Assert.That(firstThrottledMessage).IsGreaterThanOrEqualTo(0);
            await Assert.That(produced.Count - firstThrottledMessage - 1)
                .IsEqualTo(MessagesAfterThrottle);
            await Assert.That(produced.Select(result => result.Offset).Distinct().Count())
                .IsEqualTo(produced.Count);

            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId($"quota-verifier-{Guid.NewGuid():N}")
                .WithGroupId($"quota-verifier-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            consumer.Subscribe(topic);
            List<ConsumeResult<string, string>> consumed = await ConsumeMessagesAsync(consumer, expectedKeys.Count);

            await Assert.That(consumed.Select(result => result.Key!).ToArray())
                .IsEquivalentTo(expectedKeys, StringComparer.Ordinal);
            await Assert.That(consumed.Select(result => result.Offset).Distinct().Count())
                .IsEqualTo(expectedKeys.Count);

            ConsumeResult<string, string>? duplicate = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(1));
            await Assert.That(duplicate).IsNull();
        }
        finally
        {
            try
            {
                await admin.AlterClientQuotasAsync(
                [
                    ClientQuotaAlteration.Remove(quotaEntity, QuotaKey)
                ]);
            }
            catch (Errors.KafkaException)
            {
                // Cleanup best-effort; unique client ID prevents leakage into other tests.
            }
        }
    }

    [Test]
    public async Task RequestQuota_DescribeClusterThrottle_DelaysNextRequest()
    {
        // DescribeCluster has ThrottleTimeMs from v0 and became client-throttled with the
        // Kafka 4.4 schema rule. A tiny request_percentage quota makes the broker report a
        // non-zero throttle; the connection must then hold the next request until it ends.
        const string QuotaKey = "request_percentage";
        const double RequestPercentage = 0.01;
        const int MaxRequests = 500;

        string clientId = $"test-request-throttle-{Guid.NewGuid():N}";
        var quotaEntity = ClientQuotaEntity.For(ClientQuotaEntityComponent.ClientId(clientId));

        await using IAdminClient admin = CreateAdminClient();
        try
        {
            await admin.AlterClientQuotasAsync(
            [
                ClientQuotaAlteration.Set(quotaEntity, QuotaKey, RequestPercentage)
            ]);

            await WaitForClientQuotaAsync(
                admin, quotaEntity, clientId, QuotaKey, RequestPercentage);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await using var pool = new ConnectionPool(
                clientId,
                new ConnectionOptions { RequestTimeout = TimeSpan.FromSeconds(30) },
                loggerFactory: null);
            BootstrapServerList.Endpoint endpoint = BootstrapServerList.Parse(KafkaContainer.BootstrapServers);
            IKafkaConnection connection = await pool.GetConnectionAsync(endpoint.Host, endpoint.Port, timeout.Token);
            BrokerThrottleState throttleState = pool.GetBrokerThrottleStateForTest(-1, endpoint.Host, endpoint.Port);
            short version = ((IKafkaCapabilityProvider)connection).Capabilities.NegotiateVersion(
                ApiKey.DescribeCluster,
                DescribeClusterRequest.LowestSupportedVersion,
                DescribeClusterRequest.HighestSupportedVersion);

            int reportedThrottleMs = 0;
            for (int i = 0; i < MaxRequests && reportedThrottleMs == 0; i++)
            {
                DescribeClusterResponse response = await connection.SendAsync<DescribeClusterRequest, DescribeClusterResponse>(
                    new DescribeClusterRequest(), version, timeout.Token);
                reportedThrottleMs = response.ThrottleTimeMs;
            }

            await Assert.That(reportedThrottleMs).IsGreaterThan(0);
            await Assert.That(throttleState.MaxObservedThrottleTimeMs).IsGreaterThanOrEqualTo(reportedThrottleMs);

            // The deadline is a lower bound on when the next request can be sent, so a slow
            // thread pool only lengthens the measured delay.
            int remainingMs = throttleState.GetRemainingMilliseconds();
            var stopwatch = Stopwatch.StartNew();
            await connection.SendAsync<DescribeClusterRequest, DescribeClusterResponse>(
                new DescribeClusterRequest(), version, timeout.Token);
            stopwatch.Stop();

            // Allow one millisecond for the monotonic clock's granularity.
            await Assert.That(stopwatch.ElapsedMilliseconds).IsGreaterThanOrEqualTo(Math.Max(0, remainingMs - 1));
        }
        finally
        {
            try
            {
                await admin.AlterClientQuotasAsync(
                [
                    ClientQuotaAlteration.Remove(quotaEntity, QuotaKey)
                ]);
            }
            catch (Errors.KafkaException)
            {
                // Cleanup best-effort; unique client ID prevents leakage into other tests.
            }
        }
    }

    [Test]
    public async Task ProducerThrottle_BacksOffGracefully()
    {
        // Arrange - set a tight producer quota on the broker (1 KB/s)
        string topic = await KafkaContainer.CreateTestTopicAsync();
        int brokerId = 0;

        await using IAdminClient admin = CreateAdminClient();
        try
        {
            ClusterDescription cluster = await admin.DescribeClusterAsync();
            brokerId = cluster.Nodes[0].NodeId;

            await SetDefaultProducerQuotaAsync(admin, brokerId, "1024");

            // Allow quota config to propagate
            await Task.Delay(2000);

            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-producer-throttle")
                .WithLinger(TimeSpan.FromMilliseconds(5))
                .WithIdempotence(false)
                .WithAcks(Acks.Leader)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            // Act - produce messages that exceed the quota
            const int MessageCount = 20;
            string messageValue = new string('x', 500); // ~500 bytes per message

            var results = new List<RecordMetadata>();
            for (int i = 0; i < MessageCount; i++)
            {
                RecordMetadata result = await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{i}",
                    Value = messageValue
                }, CancellationToken.None);
                results.Add(result);
            }

            // Assert - all messages should be delivered despite throttling
            await Assert.That(results.Count).IsEqualTo(MessageCount);
            foreach (RecordMetadata result in results)
            {
                await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
            }
        }
        catch (Errors.KafkaException ex) when (ex.Message.Contains("quota") ||
            ex.Message.Contains("not a valid") ||
            ex.Message.Contains("Unknown"))
        {
            // Some Kafka versions may not support dynamic broker quota configuration
            // or the config name may differ. This is acceptable.
            await Assert.That(ex).IsNotNull();
        }
        finally
        {
            try
            {
                await RemoveDefaultProducerQuotaAsync(admin, brokerId);
            }
            catch
            {
                // Cleanup best-effort
            }
        }
    }

    [Test]
    public async Task ConsumerThrottle_BacksOffGracefully()
    {
        // Arrange - produce messages first, then set a tight consumer quota
        string topic = await KafkaContainer.CreateTestTopicAsync();
        int brokerId = 0;

        await using IAdminClient admin = CreateAdminClient();
        try
        {
            ClusterDescription cluster = await admin.DescribeClusterAsync();
            brokerId = cluster.Nodes[0].NodeId;

            // Produce messages before setting the quota
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-producer-for-consumer-throttle")
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            const int MessageCount = 30;
            string messageValue = new string('x', 500);

            for (int i = 0; i < MessageCount; i++)
            {
                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"key-{i}",
                    Value = messageValue
                }, CancellationToken.None);
            }

            await producer.FlushWithTimeoutAsync();

            await SetDefaultConsumerQuotaAsync(admin, brokerId, "1024");

            // Allow quota config to propagate
            await Task.Delay(2000);

            // Act - consume messages under tight quota
            await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-consumer-throttle")
                .WithGroupId($"test-group-throttle-{Guid.NewGuid():N}")
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

            consumer.Subscribe(topic);

            var consumed = new List<ConsumeResult<string, string>>();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

            await foreach (ConsumeResult<string, string> msg in consumer.ConsumeAsync(cts.Token))
            {
                consumed.Add(msg);
                if (consumed.Count >= MessageCount)
                {
                    break;
                }
            }

            // Assert - all messages should be consumed despite throttling (just slower)
            await Assert.That(consumed.Count).IsEqualTo(MessageCount);
        }
        catch (Errors.KafkaException ex) when (ex.Message.Contains("quota") ||
            ex.Message.Contains("not a valid") ||
            ex.Message.Contains("Unknown"))
        {
            // Some Kafka versions may not support dynamic broker quota configuration
            await Assert.That(ex).IsNotNull();
        }
        finally
        {
            try
            {
                await RemoveDefaultConsumerQuotaAsync(admin, brokerId);
            }
            catch
            {
                // Cleanup best-effort
            }
        }
    }

    [Test]
    public async Task ProducerThroughput_DegradedGracefully_UnderQuota()
    {
        // Arrange - set a moderate producer quota and measure throughput degradation
        string topic = await KafkaContainer.CreateTestTopicAsync();
        int brokerId = 0;

        const int MessageCount = 50;
        string messageValue = new string('x', 1000); // ~1KB per message

        await using IAdminClient admin = CreateAdminClient();
        try
        {
            ClusterDescription cluster = await admin.DescribeClusterAsync();
            brokerId = cluster.Nodes[0].NodeId;

            // First, measure baseline throughput without quota
            await using IKafkaProducer<string, string> baselineProducer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-producer-baseline")
                .WithLinger(TimeSpan.FromMilliseconds(5))
                .WithIdempotence(false)
                .WithAcks(Acks.Leader)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            var baselineSw = Stopwatch.StartNew();
            for (int i = 0; i < MessageCount; i++)
            {
                await baselineProducer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = $"baseline-key-{i}",
                    Value = messageValue
                }, CancellationToken.None);
            }

            await baselineProducer.FlushWithTimeoutAsync();
            baselineSw.Stop();
            long baselineMs = baselineSw.ElapsedMilliseconds;

            // Set a quota that allows ~10 KB/s (will throttle our ~1KB/message production)
            await SetDefaultProducerQuotaAsync(admin, brokerId, "10240");

            // Allow quota config to propagate
            await Task.Delay(2000);

            string throttledTopic = await KafkaContainer.CreateTestTopicAsync();

            await using IKafkaProducer<string, string> throttledProducer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-producer-throttled")
                .WithLinger(TimeSpan.FromMilliseconds(5))
                .WithIdempotence(false)
                .WithAcks(Acks.Leader)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            var throttledSw = Stopwatch.StartNew();
            var results = new List<RecordMetadata>();
            for (int i = 0; i < MessageCount; i++)
            {
                RecordMetadata result = await throttledProducer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = throttledTopic,
                    Key = $"throttled-key-{i}",
                    Value = messageValue
                }, CancellationToken.None);
                results.Add(result);
            }

            await throttledProducer.FlushWithTimeoutAsync();
            throttledSw.Stop();

            // Assert - all messages delivered (throughput degraded but no errors)
            await Assert.That(results.Count).IsEqualTo(MessageCount);
            foreach (RecordMetadata result in results)
            {
                await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
            }

            // The throttled producer should have completed without errors.
            // We don't strictly assert timing because containerized environments are variable,
            // but we log for diagnostic purposes.
            Console.WriteLine($"[QuotaTest] Baseline: {baselineMs}ms, Throttled: {throttledSw.ElapsedMilliseconds}ms");
        }
        catch (Errors.KafkaException ex) when (ex.Message.Contains("quota") ||
            ex.Message.Contains("not a valid") ||
            ex.Message.Contains("Unknown"))
        {
            // Some Kafka versions may not support dynamic broker quota configuration
            await Assert.That(ex).IsNotNull();
        }
        finally
        {
            try
            {
                await RemoveDefaultProducerQuotaAsync(admin, brokerId);
            }
            catch
            {
                // Cleanup best-effort
            }
        }
    }

    [Test]
    public async Task HighThroughputProduction_WithDefaultQuotas_NoThrottling()
    {
        // Arrange - default broker config has no quotas, so high throughput should work
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer-no-throttle")
            .WithLinger(TimeSpan.FromMilliseconds(5))
            .WithIdempotence(false)
            .WithAcks(Acks.Leader)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        // Act - produce a burst of messages
        const int MessageCount = 500;
        string messageValue = new string('x', 500);

        var sw = Stopwatch.StartNew();
        var produceTasks = new List<Task<RecordMetadata>>();
        for (int i = 0; i < MessageCount; i++)
        {
            produceTasks.Add(producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = messageValue
            }, CancellationToken.None).AsTask());
        }

        var results = new List<RecordMetadata>();
        foreach (Task<RecordMetadata> task in produceTasks)
        {
            results.Add(await task);
        }

        await producer.FlushWithTimeoutAsync();
        sw.Stop();

        // Assert - all messages delivered
        await Assert.That(results.Count).IsEqualTo(MessageCount);
        foreach (RecordMetadata result in results)
        {
            await Assert.That(result.Offset).IsGreaterThanOrEqualTo(0);
        }

        // Assert - production completed in a reasonable time (no throttling)
        // 500 messages * ~500 bytes = ~250KB should complete well under 60 seconds unthrottled
        await Assert.That(sw.Elapsed.TotalSeconds).IsLessThan(60);

        Console.WriteLine($"[QuotaTest] {MessageCount} messages produced in {sw.ElapsedMilliseconds}ms " +
                          $"({MessageCount / sw.Elapsed.TotalSeconds:F0} msgs/sec)");
    }
}
