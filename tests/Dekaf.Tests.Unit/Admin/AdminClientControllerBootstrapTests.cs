using System.Globalization;
using Dekaf.Admin;
using Dekaf.Diagnostics;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Admin;

public sealed class AdminClientControllerBootstrapTests
{
    [Test]
    public async Task DescribeClusterAsync_WithOptions_QueriesControllerAndLeavesFencingUnknown()
    {
        await using var context = new ControllerAdminContext();
        ClusterDescriptionSnapshot result = await context.Client.DescribeClusterAsync(new DescribeClusterOptions());
        await Assert.That(result.EndpointType).IsEqualTo(DescribeClusterEndpointType.Controller);
        await Assert.That(result.Nodes.Count).IsEqualTo(2);
        await Assert.That(result.Nodes.All(node => node.IsFenced is null)).IsTrue();
        await Assert.That(context.DiscoveryRequests).IsEqualTo(2);
        await Assert.That(context.LastDiscoveryRequest!.EndpointType).IsEqualTo(DescribeClusterEndpointType.Controller);
        await Assert.That(context.LastDiscoveryRequest.IncludeFencedBrokers).IsFalse();
    }

    [Test]
    public async Task DescribeClusterAsync_FencedBrokersOnControllerBootstrap_RejectsBeforeDiscovery()
    {
        await using var context = new ControllerAdminContext();
        await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await context.Client.DescribeClusterAsync(new DescribeClusterOptions { IncludeFencedBrokers = true }));
        await Assert.That(context.DiscoveryRequests).IsEqualTo(0);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task DescribeFeaturesAsync_SelectedController_UsesItsIdentity(int nodeId)
    {
        await using var context = new ControllerAdminContext();
        IKafkaConnection target = nodeId == 1 ? context.OtherController : context.ActiveController;
        IKafkaConnection other = nodeId == 1 ? context.ActiveController : context.OtherController;
        var response = new ApiVersionsResponse
        {
            ErrorCode = ErrorCode.None,
            ApiKeys = [new ApiVersion(ApiKey.ApiVersions, 0, 5)],
            SupportedFeatures = [new SupportedFeature("metadata.version", 7, (short)(19 + nodeId))],
            FinalizedFeaturesEpoch = 42,
            FinalizedFeatures = [new FinalizedFeature("metadata.version", 17, 17)]
        };
        target.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(response));

        FeatureMetadata result = await context.Client.DescribeFeaturesAsync(new DescribeFeaturesOptions { NodeId = nodeId });

        await Assert.That(result.FinalizedFeaturesEpoch).IsEqualTo(42L);
        await Assert.That(result.SupportedFeatures["metadata.version"].MaxVersion).IsEqualTo((short)(19 + nodeId));
        await target.Received(1).SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
            Arg.Is<ApiVersionsRequest>(request => request.NodeId == nodeId && request.ClusterId == "cluster-a"),
            5, Arg.Any<CancellationToken>());
        await other.DidNotReceiveWithAnyArgs().SendAsync<ApiVersionsRequest, ApiVersionsResponse>(default!, default, default);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task FirstDiscoveryRefused_IsRetriedInsideTheCall(bool describeFeaturesForNode)
    {
        // A fresh client whose first controller discovery is refused at the transport. The
        // discovery is part of the retried operation, so the call recovers instead of failing.
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(activeControllerId: 2),
            firstDiscoveryFailure: new System.Net.Sockets.SocketException(
                (int)System.Net.Sockets.SocketError.ConnectionRefused));
        context.ActiveController.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(), Arg.Any<short>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys = [new ApiVersion(ApiKey.ApiVersions, 0, 5)],
                FinalizedFeaturesEpoch = 7
            }));

        if (describeFeaturesForNode)
        {
            FeatureMetadata features = await context.Client.DescribeFeaturesAsync(new DescribeFeaturesOptions { NodeId = 2 });
            await Assert.That(features.FinalizedFeaturesEpoch).IsEqualTo(7L);
        }
        else
        {
            ClusterDescription cluster = await context.Client.DescribeClusterAsync();
            await Assert.That(cluster.ControllerId).IsEqualTo(2);
        }

        await Assert.That(context.DiscoveryRequests).IsGreaterThanOrEqualTo(2);
    }

    [Test]
    public async Task DescribeFeaturesAsync_UnknownController_DoesNotQueryActiveController()
    {
        await using var context = new ControllerAdminContext();
        KafkaException? exception = await Assert.ThrowsAsync<KafkaException>(async () =>
            await context.Client.DescribeFeaturesAsync(new DescribeFeaturesOptions { NodeId = 99 }));
        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnknownControllerId);
        await context.ActiveController.DidNotReceiveWithAnyArgs()
            .SendAsync<ApiVersionsRequest, ApiVersionsResponse>(default!, default, default);
    }

    [Test]
    public async Task DescribeClusterAsync_DiscoversControllersWithoutRegisteringBrokers()
    {
        await using var context = new ControllerAdminContext();

        ClusterDescription result = await context.Client.DescribeClusterAsync();
        KafkaClientStatus status = context.Client.GetStatus();
        BrokerConnectionStatus activeControllerStatus = status.Brokers.Single(static broker => broker.BrokerId == 2);

        await Assert.That(result.ClusterId).IsEqualTo("cluster-a");
        await Assert.That(context.Client.ClusterId).IsEqualTo("cluster-a");
        await Assert.That(status.ClusterId).IsEqualTo("cluster-a");
        await Assert.That(status.MetadataLastRefreshedAtUtc).IsNotNull();
        await Assert.That(status.Brokers.Select(static broker => broker.BrokerId)).IsEquivalentTo([1, 2]);
        await Assert.That(activeControllerStatus.State).IsEqualTo(BrokerConnectionState.Disconnected);
        await Assert.That(activeControllerStatus.ConnectionCount).IsEqualTo(0);
        await Assert.That(result.ControllerId).IsEqualTo(2);
        await Assert.That(result.Nodes.Select(static node => node.NodeId)).IsEquivalentTo([1, 2]);
        await Assert.That(async () =>
            {
                _ = await context.Pool.GetConnectionAsync(1);
            })
            .Throws<InvalidOperationException>();
        await Assert.That(context.DiscoveryRequests).IsEqualTo(1);
        await Assert.That(context.LastDiscoveryRequest!.EndpointType)
            .IsEqualTo(DescribeClusterEndpointType.Controller);
        await Assert.That(context.LastDiscoveryVersion).IsGreaterThanOrEqualTo((short)1);
    }

    [Test]
    public async Task GetStatus_DoesNotProjectFollowerDiscoveryConnectionOntoActiveController()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(
                activeControllerId: 2,
                controllerOneHost: "seed",
                controllerOnePort: 9093));

        _ = await context.Client.DescribeClusterAsync();
        KafkaClientStatus status = context.Client.GetStatus();
        BrokerConnectionStatus follower = status.Brokers.Single(static broker => broker.BrokerId == 1);
        BrokerConnectionStatus active = status.Brokers.Single(static broker => broker.BrokerId == 2);

        await Assert.That(follower.ConnectionCount).IsEqualTo(1);
        await Assert.That(active.ConnectionCount).IsEqualTo(0);
    }

    [Test]
    public async Task GetStatus_PreservesDiscoveryAliasAcrossAdvertisedEndpointRefresh()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(
                activeControllerId: 2,
                controllerOneHost: "seed",
                controllerOnePort: 9093),
            refreshInterval: TimeSpan.Zero);
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 2));

        _ = await context.Client.DescribeClusterAsync();
        _ = await context.Client.DescribeClusterAsync();
        KafkaClientStatus status = context.Client.GetStatus();
        BrokerConnectionStatus follower = status.Brokers.Single(static broker => broker.BrokerId == 1);
        BrokerConnectionStatus active = status.Brokers.Single(static broker => broker.BrokerId == 2);

        await Assert.That(follower.ConnectionCount).IsEqualTo(1);
        await Assert.That(active.ConnectionCount).IsEqualTo(1);
    }

    [Test]
    public async Task DescribeClusterAsync_RefreshesStaleControllerTopology()
    {
        await using var context = new ControllerAdminContext(refreshInterval: TimeSpan.Zero);
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));

        ClusterDescription initial = await context.Client.DescribeClusterAsync();
        ClusterDescription refreshed = await context.Client.DescribeClusterAsync();

        await Assert.That(initial.ControllerId).IsEqualTo(2);
        await Assert.That(refreshed.ControllerId).IsEqualTo(1);
        await Assert.That(context.DiscoveryRequests).IsEqualTo(2);
    }

    [Test]
    public async Task GetStatus_PreservesLiveDiscoveryAliasAcrossAdvertisedRefreshes()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(
                activeControllerId: 1,
                controllerOneHost: "seed",
                controllerOnePort: 9093),
            refreshInterval: TimeSpan.Zero);
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));

        _ = await context.Client.DescribeClusterAsync();
        _ = await context.Client.DescribeClusterAsync();
        _ = await context.Client.DescribeClusterAsync();
        BrokerConnectionStatus controller = context.Client.GetStatus().Brokers.Single(static broker => broker.BrokerId == 1);

        await Assert.That(controller.ConnectionCount).IsEqualTo(2);
        await Assert.That(controller.ConnectedConnectionCount).IsEqualTo(2);
    }

    [Test]
    public async Task GetStatus_PrunesDiscoveryAliasAfterConnectionIsRemoved()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(
                activeControllerId: 1,
                controllerOneHost: "seed",
                controllerOnePort: 9093),
            refreshInterval: TimeSpan.Zero);
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));

        _ = await context.Client.DescribeClusterAsync();
        _ = await context.Client.DescribeClusterAsync();
        await Assert.That(context.GetDiscoveryAliases(1)).IsEquivalentTo([
            new ConnectionStatusEndpointAlias("seed", 9093)
        ]);

        await context.Pool.CloseAllAsync();
        _ = await context.Client.DescribeClusterAsync();

        await Assert.That(context.GetDiscoveryAliases(1)).IsEquivalentTo([
            new ConnectionStatusEndpointAlias("controller-1", 19093)
        ]);
    }

    [Test]
    public async Task GetStatus_RemapsDiscoveryAliasWhenEndpointGetsNewControllerId()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(
                activeControllerId: 1,
                controllerOneHost: "seed",
                controllerOnePort: 9093),
            refreshInterval: TimeSpan.Zero);
        context.EnqueueDiscovery(CreateDiscoveryResponse(
            activeControllerId: 3,
            controllerOneHost: "seed",
            controllerOnePort: 9093,
            controllerOneNodeId: 3));

        _ = await context.Client.DescribeClusterAsync();
        _ = await context.Client.DescribeClusterAsync();
        BrokerConnectionStatus replacement = context.Client.GetStatus().Brokers.Single(static broker => broker.BrokerId == 3);

        await Assert.That(replacement.ConnectionCount).IsEqualTo(1);
        await Assert.That(replacement.ConnectedConnectionCount).IsEqualTo(1);
    }

    [Test]
    public async Task DescribeClusterAsync_RetriesWhileControllerElectionIsPending()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(activeControllerId: -1));
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));

        ClusterDescription result = await context.Client.DescribeClusterAsync();

        await Assert.That(result.ControllerId).IsEqualTo(1);
        await Assert.That(context.DiscoveryRequests).IsEqualTo(2);
    }

    [Test]
    public async Task DescribeClusterAsync_RetainsPendingElectionAcrossRetriableFailure()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(activeControllerId: -1));
        context.EnqueueDiscovery(new KafkaException(ErrorCode.RequestTimedOut, "Controller unavailable"));
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));

        ClusterDescription result = await context.Client.DescribeClusterAsync();

        await Assert.That(result.ControllerId).IsEqualTo(1);
        await Assert.That(context.DiscoveryRequests).IsEqualTo(3);
    }

    [Test]
    public async Task DescribeClusterAsync_DeadlineCancelsInFlightDiscovery()
    {
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(activeControllerId: -1),
            initTimeoutMs: 250);
        context.EnqueueDiscovery(WaitForDiscoveryCancellationAsync);

        KafkaTimeoutException? exception = await Assert.That(async () => await context.Client.DescribeClusterAsync())
            .Throws<KafkaTimeoutException>();

        await Assert.That(exception!.TimeoutKind).IsEqualTo(TimeoutKind.Metadata);
        await Assert.That(context.DiscoveryRequests).IsEqualTo(2);
    }

    [Test]
    public async Task DescribeClusterAsync_CallerCancellationWinsOverInitializationDeadline()
    {
        var discoveryStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var context = new ControllerAdminContext(
            CreateDiscoveryResponse(activeControllerId: -1),
            initTimeoutMs: 10_000);
        context.EnqueueDiscovery(async cancellationToken =>
        {
            discoveryStarted.TrySetResult(true);
            return await WaitForDiscoveryCancellationAsync(cancellationToken);
        });
        using var cancellation = new CancellationTokenSource();
        Task<ClusterDescription> operation = context.Client.DescribeClusterAsync(cancellation.Token).AsTask();
        await discoveryStarted.Task;

        cancellation.Cancel();

        OperationCanceledException? exception = await Assert.ThrowsAsync<OperationCanceledException>(() => operation);
        await Assert.That(exception).IsNotTypeOf<KafkaTimeoutException>();
    }

    [Test]
    public async Task RefreshAsync_InitializationDeadlineIncludesRefreshLockWait()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var versionManager = new MetadataManager(pool, []);
        using var manager = new ControllerMetadataManager(
            pool,
            versionManager,
            ["seed:9093"],
            new MetadataOptions { InitTimeoutMs = 0 });
        var refreshLock = (SemaphoreSlim)typeof(ControllerMetadataManager)
            .GetField("_refreshLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(manager)!;
        await refreshLock.WaitAsync();
        bool lockHeld = true;

        try
        {
            ValueTask operation = manager.RefreshAsync(CancellationToken.None);

            await Assert.That(operation.IsCompleted).IsTrue();
            refreshLock.Release();
            lockHeld = false;
            await Assert.That(async () => await operation).Throws<KafkaTimeoutException>();
        }
        finally
        {
            if (lockHeld)
            {
                refreshLock.Release();
            }
        }
    }

    [Test]
    public async Task DescribeMetadataQuorumAsync_RoutesToAdvertisedActiveController()
    {
        await using var context = new ControllerAdminContext();
        context.ActiveController.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                Arg.Any<DescribeQuorumRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateQuorumResponse(leaderId: 2)));

        MetadataQuorumDescription result = await context.Client.DescribeMetadataQuorumAsync();

        await Assert.That(result.LeaderId).IsEqualTo(2);
        await context.ActiveController.Received(1).SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
            Arg.Any<DescribeQuorumRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await context.BootstrapController.DidNotReceiveWithAnyArgs()
            .SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(default!, default, default);
    }

    [Test]
    public async Task CreateTopicsAsync_ControllerBootstrap_RejectsBeforeWrite()
    {
        await using var context = new ControllerAdminContext();

        KafkaException? exception = await Assert.That(async () => await context.Client.CreateTopicsAsync(
                [new NewTopic { Name = "unsupported" }]))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedEndpointType);
        await context.ActiveController.DidNotReceiveWithAnyArgs()
            .SendAsync<CreateTopicsRequest, CreateTopicsResponse>(default!, default, default);
    }

    [Test]
    public async Task ForceTerminateTransactionAsync_ControllerBootstrap_RejectsCoordinatorOperation()
    {
        await using var context = new ControllerAdminContext();

        KafkaException? exception = await Assert.That(async () =>
                await context.Client.ForceTerminateTransactionAsync("tx-controller"))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedEndpointType);
        await Assert.That(exception.Message).Contains(nameof(AdminClient.ForceTerminateTransactionAsync));
        await Assert.That(context.DiscoveryRequests).IsEqualTo(0);
        await context.ActiveController.DidNotReceiveWithAnyArgs()
            .SendAsync<InitProducerIdRequest, InitProducerIdResponse>(default!, default, default);
    }

    [Test]
    public async Task MetadataOnlyBrokerOperation_ControllerBootstrap_RejectsInsteadOfReturningEmptyData()
    {
        await using var context = new ControllerAdminContext();

        KafkaException? exception = await Assert.That(async () => await context.Client.ListTopicsAsync())
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedEndpointType);
        await Assert.That(context.DiscoveryRequests).IsEqualTo(0);
    }

    [Test]
    public async Task AlterUserScramCredentialsAsync_ControllerBootstrap_RejectsPerKip919()
    {
        await using var context = new ControllerAdminContext();

        KafkaException? exception = await Assert.That(async () =>
                await context.Client.AlterUserScramCredentialsAsync([]))
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.UnsupportedEndpointType);
        await Assert.That(context.DiscoveryRequests).IsEqualTo(0);
    }

    [Test]
    public async Task ControllerMetadataManager_InvalidBootstrapEntry_FailsFast()
    {
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadataManager = new MetadataManager(pool, []);

        ArgumentException? exception = await Assert.That(() => new ControllerMetadataManager(
                pool,
                metadataManager,
                ["controller-1:9093", "invalid"],
                new MetadataOptions()))
            .Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains("invalid");
    }

    [Test]
    [Arguments("controller-1:#9093")]
    [Arguments("controller-1:+9093")]
    [Arguments("controller-1: 9093")]
    public async Task ControllerMetadataManager_PortWithSignOrWhitespace_FailsFast(string endpoint)
    {
        // The culture flows with this test's execution context only.
        CultureInfo.CurrentCulture = CreateCultureWithCustomSigns();
        IConnectionPool pool = Substitute.For<IConnectionPool>();
        await using var metadataManager = new MetadataManager(pool, []);

        ArgumentException? exception = await Assert.That(() => new ControllerMetadataManager(
                pool,
                metadataManager,
                [endpoint],
                new MetadataOptions()))
            .Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains(endpoint);
    }

    [Test]
    [Arguments("#1")]
    [Arguments("+1")]
    [Arguments("-1")]
    public async Task DescribeBrokerLoggerConfig_ControllerIdWithSign_ThrowsArgumentException(string controllerId)
    {
        // The culture flows with this test's execution context only.
        CultureInfo.CurrentCulture = CreateCultureWithCustomSigns();
        await using var context = new ControllerAdminContext();
        var resource = new ConfigResource { Type = ConfigResourceType.BrokerLogger, Name = controllerId };

        ArgumentException? exception = await Assert.That(async () => await context.Client.DescribeConfigsAsync([resource]))
            .Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains("must identify a controller node ID");
    }

    [Test]
    public async Task ConfigResource_BrokerLogger_FormatsIdIndependentOfCurrentCulture()
    {
        // The culture flows with this test's execution context only.
        CultureInfo.CurrentCulture = CreateCultureWithCustomSigns();

        await Assert.That(ConfigResource.BrokerLogger(-1).Name).IsEqualTo("-1");
        await Assert.That(ConfigResource.Broker(-1).Name).IsEqualTo("-1");
    }

    private static CultureInfo CreateCultureWithCustomSigns()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.PositiveSign = "#";
        culture.NumberFormat.NegativeSign = "~";
        return culture;
    }

    [Test]
    public async Task BrokerBootstrapEndpoint_ReturnsClearEndpointTypeError()
    {
        await using var context = new ControllerAdminContext(new DescribeClusterResponse
        {
            ErrorCode = ErrorCode.MismatchedEndpointType,
            ErrorMessage = "Expected broker endpoint",
            EndpointType = DescribeClusterEndpointType.Broker,
            ClusterId = "cluster-a",
            ControllerId = -1,
            Nodes = []
        });

        KafkaException? exception = await Assert.That(async () => await context.Client.DescribeClusterAsync())
            .Throws<KafkaException>();

        await Assert.That(exception!.ErrorCode).IsEqualTo(ErrorCode.MismatchedEndpointType);
        await Assert.That(exception.Message).Contains("Expected broker endpoint");
        await Assert.That(context.DiscoveryRequests).IsEqualTo(1);
    }

    [Test]
    public async Task RetriableControllerFailure_RefreshesLeaderAndFailsOverWithoutBrokerFallback()
    {
        await using var context = new ControllerAdminContext();
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));
        context.ActiveController.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                Arg.Any<DescribeQuorumRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<DescribeQuorumResponse>(
                Task.FromException<DescribeQuorumResponse>(
                    new KafkaException(ErrorCode.NotController, "Leader changed"))));
        context.OtherController.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                Arg.Any<DescribeQuorumRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(CreateQuorumResponse(leaderId: 1)));

        MetadataQuorumDescription result = await context.Client.DescribeMetadataQuorumAsync();

        await Assert.That(result.LeaderId).IsEqualTo(1);
        await Assert.That(context.DiscoveryRequests).IsGreaterThanOrEqualTo(2);
        await context.OtherController.Received(1).SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
            Arg.Any<DescribeQuorumRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UnregisterControllerAsync_RoutesToActiveController()
    {
        await using var context = new ControllerAdminContext();
        context.ActiveController.SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(
                Arg.Any<UnregisterControllerRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new UnregisterControllerResponse { ErrorCode = ErrorCode.None }));

        await context.Client.UnregisterControllerAsync(3);

        await context.ActiveController.Received(1).SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(
            Arg.Is<UnregisterControllerRequest>(request => request.ControllerId == 3),
            0,
            Arg.Any<CancellationToken>());
        await context.OtherController.DidNotReceiveWithAnyArgs()
            .SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(default!, default, default);
        await context.BootstrapController.DidNotReceiveWithAnyArgs()
            .SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(default!, default, default);
    }

    [Test]
    public async Task UnregisterControllerAsync_NotController_RefreshesLeaderAndRetriesOnNewController()
    {
        await using var context = new ControllerAdminContext();
        context.EnqueueDiscovery(CreateDiscoveryResponse(activeControllerId: 1));
        context.ActiveController.SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(
                Arg.Any<UnregisterControllerRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new UnregisterControllerResponse { ErrorCode = ErrorCode.NotController }));
        context.OtherController.SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(
                Arg.Any<UnregisterControllerRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new UnregisterControllerResponse { ErrorCode = ErrorCode.None }));

        await context.Client.UnregisterControllerAsync(3);

        await Assert.That(context.DiscoveryRequests).IsGreaterThanOrEqualTo(2);
        await context.ActiveController.Received(1).SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(
            Arg.Any<UnregisterControllerRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await context.OtherController.Received(1).SendAsync<UnregisterControllerRequest, UnregisterControllerResponse>(
            Arg.Any<UnregisterControllerRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DescribeMetadataQuorumAsync_TransportFailuresBeyondRetryCount_SucceedsWithinApiTimeout()
    {
        await using var context = new ControllerAdminContext();
        int calls = 0;
        context.ActiveController.SendAsync<DescribeQuorumRequest, DescribeQuorumResponse>(
                Arg.Any<DescribeQuorumRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref calls) <= 5)
                {
                    throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
                }

                return ValueTask.FromResult(CreateQuorumResponse(leaderId: 2));
            });

        MetadataQuorumDescription result = await context.Client.DescribeMetadataQuorumAsync();

        await Assert.That(result.LeaderId).IsEqualTo(2);
        await Assert.That(calls).IsEqualTo(6);
    }

    [Test]
    public async Task DescribeBrokerLoggerConfig_TargetsRequestedPhysicalController()
    {
        await using var context = new ControllerAdminContext();
        context.OtherController.SendAsync<DescribeConfigsRequest, DescribeConfigsResponse>(
                Arg.Any<DescribeConfigsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(new DescribeConfigsResponse
            {
                Results =
                [
                    new DescribeConfigsResult
                    {
                        ErrorCode = ErrorCode.None,
                        ResourceType = (sbyte)ConfigResourceType.BrokerLogger,
                        ResourceName = "1",
                        Configs = []
                    }
                ]
            }));

        IReadOnlyDictionary<ConfigResource, IReadOnlyList<ConfigEntry>> result = await context.Client.DescribeConfigsAsync([ConfigResource.BrokerLogger(1)]);

        await Assert.That(result.ContainsKey(ConfigResource.BrokerLogger(1))).IsTrue();
        await context.OtherController.Received(1).SendAsync<DescribeConfigsRequest, DescribeConfigsResponse>(
            Arg.Any<DescribeConfigsRequest>(),
            Arg.Any<short>(),
            Arg.Any<CancellationToken>());
        await context.ActiveController.DidNotReceiveWithAnyArgs()
            .SendAsync<DescribeConfigsRequest, DescribeConfigsResponse>(default!, default, default);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DetailedConfigs_RouteBrokerChangesToActiveControllerAndLoggerToPhysicalController(bool incremental)
    {
        await using var context = new ControllerAdminContext();
        ConfigResource[]? activeResources = null;
        ConfigResource[]? physicalResources = null;
        AdminClientDetailedConfigTests.Setup(context.ActiveController, incremental, resources =>
        {
            activeResources = resources;
            return AdminClientDetailedConfigTests.Success(resources);
        });
        AdminClientDetailedConfigTests.Setup(context.OtherController, incremental, resources =>
        {
            physicalResources = resources;
            return AdminClientDetailedConfigTests.Success(resources);
        });
        var broker = ConfigResource.Broker(1);
        var logger = ConfigResource.BrokerLogger(1);
        var topic = ConfigResource.Topic("orders");
        IReadOnlyDictionary<ConfigResource, AdminMutationResult> results = await AdminClientDetailedConfigTests.Invoke(context.Client, incremental, broker, logger, topic);
        await Assert.That(results.Values.All(static result => result.IsSuccess)).IsTrue();
        await Assert.That(activeResources!).IsEquivalentTo([broker, topic]);
        await Assert.That(physicalResources!).IsEquivalentTo([logger]);
    }

    private static DescribeQuorumResponse CreateQuorumResponse(int leaderId)
    {
        return new()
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
                            LeaderId = leaderId,
                            LeaderEpoch = 1,
                            HighWatermark = 10,
                            CurrentVoters = [],
                            Observers = []
                        }
                    ]
                }
            ],
            Nodes = []
        };
    }

    private static DescribeClusterResponse CreateDiscoveryResponse(
        int activeControllerId,
        string controllerOneHost = "controller-1",
        int controllerOnePort = 19093,
        int controllerOneNodeId = 1)
    {
        return new()
        {
            ErrorCode = ErrorCode.None,
            EndpointType = DescribeClusterEndpointType.Controller,
            ClusterId = "cluster-a",
            ControllerId = activeControllerId,
            Nodes =
            [
                new DescribeClusterNode
                {
                    NodeId = controllerOneNodeId,
                    Host = controllerOneHost,
                    Port = controllerOnePort
                },
                new DescribeClusterNode { NodeId = 2, Host = "controller-2", Port = 19094 }
            ]
        };
    }

    private static async ValueTask<DescribeClusterResponse> WaitForDiscoveryCancellationAsync(
        CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Controller discovery cancellation was not observed.");
    }

    private sealed class ControllerAdminContext : IAsyncDisposable
    {
        private readonly MetadataManager _metadataManager;
        private readonly Queue<object> _discoveryOutcomes = new();

        internal ControllerAdminContext(
            DescribeClusterResponse? discoveryResponse = null,
            TimeSpan? refreshInterval = null,
            int initTimeoutMs = 60_000,
            Exception? firstDiscoveryFailure = null)
        {
            BootstrapController = CreateConnection("seed", 9093);
            ActiveController = CreateConnection("controller-2", 19094);
            OtherController = CreateConnection("controller-1", 19093);
            Pool = new ConnectionPool(
                "controller-admin-test",
                new ConnectionOptions(),
                connectionsPerBroker: 1,
                connectionFactory: (_, host, _, _, _) =>
                {
                    return ValueTask.FromResult(host switch
                    {
                        "controller-1" => OtherController,
                        "controller-2" => ActiveController,
                        _ => BootstrapController
                    });
                });

            if (firstDiscoveryFailure is not null)
            {
                _discoveryOutcomes.Enqueue(firstDiscoveryFailure);
            }

            _discoveryOutcomes.Enqueue(discoveryResponse ?? CreateDiscoveryResponse(activeControllerId: 2));
            ConfigureDiscovery(BootstrapController);
            ConfigureDiscovery(ActiveController);
            ConfigureDiscovery(OtherController);

            _metadataManager = new MetadataManager(Pool, []);
            _metadataManager.SetApiVersion(ApiKey.DescribeCluster, 1, 2);
            _metadataManager.SetApiVersion(ApiKey.ApiVersions, 0, 5);
            _metadataManager.SetApiVersion(ApiKey.DescribeQuorum, 0, 2);
            _metadataManager.SetApiVersion(ApiKey.CreateTopics, 0, 7);
            _metadataManager.SetApiVersion(ApiKey.DescribeConfigs, 4, 4);
            _metadataManager.SetApiVersion(ApiKey.AlterConfigs, 0, 2);
            _metadataManager.SetApiVersion(ApiKey.IncrementalAlterConfigs, 0, 1);
            _metadataManager.SetApiVersion(ApiKey.UnregisterController, 0, 0);
            Client = new AdminClient(
                new AdminClientOptions
                {
                    BootstrapControllers = ["seed:9093"],
                    RetryBackoffMs = 1,
                    RetryBackoffMaxMs = 1
                },
                Pool,
                _metadataManager,
                ownsResources: true,
                metadataOptions: new MetadataOptions
                {
                    MetadataRefreshInterval = refreshInterval ?? TimeSpan.FromMinutes(15),
                    RetryBackoffMs = 1,
                    RetryBackoffMaxMs = 1,
                    InitTimeoutMs = initTimeoutMs
                });
        }

        internal AdminClient Client
        {
            get;
        }
        internal IConnectionPool Pool
        {
            get;
        }
        internal IKafkaConnection BootstrapController
        {
            get;
        }
        internal IKafkaConnection ActiveController
        {
            get;
        }
        internal IKafkaConnection OtherController
        {
            get;
        }
        internal int DiscoveryRequests
        {
            get; private set;
        }
        internal DescribeClusterRequest? LastDiscoveryRequest
        {
            get; private set;
        }
        internal short LastDiscoveryVersion
        {
            get; private set;
        }

        internal ConnectionStatusEndpointAlias[] GetDiscoveryAliases(int controllerId)
        {
            var manager = (ControllerMetadataManager)typeof(AdminClient)
                .GetField(
                    "_controllerMetadataManager",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(Client)!;
            return manager.Snapshot.DiscoveryConnections[controllerId];
        }

        internal void EnqueueDiscovery(DescribeClusterResponse response)
        {
            _discoveryOutcomes.Enqueue(response);
        }

        internal void EnqueueDiscovery(Exception exception)
        {
            _discoveryOutcomes.Enqueue(exception);
        }

        internal void EnqueueDiscovery(
            Func<CancellationToken, ValueTask<DescribeClusterResponse>> operation)
        {
            _discoveryOutcomes.Enqueue(operation);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync().ConfigureAwait(false);
        }

        private void ConfigureDiscovery(IKafkaConnection connection)
        {
            connection.SendAsync<DescribeClusterRequest, DescribeClusterResponse>(
                    Arg.Any<DescribeClusterRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(callInfo =>
                {
                    DiscoveryRequests++;
                    LastDiscoveryRequest = callInfo.ArgAt<DescribeClusterRequest>(0);
                    LastDiscoveryVersion = callInfo.ArgAt<short>(1);
                    object outcome = _discoveryOutcomes.Count > 1
                        ? _discoveryOutcomes.Dequeue()
                        : _discoveryOutcomes.Peek();
                    return outcome switch
                    {
                        DescribeClusterResponse response => ValueTask.FromResult(response),
                        Exception exception => ValueTask.FromException<DescribeClusterResponse>(exception),
                        Func<CancellationToken, ValueTask<DescribeClusterResponse>> operation =>
                            operation(callInfo.ArgAt<CancellationToken>(2)),
                        _ => throw new InvalidOperationException("Unknown controller discovery outcome.")
                    };
                });
        }

        private static IKafkaConnection CreateConnection(string host, int port)
        {
            IKafkaConnection connection = Substitute.For<IKafkaConnection>();
            connection.Host.Returns(host);
            connection.Port.Returns(port);
            connection.IsConnected.Returns(true);
            return connection;
        }
    }
}
