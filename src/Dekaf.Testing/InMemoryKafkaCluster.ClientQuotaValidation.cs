using System.Net;
using Dekaf.Admin;
using Dekaf.Errors;
using Dekaf.Protocol;

namespace Dekaf.Testing;

public sealed partial class InMemoryKafkaCluster
{
    // Kafka ignores fractions up to this size in a quota that must be a whole number.
    private const double MaxIgnoredQuotaFraction = 1e-6;

    private static void ValidateClientQuotaFilter(ClientQuotaFilter filter)
    {
        var types = new HashSet<ClientQuotaEntityType>();
        foreach (ClientQuotaFilterComponent component in filter.Components)
        {
            if (!types.Add(component.EntityType))
            {
                throw new KafkaException(
                    ErrorCode.InvalidRequest,
                    $"DescribeClientQuotas failed: Entity type {component.EntityType} cannot appear more than once in the filter.");
            }
        }

        if (types.Contains(ClientQuotaEntityType.Ip) && types.Count > 1)
        {
            throw new KafkaException(
                ErrorCode.InvalidRequest,
                "DescribeClientQuotas failed: An IP filter component cannot be combined with a user or client ID component.");
        }
    }

    /// <summary>
    /// Copies the component list. Kafka uses the last component of a type that the entity repeats.
    /// </summary>
    private static ClientQuotaEntity NormalizeClientQuotaEntity(ClientQuotaEntity entity)
    {
        return new()
        {
            Components = entity.Components
                .GroupBy(static component => component.EntityType)
                .Select(static components => components.Last())
                .ToArray()
        };
    }

    private static string? GetClientQuotaAlterationError(
        ClientQuotaEntity entity,
        IReadOnlyList<ClientQuotaOperation> operations)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (ClientQuotaOperation operation in operations)
        {
            if (!keys.Add(operation.Key))
            {
                return $"Duplicate quota key {operation.Key}.";
            }
        }

        if (GetClientQuotaEntityError(entity) is { } entityError)
        {
            return entityError;
        }

        bool isIp = entity.Components[0].EntityType == ClientQuotaEntityType.Ip;
        foreach (ClientQuotaOperation operation in operations)
        {
            // Kafka accepts the removal of any key, including unknown ones.
            if (!operation.Remove && GetClientQuotaValueError(isIp, operation.Key, operation.Value) is { } valueError)
            {
                return valueError;
            }
        }

        return null;
    }

    private static string? GetClientQuotaEntityError(ClientQuotaEntity entity)
    {
        foreach (ClientQuotaEntityComponent component in entity.Components)
        {
            if (component.Name is { Length: 0 })
            {
                return $"Empty {component.EntityType} name is not supported.";
            }
        }

        ClientQuotaEntityComponent? ip = entity.Components.FirstOrDefault(
            static component => component.EntityType == ClientQuotaEntityType.Ip);
        if (ip is null)
        {
            return null;
        }

        if (entity.Components.Count > 1)
        {
            return "Invalid quota entity combination. An IP entity cannot be combined with a user or client ID.";
        }

        return ip.Name is null || IsIpAddressOrHostName(ip.Name)
            ? null
            : $"{ip.Name} is not a valid IP address or host name.";
    }

    /// <summary>
    /// Checks only the syntax. Kafka also resolves a host name, but a test must not depend on DNS.
    /// </summary>
    private static bool IsIpAddressOrHostName(string name)
    {
        return Uri.CheckHostName(name) switch
        {
            UriHostNameType.IPv4 or UriHostNameType.IPv6 => true,
            // A name whose last label is a number, such as 999.1.1.1, can only be an IP address.
            UriHostNameType.Dns => IPAddress.TryParse(name, out _)
                || !name[(name.LastIndexOf('.') + 1)..].All(char.IsAsciiDigit),
            _ => false
        };
    }

    private static string? GetClientQuotaValueError(bool isIp, string key, double value)
    {
        // Null when the quota can be any positive number, otherwise the limit of a whole number.
        double? maxWholeNumber;
        switch (key)
        {
            case "producer_byte_rate" or "consumer_byte_rate" when !isIp:
                maxWholeNumber = long.MaxValue;
                break;

            case "request_percentage" or "controller_mutation_rate" when !isIp:
                maxWholeNumber = null;
                break;

            case "connection_creation_rate" when isIp:
                maxWholeNumber = int.MaxValue;
                break;

            default:
                return $"Invalid configuration key {key}.";
        }

        if (!double.IsFinite(value))
        {
            return $"Quota {key} must be a finite number.";
        }

        if (value <= 0)
        {
            return $"Quota {key} must be greater than 0.";
        }

        if (maxWholeNumber is null)
        {
            return null;
        }

        if (value > maxWholeNumber)
        {
            return $"Proposed value for {key} is too large.";
        }

        return value % 1.0 > MaxIgnoredQuotaFraction ? $"{key} cannot be a fractional value." : null;
    }
}
