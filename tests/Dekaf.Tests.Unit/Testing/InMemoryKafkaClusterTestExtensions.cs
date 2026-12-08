using Dekaf.Protocol.Messages;
using Dekaf.Testing;

namespace Dekaf.Tests.Unit.Testing;

internal static class InMemoryKafkaClusterTestExtensions
{
    public static void CreatePartitions(this InMemoryKafkaCluster cluster, string topic, int totalCount)
    {
        cluster.CreatePartitions(new CreatePartitionsTopic { Name = topic, Count = totalCount }, validateOnly: false);
    }
}
