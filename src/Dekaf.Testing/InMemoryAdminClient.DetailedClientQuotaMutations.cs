using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryAdminClient : IDetailedClientQuotaMutationAdminClient
{
    /// <inheritdoc />
    public ValueTask<IReadOnlyDictionary<ClientQuotaEntity, AdminMutationResult>> AlterClientQuotasDetailedAsync(
        IEnumerable<ClientQuotaAlteration> alterations, AlterClientQuotasOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<ClientQuotaAlteration> items = AdminClient.SnapshotDetailedClientQuotas(alterations);
        return ExecuteInMemoryMutationAsync(items, static item => item.Entity, static _ => (null, null),
            item =>
            {
                if (_cluster.AlterClientQuotas([item], options?.ValidateOnly == true) is { } rejection)
                {
                    // The exception carries the reason into the result of this entity.
                    throw new KafkaException(ErrorCode.InvalidRequest, rejection.Reason);
                }

                return ErrorCode.None;
            }, options?.TimeoutMs ?? 30000, cancellationToken);
    }
}
