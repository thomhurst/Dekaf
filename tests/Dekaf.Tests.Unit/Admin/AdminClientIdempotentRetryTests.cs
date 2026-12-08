using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientIdempotentRetryTests
{
    private const string TopicName = "retry-topic";
    private const string GroupId = "retry-group";

    [Test]
    public async Task DeleteTopicsAsync_UnknownTopicOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteTopics);
        int calls = 0;

        connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                Arg.Any<DeleteTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(CreateUnknownTopicResponse());
            });

        await admin.DeleteTopicsAsync([TopicName]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteTopicsAsync_RefreshAfterDeleteNeverAnswers_CompletesWithinTimeout(bool byId)
    {
        // The delete succeeded; the refresh that follows only updates the cached listing. A broker
        // that stops answering must neither push the call past TimeoutMs nor fail it.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteTopics);
        var topicId = Guid.NewGuid();
        // A delete by ID refreshes only topics whose ID is cached.
        admin.Metadata.Update(CreateMetadataResponse(topicId));
        var refreshStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);

        connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                Arg.Any<DeleteTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DeleteTopicsResponse
            {
                Responses =
                [
                    new DeleteTopicsResponseTopic { Name = TopicName, TopicId = topicId, ErrorCode = ErrorCode.None }
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                CancellationToken token = call.ArgAt<CancellationToken>(2);
                ValueTask<MetadataResponse> blocked = WaitForCancellationAsync(token);
                refreshStarted.TrySetResult(token);
                return blocked;
            });

        var options = new DeleteTopicsOptions { TimeoutMs = 120_000 };
        Task delete = byId
            ? ((ITopicIdAdminClient)admin).DeleteTopicsAsync([topicId], options).AsTask()
            : admin.DeleteTopicsAsync([TopicName], options).AsTask();
        if (await Task.WhenAny(refreshStarted.Task, delete) == delete)
        {
            await delete;
        }

        await Assert.That(refreshStarted.Task.IsCompleted).IsTrue();
        // Expired here, not in the mock: the delete ignores refresh failures, so it would also
        // hide the error for a refresh without a deadline.
        AdminDeadline.ExpireTimer(await refreshStarted.Task);
        await delete.WaitAsync(TimeSpan.FromSeconds(30));

        static async ValueTask<MetadataResponse> WaitForCancellationAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new System.Diagnostics.UnreachableException();
        }
    }

    [Test]
    public async Task DeleteTopicsAsync_UnknownTopicWithoutPriorSendFailure_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteTopics);
        int calls = 0;

        connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                Arg.Any<DeleteTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(CreateUnknownTopicResponse());
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteTopicsAsync([TopicName]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(calls).IsEqualTo(4);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_GroupIdNotFoundOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteGroups);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results =
                    [
                        new DeleteGroupsResponseResult
                        {
                            GroupId = GroupId,
                            ErrorCode = ErrorCode.GroupIdNotFound
                        }
                    ]
                });
            });

        await admin.DeleteConsumerGroupsAsync([GroupId]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_GroupIdNotFoundAfterNonAmbiguousRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteGroups);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results =
                [
                    new DeleteGroupsResponseResult
                    {
                        GroupId = GroupId,
                        ErrorCode = Interlocked.Increment(ref calls) == 1
                            ? ErrorCode.NotCoordinator
                            : ErrorCode.GroupIdNotFound
                    }
                ]
            }));

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupsAsync([GroupId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_GroupDeletionFailed_ThrowsWithBrokerMessageWithoutRetry()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteGroups);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<DeleteGroupsRequest, DeleteGroupsResponse>(
                Arg.Any<DeleteGroupsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results =
                    [
                        new DeleteGroupsResponseResult
                        {
                            GroupId = GroupId,
                            ErrorCode = ErrorCode.GroupDeletionFailed,
                            ErrorMessage = "topology description could not be deleted"
                        }
                    ]
                });
            });

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupsAsync([GroupId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupDeletionFailed);
        await Assert.That(exception.IsRetriable).IsFalse();
        await Assert.That(exception.GroupId).IsEqualTo(GroupId);
        await Assert.That(exception.Message).Contains("topology description could not be deleted");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task CreatePartitionsAsync_InvalidPartitionsOnRetry_WhenMetadataShowsTarget_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.CreatePartitions);
        int calls = 0;

        connection.SendAsync<CreatePartitionsRequest, CreatePartitionsResponse>(
                Arg.Any<CreatePartitionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new CreatePartitionsResponse
                {
                    Results =
                    [
                        new CreatePartitionsResponseResult
                        {
                            Name = TopicName,
                            ErrorCode = ErrorCode.InvalidPartitions
                        }
                    ]
                });
            });

        await admin.CreatePartitionsAsync(new Dictionary<string, int>
        {
            [TopicName] = 3
        });

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task CreatePartitionsAsync_InvalidPartitionsAfterNonAmbiguousRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.CreatePartitions);
        int calls = 0;

        connection.SendAsync<CreatePartitionsRequest, CreatePartitionsResponse>(
                Arg.Any<CreatePartitionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new CreatePartitionsResponse
            {
                Results =
                [
                    new CreatePartitionsResponseResult
                    {
                        Name = TopicName,
                        ErrorCode = Interlocked.Increment(ref calls) == 1
                            ? ErrorCode.NotController
                            : ErrorCode.InvalidPartitions
                    }
                ]
            }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.CreatePartitionsAsync(new Dictionary<string, int>
            {
                [TopicName] = 3
            }));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidPartitions);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteConsumerGroupOffsetsAsync_GroupIdNotFoundOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.OffsetDelete);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new OffsetDeleteResponse
                {
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    Topics = []
                });
            });

        await admin.DeleteConsumerGroupOffsetsAsync(GroupId, [new TopicPartition(TopicName, 0)]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteConsumerGroupOffsetsAsync_GroupIdNotFoundAfterNonAmbiguousRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.OffsetDelete);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<OffsetDeleteRequest, OffsetDeleteResponse>(
                Arg.Any<OffsetDeleteRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new OffsetDeleteResponse
            {
                ErrorCode = Interlocked.Increment(ref calls) == 1
                    ? ErrorCode.NotCoordinator
                    : ErrorCode.GroupIdNotFound,
                Topics = []
            }));

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupOffsetsAsync(GroupId, [new TopicPartition(TopicName, 0)]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteShareGroupOffsetsAsync_GroupIdNotFoundOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteShareGroupOffsets);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<DeleteShareGroupOffsetsRequest, DeleteShareGroupOffsetsResponse>(
                Arg.Any<DeleteShareGroupOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new DeleteShareGroupOffsetsResponse
                {
                    ErrorCode = ErrorCode.GroupIdNotFound,
                    Responses = []
                });
            });

        await admin.DeleteShareGroupOffsetsAsync(GroupId, [TopicName]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteShareGroupOffsetsAsync_GroupIdNotFoundAfterNonAmbiguousRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteShareGroupOffsets);
        SetupFindCoordinator(connection);
        int calls = 0;

        connection.SendAsync<DeleteShareGroupOffsetsRequest, DeleteShareGroupOffsetsResponse>(
                Arg.Any<DeleteShareGroupOffsetsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new DeleteShareGroupOffsetsResponse
            {
                ErrorCode = Interlocked.Increment(ref calls) == 1
                    ? ErrorCode.NotCoordinator
                    : ErrorCode.GroupIdNotFound,
                Responses = []
            }));

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteShareGroupOffsetsAsync(GroupId, [TopicName]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task ElectLeadersAsync_ElectionNotNeededOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.ElectLeaders);
        int calls = 0;

        connection.SendAsync<ElectLeadersRequest, ElectLeadersResponse>(
                Arg.Any<ElectLeadersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new KafkaException(ErrorCode.RequestTimedOut, "simulated timeout");
                }

                return ValueTask.FromResult(new ElectLeadersResponse
                {
                    ErrorCode = ErrorCode.None,
                    ReplicaElectionResults =
                    [
                        new ElectLeadersResponseTopic
                        {
                            Topic = TopicName,
                            PartitionResult =
                            [
                                new ElectLeadersResponsePartition
                                {
                                    PartitionId = 0,
                                    ErrorCode = ErrorCode.ElectionNotNeeded,
                                    ErrorMessage = "already leader"
                                }
                            ]
                        }
                    ]
                });
            });

        IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo> results = await admin.ElectLeadersAsync(
            ElectionType.Preferred,
            [new TopicPartition(TopicName, 0)]);

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(results[new TopicPartition(TopicName, 0)].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[new TopicPartition(TopicName, 0)].ErrorMessage).IsNull();
    }

    [Test]
    public async Task ElectLeadersAsync_ElectionNotNeededWithoutPriorRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.ElectLeaders);

        connection.SendAsync<ElectLeadersRequest, ElectLeadersResponse>(
                Arg.Any<ElectLeadersRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ElectLeadersResponse
            {
                ErrorCode = ErrorCode.None,
                ReplicaElectionResults =
                [
                    new ElectLeadersResponseTopic
                    {
                        Topic = TopicName,
                        PartitionResult =
                        [
                            new ElectLeadersResponsePartition
                            {
                                PartitionId = 0,
                                ErrorCode = ErrorCode.ElectionNotNeeded,
                                ErrorMessage = "already leader"
                            }
                        ]
                    }
                ]
            }));

        IReadOnlyDictionary<TopicPartition, ElectLeadersResultInfo> results = await admin.ElectLeadersAsync(
            ElectionType.Preferred,
            [new TopicPartition(TopicName, 0)]);

        await Assert.That(results[new TopicPartition(TopicName, 0)].ErrorCode).IsEqualTo(ErrorCode.None);
        await Assert.That(results[new TopicPartition(TopicName, 0)].ErrorMessage).IsNull();
    }

    [Test]
    public async Task DeleteAclsAsync_LostResponse_ThrowsAmbiguousFailureWithoutReplay()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteAcls);
        int calls = 0;
        var lostResponse = new IOException("response lost");

        connection.SendAsync<DeleteAclsRequest, DeleteAclsResponse>(
                Arg.Any<DeleteAclsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<DeleteAclsResponse>>(_ =>
            {
                // A replay would match nothing and report an empty result, hiding what the
                // lost request deleted.
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw lostResponse;
                }

                return ValueTask.FromResult(new DeleteAclsResponse
                {
                    FilterResults = [new DeleteAclsFilterResult { ErrorCode = ErrorCode.None, MatchingAcls = [] }]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()]));

        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.InnerException).IsSameReferenceAs(lostResponse);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteAclsAsync_FilterRequestTimedOut_ThrowsAmbiguousFailureWithoutReplay()
    {
        // REQUEST_TIMED_OUT completes the send normally, but the controller only stopped waiting:
        // the deletion may still apply, and a replay would then report an empty list.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteAcls);
        int calls = 0;
        connection.SendAsync<DeleteAclsRequest, DeleteAclsResponse>(
                Arg.Any<DeleteAclsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(new DeleteAclsResponse
                {
                    FilterResults = [new DeleteAclsFilterResult { ErrorCode = ErrorCode.RequestTimedOut, MatchingAcls = [] }]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()]));

        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.RequestTimedOut);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteAclsAsync_RetriableFilterErrorBesideDeletions_ThrowsAmbiguousFailureWithoutReplay()
    {
        // One filter deleted bindings, another answered a retriable error. A replay would match
        // nothing for the first filter and hide what this response deleted.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteAcls);
        int calls = 0;
        connection.SendAsync<DeleteAclsRequest, DeleteAclsResponse>(
                Arg.Any<DeleteAclsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref calls);
                return ValueTask.FromResult(new DeleteAclsResponse
                {
                    FilterResults =
                    [
                        new DeleteAclsFilterResult
                        {
                            ErrorCode = ErrorCode.None,
                            MatchingAcls =
                            [
                                new DeleteAclsMatchingAcl
                                {
                                    ErrorCode = ErrorCode.None,
                                    ResourceType = (sbyte)ResourceType.Topic,
                                    ResourceName = "orders",
                                    Principal = "User:alice",
                                    Host = "*",
                                    Operation = (sbyte)AclOperation.Read,
                                    PermissionType = (sbyte)AclPermissionType.Allow
                                }
                            ]
                        },
                        new DeleteAclsFilterResult { ErrorCode = ErrorCode.NotController, MatchingAcls = [] }
                    ]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll(), AclBindingFilter.MatchAll()]));

        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteAclsAsync_ConnectionRetiredBeforeWrite_RetriesAndReturnsDeletedBindings()
    {
        // A connection retired between lease and send fails before any byte of the frame is
        // written, so nothing can have been deleted and the request is retried.
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection _) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            connection => observed = new WriteObservingConnection(connection),
            ApiKey.DeleteAcls);
        int calls = 0;

        observed!.DeleteAclsHandler = (writeStarted, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new ObjectDisposedException("KafkaConnection", "Connection has been retired");
                }

                writeStarted();
                return ValueTask.FromResult(new DeleteAclsResponse
                {
                    FilterResults =
                    [
                        new DeleteAclsFilterResult
                        {
                            ErrorCode = ErrorCode.None,
                            MatchingAcls =
                            [
                                new DeleteAclsMatchingAcl
                                {
                                    ErrorCode = ErrorCode.None,
                                    ResourceType = (sbyte)ResourceType.Topic,
                                    ResourceName = "orders",
                                    Principal = "User:alice",
                                    Host = "*",
                                    Operation = (sbyte)AclOperation.Read,
                                    PermissionType = (sbyte)AclPermissionType.Allow
                                }
                            ]
                        }
                    ]
                });
            };

        IReadOnlyList<AclBinding> deleted = await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()]);

        await Assert.That(deleted.Count).IsEqualTo(1);
        await Assert.That(deleted[0].Pattern.Name).IsEqualTo("orders");
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteAclsAsync_ApiTimeoutWhileWaitingToWrite_ThrowsApiTimeout()
    {
        // The API timeout ends the wait for the write lock before the frame write starts: nothing
        // was sent, so the caller gets the API timeout, not the unknown-outcome error.
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection _) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            connection => observed = new WriteObservingConnection(connection),
            ApiKey.DeleteAcls);

        observed!.DeleteAclsHandler = static (_, token) => WaitForCancellationAsync(token);

        KafkaTimeoutException? exception = await Assert.ThrowsAsync<KafkaTimeoutException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()], new DeleteAclsOptions { TimeoutMs = 200 }));

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Api);

        static async ValueTask<DeleteAclsResponse> WaitForCancellationAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new System.Diagnostics.UnreachableException();
        }
    }

    [Test]
    public async Task DeleteAclsAsync_FailureAfterWriteStarts_ThrowsAmbiguousFailureWithoutReplay()
    {
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection _) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            connection => observed = new WriteObservingConnection(connection),
            ApiKey.DeleteAcls);
        int calls = 0;
        var lostResponse = new IOException("connection reset after the frame was written");

        observed!.DeleteAclsHandler = (writeStarted, _) =>
            {
                Interlocked.Increment(ref calls);
                writeStarted();
                throw lostResponse;
            };

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()]));

        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.InnerException).IsSameReferenceAs(lostResponse);
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteAclsAsync_ApiTimeoutEndsInFlightSend_ThrowsAmbiguousFailure()
    {
        // The controller accepted the deletion and never answered: the API timeout ends the send,
        // and the outcome is as unknown as after a lost response.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteAcls);
        int calls = 0;

        connection.SendAsync<DeleteAclsRequest, DeleteAclsResponse>(
                Arg.Any<DeleteAclsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Interlocked.Increment(ref calls);
                CancellationToken token = call.ArgAt<CancellationToken>(2);
                ValueTask<DeleteAclsResponse> blocked = WaitForCancellationAsync(token);
                AdminDeadline.Expire(token);
                return blocked;
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()], new DeleteAclsOptions { TimeoutMs = 30_000 }));

        await Assert.That(exception).IsNotTypeOf<KafkaTimeoutException>();
        await Assert.That(exception!.IsRetriable).IsFalse();
        await Assert.That(exception.Message).Contains("may have been deleted");
        await Assert.That(exception.InnerException).IsAssignableTo<OperationCanceledException>();
        await Assert.That(calls).IsEqualTo(1);

        static async ValueTask<DeleteAclsResponse> WaitForCancellationAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            throw new System.Diagnostics.UnreachableException();
        }
    }

    [Test]
    public async Task DeleteAclsAsync_CallerCancelsInFlightSend_ThrowsCancellation()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteAcls);
        using var cts = new CancellationTokenSource();

        connection.SendAsync<DeleteAclsRequest, DeleteAclsResponse>(
                Arg.Any<DeleteAclsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cts.Cancel();
                return ValueTask.FromCanceled<DeleteAclsResponse>(call.ArgAt<CancellationToken>(2));
            });

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()], cancellationToken: cts.Token));
    }

    [Test]
    public async Task DeleteAclsAsync_ConnectionRefusedBeforeSend_RetriesAndReturnsDeletedBindings()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteAcls);
        int sendCalls = 0;
        IConnectionPool pool = GetPool(admin);
        int leaseCalls = 0;
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => Interlocked.Increment(ref leaseCalls) == 1
                ? ValueTask.FromException<IKafkaConnection>(new System.Net.Sockets.SocketException(
                    (int)System.Net.Sockets.SocketError.ConnectionRefused))
                : ValueTask.FromResult(connection));

        connection.SendAsync<DeleteAclsRequest, DeleteAclsResponse>(
                Arg.Any<DeleteAclsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref sendCalls);
                return ValueTask.FromResult(new DeleteAclsResponse
                {
                    FilterResults =
                    [
                        new DeleteAclsFilterResult
                        {
                            ErrorCode = ErrorCode.None,
                            MatchingAcls =
                            [
                                new DeleteAclsMatchingAcl
                                {
                                    ErrorCode = ErrorCode.None,
                                    ResourceType = (sbyte)ResourceType.Topic,
                                    ResourceName = TopicName,
                                    Principal = "User:alice",
                                    Host = "*",
                                    Operation = (sbyte)AclOperation.Read,
                                    PermissionType = (sbyte)AclPermissionType.Allow
                                }
                            ]
                        }
                    ]
                });
            });

        IReadOnlyList<AclBinding> deleted = await admin.DeleteAclsAsync([AclBindingFilter.MatchAll()]);

        await Assert.That(deleted.Count).IsEqualTo(1);
        await Assert.That(sendCalls).IsEqualTo(1);
    }

    [Test]
    public async Task ExpireDelegationTokenAsync_TokenNotFoundOnRetryAfterLostResponse_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.ExpireDelegationToken);
        int calls = 0;
        DateTimeOffset before = DateTimeOffset.UtcNow;

        connection.SendAsync<ExpireDelegationTokenRequest, ExpireDelegationTokenResponse>(
                Arg.Any<ExpireDelegationTokenRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<ExpireDelegationTokenResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new ExpireDelegationTokenResponse
                {
                    ErrorCode = ErrorCode.DelegationTokenNotFound
                });
            });

        DateTimeOffset expiry = await admin.ExpireDelegationTokenAsync([1, 2, 3]);

        await Assert.That(calls).IsEqualTo(2);
        await Assert.That(expiry).IsGreaterThanOrEqualTo(before);
        await Assert.That(expiry).IsLessThanOrEqualTo(DateTimeOffset.UtcNow);
    }

    [Test]
    public async Task ExpireDelegationTokenAsync_FailureBeforeWriteThenTokenNotFound_Throws()
    {
        // The first attempt fails before any byte is written (a retired connection), so it cannot
        // have expired the token. DELEGATION_TOKEN_NOT_FOUND on the retry means the token was never
        // there, and must not be reported as a successful expiry.
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection _) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            connection => observed = new WriteObservingConnection(connection),
            ApiKey.ExpireDelegationToken);
        int calls = 0;

        observed!.ExpireDelegationTokenHandler = (writeStarted, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new ObjectDisposedException("KafkaConnection", "Connection has been retired");
            }

            writeStarted();
            return ValueTask.FromResult(new ExpireDelegationTokenResponse
            {
                ErrorCode = ErrorCode.DelegationTokenNotFound
            });
        };

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.ExpireDelegationTokenAsync([1, 2, 3]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.DelegationTokenNotFound);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task ExpireDelegationTokenAsync_FailureAfterWriteThenTokenNotFound_TreatedAsSuccess()
    {
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection _) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            connection => observed = new WriteObservingConnection(connection),
            ApiKey.ExpireDelegationToken);
        int calls = 0;

        observed!.ExpireDelegationTokenHandler = (writeStarted, _) =>
        {
            writeStarted();
            if (Interlocked.Increment(ref calls) == 1)
            {
                throw new IOException("response lost");
            }

            return ValueTask.FromResult(new ExpireDelegationTokenResponse
            {
                ErrorCode = ErrorCode.DelegationTokenNotFound
            });
        };

        await admin.ExpireDelegationTokenAsync([1, 2, 3]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task ExpireDelegationTokenAsync_TokenNotFoundWithoutPriorSendFailure_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.ExpireDelegationToken);

        connection.SendAsync<ExpireDelegationTokenRequest, ExpireDelegationTokenResponse>(
                Arg.Any<ExpireDelegationTokenRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ExpireDelegationTokenResponse
            {
                ErrorCode = ErrorCode.DelegationTokenNotFound
            }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.ExpireDelegationTokenAsync([1, 2, 3]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.DelegationTokenNotFound);
    }

    [Test]
    public async Task AddRaftVoterAsync_DuplicateVoterOnRetry_WhenQuorumShowsVoter_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AddRaftVoter, ApiKey.DescribeQuorum);
        var directoryId = Guid.NewGuid();
        Func<int> calls = SetupAddRaftVoterLostResponse(connection);
        SetupQuorumVoters(connection, (VoterId, directoryId));

        await admin.AddRaftVoterAsync(VoterId, directoryId, [s_voterEndpoint]);

        await Assert.That(calls()).IsEqualTo(2);
    }

    [Test]
    public async Task AddRaftVoterAsync_QuorumCheckOutlastsDefaultBudget_UsesTheCallTimeout()
    {
        // The DUPLICATE_VOTER check runs inside AddRaftVoter's attempt. With TimeoutMs longer than
        // the default API budget, a quorum read that keeps failing must keep retrying under the
        // call's deadline instead of stopping at a default budget of its own.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AddRaftVoter, ApiKey.DescribeQuorum);
        typeof(AdminClient)
            .GetProperty(nameof(AdminClient.DefaultApiTimeoutBudgetMs),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(admin, 200);
        var directoryId = Guid.NewGuid();
        Func<int> calls = SetupAddRaftVoterLostResponse(connection);
        SetupQuorumVoters(connection, (VoterId, directoryId));
        DescribeQuorumResponse quorum = await connection.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(new DescribeQuorumRequest { Topics = [] }, 0);
        // The outage clock starts at the first quorum read, so the reads fail for 800 ms however
        // long the test takes to get there.
        var outage = new System.Diagnostics.Stopwatch();
        int failedQuorumReads = 0;
        connection.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                Arg.Any<DescribeQuorumRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (!outage.IsRunning)
                {
                    outage.Start();
                }

                if (outage.Elapsed >= TimeSpan.FromMilliseconds(800))
                {
                    return ValueTask.FromResult(quorum);
                }

                Interlocked.Increment(ref failedQuorumReads);
                return ValueTask.FromException<DescribeQuorumResponse>(new IOException("controller unreachable"));
            });

        await admin.AddRaftVoterAsync(VoterId, directoryId, [s_voterEndpoint], new AddRaftVoterOptions { TimeoutMs = 10_000 });

        await Assert.That(calls()).IsEqualTo(2);
        await Assert.That(failedQuorumReads).IsGreaterThanOrEqualTo(1);
        await Assert.That(outage.Elapsed).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(800));
    }

    [Test]
    public async Task AddRaftVoterAsync_RequestTimedOutThenDuplicateVoter_WhenQuorumShowsVoter_TreatedAsSuccess()
    {
        // REQUEST_TIMED_OUT means the controller stopped waiting, not that it dropped the change:
        // the voter can still be added. The replay's DUPLICATE_VOTER is then verified against the
        // quorum like a replay after a lost response.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AddRaftVoter, ApiKey.DescribeQuorum);
        var directoryId = Guid.NewGuid();
        SetupQuorumVoters(connection, (VoterId, directoryId));
        int calls = 0;
        connection.SendAsync<AddRaftVoterRequest, AddRaftVoterResponse>(
                Arg.Any<AddRaftVoterRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new AddRaftVoterResponse
            {
                ErrorCode = Interlocked.Increment(ref calls) == 1 ? ErrorCode.RequestTimedOut : ErrorCode.DuplicateVoter
            }));

        await admin.AddRaftVoterAsync(VoterId, directoryId, [s_voterEndpoint]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteTopicsAsync_RequestTimedOutThenUnknownTopic_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteTopics);
        int calls = 0;
        connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                Arg.Any<DeleteTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new DeleteTopicsResponse
            {
                Responses =
                [
                    new DeleteTopicsResponseTopic
                    {
                        Name = TopicName,
                        ErrorCode = Interlocked.Increment(ref calls) == 1 ? ErrorCode.RequestTimedOut : ErrorCode.UnknownTopicOrPartition
                    }
                ]
            }));

        await admin.DeleteTopicsAsync([TopicName]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteTopicsAsync_NonAmbiguousRetriableErrorThenUnknownTopic_Throws()
    {
        // LEADER_NOT_AVAILABLE rejects the request before it is applied, so the replay's
        // UNKNOWN_TOPIC_OR_PARTITION is a real answer.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.DeleteTopics);
        int calls = 0;
        connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                Arg.Any<DeleteTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => ValueTask.FromResult(new DeleteTopicsResponse
            {
                Responses =
                [
                    new DeleteTopicsResponseTopic
                    {
                        Name = TopicName,
                        ErrorCode = Interlocked.Increment(ref calls) == 1 ? ErrorCode.LeaderNotAvailable : ErrorCode.UnknownTopicOrPartition
                    }
                ]
            }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () => await admin.DeleteTopicsAsync([TopicName]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }

    [Test]
    public async Task AddRaftVoterAsync_DuplicateVoterOnRetry_WhenQuorumShowsOtherEndpoints_Throws()
    {
        // The quorum holds this voter ID and directory, but with other listener endpoints: the
        // requested endpoints were never installed, so the replay's DUPLICATE_VOTER is an error.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AddRaftVoter, ApiKey.DescribeQuorum);
        var directoryId = Guid.NewGuid();
        Func<int> calls = SetupAddRaftVoterLostResponse(connection);
        SetupQuorumVoters(
            connection,
            new RaftVoterEndpoint { Name = "CONTROLLER", Host = "old-controller-3", Port = 9093 },
            (VoterId, directoryId));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AddRaftVoterAsync(VoterId, directoryId, [s_voterEndpoint]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.DuplicateVoter);
        await Assert.That(calls()).IsEqualTo(2);
    }

    [Test]
    public async Task AddRaftVoterAsync_DuplicateVoterOnRetry_WhenQuorumShowsOtherDirectory_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AddRaftVoter, ApiKey.DescribeQuorum);
        Func<int> calls = SetupAddRaftVoterLostResponse(connection);
        SetupQuorumVoters(connection, (VoterId, Guid.NewGuid()));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AddRaftVoterAsync(VoterId, Guid.NewGuid(), [s_voterEndpoint]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.DuplicateVoter);
        await Assert.That(calls()).IsEqualTo(2);
    }

    [Test]
    public async Task AddRaftVoterAsync_DuplicateVoterWithoutPriorSendFailure_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AddRaftVoter, ApiKey.DescribeQuorum);
        var directoryId = Guid.NewGuid();
        SetupQuorumVoters(connection, (VoterId, directoryId));
        connection.SendAsync<AddRaftVoterRequest, AddRaftVoterResponse>(
                Arg.Any<AddRaftVoterRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new AddRaftVoterResponse { ErrorCode = ErrorCode.DuplicateVoter }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AddRaftVoterAsync(VoterId, directoryId, [s_voterEndpoint]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.DuplicateVoter);
    }

    [Test]
    public async Task RemoveRaftVoterAsync_VoterNotFoundOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.RemoveRaftVoter, ApiKey.DescribeQuorum);
        SetupQuorumVoters(connection, (1, Guid.NewGuid()));
        int calls = 0;

        connection.SendAsync<RemoveRaftVoterRequest, RemoveRaftVoterResponse>(
                Arg.Any<RemoveRaftVoterRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<RemoveRaftVoterResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new RemoveRaftVoterResponse { ErrorCode = ErrorCode.VoterNotFound });
            });

        await admin.RemoveRaftVoterAsync(VoterId, Guid.NewGuid());

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task RemoveRaftVoterAsync_VoterNotFoundOnRetry_WhenQuorumStillHasVoterId_Throws()
    {
        // The lost first response may itself have been VOTER_NOT_FOUND (a stale directory ID).
        // While the quorum still holds this voter ID, the replay's answer is not a removal.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.RemoveRaftVoter, ApiKey.DescribeQuorum);
        SetupQuorumVoters(connection, (VoterId, Guid.NewGuid()));
        int calls = 0;

        connection.SendAsync<RemoveRaftVoterRequest, RemoveRaftVoterResponse>(
                Arg.Any<RemoveRaftVoterRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<RemoveRaftVoterResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new RemoveRaftVoterResponse { ErrorCode = ErrorCode.VoterNotFound });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.RemoveRaftVoterAsync(VoterId, Guid.NewGuid()));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.VoterNotFound);
        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_LaterCoordinatorFailsBeforeWrite_DoesNotResendDeletedGroups()
    {
        // group-a lives on coordinator 1 and is deleted; group-b's coordinator fails before the
        // frame write. The retry must not resend group-a, whose GROUP_ID_NOT_FOUND would then be
        // reported as a failure although the call deleted it.
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            inner => observed = new WriteObservingConnection(inner),
            ApiKey.DeleteGroups);
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                string key = call.ArgAt<FindCoordinatorRequest>(0).Key!;
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = key,
                            NodeId = key == "group-a" ? 1 : 2,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var sent = new List<string>();
        int groupBFailures = 0;

        observed!.DeleteGroupsHandler = (request, writeStarted, _) =>
        {
            lock (sent)
            {
                sent.AddRange(request.GroupsNames);
                if (request.GroupsNames.Contains("group-b") && groupBFailures++ == 0)
                {
                    throw new ObjectDisposedException("KafkaConnection", "Connection has been retired");
                }

                writeStarted();
                var results = new List<DeleteGroupsResponseResult>();
                foreach (string group in request.GroupsNames)
                {
                    results.Add(new DeleteGroupsResponseResult
                    {
                        GroupId = group,
                        ErrorCode = deleted.Add(group) ? ErrorCode.None : ErrorCode.GroupIdNotFound
                    });
                }

                return ValueTask.FromResult(new DeleteGroupsResponse { Results = results });
            }
        };

        await admin.DeleteConsumerGroupsAsync(["group-a", "group-b"]);

        await Assert.That(sent.Count(static group => group == "group-a")).IsEqualTo(1);
        await Assert.That(deleted).Contains("group-b");
    }

    [Test]
    public async Task DeleteConsumerGroupsAsync_LaterBatchFailsBeforeWrite_ItsGroupNotFoundIsNotAccepted()
    {
        // group-a's batch starts writing and succeeds; group-b's batch then fails before its own
        // write. The write start of group-a's batch must not carry over to group-b: group-b's
        // request never reached a coordinator, so GROUP_ID_NOT_FOUND on the retry is a failure.
        WriteObservingConnection? observed = null;
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            inner => observed = new WriteObservingConnection(inner),
            ApiKey.DeleteGroups);
        SetupCoordinatorPerGroup(connection);
        int groupBAttempts = 0;

        observed!.DeleteGroupsHandler = (request, writeStarted, _) =>
        {
            if (request.GroupsNames.Contains("group-b"))
            {
                if (Interlocked.Increment(ref groupBAttempts) == 1)
                {
                    throw new ObjectDisposedException("KafkaConnection", "Connection has been retired");
                }

                writeStarted();
                return ValueTask.FromResult(new DeleteGroupsResponse
                {
                    Results = [new DeleteGroupsResponseResult { GroupId = "group-b", ErrorCode = ErrorCode.GroupIdNotFound }]
                });
            }

            writeStarted();
            return ValueTask.FromResult(new DeleteGroupsResponse
            {
                Results = [new DeleteGroupsResponseResult { GroupId = "group-a", ErrorCode = ErrorCode.None }]
            });
        };

        GroupException? exception = await Assert.ThrowsAsync<GroupException>(async () =>
            await admin.DeleteConsumerGroupsAsync(["group-a", "group-b"]));

        await Assert.That(exception!.GroupId).IsEqualTo("group-b");
        await Assert.That(exception.ErrorCode).IsEqualTo(ErrorCode.GroupIdNotFound);
        await Assert.That(groupBAttempts).IsEqualTo(2);
    }

    // group-a is coordinated by node 1 and every other group by node 2.
    private static void SetupCoordinatorPerGroup(IKafkaConnection connection)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                string key = call.ArgAt<FindCoordinatorRequest>(0).Key!;
                return ValueTask.FromResult(new FindCoordinatorResponse
                {
                    Coordinators =
                    [
                        new Coordinator
                        {
                            Key = key,
                            NodeId = key == "group-a" ? 1 : 2,
                            Host = "localhost",
                            Port = 9092,
                            ErrorCode = ErrorCode.None
                        }
                    ]
                });
            });
    }

    [Test]
    public async Task RemoveRaftVoterAsync_VoterNotFoundWithoutPriorSendFailure_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.RemoveRaftVoter);

        connection.SendAsync<RemoveRaftVoterRequest, RemoveRaftVoterResponse>(
                Arg.Any<RemoveRaftVoterRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new RemoveRaftVoterResponse { ErrorCode = ErrorCode.VoterNotFound }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.RemoveRaftVoterAsync(VoterId, Guid.NewGuid()));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.VoterNotFound);
    }

    [Test]
    public async Task UnregisterBrokerAsync_BrokerIdNotRegisteredOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.UnregisterBroker);
        int calls = 0;

        connection.SendAsync<UnregisterBrokerRequest, UnregisterBrokerResponse>(
                Arg.Any<UnregisterBrokerRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<UnregisterBrokerResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new UnregisterBrokerResponse { ErrorCode = ErrorCode.BrokerIdNotRegistered });
            });

        await admin.UnregisterBrokerAsync(4);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task UnregisterBrokerAsync_BrokerIdNotRegisteredWithoutPriorSendFailure_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.UnregisterBroker);

        connection.SendAsync<UnregisterBrokerRequest, UnregisterBrokerResponse>(
                Arg.Any<UnregisterBrokerRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new UnregisterBrokerResponse { ErrorCode = ErrorCode.BrokerIdNotRegistered }));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.UnregisterBrokerAsync(4));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.BrokerIdNotRegistered);
    }

    // Mixed batches: one item times out, its sibling gets a definitive answer in the same
    // response. The sibling's answer is final; the timeout must not make it look applied.
    private static AdminClientOptions MixedBatchOptions()
    {
        return new()
        {
            BootstrapServers = ["localhost:9092"],
            RetryBackoffMs = 1,
            RetryBackoffMaxMs = 5
        };
    }

    [Test]
    public async Task CreateTopicsAsync_SiblingTimesOut_DefinitiveTopicAlreadyExistsStillFails()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(MixedBatchOptions(), ApiKey.CreateTopics);
        int calls = 0;
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                bool first = Interlocked.Increment(ref calls) == 1;
                return ValueTask.FromResult(new CreateTopicsResponse
                {
                    Topics =
                    [
                        new CreateTopicsResponseTopic
                        {
                            Name = TopicName,
                            ErrorCode = first ? ErrorCode.RequestTimedOut : ErrorCode.TopicAlreadyExists
                        },
                        new CreateTopicsResponseTopic { Name = "existing-topic", ErrorCode = ErrorCode.TopicAlreadyExists }
                    ]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.CreateTopicsAsync([new NewTopic { Name = TopicName }, new NewTopic { Name = "existing-topic" }]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAlreadyExists);
        await Assert.That(exception.Message).Contains("existing-topic");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteTopicsAsync_SiblingTimesOut_DefinitiveUnknownTopicStillFails()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(MixedBatchOptions(), ApiKey.DeleteTopics);
        int calls = 0;
        connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                Arg.Any<DeleteTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                bool first = Interlocked.Increment(ref calls) == 1;
                return ValueTask.FromResult(new DeleteTopicsResponse
                {
                    Responses =
                    [
                        new DeleteTopicsResponseTopic
                        {
                            Name = TopicName,
                            ErrorCode = first ? ErrorCode.RequestTimedOut : ErrorCode.UnknownTopicOrPartition
                        },
                        new DeleteTopicsResponseTopic { Name = "missing-topic", ErrorCode = ErrorCode.UnknownTopicOrPartition }
                    ]
                });
            });

        // UNKNOWN_TOPIC_OR_PARTITION is retriable, so the missing topic is retried within the
        // usual bound, but only the timed-out topic's own ambiguity is ever tolerated.
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.DeleteTopicsAsync([TopicName, "missing-topic"]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(exception.Message).Contains("missing-topic");
    }

    [Test]
    public async Task AlterUserScramCredentialsAsync_SiblingTimesOut_DefinitiveResourceNotFoundStillFails()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(MixedBatchOptions(), ApiKey.AlterUserScramCredentials);
        int calls = 0;
        connection.SendAsync<AlterUserScramCredentialsRequest, AlterUserScramCredentialsResponse>(
                Arg.Any<AlterUserScramCredentialsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                bool first = Interlocked.Increment(ref calls) == 1;
                return ValueTask.FromResult(new AlterUserScramCredentialsResponse
                {
                    Results =
                    [
                        new AlterUserScramCredentialsResult
                        {
                            User = "alice",
                            ErrorCode = first ? ErrorCode.RequestTimedOut : ErrorCode.ResourceNotFound
                        },
                        new AlterUserScramCredentialsResult { User = "bob", ErrorCode = ErrorCode.ResourceNotFound }
                    ]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AlterUserScramCredentialsAsync(
            [
                new UserScramCredentialDeletion { User = "alice", Mechanism = ScramMechanism.ScramSha256 },
                new UserScramCredentialDeletion { User = "bob", Mechanism = ScramMechanism.ScramSha256 }
            ]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ResourceNotFound);
        await Assert.That(exception.Message).Contains("bob");
        await Assert.That(calls).IsEqualTo(1);
    }

    [Test]
    public async Task CreateTopicsAsync_TimedOutTopicAlreadyExistsOnRetry_OnlyItIsResent()
    {
        // The confirmed sibling is not resent; the timed-out topic's own TopicAlreadyExists on
        // the retry counts as success.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(MixedBatchOptions(), ApiKey.CreateTopics);
        MetadataResponse metadata = CreateMetadataResponse();
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new MetadataResponse
            {
                Brokers = metadata.Brokers,
                ClusterId = metadata.ClusterId,
                ControllerId = metadata.ControllerId,
                Topics =
                [
                    .. metadata.Topics,
                    new TopicMetadata { Name = "other-topic", ErrorCode = ErrorCode.None, Partitions = metadata.Topics[0].Partitions }
                ]
            }));
        var requests = new List<string[]>();
        connection.SendAsync<CreateTopicsRequest, CreateTopicsResponse>(
                Arg.Any<CreateTopicsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                string[] names = call.ArgAt<CreateTopicsRequest>(0).Topics.Select(static topic => topic.Name).ToArray();
                lock (requests)
                {
                    requests.Add(names);
                }

                bool first = requests.Count == 1;
                return ValueTask.FromResult(new CreateTopicsResponse
                {
                    Topics = names.Select(name => new CreateTopicsResponseTopic
                    {
                        Name = name,
                        ErrorCode = name == TopicName
                            ? first ? ErrorCode.RequestTimedOut : ErrorCode.TopicAlreadyExists
                            : ErrorCode.None
                    }).ToList()
                });
            });

        await admin.CreateTopicsAsync([new NewTopic { Name = TopicName }, new NewTopic { Name = "other-topic" }]);

        await Assert.That(requests.Count).IsEqualTo(2);
        await Assert.That(requests[1]).IsEquivalentTo(new[] { TopicName });
    }

    [Test]
    public async Task AlterUserScramCredentialsAsync_DeletionNotFoundOnRetry_TreatedAsSuccess()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AlterUserScramCredentials);
        int calls = 0;

        connection.SendAsync<AlterUserScramCredentialsRequest, AlterUserScramCredentialsResponse>(
                Arg.Any<AlterUserScramCredentialsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<AlterUserScramCredentialsResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new AlterUserScramCredentialsResponse
                {
                    Results = [new AlterUserScramCredentialsResult { User = "alice", ErrorCode = ErrorCode.ResourceNotFound }]
                });
            });

        await admin.AlterUserScramCredentialsAsync(
            [new UserScramCredentialDeletion { User = "alice", Mechanism = ScramMechanism.ScramSha256 }]);

        await Assert.That(calls).IsEqualTo(2);
    }

    [Test]
    public async Task AlterUserScramCredentialsAsync_UpsertOnlyUserNotFoundOnRetry_Throws()
    {
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AlterUserScramCredentials);
        int calls = 0;

        connection.SendAsync<AlterUserScramCredentialsRequest, AlterUserScramCredentialsResponse>(
                Arg.Any<AlterUserScramCredentialsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<AlterUserScramCredentialsResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new AlterUserScramCredentialsResponse
                {
                    Results = [new AlterUserScramCredentialsResult { User = "bob", ErrorCode = ErrorCode.ResourceNotFound }]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AlterUserScramCredentialsAsync(
            [
                new UserScramCredentialDeletion { User = "alice", Mechanism = ScramMechanism.ScramSha256 },
                new UserScramCredentialUpsertion
                {
                    User = "bob",
                    Mechanism = ScramMechanism.ScramSha256,
                    Password = "secret",
                    Iterations = 4096
                }
            ]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ResourceNotFound);
    }

    [Test]
    public async Task AlterUserScramCredentialsAsync_MixedUserNotFoundOnRetry_Throws()
    {
        // "alice" has a deletion and an upsertion. RESOURCE_NOT_FOUND on the replay may mean the
        // lost request applied both, or that it was rejected as a whole and the upsertion never
        // applied. The client cannot tell which, so it must not report success.
        (AdminClient admin, IKafkaConnection connection) = CreateAdminWithMockConnection(ApiKey.AlterUserScramCredentials);
        int calls = 0;

        connection.SendAsync<AlterUserScramCredentialsRequest, AlterUserScramCredentialsResponse>(
                Arg.Any<AlterUserScramCredentialsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<AlterUserScramCredentialsResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new AlterUserScramCredentialsResponse
                {
                    Results = [new AlterUserScramCredentialsResult { User = "alice", ErrorCode = ErrorCode.ResourceNotFound }]
                });
            });

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await admin.AlterUserScramCredentialsAsync(
            [
                new UserScramCredentialDeletion { User = "alice", Mechanism = ScramMechanism.ScramSha256 },
                new UserScramCredentialUpsertion
                {
                    User = "alice",
                    Mechanism = ScramMechanism.ScramSha512,
                    Password = "secret",
                    Iterations = 4096
                }
            ]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.ResourceNotFound);
        await Assert.That(calls).IsEqualTo(2);
    }

    private const int VoterId = 3;

    private static readonly RaftVoterEndpoint s_voterEndpoint = new()
    {
        Name = "CONTROLLER",
        Host = "controller-3",
        Port = 9093
    };

    private static Func<int> SetupAddRaftVoterLostResponse(IKafkaConnection connection)
    {
        int calls = 0;
        connection.SendAsync<AddRaftVoterRequest, AddRaftVoterResponse>(
                Arg.Any<AddRaftVoterRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns<ValueTask<AddRaftVoterResponse>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    throw new IOException("response lost");
                }

                return ValueTask.FromResult(new AddRaftVoterResponse { ErrorCode = ErrorCode.DuplicateVoter });
            });
        return () => Volatile.Read(ref calls);
    }

    private static void SetupQuorumVoters(IKafkaConnection connection, params (int Id, Guid DirectoryId)[] voters)
    {
        SetupQuorumVoters(connection, s_voterEndpoint, voters);
    }

    // Each voter advertises the given endpoint, as DescribeQuorum v2 reports it.
    private static void SetupQuorumVoters(
        IKafkaConnection connection,
        RaftVoterEndpoint advertised,
        params (int Id, Guid DirectoryId)[] voters)
    {
        connection.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                Arg.Any<DescribeQuorumRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DescribeQuorumResponse
            {
                ErrorCode = ErrorCode.None,
                Topics =
                [
                    new DescribeQuorumResponseTopic
                    {
                        TopicName = "__cluster_metadata",
                        Partitions =
                        [
                            new DescribeQuorumResponsePartition
                            {
                                PartitionIndex = 0,
                                ErrorCode = ErrorCode.None,
                                LeaderId = 1,
                                LeaderEpoch = 1,
                                HighWatermark = 10,
                                CurrentVoters = voters
                                    .Select(voter => new DescribeQuorumReplicaState
                                    {
                                        ReplicaId = voter.Id,
                                        ReplicaDirectoryId = voter.DirectoryId
                                    })
                                    .ToList(),
                                Observers = []
                            }
                        ]
                    }
                ],
                Nodes = voters
                    .Select(voter => new DescribeQuorumResponseNode
                    {
                        NodeId = voter.Id,
                        Listeners =
                        [
                            new RaftVoterEndpointData
                            {
                                Name = advertised.Name,
                                Host = advertised.Host,
                                Port = (ushort)advertised.Port
                            }
                        ]
                    })
                    .ToList()
            }));
    }

    private static IConnectionPool GetPool(AdminClient admin)
    {
        return (IConnectionPool)typeof(AdminClient)
            .GetField("_connectionPool", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(admin)!;
    }

    private static void SetupFindCoordinator(IKafkaConnection connection)
    {
        connection.SendAsync<FindCoordinatorRequest, FindCoordinatorResponse>(
                Arg.Any<FindCoordinatorRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new FindCoordinatorResponse
            {
                Coordinators =
                [
                    new Coordinator
                    {
                        Key = GroupId,
                        NodeId = 1,
                        Host = "localhost",
                        Port = 9092,
                        ErrorCode = ErrorCode.None
                    }
                ]
            }));
    }

    private static DeleteTopicsResponse CreateUnknownTopicResponse()
    {
        return new()
        {
            Responses =
            [
                new DeleteTopicsResponseTopic
                {
                    Name = TopicName,
                    ErrorCode = ErrorCode.UnknownTopicOrPartition
                }
            ]
        };
    }

    internal static (AdminClient Admin, IKafkaConnection Connection) CreateAdminWithMockConnection(
        params ApiKey[] extraApiKeys)
    {
        return CreateAdminWithMockConnection(
            new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
            extraApiKeys);
    }

    internal static (AdminClient Admin, IKafkaConnection Connection) CreateAdminWithMockConnection(
        AdminClientOptions options,
        params ApiKey[] extraApiKeys)
    {
        return CreateAdminWithConnection(options, static connection => connection, extraApiKeys);
    }

    // wrapConnection decorates the configured substitute; the pool hands out the decorator.
    internal static (AdminClient Admin, IKafkaConnection Connection) CreateAdminWithConnection(
        AdminClientOptions options,
        Func<IKafkaConnection, IKafkaConnection> wrapConnection,
        params ApiKey[] extraApiKeys)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        IKafkaConnection pooledConnection = wrapConnection(connection);
        connection.BrokerId.Returns(1);
        connection.Host.Returns("localhost");
        connection.Port.Returns(9092);
        connection.IsConnected.Returns(true);

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(pooledConnection));
        pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(pooledConnection));

        var metadataManager = new MetadataManager(pool, ["localhost:9092"]);
        metadataManager.Metadata.Update(CreateMetadataResponse());
        metadataManager.SetApiVersion(ApiKey.Metadata, 9, 13);
        metadataManager.SetApiVersion(ApiKey.FindCoordinator, 4, 5);

        foreach (ApiKey apiKey in extraApiKeys)
        {
            metadataManager.SetApiVersion(apiKey, 0, 99);
        }

        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateMetadataResponse()));

        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = extraApiKeys
                    .Append(ApiKey.Metadata)
                    .Append(ApiKey.FindCoordinator)
                    .Distinct()
                    .Select(apiKey => new ApiVersion(apiKey, 0, 99))
                    .ToList()
            }));

        var admin = new AdminClient(options, pool, metadataManager);

        return (admin, connection);
    }

    private static MetadataResponse CreateMetadataResponse(Guid topicId = default)
    {
        return new()
        {
            Brokers =
            [
                new BrokerMetadata
                {
                    NodeId = 1,
                    Host = "localhost",
                    Port = 9092
                }
            ],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics =
            [
                new TopicMetadata
                {
                    Name = TopicName,
                    TopicId = topicId,
                    ErrorCode = ErrorCode.None,
                    Partitions =
                    [
                        new PartitionMetadata
                        {
                            PartitionIndex = 0,
                            LeaderId = 1,
                            LeaderEpoch = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1],
                            OfflineReplicas = [],
                            ErrorCode = ErrorCode.None
                        },
                        new PartitionMetadata
                        {
                            PartitionIndex = 1,
                            LeaderId = 1,
                            LeaderEpoch = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1],
                            OfflineReplicas = [],
                            ErrorCode = ErrorCode.None
                        },
                        new PartitionMetadata
                        {
                            PartitionIndex = 2,
                            LeaderId = 1,
                            LeaderEpoch = 1,
                            ReplicaNodes = [1],
                            IsrNodes = [1],
                            OfflineReplicas = [],
                            ErrorCode = ErrorCode.None
                        }
                    ]
                }
            ]
        };
    }

    // Reports the frame-write start of DeleteAcls sends through DeleteAclsHandler, as
    // KafkaConnection does, and delegates everything else to the configured substitute.
    private sealed class WriteObservingConnection(IKafkaConnection inner)
        : IKafkaConnection, IKafkaRequestWriteObserverConnection
    {
        public Func<Action, CancellationToken, ValueTask<DeleteAclsResponse>>? DeleteAclsHandler
        {
            get; set;
        }

        // Also serves plain SendAsync, with a write start nobody observes, so a caller that does
        // not use the write observation sees the same broker.
        public Func<Action, CancellationToken, ValueTask<ExpireDelegationTokenResponse>>? ExpireDelegationTokenHandler
        {
            get; set;
        }

        public Func<DeleteGroupsRequest, Action, CancellationToken, ValueTask<DeleteGroupsResponse>>? DeleteGroupsHandler
        {
            get; set;
        }

        public int BrokerId => inner.BrokerId;
        public string Host => inner.Host;
        public int Port => inner.Port;
        public bool IsConnected => inner.IsConnected;

        public ValueTask<TResponse> SendAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return request is ExpireDelegationTokenRequest && ExpireDelegationTokenHandler is { } expire
                ? (ValueTask<TResponse>)(object)expire(
                    static () =>
                    {
                    },
                    cancellationToken
                )
                : request is DeleteGroupsRequest deleteGroups && DeleteGroupsHandler is { } deleteGroupsHandler
                    ? (ValueTask<TResponse>)(object)deleteGroupsHandler(
                        deleteGroups,
                        static () =>
                        {
                        },
                        cancellationToken
                    )
                    : inner.SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask<TResponse> SendWithWriteObservationAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, Action requestWriteStarted, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            if (request is DeleteAclsRequest && DeleteAclsHandler is { } handler)
            {
                return (ValueTask<TResponse>)(object)handler(requestWriteStarted, cancellationToken);
            }

            if (request is ExpireDelegationTokenRequest && ExpireDelegationTokenHandler is { } expire)
            {
                return (ValueTask<TResponse>)(object)expire(requestWriteStarted, cancellationToken);
            }

            if (request is DeleteGroupsRequest deleteGroups && DeleteGroupsHandler is { } deleteGroupsHandler)
            {
                return (ValueTask<TResponse>)(object)deleteGroupsHandler(deleteGroups, requestWriteStarted, cancellationToken);
            }

            requestWriteStarted();
            return inner.SendAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask<PipelinedResponse<TResponse>> SendPipelinedWithWriteObservationAfterWriteAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, Action requestWriteStarted, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            throw new NotSupportedException();
        }

        public ValueTask SendFireAndForgetAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendFireAndForgetAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public Task<TResponse> SendPipelinedAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendPipelinedAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendFireAndForgetWithCallerTimeoutAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public Task<TResponse> SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(
            TRequest request, short apiVersion, CancellationToken cancellationToken = default)
            where TRequest : IKafkaRequest<TResponse>
            where TResponse : IKafkaResponse
        {
            return inner.SendPipelinedWithCallerTimeoutAsync<TRequest, TResponse>(request, apiVersion, cancellationToken);
        }

        public ValueTask ConnectAsync(CancellationToken cancellationToken = default)
        {
            return inner.ConnectAsync(cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            return inner.DisposeAsync();
        }
    }
}
