using Dekaf.Admin;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    internal (ErrorCode Error, string? Reason) IncrementallyAlterConfigs(ConfigResource resource, IReadOnlyList<ConfigAlter> changes, bool validateOnly)
    {
        if (resource.Type != ConfigResourceType.Topic)
        {
            return (AlterShareIsolation(resource, changes, replace: false, validateOnly), null);
        }

        // No list types or broker defaults are modeled. Reject unsupported operations before
        // applying any changes to this resource, including during validation-only requests.
        foreach (ConfigAlter change in changes)
        {
            if (change.Operation != ConfigAlterOperation.Delete
                && (change.Operation != ConfigAlterOperation.Set || change.Value is null))
            {
                return (ErrorCode.InvalidConfig, null);
            }
        }

        return CommitTopicConfigs(resource.Name, existing =>
        {
            var proposed = new Dictionary<string, string>(existing, StringComparer.Ordinal);
            foreach (ConfigAlter change in changes)
            {
                if (change.Operation == ConfigAlterOperation.Delete)
                {
                    proposed.Remove(change.Name);
                }
                else
                {
                    proposed[change.Name] = change.Value!;
                }
            }

            return proposed;
        }, validateOnly);
    }
}
