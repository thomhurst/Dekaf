using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientTopicIdTests
{
    private static readonly Guid s_topicId = new("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid s_unknownTopicId = new("ffeeddcc-bbaa-9988-7766-554433221100");
    private static readonly Guid s_otherTopicId = new("12345678-9abc-def0-1234-56789abcdef0");

    [Test]
    public async Task DescribeTopicsAsync_EmptyIds_DoesNotSendRequest()
    {
        await using var context = new AdminTestContext();

        IReadOnlyDictionary<Guid, TopicDescription> result = await context.Client.DescribeTopicsAsync(Array.Empty<Guid>());

        await Assert.That(result).IsEmpty();
        await Assert.That(context.MetadataRequests).IsEmpty();
    }

    [Test]
    public async Task DescribeTopicsAsync_DeduplicatesIdsAndUsesNegotiatedMetadataVersion()
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("orders", s_topicId, ErrorCode.None)));

        IReadOnlyDictionary<Guid, TopicDescription> result = await context.Client.DescribeTopicsAsync([s_topicId, s_topicId]);

        MetadataRequest request = context.MetadataRequests.Single();
        await Assert.That(context.MetadataVersions.Single()).IsEqualTo((short)13);
        await Assert.That(request.AllowAutoTopicCreation).IsFalse();
        await Assert.That(request.Topics!.Count).IsEqualTo(1);
        await Assert.That(request.Topics![0].TopicId).IsEqualTo(s_topicId);
        await Assert.That(request.Topics[0].Name).IsNull();
        await Assert.That(result[s_topicId].Name).IsEqualTo("orders");
        await Assert.That(result[s_topicId].TopicId).IsEqualTo(s_topicId);
        PartitionInfo partition = result[s_topicId].Partitions.Single();
        await Assert.That(partition.PartitionIndex).IsEqualTo(0);
        await Assert.That(partition.LeaderId).IsEqualTo(1);
        await Assert.That(partition.LeaderEpoch).IsEqualTo(3);
        await Assert.That(partition.ReplicaNodes).IsEquivalentTo([1]);
        await Assert.That(partition.IsrNodes).IsEquivalentTo([1]);
        await Assert.That(partition.OfflineReplicas).IsEmpty();
        await Assert.That(partition.ErrorCode).IsEqualTo(ErrorCode.None);
    }

    [Test]
    public async Task DescribeTopicsAsync_PreservesPartialErrorsAndUnknownIds()
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("orders", s_topicId, ErrorCode.TopicAuthorizationFailed),
            Topic(string.Empty, s_unknownTopicId, ErrorCode.UnknownTopicId)));

        IReadOnlyDictionary<Guid, TopicDescription> result = await context.Client.DescribeTopicsAsync([s_topicId, s_unknownTopicId]);

        await Assert.That(result.Count).IsEqualTo(2);
        await Assert.That(result[s_topicId].Name).IsEqualTo("orders");
        await Assert.That(result[s_topicId].ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(result[s_unknownTopicId].Name).IsEmpty();
        await Assert.That(result[s_unknownTopicId].TopicId).IsEqualTo(s_unknownTopicId);
        await Assert.That(result[s_unknownTopicId].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
    }

    [Test]
    public async Task DescribeTopicsAsync_ByNameWithoutOptions_DisablesAutoTopicCreation()
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(Topic("orders", s_topicId, ErrorCode.None)));

        await context.Client.DescribeTopicsAsync(["orders"]);

        MetadataRequest request = context.MetadataRequests.Single();
        await Assert.That(request.AllowAutoTopicCreation).IsFalse();
        await Assert.That(request.Topics!.Single().Name).IsEqualTo("orders");
    }

    [Test]
    public async Task DescribeTopicsAsync_SingleUseNames_ReturnsMissingTopic()
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("missing", Guid.Empty, ErrorCode.UnknownTopicOrPartition)));
        using var names = new StringReader("missing");

        IEnumerable<string> ReadNames()
        {
            while (names.ReadLine() is { } name)
            {
                yield return name;
            }
        }

        IReadOnlyDictionary<string, TopicDescription> result = await context.Client.DescribeTopicsAsync(ReadNames());

        await Assert.That(context.MetadataRequests.Single().Topics!.Single().Name).IsEqualTo("missing");
        await Assert.That(result["missing"].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
    }

    [Test]
    public async Task DescribeTopicsAsync_ByNameAutoCreationDisabled_ReportsMissingAndInvalidTopics()
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("missing", Guid.Empty, ErrorCode.UnknownTopicOrPartition),
            Topic("bad name", Guid.Empty, ErrorCode.InvalidTopicException),
            Topic(string.Empty, Guid.Empty, ErrorCode.InvalidTopicException)));
        IAdminClient admin = context.Client;

        IReadOnlyDictionary<string, TopicDescription> result = await admin.DescribeTopicsAsync(
            ["missing", "bad name", string.Empty],
            new DescribeTopicsOptions { AllowAutoTopicCreation = false });

        MetadataRequest request = context.MetadataRequests.Single();
        await Assert.That(request.AllowAutoTopicCreation).IsFalse();
        await Assert.That(request.Topics!.Count).IsEqualTo(3);
        await Assert.That(request.Topics[0].Name).IsEqualTo("missing");
        await Assert.That(request.Topics[1].Name).IsEqualTo("bad name");
        await Assert.That(result["missing"].ErrorCode).IsEqualTo(ErrorCode.UnknownTopicOrPartition);
        await Assert.That(result["bad name"].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
        await Assert.That(result[string.Empty].ErrorCode).IsEqualTo(ErrorCode.InvalidTopicException);
    }

    [Test]
    [Arguments(null, false)]
    [Arguments(true, true)]
    public async Task DescribeTopicsAsync_ByName_UsesPerCallPreference(bool? allow, bool expected)
    {
        await using var context = new AdminTestContext();

        await context.Client.DescribeTopicsAsync(["orders"], new DescribeTopicsOptions { AllowAutoTopicCreation = allow });

        await Assert.That(context.MetadataRequests.Single().AllowAutoTopicCreation).IsEqualTo(expected);
    }

    [Test]
    public async Task DescribeTopicsAsync_ByNameNullOptions_Throws()
    {
        await using var context = new AdminTestContext();

        async Task Describe()
        {
            await context.Client.DescribeTopicsAsync(["orders"], (DescribeTopicsOptions)null!);
        }

        await Assert.That(Describe).Throws<ArgumentNullException>();
        await Assert.That(context.MetadataRequests).IsEmpty();
    }

    [Test]
    public async Task DescribeTopicsAsync_ByNameWithOptions_UnsupportedClient_Throws()
    {
        IAdminClient admin = Substitute.For<IAdminClient>();

        async Task Describe()
        {
            await admin.DescribeTopicsAsync(["orders"], new DescribeTopicsOptions());
        }

        await Assert.That(Describe).Throws<NotSupportedException>();
    }

    [Test]
    public async Task DescribeTopicsAsync_BrokerBeforeMetadataV12_ThrowsBrokerVersionException()
    {
        await using var context = new AdminTestContext(metadataMaxVersion: 11);

        async Task Act()
        {
            await context.Client.DescribeTopicsAsync([s_topicId]);
        }

        await Assert.That(Act).Throws<BrokerVersionException>();
        await Assert.That(context.MetadataRequests).IsEmpty();
    }

    [Test]
    public async Task DescribeTopicsAsync_CanceledToken_DoesNotSendRequest()
    {
        await using var context = new AdminTestContext();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        async Task Act()
        {
            await context.Client.DescribeTopicsAsync([s_topicId], cancellation.Token);
        }

        await Assert.That(Act).Throws<OperationCanceledException>();
        await Assert.That(context.MetadataRequests).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ListTopicsAsync_ListInternalFalseOrNullOptions_ExcludesInternalTopics(bool passOptions)
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("orders", s_topicId, ErrorCode.None),
            Topic("__consumer_offsets", s_otherTopicId, ErrorCode.None, isInternal: true)));

        IReadOnlyList<TopicListing> topics = await context.Client.ListTopicsAsync(passOptions ? new ListTopicsOptions() : null);

        await Assert.That(topics.Select(topic => topic.Name)).IsEquivalentTo(["orders"]);
        await Assert.That(topics[0].TopicId).IsEqualTo(s_topicId);
        await Assert.That(topics[0].IsInternal).IsFalse();
    }

    [Test]
    public async Task StandaloneAdmin_BackgroundRefreshDiscoversOnlyBrokers()
    {
        var periodicRequest = new TaskCompletionSource<MetadataRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestCount = 0;
        await using var context = new AdminTestContext(initialized: false, refreshInterval: TimeSpan.FromMilliseconds(25));
        context.OnMetadataRequest = request =>
        {
            if (Interlocked.Increment(ref requestCount) == 2)
            {
                periodicRequest.SetResult(request);
            }
        };

        await context.Client.DescribeClusterAsync();
        MetadataRequest refresh = await periodicRequest.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(refresh.Topics!).IsEmpty();
        await Assert.That(refresh.AllowAutoTopicCreation).IsFalse();
    }

    [Test]
    public async Task ListTopicsAsync_FirstCallDiscoversBrokersThenListsAllTopicsOnEveryCall()
    {
        await using var context = new AdminTestContext(initialized: false);
        context.EnqueueMetadataResponse(MetadataResponseFor());
        context.EnqueueMetadataResponse(MetadataResponseFor(Topic("first", s_topicId, ErrorCode.None)));
        context.EnqueueMetadataResponse(MetadataResponseFor(Topic("second", s_otherTopicId, ErrorCode.None)));

        IReadOnlyList<TopicListing> first = await context.Client.ListTopicsAsync();
        IReadOnlyList<TopicListing> second = await context.Client.ListTopicsAsync();

        await Assert.That(first.Single().Name).IsEqualTo("first");
        await Assert.That(second.Single().Name).IsEqualTo("second");
        await Assert.That(context.MetadataRequests.Count).IsEqualTo(3);
        await Assert.That(context.MetadataRequests[0].Topics!).IsEmpty();
        await Assert.That(context.MetadataRequests[1].Topics).IsNull();
        await Assert.That(context.MetadataRequests[2].Topics).IsNull();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DeleteTopicsAsync_RetryDiscoversBrokersAndRefreshesOnlyTheDeletedName(bool byId)
    {
        await using var context = new AdminTestContext();
        context.SetMetadata(Topic("orders", s_topicId, ErrorCode.None), Topic("other", s_otherTopicId, ErrorCode.None));
        context.EnqueueDeleteResponse(DeleteResponse(DeleteResult("orders", s_topicId, ErrorCode.NotController)));
        context.EnqueueDeleteResponse(DeleteResponse(DeleteResult("orders", s_topicId, ErrorCode.None)));
        context.EnqueueMetadataResponse(MetadataResponseFor());
        context.EnqueueMetadataResponse(MetadataResponseFor(Topic("orders", Guid.Empty, ErrorCode.UnknownTopicOrPartition)));

        if (byId)
        {
            await context.Client.DeleteTopicsAsync([s_topicId]);
        }
        else
        {
            await context.Client.DeleteTopicsAsync(["orders"]);
        }

        await Assert.That(context.MetadataRequests.Count).IsEqualTo(2);
        await Assert.That(context.MetadataRequests[0].Topics!).IsEmpty();
        MetadataRequest afterDelete = context.MetadataRequests[1];
        await Assert.That(afterDelete.Topics!.Single().Name).IsEqualTo("orders");
        await Assert.That(afterDelete.AllowAutoTopicCreation).IsFalse();
        await Assert.That(context.Client.Metadata.GetTopic(s_topicId)).IsNull();
        await Assert.That(context.Client.Metadata.GetTopic(s_otherTopicId)).IsNotNull();
    }

    [Test]
    public async Task ListTopicsAsync_RequestsAllTopicsInsteadOfServingTheCachedSnapshot()
    {
        await using var context = new AdminTestContext();
        context.SetMetadata(
            Topic("deleted-elsewhere", s_otherTopicId, ErrorCode.None));
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("created-elsewhere", s_topicId, ErrorCode.None)));

        IReadOnlyList<TopicListing> topics = await context.Client.ListTopicsAsync();

        await Assert.That(topics.Select(topic => topic.Name)).IsEquivalentTo(["created-elsewhere"]);
        await Assert.That(context.MetadataRequests.Count).IsEqualTo(1);
        await Assert.That(context.MetadataRequests[0].Topics).IsNull();
    }

    [Test]
    public async Task ListTopicsAsync_TransientMetadataFailure_RetriesAndReturnsTheList()
    {
        await using var context = new AdminTestContext();

        // The first refresh fails on its broker and on the rebootstrap that follows, so only the
        // admin-level retry can recover it.
        context.FailingMetadataRequests = 2;
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("orders", s_topicId, ErrorCode.None)));

        IReadOnlyList<TopicListing> topics = await context.Client.ListTopicsAsync();

        await Assert.That(topics.Select(topic => topic.Name)).IsEquivalentTo(["orders"]);
        await Assert.That(context.MetadataRequests.Count).IsEqualTo(3);
    }

    [Test]
    public async Task ListTopicsAsync_ListInternalTrue_IncludesInternalTopics()
    {
        await using var context = new AdminTestContext();
        context.EnqueueMetadataResponse(MetadataResponseFor(
            Topic("orders", s_topicId, ErrorCode.None),
            Topic("__consumer_offsets", s_otherTopicId, ErrorCode.None, isInternal: true)));

        IReadOnlyList<TopicListing> topics = await context.Client.ListTopicsAsync(new ListTopicsOptions { ListInternal = true });

        await Assert.That(topics.Select(topic => topic.Name)).IsEquivalentTo(["orders", "__consumer_offsets"]);
        await Assert.That(topics.Single(topic => topic.Name == "__consumer_offsets").IsInternal).IsTrue();
    }

    [Test]
    public async Task DeleteTopicsAsync_EmptyIds_DoesNotSendRequest()
    {
        await using var context = new AdminTestContext();

        await context.Client.DeleteTopicsAsync(Array.Empty<Guid>());

        await Assert.That(context.DeleteRequests).IsEmpty();
    }

    [Test]
    public async Task DeleteTopicsAsync_DeduplicatesIdsAndPassesTimeout()
    {
        await using var context = new AdminTestContext();
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("orders", s_topicId, ErrorCode.None)));

        await context.Client.DeleteTopicsAsync(
            [s_topicId, s_topicId],
            new DeleteTopicsOptions { TimeoutMs = 12_345 });

        DeleteTopicsRequest request = context.DeleteRequests.Single();
        await Assert.That(context.DeleteVersions.Single()).IsEqualTo((short)6);
        await Assert.That(request.TimeoutMs).IsEqualTo(12_345);
        await Assert.That(request.TopicNames).IsNull();
        await Assert.That(request.Topics!.Count).IsEqualTo(1);
        await Assert.That(request.Topics![0].Name).IsNull();
        await Assert.That(request.Topics[0].TopicId).IsEqualTo(s_topicId);
    }

    [Test]
    public async Task DeleteTopicsAsync_PartialError_ThrowsWithBrokerIdentity()
    {
        await using var context = new AdminTestContext();
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("orders", s_topicId, ErrorCode.None),
            DeleteResult("missing", s_unknownTopicId, ErrorCode.InvalidRequest, "cannot delete")));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await context.Client.DeleteTopicsAsync([s_topicId, s_unknownTopicId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.InvalidRequest);
        await Assert.That(exception.Message).Contains("missing");
        await Assert.That(exception.Message).Contains(s_unknownTopicId.ToString());
    }

    [Test]
    public async Task DeleteTopicsAsync_PartialRetriableError_AcceptsUnknownIdOnRetry()
    {
        await using var context = new AdminTestContext();
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("orders", s_topicId, ErrorCode.None),
            DeleteResult("pending", s_unknownTopicId, ErrorCode.RequestTimedOut)));
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("pending", s_unknownTopicId, ErrorCode.UnknownTopicId)));

        await context.Client.DeleteTopicsAsync([s_topicId, s_unknownTopicId]);

        await Assert.That(context.DeleteRequests.Count).IsEqualTo(2);
        await Assert.That(context.DeleteRequests[0].Topics!.Select(topic => topic.TopicId))
            .IsEquivalentTo([s_topicId, s_unknownTopicId]);
        await Assert.That(context.DeleteRequests[1].Topics!.Select(topic => topic.TopicId))
            .IsEquivalentTo([s_unknownTopicId]);
    }

    [Test]
    public async Task DeleteTopicsAsync_UnknownId_RemainsAnErrorAcrossRetries()
    {
        await using var context = new AdminTestContext();
        for (int attempt = 0; attempt <= 3; attempt++)
        {
            context.EnqueueDeleteResponse(DeleteResponse(
                DeleteResult("missing", s_unknownTopicId, ErrorCode.UnknownTopicId)));
        }

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await context.Client.DeleteTopicsAsync([s_unknownTopicId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(context.DeleteRequests.Count).IsEqualTo(4);
    }

    [Test]
    public async Task DeleteTopicsAsync_NotControllerThenUnknown_RemainsAnError()
    {
        await using var context = new AdminTestContext();
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("missing", s_unknownTopicId, ErrorCode.NotController)));
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            context.EnqueueDeleteResponse(DeleteResponse(
                DeleteResult("missing", s_unknownTopicId, ErrorCode.UnknownTopicId)));
        }

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await context.Client.DeleteTopicsAsync([s_unknownTopicId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(context.DeleteRequests.Count).IsEqualTo(4);
    }

    [Test]
    public async Task DeleteTopicsAsync_AmbiguousId_DoesNotMaskUnknownUnrelatedId()
    {
        await using var context = new AdminTestContext();
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("pending", s_topicId, ErrorCode.RequestTimedOut)));
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("pending", s_topicId, ErrorCode.UnknownTopicId),
            DeleteResult("missing", s_otherTopicId, ErrorCode.UnknownTopicId)));
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("missing", s_otherTopicId, ErrorCode.UnknownTopicId)));
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("missing", s_otherTopicId, ErrorCode.UnknownTopicId)));

        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await context.Client.DeleteTopicsAsync([s_topicId, s_otherTopicId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownTopicId);
        await Assert.That(context.DeleteRequests.Count).IsEqualTo(4);
        await Assert.That(context.DeleteRequests[1].Topics!.Select(topic => topic.TopicId))
            .IsEquivalentTo([s_topicId, s_otherTopicId]);
        await Assert.That(context.DeleteRequests[2].Topics!.Select(topic => topic.TopicId))
            .IsEquivalentTo([s_otherTopicId]);
    }

    [Test]
    public async Task DeleteTopicsAsync_MixedResponse_PrefersPermanentFailure()
    {
        await using var context = new AdminTestContext();
        context.EnqueueDeleteResponse(DeleteResponse(
            DeleteResult("pending", s_topicId, ErrorCode.RequestTimedOut),
            DeleteResult("denied", s_otherTopicId, ErrorCode.TopicAuthorizationFailed)));

        AuthorizationException? exception = await Assert.ThrowsAsync<AuthorizationException>(async () =>
            await context.Client.DeleteTopicsAsync([s_topicId, s_otherTopicId]));

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.TopicAuthorizationFailed);
        await Assert.That(context.DeleteRequests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteTopicsAsync_BrokerBeforeV6_ThrowsBrokerVersionException()
    {
        await using var context = new AdminTestContext(deleteMaxVersion: 5);

        async Task Act()
        {
            await context.Client.DeleteTopicsAsync([s_topicId]);
        }

        await Assert.That(Act).Throws<BrokerVersionException>();
        await Assert.That(context.DeleteRequests).IsEmpty();
    }

    [Test]
    public async Task DeleteTopicsAsync_CanceledToken_DoesNotSendRequest()
    {
        await using var context = new AdminTestContext();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        async Task Act()
        {
            await context.Client.DeleteTopicsAsync([s_topicId], cancellationToken: cancellation.Token);
        }

        await Assert.That(Act).Throws<OperationCanceledException>();
        await Assert.That(context.DeleteRequests).IsEmpty();
    }

    [Test]
    public async Task TopicIdOperations_RejectEmptyUuid()
    {
        await using var context = new AdminTestContext();

        async Task Describe()
        {
            await context.Client.DescribeTopicsAsync([Guid.Empty]);
        }

        async Task Delete()
        {
            await context.Client.DeleteTopicsAsync([Guid.Empty]);
        }

        await Assert.That(Describe).Throws<ArgumentException>();
        await Assert.That(Delete).Throws<ArgumentException>();
    }

    [Test]
    public async Task TopicIdExtensions_CustomClientWithoutCapability_ThrowsNotSupportedException()
    {
        IAdminClient admin = Substitute.For<IAdminClient>();

        async Task Describe()
        {
            await admin.DescribeTopicsAsync([s_topicId]);
        }

        async Task Delete()
        {
            await admin.DeleteTopicsAsync([s_topicId]);
        }

        await Assert.That(Describe).Throws<NotSupportedException>();
        await Assert.That(Delete).Throws<NotSupportedException>();
    }

    private static TopicMetadata Topic(string name, Guid topicId, ErrorCode errorCode, bool isInternal = false)
    {
        return new()
        {
            Name = name,
            TopicId = topicId,
            ErrorCode = errorCode,
            IsInternal = isInternal,
            Partitions = errorCode == ErrorCode.None
                ?
                [
                    new PartitionMetadata
                    {
                        PartitionIndex = 0,
                        LeaderId = 1,
                        LeaderEpoch = 3,
                        ReplicaNodes = [1],
                        IsrNodes = [1],
                        OfflineReplicas = [],
                        ErrorCode = ErrorCode.None
                    }
                ]
                : []
        };
    }

    private static MetadataResponse MetadataResponseFor(params TopicMetadata[] topics)
    {
        return new()
        {
            Brokers = [Broker()],
            ClusterId = "test-cluster",
            ControllerId = 1,
            Topics = topics
        };
    }

    private static DeleteTopicsResponseTopic DeleteResult(
        string name,
        Guid topicId,
        ErrorCode errorCode,
        string? errorMessage = null)
    {
        return new()
        {
            Name = name,
            TopicId = topicId,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage
        };
    }

    private static DeleteTopicsResponse DeleteResponse(params DeleteTopicsResponseTopic[] topics)
    {
        return new()
        {
            Responses = topics
        };
    }

    private static BrokerMetadata Broker()
    {
        return new()
        {
            NodeId = 1,
            Host = "localhost",
            Port = 9092
        };
    }

    private sealed class AdminTestContext : IAsyncDisposable
    {
        private readonly IKafkaConnection _connection;
        private readonly IConnectionPool _pool;
        private readonly MetadataManager _metadataManager;
        private readonly Queue<MetadataResponse> _metadataResponses = new();
        private readonly Queue<DeleteTopicsResponse> _deleteResponses = new();

        public AdminTestContext(short metadataMaxVersion = 13, short deleteMaxVersion = 6, bool initialized = true,
            TimeSpan? refreshInterval = null)
        {
            _connection = Substitute.For<IKafkaConnection>();
            _connection.BrokerId.Returns(1);
            _connection.Host.Returns("localhost");
            _connection.Port.Returns(9092);
            _connection.IsConnected.Returns(true);
            _connection.SendAsync<MetadataRequest, MetadataResponse>(
                    Arg.Any<MetadataRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    MetadataRequest request = callInfo.ArgAt<MetadataRequest>(0);
                    MetadataRequests.Add(request);
                    OnMetadataRequest?.Invoke(request);
                    MetadataVersions.Add(callInfo.ArgAt<short>(1));
                    if (FailingMetadataRequests > 0)
                    {
                        FailingMetadataRequests--;
                        throw new System.IO.IOException("Simulated connection reset.");
                    }

                    return ValueTask.FromResult(_metadataResponses.Count > 0
                        ? _metadataResponses.Dequeue()
                        : MetadataResponseFor());
                });
            _connection.SendAsync<DeleteTopicsRequest, DeleteTopicsResponse>(
                    Arg.Any<DeleteTopicsRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    DeleteRequests.Add(callInfo.ArgAt<DeleteTopicsRequest>(0));
                    DeleteVersions.Add(callInfo.ArgAt<short>(1));
                    if (!_deleteResponses.TryDequeue(out DeleteTopicsResponse? response))
                    {
                        throw new InvalidOperationException("No queued DeleteTopics response.");
                    }

                    return ValueTask.FromResult(response);
                });
            _connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                    Arg.Any<ApiVersionsRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(new ApiVersionsResponse
                {
                    ErrorCode = ErrorCode.None,
                    ApiKeys =
                    [
                        new ApiVersion(ApiKey.Metadata, 5, metadataMaxVersion),
                        new ApiVersion(ApiKey.DeleteTopics, 4, deleteMaxVersion)
                    ]
                }));

            _pool = Substitute.For<IConnectionPool>();
            _pool.GetConnectionAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(_connection));
            _pool.GetConnectionByIndexAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(_connection));
            _pool.GetConnectionAsync(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(ValueTask.FromResult(_connection));

            _metadataManager = new MetadataManager(_pool, ["localhost:9092"],
                new MetadataOptions { MetadataRefreshInterval = refreshInterval ?? TimeSpan.FromMinutes(15) })
            {
                RefreshBrokersOnly = true
            };
            _metadataManager.SetApiVersion(ApiKey.Metadata, 5, metadataMaxVersion);
            _metadataManager.SetApiVersion(ApiKey.DeleteTopics, 4, deleteMaxVersion);
            if (initialized)
            {
                _metadataManager.Metadata.Update(MetadataResponseFor());
            }

            Client = new AdminClient(
                new AdminClientOptions { BootstrapServers = ["localhost:9092"] },
                _pool,
                _metadataManager);
        }

        public AdminClient Client
        {
            get;
        }
        public List<MetadataRequest> MetadataRequests
        {
            get;
        } = [];
        public List<short> MetadataVersions
        {
            get;
        } = [];
        public Action<MetadataRequest>? OnMetadataRequest
        {
            get; set;
        }
        public int FailingMetadataRequests
        {
            get; set;
        }
        public List<DeleteTopicsRequest> DeleteRequests
        {
            get;
        } = [];
        public List<short> DeleteVersions
        {
            get;
        } = [];

        public void EnqueueMetadataResponse(MetadataResponse response)
        {
            _metadataResponses.Enqueue(response);
        }
        public void SetMetadata(params TopicMetadata[] topics)
        {
            _metadataManager.Metadata.Update(MetadataResponseFor(topics));
        }
        public void EnqueueDeleteResponse(DeleteTopicsResponse response)
        {
            _deleteResponses.Enqueue(response);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().ConfigureAwait(false);
            await _metadataManager.DisposeAsync().ConfigureAwait(false);
            await _pool.DisposeAsync().ConfigureAwait(false);
        }
    }
}
