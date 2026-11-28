using System.Collections.Frozen;

namespace Dekaf.Serialization.Routing;

internal sealed class FrozenRouteTable<TKey, TRoute>(IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
    where TRoute : class
{
    private readonly object _gate = new();
    private readonly Dictionary<TKey, TRoute> _registrations = new(comparer);
    private FrozenDictionary<TKey, TRoute>? _routes;
    private TRoute? _fallback;
    private bool _producesRecordHeaders;
    private bool _requiresDeserializerPreparation;
    private bool _requiresSerializerPreparation;

    internal bool IsFrozen => Volatile.Read(ref _routes) is not null;
    internal bool ProducesRecordHeaders => Volatile.Read(ref _producesRecordHeaders);
    internal bool RequiresDeserializerPreparation =>
        Volatile.Read(ref _requiresDeserializerPreparation);

    // Conservatively true until Freeze() settles it, so a router nested before its own
    // registrations finish is never reported as preparation-free.
    internal bool RequiresSerializerPreparation =>
        Volatile.Read(ref _routes) is null || Volatile.Read(ref _requiresSerializerPreparation);

    internal void Register(TKey key, TRoute route)
    {
        lock (_gate)
        {
            if (_routes is not null)
            {
                throw new InvalidOperationException("Routes cannot be changed after Freeze().");
            }

            if (!_registrations.TryAdd(key, route))
            {
                throw new InvalidOperationException("A route is already registered for the supplied key.");
            }

            if (route is IRecordHeaderSerializer { ProducesRecordHeaders: true })
            {
                Volatile.Write(ref _producesRecordHeaders, true);
            }

            if (route is IAsyncDeserializerPreparationRequirement { RequiresPreparation: true })
            {
                Volatile.Write(ref _requiresDeserializerPreparation, true);
            }
        }
    }

    internal void SetFallback(TRoute route)
    {
        lock (_gate)
        {
            if (_routes is not null)
            {
                throw new InvalidOperationException("Routes cannot be changed after Freeze().");
            }

            _fallback = route;
            if (route is IRecordHeaderSerializer { ProducesRecordHeaders: true })
            {
                Volatile.Write(ref _producesRecordHeaders, true);
            }

            if (route is IAsyncDeserializerPreparationRequirement { RequiresPreparation: true })
            {
                Volatile.Write(ref _requiresDeserializerPreparation, true);
            }
        }
    }

    internal void Freeze()
    {
        lock (_gate)
        {
            if (_routes is null)
            {
                bool producesRecordHeaders =
                    _fallback is IRecordHeaderSerializer { ProducesRecordHeaders: true };
                if (!producesRecordHeaders)
                {
                    foreach (TRoute route in _registrations.Values)
                    {
                        if (route is IRecordHeaderSerializer { ProducesRecordHeaders: true })
                        {
                            producesRecordHeaders = true;
                            break;
                        }
                    }
                }

                Volatile.Write(ref _producesRecordHeaders, producesRecordHeaders);
                bool requiresDeserializerPreparation =
                    _fallback is IAsyncDeserializerPreparationRequirement { RequiresPreparation: true };
                if (!requiresDeserializerPreparation)
                {
                    foreach (TRoute route in _registrations.Values)
                    {
                        if (route is IAsyncDeserializerPreparationRequirement { RequiresPreparation: true })
                        {
                            requiresDeserializerPreparation = true;
                            break;
                        }
                    }
                }

                Volatile.Write(
                    ref _requiresDeserializerPreparation,
                    requiresDeserializerPreparation);
                bool requiresSerializerPreparation =
                    _fallback is ISerializerPreparationRequirement { RequiresPreparation: true };
                if (!requiresSerializerPreparation)
                {
                    foreach (TRoute route in _registrations.Values)
                    {
                        if (route is ISerializerPreparationRequirement { RequiresPreparation: true })
                        {
                            requiresSerializerPreparation = true;
                            break;
                        }
                    }
                }

                Volatile.Write(ref _requiresSerializerPreparation, requiresSerializerPreparation);
                Volatile.Write(
                    ref _routes,
                    _registrations.ToFrozenDictionary(comparer: _registrations.Comparer));
            }
        }
    }

    internal bool TryGetRoute(TKey key, out TRoute route)
    {
        FrozenDictionary<TKey, TRoute> routes = Volatile.Read(ref _routes)
            ?? throw new InvalidOperationException("Freeze() must be called before routing data.");
        if (routes.TryGetValue(key, out route!))
        {
            return true;
        }

        route = _fallback!;
        return route is not null;
    }

    internal void CollectHeaderNames(List<string> names)
    {
        lock (_gate)
        {
            if (_fallback is IRecordHeaderRoutingProvider fallbackProvider)
            {
                fallbackProvider.CollectHeaderNames(names);
            }

            foreach (TRoute route in _registrations.Values)
            {
                if (route is IRecordHeaderRoutingProvider provider)
                {
                    provider.CollectHeaderNames(names);
                }
            }
        }
    }
}
