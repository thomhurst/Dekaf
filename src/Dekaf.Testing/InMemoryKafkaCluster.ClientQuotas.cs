using Dekaf.Admin;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private readonly Dictionary<ClientQuotaEntity, Dictionary<string, double>> _clientQuotas = [];

    internal IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> DescribeClientQuotas(
        ClientQuotaFilter filter)
    {
        lock (_gate)
        {
            return _clientQuotas
                .Where(quota => MatchesClientQuotaFilter(quota.Key, filter))
                .ToDictionary(
                    quota => CloneClientQuotaEntity(quota.Key),
                    quota => (IReadOnlyDictionary<string, double>)new Dictionary<string, double>(quota.Value, StringComparer.Ordinal));
        }
    }

    internal void AlterClientQuotas(ReadOnlySpan<ClientQuotaAlteration> alterations)
    {
        lock (_gate)
        {
            foreach (ClientQuotaAlteration alteration in alterations)
            {
                ApplyClientQuotaAlterationUnderLock(alteration);
            }
        }
    }

    private void ApplyClientQuotaAlterationUnderLock(ClientQuotaAlteration alteration)
    {
        if (!_clientQuotas.TryGetValue(alteration.Entity, out Dictionary<string, double>? quotas))
        {
            if (alteration.Operations.All(operation => operation.Remove))
            {
                return;
            }

            quotas = new Dictionary<string, double>(StringComparer.Ordinal);
            _clientQuotas[CloneClientQuotaEntity(alteration.Entity)] = quotas;
        }

        foreach (ClientQuotaOperation operation in alteration.Operations)
        {
            if (operation.Remove)
            {
                quotas.Remove(operation.Key);
            }
            else
            {
                quotas[operation.Key] = operation.Value;
            }
        }

        if (quotas.Count == 0)
        {
            _clientQuotas.Remove(alteration.Entity);
        }
    }

    private static bool MatchesClientQuotaFilter(ClientQuotaEntity entity, ClientQuotaFilter filter)
    {
        if (filter.Strict && entity.Components.Count != filter.Components.Count)
        {
            return false;
        }

        return filter.Components.All(component => MatchesClientQuotaFilterComponent(entity, component));
    }

    private static bool MatchesClientQuotaFilterComponent(ClientQuotaEntity entity, ClientQuotaFilterComponent filterComponent)
    {
        return entity.Components.Any(component =>
            component.EntityType == filterComponent.EntityType &&
            filterComponent.MatchType switch
            {
                ClientQuotaMatchType.Exact => component.Name == filterComponent.Match,
                ClientQuotaMatchType.Default => component.Name is null,
                ClientQuotaMatchType.AnySpecified => component.Name is not null,
                _ => false
            });
    }

    private static ClientQuotaEntity CloneClientQuotaEntity(ClientQuotaEntity entity)
    {
        return new()
        {
            Components = entity.Components
                .Select(component => new ClientQuotaEntityComponent
                {
                    EntityType = component.EntityType,
                    Name = component.Name
                })
                .ToArray()
        };
    }
}
