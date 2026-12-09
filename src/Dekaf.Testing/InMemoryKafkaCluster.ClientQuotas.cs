using Dekaf.Admin;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    private readonly Dictionary<ClientQuotaEntity, Dictionary<string, double>> _clientQuotas = [];

    internal IReadOnlyDictionary<ClientQuotaEntity, IReadOnlyDictionary<string, double>> DescribeClientQuotas(
        ClientQuotaFilter filter)
    {
        ValidateClientQuotaFilter(filter);
        lock (_gate)
        {
            return _clientQuotas
                .Where(quota => MatchesClientQuotaFilter(quota.Key, filter))
                .ToDictionary(
                    quota => CloneClientQuotaEntity(quota.Key),
                    quota => (IReadOnlyDictionary<string, double>)new Dictionary<string, double>(quota.Value, StringComparer.Ordinal));
        }
    }

    /// <summary>
    /// Applies each alteration whose entity and quotas are valid, and returns the first rejected one.
    /// </summary>
    internal (ClientQuotaEntity Entity, string Reason)? AlterClientQuotas(
        ReadOnlySpan<ClientQuotaAlteration> alterations,
        bool validateOnly)
    {
        (ClientQuotaEntity Entity, string Reason)? firstRejection = null;
        var alteredEntities = new HashSet<ClientQuotaEntity>();
        lock (_gate)
        {
            foreach (ClientQuotaAlteration alteration in alterations)
            {
                ClientQuotaEntity entity = NormalizeClientQuotaEntity(alteration.Entity);

                // Kafka keeps the first alteration of a repeated entity, but reports the entity as rejected.
                string? reason = alteredEntities.Add(entity)
                    ? GetClientQuotaAlterationError(entity, alteration.Operations)
                    : "The entity is altered more than once. Only its first alteration is considered.";
                if (reason is not null)
                {
                    firstRejection ??= (entity, reason);
                }
                else if (!validateOnly)
                {
                    ApplyClientQuotaAlterationUnderLock(entity, alteration.Operations);
                }
            }
        }

        return firstRejection;
    }

    private void ApplyClientQuotaAlterationUnderLock(
        ClientQuotaEntity entity,
        IReadOnlyList<ClientQuotaOperation> operations)
    {
        if (!_clientQuotas.TryGetValue(entity, out Dictionary<string, double>? quotas))
        {
            if (operations.All(operation => operation.Remove))
            {
                return;
            }

            quotas = new Dictionary<string, double>(StringComparer.Ordinal);
            _clientQuotas[entity] = quotas;
        }

        foreach (ClientQuotaOperation operation in operations)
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
            _clientQuotas.Remove(entity);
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
                ClientQuotaMatchType.AnySpecified => true,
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
