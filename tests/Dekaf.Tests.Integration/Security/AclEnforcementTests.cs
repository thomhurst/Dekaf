using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;

namespace Dekaf.Tests.Integration.Security;

/// <summary>
/// Integration tests verifying that Kafka ACL enforcement works correctly.
/// These tests use a SASL-enabled Kafka broker with StandardAuthorizer,
/// where "admin" is a super user and "testuser" starts with no permissions.
///
/// Tests verify that:
/// - Operations without required ACLs are denied with AuthorizationException
/// - Operations succeed after ACLs are granted
/// - Different resource types (topic, group, cluster) enforce ACLs independently
/// </summary>
[Category("Authorization")]
[NotInParallel("AclKafka")]
[ClassDataSource<AclKafkaContainer>(Shared = SharedType.PerTestSession)]
public class AclEnforcementTests(AclKafkaContainer kafka)
{
    /// <summary>
    /// Polls DescribeAclsAsync until the ACL count satisfies the given predicate.
    /// Uses exponential backoff capped at 2 seconds per iteration to avoid exceeding
    /// consumer test timeouts (typically 30s).
    /// </summary>
    private static async Task WaitForAclCountAsync(
        IAdminClient admin,
        AclBindingFilter filter,
        Func<int, bool> predicate,
        string description,
        int maxRetries = 30,
        int initialDelayMs = 100)
    {
        for (int i = 0; i < maxRetries; i++)
        {
            IReadOnlyList<AclBinding> acls = await admin.DescribeAclsAsync(filter);
            if (predicate(acls.Count))
            {
                return;
            }

            int delayMs = Math.Min(initialDelayMs * (i + 1), 2000);
            await Task.Delay(delayMs);
        }

        throw new TimeoutException(
            $"ACL {description} timed out for resource {filter.ResourceType}/{filter.ResourceName}.");
    }

    private static Task WaitForAclPropagationAsync(
        IAdminClient admin,
        AclBindingFilter filter,
        int expectedCount,
        int maxRetries = 30,
        int initialDelayMs = 100)
    {
        return WaitForAclCountAsync(admin, filter, count => count >= expectedCount,
            $"propagation (expected >= {expectedCount})", maxRetries, initialDelayMs);
    }

    private static Task WaitForAclDeletionAsync(
        IAdminClient admin,
        AclBindingFilter filter,
        int expectedCount = 0,
        int maxRetries = 30,
        int initialDelayMs = 100)
    {
        return WaitForAclCountAsync(admin, filter, count => count <= expectedCount,
            $"deletion (expected <= {expectedCount})", maxRetries, initialDelayMs);
    }

    #region Producer ACL Enforcement

    [Test]
    public async Task Producer_WithoutWritePermission_ThrowsAuthorizationException()
    {
        // Arrange: create topic as admin, then try to produce as testuser (no ACLs)
        string topic = await kafka.CreateTestTopicAsync();

        // Act & Assert: producing without WRITE permission should fail. The denial can surface
        // either when the idempotent producer initializes (ClusterAuthorizationFailed) or when it
        // produces to the topic (TopicAuthorizationFailed), so the build is inside the assertion.
        AuthorizationException? exception = await Assert.ThrowsAsync<AuthorizationException>(async () =>
        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(kafka.BootstrapServers)
                .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
                .WithClientId("acl-test-producer-denied")
                .WithAcks(Acks.All)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value"
            }, CancellationToken.None);
        });

        await Assert.That(exception).IsNotNull();
        await Assert.That(
            exception.ErrorCode == Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed ||
            exception.ErrorCode == Dekaf.Protocol.ErrorCode.ClusterAuthorizationFailed
        ).IsTrue();
    }

    [Test]
    public async Task Producer_WithWritePermission_SucceedsAfterAclCreated()
    {
        // Arrange: create topic and grant WRITE + DESCRIBE permissions to testuser
        string topic = await kafka.CreateTestTopicAsync();

        await using IAdminClient admin = kafka.CreateAdminClient();

        // Grant WRITE on the topic (required for producing)
        await admin.CreateAclsAsync([
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Write),
            // DESCRIBE is needed for metadata lookup during produce
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Describe)
        ]);

        // Wait for ACLs to propagate by polling
        await WaitForAclPropagationAsync(
            admin,
            AclBindingFilter.ForResource(ResourceType.Topic, topic),
            expectedCount: 2);

        // Act: produce as testuser with the new ACLs
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-producer-allowed")
            .WithAcks(Acks.All)
            .WithIdempotence(false)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }, CancellationToken.None);

        // Assert: produce should succeed
        await Assert.That(metadata.Topic).IsEqualTo(topic);
        await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
    }

    #endregion

    #region Consumer ACL Enforcement - Topic

    [Test]
    public async Task Consumer_WithoutReadPermissionOnTopic_ThrowsAuthorizationException()
    {
        // Arrange: create topic and produce a message as admin
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"acl-test-group-{Guid.NewGuid():N}";

        await using (IKafkaProducer<string, string> adminProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.AdminUsername, AclKafkaContainer.AdminPassword)
            .WithClientId("acl-test-admin-producer")
            .BuildAsync())
        {
            await adminProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value"
            }, CancellationToken.None);
        }

        // Grant READ on the group (so the group authorization doesn't fail first)
        // but do NOT grant READ on the topic
        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateAclsAsync([
            AclBinding.Allow(
                ResourcePattern.Group(groupId),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Read)
        ]);

        // Wait for ACL to propagate by polling
        await WaitForAclPropagationAsync(
            admin,
            AclBindingFilter.ForResource(ResourceType.Group, groupId),
            expectedCount: 1);

        // Act & Assert: consuming without READ permission on topic should fail
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-consumer-topic-denied")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        bool exceptionThrown = false;
        bool messageReceived = false;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                // If we receive a message, ACL enforcement is broken
                messageReceived = true;
                break;
            }
        }
        catch (AuthorizationException ex) when (ex.ErrorCode == Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed)
        {
            exceptionThrown = true;
        }
        catch (OperationCanceledException)
        {
            // Timeout without authorization exception - the assertion below will fail,
            // ensuring we don't silently pass when ACL enforcement is broken
        }

        // The test MUST fail if ACL enforcement is broken:
        // - If a message was received, ACLs are not being enforced
        // - If no exception was thrown AND no timeout occurred, something is wrong
        await Assert.That(messageReceived).IsFalse()
            .Because("consumer should not receive messages without READ permission on topic");
        await Assert.That(exceptionThrown).IsTrue()
            .Because("consumer should throw AuthorizationException when READ permission on topic is missing");
    }

    [Test]
    public async Task AssignedConsumer_WithDescribeButNotReadOnTopic_ThrowsAuthorizationExceptionFromFetch()
    {
        // Arrange: DESCRIBE lets metadata succeed, so the first failure is the Fetch partition
        // error TOPIC_AUTHORIZATION_FAILED, which must end the consume stream (#3718).
        string topic = await kafka.CreateTestTopicAsync();

        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateAclsAsync([
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Describe)
        ]);

        await WaitForAclPropagationAsync(
            admin,
            AclBindingFilter.ForResource(ResourceType.Topic, topic),
            expectedCount: 1);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-assigned-consumer-fetch-denied")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.IncrementalAssign([new TopicPartitionOffset(topic, 0, 0)]);

        // Act & Assert: before the fix the stream returned nothing until cancellation.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        AuthorizationException? exception = await Assert.That(async () =>
        {
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
            }
        }).Throws<AuthorizationException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed);
    }

    [Test]
    public async Task Consumer_SubscribedToUndescribableTopic_ReportsRetriableErrorAndRecoversOnceGranted()
    {
        // The group heartbeat names a topic the principal may not describe. The broker answers
        // TOPIC_AUTHORIZATION_FAILED; the consumer reports it and keeps retrying, and the same
        // consumer joins once the ACL is granted, without a re-subscribe (#4881).
        string allowedTopic = await kafka.CreateTestTopicAsync();
        string deniedTopic = await kafka.CreateTestTopicAsync();
        string groupId = $"acl-test-group-topic-recovery-{Guid.NewGuid():N}";

        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateAclsAsync([
            AclBinding.Allow(ResourcePattern.Group(groupId), AclKafkaContainer.TestPrincipal, AclOperation.Read),
            AclBinding.Allow(ResourcePattern.Topic(allowedTopic), AclKafkaContainer.TestPrincipal, AclOperation.Read),
            AclBinding.Allow(ResourcePattern.Topic(allowedTopic), AclKafkaContainer.TestPrincipal, AclOperation.Describe)
        ]);
        await WaitForAclPropagationAsync(admin, AclBindingFilter.ForResource(ResourceType.Topic, allowedTopic), expectedCount: 2);
        await WaitForAclPropagationAsync(admin, AclBindingFilter.ForResource(ResourceType.Group, groupId), expectedCount: 1);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-consumer-topic-recovery")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(allowedTopic, deniedTopic);

        using var deniedTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        AuthorizationException? denied = null;
        while (denied is null)
        {
            try
            {
                await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), deniedTimeout.Token);
            }
            catch (AuthorizationException ex)
            {
                denied = ex;
            }
        }

        await Assert.That(denied.ErrorCode).IsEqualTo(Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed);
        await Assert.That(denied.IsRetriable).IsTrue();
        await Assert.That(denied.IsFatal).IsFalse();
        await Assert.That(denied.Message).Contains(deniedTopic);

        await admin.CreateAclsAsync([
            AclBinding.Allow(ResourcePattern.Topic(deniedTopic), AclKafkaContainer.TestPrincipal, AclOperation.Read),
            AclBinding.Allow(ResourcePattern.Topic(deniedTopic), AclKafkaContainer.TestPrincipal, AclOperation.Describe)
        ]);
        await WaitForAclPropagationAsync(admin, AclBindingFilter.ForResource(ResourceType.Topic, deniedTopic), expectedCount: 2);

        await using (IKafkaProducer<string, string> adminProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.AdminUsername, AclKafkaContainer.AdminPassword)
            .WithClientId("acl-test-admin-producer-topic-recovery")
            .BuildAsync())
        {
            await adminProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = deniedTopic,
                Key = "recovered-key",
                Value = "recovered-value"
            }, CancellationToken.None);
        }

        // Denials still in flight when the ACL lands are reported once each; the consumer then
        // joins and delivers the record from the topic it was denied.
        using var recoveryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        ConsumeResult<string, string>? consumed = null;
        while (consumed is null)
        {
            try
            {
                consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(5), recoveryTimeout.Token);
            }
            catch (AuthorizationException ex) when (ex.IsRetriable)
            {
            }
        }

        await Assert.That(consumed.Value.Topic).IsEqualTo(deniedTopic);
        await Assert.That(consumed.Value.Value).IsEqualTo("recovered-value");
    }

    #endregion

    #region Consumer ACL Enforcement - Group

    [Test]
    public async Task Consumer_WithoutReadPermissionOnGroup_ThrowsAuthorizationException()
    {
        // Arrange: create topic as admin
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"acl-test-group-denied-{Guid.NewGuid():N}";

        // Grant READ on the topic but NOT on the consumer group
        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateAclsAsync([
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Read),
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Describe)
        ]);

        // Wait for ACLs to propagate by polling
        await WaitForAclPropagationAsync(
            admin,
            AclBindingFilter.ForResource(ResourceType.Topic, topic),
            expectedCount: 2);

        // Act & Assert: joining consumer group without READ permission should fail
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-consumer-group-denied")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        bool exceptionThrown = false;
        bool messageReceived = false;

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await foreach (ConsumeResult<string, string> _ in consumer.ConsumeAsync(cts.Token))
            {
                // If we receive a message, ACL enforcement is broken
                messageReceived = true;
                break;
            }
        }
        catch (AuthorizationException ex) when (ex.ErrorCode == Dekaf.Protocol.ErrorCode.GroupAuthorizationFailed)
        {
            exceptionThrown = true;
        }
        catch (OperationCanceledException)
        {
            // Timeout without authorization exception - the assertion below will fail,
            // ensuring we don't silently pass when ACL enforcement is broken
        }

        // The test MUST fail if ACL enforcement is broken:
        // - If a message was received, ACLs are not being enforced
        // - The consumer must throw an authorization/group exception
        await Assert.That(messageReceived).IsFalse()
            .Because("consumer should not receive messages without READ permission on group");
        await Assert.That(exceptionThrown).IsTrue()
            .Because("consumer should throw AuthorizationException when READ permission on group is missing");
    }

    #endregion

    #region Consumer ACL Enforcement - Success

    [Test]
    public async Task Consumer_WithReadPermission_SucceedsAfterAclCreated()
    {
        // Arrange: create topic and produce message as admin
        string topic = await kafka.CreateTestTopicAsync();
        string groupId = $"acl-test-group-allowed-{Guid.NewGuid():N}";

        await using (IKafkaProducer<string, string> adminProducer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.AdminUsername, AclKafkaContainer.AdminPassword)
            .WithClientId("acl-test-admin-producer-for-consumer")
            .BuildAsync())
        {
            await adminProducer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "test-key",
                Value = "test-value"
            }, CancellationToken.None);
        }

        // Grant READ on both topic and group
        await using IAdminClient admin = kafka.CreateAdminClient();
        await admin.CreateAclsAsync([
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Read),
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Describe),
            AclBinding.Allow(
                ResourcePattern.Group(groupId),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Read)
        ]);

        // Wait for ACLs to propagate by polling
        await WaitForAclPropagationAsync(
            admin,
            AclBindingFilter.ForResource(ResourceType.Topic, topic),
            expectedCount: 2);
        await WaitForAclPropagationAsync(
            admin,
            AclBindingFilter.ForResource(ResourceType.Group, groupId),
            expectedCount: 1);

        // Act: consume as testuser with proper ACLs
        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-consumer-allowed")
            .WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync();

        consumer.Subscribe(topic);

        // Assert: should successfully consume the message
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(20), cts.Token);

        await Assert.That(consumed).IsNotNull();
        await Assert.That(consumed!.Value.Key).IsEqualTo("test-key");
        await Assert.That(consumed.Value.Value).IsEqualTo("test-value");
    }

    #endregion

    #region Admin ACL Enforcement

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdminClient_WithoutAlterPermission_FailsOnConfigChange(bool incremental)
    {
        // Arrange: create topic as admin
        string topic = await kafka.CreateTestTopicAsync();

        // Connect as testuser (no ALTER permission on topic configs)
        // AdminClientBuilder uses synchronous Build() (connection is established lazily on first operation)
        await using IAdminClient restrictedAdmin = Kafka.CreateAdminClient()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-restricted-admin")
            .Build();

        // Act & Assert: altering topic config without ALTER permission should fail
        AuthorizationException? exception = await Assert.ThrowsAsync<AuthorizationException>(async () =>
        {
            if (incremental)
            {
                await restrictedAdmin.IncrementalAlterConfigsAsync(
                    new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
                    {
                        [ConfigResource.Topic(topic)] = [ConfigAlter.Set("retention.ms", "3600000")]
                    });
            }
            else
            {
                await restrictedAdmin.AlterConfigsAsync(
                    new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
                    {
                        [ConfigResource.Topic(topic)] =
                        [
                            new ConfigEntry { Name = "retention.ms", Value = "3600000" }
                        ]
                    });
            }
        });

        await Assert.That(exception).IsNotNull();
        await Assert.That(
            exception.ErrorCode == Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed ||
            exception.ErrorCode == Dekaf.Protocol.ErrorCode.ClusterAuthorizationFailed
        ).IsTrue();
    }

    [Test]
    public async Task AdminClient_WithoutDescribePermission_FailsOnDescribeTopics()
    {
        // Arrange: create topic as admin
        string topic = await kafka.CreateTestTopicAsync();

        // Connect as testuser (no DESCRIBE permission)
        // AdminClientBuilder uses synchronous Build() (connection is established lazily on first operation)
        await using IAdminClient restrictedAdmin = Kafka.CreateAdminClient()
            .WithBootstrapServers(kafka.BootstrapServers)
            .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
            .WithClientId("acl-test-restricted-admin-describe")
            .Build();

        // Act & Assert: describing a topic without DESCRIBE permission reports the per-topic
        // authorization failure on the description rather than failing the whole batch.
        IReadOnlyDictionary<string, TopicDescription> descriptions = await restrictedAdmin.DescribeTopicsAsync([topic]);

        await Assert.That(descriptions.TryGetValue(topic, out TopicDescription? description)).IsTrue();
        await Assert.That(description!.ErrorCode).IsEqualTo(Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed);
    }

    #endregion

    #region ACL Lifecycle

    [Test]
    public async Task AclLifecycle_GrantAndRevoke_EnforcesCorrectly()
    {
        // This test verifies the full lifecycle:
        // 1. No ACL -> denied
        // 2. Grant ACL -> allowed
        // 3. Revoke ACL -> denied again

        string topic = await kafka.CreateTestTopicAsync();

        // Step 1: Verify access is denied without ACLs
        {
            bool denied = false;
            try
            {
                await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                    .WithBootstrapServers(kafka.BootstrapServers)
                    .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
                    .WithClientId("acl-lifecycle-denied-1")
                    .WithAcks(Acks.All)
                    .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                    .BuildAsync();

                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "key",
                    Value = "value"
                }, CancellationToken.None);
            }
            catch (AuthorizationException ex) when (ex.ErrorCode == Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed ||
                ex.ErrorCode == Dekaf.Protocol.ErrorCode.ClusterAuthorizationFailed)
            {
                denied = true;
            }

            await Assert.That(denied).IsTrue();
        }

        // Step 2: Grant WRITE + DESCRIBE ACLs and verify access is allowed
        await using IAdminClient admin = kafka.CreateAdminClient();

        await admin.CreateAclsAsync([
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Write),
            AclBinding.Allow(
                ResourcePattern.Topic(topic),
                AclKafkaContainer.TestPrincipal,
                AclOperation.Describe)
        ]);

        // Wait for ACLs to propagate by polling
        var topicFilter = AclBindingFilter.ForResource(ResourceType.Topic, topic);
        await WaitForAclPropagationAsync(admin, topicFilter, expectedCount: 2);

        {
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(kafka.BootstrapServers)
                .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
                .WithClientId("acl-lifecycle-allowed")
                .WithAcks(Acks.All)
                .WithIdempotence(false)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            RecordMetadata metadata = await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value"
            }, CancellationToken.None);

            await Assert.That(metadata.Offset).IsGreaterThanOrEqualTo(0);
        }

        // Step 3: Revoke ACLs and verify access is denied again
        var filter = new AclBindingFilter
        {
            ResourceType = ResourceType.Topic,
            ResourceName = topic,
            Principal = AclKafkaContainer.TestPrincipal
        };
        await admin.DeleteAclsAsync([filter]);

        // Wait for ACL deletion to propagate by polling
        await WaitForAclDeletionAsync(admin, topicFilter);

        {
            bool deniedAgain = false;
            try
            {
                // Create a fresh producer to avoid cached authorization state from step 2
                await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                    .WithBootstrapServers(kafka.BootstrapServers)
                    .WithSaslPlain(AclKafkaContainer.TestUsername, AclKafkaContainer.TestPassword)
                    .WithClientId("acl-lifecycle-denied-2")
                    .WithAcks(Acks.All)
                    .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                    .BuildAsync();

                await producer.ProduceAsync(new ProducerMessage<string, string>
                {
                    Topic = topic,
                    Key = "key",
                    Value = "value"
                }, CancellationToken.None);
            }
            catch (AuthorizationException ex) when (ex.ErrorCode == Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed ||
                ex.ErrorCode == Dekaf.Protocol.ErrorCode.ClusterAuthorizationFailed)
            {
                deniedAgain = true;
            }

            await Assert.That(deniedAgain).IsTrue();
        }
    }

    #endregion
}
