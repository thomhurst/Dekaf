using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientStreamsGroupManagementTests
{
    private const string FirstGroup = "streams-a";
    private const string SecondGroup = "streams-b";
    private const string ThirdGroup = "streams-c";
    private const string Topic = "input";
    private static readonly Guid s_topicId = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");

    [Test]
    public async Task Operations_RejectInvalidInputs()
    {
        (AdminClient admin, IKafkaConnection _) = CreateAdmin();

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await admin.ListStreamsGroupOffsetsAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.ListStreamsGroupOffsetsAsync(new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [""] = new()
            }));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.AlterStreamsGroupOffsetsAsync(FirstGroup,
                [new TopicPartitionOffset(Topic, 0, 1), new TopicPartitionOffset(Topic, 0, 2)]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await admin.AlterStreamsGroupOffsetsAsync(FirstGroup,
                [new TopicPartitionOffset(Topic, 0, -1)]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await admin.DeleteStreamsGroupOffsetsAsync(
                FirstGroup,
                [],
                new DeleteStreamsGroupOffsetsOptions { TimeoutMs = -1 }));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await admin.DeleteStreamsGroupsAsync([FirstGroup, FirstGroup]));
    }

    [Test]
    public async Task Operations_EmptyInputsReturnWithoutNetworkCalls()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();

        await Assert.That(await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>())).IsEmpty();
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> emptySelection = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [] }
            });
        await Assert.That(await admin.AlterStreamsGroupOffsetsAsync(FirstGroup, [])).IsEmpty();
        await Assert.That(await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [])).IsEmpty();
        await Assert.That(await admin.DeleteStreamsGroupsAsync([])).IsEmpty();

        await Assert.That(emptySelection).HasSingleItem();
        await Assert.That(emptySelection[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(emptySelection[FirstGroup].Offsets).IsEmpty();

        await connection.DidNotReceive().SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Any<FindCoordinatorRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Operations_PreCancelledTokenStopsBeforeNetworkCalls()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await admin.DeleteStreamsGroupsAsync([FirstGroup], cancellationToken: cancellation.Token));

        await connection.DidNotReceive().SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
            Arg.Any<FindCoordinatorRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_PreservesGroupAndPartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetFetchRequest request = call.ArgAt<OffsetFetchRequest>(0);
                return ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = request.Groups![0].GroupId,
                            ErrorCode = ErrorCode.GroupAuthorizationFailed,
                            Topics = []
                        },
                        new OffsetFetchResponseGroup
                        {
                            GroupId = request.Groups[1].GroupId,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = s_topicId,
                                    Partitions =
                                    [
                                        Offset(0, 42, ErrorCode.None),
                                        Offset(1, -1, ErrorCode.TopicAuthorizationFailed)
                                    ]
                                }
                            ]
                        }
                    ]
                });
            });

        var specs = new Dictionary<string, ListStreamsGroupOffsetsSpec>
        {
            [FirstGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] },
            [SecondGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0), new TopicPartition(Topic, 1)] }
        };
        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(specs, new ListStreamsGroupOffsetsOptions
        {
            RequireStable = true
        });

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(results[SecondGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(42);
        await Assert.That(results[SecondGroup].Offsets[new TopicPartition(Topic, 1)].ErrorCode)
            .IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request =>
                request != null && request.RequireStable && request.Groups!.Count == 2 &&
                request.Groups.All(group => group.Topics![0].TopicId == s_topicId)),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_PreservesCoordinatorErrorAndListsSiblingGroup()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupSelectiveFindCoordinatorError(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = SecondGroup,
                        ErrorCode = ErrorCode.None,
                        Topics = []
                    }
                ]
            }));
        var specs = new Dictionary<string, ListStreamsGroupOffsetsSpec>
        {
            [FirstGroup] = new(),
            [SecondGroup] = new()
        };

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(specs);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request =>
                request.Groups!.Count == 1 && request.Groups[0].GroupId == SecondGroup),
            9,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_ContinuesAfterSiblingCoordinatorSendFailure()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupSeparateCoordinators(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetFetchRequest request = call.ArgAt<OffsetFetchRequest>(0);
                string groupId = request.Groups![0].GroupId;
                return groupId == FirstGroup
                    ? ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable."))
                    : ValueTask.FromResult(new OffsetFetchResponse
                    {
                        Groups =
                        [
                            new OffsetFetchResponseGroup
                            {
                                GroupId = groupId,
                                ErrorCode = ErrorCode.None,
                                Topics = []
                            }
                        ]
                    });
            });

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new(),
                [SecondGroup] = new()
            });

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.UnknownServerError);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request =>
                request.Groups!.Count == 1 && request.Groups[0].GroupId == SecondGroup),
            9,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_V6SendFailureDoesNotStarveSiblingGroup()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(offsetFetchMaxVersion: 6);
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                6,
                Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<OffsetFetchRequest>(0).GroupId == FirstGroup
                ? ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable."))
                : ValueTask.FromResult(new OffsetFetchResponse
                {
                    ErrorCode = ErrorCode.None,
                    Topics = []
                }));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new(),
                [SecondGroup] = new()
            });

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.UnknownServerError);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request => request.GroupId == SecondGroup),
            6,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_FetchAllUsesV9NamesForMixedBatchWithEmptyTopicCache()
    {
        (AdminClient admin, IKafkaConnection connection, _) = CreateAdminWithPool(refreshBrokersOnly: true);
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = FirstGroup,
                        ErrorCode = ErrorCode.None,
                        Topics = [new OffsetFetchResponseTopic { Name = Topic, Partitions = [Offset(1, 42, ErrorCode.None)] }]
                    },
                    new OffsetFetchResponseGroup
                    {
                        GroupId = SecondGroup,
                        ErrorCode = ErrorCode.None,
                        Topics = [new OffsetFetchResponseTopic { Name = Topic, Partitions = [Offset(0, 17, ErrorCode.None)] }]
                    }
                ]
            }));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new(),
                [SecondGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] }
            });

        await Assert.That(results[FirstGroup].Offsets[new TopicPartition(Topic, 1)].Offset).IsEqualTo(42);
        await Assert.That(results[SecondGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(17);
        await connection.Received(1).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request => request.Groups!.Count == 2 &&
                request.Groups.Any(group => group.GroupId == FirstGroup && group.Topics == null) &&
                request.Groups.Any(group => group.GroupId == SecondGroup && group.Topics![0].Name == Topic)),
            9,
            Arg.Any<CancellationToken>());
        await connection.DidNotReceive().SendAsync<MetadataRequest, MetadataResponse>(
            Arg.Any<MetadataRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_RetriesTransientPartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(ListResponse(Offset(0, -1, ErrorCode.UnstableOffsetCommit))),
                ValueTask.FromResult(ListResponse(Offset(0, 42, ErrorCode.None))));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] }
            },
            new ListStreamsGroupOffsetsOptions { RequireStable = true });

        await Assert.That(results[FirstGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(42);
        await connection.Received(2).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_RetryLimitOfOneGroupDoesNotApplyToCoordinatorOfAnother()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        int requests = 0;
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = FirstGroup,
                        ErrorCode = ErrorCode.None,
                        Topics =
                        [
                            new OffsetFetchResponseTopic
                            {
                                TopicId = s_topicId,
                                Partitions = [Offset(0, 42, ErrorCode.None)]
                            }
                        ]
                    },
                    new OffsetFetchResponseGroup
                    {
                        GroupId = SecondGroup,
                        ErrorCode = ErrorCode.RequestTimedOut,
                        Topics = []
                    },
                    new OffsetFetchResponseGroup
                    {
                        GroupId = ThirdGroup,
                        ErrorCode = ++requests <= 6 ? ErrorCode.CoordinatorLoadInProgress : ErrorCode.None,
                        Topics =
                        [
                            new OffsetFetchResponseTopic
                            {
                                TopicId = s_topicId,
                                Partitions = [Offset(0, 43, ErrorCode.None)]
                            }
                        ]
                    }
                ]
            }));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] },
                [SecondGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] },
                [ThirdGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] }
            });

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[FirstGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(42);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(results[SecondGroup].Offsets).IsEmpty();
        await Assert.That(results[ThirdGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[ThirdGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(43);
        await Assert.That(requests).IsEqualTo(7);
        // The second group's error has a retry limit. The third group's coordinator needs longer.
        await connection.Received(4).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request => request.Groups!.Any(group => group.GroupId == SecondGroup)),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_PreservesLastPartitionOutcomesWhenLaterRetriesFail()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(ListResponse(
                    Offset(0, 42, ErrorCode.None),
                    Offset(1, -1, ErrorCode.RequestTimedOut))),
                ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable.")),
                ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable.")),
                ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable.")));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new()
                {
                    TopicPartitions =
                    [
                        new TopicPartition(Topic, 0),
                        new TopicPartition(Topic, 1)
                    ]
                }
            });

        StreamsGroupOffsetsResult result = results[FirstGroup];
        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(42);
        await Assert.That(result.Offsets[new TopicPartition(Topic, 0)].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.Offsets[new TopicPartition(Topic, 1)].ErrorCode)
            .IsEqualTo(ErrorCode.RequestTimedOut);
        await connection.Received(4).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_FinalGroupErrorOverlaysResponseSnapshot()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        var groupTimeout = new OffsetFetchResponse
        {
            Groups =
            [
                new OffsetFetchResponseGroup
                {
                    GroupId = FirstGroup,
                    ErrorCode = ErrorCode.RequestTimedOut,
                    Topics = []
                }
            ]
        };
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(ListResponse(
                    Offset(0, 42, ErrorCode.None),
                    Offset(1, -1, ErrorCode.RequestTimedOut))),
                ValueTask.FromResult(groupTimeout),
                ValueTask.FromResult(groupTimeout),
                ValueTask.FromResult(groupTimeout));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new()
                {
                    TopicPartitions =
                    [
                        new TopicPartition(Topic, 0),
                        new TopicPartition(Topic, 1)
                    ]
                }
            });

        StreamsGroupOffsetsResult result = results[FirstGroup];
        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(result.Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(42);
        await Assert.That(result.Offsets[new TopicPartition(Topic, 0)].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(result.Offsets[new TopicPartition(Topic, 1)].ErrorCode)
            .IsEqualTo(ErrorCode.RequestTimedOut);
        await connection.Received(4).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_TopicIdMismatchPreservesSiblingGroupResult()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        var mismatchTopicId = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = FirstGroup,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = mismatchTopicId,
                                    Partitions = [Offset(0, 10, ErrorCode.None)]
                                }
                            ]
                        },
                            new OffsetFetchResponseGroup
                            {
                                GroupId = SecondGroup,
                                ErrorCode = ErrorCode.None,
                                Topics =
                                [
                                    new OffsetFetchResponseTopic
                                    {
                                        TopicId = s_topicId,
                                        Partitions = [Offset(0, 20, ErrorCode.None)]
                                    }
                                ]
                            }
                    ]
                }),
                ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = FirstGroup,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = s_topicId,
                                    Partitions = [Offset(0, 30, ErrorCode.None)]
                                }
                            ]
                        }
                    ]
                }));

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] },
                [SecondGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] }
            });

        await Assert.That(results[FirstGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(30);
        await Assert.That(results[SecondGroup].Offsets[new TopicPartition(Topic, 0)].Offset).IsEqualTo(20);
        await connection.Received(2).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_MissingTopicIdDoesNotStarveSiblingGroup()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = SecondGroup,
                        ErrorCode = ErrorCode.None,
                        Topics =
                        [
                            new OffsetFetchResponseTopic
                            {
                                TopicId = s_topicId,
                                Partitions = [Offset(0, 42, ErrorCode.None)]
                            }
                        ]
                    }
                ]
            }));
        var missing = new TopicPartition("missing", 0);
        var valid = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [missing] },
                [SecondGroup] = new() { TopicPartitions = [valid] }
            });

        await Assert.That(results[FirstGroup].Offsets[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(results[SecondGroup].Offsets[valid].Offset).IsEqualTo(42);
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_MissingTopicIdPreservesValidSiblingTopic()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = FirstGroup,
                        ErrorCode = ErrorCode.None,
                        Topics =
                        [
                            new OffsetFetchResponseTopic
                            {
                                TopicId = s_topicId,
                                Partitions = [Offset(0, 42, ErrorCode.None)]
                            }
                        ]
                    }
                ]
            }));
        var valid = new TopicPartition(Topic, 0);
        var missing = new TopicPartition("missing", 0);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [valid, missing] }
            });

        await Assert.That(results[FirstGroup].Offsets[valid].Offset).IsEqualTo(42);
        await Assert.That(results[FirstGroup].Offsets[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await connection.Received(4).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Is<OffsetFetchRequest>(request =>
                request.Groups![0].Topics!.Count == 1 && request.Groups[0].Topics![0].Name == Topic),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_RetryExhaustionPreservesResponseSnapshot()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = FirstGroup,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = s_topicId,
                                    Partitions = [Offset(0, 42, ErrorCode.None)]
                                }
                            ]
                        }
                    ]
                }),
                ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable.")),
                ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable.")),
                ValueTask.FromException<OffsetFetchResponse>(new IOException("Coordinator unavailable.")));
        var valid = new TopicPartition(Topic, 0);
        var missing = new TopicPartition("missing", 0);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [valid, missing] }
            });

        await Assert.That(results[FirstGroup].Offsets[valid].Offset).IsEqualTo(42);
        await Assert.That(results[FirstGroup].Offsets[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await connection.Received(4).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_RetryExhaustionPreservesMappingDetailsAndGroupError()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetFetchResponse
            {
                Groups =
                [
                    new OffsetFetchResponseGroup
                    {
                        GroupId = FirstGroup,
                        ErrorCode = ErrorCode.RequestTimedOut,
                        Topics = []
                    }
                ]
            }));
        var valid = new TopicPartition(Topic, 0);
        var missing = new TopicPartition("missing", 0);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [valid, missing] }
            });

        StreamsGroupOffsetsResult result = results[FirstGroup];
        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(result.Offsets[valid].ErrorCode).IsEqualTo(ErrorCode.UnknownServerError);
        await Assert.That(result.Offsets[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await connection.Received(4).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_RetriesMissingTopicIdAfterMetadataRefresh()
    {
        const string RefreshedTopic = "created-after-cache";
        var refreshedTopicId = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(MetadataResponseFor(
                (Topic, s_topicId),
                (RefreshedTopic, refreshedTopicId))));
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = SecondGroup,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = s_topicId,
                                    Partitions = [Offset(0, 42, ErrorCode.None)]
                                }
                            ]
                        }
                    ]
                }),
                ValueTask.FromResult(new OffsetFetchResponse
                {
                    Groups =
                    [
                        new OffsetFetchResponseGroup
                        {
                            GroupId = FirstGroup,
                            ErrorCode = ErrorCode.None,
                            Topics =
                            [
                                new OffsetFetchResponseTopic
                                {
                                    TopicId = refreshedTopicId,
                                    Partitions = [Offset(0, 84, ErrorCode.None)]
                                }
                            ]
                        }
                    ]
                }));
        var refreshed = new TopicPartition(RefreshedTopic, 0);
        var cached = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [refreshed] },
                [SecondGroup] = new() { TopicPartitions = [cached] }
            });

        await Assert.That(results[FirstGroup].Offsets[refreshed].Offset).IsEqualTo(84);
        await Assert.That(results[SecondGroup].Offsets[cached].Offset).IsEqualTo(42);
        await connection.Received(1).SendAsync<MetadataRequest, MetadataResponse>(
            Arg.Any<MetadataRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await connection.Received(2).SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_RequireStableRejectsOffsetFetchV6()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin(offsetFetchMaxVersion: 6);
        SetupFindCoordinator(connection);

        await Assert.ThrowsAsync<BrokerVersionException>(async () =>
            await admin.ListStreamsGroupOffsetsAsync(
                new Dictionary<string, ListStreamsGroupOffsetsSpec>
                {
                    [FirstGroup] = new() { TopicPartitions = [new TopicPartition(Topic, 0)] }
                },
                new ListStreamsGroupOffsetsOptions { RequireStable = true }));

        await connection.DidNotReceive().SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
            Arg.Any<OffsetFetchRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_PreservesPartitionErrorsAndTopicIds()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetCommitResponse
            {
                Topics =
                [
                    new OffsetCommitResponseTopic
                    {
                        TopicId = s_topicId,
                        Partitions =
                        [
                            Commit(0, ErrorCode.None),
                            Commit(1, ErrorCode.TopicAuthorizationFailed)
                        ]
                    }
                ]
            }));

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(FirstGroup,
            [new TopicPartitionOffset(Topic, 0, 42), new TopicPartitionOffset(Topic, 1, 43)]);

        await Assert.That(results[new TopicPartition(Topic, 0)].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[new TopicPartition(Topic, 1)].ErrorCode)
            .IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Is<OffsetCommitRequest>(request => request != null && request.Topics[0].TopicId == s_topicId),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_MissingTopicIdPreservesValidAlteration()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CommitResponse(Commit(0, ErrorCode.None))));
        var valid = new TopicPartition(Topic, 0);
        var missing = new TopicPartition("missing", 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [
                new TopicPartitionOffset(valid.Topic, valid.Partition, 42),
                new TopicPartitionOffset(missing.Topic, missing.Partition, 84)
            ]);

        await Assert.That(results[valid].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Is<OffsetCommitRequest>(request => request.Topics.Count == 1 && request.Topics[0].Name == Topic),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_RetryExhaustionPreservesMappingError()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CommitResponse(Commit(0, ErrorCode.RequestTimedOut))));
        var retriable = new TopicPartition(Topic, 0);
        var missing = new TopicPartition("missing", 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [
                new TopicPartitionOffset(retriable.Topic, retriable.Partition, 42),
                new TopicPartitionOffset(missing.Topic, missing.Partition, 84)
            ]);

        await Assert.That(results[retriable].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(results[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await connection.Received(4).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_SendFailurePreservesMappingErrorOfUnsentPartition()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromException<OffsetCommitResponse>(new IOException("Coordinator unavailable.")));

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [new TopicPartitionOffset(Topic, 0, 42), new TopicPartitionOffset("missing", 0, 43)]);

        await Assert.That(results[new TopicPartition(Topic, 0)].ErrorCode).IsEqualTo(ErrorCode.UnknownServerError);
        await Assert.That(results[new TopicPartition("missing", 0)].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_RetryExhaustionPreservesResponseMismatch()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        var mismatchTopicId = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetCommitResponse
            {
                Topics =
                [
                    new OffsetCommitResponseTopic
                    {
                        TopicId = mismatchTopicId,
                        Partitions = [Commit(0, ErrorCode.None)]
                    }
                ]
            }));
        var mismatched = new TopicPartition(Topic, 0);
        var missing = new TopicPartition("missing", 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [
                new TopicPartitionOffset(mismatched.Topic, mismatched.Partition, 42),
                new TopicPartitionOffset(missing.Topic, missing.Partition, 84)
            ]);

        await Assert.That(results[mismatched].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(results[missing].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await connection.Received(4).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_RetriesMissingTopicIdAfterMetadataRefresh()
    {
        const string RefreshedTopic = "created-after-cache";
        var refreshedTopicId = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(MetadataResponseFor(
                (Topic, s_topicId),
                (RefreshedTopic, refreshedTopicId))));
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                OffsetCommitRequest request = call.ArgAt<OffsetCommitRequest>(0);
                return ValueTask.FromResult(new OffsetCommitResponse
                {
                    Topics = request.Topics.Select(static topic => new OffsetCommitResponseTopic
                    {
                        TopicId = topic.TopicId,
                        Partitions = topic.Partitions.Select(static partition =>
                            Commit(partition.PartitionIndex, ErrorCode.None)).ToArray()
                    }).ToArray()
                });
            });
        var cached = new TopicPartition(Topic, 0);
        var refreshed = new TopicPartition(RefreshedTopic, 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [
                new TopicPartitionOffset(cached.Topic, cached.Partition, 42),
                new TopicPartitionOffset(refreshed.Topic, refreshed.Partition, 84)
            ]);

        await Assert.That(results.Values.All(static result => result.ErrorCode == ErrorCode.None)).IsTrue();
        await connection.Received(1).SendAsync<MetadataRequest, MetadataResponse>(
            Arg.Any<MetadataRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Is<OffsetCommitRequest>(request =>
                request.Topics.Count == 1 && request.Topics[0].TopicId == s_topicId),
            10,
            Arg.Any<CancellationToken>());
        await connection.Received(1).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Is<OffsetCommitRequest>(request =>
                request.Topics.Count == 1 && request.Topics[0].TopicId == refreshedTopicId),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_TopicIdMismatchPreservesValidPartition()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        var mismatchTopicId = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                10,
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetCommitResponse
            {
                Topics =
                [
                    new OffsetCommitResponseTopic
                    {
                        TopicId = s_topicId,
                        Partitions = [Commit(0, ErrorCode.None)]
                    },
                    new OffsetCommitResponseTopic
                    {
                        TopicId = mismatchTopicId,
                        Partitions = [Commit(1, ErrorCode.None)]
                    }
                ]
            }));
        var valid = new TopicPartition(Topic, 0);
        var unmatched = new TopicPartition(Topic, 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [
                new TopicPartitionOffset(valid.Topic, valid.Partition, 42),
                new TopicPartitionOffset(unmatched.Topic, unmatched.Partition, 43)
            ]);

        await Assert.That(results[valid].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[unmatched].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
    }

    [Test]
    public async Task OffsetMutations_PreserveCoordinatorLookupErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinatorError(connection, ErrorCode.GroupAuthorizationFailed);
        var partition = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> altered = await admin.AlterStreamsGroupOffsetsAsync(
            FirstGroup,
            [new TopicPartitionOffset(partition.Topic, partition.Partition, 42)]);
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> deleted = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [partition]);

        await Assert.That(altered[partition].ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(deleted[partition].ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await connection.DidNotReceive().SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await connection.DidNotReceive().SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_CoordinatorLookupErrorOverlaysResponseSnapshotAtTimeout()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        int lookups = 0;
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++lookups == 3)
                {
                    // The first attempt returned the offsets and the second the lookup error.
                    CancellationToken token = call.ArgAt<CancellationToken>(2);
                    AdminDeadline.Expire(token);
                    return ValueTask.FromCanceled<FindCoordinatorResponse>(token);
                }

                return ValueTask.FromResult(CoordinatorResponse(
                    call.ArgAt<FindCoordinatorRequest>(0).Key,
                    lookups == 1 ? ErrorCode.None : ErrorCode.NotCoordinator));
            });
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(ListResponse(
                Offset(0, 42, ErrorCode.None),
                Offset(1, -1, ErrorCode.RequestTimedOut))));
        var firstPartition = new TopicPartition(Topic, 0);
        var secondPartition = new TopicPartition(Topic, 1);

        IReadOnlyDictionary<string, StreamsGroupOffsetsResult> results = await admin.ListStreamsGroupOffsetsAsync(
            new Dictionary<string, ListStreamsGroupOffsetsSpec>
            {
                [FirstGroup] = new() { TopicPartitions = [firstPartition, secondPartition] }
            });

        StreamsGroupOffsetsResult result = results[FirstGroup];
        await Assert.That(result.ErrorCode).IsEqualTo(ErrorCode.NotCoordinator);
        await Assert.That(result.Offsets[firstPartition].Offset).IsEqualTo(42);
        await Assert.That(result.Offsets[secondPartition].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(lookups).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task OffsetMutations_RequestFailuresCountTowardEachPartitionsRetryLimit(bool delete)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        var limited = new TopicPartition(Topic, 0);
        var moved = new TopicPartition(Topic, 1);
        int requests = 0;
        int limitedRequests = 0;
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ErrorCode movedError = NextAnswer(call.ArgAt<OffsetCommitRequest>(0).Topics
                    .Any(static topic => topic.Partitions.Any(static partition => partition.PartitionIndex == 0)));
                return ValueTask.FromResult(CommitResponse(Commit(0, ErrorCode.RequestTimedOut), Commit(1, movedError)));
            });
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                ErrorCode movedError = NextAnswer(call.ArgAt<OffsetDeleteRequest>(0).Topics
                    .Any(static topic => topic.Partitions.Any(static partition => partition.PartitionIndex == 0)));
                return ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.RequestTimedOut), Deleted(1, movedError)));
            });

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = delete
            ? await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [limited, moved])
            : await admin.AlterStreamsGroupOffsetsAsync(
                FirstGroup,
                [new TopicPartitionOffset(Topic, 0, 42), new TopicPartitionOffset(Topic, 1, 43)]);

        await Assert.That(results[limited].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(results[moved].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(limitedRequests).IsEqualTo(4);
        await Assert.That(requests).IsEqualTo(10);

        // Three requests fail as a whole. Then the second partition's coordinator is not ready for six.
        ErrorCode NextAnswer(bool includesLimited)
        {
            requests++;
            limitedRequests += includesLimited ? 1 : 0;
            if (requests <= 3)
            {
                throw new IOException("Coordinator unavailable.");
            }

            return requests < 10 ? ErrorCode.NotCoordinator : ErrorCode.None;
        }
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_RetriesTransientAndMissingPartitions()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(CommitResponse(Commit(0, ErrorCode.RequestTimedOut))),
                ValueTask.FromResult(CommitResponse(
                    Commit(0, ErrorCode.None),
                    Commit(1, ErrorCode.None))));

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(FirstGroup,
            [new TopicPartitionOffset(Topic, 0, 42), new TopicPartitionOffset(Topic, 1, 43)]);

        await Assert.That(results.Values.All(result => result.ErrorCode == ErrorCode.None)).IsTrue();
        await connection.Received(2).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AlterStreamsGroupOffsetsAsync_ReturnsFinalRetriablePartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
                Arg.Any<OffsetCommitRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CommitResponse(
                Commit(0, ErrorCode.None),
                Commit(1, ErrorCode.RequestTimedOut))));
        var firstPartition = new TopicPartition(Topic, 0);
        var secondPartition = new TopicPartition(Topic, 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.AlterStreamsGroupOffsetsAsync(FirstGroup,
            [new TopicPartitionOffset(Topic, 0, 42), new TopicPartitionOffset(Topic, 1, 43)]);

        await Assert.That(results[firstPartition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[secondPartition].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await connection.Received(4).SendAsync<OffsetCommitRequest, OffsetCommitResponse>(
            Arg.Any<OffsetCommitRequest>(),
            10,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_PreservesPartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new OffsetDeleteResponse
            {
                ErrorCode = ErrorCode.None,
                Topics =
                [
                    new OffsetDeleteResponseTopic
                    {
                        Name = Topic,
                        Partitions =
                        [
                            Deleted(0, ErrorCode.None),
                            Deleted(1, ErrorCode.GroupSubscribedToTopic)
                        ]
                    }
                ]
            }));

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup,
            [new TopicPartition(Topic, 0), new TopicPartition(Topic, 1)]);

        await Assert.That(results[new TopicPartition(Topic, 0)].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[new TopicPartition(Topic, 1)].ErrorCode)
            .IsEqualTo(ErrorCode.GroupSubscribedToTopic);
        await connection.Received(1).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_RetriesTransientPartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.RequestTimedOut))),
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.None))));

        var partition = new TopicPartition(Topic, 0);
        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [partition]);

        await Assert.That(results[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(2).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_ReturnsFinalRetriablePartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(DeleteOffsetsResponse(
                Deleted(0, ErrorCode.None),
                Deleted(1, ErrorCode.RequestTimedOut))));
        var firstPartition = new TopicPartition(Topic, 0);
        var secondPartition = new TopicPartition(Topic, 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(
            FirstGroup,
            [firstPartition, secondPartition]);

        await Assert.That(results[firstPartition].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[secondPartition].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await connection.Received(4).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_RetriesMetadataRefreshGroupErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.BrokerNotAvailable,
                    Topics = []
                }),
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.None))));
        var partition = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [partition]);

        await Assert.That(results[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(2).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_RetriesOnlyMetadataRefreshPartitionErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(DeleteOffsetsResponse(
                    Deleted(0, ErrorCode.None),
                    Deleted(1, ErrorCode.BrokerNotAvailable))),
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(1, ErrorCode.None))));
        var firstPartition = new TopicPartition(Topic, 0);
        var secondPartition = new TopicPartition(Topic, 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [firstPartition, secondPartition]);

        await Assert.That(results.Values.All(static result => result.ErrorCode == ErrorCode.None)).IsTrue();
        await connection.Received(1).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Is<OffsetDeleteRequest>(request =>
                request.Topics.Count == 1 &&
                request.Topics[0].Partitions.Count == 1 &&
                request.Topics[0].Partitions[0].PartitionIndex == 1),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_GroupMissingAfterPartitionRetryIsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.RequestTimedOut))),
                ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    Topics = []
                }));
        var partition = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [partition]);

        await Assert.That(results[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(2).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_GroupMissingAfterMetadataErrorRemainsMissing()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.UnknownTopicOrPartition))),
                ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    Topics = []
                }));
        var partition = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [partition]);

        await Assert.That(results[partition].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await connection.Received(2).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_GroupMissingConfirmsOnlyAmbiguousPartitions()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(DeleteOffsetsResponse(Deleted(0, ErrorCode.RequestTimedOut))),
                ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    Topics = []
                }));
        var ambiguous = new TopicPartition(Topic, 0);
        var omitted = new TopicPartition(Topic, 1);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [ambiguous, omitted]);

        await Assert.That(results[ambiguous].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[omitted].ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
    }

    [Test]
    public async Task DeleteStreamsGroupOffsetsAsync_GroupMissingAfterGroupTimeoutIsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.RequestTimedOut,
                    Topics = []
                }),
                ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    Topics = []
                }));
        var partition = new TopicPartition(Topic, 0);

        IReadOnlyDictionary<TopicPartition, StreamsGroupOffsetOperationResult> results = await admin.DeleteStreamsGroupOffsetsAsync(FirstGroup, [partition]);

        await Assert.That(results[partition].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(2).SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
            Arg.Any<OffsetDeleteRequest>(),
            0,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_PreservesPerGroupErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results =
                [
                    DeletedGroup(FirstGroup, ErrorCode.None),
                    DeletedGroup(SecondGroup, ErrorCode.NonEmptyGroup)
                ]
            }));

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.NonEmptyGroup);
        await connection.Received(1).SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
            Arg.Is<DeleteGroupsRequest>(request => request != null && request.GroupsNames.Count == 2),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_SurfacesBrokerErrorMessagePerGroup()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results =
                [
                    DeletedGroup(FirstGroup, ErrorCode.None),
                    new DeleteGroupsResponseResult
                    {
                        GroupId = SecondGroup,
                        ErrorCode = ErrorCode.GroupDeletionFailed,
                        ErrorMessage = "topology description could not be deleted"
                    }
                ]
            }));

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results[FirstGroup].ErrorMessage).IsNull();
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.GroupDeletionFailed);
        await Assert.That(results[SecondGroup].ErrorMessage).IsEqualTo("topology description could not be deleted");
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_RetriesTransientAndMissingGroups()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = [DeletedGroup(FirstGroup, ErrorCode.RequestTimedOut)]
                }),
                ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results =
                    [
                        DeletedGroup(FirstGroup, ErrorCode.None),
                        DeletedGroup(SecondGroup, ErrorCode.None)
                    ]
                }));

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results.Values.All(result => result.ErrorCode == ErrorCode.None)).IsTrue();
        await connection.Received(2).SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
            Arg.Any<DeleteGroupsRequest>(),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteStreamsGroupsAsync_OmittedGroupHasRetryLimitWhileCoordinatorOfAnotherIsNotReady(bool deletedByFirstRequest)
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        int requests = 0;
        int omittedRequests = 0;
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                requests++;
                omittedRequests += call.ArgAt<DeleteGroupsRequest>(0).GroupsNames.Contains(FirstGroup) ? 1 : 0;
                DeleteGroupsResponseResult second = DeletedGroup(
                    SecondGroup, requests <= 6 ? ErrorCode.NotCoordinator : ErrorCode.None);
                return ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = deletedByFirstRequest && requests == 2
                        ? [DeletedGroup(FirstGroup, ErrorCode.GroupIdNotFound), second]
                        : [second]
                });
            });

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results[FirstGroup].ErrorCode)
            .IsEqualTo(deletedByFirstRequest ? ErrorCode.None : ErrorCode.UnknownServerError);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(omittedRequests).IsEqualTo(deletedByFirstRequest ? 2 : 4);
        await Assert.That(requests).IsEqualTo(7);
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_GroupMissingAfterTimeoutIsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(
                ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = [DeletedGroup(FirstGroup, ErrorCode.RequestTimedOut)]
                }),
                ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = [DeletedGroup(FirstGroup, ErrorCode.GroupIdNotFound)]
                }));

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup]);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(2).SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
            Arg.Any<DeleteGroupsRequest>(),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_PreservesCoordinatorLookupErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupSelectiveFindCoordinatorError(connection);
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results = [DeletedGroup(SecondGroup, ErrorCode.None)]
            }));

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.GroupAuthorizationFailed);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(1).SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
            Arg.Is<DeleteGroupsRequest>(request =>
                request != null &&
                request.GroupsNames.Count == 1 &&
                request.GroupsNames[0] == SecondGroup),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_ContinuesAfterSiblingCoordinatorLeaseFailure()
    {
        (AdminClient admin, IKafkaConnection connection, IConnectionPool pool) = CreateAdminWithPool();
        SetupSeparateCoordinators(connection);
        pool.GetConnectionAsync(2, Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IKafkaConnection>(new IOException("Coordinator unavailable.")));
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                DeleteGroupsRequest request = call.ArgAt<DeleteGroupsRequest>(0);
                return ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = request.GroupsNames
                        .Select(groupId => DeletedGroup(groupId, ErrorCode.None))
                        .ToList()
                });
            });

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.UnknownServerError);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await connection.Received(1).SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
            Arg.Is<DeleteGroupsRequest>(request =>
                request.GroupsNames.Count == 1 && request.GroupsNames[0] == SecondGroup),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_ReturnsFinalRetriableErrors()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                DeleteGroupsRequest request = call.ArgAt<DeleteGroupsRequest>(0);
                return ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = request.GroupsNames
                        .Select(groupId => DeletedGroup(
                            groupId,
                            groupId == FirstGroup ? ErrorCode.None : ErrorCode.RequestTimedOut))
                        .ToList()
                });
            });

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup, SecondGroup]);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[SecondGroup].ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await connection.Received(4).SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
            Arg.Any<DeleteGroupsRequest>(),
            2,
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteStreamsGroupsAsync_ReturnsFinalRetriableBrokerErrorMessage()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        int lookups = 0;
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (++lookups == 1)
                {
                    return ValueTask.FromResult(CoordinatorResponse(FirstGroup, ErrorCode.None));
                }

                // The broker answered the first delete. End the deadline before the next one is sent.
                CancellationToken token = call.ArgAt<CancellationToken>(2);
                AdminDeadline.Expire(token);
                return ValueTask.FromCanceled<FindCoordinatorResponse>(token);
            });
        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results =
                [
                    new DeleteGroupsResponseResult
                    {
                        GroupId = FirstGroup,
                        ErrorCode = ErrorCode.CoordinatorLoadInProgress,
                        ErrorMessage = "coordinator is still loading"
                    }
                ]
            }));

        IReadOnlyDictionary<string, DeleteStreamsGroupResult> results = await admin.DeleteStreamsGroupsAsync([FirstGroup]);

        await Assert.That(results[FirstGroup].ErrorCode).IsEqualTo(ErrorCode.CoordinatorLoadInProgress);
        await Assert.That(results[FirstGroup].ErrorMessage).IsEqualTo("coordinator is still loading");
        await Assert.That(lookups).IsEqualTo(2);
    }

    [Test]
    public async Task ListStreamsGroupOffsetsAsync_OperationTimeoutThrowsKafkaTimeoutException()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdmin();
        SetupFindCoordinator(connection);
        connection.SendAsync<OffsetFetchRequest, OffsetFetchResponse>(
                Arg.Any<OffsetFetchRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call => WaitForCancellationAsync(call.ArgAt<CancellationToken>(2)));

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await admin.ListStreamsGroupOffsetsAsync(
                new Dictionary<string, ListStreamsGroupOffsetsSpec> { [FirstGroup] = new() },
                new ListStreamsGroupOffsetsOptions { TimeoutMs = 20 }));

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);
        await Assert.That(exception.Configured).IsEqualTo(TimeSpan.FromMilliseconds(20));
    }

    [Test]
    public async Task StreamsGroupExtensions_UnsupportedClientThrowsNotSupportedException()
    {
        IAdminClient admin = Substitute.For<IAdminClient>();

        async Task Act()
        {
            await admin.DeleteStreamsGroupsAsync([FirstGroup]);
        }

        await Assert.That(Act).Throws<NotSupportedException>();
    }

    private static OffsetFetchResponsePartition Offset(int partition, long offset, ErrorCode errorCode)
    {
        return new()
        {
            PartitionIndex = partition,
            CommittedOffset = offset,
            ErrorCode = errorCode
        };
    }

    private static OffsetFetchResponse ListResponse(params OffsetFetchResponsePartition[] partitions)
    {
        return new()
        {
            Groups =
            [
                new OffsetFetchResponseGroup
                {
                    GroupId = FirstGroup,
                    ErrorCode = ErrorCode.None,
                    Topics = [new OffsetFetchResponseTopic { TopicId = s_topicId, Partitions = partitions }]
                }
            ]
        };
    }

    private static OffsetCommitResponsePartition Commit(int partition, ErrorCode errorCode)
    {
        return new()
        {
            PartitionIndex = partition,
            ErrorCode = errorCode
        };
    }

    private static OffsetCommitResponse CommitResponse(params OffsetCommitResponsePartition[] partitions)
    {
        return new()
        {
            Topics = [new OffsetCommitResponseTopic { TopicId = s_topicId, Partitions = partitions }]
        };
    }

    private static OffsetDeleteResponsePartition Deleted(int partition, ErrorCode errorCode)
    {
        return new()
        {
            PartitionIndex = partition,
            ErrorCode = errorCode
        };
    }

    private static OffsetDeleteResponse DeleteOffsetsResponse(params OffsetDeleteResponsePartition[] partitions)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            Topics = [new OffsetDeleteResponseTopic { Name = Topic, Partitions = partitions }]
        };
    }

    private static DeleteGroupsResponseResult DeletedGroup(string groupId, ErrorCode errorCode)
    {
        return new()
        {
            GroupId = groupId,
            ErrorCode = errorCode
        };
    }

    private static async ValueTask<OffsetFetchResponse> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Cancellation was not observed.");
    }

    internal static void SetupFindCoordinator(IKafkaConnection connection)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                FindCoordinatorRequest request = call.ArgAt<FindCoordinatorRequest>(0);
                return ValueTask.FromResult(CoordinatorResponse(request.Key, ErrorCode.None));
            });
    }

    private static void SetupFindCoordinatorError(IKafkaConnection connection, ErrorCode errorCode)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                FindCoordinatorRequest request = call.ArgAt<FindCoordinatorRequest>(0);
                return ValueTask.FromResult(CoordinatorResponse(request.Key, errorCode));
            });
    }

    private static void SetupSelectiveFindCoordinatorError(IKafkaConnection connection)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                FindCoordinatorRequest request = call.ArgAt<FindCoordinatorRequest>(0);
                return ValueTask.FromResult(CoordinatorResponse(
                    request.Key,
                    request.Key == FirstGroup ? ErrorCode.GroupAuthorizationFailed : ErrorCode.None));
            });
    }

    private static void SetupSeparateCoordinators(IKafkaConnection connection)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                FindCoordinatorRequest request = call.ArgAt<FindCoordinatorRequest>(0);
                return ValueTask.FromResult(CoordinatorResponse(
                    request.Key,
                    ErrorCode.None,
                    request.Key == FirstGroup ? 2 : 3));
            });
    }

    private static FindCoordinatorResponse CoordinatorResponse(
        string groupId,
        ErrorCode errorCode,
        int nodeId = 1)
    {
        return new()
        {
            Coordinators =
            [
                new Coordinator
                {
                    Key = groupId,
                    NodeId = nodeId,
                    Host = "localhost",
                    Port = 9092,
                    ErrorCode = errorCode
                }
            ]
        };
    }

    private static (AdminClient Admin, IKafkaConnection Connection) CreateAdmin(
        short offsetFetchMaxVersion = 10)
    {
        (AdminClient admin, IKafkaConnection connection, IConnectionPool _) = CreateAdminWithPool(offsetFetchMaxVersion);
        return (admin, connection);
    }

    internal static (AdminClient Admin, IKafkaConnection Connection, IConnectionPool Pool) CreateAdminWithPool(
        short offsetFetchMaxVersion = 10,
        bool ownsResources = false,
        bool refreshBrokersOnly = false)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(connection));
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(ApiKey.Metadata, 9, 13),
                    new ApiVersion(ApiKey.FindCoordinator, 4, 6),
                    new ApiVersion(ApiKey.OffsetFetch, 6, offsetFetchMaxVersion),
                    new ApiVersion(ApiKey.OffsetCommit, 8, 10),
                    new ApiVersion(ApiKey.OffsetDelete, 0, 0),
                    new ApiVersion(ApiKey.DeleteGroups, 2, 2),
                    new ApiVersion(ApiKey.ListOffsets, 6, 11)
                ]
            }));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]) { RefreshBrokersOnly = refreshBrokersOnly };
        metadataManager.Metadata.Update(refreshBrokersOnly ? MetadataResponseFor() : MetadataResponseFor((Topic, s_topicId)));
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 6);
        metadataManager.SetApiVersion(ApiKey.Metadata, 9, 13);
        metadataManager.SetApiVersion(ApiKey.OffsetFetch, 6, offsetFetchMaxVersion);
        metadataManager.SetApiVersion(ApiKey.OffsetCommit, 8, 10);
        metadataManager.SetApiVersion(ApiKey.OffsetDelete, 0, 0);
        metadataManager.SetApiVersion(ApiKey.DeleteGroups, 2, 2);
        metadataManager.SetApiVersion(ApiKey.ListOffsets, 6, 11);

        return (new AdminClient(
            new AdminClientOptions
            {
                BootstrapServers = ["localhost:9092"],
                RetryBackoffMs = 1,
                RetryBackoffMaxMs = 1
            },
            pool,
            metadataManager,
            ownsResources: ownsResources), connection, pool);
    }

    internal static MetadataResponse MetadataResponseFor(params (string Name, Guid Id)[] topics)
    {
        return new()
        {
            Brokers = [new BrokerMetadata { NodeId = 1, Host = "localhost", Port = 9092 }],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics = topics.Select(static topic => new TopicMetadata
            {
                Name = topic.Name,
                TopicId = topic.Id,
                ErrorCode = ErrorCode.None,
                Partitions =
                [
                    new PartitionMetadata
                    {
                        PartitionIndex = 0,
                        LeaderId = 1,
                        ErrorCode = ErrorCode.None,
                        ReplicaNodes = [1],
                        IsrNodes = [1]
                    },
                    new PartitionMetadata
                    {
                        PartitionIndex = 1,
                        LeaderId = 1,
                        ErrorCode = ErrorCode.None,
                        ReplicaNodes = [1],
                        IsrNodes = [1]
                    }
                ]
            }).ToArray()
        };
    }
}
