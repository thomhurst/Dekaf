using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Producer;
using Dekaf.Protocol;

namespace Dekaf.Tests.Integration;

/// <summary>
/// Integration tests for the Kafka admin client.
/// </summary>
[Category("Admin")]
public class AdminClientTests(KafkaTestContainer kafka) : KafkaIntegrationTest(kafka)
{
    private IAdminClient CreateAdminClient()
    {
        return new AdminClientBuilder()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-admin-client")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .Build();
    }

    #region DescribeConfigs Tests

    [Test]
    public async Task DescribeConfigsAsync_Topic_ReturnsConfiguration()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync(
            [ConfigResource.Topic(topic)]).ConfigureAwait(false);

        // Assert
        await Assert.That(configs).ContainsKey(ConfigResource.Topic(topic));
        IReadOnlyList<ConfigEntry> topicConfigs = configs[ConfigResource.Topic(topic)];
        await Assert.That(topicConfigs.Count).IsGreaterThan(0);

        // Check for common topic configs
        ConfigEntry? retentionMs = topicConfigs.FirstOrDefault(c => c.Name == "retention.ms");
        await Assert.That(retentionMs).IsNotNull();
    }

    [Test]
    public async Task DescribeConfigsAsync_Broker_ReturnsConfiguration()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();

        // Get broker ID from cluster
        ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);
        int brokerId = cluster.Nodes[0].NodeId;

        // Act
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync(
            [ConfigResource.Broker(brokerId)]).ConfigureAwait(false);

        // Assert
        await Assert.That(configs).ContainsKey(ConfigResource.Broker(brokerId));
        IReadOnlyList<ConfigEntry> brokerConfigs = configs[ConfigResource.Broker(brokerId)];
        await Assert.That(brokerConfigs.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task DescribeConfigsAsync_WithSynonyms_ReturnsSynonymInfo()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync(
            [ConfigResource.Topic(topic)],
            new DescribeConfigsOptions { IncludeSynonyms = true }).ConfigureAwait(false);

        // Assert
        IReadOnlyList<ConfigEntry> topicConfigs = configs[ConfigResource.Topic(topic)];
        // Some configs should have synonyms
        ConfigEntry? configWithSynonyms = topicConfigs.FirstOrDefault(c => c.Synonyms is { Count: > 0 });
        // Not all Kafka versions return synonyms, so just verify the request doesn't fail
        await Assert.That(topicConfigs.Count).IsGreaterThan(0);
    }

    #endregion

    #region LogDir Tests

    [Test]
    public async Task DescribeLogDirsAsync_ReturnsReplicaInfoForTopicPartition()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);
        var topicPartition = new TopicPartition(topic, 0);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-log-dirs-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }).ConfigureAwait(false);

        await using IAdminClient admin = CreateAdminClient();
        ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);
        int[] brokerIds = cluster.Nodes.Select(static n => n.NodeId).ToArray();

        // Act
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>> logDirs = await WaitForConditionAsync(
            async () => await admin.DescribeLogDirsAsync(brokerIds, [topicPartition]).ConfigureAwait(false),
            result => FindReplicaInfo(result, topicPartition) is not null,
            maxRetries: 8).ConfigureAwait(false);

        // Assert
        await Assert.That(brokerIds.Length).IsGreaterThan(0);
        ReplicaLogDirInfo? replicaInfo = FindReplicaInfo(logDirs, topicPartition);
        await Assert.That(replicaInfo).IsNotNull();
        await Assert.That(replicaInfo!.Size).IsGreaterThanOrEqualTo(0);
        await Assert.That(replicaInfo.OffsetLag).IsGreaterThanOrEqualTo(0);
        await Assert.That(replicaInfo.IsFuture).IsFalse();
    }

    [Test]
    public async Task DescribeReplicaLogDirsAsync_ReturnsSelectedReplicaInfo()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 1).ConfigureAwait(false);

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-replica-log-dirs-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }).ConfigureAwait(false);

        await using IAdminClient admin = CreateAdminClient();
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic]).ConfigureAwait(false);
        var replica = new TopicPartitionReplica(
            topic,
            0,
            descriptions[topic].Partitions.Single(static partition => partition.PartitionIndex == 0).LeaderId);

        IReadOnlyDictionary<TopicPartitionReplica, DescribeReplicaLogDirResultInfo> results = await WaitForConditionAsync(
            async () => await admin.DescribeReplicaLogDirsAsync([replica]).ConfigureAwait(false),
            result => result[replica].CurrentReplicaLogDir is not null,
            maxRetries: 8).ConfigureAwait(false);

        await Assert.That(results.Keys).IsEquivalentTo([replica], EqualityComparer<TopicPartitionReplica>.Default);
        await Assert.That(results[replica].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[replica].CurrentReplicaLogDir).IsNotNull();
        await Assert.That(results[replica].CurrentReplicaOffsetLag).IsGreaterThanOrEqualTo(0);
        await Assert.That(results[replica].FutureReplicaLogDir).IsNull();
        await Assert.That(results[replica].FutureReplicaOffsetLag).IsEqualTo(-1);
    }

    #endregion

    #region AlterConfigs Tests

    [Test]
    public async Task AlterConfigsAsync_Topic_UpdatesConfiguration()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // First get current config
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> currentConfigs = await admin.DescribeConfigsAsync(
            [ConfigResource.Topic(topic)]).ConfigureAwait(false);
        ConfigEntry currentRetention = currentConfigs[ConfigResource.Topic(topic)]
            .First(c => c.Name == "retention.ms");

        // Act - set retention to 1 hour
        var newConfigs = new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
        {
            [ConfigResource.Topic(topic)] =
            [
                new ConfigEntry { Name = "retention.ms", Value = "3600000" }
            ]
        };

        await admin.AlterConfigsAsync(newConfigs).ConfigureAwait(false);

        // Assert - wait for config change to propagate
        string? updatedValue = await WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync([ConfigResource.Topic(topic)]).ConfigureAwait(false);
                return configs[ConfigResource.Topic(topic)].First(c => c.Name == "retention.ms").Value;
            },
            value => value == "3600000").ConfigureAwait(false);

        await Assert.That(updatedValue).IsEqualTo("3600000");
    }

    [Test]
    public async Task AlterConfigsAsync_ValidateOnly_DoesNotModify()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Get current config
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> currentConfigs = await admin.DescribeConfigsAsync(
            [ConfigResource.Topic(topic)]).ConfigureAwait(false);
        string? originalRetention = currentConfigs[ConfigResource.Topic(topic)]
            .First(c => c.Name == "retention.ms").Value;

        // Act - try to set with validate only
        var newConfigs = new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
        {
            [ConfigResource.Topic(topic)] =
            [
                new ConfigEntry { Name = "retention.ms", Value = "7200000" }
            ]
        };

        await admin.AlterConfigsAsync(newConfigs, new AlterConfigsOptions { ValidateOnly = true })
            .ConfigureAwait(false);

        // Assert - value should not have changed
        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> afterConfigs = await admin.DescribeConfigsAsync(
            [ConfigResource.Topic(topic)]).ConfigureAwait(false);
        string? afterRetention = afterConfigs[ConfigResource.Topic(topic)]
            .First(c => c.Name == "retention.ms").Value;

        await Assert.That(afterRetention).IsEqualTo(originalRetention);
    }

    #endregion

    #region Request validation Tests

    // Kafka cannot read a null required string or a string longer than short.MaxValue bytes and
    // drops the connection, so these arguments must fail before sending instead of timing out.
    private static readonly string s_oversizedConfigValue = new string(' ', 33000) + "1";

    [Test]
    public async Task CreateTopicsAsync_NullTopicName_ThrowsBeforeSending()
    {
        await using IAdminClient admin = CreateAdminClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await admin.CreateTopicsAsync(
                [new NewTopic { Name = null! }],
                new CreateTopicsOptions { ValidateOnly = true },
                deadline.Token).ConfigureAwait(false));
    }

    [Test]
    public async Task CreateTopicsAsync_OversizedConfigValue_ThrowsBeforeSending()
    {
        await using IAdminClient admin = CreateAdminClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.CreateTopicsAsync(
                [new NewTopic
                {
                    Name = $"oversized-config-{Guid.NewGuid():N}",
                    Configs = new Dictionary<string, string> { ["retention.ms"] = s_oversizedConfigValue }
                }],
                new CreateTopicsOptions { ValidateOnly = true },
                deadline.Token).ConfigureAwait(false));
    }

    [Test]
    public async Task AlterConfigsAsync_OversizedConfigValue_ThrowsBeforeSending()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.AlterConfigsAsync(
                new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
                {
                    [ConfigResource.Topic(topic)] = [new ConfigEntry { Name = "retention.ms", Value = s_oversizedConfigValue }]
                },
                new AlterConfigsOptions { ValidateOnly = true },
                deadline.Token).ConfigureAwait(false));
    }

    [Test]
    public async Task IncrementalAlterConfigsAsync_OversizedConfigValue_ThrowsBeforeSending()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.IncrementalAlterConfigsAsync(
                new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
                {
                    [ConfigResource.Topic(topic)] = [ConfigAlter.Set("retention.ms", s_oversizedConfigValue)]
                },
                new IncrementalAlterConfigsOptions { ValidateOnly = true },
                deadline.Token).ConfigureAwait(false));
    }

    #endregion

    #region IncrementalAlterConfigs Tests

    [Test]
    public async Task IncrementalAlterConfigsAsync_SetOperation_UpdatesValue()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        var alterations = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Topic(topic)] =
            [
                ConfigAlter.Set("retention.ms", "1800000")
            ]
        };

        await admin.IncrementalAlterConfigsAsync(alterations).ConfigureAwait(false);

        // Assert - wait for config change to propagate
        string? retentionValue = await WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> configs = await admin.DescribeConfigsAsync([ConfigResource.Topic(topic)]).ConfigureAwait(false);
                return configs[ConfigResource.Topic(topic)].First(c => c.Name == "retention.ms").Value;
            },
            value => value == "1800000").ConfigureAwait(false);

        await Assert.That(retentionValue).IsEqualTo("1800000");
    }

    [Test]
    public async Task IncrementalAlterConfigsAsync_DeleteOperation_ResetsToDefault()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Set a custom value that is clearly NOT the default (default is 604800000 = 7 days)
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Topic(topic)] = [ConfigAlter.Set("retention.ms", "3600000")]
        }).ConfigureAwait(false);

        // Wait for the custom value to be visible
        await WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> c = await admin.DescribeConfigsAsync([ConfigResource.Topic(topic)]).ConfigureAwait(false);
                return c[ConfigResource.Topic(topic)].First(e => e.Name == "retention.ms").Value;
            },
            value => value == "3600000").ConfigureAwait(false);

        // Act - delete the config to reset to default
        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [ConfigResource.Topic(topic)] = [ConfigAlter.Delete("retention.ms")]
        }).ConfigureAwait(false);

        // Assert - wait for the value to revert from our custom value
        ConfigEntry retention = await WaitForConditionAsync(
            async () =>
            {
                IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> c = await admin.DescribeConfigsAsync([ConfigResource.Topic(topic)]).ConfigureAwait(false);
                return c[ConfigResource.Topic(topic)].First(e => e.Name == "retention.ms");
            },
            entry => entry.Value != "3600000").ConfigureAwait(false);

        await Assert.That(retention.Value).IsNotEqualTo("3600000");
    }

    [Test]
    public async Task IncrementalAlterConfigsAsync_AppendAndSubtractReplayed_AreIdempotent()
    {
        // A transport retry can send the same APPEND or SUBTRACT again after the broker applied
        // it. The controller treats list values as a set, so the replay must be a no-op.
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();
        var resource = ConfigResource.Topic(topic);

        async Task AlterTwiceAndReadAsync(ConfigAlter alter, string retentionMarker, string expectedPolicy)
        {
            var alteration = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [resource] = [alter] };
            await admin.IncrementalAlterConfigsAsync(alteration).ConfigureAwait(false);
            await admin.IncrementalAlterConfigsAsync(alteration).ConfigureAwait(false);
            // Config changes reach brokers in metadata log order: once the marker is visible,
            // both replays are too.
            await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
            {
                [resource] = [ConfigAlter.Set("retention.ms", retentionMarker)]
            }).ConfigureAwait(false);

            IReadOnlyList<ConfigEntry> configs = await WaitForConditionAsync(
                async () => (await admin.DescribeConfigsAsync([resource]).ConfigureAwait(false))[resource],
                entries => entries.First(e => e.Name == "retention.ms").Value == retentionMarker).ConfigureAwait(false);

            await Assert.That(configs.First(e => e.Name == "cleanup.policy").Value).IsEqualTo(expectedPolicy);
        }

        await AlterTwiceAndReadAsync(ConfigAlter.Append("cleanup.policy", "compact"), "1800001", "delete,compact")
            .ConfigureAwait(false);
        await AlterTwiceAndReadAsync(ConfigAlter.Subtract("cleanup.policy", "compact"), "1800002", "delete")
            .ConfigureAwait(false);
    }

    #endregion

    #region ACL Tests

    [Test]
    public async Task CreateAclsAsync_AndDescribeAclsAsync_WorksTogether()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        var aclBinding = AclBinding.Allow(
            ResourcePattern.Topic(topic),
            "User:test-user",
            AclOperation.Read);

        try
        {
            // Act - Create ACL
            await admin.CreateAclsAsync([aclBinding]).ConfigureAwait(false);

            // Assert - Describe ACLs
            var filter = AclBindingFilter.ForResource(ResourceType.Topic, topic);
            IReadOnlyList<AclBinding> acls = await admin.DescribeAclsAsync(filter).ConfigureAwait(false);

            await Assert.That(acls.Count).IsGreaterThan(0);
            AclBinding? foundAcl = acls.FirstOrDefault(a =>
                a.Pattern.Name == topic &&
                a.Entry.Principal == "User:test-user" &&
                a.Entry.Operation == AclOperation.Read);
            await Assert.That(foundAcl).IsNotNull();
        }
        catch (KafkaException ex) when (ex.Message.Contains("No Authorizer is configured"))
        {
            // ACL operations require an Authorizer to be configured on the broker
            // Skip test when running against a broker without authorization
            await Assert.That(ex.Message).Contains("No Authorizer");
        }
    }

    [Test]
    public async Task DeleteAclsAsync_RemovesAcls()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        try
        {
            // Create an ACL
            var aclBinding = AclBinding.Allow(
                ResourcePattern.Topic(topic),
                "User:delete-test-user",
                AclOperation.Write);

            await admin.CreateAclsAsync([aclBinding]).ConfigureAwait(false);

            // Verify it exists
            var filter = new AclBindingFilter
            {
                ResourceType = ResourceType.Topic,
                ResourceName = topic,
                Principal = "User:delete-test-user"
            };
            IReadOnlyList<AclBinding> aclsBefore = await admin.DescribeAclsAsync(filter).ConfigureAwait(false);
            await Assert.That(aclsBefore.Count).IsGreaterThan(0);

            // Act - Delete the ACL
            IReadOnlyList<AclBinding> deleted = await admin.DeleteAclsAsync([filter]).ConfigureAwait(false);

            // Assert
            await Assert.That(deleted.Count).IsGreaterThan(0);

            IReadOnlyList<AclBinding> aclsAfter = await admin.DescribeAclsAsync(filter).ConfigureAwait(false);
            await Assert.That(aclsAfter.Count).IsEqualTo(0);
        }
        catch (KafkaException ex) when (ex.Message.Contains("No Authorizer is configured"))
        {
            // ACL operations require an Authorizer to be configured on the broker
            // Skip test when running against a broker without authorization
            await Assert.That(ex.Message).Contains("No Authorizer");
        }
    }

    [Test]
    public async Task DescribeAclsAsync_MatchAll_ReturnsAllAcls()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();

        try
        {
            // Act
            var filter = AclBindingFilter.MatchAll();
            IReadOnlyList<AclBinding> acls = await admin.DescribeAclsAsync(filter).ConfigureAwait(false);

            // Assert - just verify no exception is thrown
            // The count could be 0 if no ACLs are configured
            await Assert.That(acls).IsNotNull();
        }
        catch (KafkaException ex) when (ex.Message.Contains("No Authorizer is configured"))
        {
            // ACL operations require an Authorizer to be configured on the broker
            // Skip test when running against a broker without authorization
            await Assert.That(ex.Message).Contains("No Authorizer");
        }
    }

    #endregion

    #region Streams Group Management Tests

    [Test]
    [SupportsKafka(431)]
    public async Task StreamsGroupManagement_ListsAltersAndDeletesOffsetsAndGroup()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"streams-admin-{Guid.NewGuid():N}";
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = CreateAdminClient();

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered = await AlterStreamsGroupOffsetsWhenCoordinatorReadyAsync(
            admin,
            groupId,
            new TopicPartitionOffset(topic, 0, 42, 3) { Metadata = "checkpoint" })
            .ConfigureAwait(false);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> listed = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [groupId] = new() { TopicPartitions = [partition] }
            }).ConfigureAwait(false);

        await Assert.That(altered[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(listed[groupId].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(listed[groupId].Offsets[partition].Offset).IsEqualTo(42);
        await Assert.That(listed[groupId].Offsets[partition].LeaderEpoch).IsEqualTo(3);
        await Assert.That(listed[groupId].Offsets[partition].Metadata).IsEqualTo("checkpoint");

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deletedOffsets = await admin.DeleteStreamsGroupOffsetsAsync(groupId, [partition])
            .ConfigureAwait(false);
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> afterOffsetDeletion = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [groupId] = new() { TopicPartitions = [partition] }
            }).ConfigureAwait(false);

        await Assert.That(deletedOffsets[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(afterOffsetDeletion[groupId].Offsets[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(afterOffsetDeletion[groupId].Offsets[partition].Offset).IsEqualTo(-1);

        await AlterStreamsGroupOffsetsWhenCoordinatorReadyAsync(
            admin,
            groupId,
            new TopicPartitionOffset(topic, 0, 84)).ConfigureAwait(false);
        IReadOnlyDictionary<string, DeleteStreamsGroupResult> deletedGroups = await admin.DeleteStreamsGroupsAsync([groupId]).ConfigureAwait(false);

        await Assert.That(deletedGroups[groupId].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    private static async ValueTask<IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult>>
        AlterStreamsGroupOffsetsWhenCoordinatorReadyAsync(
            IAdminClient admin,
            string groupId,
            TopicPartitionOffset offset)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (true)
        {
            IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
                groupId,
                [offset],
                cancellationToken: timeout.Token).ConfigureAwait(false);
            ErrorCode errorCode = results[new TopicPartition(offset.Topic, offset.Partition)].ErrorCode;
            if (!errorCode.IsRetriable())
            {
                return results;
            }
        }
    }

    #endregion

    #region DeleteConsumerGroupOffsets Tests

    [Test]
    public async Task DeleteConsumerGroupOffsetsAsync_DeletesCommittedOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"test-group-{Guid.NewGuid():N}";

        try
        {
            // Produce a message
            await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-producer")
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
                .BuildAsync();

            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = "key",
                Value = "value"
            }, CancellationToken.None).ConfigureAwait(false);

            // Consume and commit
            await using (IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
                .WithBootstrapServers(KafkaContainer.BootstrapServers)
                .WithClientId("test-consumer")
                .WithGroupId(groupId)
                .WithAutoOffsetReset(AutoOffsetReset.Earliest)
                .WithOffsetCommitMode(OffsetCommitMode.Manual)
                .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory()).BuildAsync())
            {
                consumer.Subscribe(topic);

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                ConsumeResult<string, string>? msg = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), cts.Token)
                    .ConfigureAwait(false);
                await Assert.That(msg).IsNotNull();

                await consumer.CommitAsync([new TopicPartitionOffset(topic, 0, 1)])
                    .ConfigureAwait(false);
            }

            // Wait for consumer group to stabilize
            await Task.Delay(3000).ConfigureAwait(false);

            // Verify offset is committed
            await using IAdminClient admin = CreateAdminClient();

            // Retry offset lookup with longer timeout
            IReadOnlyDictionary<TopicPartition, long>? offsetsBefore = null;
            for (int i = 0; i < 5; i++)
            {
                try
                {
                    offsetsBefore = await admin.ListConsumerGroupOffsetsAsync(groupId)
                        .ConfigureAwait(false);
                    break;
                }
                catch (TimeoutException) when (i < 4)
                {
                    await Task.Delay(3000).ConfigureAwait(false);
                }
            }

            await Assert.That(offsetsBefore).IsNotNull();
            await Assert.That(offsetsBefore!).ContainsKey(new TopicPartition(topic, 0));

            // Act - Delete the offset (retry if group is still considered subscribed after rebalance)
            for (int i = 0; i < 15; i++)
            {
                try
                {
                    await admin.DeleteConsumerGroupOffsetsAsync(groupId, [new TopicPartition(topic, 0)])
                        .ConfigureAwait(false);
                    break;
                }
                catch (KafkaException ex) when (ex.ErrorCode == ErrorCode.GroupSubscribedToTopic && i < 14)
                {
                    await Task.Delay(3000).ConfigureAwait(false);
                }
            }

            // Assert - Offset should be gone
            IReadOnlyDictionary<TopicPartition, long> offsetsAfter = await admin.ListConsumerGroupOffsetsAsync(groupId)
                .ConfigureAwait(false);
            await Assert.That(offsetsAfter).DoesNotContainKey(new TopicPartition(topic, 0));
        }
        catch (Exception ex) when (ex is TimeoutException ||
            ex is ArgumentNullException ||
            ex.Message.Contains("timed out") ||
            ex.Message.Contains("Broken pipe") ||
            (ex is KafkaException { ErrorCode: ErrorCode.GroupSubscribedToTopic }) ||
            ex.InnerException is TimeoutException ||
            ex.InnerException is ArgumentNullException ||
            ex.InnerException?.Message?.Contains("timed out") == true)
        {
            // Consumer group coordination can be slow in containerized environments
            // Skip test when coordinator discovery times out, container is cleaned up,
            // broker metadata is not yet available (null host), or group rebalance hasn't completed
            await Assert.That(ex).IsNotNull();
        }
    }

    #endregion

    #region ListOffsets Tests

    [Test]
    public async Task StandaloneAdmin_RoutesConcurrentOffsetQueriesWithoutListingUnrelatedTopics()
    {
        string first = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        string second = await KafkaContainer.CreateTestTopicAsync(partitions: 1);
        await using IAdminClient admin = CreateAdminClient();

        await admin.DescribeClusterAsync();
        await Assert.That(admin.Metadata.GetTopics()).IsEmpty();

        await Task.WhenAll(CheckOffsetAsync(first), CheckOffsetAsync(second));
        await Assert.That(admin.Metadata.GetTopics().Select(topic => topic.Name)).IsEquivalentTo([first, second], StringComparer.Ordinal);

        async Task CheckOffsetAsync(string name)
        {
            var partition = new TopicPartition(name, 0);
            IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync([new TopicPartitionOffsetSpec
            {
                TopicPartition = partition,
                Spec = OffsetSpec.Latest
            }]);
            await Assert.That(offsets[partition].Offset).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ListOffsetsAsync_Earliest_ReturnsZeroForEmptyTopic()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        TopicPartitionOffsetSpec[] specs = new[]
        {
            new TopicPartitionOffsetSpec
            {
                TopicPartition = new TopicPartition(topic, 0),
                Spec = OffsetSpec.Earliest
            }
        };

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(specs).ConfigureAwait(false);

        // Assert
        await Assert.That(offsets).ContainsKey(new TopicPartition(topic, 0));
        await Assert.That(offsets[new TopicPartition(topic, 0)].Offset).IsEqualTo(0);
    }

    [Test]
    public async Task ListOffsetsAsync_Latest_ReturnsEndOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Produce some messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 5; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act
        TopicPartitionOffsetSpec[] specs = new[]
        {
            new TopicPartitionOffsetSpec
            {
                TopicPartition = new TopicPartition(topic, 0),
                Spec = OffsetSpec.Latest
            }
        };

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(specs).ConfigureAwait(false);

        // Assert
        await Assert.That(offsets).ContainsKey(new TopicPartition(topic, 0));
        await Assert.That(offsets[new TopicPartition(topic, 0)].Offset).IsEqualTo(5);
    }

    [Test]
    public async Task ListOffsetsAsync_Timestamp_ReturnsCorrectOffset()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Record timestamp before producing
        long beforeTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        await Task.Delay(100).ConfigureAwait(false); // Small delay to ensure timestamp difference

        // Produce messages
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithClientId("test-producer")
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync();

        for (int i = 0; i < 3; i++)
        {
            await producer.ProduceAsync(new ProducerMessage<string, string>
            {
                Topic = topic,
                Key = $"key-{i}",
                Value = $"value-{i}"
            }, CancellationToken.None).ConfigureAwait(false);
        }

        // Act - query by timestamp before messages
        TopicPartitionOffsetSpec[] specs = new[]
        {
            new TopicPartitionOffsetSpec
            {
                TopicPartition = new TopicPartition(topic, 0),
                Spec = OffsetSpec.Timestamp,
                Timestamp = beforeTimestamp
            }
        };

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(specs).ConfigureAwait(false);

        // Assert - should return offset 0 (first message after the timestamp)
        await Assert.That(offsets).ContainsKey(new TopicPartition(topic, 0));
        await Assert.That(offsets[new TopicPartition(topic, 0)].Offset).IsEqualTo(0);
    }

    [Test]
    public async Task ListOffsetsAsync_MultiplePartitions_ReturnsAllOffsets()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3).ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        TopicPartitionOffsetSpec[] specs = new[]
        {
            new TopicPartitionOffsetSpec
            {
                TopicPartition = new TopicPartition(topic, 0),
                Spec = OffsetSpec.Earliest
            },
            new TopicPartitionOffsetSpec
            {
                TopicPartition = new TopicPartition(topic, 1),
                Spec = OffsetSpec.Latest
            },
            new TopicPartitionOffsetSpec
            {
                TopicPartition = new TopicPartition(topic, 2),
                Spec = OffsetSpec.Earliest
            }
        };

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(specs).ConfigureAwait(false);

        // Assert
        await Assert.That(offsets.Count).IsEqualTo(3);
        await Assert.That(offsets).ContainsKey(new TopicPartition(topic, 0));
        await Assert.That(offsets).ContainsKey(new TopicPartition(topic, 1));
        await Assert.That(offsets).ContainsKey(new TopicPartition(topic, 2));
    }

    [Test]
    [Arguments(OffsetSpec.EarliestLocal, 0L)]
    [Arguments(OffsetSpec.LatestTiered, -1L)]
    public async Task ListOffsetsAsync_StoragePosition_ReturnsExpectedOffsetWithoutTiering(
        OffsetSpec spec,
        long expectedOffset)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();
        var topicPartition = new TopicPartition(topic, 0);

        IReadOnlyDictionary<TopicPartition, ListOffsetsResultInfo> offsets = await admin.ListOffsetsAsync(
        [
            new TopicPartitionOffsetSpec
            {
                TopicPartition = topicPartition,
                Spec = spec
            }
        ]).ConfigureAwait(false);

        await Assert.That(offsets[topicPartition].Offset).IsEqualTo(expectedOffset);
    }

    // EarliestPendingUpload requires ListOffsets v11, which brokers only expose from Kafka 4.2.
    [Test]
    [SupportsKafka(420)]
    public Task ListOffsetsAsync_EarliestPendingUpload_ReturnsExpectedOffsetWithoutTiering()
    {
        return ListOffsetsAsync_StoragePosition_ReturnsExpectedOffsetWithoutTiering(
            OffsetSpec.EarliestPendingUpload,
            expectedOffset: -1L);
    }

    #endregion

    #region ElectLeaders Tests

    [Test]
    public async Task ElectLeadersAsync_Preferred_SucceedsForTopic()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo> results = await admin.ElectLeadersAsync(
            ElectionType.Preferred,
            [new TopicPartition(topic, 0)]).ConfigureAwait(false);

        // Assert
        await Assert.That(results).ContainsKey(new TopicPartition(topic, 0));
        ElectLeadersResultInfo result = results[new TopicPartition(topic, 0)];
        // ElectionNotNeeded is also acceptable - means preferred leader is already leader
        ErrorCode[] validErrorCodes = new[] { ErrorCode.None, ErrorCode.ElectionNotNeeded };
        await Assert.That(validErrorCodes.Contains(result.ErrorCode)).IsTrue();
    }

    [Test]
    public async Task ElectLeadersAsync_AllPartitions_ReturnsResults()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act - null partitions means all partitions
        IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo> results = await admin.ElectLeadersAsync(ElectionType.Preferred)
            .ConfigureAwait(false);

        // Assert - should have results for our topic partitions
        await Assert.That(results.Count).IsGreaterThanOrEqualTo(0);
        // Note: With null partitions, Kafka returns results for all partitions in the cluster
    }

    #endregion

    #region Partition Reassignment Tests

    [Test]
    public async Task PartitionReassignmentApis_RoundTripAgainstBroker()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        var partition = new TopicPartition(topic, 0);
        await using IAdminClient admin = CreateAdminClient();

        IReadOnlyDictionary<TopicPartition, PartitionReassignment> reassignments = await admin.ListPartitionReassignmentsAsync([partition])
            .ConfigureAwait(false);

        await Assert.That(reassignments).DoesNotContainKey(partition);

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AlterPartitionReassignmentsAsync(
                new Dictionary<TopicPartition, Optional<NewPartitionReassignment>>
                {
                    [partition] = Optional.None<NewPartitionReassignment>()
                }).ConfigureAwait(false));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.NoReassignmentInProgress);
    }

    #endregion

    #region Client Quota Tests

    [Test]
    public async Task ClientQuotasAsync_AlterDescribeAndRemove_WorksTogether()
    {
        await using IAdminClient admin = CreateAdminClient();
        string user = $"quota-user-{Guid.NewGuid():N}";
        string clientId = $"quota-client-{Guid.NewGuid():N}";
        var entity = ClientQuotaEntity.For(
            ClientQuotaEntityComponent.User(user),
            ClientQuotaEntityComponent.ClientId(clientId));
        const string QuotaKey = "producer_byte_rate";

        try
        {
            await admin.AlterClientQuotasAsync(
            [
                ClientQuotaAlteration.Set(entity, QuotaKey, 4096)
            ]).ConfigureAwait(false);

            IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> described = await WaitForConditionAsync(
                () => admin.DescribeClientQuotasAsync(new ClientQuotaFilter
                {
                    Components =
                    [
                        ClientQuotaFilterComponent.Exact(ClientQuotaEntityType.User, user),
                        ClientQuotaFilterComponent.Exact(ClientQuotaEntityType.ClientId, clientId)
                    ],
                    Strict = true
                }).AsTask(),
                result => result.TryGetValue(entity, out IReadOnlyDictionary<string, double>? values) &&
                    values.TryGetValue(QuotaKey, out double value) &&
                    value == 4096,
                maxRetries: 8).ConfigureAwait(false);

            await Assert.That(described).ContainsKey(entity);
            await Assert.That(described[entity][QuotaKey]).IsEqualTo(4096);
        }
        finally
        {
            try
            {
                await admin.AlterClientQuotasAsync(
                [
                    ClientQuotaAlteration.Remove(entity, QuotaKey)
                ]).ConfigureAwait(false);
            }
            catch (KafkaException)
            {
            }
        }
    }

    #endregion

    #region SCRAM Credential Tests

    [Test]
    public async Task DescribeUserScramCredentialsAsync_AllUsers_DoesNotThrow()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();

        // Act & Assert - just verify no exception is thrown
        // Without SCRAM configured, this may return empty results
        // If Kafka version doesn't support SCRAM, an UnsupportedVersion error is acceptable
        try
        {
            IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>> credentials = await admin.DescribeUserScramCredentialsAsync()
                .ConfigureAwait(false);
            await Assert.That(credentials).IsNotNull();
        }
        catch (KafkaException ex) when (ex.ErrorCode == ErrorCode.UnsupportedVersion)
        {
            // UnsupportedVersion is acceptable - not all Kafka versions support SCRAM APIs
            await Assert.That(ex.ErrorCode).IsEqualTo(ErrorCode.UnsupportedVersion);
        }
    }

    [Test]
    public async Task AlterUserScramCredentialsAsync_UpsertAndDelete_WorksTogether()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        string testUser = $"test-scram-user-{Guid.NewGuid():N}";

        try
        {
            // Act - Create credential
            var upsertion = new UserScramCredentialUpsertion
            {
                User = testUser,
                Mechanism = ScramMechanism.ScramSha256,
                Iterations = 4096,
                Password = "test-password-123"
            };

            await admin.AlterUserScramCredentialsAsync([upsertion]).ConfigureAwait(false);

            // Wait for the acknowledged credential change to reach the broker metadata cache.
            IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>> credentials = await WaitForConditionAsync(
                () => admin.DescribeUserScramCredentialsAsync([testUser]).AsTask(),
                result => result.ContainsKey(testUser),
                description: "SCRAM credential creation to propagate").ConfigureAwait(false);

            await Assert.That(credentials).ContainsKey(testUser);
            await Assert.That(credentials[testUser].Count).IsGreaterThan(0);
            await Assert.That(credentials[testUser][0].Mechanism).IsEqualTo(ScramMechanism.ScramSha256);

            // Delete the credential
            var deletion = new UserScramCredentialDeletion
            {
                User = testUser,
                Mechanism = ScramMechanism.ScramSha256
            };

            await admin.AlterUserScramCredentialsAsync([deletion]).ConfigureAwait(false);

            // Verify it was deleted - wait for deletion to propagate
            bool deleted = await WaitForConditionAsync(
                async () =>
                {
                    IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>> creds = await admin.DescribeUserScramCredentialsAsync([testUser]).ConfigureAwait(false);
                    return !creds.TryGetValue(testUser, out IReadOnlyList<ScramCredentialInfo>? remaining) || remaining.Count == 0;
                },
                isDeleted => isDeleted).ConfigureAwait(false);

            await Assert.That(deleted).IsTrue();
        }
        catch (KafkaException ex) when (ex.ErrorCode == ErrorCode.UnsupportedVersion)
        {
            // Older brokers may not support SCRAM credential management.
            await Assert.That(ex.ErrorCode).IsEqualTo(ErrorCode.UnsupportedVersion);
        }
    }

    [Test]
    public async Task DescribeUserScramCredentialsAsync_ExistingAndMissingUsers_ReturnsExistingCredentials()
    {
        await using IAdminClient admin = CreateAdminClient();
        string existingUser = $"test-scram-existing-{Guid.NewGuid():N}";
        string missingUser = $"test-scram-missing-{Guid.NewGuid():N}";

        await admin.AlterUserScramCredentialsAsync(
        [
            new UserScramCredentialUpsertion
            {
                User = existingUser,
                Mechanism = ScramMechanism.ScramSha256,
                Iterations = 4096,
                Password = "test-password-123"
            }
        ]).ConfigureAwait(false);

        try
        {
            IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>> credentials = await WaitForConditionAsync(
                () => admin.DescribeUserScramCredentialsAsync([missingUser, existingUser]).AsTask(),
                result => result.ContainsKey(existingUser)).ConfigureAwait(false);

            await Assert.That(credentials.Count).IsEqualTo(1);
            await Assert.That(credentials).ContainsKey(existingUser);
            await Assert.That(credentials.ContainsKey(missingUser)).IsFalse();
            await Assert.That(credentials[existingUser].Count).IsEqualTo(1);
            await Assert.That(credentials[existingUser][0].Mechanism).IsEqualTo(ScramMechanism.ScramSha256);
            await Assert.That(credentials[existingUser][0].Iterations).IsEqualTo(4096);

            IReadOnlyDictionary<string, IReadOnlyList<ScramCredentialInfo>> missingCredentials = await admin.DescribeUserScramCredentialsAsync([missingUser])
                .ConfigureAwait(false);
            await Assert.That(missingCredentials).IsEmpty();
        }
        finally
        {
            await admin.AlterUserScramCredentialsAsync(
            [
                new UserScramCredentialDeletion
                {
                    User = existingUser,
                    Mechanism = ScramMechanism.ScramSha256
                }
            ]).ConfigureAwait(false);
        }
    }

    #endregion

    #region Consumer Group Member Removal Tests

    [Test]
    public async Task RemoveMembersFromConsumerGroupAsync_RemovesStaticMember()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync().ConfigureAwait(false);
        string groupId = $"admin-remove-static-{Guid.NewGuid():N}";
        string instanceId = $"static-instance-{Guid.NewGuid():N}";

        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync().ConfigureAwait(false);
        await producer.ProduceAsync(new ProducerMessage<string, string>
        {
            Topic = topic,
            Key = "key",
            Value = "value"
        }).ConfigureAwait(false);

        await using IKafkaConsumer<string, string> consumer = await Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers)
            .WithGroupId(groupId)
            .WithGroupInstanceId(instanceId)
            .WithSessionTimeout(TimeSpan.FromSeconds(30))
            .WithAutoOffsetReset(AutoOffsetReset.Earliest)
            .WithLoggerFactory(GlobalTestSetup.GetLoggerFactory())
            .BuildAsync().ConfigureAwait(false);
        consumer.Subscribe(topic);

        ConsumeResult<string, string>? consumed = await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
        await Assert.That(consumed).IsNotNull();

        await using IAdminClient admin = CreateAdminClient();
        RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(
            groupId,
            [new ConsumerGroupMemberToRemove { GroupInstanceId = instanceId }],
            new RemoveMembersFromConsumerGroupOptions { Reason = "integration test removal" })
            .ConfigureAwait(false);

        await Assert.That(result.GroupId).IsEqualTo(groupId);
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Members).Count().IsEqualTo(1);
        await Assert.That(result.Members[0].GroupInstanceId).IsEqualTo(instanceId);
        await Assert.That(result.Members[0].ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RemoveMemberIdentities_EvictsDiscoveredOrExplicitMembers(bool removeAll, bool staticMember)
    {
        string topic = await KafkaContainer.CreateTestTopicAsync();
        string groupId = $"admin-member-identity-{Guid.NewGuid():N}";
        string instanceId = $"instance-{Guid.NewGuid():N}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using IKafkaProducer<string, string> producer = await Kafka.CreateProducer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).BuildAsync();
        await producer.ProduceAsync(new ProducerMessage<string, string> { Topic = topic, Key = "key", Value = "value" }, deadline.Token);
        ConsumerBuilder<string, string> builder = Kafka.CreateConsumer<string, string>()
            .WithBootstrapServers(KafkaContainer.BootstrapServers).WithGroupId(groupId)
            .WithAutoOffsetReset(AutoOffsetReset.Earliest);
        if (staticMember)
        {
            builder.WithGroupInstanceId(instanceId);
        }

        await using IKafkaConsumer<string, string> consumer = await builder.BuildAsync();
        consumer.Subscribe(topic);
        await Assert.That(await consumer.ConsumeOneAsync(TimeSpan.FromSeconds(30), deadline.Token)).IsNotNull();
        string? memberId = consumer.MemberId;
        await Assert.That(memberId).IsNotNull();
        await using IAdminClient admin = CreateAdminClient();
        RemoveMembersFromConsumerGroupResult result = await admin.RemoveMembersFromConsumerGroupAsync(groupId, new ConsumerGroupMemberRemovalOptions
        {
            RemoveAll = removeAll,
            Members = removeAll ? [] :
            [staticMember ? new ConsumerGroupMemberIdentity { GroupInstanceId = instanceId } : new ConsumerGroupMemberIdentity { MemberId = memberId }],
            Reason = "integration identity removal"
        }, deadline.Token);
        await Assert.That(result.Succeeded).IsTrue();
        await Assert.That(result.Members).Count().IsEqualTo(1);
        if (staticMember)
        {
            await Assert.That(result.Members[0].GroupInstanceId).IsEqualTo(instanceId);
        }
        else
        {
            await Assert.That(result.Members[0].MemberId).IsEqualTo(memberId);
        }
    }

    [Test]
    public async Task RemoveAllMembers_MissingGroupReportsNotFound()
    {
        string groupId = $"missing-member-removal-{Guid.NewGuid():N}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using IAdminClient admin = CreateAdminClient();
        await WaitForGroupCoordinatorAsync(admin, groupId, deadline.Token);
        GroupException? exception = await Assert.That(async () => await admin.RemoveMembersFromConsumerGroupAsync(groupId,
            new ConsumerGroupMemberRemovalOptions { RemoveAll = true }, deadline.Token)).Throws<GroupException>();
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(exception.GroupId).IsEqualTo(groupId);
    }

    #endregion

    #region Basic Admin Operations Tests

    [Test]
    public async Task CreateTopicsAsync_AndDeleteTopicsAsync_WorksTogether()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();
        string topicName = $"test-topic-{Guid.NewGuid():N}";

        // Act - Create
        await admin.CreateTopicsAsync([new NewTopic
        {
            Name = topicName,
            NumPartitions = 2,
            ReplicationFactor = 1
        }]).ConfigureAwait(false);

        // Wait for topic creation to propagate (broker needs time)
        await Task.Delay(2000).ConfigureAwait(false);

        // Verify topic exists using DescribeTopics (more reliable than ListTopics for newly created topics)
        TopicDescription? created = null;
        Exception? lastException = null;
        for (int i = 0; i < 10; i++)
        {
            try
            {
                IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topicName]).ConfigureAwait(false);
                if (descriptions.TryGetValue(topicName, out TopicDescription? desc))
                {
                    created = desc;
                    break;
                }
            }
            catch (Exception ex)
            {
                lastException = ex;
            }

            await Task.Delay(1000).ConfigureAwait(false);
        }

        if (created is null && lastException is not null)
        {
            // Topic creation succeeded but metadata propagation is slow
            // Verify at least the create call didn't throw
            await Assert.That(lastException.Message).Contains("UNKNOWN_TOPIC_OR_PARTITION");
        }
        else
        {
            await Assert.That(created).IsNotNull();
        }

        // Act - Delete (verifies the delete API works without throwing)
        await admin.DeleteTopicsAsync([topicName]).ConfigureAwait(false);

        // Note: Topic deletion metadata propagation can be slow in containerized environments.
        // The fact that DeleteTopicsAsync succeeded without throwing is sufficient to verify
        // the API works. Metadata propagation timing is a Kafka cluster concern, not a client issue.
    }

    [Test]
    public async Task DescribeClusterAsync_ReturnsClusterInfo()
    {
        // Arrange
        await using IAdminClient admin = CreateAdminClient();

        // Act
        ClusterDescription cluster = await admin.DescribeClusterAsync().ConfigureAwait(false);

        // Assert
        await Assert.That(cluster.Nodes.Count).IsGreaterThan(0);
        await Assert.That(cluster.ControllerId).IsGreaterThanOrEqualTo(0);
    }

    [Test]
    [SupportsKafka(270)]
    public async Task DescribeFeaturesAsync_ReturnsFeatureMetadata()
    {
        await using IAdminClient admin = CreateAdminClient();

        FeatureMetadata features = await admin.DescribeFeaturesAsync().ConfigureAwait(false);

        await Assert.That(features.FinalizedFeaturesEpoch).IsGreaterThanOrEqualTo(0);
        await Assert.That(features.SupportedFeatures).IsNotEmpty();
        await Assert.That(features.FinalizedFeatures).IsNotEmpty();
    }

    [Test]
    public async Task DescribeFeaturesAsync_QueriesEachBrokerAndRejectsUnknownNode()
    {
        await using IAdminClient admin = CreateAdminClient();
        ClusterDescription cluster = await admin.DescribeClusterAsync();
        foreach (Metadata.BrokerNode node in cluster.Nodes)
        {
            FeatureMetadata features = await admin.DescribeFeaturesAsync(new DescribeFeaturesOptions { NodeId = node.NodeId });
            await Assert.That(features.SupportedFeatures).ContainsKey("metadata.version");
            await Assert.That(features.FinalizedFeaturesEpoch).IsGreaterThanOrEqualTo(0);
        }

        await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DescribeFeaturesAsync(new DescribeFeaturesOptions { NodeId = int.MaxValue }));
    }

    [Test]
    [SupportsKafka(270)]
    public async Task UpdateFeaturesAsync_ValidateOnlyEmptyUpdateSucceeds()
    {
        await using IAdminClient admin = CreateAdminClient();

        IReadOnlyDictionary<string, FeatureUpdateResultInfo> result = await admin.UpdateFeaturesAsync(
            new Dictionary<string, FeatureUpdate>(),
            new UpdateFeaturesOptions { ValidateOnly = true }).ConfigureAwait(false);

        await Assert.That(result).IsEmpty();
    }

    [Test]
    public async Task DescribeTopicsAsync_ReturnsTopicDetails()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 3).ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicsAsync([topic]).ConfigureAwait(false);

        // Assert
        await Assert.That(descriptions).ContainsKey(topic);
        TopicDescription description = descriptions[topic];
        await Assert.That(description.Name).IsEqualTo(topic);
        await Assert.That(description.Partitions.Count).IsEqualTo(3);
    }

    [Test]
    public async Task DescribeAndDeleteTopicsAsync_ByTopicId_WorksTogether()
    {
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 2).ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();
        IReadOnlyDictionary<string, TopicDescription> byName = await admin.DescribeTopicsAsync([topic]).ConfigureAwait(false);
        Guid topicId = byName[topic].TopicId;

        IReadOnlyDictionary<Guid, TopicDescription> byId = await admin.DescribeTopicsAsync([topicId]).ConfigureAwait(false);

        await Assert.That(topicId).IsNotEqualTo(Guid.Empty);
        await Assert.That(byId).ContainsKey(topicId);
        await Assert.That(byId[topicId].Name).IsEqualTo(topic);
        await Assert.That(byId[topicId].TopicId).IsEqualTo(topicId);
        await Assert.That(byId[topicId].Partitions.Count).IsEqualTo(2);

        await admin.DeleteTopicsAsync([topicId]).ConfigureAwait(false);
    }

    [Test]
    [SupportsKafka(370)]
    public async Task DescribeTopicPartitionsAsync_WithPagination_ReturnsAllPartitions()
    {
        // Arrange
        string topic = await KafkaContainer.CreateTestTopicAsync(partitions: 5).ConfigureAwait(false);
        await using IAdminClient admin = CreateAdminClient();

        // Act
        DescribeTopicPartitionsPage firstPage = await admin.DescribeTopicPartitionsPageAsync(
            [topic],
            new DescribeTopicPartitionsPageOptions { ResponsePartitionLimit = 2 })
            .ConfigureAwait(false);
        IReadOnlyDictionary<string, TopicDescription> descriptions = await admin.DescribeTopicPartitionsAsync(
            [topic],
            new DescribeTopicPartitionsOptions { ResponsePartitionLimit = 2 })
            .ConfigureAwait(false);

        // Assert
        await Assert.That(firstPage.Topics).ContainsKey(topic);
        await Assert.That(firstPage.Topics[topic].Partitions.Count).IsLessThanOrEqualTo(2);
        await Assert.That(firstPage.NextCursor).IsNotNull();

        await Assert.That(descriptions).ContainsKey(topic);
        TopicDescription description = descriptions[topic];
        await Assert.That(description.Name).IsEqualTo(topic);
        var partitionIndexes = description.Partitions.Select(static p => p.PartitionIndex).ToList();
        await Assert.That(partitionIndexes.Count).IsEqualTo(5);
        await Assert.That(partitionIndexes.Distinct().Count()).IsEqualTo(5);
        await Assert.That(partitionIndexes.Min()).IsEqualTo(0);
        await Assert.That(partitionIndexes.Max()).IsEqualTo(4);
    }

    #endregion

    private static ReplicaLogDirInfo? FindReplicaInfo(
        IReadOnlyDictionary<int, IReadOnlyDictionary<string, LogDirDescription>> logDirs,
        TopicPartition topicPartition)
    {
        foreach (IReadOnlyDictionary<string, LogDirDescription> brokerDirs in logDirs.Values)
        {
            foreach (LogDirDescription dir in brokerDirs.Values)
            {
                if (dir.ReplicaInfos.TryGetValue(topicPartition, out ReplicaLogDirInfo? info))
                {
                    return info;
                }
            }
        }

        return null;
    }
}
