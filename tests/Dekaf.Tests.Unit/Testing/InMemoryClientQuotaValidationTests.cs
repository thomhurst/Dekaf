using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

/// <summary>
/// The expected results were recorded with the real admin client against Kafka 4.4.0.
/// </summary>
public sealed class InMemoryClientQuotaValidationTests
{
    private const string ProducerByteRate = "producer_byte_rate";
    private const string ConnectionCreationRate = "connection_creation_rate";

    private static readonly ClientQuotaEntity s_alice = ClientQuotaEntity.ForUser("alice");
    private static readonly ClientQuotaEntity s_bob = ClientQuotaEntity.ForUser("bob");
    private static readonly ClientQuotaEntity s_defaultUser = ClientQuotaEntity.ForUser(null);
    private static readonly ClientQuotaEntity s_aliceApp = ClientQuotaEntity.For(
        ClientQuotaEntityComponent.User("alice"),
        ClientQuotaEntityComponent.ClientId("app"));

    [Test]
    [Arguments("no_such_quota", 1)]
    [Arguments("Producer_Byte_Rate", 1)]
    [Arguments(ConnectionCreationRate, 1)]
    [Arguments(ProducerByteRate, 0)]
    [Arguments(ProducerByteRate, -5)]
    [Arguments(ProducerByteRate, 1.5)]
    [Arguments(ProducerByteRate, 0.9999999)]
    [Arguments(ProducerByteRate, 1e19)]
    [Arguments(ProducerByteRate, double.NaN)]
    [Arguments("consumer_byte_rate", 1.5)]
    [Arguments("request_percentage", 0)]
    [Arguments("request_percentage", double.PositiveInfinity)]
    [Arguments("controller_mutation_rate", -0.5)]
    public async Task InvalidUserAndClientIdQuotas_AreRejectedWithoutChanges(string key, double value)
    {
        await AssertRejectedAsync(ClientQuotaAlteration.Set(s_bob, key, value));
        await AssertRejectedAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForClientId("app"), key, value));
        await AssertRejectedAsync(ClientQuotaAlteration.Set(s_aliceApp, key, value));
    }

    [Test]
    [Arguments(ProducerByteRate, 1)]
    [Arguments(ProducerByteRate, 1.0000001)]
    [Arguments(ProducerByteRate, 9223372036854775807d)]
    [Arguments("consumer_byte_rate", 1024)]
    [Arguments("request_percentage", 0.5)]
    [Arguments("request_percentage", 250)]
    [Arguments("controller_mutation_rate", 1.5)]
    public async Task ValidUserAndClientIdQuotas_AreStored(string key, double value)
    {
        await AssertStoredAsync(ClientQuotaAlteration.Set(s_bob, key, value));
        await AssertStoredAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForClientId(null), key, value));
        await AssertStoredAsync(ClientQuotaAlteration.Set(s_aliceApp, key, value));
    }

    [Test]
    [Arguments(ConnectionCreationRate, 0)]
    [Arguments(ConnectionCreationRate, 1.5)]
    [Arguments(ConnectionCreationRate, 2147483648d)]
    [Arguments(ProducerByteRate, 1)]
    [Arguments("request_percentage", 1)]
    public async Task InvalidIpQuotas_AreRejectedWithoutChanges(string key, double value)
    {
        await AssertRejectedAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForIp("10.0.0.1"), key, value));
    }

    [Test]
    [Arguments(null)]
    [Arguments("10.0.0.1")]
    [Arguments("::1")]
    [Arguments("1.2.3")]
    [Arguments("localhost")]
    [Arguments("broker-1.example.com")]
    public async Task ValidIpNames_AreStored(string? name)
    {
        await AssertStoredAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForIp(name), ConnectionCreationRate, int.MaxValue));
    }

    [Test]
    [Arguments("")]
    [Arguments("not an ip")]
    [Arguments("10.0.0.0/8")]
    [Arguments("host:9092")]
    [Arguments("999.1.1.1")]
    [Arguments("1.2.3.4.5")]
    public async Task InvalidIpNames_AreRejectedWithoutChanges(string name)
    {
        await AssertRejectedAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForIp(name), ConnectionCreationRate, 1));
    }

    [Test]
    public async Task InvalidEntities_AreRejectedWithoutChanges()
    {
        var ip = ClientQuotaEntityComponent.Ip("10.0.0.1");
        var userAndIp = ClientQuotaEntity.For(ClientQuotaEntityComponent.User("alice"), ip);
        var clientIdAndIp = ClientQuotaEntity.For(ip, ClientQuotaEntityComponent.ClientId("app"));

        await AssertRejectedAsync(ClientQuotaAlteration.Set(userAndIp, ProducerByteRate, 1));
        await AssertRejectedAsync(ClientQuotaAlteration.Remove(userAndIp, ProducerByteRate));
        await AssertRejectedAsync(ClientQuotaAlteration.Set(clientIdAndIp, ConnectionCreationRate, 1));
        await AssertRejectedAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForUser(""), ProducerByteRate, 1));
        await AssertRejectedAsync(ClientQuotaAlteration.Set(ClientQuotaEntity.ForClientId(""), ProducerByteRate, 1));
    }

    [Test]
    public async Task RejectedOperation_LeavesTheOtherOperationsOfTheEntityUnapplied()
    {
        await AssertRejectedAsync(new ClientQuotaAlteration
        {
            Entity = s_alice,
            Operations =
            [
                ClientQuotaOperation.Set(ProducerByteRate, 2048),
                ClientQuotaOperation.Set("no_such_quota", 1)
            ]
        });
    }

    [Test]
    [Arguments("no_such_quota")]
    [Arguments(ProducerByteRate)]
    public async Task RemovingAQuotaThatIsNotSet_Succeeds(string key)
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await admin.AlterClientQuotasAsync([ClientQuotaAlteration.Remove(s_bob, key)]);

        await Assert.That(await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All())).IsEmpty();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RejectedEntity_DoesNotAffectValidEntitiesOfTheSameCall(bool detailed, bool validateOnly)
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        var options = new AlterClientQuotasOptions { ValidateOnly = validateOnly };
        ClientQuotaAlteration[] alterations =
        [
            ClientQuotaAlteration.Set(s_alice, ProducerByteRate, 1),
            ClientQuotaAlteration.Set(s_bob, "no_such_quota", 1),
            ClientQuotaAlteration.Set(s_defaultUser, ProducerByteRate, 2)
        ];

        if (detailed)
        {
            IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult> results =
                await admin.AlterClientQuotasDetailedAsync(alterations, options);
            await Assert.That(results[s_alice].IsSuccess).IsTrue();
            await Assert.That(results[s_bob].ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
            await Assert.That(results[s_bob].ErrorMessage).Contains("no_such_quota");
            await Assert.That(results[s_defaultUser].IsSuccess).IsTrue();
        }
        else
        {
            await AssertInvalidRequestAsync(() => admin.AlterClientQuotasAsync(alterations, options).AsTask());
        }

        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas =
            await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        ClientQuotaEntity[] expected = validateOnly ? [] : [s_alice, s_defaultUser];
        await Assert.That(quotas.Keys).IsEquivalentTo(expected);
    }

    [Test]
    public async Task RepeatedEntity_KeepsTheFirstAlterationAndIsRejected()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await AssertInvalidRequestAsync(() => admin.AlterClientQuotasAsync(
        [
            ClientQuotaAlteration.Set(s_bob, ProducerByteRate, 5),
            ClientQuotaAlteration.Set(s_bob, ProducerByteRate, 6)
        ]).AsTask());

        await Assert.That((await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All()))[s_bob][ProducerByteRate]).IsEqualTo(5);
    }

    [Test]
    public async Task RepeatedQuotaName_IsRejectedWithoutChanges()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await AssertInvalidRequestAsync(() => admin.AlterClientQuotasAsync(
        [
            new ClientQuotaAlteration
            {
                Entity = s_bob,
                Operations =
                [
                    ClientQuotaOperation.Set(ProducerByteRate, 5),
                    ClientQuotaOperation.Set(ProducerByteRate, 6)
                ]
            }
        ]).AsTask());

        await Assert.That(await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All())).IsEmpty();
    }

    [Test]
    public async Task RepeatedComponentType_UsesTheLastName()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        var entity = ClientQuotaEntity.For(
            ClientQuotaEntityComponent.User("alice"),
            ClientQuotaEntityComponent.User("bob"));

        await admin.AlterClientQuotasAsync([ClientQuotaAlteration.Set(entity, ProducerByteRate, 5)]);

        await Assert.That((await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All())).Keys).IsEquivalentTo([s_bob]);
    }

    [Test]
    public async Task AnySpecified_MatchesNamedAndDefaultEntities()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        var ip = ClientQuotaEntity.ForIp(null);
        await admin.AlterClientQuotasAsync(
        [
            ClientQuotaAlteration.Set(s_alice, ProducerByteRate, 1),
            ClientQuotaAlteration.Set(s_defaultUser, ProducerByteRate, 2),
            ClientQuotaAlteration.Set(s_aliceApp, ProducerByteRate, 3),
            ClientQuotaAlteration.Set(ip, ConnectionCreationRate, 4)
        ]);

        await AssertMatchesAsync(admin, strict: false, ClientQuotaEntityType.User, [s_alice, s_defaultUser, s_aliceApp]);
        await AssertMatchesAsync(admin, strict: true, ClientQuotaEntityType.User, [s_alice, s_defaultUser]);
        await AssertMatchesAsync(admin, strict: false, ClientQuotaEntityType.ClientId, [s_aliceApp]);
        await AssertMatchesAsync(admin, strict: true, ClientQuotaEntityType.ClientId, []);
        await AssertMatchesAsync(admin, strict: true, ClientQuotaEntityType.Ip, [ip]);
    }

    [Test]
    [Arguments(ClientQuotaEntityType.User, ClientQuotaEntityType.User)]
    [Arguments(ClientQuotaEntityType.User, ClientQuotaEntityType.Ip)]
    [Arguments(ClientQuotaEntityType.Ip, ClientQuotaEntityType.ClientId)]
    public async Task InvalidFilterCombinations_AreRejected(ClientQuotaEntityType first, ClientQuotaEntityType second)
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await AssertInvalidRequestAsync(() => admin.DescribeClientQuotasAsync(new ClientQuotaFilter
        {
            Components =
            [
                ClientQuotaFilterComponent.AnySpecified(first),
                ClientQuotaFilterComponent.Exact(second, "alice")
            ]
        }).AsTask());
    }

    [Test]
    public async Task NegativeTimeouts_AreRejected()
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            admin.AlterClientQuotasAsync([], new AlterClientQuotasOptions { TimeoutMs = -1 }).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            admin.DescribeClientQuotasAsync(ClientQuotaFilter.All(), new DescribeClientQuotasOptions { TimeoutMs = -1 }).AsTask());
    }

    private static async Task AssertRejectedAsync(ClientQuotaAlteration alteration)
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());
        await admin.AlterClientQuotasAsync([ClientQuotaAlteration.Set(s_alice, ProducerByteRate, 1024)]);

        foreach (bool validateOnly in new[] { true, false })
        {
            var options = new AlterClientQuotasOptions { ValidateOnly = validateOnly };
            await AssertInvalidRequestAsync(() => admin.AlterClientQuotasAsync([alteration], options).AsTask());

            AdminMutationResult result = (await admin.AlterClientQuotasDetailedAsync([alteration], options))[alteration.Entity];
            await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
            await Assert.That(result.ErrorMessage).IsNotNullOrEmpty();
        }

        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas =
            await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        await Assert.That(quotas.Keys).IsEquivalentTo([s_alice]);
        await Assert.That(quotas[s_alice]).Count().IsEqualTo(1);
        await Assert.That(quotas[s_alice][ProducerByteRate]).IsEqualTo(1024);
    }

    private static async Task AssertStoredAsync(ClientQuotaAlteration alteration)
    {
        await using var admin = new InMemoryAdminClient(new InMemoryKafkaCluster());

        await admin.AlterClientQuotasAsync([alteration]);

        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas =
            await admin.DescribeClientQuotasAsync(ClientQuotaFilter.All());
        ClientQuotaOperation operation = alteration.Operations[0];
        await Assert.That(quotas[alteration.Entity][operation.Key]).IsEqualTo(operation.Value);
    }

    private static async Task AssertMatchesAsync(
        InMemoryAdminClient admin,
        bool strict,
        ClientQuotaEntityType type,
        ClientQuotaEntity[] expected)
    {
        IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> quotas =
            await admin.DescribeClientQuotasAsync(new ClientQuotaFilter
            {
                Components = [ClientQuotaFilterComponent.AnySpecified(type)],
                Strict = strict
            });

        await Assert.That(quotas.Keys).IsEquivalentTo(expected);
    }

    private static async Task AssertInvalidRequestAsync(Func<Task> action)
    {
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(action);
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
    }
}
