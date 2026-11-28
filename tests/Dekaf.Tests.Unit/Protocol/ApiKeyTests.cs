using Dekaf.Protocol;

namespace Dekaf.Tests.Unit.Protocol;

public sealed class ApiKeyTests
{
    [Test]
    public async Task StreamsGroupApiKeys_HaveKafkaAssignedValues()
    {
        ApiKey heartbeat = Enum.Parse<ApiKey>(nameof(ApiKey.StreamsGroupHeartbeat));
        ApiKey describe = Enum.Parse<ApiKey>(nameof(ApiKey.StreamsGroupDescribe));
        ApiKey topologyDescriptionUpdate = Enum.Parse<ApiKey>(nameof(ApiKey.StreamsGroupTopologyDescriptionUpdate));

        await Assert.That((short)heartbeat).IsEqualTo((short)88);
        await Assert.That((short)describe).IsEqualTo((short)89);
        await Assert.That((short)topologyDescriptionUpdate).IsEqualTo((short)93);
    }

    [Test]
    public async Task KRaftAdminApiKeys_HaveKafkaAssignedValues()
    {
        ApiKey addRaftVoter = Enum.Parse<ApiKey>(nameof(ApiKey.AddRaftVoter));
        ApiKey removeRaftVoter = Enum.Parse<ApiKey>(nameof(ApiKey.RemoveRaftVoter));

        await Assert.That((short)addRaftVoter).IsEqualTo((short)80);
        await Assert.That((short)removeRaftVoter).IsEqualTo((short)81);
    }
}
