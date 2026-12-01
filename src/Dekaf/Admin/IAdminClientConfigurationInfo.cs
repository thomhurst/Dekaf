namespace Dekaf.Admin;

/// <summary>
/// Optional capability exposing the non-secret settings an admin client was built with.
/// </summary>
/// <remarks>
/// <see cref="AdminClient"/> implements this interface. Use it to check an admin client built by
/// someone else's builder callbacks, for example <c>admin is IAdminClientConfigurationInfo info</c>.
/// Credentials and authentication settings are deliberately not exposed.
/// </remarks>
public interface IAdminClientConfigurationInfo
{
    /// <summary>Gets the bootstrap brokers the client connects through; empty when it uses bootstrap controllers.</summary>
    IReadOnlyList<string> BootstrapServers
    {
        get;
    }

    /// <summary>Gets the bootstrap controllers the client connects through; empty when it uses bootstrap brokers.</summary>
    IReadOnlyList<string> BootstrapControllers
    {
        get;
    }

    /// <summary>Gets the client id sent to brokers.</summary>
    string? ClientId
    {
        get;
    }

    /// <summary>
    /// Gets whether topic metadata lookups that do not state their own preference may ask the broker
    /// to auto-create missing topics.
    /// </summary>
    bool AllowAutoTopicCreation
    {
        get;
    }
}
