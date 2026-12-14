using System.Net;
using Amazon.DynamoDBv2;
using Amazon.Runtime;
using Dekaf.Outbox.DynamoDB;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using TUnit.Core.Interfaces;

namespace Dekaf.Tests.Integration;

/// <summary>
/// DynamoDB Local, shared across the test session. It evaluates the real condition, update
/// and key expressions, which no hand-written fake can vouch for. Every test gets its own
/// table, so tests stay independent on the shared instance.
/// </summary>
public sealed class DynamoDbLocalContainer : IAsyncInitializer, IAsyncDisposable
{
    internal const string Image =
        "amazon/dynamodb-local:3.3.1@sha256:ff89bd48ff32cd8d9be5fee8873b65b8854dc408f1afe881be6eb00247bc0dab";

    /// <summary>
    /// How long a pooled connection to DynamoDB Local may sit idle before the client drops it.
    /// The server (Jetty) closes a connection after 30 seconds idle, and the default pool keeps
    /// one for a minute. A request sent on a pooled connection just as the server closes it ends
    /// before any response, and a write in that state cannot be retried. Dropping connections
    /// well before the server does removes that race.
    /// </summary>
    internal static readonly TimeSpan PooledConnectionIdleTimeout = TimeSpan.FromSeconds(5);

    private const ushort Port = 8000;

    private IContainer? _container;

    public string ServiceUrl
    {
        get; private set;
    } = string.Empty;

    public async Task InitializeAsync()
    {
        await ContainerStartupRetry.RunAsync(
            StartAttemptAsync,
            DisposeAttemptAsync,
            IsTransientStartFailure).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await DisposeAttemptAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A client that never retries service errors: a refused conditional write must be seen
    /// once, and a throttled local instance is a test failure, not something to mask.
    /// Only read transport failures before a response arrives can be retried. Writes may
    /// already be applied when the connection fails, so they are never replayed.
    /// </summary>
    public AmazonDynamoDBClient CreateClient()
    {
        return new OutboxDynamoDbLocalClient(Credentials, CreateConfig(ServiceUrl));
    }

    /// <summary>A client like <see cref="CreateClient()"/>, with every request passing
    /// <paramref name="beforeCall"/> first.</summary>
    internal AmazonDynamoDBClient CreateClient(
        Func<AmazonWebServiceRequest, ValueTask<OutboxDynamoDbFault>> beforeCall)
    {
        return OutboxDynamoDbCallInterceptor.CreateClient(Credentials, CreateConfig(ServiceUrl), beforeCall);
    }

    private static BasicAWSCredentials Credentials => new("dekaf", "dekaf");

    internal static AmazonDynamoDBConfig CreateConfig(string serviceUrl)
    {
        return new()
        {
            ServiceURL = serviceUrl,
            AuthenticationRegion = "us-east-1",
            MaxErrorRetry = 0,
            HttpClientFactory = LocalHttpClientFactory.Instance
        };
    }

    /// <summary>Creates a fresh table and returns the options addressing it.</summary>
    public static async Task<DynamoDbOutboxOptions> CreateTableAsync(
        IAmazonDynamoDB client, int bucketCount = 8, CancellationToken cancellationToken = default)
    {
        var options = new DynamoDbOutboxOptions
        {
            TableName = $"outbox-{Guid.NewGuid():N}",
            BucketCount = bucketCount
        };
        await DynamoDbOutboxTable.CreateIfNotExistsAsync(client, options, cancellationToken).ConfigureAwait(false);
        return options;
    }

    internal static IWaitForContainerOS CreateReadinessStrategy()
    {
        // The endpoint answers an unsigned GET with 400 once it serves requests.
        return Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(
            request => request.ForPort(Port).ForPath("/").ForStatusCode(HttpStatusCode.BadRequest),
            strategy => strategy.WithTimeout(TimeSpan.FromSeconds(60)));
    }

    internal static bool IsTransientStartFailure(Exception exception)
    {
        return exception is TimeoutException || ContainerStartupRetry.IsKnownTransient(exception);
    }

    private async Task StartAttemptAsync()
    {
        _container = new ContainerBuilder(Image)
            // In memory: no state survives the session, and nothing touches the image's disk.
            .WithCommand("-jar", "DynamoDBLocal.jar", "-inMemory", "-sharedDb")
            .WithPortBinding(Port, true)
            .WithWaitStrategy(CreateReadinessStrategy())
            .Build();
        await _container.StartAsync().ConfigureAwait(false);
        ServiceUrl = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}";
    }

    /// <summary>One connection pool for every DynamoDB Local client, as the SDK's own cache
    /// would share it, but with <see cref="PooledConnectionIdleTimeout"/>.</summary>
    private sealed class LocalHttpClientFactory : HttpClientFactory
    {
        public static readonly LocalHttpClientFactory Instance = new();

        private static readonly HttpClient s_client = new(new SocketsHttpHandler
        {
            PooledConnectionIdleTimeout = PooledConnectionIdleTimeout,
            AllowAutoRedirect = false,
            UseCookies = false
        });

        public override HttpClient CreateHttpClient(IClientConfig clientConfig)
        {
            return s_client;
        }

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig)
        {
            return false;
        }

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig)
        {
            return false;
        }
    }

    private async ValueTask DisposeAttemptAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
            _container = null;
        }
    }
}
