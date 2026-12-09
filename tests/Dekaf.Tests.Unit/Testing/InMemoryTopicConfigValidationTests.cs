using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The expected results were measured against Kafka 4.4.0 through the real admin client.
/// </summary>
public sealed class InMemoryTopicConfigValidationTests
{
    private const string Topic = "orders";
    private static readonly ConfigResource s_resource = ConfigResource.Topic(Topic);
    private static readonly Dictionary<string, string> s_seed = new() { ["retention.ms"] = "1000" };

    public enum Api
    {
        Create,
        CreateDetailed,
        Alter,
        AlterDetailed,
        IncrementalAlter,
        IncrementalAlterDetailed
    }

    public static IEnumerable<(string Name, string Value, bool Accepted)> SingleConfigurations()
    {
        yield return ("no.such.config", "1", false);
        yield return ("Retention.ms", "1", false);
        yield return ("message.format.version", "3.0", false);
        yield return ("retention.ms", "60000", true);
        yield return ("retention.ms", " 60000 ", true);
        yield return ("retention.ms", "+5", true);
        yield return ("retention.ms", "-1", true);
        yield return ("retention.ms", "-5", false);
        yield return ("retention.ms", "abc", false);
        yield return ("retention.ms", "1.0", false);
        yield return ("retention.ms", "", false);
        yield return ("retention.ms", "9223372036854775808", false);
        yield return ("retention.bytes", "-9223372036854775808", true);
        yield return ("segment.bytes", "1048575", false);
        yield return ("segment.bytes", "1048576", true);
        yield return ("segment.bytes", "2147483648", false);
        yield return ("max.message.bytes", "-1", false);
        yield return ("max.message.bytes", "0", true);
        yield return ("max.decompressed.message.bytes", "2147483640", false);
        yield return ("min.insync.replicas", "0", false);
        yield return ("max.compaction.lag.ms", "0", false);
        yield return ("cleanup.policy", "compact,delete", true);
        yield return ("cleanup.policy", " compact , delete ", true);
        yield return ("cleanup.policy", "compact,compact", true);
        yield return ("cleanup.policy", "", true);
        yield return ("cleanup.policy", "compact,", false);
        yield return ("cleanup.policy", "Compact", false);
        yield return ("cleanup.policy", "bogus", false);
        yield return ("compression.type", "producer", true);
        yield return ("compression.type", "uncompressed", true);
        yield return ("compression.type", "none", false);
        yield return ("compression.type", "GZIP", false);
        yield return ("compression.type", "brotli", false);
        yield return ("compression.gzip.level", "-1", true);
        yield return ("compression.gzip.level", "0", false);
        yield return ("compression.gzip.level", "9", true);
        yield return ("compression.gzip.level", "10", false);
        yield return ("compression.lz4.level", "0", false);
        yield return ("compression.zstd.level", "-131072", true);
        yield return ("compression.zstd.level", "23", false);
        yield return ("message.timestamp.type", "LogAppendTime", true);
        yield return ("message.timestamp.type", "logappendtime", false);
        yield return ("message.timestamp.type", "Bogus", false);
        yield return ("min.cleanable.dirty.ratio", "0.5", true);
        yield return ("min.cleanable.dirty.ratio", "5e-1", true);
        yield return ("min.cleanable.dirty.ratio", "1.01", false);
        yield return ("min.cleanable.dirty.ratio", "0,5", false);
        yield return ("preallocate", "TRUE", true);
        yield return ("preallocate", " false ", true);
        yield return ("preallocate", "1", false);
        yield return ("preallocate", "yes", false);
        yield return ("leader.replication.throttled.replicas", "*", true);
        yield return ("leader.replication.throttled.replicas", ",*", true);
        yield return ("leader.replication.throttled.replicas", "0:0, 1:1", true);
        yield return ("leader.replication.throttled.replicas", "0:0,", true);
        yield return ("leader.replication.throttled.replicas", "*,*", false);
        yield return ("follower.replication.throttled.replicas", "0:*", false);
        yield return ("follower.replication.throttled.replicas", "-1:0", false);
        yield return ("local.retention.ms", "-2", true);
        yield return ("local.retention.ms", "-3", false);
        yield return ("remote.copy.lag.bytes", "-2", false);
        yield return ("internal.segment.bytes", "1", true);
        yield return ("internal.segment.bytes", "x", false);
    }

    [Test]
    [MethodDataSource(nameof(SingleConfigurations))]
    public async Task Configuration_IsCheckedLikeKafka(string name, string value, bool accepted)
    {
        foreach (Api api in Enum.GetValues<Api>())
        {
            foreach (bool validateOnly in new[] { false, true })
            {
                var configs = new Dictionary<string, string> { [name] = value };
                (InMemoryKafkaCluster cluster, AdminMutationResult result) = await ApplyAsync(api, validateOnly, configs);

                await Assert.That(result.ErrorCode).IsEqualTo(accepted ? ErrorCode.None : ErrorCode.InvalidConfig)
                    .Because($"{api}, validateOnly={validateOnly}");
                Dictionary<string, string>? stored = ReadConfigs(cluster);
                if (!accepted || validateOnly)
                {
                    await AssertUnchangedAsync(api, stored);
                }
                else
                {
                    await Assert.That(stored![name]).IsEqualTo(value);
                }
            }
        }
    }

    public static IEnumerable<Func<(Dictionary<string, string> Configs, bool Accepted)>> Combinations()
    {
        yield return () => (new Dictionary<string, string> { ["min.compaction.lag.ms"] = "10", ["max.compaction.lag.ms"] = "5" }, false);
        yield return () => (new Dictionary<string, string> { ["min.compaction.lag.ms"] = "5", ["max.compaction.lag.ms"] = "5" }, true);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true" }, true);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["cleanup.policy"] = "compact" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["cleanup.policy"] = "" }, true);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["cleanup.policy"] = "delete,delete" }, true);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["cleanup.policy"] = "compact,compact" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["cleanup.policy"] = "delete,compact" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.ms"] = "1000", ["local.retention.ms"] = "2000" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["local.retention.ms"] = "-1" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.bytes"] = "4", ["local.retention.bytes"] = "4" }, true);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.bytes"] = "4", ["local.retention.bytes"] = "5" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["local.retention.ms"] = "10", ["remote.copy.lag.ms"] = "11" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.bytes"] = "10", ["remote.copy.lag.bytes"] = "11" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["remote.log.copy.disable"] = "true", ["local.retention.ms"] = "10" }, false);
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["remote.log.copy.disable"] = "true", ["local.retention.ms"] = "10", ["retention.ms"] = "10" }, true);
        yield return () => (new Dictionary<string, string> { ["remote.log.copy.disable"] = "true", ["local.retention.ms"] = "10" }, true);
    }

    [Test]
    [MethodDataSource(nameof(Combinations))]
    public async Task Combination_IsCheckedLikeKafka(Dictionary<string, string> configs, bool accepted)
    {
        foreach (Api api in Enum.GetValues<Api>())
        {
            (InMemoryKafkaCluster cluster, AdminMutationResult result) = await ApplyAsync(api, validateOnly: false, configs);

            await Assert.That(result.ErrorCode).IsEqualTo(accepted ? ErrorCode.None : ErrorCode.InvalidConfig).Because(api.ToString());
            if (!accepted)
            {
                await AssertUnchangedAsync(api, ReadConfigs(cluster));
            }
        }
    }

    [Test]
    [Arguments("min.compaction.lag.ms", "10", "max.compaction.lag.ms", "5", ConfigAlterOperation.Set, false)]
    [Arguments("remote.storage.enable", "true", "remote.storage.enable", "false", ConfigAlterOperation.Set, false)]
    [Arguments("remote.storage.enable", "true", "remote.storage.enable", null, ConfigAlterOperation.Delete, false)]
    [Arguments("remote.storage.enable", "true", "cleanup.policy", "compact", ConfigAlterOperation.Set, false)]
    [Arguments("remote.storage.enable", "true", "retention.ms", "5", ConfigAlterOperation.Set, true)]
    [Arguments("max.compaction.lag.ms", "5", "max.compaction.lag.ms", null, ConfigAlterOperation.Delete, true)]
    public async Task IncrementalAlter_ChecksTheResultingOverrides(
        string existingName, string existingValue, string name, string? value, ConfigAlterOperation operation, bool accepted)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([new NewTopic { Name = Topic, Configs = new Dictionary<string, string> { [existingName] = existingValue } }]);
        ConfigAlter change = operation == ConfigAlterOperation.Delete ? ConfigAlter.Delete(name) : ConfigAlter.Set(name, value);

        IReadOnlyDictionary<ConfigResource, AdminMutationResult> results = await admin.IncrementalAlterConfigsDetailedAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [s_resource] = [change] });

        await Assert.That(results[s_resource].ErrorCode).IsEqualTo(accepted ? ErrorCode.None : ErrorCode.InvalidConfig);
        if (!accepted)
        {
            await Assert.That(ReadConfigs(cluster)).IsEquivalentTo(new Dictionary<string, string> { [existingName] = existingValue });
        }
    }

    [Test]
    public async Task Alter_DisablingRemoteStorageByOmission_RequiresDeleteOnDisable()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([new NewTopic { Name = Topic, Configs = new Dictionary<string, string> { ["remote.storage.enable"] = "true" } }]);

        KafkaException? rejected = await Assert.ThrowsAsync<KafkaException>(() => admin.AlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>> { [s_resource] = [new ConfigEntry { Name = "retention.ms", Value = "5" }] }).AsTask());
        await admin.AlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>>
        {
            [s_resource] = [new ConfigEntry { Name = "remote.log.delete.on.disable", Value = "true" }]
        });

        await Assert.That(rejected!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(rejected.Message).Contains(
            "It is invalid to disable remote storage without deleting remote data. "
            + "If you want to keep the remote data and turn to read only, please set `remote.storage.enable=true,remote.log.copy.disable=true`. "
            + "If you want to disable remote storage and delete all remote data, please set `remote.storage.enable=false,remote.log.delete.on.disable=true`.");
        await Assert.That(ReadConfigs(cluster)).IsEquivalentTo(new Dictionary<string, string> { ["remote.log.delete.on.disable"] = "true" });
    }

    [Test]
    [Arguments("no.such.config", ErrorCode.InvalidConfig)]
    [Arguments("retention.ms", ErrorCode.UnknownTopicOrPartition)]
    public async Task MissingTopic_ChecksConfigurationsFirst(string name, ErrorCode expected)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? alter = await Assert.ThrowsAsync<KafkaException>(() => admin.AlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>> { [s_resource] = [new ConfigEntry { Name = name, Value = "1" }] }).AsTask());
        KafkaException? incremental = await Assert.ThrowsAsync<KafkaException>(() => admin.IncrementalAlterConfigsAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [s_resource] = [ConfigAlter.Set(name, "1")] }).AsTask());

        await Assert.That(alter!.ErrorCode).IsEqualTo(expected);
        await Assert.That(incremental!.ErrorCode).IsEqualTo(expected);
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    public async Task IncrementalAlter_DeletingAnUnknownName_Succeeds()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        await admin.CreateTopicsAsync([new NewTopic { Name = Topic, Configs = s_seed }]);

        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [s_resource] = [ConfigAlter.Delete("no.such.config")]
        });

        await Assert.That(ReadConfigs(cluster)).IsEquivalentTo(s_seed);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CreateTopics_NullConfigurationValue_IsInvalidConfig(bool validateOnly)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = Topic, Configs = new Dictionary<string, string> { ["retention.ms"] = null! } }],
            new CreateTopicsOptions { ValidateOnly = validateOnly }).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    public async Task CreateTopics_RejectedConfiguration_CreatesTheOtherTopics()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        KafkaException? error = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
        [
            new NewTopic { Name = "before" },
            new NewTopic { Name = Topic, Configs = new Dictionary<string, string> { ["retention.ms"] = "abc" } },
            new NewTopic { Name = "after" }
        ]).AsTask());

        await Assert.That(error!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(error.Message).Contains("retention.ms");
        await Assert.That(cluster.ListTopics()).IsEquivalentTo(["before", "after"]);
    }

    [Test]
    public async Task CreateTopics_ConfigurationIsCheckedBeforePartitionsAndReplicas()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        var invalidConfig = new Dictionary<string, string> { ["no.such.config"] = "1" };

        KafkaException? counts = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = Topic, NumPartitions = 1, ReplicationFactor = 2, Configs = invalidConfig }]).AsTask());
        KafkaException? assignment = await Assert.ThrowsAsync<KafkaException>(() => admin.CreateTopicsAsync(
            [new NewTopic { Name = Topic, ReplicaAssignments = new Dictionary<int, IReadOnlyList<int>> { [0] = [9] }, Configs = invalidConfig }]).AsTask());

        await Assert.That(counts!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(assignment!.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
    }

    [Test]
    public async Task DetailedResults_IncludeTheReason()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        AdminMutationResult result = (await admin.CreateTopicsDetailedAsync(
            [new NewTopic { Name = Topic, Configs = new Dictionary<string, string> { ["no.such.config"] = "1" } }]))[Topic];

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(result.ErrorMessage).IsEqualTo("Unknown topic config name: no.such.config");
    }

    public static IEnumerable<(string Name, string Value, string Reason)> Reasons()
    {
        yield return ("retention.ms", "abc", "Invalid value abc for configuration retention.ms: Not a number of type LONG");
        yield return ("retention.ms", " -5 ", "Invalid value -5 for configuration retention.ms: Value must be at least -1");
        yield return ("segment.bytes", "2147483648", "Invalid value 2147483648 for configuration segment.bytes: Not a number of type INT");
        yield return ("max.decompressed.message.bytes", "2147483640",
            "Invalid value 2147483640 for configuration max.decompressed.message.bytes: Value must be no more than 2147483639");
        yield return ("min.cleanable.dirty.ratio", "2", "Invalid value 2.0 for configuration min.cleanable.dirty.ratio: Value must be no more than 1");
        // Java's Double.toString switches to scientific notation outside 10^-3 to 10^7.
        yield return ("min.cleanable.dirty.ratio", "9999999", "Invalid value 9999999.0 for configuration min.cleanable.dirty.ratio: Value must be no more than 1");
        yield return ("min.cleanable.dirty.ratio", "10000000", "Invalid value 1.0E7 for configuration min.cleanable.dirty.ratio: Value must be no more than 1");
        yield return ("min.cleanable.dirty.ratio", "12345678.9",
            "Invalid value 1.23456789E7 for configuration min.cleanable.dirty.ratio: Value must be no more than 1");
        yield return ("min.cleanable.dirty.ratio", "1.5e300", "Invalid value 1.5E300 for configuration min.cleanable.dirty.ratio: Value must be no more than 1");
        yield return ("min.cleanable.dirty.ratio", "1e400", "Invalid value Infinity for configuration min.cleanable.dirty.ratio: Value must be no more than 1");
        yield return ("min.cleanable.dirty.ratio", "-0.001", "Invalid value -0.001 for configuration min.cleanable.dirty.ratio: Value must be at least 0");
        yield return ("min.cleanable.dirty.ratio", "-0.0001", "Invalid value -1.0E-4 for configuration min.cleanable.dirty.ratio: Value must be at least 0");
        // Java picks the closest two-digit decimal for subnormals whose shortest form has one digit.
        yield return ("min.cleanable.dirty.ratio", "-5e-324", "Invalid value -4.9E-324 for configuration min.cleanable.dirty.ratio: Value must be at least 0");
        yield return ("min.cleanable.dirty.ratio", "-1e-323", "Invalid value -9.9E-324 for configuration min.cleanable.dirty.ratio: Value must be at least 0");
        yield return ("min.cleanable.dirty.ratio", "-2e-323", "Invalid value -2.0E-323 for configuration min.cleanable.dirty.ratio: Value must be at least 0");
        yield return ("min.cleanable.dirty.ratio", "-0.000123", "Invalid value -1.23E-4 for configuration min.cleanable.dirty.ratio: Value must be at least 0");
        yield return ("min.cleanable.dirty.ratio", "0,5", "Invalid value 0,5 for configuration min.cleanable.dirty.ratio: Not a number of type DOUBLE");
        yield return ("compression.gzip.level", "0",
            "Invalid value 0 for configuration compression.gzip.level: Value must be between 1 and 9 or equal to -1");
        yield return ("preallocate", "yes", "Invalid value yes for configuration preallocate: Expected value to be either true or false");
        yield return ("compression.type", " none ",
            "Invalid value none for configuration compression.type: String must be one of: uncompressed, zstd, lz4, snappy, gzip, producer");
        yield return ("cleanup.policy", "Compact", "Invalid value Compact for configuration cleanup.policy: String must be one of: compact, delete");
        yield return ("cleanup.policy", "compact,", "Configuration 'cleanup.policy' values must not be empty.");
        yield return ("follower.replication.throttled.replicas", "0:0, 0:*",
            "Invalid value [0:0, 0:*] for configuration follower.replication.throttled.replicas: follower.replication.throttled.replicas "
            + "must be the literal '*' or a list of replicas in the following format: [partitionId]:[brokerId],[partitionId]:[brokerId],...");
    }

    [Test]
    [MethodDataSource(nameof(Reasons))]
    public async Task RejectedValue_ReportsKafkasReason(string name, string value, string reason)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        AdminMutationResult result = (await admin.CreateTopicsDetailedAsync(
            [new NewTopic { Name = Topic, Configs = new Dictionary<string, string> { [name] = value } }]))[Topic];

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(result.ErrorMessage).IsEqualTo(reason);
    }

    // Reason strings from Kafka 4.4.0 LogConfig's tiered-storage checks.
    public static IEnumerable<Func<(Dictionary<string, string> Configs, string Reason)>> CombinationReasons()
    {
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.ms"] = "1000", ["local.retention.ms"] = "2000" },
            "Invalid value 2000 for configuration local.retention.ms: Value must not be more than retention.ms property value: 1000");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.ms"] = "1000", ["local.retention.ms"] = "-1" },
            "Invalid value -1 for configuration local.retention.ms: Value must not be -1 as retention.ms value is set as 1000.");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.bytes"] = "4", ["local.retention.bytes"] = "5" },
            "Invalid value 5 for configuration local.retention.bytes: Value must not be more than retention.bytes property value: 4");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.bytes"] = "4", ["local.retention.bytes"] = "-1" },
            "Invalid value -1 for configuration local.retention.bytes: Value must not be -1 as retention.bytes value is set as 4.");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["local.retention.ms"] = "10", ["remote.copy.lag.ms"] = "11" },
            "Invalid value 11 for configuration remote.copy.lag.ms: Value must not exceed local.retention.ms (effective value: 10)");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["retention.bytes"] = "10", ["remote.copy.lag.bytes"] = "11" },
            "Invalid value 11 for configuration remote.copy.lag.bytes: Value must not exceed local.retention.bytes (effective value: 10)");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["remote.log.copy.disable"] = "true", ["local.retention.ms"] = "10" },
            "When `remote.log.copy.disable` is set to true, the `local.retention.ms` and `retention.ms` must be set to the identical value "
            + "because there will be no more logs copied to the remote storage.");
        yield return () => (new Dictionary<string, string> { ["remote.storage.enable"] = "true", ["remote.log.copy.disable"] = "true", ["local.retention.bytes"] = "10" },
            "When `remote.log.copy.disable` is set to true, the `local.retention.bytes` and `retention.bytes` must be set to the identical value "
            + "because there will be no more logs copied to the remote storage.");
    }

    [Test]
    [MethodDataSource(nameof(CombinationReasons))]
    public async Task RejectedCombination_ReportsKafkasReason(Dictionary<string, string> configs, string reason)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        AdminMutationResult result = (await admin.CreateTopicsDetailedAsync([new NewTopic { Name = Topic, Configs = configs }]))[Topic];

        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(result.ErrorMessage).IsEqualTo(reason);
    }

    [Test]
    [Arguments("retention.ms", "2000", true)]
    [Arguments("cleanup.policy", "delete", true)]
    [Arguments("max.compaction.lag.ms", "10", true)]
    [Arguments("max.compaction.lag.ms", "6", false)]
    [Arguments("min.compaction.lag.ms", "20", false)]
    [Arguments("remote.storage.enable", "true", false)]
    public async Task SeededConflict_BlocksOnlyChangesThatInvolveIt(string name, string value, bool accepted)
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, configs: new Dictionary<string, string>
        {
            ["min.compaction.lag.ms"] = "10",
            ["max.compaction.lag.ms"] = "5",
            ["cleanup.policy"] = "compact"
        });
        await using var admin = new InMemoryAdminClient(cluster);

        IReadOnlyDictionary<ConfigResource, AdminMutationResult> results = await admin.IncrementalAlterConfigsDetailedAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [s_resource] = [ConfigAlter.Set(name, value)] });

        await Assert.That(results[s_resource].ErrorCode).IsEqualTo(accepted ? ErrorCode.None : ErrorCode.InvalidConfig);
    }

    [Test]
    public async Task IncrementalAlter_ListOperationOnMissingTopic_IsInvalidConfig()
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);

        IReadOnlyDictionary<ConfigResource, AdminMutationResult> results = await admin.IncrementalAlterConfigsDetailedAsync(
            new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [s_resource] = [ConfigAlter.Append("cleanup.policy", "compact")] });

        await Assert.That(results[s_resource].ErrorCode).IsEqualTo(ErrorCode.InvalidConfig);
        await Assert.That(cluster.ListTopics()).IsEmpty();
    }

    [Test]
    public async Task SeededOverride_IsNotCheckedAgain()
    {
        var cluster = new InMemoryKafkaCluster();
        cluster.CreateTopic(Topic, configs: new Dictionary<string, string> { ["custom.setting"] = "x" });
        await using var admin = new InMemoryAdminClient(cluster);

        await admin.IncrementalAlterConfigsAsync(new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>>
        {
            [s_resource] = [ConfigAlter.Set("retention.ms", "2000")]
        });

        await Assert.That(ReadConfigs(cluster)).IsEquivalentTo(new Dictionary<string, string>
        {
            ["custom.setting"] = "x",
            ["retention.ms"] = "2000"
        });
    }

    private static async Task<(InMemoryKafkaCluster Cluster, AdminMutationResult Result)> ApplyAsync(
        Api api, bool validateOnly, Dictionary<string, string> configs)
    {
        var cluster = new InMemoryKafkaCluster();
        await using var admin = new InMemoryAdminClient(cluster);
        if (api is not (Api.Create or Api.CreateDetailed))
        {
            await admin.CreateTopicsAsync([new NewTopic { Name = Topic, Configs = s_seed }]);
        }

        ConfigEntry[] entries = configs.Select(static pair => new ConfigEntry { Name = pair.Key, Value = pair.Value }).ToArray();
        ConfigAlter[] alters = configs.Select(static pair => ConfigAlter.Set(pair.Key, pair.Value)).ToArray();
        var alterConfigs = new Dictionary<ConfigResource, IReadOnlyList<ConfigEntry>> { [s_resource] = entries };
        var incrementalConfigs = new Dictionary<ConfigResource, IReadOnlyList<ConfigAlter>> { [s_resource] = alters };
        NewTopic[] topics = [new NewTopic { Name = Topic, Configs = configs }];
        var createOptions = new CreateTopicsOptions { ValidateOnly = validateOnly };
        var alterOptions = new AlterConfigsOptions { ValidateOnly = validateOnly };
        var incrementalOptions = new IncrementalAlterConfigsOptions { ValidateOnly = validateOnly };
        try
        {
            switch (api)
            {
                case Api.CreateDetailed:
                    return (cluster, (await admin.CreateTopicsDetailedAsync(topics, createOptions))[Topic]);
                case Api.AlterDetailed:
                    return (cluster, (await admin.AlterConfigsDetailedAsync(alterConfigs, alterOptions))[s_resource]);
                case Api.IncrementalAlterDetailed:
                    return (cluster, (await admin.IncrementalAlterConfigsDetailedAsync(incrementalConfigs, incrementalOptions))[s_resource]);
                case Api.Create:
                    await admin.CreateTopicsAsync(topics, createOptions);
                    break;
                case Api.Alter:
                    await admin.AlterConfigsAsync(alterConfigs, alterOptions);
                    break;
                default:
                    await admin.IncrementalAlterConfigsAsync(incrementalConfigs, incrementalOptions);
                    break;
            }

            return (cluster, AdminMutationResult.FromResponse(ErrorCode.None, null));
        }
        catch (KafkaException exception) when (exception.ErrorCode is { } code)
        {
            return (cluster, AdminMutationResult.FromResponse(code, exception.Message));
        }
    }

    private static async Task AssertUnchangedAsync(Api api, Dictionary<string, string>? stored)
    {
        if (api is Api.Create or Api.CreateDetailed)
        {
            await Assert.That(stored).IsNull();
        }
        else
        {
            await Assert.That(stored).IsEquivalentTo(s_seed);
        }
    }

    private static Dictionary<string, string>? ReadConfigs(InMemoryKafkaCluster cluster)
    {
        if (!cluster.ListTopics().Contains(Topic))
        {
            return null;
        }

        return cluster.DescribeConfigs(s_resource).ToDictionary(static entry => entry.Name, static entry => entry.Value!);
    }
}
