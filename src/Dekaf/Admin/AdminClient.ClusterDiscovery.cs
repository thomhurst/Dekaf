using Dekaf.Protocol;
using Dekaf.Protocol.Messages;

namespace Dekaf.Admin;

public sealed partial class AdminClient : IClusterDiscoveryAdminClient
{
    async ValueTask<ClusterDescriptionSnapshot> IClusterDiscoveryAdminClient.DescribeClusterAsync(
        DescribeClusterOptions options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        DescribeClusterEndpointType endpointType = _controllerMetadataManager is null
            ? DescribeClusterEndpointType.Broker
            : DescribeClusterEndpointType.Controller;
        if (options.IncludeFencedBrokers && endpointType == DescribeClusterEndpointType.Controller)
        {
            throw new NotSupportedException(
                "Fenced broker discovery requires broker bootstrap endpoints; controller endpoints describe controllers.");
        }

        return await WithRetryAsync(async attemptToken =>
        {
            await EnsureInitializedAsync(attemptToken).ConfigureAwait(false);
            using Networking.KafkaConnectionLease lease = endpointType == DescribeClusterEndpointType.Broker
                ? await LeaseAnyBrokerConnectionAsync(attemptToken).ConfigureAwait(false)
                : await LeaseControllerAsync(ApiKey.DescribeCluster, attemptToken).ConfigureAwait(false);
            Networking.IKafkaConnection connection = lease.Connection;
            short minimumVersion = endpointType == DescribeClusterEndpointType.Controller ? (short)1 : (short)0;
            if (options.IncludeFencedBrokers)
            {
                minimumVersion = 2;
            }

            short version = _metadataManager.GetNegotiatedApiVersion(
                connection, ApiKey.DescribeCluster, minimumVersion, DescribeClusterRequest.HighestSupportedVersion);
            DescribeClusterResponse response = await connection.SendAsync<DescribeClusterRequest, DescribeClusterResponse>(
                new DescribeClusterRequest
                {
                    EndpointType = endpointType,
                    IncludeFencedBrokers = options.IncludeFencedBrokers
                }, version, attemptToken).ConfigureAwait(false);
            if (response.ErrorCode != ErrorCode.None)
            {
                throw KafkaException.FromErrorCode(response.ErrorCode, response.ErrorMessage ?? "DescribeCluster failed.");
            }

            if (response.EndpointType != endpointType)
            {
                throw KafkaException.FromErrorCode(ErrorCode.MismatchedEndpointType,
                    $"DescribeCluster returned {response.EndpointType} nodes for a {endpointType} endpoint.");
            }

            var nodes = new ClusterNodeDescription[response.Nodes.Count];
            for (int i = 0; i < nodes.Length; i++)
            {
                DescribeClusterNode node = response.Nodes[i];
                nodes[i] = new ClusterNodeDescription
                {
                    NodeId = node.NodeId,
                    Host = node.Host,
                    Port = node.Port,
                    Rack = node.Rack,
                    IsFenced = endpointType == DescribeClusterEndpointType.Broker && version >= 2
                        ? node.IsFenced : null
                };
            }

            return new ClusterDescriptionSnapshot
            {
                ClusterId = response.ClusterId,
                ControllerId = response.ControllerId,
                EndpointType = endpointType,
                Nodes = nodes
            };
        }, cancellationToken).ConfigureAwait(false);
    }
}
