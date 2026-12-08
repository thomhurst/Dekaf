namespace Dekaf.Internal;

/// <summary>
/// Implemented by Dekaf instances that participate in the global memory budget.
/// </summary>
internal interface IBudgetedInstance
{
    /// <summary>
    /// Called when the budget computes a new per-instance limit. Implementations
    /// must update their internal limit atomically.
    /// </summary>
    void OnBudgetChanged(ulong newLimit);
}

/// <summary>
/// Process-wide memory budget shared by the producers and consumers that are created without a
/// root <see cref="KafkaClient"/>.
/// Defaults to 40% of available system memory (respects container cgroup limits).
/// <para>
/// Producers and consumers created from a root client (<c>Kafka.Connect</c>) do not use this budget.
/// Each root client has its own, which also defaults to 40% of available system memory. Set it with
/// <see cref="KafkaClientBuilder.WithMemoryBudget"/> on each root client.
/// </para>
/// <para>
/// Although this type lives in the <c>Dekaf.Internal</c> namespace, the
/// <see cref="SetBudget(ulong)"/>, <see cref="SetBudget(double)"/>,
/// <see cref="TotalBudget"/>, and <see cref="OnBookkeepingError"/> members are
/// stable public API intended for application-level capacity planning.
/// </para>
/// </summary>
public static class DekafMemoryBudget
{
    private const double DefaultPercentOfAvailable = 0.40;
    private const double ProducerShareWhenBoth = 0.75;
    private const double ConsumerShareWhenBoth = 0.25;
    private const ulong ProducerFloorBytes = 32UL * 1024 * 1024;
    private const ulong ConsumerFloorBytes = 16UL * 1024 * 1024;

    // Amplification factor between auto-tuned BufferMemory and actual resident producer memory.
    // BufferMemory only counts records pending in the RecordAccumulator. Each 1 byte of buffered
    // record data transitively retains several bytes of live memory that are NOT counted toward
    // BufferMemory: pooled key/value byte arrays in ProducerDataPool, serialized record-batch
    // buffers waiting on ArrayPool retention, PendingResponse entries between TCP write and
    // broker ack (BrokerSender releases the BufferMemory reservation on TCP write, not on ack
    // — see BrokerSender.SendBatchesAsync), and pipeline writer/reader segments per connection.
    // Empirically the amplification is ~4-6x under sustained high throughput.
    //
    // The public contract of DekafMemoryBudget is "40% of available system memory" — that is a
    // target for *total* resident dekaf footprint, not just BufferMemory. To keep the total
    // footprint close to the budget we divide each producer's share by this factor before
    // assigning it to BufferMemory. Chosen at the top of the observed amplification range so
    // worst-case workloads undershoot the target rather than OOMing the host.
    //
    // Consumers have no equivalent divisor: fetch responses are placed directly into the
    // bounded consumer queue (accounted for under QueuedMaxBytes), with no pooled-buffer
    // indirection, no PendingResponse retention, and no ArrayPool amplification between
    // the network and the user-visible queue.
    internal const int ProducerOverheadDivisor = 6;
    // 320 MiB total: preserves the pre-budget-feature 256 MiB producer default
    // with headroom for a co-located consumer when GC memory info is unavailable.
    private const ulong FallbackBudgetBytes = 320UL * 1024 * 1024;

    private static readonly object s_lock = new();
    private static readonly MemoryBudgetDispatcher s_dispatcher = new();
    private static ulong? s_explicitBudget;
    private static double s_percentOfAvailable = DefaultPercentOfAvailable;
    private static ulong s_explicitlyReserved;

    private static readonly List<IBudgetedInstance> s_producers = new();
    private static readonly List<IBudgetedInstance> s_consumers = new();

    internal static IDekafMemoryBudget Global
    {
        get;
    } = new GlobalDekafMemoryBudget();

    /// <summary>
    /// The total memory budget in bytes shared by all producers and consumers in the process that are
    /// created without a root <see cref="KafkaClient"/>.
    /// <para>
    /// Note: per-instance floors (<c>ProducerFloorBytes</c>, <c>ConsumerFloorBytes</c>)
    /// guarantee each instance a minimum allocation even when the budget is small.
    /// With many instances and a tight budget, the sum of per-instance limits can exceed
    /// <see cref="TotalBudget"/>; the budget is a soft ceiling, not a hard cap.
    /// </para>
    /// <para>
    /// Note: producers receive only a fraction of their per-instance share as
    /// <c>BufferMemory</c> (the remainder covers pooled buffers, in-flight batches, and pipeline
    /// segments that are not tracked by the accumulator). See <c>ProducerOptions.BufferMemory</c>.
    /// </para>
    /// </summary>
    public static ulong TotalBudget
    {
        get
        {
            lock (s_lock)
            {
                return ComputeTotalBudgetUnlocked();
            }
        }
    }

    /// <summary>
    /// Diagnostics hook invoked when budget bookkeeping throws during disposal.
    /// Bookkeeping failures are swallowed so that disposal cannot fail, but callers
    /// wiring a logger here can observe otherwise-silent regressions. Invoked on the
    /// thread performing bookkeeping or dispatching budget updates; handlers must not throw.
    /// </summary>
    public static Action<Exception>? OnBookkeepingError
    {
        get; set;
    }

    /// <summary>
    /// Override the budget with an explicit byte count. Call it before building clients, so that they
    /// start with the intended limits; a later call changes the limits of existing auto-tuned clients.
    /// </summary>
    /// <remarks>
    /// Does not affect clients created from a root <see cref="KafkaClient"/>. Use
    /// <see cref="KafkaClientBuilder.WithMemoryBudget"/> for those.
    /// </remarks>
    public static void SetBudget(ulong bytes)
    {
        ArgumentOutOfRangeException.ThrowIfZero(bytes);
        lock (s_lock)
        {
            s_explicitBudget = bytes;
            ScheduleRebalanceUnlocked();
        }

        s_dispatcher.Dispatch();
    }

    /// <summary>
    /// Override the budget as a fraction of available system memory, greater than 0.0 and at most 1.0.
    /// Call it before building clients, so that they start with the intended limits; a later call
    /// changes the limits of existing auto-tuned clients.
    /// </summary>
    /// <remarks>
    /// Does not affect clients created from a root <see cref="KafkaClient"/>. Use
    /// <see cref="KafkaClientBuilder.WithMemoryBudget"/> for those.
    /// </remarks>
    public static void SetBudget(double percentOfAvailable)
    {
        if (percentOfAvailable is not (> 0.0 and <= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(percentOfAvailable),
                "Must be in the range (0.0, 1.0].");
        }

        lock (s_lock)
        {
            s_explicitBudget = null;
            s_percentOfAvailable = percentOfAvailable;
            ScheduleRebalanceUnlocked();
        }

        s_dispatcher.Dispatch();
    }

    internal static void RegisterProducer(IBudgetedInstance instance)
    {
        lock (s_lock)
        {
            s_producers.Add(instance);
            ScheduleRebalanceUnlocked();
        }

        s_dispatcher.Dispatch();
    }

    internal static void UnregisterProducer(IBudgetedInstance instance)
    {
        try
        {
            lock (s_lock)
            {
                if (!s_producers.Remove(instance))
                {
                    return;
                }

                ScheduleRebalanceUnlocked();
            }

            s_dispatcher.Dispatch();
        }
        catch (Exception ex)
        {
            // Budget bookkeeping must never break disposal. Route through the
            // diagnostics hook so callers can still observe unexpected regressions.
            try
            {
                OnBookkeepingError?.Invoke(ex);
            }
            catch { /* handler must not throw */ }
        }
    }

    internal static void RegisterConsumer(IBudgetedInstance instance)
    {
        lock (s_lock)
        {
            s_consumers.Add(instance);
            ScheduleRebalanceUnlocked();
        }

        s_dispatcher.Dispatch();
    }

    internal static void UnregisterConsumer(IBudgetedInstance instance)
    {
        try
        {
            lock (s_lock)
            {
                if (!s_consumers.Remove(instance))
                {
                    return;
                }

                ScheduleRebalanceUnlocked();
            }

            s_dispatcher.Dispatch();
        }
        catch (Exception ex)
        {
            // Budget bookkeeping must never break disposal. Route through the
            // diagnostics hook so callers can still observe unexpected regressions.
            try
            {
                OnBookkeepingError?.Invoke(ex);
            }
            catch { /* handler must not throw */ }
        }
    }

    /// <summary>
    /// Reserve a fixed byte count against the budget for a manually-configured
    /// instance. This memory is removed from the auto-budget pool.
    /// </summary>
    internal static void ReserveExplicit(ulong bytes)
    {
        lock (s_lock)
        {
            s_explicitlyReserved += bytes;
            ScheduleRebalanceUnlocked();
        }

        s_dispatcher.Dispatch();
    }

    internal static void ReleaseExplicit(ulong bytes)
    {
        try
        {
            lock (s_lock)
            {
                s_explicitlyReserved = s_explicitlyReserved >= bytes
                    ? s_explicitlyReserved - bytes
                    : 0;
                ScheduleRebalanceUnlocked();
            }

            s_dispatcher.Dispatch();
        }
        catch (Exception ex)
        {
            // Budget bookkeeping must never break disposal. Route through the
            // diagnostics hook so callers can still observe unexpected regressions.
            try
            {
                OnBookkeepingError?.Invoke(ex);
            }
            catch { /* handler must not throw */ }
        }
    }

    /// <summary>
    /// Test hook: reset budget state to defaults.
    /// </summary>
    internal static void ResetForTesting()
    {
        lock (s_lock)
        {
            s_explicitBudget = null;
            s_percentOfAvailable = DefaultPercentOfAvailable;
            s_explicitlyReserved = 0;
            s_producers.Clear();
            s_consumers.Clear();
            OnBookkeepingError = null;
        }
    }

    private static ulong ComputeTotalBudgetUnlocked()
    {
        if (s_explicitBudget.HasValue)
        {
            return s_explicitBudget.Value;
        }

        ulong available = (ulong)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (available == 0)
        {
            return FallbackBudgetBytes;
        }

        return (ulong)(available * s_percentOfAvailable);
    }

    private static ulong AutoBudgetUnlocked()
    {
        ulong total = ComputeTotalBudgetUnlocked();
        return total > s_explicitlyReserved ? total - s_explicitlyReserved : 0;
    }

    /// <summary>
    /// Computes the limit a newly-registered producer would receive.
    /// Used by builders to seed the initial RecordAccumulator buffer size before
    /// the producer is constructed and registered.
    /// </summary>
    internal static ulong PreviewProducerLimit()
    {
        lock (s_lock)
        {
            int producerCount = s_producers.Count + 1;
            ulong auto = AutoBudgetUnlocked();
            ulong share = s_consumers.Count == 0 ? auto : (ulong)(auto * ProducerShareWhenBoth);
            ulong perInstance = share / (ulong)producerCount / (ulong)ProducerOverheadDivisor;
            return Math.Max(perInstance, ProducerFloorBytes);
        }
    }

    /// <summary>
    /// Computes the limit a newly-registered consumer would receive.
    /// </summary>
    internal static ulong PreviewConsumerLimit()
    {
        lock (s_lock)
        {
            int consumerCount = s_consumers.Count + 1;
            ulong auto = AutoBudgetUnlocked();
            ulong share = s_producers.Count == 0 ? auto : (ulong)(auto * ConsumerShareWhenBoth);
            return Math.Max(share / (ulong)consumerCount, ConsumerFloorBytes);
        }
    }

    private static ulong ComputePerProducerLimitUnlocked()
    {
        if (s_producers.Count == 0)
        {
            return 0;
        }

        ulong auto = AutoBudgetUnlocked();
        ulong share = s_consumers.Count == 0 ? auto : (ulong)(auto * ProducerShareWhenBoth);
        ulong perInstance = share / (ulong)s_producers.Count / (ulong)ProducerOverheadDivisor;
        return Math.Max(perInstance, ProducerFloorBytes);
    }

    private static ulong ComputePerConsumerLimitUnlocked()
    {
        if (s_consumers.Count == 0)
        {
            return 0;
        }

        ulong auto = AutoBudgetUnlocked();
        ulong share = s_producers.Count == 0 ? auto : (ulong)(auto * ConsumerShareWhenBoth);
        ulong perInstance = share / (ulong)s_consumers.Count;
        return Math.Max(perInstance, ConsumerFloorBytes);
    }

    private static void ScheduleRebalanceUnlocked()
    {
        // Publish while holding the budget lock so snapshot order matches state changes.
        s_dispatcher.Schedule(
            s_producers.ToArray(),
            s_consumers.ToArray(),
            ComputePerProducerLimitUnlocked(),
            ComputePerConsumerLimitUnlocked());
    }

    private sealed class GlobalDekafMemoryBudget : IDekafMemoryBudget
    {
        public ulong PreviewProducerLimit()
        {
            return DekafMemoryBudget.PreviewProducerLimit();
        }

        public ulong PreviewConsumerLimit()
        {
            return DekafMemoryBudget.PreviewConsumerLimit();
        }

        public void RegisterProducer(IBudgetedInstance instance)
        {
            DekafMemoryBudget.RegisterProducer(instance);
        }

        public void UnregisterProducer(IBudgetedInstance instance)
        {
            DekafMemoryBudget.UnregisterProducer(instance);
        }

        public void RegisterConsumer(IBudgetedInstance instance)
        {
            DekafMemoryBudget.RegisterConsumer(instance);
        }

        public void UnregisterConsumer(IBudgetedInstance instance)
        {
            DekafMemoryBudget.UnregisterConsumer(instance);
        }

        public void ReserveExplicit(ulong bytes)
        {
            DekafMemoryBudget.ReserveExplicit(bytes);
        }

        public void ReleaseExplicit(ulong bytes)
        {
            DekafMemoryBudget.ReleaseExplicit(bytes);
        }
    }
}
