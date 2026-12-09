namespace Dekaf.Testing;

public sealed partial class InMemoryConsumer<TKey, TValue>
{
    // Incremented when the consumer joins again after a removal, so a commit that was in flight
    // across the removal is rejected instead of using the new membership.
    private int _rejoinVersion;

    /// <summary>
    /// Called by every consume method before it selects records. Reports assignment changes to the
    /// listener. After an administrative removal it then joins the group again and reports the new
    /// assignment, as <c>KafkaConsumer</c> does when it polls.
    /// </summary>
    private ValueTask UpdateGroupMembershipAsync(CancellationToken cancellationToken)
    {
        return _rebalanceListener is null && !MayBeRemovedFromGroup()
            ? ValueTask.CompletedTask
            : UpdateGroupMembershipCoreAsync(cancellationToken);
    }

    private async ValueTask UpdateGroupMembershipCoreAsync(CancellationToken cancellationToken)
    {
        bool faultsApplied = false;
        while (true)
        {
            if (_rebalanceListener is { } listener)
            {
                await DeliverRebalanceEventsAsync(listener, cancellationToken).ConfigureAwait(false);
            }

            if (!MayBeRemovedFromGroup())
            {
                return;
            }

            Task? activeDelivery = null;
            lock (_gate)
            {
                ThrowIfDisposed();
                if (!CanRejoinGroupUnderLock())
                {
                    return;
                }

                if (_rebalanceListener is not null)
                {
                    if (_listenerConsumerStateVersion != _consumerStateVersion)
                    {
                        // Removed after the delivery above: report the loss before joining again.
                        continue;
                    }

                    activeDelivery = _activeRebalanceDelivery;
                }

                if (activeDelivery is null && faultsApplied)
                {
                    RejoinGroupUnderLock();
                    faultsApplied = false;
                    continue;
                }
            }

            if (activeDelivery is not null)
            {
                // Another consume call is reporting the loss. A callback that consumes must not wait for itself.
                if (ReferenceEquals(s_rebalanceCallbackOwner.Value, this))
                {
                    return;
                }

                await activeDelivery.WaitAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            await ApplyRejoinFaultAsync(KafkaFaultOperation.JoinGroup, cancellationToken).ConfigureAwait(false);
            await ApplyRejoinFaultAsync(KafkaFaultOperation.SyncGroup, cancellationToken).ConfigureAwait(false);
            await ApplyRejoinFaultAsync(KafkaFaultOperation.Rebalance, cancellationToken).ConfigureAwait(false);
            faultsApplied = true;
        }
    }

    /// <summary>
    /// Cheap check for the consume path. Every membership change of the group changes its generation,
    /// so an unchanged generation proves that this member was not removed.
    /// </summary>
    private bool MayBeRemovedFromGroup()
    {
        return _groupId is not null &&
               Volatile.Read(ref _subscriptionTopologyVersion) >= 0 &&
               _cluster.GetConsumerGroupGeneration(_groupId) != Volatile.Read(ref _consumerGroupGeneration);
    }

    private bool CanRejoinGroupUnderLock()
    {
        if (_leavingGroup || _subscriptionTopologyVersion < 0)
        {
            return false;
        }

        // Discards the positions and offsets of the lost membership.
        _ = GetCurrentAssignmentUnderLock();
        return IsGroupMembershipLostUnderLock() &&
               _cluster.CanRejoinConsumerGroup(
                   _groupId!, _memberId!, _options.GroupInstanceId, _consumerGroupRegistrationId);
    }

    private void RejoinGroupUnderLock()
    {
        if (!_cluster.TryRejoinConsumerGroup(
                _groupId!,
                _memberId!,
                _options.GroupInstanceId,
                _assignment,
                ref _consumerGroupRegistrationId,
                out int generation))
        {
            return;
        }

        _consumerGroupGeneration = generation;
        _rejoinVersion++;
        _ = GetCurrentAssignmentUnderLock();
    }

    private ValueTask ApplyRejoinFaultAsync(KafkaFaultOperation operation, CancellationToken cancellationToken)
    {
        return _cluster.FaultPlan.ApplyAsync(new KafkaFaultScope(operation, groupId: _groupId), cancellationToken);
    }
}
