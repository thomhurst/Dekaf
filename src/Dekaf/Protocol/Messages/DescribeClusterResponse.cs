namespace Dekaf.Protocol.Messages;

/// <summary>
/// DescribeCluster response (API key 60).
/// </summary>
public sealed class DescribeClusterResponse : IKafkaResponse
{
    internal const int MaxNodeCount = 100_000;

    public static ApiKey ApiKey => ApiKey.DescribeCluster;
    public static short LowestSupportedVersion => 0;
    public static short HighestSupportedVersion => 2;

    public int ThrottleTimeMs
    {
        get; init;
    }
    public ErrorCode ErrorCode
    {
        get; init;
    }
    public string? ErrorMessage
    {
        get; init;
    }
    public DescribeClusterEndpointType EndpointType
    {
        get; init;
    } = DescribeClusterEndpointType.Broker;
    public required string ClusterId
    {
        get; init;
    }
    public int ControllerId
    {
        get; init;
    } = -1;
    public required IReadOnlyList<DescribeClusterNode> Nodes
    {
        get; init;
    }
    public int ClusterAuthorizedOperations
    {
        get; init;
    } = int.MinValue;

    public static IKafkaResponse Read(ref KafkaProtocolReader reader, short version)
    {
        int throttleTimeMs = reader.ReadInt32();
        var errorCode = (ErrorCode)reader.ReadInt16();
        string? errorMessage = reader.ReadCompactString();
        DescribeClusterEndpointType endpointType = version >= 1
            ? (DescribeClusterEndpointType)reader.ReadInt8()
            : DescribeClusterEndpointType.Broker;
        string clusterId = reader.ReadCompactString() ?? string.Empty;
        int controllerId = reader.ReadInt32();
        DescribeClusterNode[] nodes = reader.ReadCompactArray(
            static (ref KafkaProtocolReader r, short v) => DescribeClusterNode.Read(ref r, v),
            version,
            minElementSize: version >= 2 ? 12 : 11,
            maxCount: MaxNodeCount);
        int clusterAuthorizedOperations = reader.ReadInt32();
        reader.SkipTaggedFields();

        return new DescribeClusterResponse
        {
            ThrottleTimeMs = throttleTimeMs,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            EndpointType = endpointType,
            ClusterId = clusterId,
            ControllerId = controllerId,
            Nodes = nodes,
            ClusterAuthorizedOperations = clusterAuthorizedOperations
        };
    }
}

public sealed class DescribeClusterNode
{
    public int NodeId
    {
        get; init;
    }
    public required string Host
    {
        get; init;
    }
    public int Port
    {
        get; init;
    }
    public string? Rack
    {
        get; init;
    }
    public bool IsFenced
    {
        get; init;
    }

    public static DescribeClusterNode Read(ref KafkaProtocolReader reader, short version)
    {
        int nodeId = reader.ReadInt32();
        string host = reader.ReadCompactString() ?? string.Empty;
        int port = reader.ReadInt32();
        string? rack = reader.ReadCompactString();
        bool isFenced = version >= 2 && reader.ReadBoolean();
        reader.SkipTaggedFields();

        return new DescribeClusterNode
        {
            NodeId = nodeId,
            Host = host,
            Port = port,
            Rack = rack,
            IsFenced = isFenced
        };
    }
}
