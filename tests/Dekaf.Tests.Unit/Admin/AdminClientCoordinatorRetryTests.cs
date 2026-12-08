using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

/// <summary>
/// A group coordinator that moved or is still loading can need longer than the retry count allows,
/// so its errors are retried until the call's timeout.
/// </summary>
public sealed class AdminClientCoordinatorRetryTests
{
    private const string Ready = "ready";
    private const string Slow = "slow";
    private const int FailuresBeforeSuccess = 6;
    private static readonly TopicPartition s_partition = new("orders", 0);

    public enum Call
    {
        DescribeConsumerGroups,
        ListConsumerGroupOffsets,
        ListConsumerGroupOffsetsBatch,
        DeleteConsumerGroups,
        DeleteConsumerGroupsDetailed,
        DeleteShareGroups,
        DeleteStreamsGroups,
        AlterStreamsGroupOffsets,
        DeleteStreamsGroupOffsets
    }

    [Test]
    [MatrixDataSource]
    public async Task CoordinatorErrorsBeyondRetryCount_Succeed(
        [Matrix] Call call,
        [Matrix(true, false)] bool lookup,
        [Matrix(ErrorCode.NotCoordinator, ErrorCode.CoordinatorNotAvailable, ErrorCode.CoordinatorLoadInProgress)] ErrorCode error)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        int lookups = 0;
        int requests = 0;
        SetupLookup(connection, _ => ++lookups <= FailuresBeforeSuccess && lookup ? error : ErrorCode.None);
        SetupRequests(connection, _ => ++requests <= FailuresBeforeSuccess && !lookup ? error : ErrorCode.None);

        await Assert.That(await InvokeAsync(admin, call)).IsEqualTo(ErrorCode.None);
        await Assert.That(requests).IsEqualTo(lookup ? 1 : FailuresBeforeSuccess + 1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DescribeConsumerGroups_CoordinatorNeverReady_ReportsCoordinatorErrorAtTimeout(bool lookup)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        int lookups = 0;
        SetupLookup(
            connection,
            _ => lookup ? ErrorCode.CoordinatorNotAvailable : ErrorCode.None,
            endsDeadline: _ => ++lookups == 2);
        SetupRequests(connection, _ => ErrorCode.CoordinatorNotAvailable);

        KafkaException? exception = await Assert.That(async () => await admin.DescribeConsumerGroupsAsync([Slow]))
            .Throws<KafkaException>();

        KafkaException? reported = exception is KafkaTimeoutException ? exception.InnerException as KafkaException : exception;
        await Assert.That(reported!.ErrorCode).IsEqualTo(ErrorCode.CoordinatorNotAvailable);
        await Assert.That(lookups).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GroupBatches_CoordinatorNeverReady_KeepFinishedGroupsAtTimeout(bool lookup)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        int slowLookups = 0;
        // Each call ends when it looks up the slow group's coordinator for the second time.
        SetupLookup(
            connection,
            group => lookup && group == Slow ? ErrorCode.NotCoordinator : ErrorCode.None,
            endsDeadline: group => group == Slow && ++slowLookups % 2 == 0);
        int readyRequests = 0;
        SetupRequests(connection, group =>
        {
            readyRequests += group == Ready ? 1 : 0;
            return group == Slow ? ErrorCode.NotCoordinator : ErrorCode.None;
        });

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> streams = await admin.DeleteStreamsGroupsAsync([Slow, Ready]);
        await Assert.That(streams[Ready].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(streams[Slow].ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);

        IReadOnlyDictionary<string, DeleteShareGroupResult> share = await admin.DeleteShareGroupsAsync([Slow, Ready]);
        await Assert.That(share[Ready].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(share[Slow].ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);

        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> offsets = await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Slow] = new(), [Ready] = new() });
        await Assert.That(offsets[Ready].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(offsets[Slow].ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);

        IReadOnlyDictionary<string, AdminMutationResult> detailed = await admin.DeleteConsumerGroupsDetailedAsync([Slow, Ready]);
        await Assert.That(detailed[Ready].IsSuccess).IsTrue();
        if (lookup)
        {
            await Assert.That(detailed[Slow].Outcome).IsEqualTo(AdminMutationOutcome.NotAttempted);
            await Assert.That(((KafkaException)detailed[Slow].Exception!.InnerException!).ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        }
        else
        {
            await Assert.That(detailed[Slow].Outcome).IsEqualTo(AdminMutationOutcome.Failed);
            await Assert.That(detailed[Slow].ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        }

        // Each of the four calls sent the finished group once.
        await Assert.That(readyRequests).IsEqualTo(4);
        await Assert.That(slowLookups).IsEqualTo(8);
    }

    [Test]
    [Arguments(Call.DeleteConsumerGroups)]
    [Arguments(Call.DeleteShareGroups)]
    public async Task SiblingWithRetryLimit_FailsCallWithoutWaitingForCoordinator(Call call)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupLookup(connection, _ => ErrorCode.None);
        int limited = 0;
        SetupRequests(connection, group =>
        {
            limited += group == Ready ? 1 : 0;
            return group == Slow ? ErrorCode.NotCoordinator : ErrorCode.RequestTimedOut;
        });

        KafkaException? exception = await Assert.That(async () =>
        {
            if (call == Call.DeleteConsumerGroups)
            {
                await admin.DeleteConsumerGroupsAsync([Slow, Ready]);
            }
            else
            {
                await admin.DeleteShareGroupsAsync([Slow, Ready]);
            }
        }).Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(limited).IsEqualTo(4);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteConsumerGroups_CoordinatorNotReady_DoesNotHoldBackGroupOfAnotherCoordinator(bool lookup)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(apiTimeoutMs: 5000);
        await using AdminClient owned = admin;
        int readyRequests = 0;
        // The first group's coordinator is ready only after the second group was deleted.
        SetupLookup(
            connection,
            group => lookup && group == Slow && readyRequests == 0 ? ErrorCode.NotCoordinator : ErrorCode.None,
            static group => group == Slow ? 2 : 1);
        SetupRequests(connection, group =>
        {
            if (group == Ready)
            {
                readyRequests++;
                return ErrorCode.None;
            }

            return readyRequests == 0 ? ErrorCode.NotCoordinator : ErrorCode.None;
        });

        await admin.DeleteConsumerGroupsAsync([Slow, Ready]);

        await Assert.That(readyRequests).IsEqualTo(1);
    }

    [Test]
    [MatrixDataSource]
    public async Task DeleteGroups_UnreachableCoordinator_DoesNotExtendRetryLimitOfAnother(
        [Matrix(Call.DeleteConsumerGroups, Call.DeleteShareGroups)] Call call,
        [Matrix(true, false)] bool lease)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(
            apiTimeoutMs: 5000, unreachableBroker: lease ? 2 : null);
        await using AdminClient owned = admin;
        SetupLookup(connection, _ => ErrorCode.None, static group => group == Slow ? 2 : 1);
        int limited = 0;
        SetupRequests(connection, group =>
        {
            if (group == Slow)
            {
                throw new IOException("unreachable");
            }

            limited++;
            return ErrorCode.RequestTimedOut;
        });

        // The group with the retry limit is sent first, so the connection failure comes after it.
        KafkaException? exception = await Assert.That(async () =>
        {
            if (call == Call.DeleteConsumerGroups)
            {
                await admin.DeleteConsumerGroupsAsync([Ready, Slow]);
            }
            else
            {
                await admin.DeleteShareGroupsAsync([Ready, Slow]);
            }
        }).Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(limited).IsEqualTo(4);
    }

    [Test]
    public async Task DeleteShareGroups_RetriesOfOneGroupAreNotChargedToAnother()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupLookup(connection, _ => ErrorCode.None);
        int readyRequests = 0;
        int slowRequests = 0;
        // The groups swap errors on the fourth attempt, so neither has used up its own retries.
        SetupRequests(connection, group => (group == Ready ? ++readyRequests : ++slowRequests) switch
        {
            <= 3 => group == Ready ? ErrorCode.RequestTimedOut : ErrorCode.NotCoordinator,
            4 => group == Ready ? ErrorCode.NotCoordinator : ErrorCode.RequestTimedOut,
            _ => ErrorCode.None
        });

        IReadOnlyDictionary<string, DeleteShareGroupResult> results = await admin.DeleteShareGroupsAsync([Ready, Slow]);

        await Assert.That(results[Ready].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[Slow].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(readyRequests).IsEqualTo(5);
        await Assert.That(slowRequests).IsEqualTo(5);
    }

    [Test]
    public async Task StableOffsetQuery_RetriesOfOneGroupAreNotChargedToAnother()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupLookup(connection, _ => ErrorCode.None);
        int readyRequests = 0;
        int slowRequests = 0;
        // The unstable group fails for the first time when the other group has used three retries.
        SetupRequests(connection, group => group == Slow
            ? ++slowRequests <= 3 ? ErrorCode.RequestTimedOut : ErrorCode.None
            : ++readyRequests switch
            {
                <= 3 => ErrorCode.UnstableOffsetCommit,
                4 => ErrorCode.RequestTimedOut,
                _ => ErrorCode.None
            });

        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> results = await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Ready] = new(), [Slow] = new() },
            new ListConsumerGroupOffsetsOptions { RequireStable = true });

        await Assert.That(results[Ready].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[Slow].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(readyRequests).IsEqualTo(5);
        await Assert.That(slowRequests).IsEqualTo(4);
    }

    [Test]
    public async Task TransportFailureInOneGroup_DoesNotEndRetriesOfCoordinatorInAnother()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        int slowRequests = 0;
        int failedLookups = 0;
        SetupLookup(connection, group =>
        {
            if (group != Ready)
            {
                return ErrorCode.None;
            }

            failedLookups++;
            throw new IOException("unreachable");
        });
        SetupRequests(connection, _ => ++slowRequests <= FailuresBeforeSuccess ? ErrorCode.NotCoordinator : ErrorCode.None);

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([Ready, Slow]);

        await Assert.That(results[Slow].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[Ready].ErrorCode).IsEqualTo(ErrorCode.UnknownServerError);
        await Assert.That(failedLookups).IsEqualTo(4);
    }

    [Test]
    public async Task MutationInFlightAtTimeout_IsNotReportedAsEarlierRejection()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        SetupLookup(connection, _ => ErrorCode.None);
        int requests = 0;
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ++requests == 1
                ? ValueTask.FromResult(new DeleteGroupsResponse { Results = [new() { GroupId = Slow, ErrorCode = ErrorCode.NotCoordinator }] })
                : EndDeadlineInFlight(call.ArgAt<CancellationToken>(2)));

        KafkaTimeoutException? exception = await Assert.That(async () =>
                await admin.DeleteStreamsGroupsAsync([Slow]))
            .Throws<KafkaTimeoutException>();

        await Assert.That(((KafkaException)exception!.InnerException!).ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(requests).IsEqualTo(2);

        static ValueTask<DeleteGroupsResponse> EndDeadlineInFlight(CancellationToken token)
        {
            ValueTask<DeleteGroupsResponse> pending = NeverAnswerAsync(token);
            AdminDeadline.Expire(token);
            return pending;
        }

        static async ValueTask<DeleteGroupsResponse> NeverAnswerAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new System.Diagnostics.UnreachableException();
        }
    }

    [Test]
    public async Task StableOffsetQuery_ReadsUnstableGroupAgainWhileCoordinatorIsNotReady()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        await using AdminClient owned = admin;
        int slowLookups = 0;
        // The call ends on the attempt after the unstable group's third read.
        SetupLookup(connection, _ => ErrorCode.None, endsDeadline: group => group == Slow && ++slowLookups == 4);
        int unstableReads = 0;
        // The transaction ends after its second read. The coordinator is never ready.
        SetupRequests(connection, group => group == Slow
            ? ErrorCode.NotCoordinator
            : ++unstableReads <= 2 ? ErrorCode.UnstableOffsetCommit : ErrorCode.None);

        IReadOnlyDictionary<string, ConsumerGroupOffsetsResult> results = await admin.ListConsumerGroupOffsetsAsync(
            new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Ready] = new(), [Slow] = new() },
            new ListConsumerGroupOffsetsOptions { RequireStable = true });

        await Assert.That(results[Ready].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[Slow].ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(unstableReads).IsEqualTo(3);
        await Assert.That(slowLookups).IsEqualTo(4);
    }

    private static async Task<ErrorCode> InvokeAsync(AdminClient admin, Call call)
    {
        switch (call)
        {
            case Call.DescribeConsumerGroups:
                return (await admin.DescribeConsumerGroupsAsync([Slow])).ContainsKey(Slow) ? ErrorCode.None : ErrorCode.UnknownServerError;
            case Call.ListConsumerGroupOffsets:
                await admin.ListConsumerGroupOffsetsAsync(Slow);
                return ErrorCode.None;
            case Call.ListConsumerGroupOffsetsBatch:
                return (await admin.ListConsumerGroupOffsetsAsync(
                    new Dictionary<string, ListConsumerGroupOffsetsSpec> { [Slow] = new() }))[Slow].ErrorCode;
            case Call.DeleteConsumerGroups:
                await admin.DeleteConsumerGroupsAsync([Slow]);
                return ErrorCode.None;
            case Call.DeleteConsumerGroupsDetailed:
                return (await admin.DeleteConsumerGroupsDetailedAsync([Slow]))[Slow].ErrorCode ?? ErrorCode.UnknownServerError;
            case Call.DeleteShareGroups:
                return (await admin.DeleteShareGroupsAsync([Slow]))[Slow].ErrorCode;
            case Call.DeleteStreamsGroups:
                return (await admin.DeleteStreamsGroupsAsync([Slow]))[Slow].ErrorCode;
            case Call.AlterStreamsGroupOffsets:
                return (await admin.AlterStreamsGroupOffsetsAsync(
                    Slow, [new TopicPartitionOffset(s_partition.Topic, s_partition.Partition, 1)]))[s_partition].ErrorCode;
            case Call.DeleteStreamsGroupOffsets:
                return (await admin.DeleteStreamsGroupOffsetsAsync(Slow, [s_partition]))[s_partition].ErrorCode;
            default:
                throw new ArgumentOutOfRangeException(nameof(call));
        }
    }

    private static (AdminClient Admin, IKafkaConnection Connection) CreateAdmin(
        int apiTimeoutMs = AdminClient.DefaultApiTimeoutMs,
        int? unreachableBroker = null)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<int>() == unreachableBroker
            ? throw new IOException("unreachable")
            : ValueTask.FromResult(connection));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(connection));

        // Offset requests stay below the versions that need topic IDs.
        ApiVersion[] versions =
        [
            new(ApiKey.Metadata, 9, 13),
            new(ApiKey.FindCoordinator, 4, 5),
            new(ApiKey.ConsumerGroupDescribe, 0, 1),
            new(ApiKey.DeleteGroups, 0, 2),
            new(ApiKey.OffsetFetch, 8, 9),
            new(ApiKey.OffsetCommit, 8, 9),
            new(ApiKey.OffsetDelete, 0, 0)
        ];
        var metadata = new MetadataResponse
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            ControllerId = 1,
            Topics = []
        };
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse { ErrorCode = ErrorCode.None, ApiKeys = versions }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(metadata));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(metadata);
        foreach (ApiVersion version in versions)
        {
            metadataManager.SetApiVersion(version.ApiKey, version.MinVersion, version.MaxVersion);
        }

        var options = new AdminClientOptions { BootstrapServers = ["localhost:9092"], RetryBackoffMs = 1, RetryBackoffMaxMs = 5 };
        return (new AdminClient(options, pool, metadataManager, ownsResources: true) { DefaultApiTimeoutBudgetMs = apiTimeoutMs }, connection);
    }

    // endsDeadline picks the lookup during which the call's deadline expires. That lookup gets no
    // answer, so the call reports what earlier attempts returned.
    private static void SetupLookup(
        IKafkaConnection connection,
        Func<string, ErrorCode> respond,
        Func<string, int>? coordinatorOf = null,
        Func<string, bool>? endsDeadline = null)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                string group = call.Arg<FindCoordinatorRequest>().Key;
                if (endsDeadline?.Invoke(group) == true)
                {
                    CancellationToken token = call.ArgAt<CancellationToken>(2);
                    AdminDeadline.Expire(token);
                    return ValueTask.FromCanceled<FindCoordinatorResponse>(token);
                }

                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators = [new() { Key = group, NodeId = coordinatorOf?.Invoke(group) ?? 1, Host = "localhost", Port = 9092, ErrorCode = respond(group) }]
                });
            });
    }

    private static void SetupRequests(IKafkaConnection connection, Func<string, ErrorCode> respond)
    {
        connection.SendAsync<ConsumerGroupDescribeRequest, ConsumerGroupDescribeResponse>(
                Arg.Any<ConsumerGroupDescribeRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(new ConsumerGroupDescribeResponse
            {
                Groups = call.Arg<ConsumerGroupDescribeRequest>().GroupIds.Select(group => new ConsumerGroupDescribeGroup
                {
                    GroupId = group,
                    ErrorCode = respond(group),
                    GroupState = "Stable",
                    AssignorName = "uniform",
                    Members = []
                }).ToArray()
            }));
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results = call.Arg<DeleteGroupsRequest>().GroupsNames
                    .Select(group => new DeleteGroupsResponseResult { GroupId = group, ErrorCode = respond(group) }).ToArray()
            }));
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetFetchRequest request = call.Arg<OffsetFetchRequest>();
                IEnumerable<string> groups = request.Groups?.Select(static group => group.GroupId) ?? [request.GroupId!];
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups = groups.Select(group => new OffsetFetchResponseGroup
                    {
                        GroupId = group,
                        ErrorCode = respond(group),
                        Topics = []
                    }).ToArray()
                });
            });
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(new OffsetCommitResponse
            {
                Topics =
                [
                    new()
                    {
                        Name = s_partition.Topic,
                        Partitions = [new() { PartitionIndex = s_partition.Partition, ErrorCode = respond(call.Arg<OffsetCommitRequest>().GroupId) }]
                    }
                ]
            }));
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ErrorCode error = respond(call.Arg<OffsetDeleteRequest>().GroupId);
                return ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = error,
                    Topics = error != ErrorCode.None
                        ? []
                        : [new() { Name = s_partition.Topic, Partitions = [new() { PartitionIndex = s_partition.Partition, ErrorCode = ErrorCode.None }] }]
                });
            });
    }
}
