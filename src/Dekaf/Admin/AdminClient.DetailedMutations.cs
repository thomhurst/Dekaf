using System.Diagnostics.CodeAnalysis;
using Dekaf.Errors;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Retry;

namespace Dekaf.Admin;

public sealed partial class AdminClient
{
    private readonly record struct MutationProtocol(ApiKey ApiKey, short MinimumVersion, short MaximumVersion,
        string Operation, string? GroupId = null, bool BrokerOrController = false);

    private async ValueTask<IReadOnlyDictionary<TKey, AdminMutationResult>> ExecuteDetailedMutationAsync<
        TKey,
        TItem,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TRequest,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicMethods)] TResponse>(
        List<TItem> items, Func<TItem, TKey> getKey, MutationProtocol protocol, int timeoutMs,
        Func<List<TItem>, short, Dictionary<TKey, AdminMutationResult>, TRequest> createRequest,
        Func<List<TItem>, TResponse, Dictionary<TKey, AdminMutationResult>> readResponse,
        CancellationToken cancellationToken,
        Func<CancellationToken, ValueTask<KafkaConnectionLease>>? leaseConnection = null,
        CancellationTokenSource? sharedDeadline = null,
        Func<List<TItem>, short, CancellationToken, ValueTask<IDisposable?>>? prepareRequest = null)
        where TKey : notnull
        where TRequest : IKafkaRequest<TResponse>
        where TResponse : IKafkaResponse
    {
        var results = new Dictionary<TKey, AdminMutationResult>(items.Count);
        if (items.Count == 0)
        {
            return results;
        }

        using CancellationTokenSource? ownedDeadline = sharedDeadline is null ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
        CancellationTokenSource deadline = sharedDeadline ?? ownedDeadline!;
        if (ownedDeadline is not null)
        {
            if (timeoutMs == 0)
            {
                deadline.Cancel();
            }
            else
            {
                deadline.CancelAfter(timeoutMs);
            }
        }

        CancellationToken token = deadline.Token;
        List<TItem> pending = items;
        try
        {
            // token already carries this call's deadline, so the retry loop runs without a budget or
            // timer of its own (Timeout.Infinite).
            await WithRetryAsync(async _ =>
            {
                token.ThrowIfCancellationRequested();
                await EnsureInitializedAsync(token, protocol.Operation).ConfigureAwait(false);
                KafkaConnectionLease acquiredLease;
                try
                {
                    if (leaseConnection is not null)
                    {
                        acquiredLease = await leaseConnection(token).ConfigureAwait(false);
                    }
                    else if (protocol.GroupId is { } groupId)
                    {
                        acquiredLease = await LeaseDetailedGroupCoordinatorAsync(groupId, token).ConfigureAwait(false);
                    }
                    else if (protocol.BrokerOrController)
                    {
                        acquiredLease = await LeaseBrokerOrControllerConnectionAsync(protocol.ApiKey, token).ConfigureAwait(false);
                    }
                    else
                    {
                        acquiredLease = await LeaseDetailedControllerAsync(protocol.ApiKey, token).ConfigureAwait(false);
                    }
                }
                catch (InvalidOperationException exception)
                {
                    // Discovery can expose a broker before the pool registers its ID.
                    // Lease failures have not dispatched this mutation; retain prior outcomes.
                    Exception failure = MutationFailure(exception, deadline, timeoutMs, protocol.Operation, cancellationToken);
                    AddNotAttemptedMutations(pending, getKey, results, failure);
                    return;
                }

                using KafkaConnectionLease lease = acquiredLease;
                short version = _metadataManager.GetNegotiatedApiVersion(
                    lease.Connection, protocol.ApiKey, protocol.MinimumVersion, protocol.MaximumVersion);
                using IDisposable? interest = prepareRequest is not null
                    ? await prepareRequest(pending, version, token).ConfigureAwait(false)
                    : null;

                // Builders can record per-entity preflight failures and remove those
                // items. Only the remaining entities cross the ambiguous send boundary.
                TRequest request = createRequest(pending, version, results);
                if (pending.Count == 0)
                {
                    return;
                }

                token.ThrowIfCancellationRequested();

                TResponse response;
                try
                {
                    response = await lease.Connection.SendAsync<TRequest, TResponse>(request, version, token).ConfigureAwait(false);
                }
                catch (Exception exception) when (IsDetailedMutationFailure(exception) || exception is InvalidOperationException or MalformedProtocolDataException)
                {
                    // SendAsync does not expose an authoritative "not sent" boundary.
                    // Transport readiness guards also use InvalidOperationException.
                    // Do not replay an ambiguous mutation or reinterpret a later "exists" as success.
                    Exception failure = MutationFailure(exception, deadline, timeoutMs, protocol.Operation, cancellationToken);
                    foreach (TItem item in pending)
                    {
                        results[getKey(item)] = AdminMutationResult.Unconfirmed(
                            AdminMutationOutcome.Unknown, "The mutation may have applied; no definitive response was received.", failure);
                    }

                    return;
                }

                Dictionary<TKey, AdminMutationResult> responseResults = readResponse(pending, response);
                List<TItem>? retry = null;
                KafkaException? retryFailure = null;
                foreach (TItem item in pending)
                {
                    TKey key = getKey(item);
                    AdminMutationResult result = responseResults.TryGetValue(key, out AdminMutationResult? received) ? received
                        : AdminMutationResult.Unconfirmed(AdminMutationOutcome.Unknown, "The response omitted this requested entity.");
                    results[key] = result;
                    if (protocol.GroupId is null ? AdminMutationResult.IsSafeControllerRetry(result)
                        : AdminMutationResult.IsSafeCoordinatorRetry(result))
                    {
                        (retry ??= new()).Add(item);
                        retryFailure ??= new KafkaException(result.ErrorCode!.Value, result.ErrorMessage ?? "The broker rejected the mutation.");
                    }
                }

                if (retryFailure is not null)
                {
                    pending = retry!;
                    throw retryFailure;
                }
            }, token, Timeout.Infinite, protocol.Operation).ConfigureAwait(false);
        }
        catch (Exception exception) when (IsDetailedMutationFailure(exception))
        {
            Exception failure = MutationFailure(exception, deadline, timeoutMs, protocol.Operation, cancellationToken);
            AddNotAttemptedMutations(items, getKey, results, failure);
        }

        return results;
    }

    private static void AddNotAttemptedMutations<TKey, TItem>(List<TItem> items, Func<TItem, TKey> getKey,
        Dictionary<TKey, AdminMutationResult> results, Exception failure) where TKey : notnull
    {
        foreach (TItem item in items)
        {
            TKey key = getKey(item);
            // Retain confirmed rejection even if discovery or cancellation prevents its retry.
            if (!results.ContainsKey(key))
            {
                results.Add(key, AdminMutationResult.Unconfirmed(
                    AdminMutationOutcome.NotAttempted, "The operation stopped before this mutation was sent.", failure));
            }
        }
    }

    private ValueTask<KafkaConnectionLease> LeaseDetailedControllerAsync(ApiKey apiKey, CancellationToken cancellationToken)
    {
        if (_controllerMetadataManager is { } controllerMetadataManager)
        {
            return controllerMetadataManager.LeaseActiveControllerAsync(apiKey, cancellationToken);
        }

        // Capture one identity for validation and leasing.
        int controllerId = _metadataManager.Metadata.ControllerId;
        if (controllerId < 0)
        {
            throw new ControllerUnavailableException();
        }

        return _connectionPool.LeaseConnectionAsync(controllerId, cancellationToken);
    }

    private async ValueTask<KafkaConnectionLease> LeaseDetailedGroupCoordinatorAsync(string groupId, CancellationToken token)
    {
        int coordinator = await FindGroupCoordinatorAsync(groupId, token).ConfigureAwait(false);
        return await _connectionPool.LeaseConnectionAsync(coordinator, token).ConfigureAwait(false);
    }

    internal static bool IsDetailedMutationFailure(Exception exception)
    {
        return exception is
        KafkaException or IOException or System.Net.Sockets.SocketException or TimeoutException or OperationCanceledException or ObjectDisposedException
        || RetryHelper.IsRetriableRequestFailure(exception);
    }

    internal static Exception MutationFailure(Exception exception, CancellationTokenSource deadline,
        int timeoutMs, string operation, CancellationToken callerToken)
    {
        if (deadline.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            // The retry loop runs on this deadline's token and reports the deadline ending its
            // wait as a cancellation that carries the last failure it saw. That failure is the
            // cause, as in a timeout the retry wrapper raises for a budget it owns.
            Exception cause = exception is OperationCanceledException { InnerException: { } lastFailure }
                ? lastFailure
                : exception;
            var timeout = TimeSpan.FromMilliseconds(timeoutMs);
            return new KafkaTimeoutException(TimeoutKind.Api, timeout, timeout, $"{operation} timed out after {timeoutMs} ms.", cause);
        }
        // The caller's own cancellation is recorded with the caller's token.
        return exception is OperationCanceledException canceled && callerToken.IsCancellationRequested
            ? CallerCancellation(canceled, callerToken)
            : exception;
    }

    private static Dictionary<TKey, AdminMutationResult> MapMutationResults<TResponse, TKey>(
        IReadOnlyList<TResponse> responses, Func<TResponse, TKey> key,
        Func<TResponse, ErrorCode> code, Func<TResponse, string?> message) where TKey : notnull
    {
        var results = new Dictionary<TKey, AdminMutationResult>(responses.Count);
        foreach (TResponse response in responses)
        {
            AddMutationResult(results, key(response), AdminMutationResult.FromResponse(code(response), message(response)));
        }

        return results;
    }

    private static void AddMutationResult<TKey>(Dictionary<TKey, AdminMutationResult> results,
        TKey key, AdminMutationResult result) where TKey : notnull
    {
        if (!results.TryAdd(key, result))
        {
            results[key] = AdminMutationResult.Unconfirmed(AdminMutationOutcome.Unknown, "The response contained duplicate entity results.");
        }
    }
}
