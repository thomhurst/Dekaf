using System.Net;
using Docker.DotNet;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using TUnit.Assertions.Enums;

namespace Dekaf.Tests.Integration;

[Category("Retry")]
public sealed class ContainerStartupRetryTests
{
    [Test]
    public async Task DynamoDbLocal_HttpReadinessIsBounded()
    {
        WaitStrategy readiness = DynamoDbLocalContainer.CreateReadinessStrategy().Build().Last();

        await Assert.That(readiness.Timeout).IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task DynamoDbLocal_StartupTimeout_CleansUpBeforeRetry()
    {
        var events = new List<string>();

        await ContainerStartupRetry.RunAsync(
            () =>
            {
                events.Add("start");
                return events.Count == 1 ? Task.FromException(new TimeoutException()) : Task.CompletedTask;
            },
            () =>
            {
                events.Add("cleanup");
                return ValueTask.CompletedTask;
            },
            DynamoDbLocalContainer.IsTransientStartFailure,
            NoDelayAsync);

        await Assert.That(events).IsEquivalentTo(["start", "cleanup", "start"], CollectionOrdering.Matching);
    }

    [Test]
    public async Task RunAsync_CleanupFails_StopsBeforeReplacingRejectedContainer()
    {
        int attempts = 0;
        var timeout = new TimeoutException();

        Func<Task> action = () => ContainerStartupRetry.RunAsync(
            () =>
            {
                attempts++;
                return Task.FromException(timeout);
            },
            () => ValueTask.FromException(new InvalidOperationException("Cleanup failed")),
            DynamoDbLocalContainer.IsTransientStartFailure,
            NoDelayAsync);

        await Assert.That(action).Throws<TimeoutException>();
        await Assert.That(attempts).IsEqualTo(1);
    }

    [Test]
    [Arguments("Bind for 0.0.0.0:32769 failed: port is already allocated")]
    [Arguments("failed to bind host port 0.0.0.0:58162/tcp: address already in use")]
    [Arguments("ports are not available: listen tcp 0.0.0.0:51600: bind: Only one usage of each socket address is normally permitted")]
    public async Task RunAsync_PortBindingCollision_UsesFreshAttempt(string message)
    {
        int attempts = 0;
        int cleanups = 0;

        await ContainerStartupRetry.RunAsync(
            () => ++attempts == 1
                ? Task.FromException(new DockerApiException(
                    HttpStatusCode.InternalServerError,
                    message))
                : Task.CompletedTask,
            () =>
            {
                cleanups++;
                return ValueTask.CompletedTask;
            },
            ContainerStartupRetry.IsPortBindingCollision,
            NoDelayAsync);

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(cleanups).IsEqualTo(1);
    }

    [Test]
    public async Task RunAsync_KafkaStartupScriptBusy_UsesFreshAttempt()
    {
        int attempts = 0;
        int cleanups = 0;

        await ContainerStartupRetry.RunAsync(
            () => ++attempts == 1
                ? Task.FromException(new ContainerNotRunningException(
                    "container-id",
                    string.Empty,
                    "/bin/sh: /testcontainers.sh: Text file busy",
                    126,
                    new InvalidOperationException("container exited")))
                : Task.CompletedTask,
            () =>
            {
                cleanups++;
                return ValueTask.CompletedTask;
            },
            ContainerStartupRetry.IsKafkaStartupScriptBusy,
            NoDelayAsync);

        await Assert.That(attempts).IsEqualTo(2);
        await Assert.That(cleanups).IsEqualTo(1);
    }

    [Test]
    public async Task RunAsync_RegistryUnavailable_RetriesWithBackoff()
    {
        int attempts = 0;
        var delays = new List<TimeSpan>();

        await ContainerStartupRetry.RunAsync(
            () => ++attempts < 3
                ? Task.FromException(new DockerApiException(
                    HttpStatusCode.BadGateway,
                    "Head \"https://registry-1.docker.io/v2/apache/kafka/manifests/4.3.1\": received unexpected HTTP status: 502 Bad Gateway"))
                : Task.CompletedTask,
            () => ValueTask.CompletedTask,
            ContainerStartupRetry.IsRegistryUnavailable,
            delay =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(delays).IsEquivalentTo([
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(15)
        ]);
    }

    [Test]
    [Arguments("{\"message\":\"Get \\\"https://mcr.microsoft.com/v2/\\\": context deadline exceeded\"}")]
    [Arguments("Get \"https://registry-1.docker.io/v2/\": net/http: request canceled while waiting for connection (Client.Timeout exceeded while awaiting headers)")]
    [Arguments("Get \"https://registry-1.docker.io/v2/\": net/http: TLS handshake timeout")]
    [Arguments("Get \"https://registry-1.docker.io/v2/\": dial tcp 1.2.3.4:443: i/o timeout")]
    public async Task IsRegistryUnavailable_RegistryTimeout_ReturnsTrue(string message)
    {
        var exception = new DockerApiException(HttpStatusCode.InternalServerError, message);

        await Assert.That(ContainerStartupRetry.IsRegistryUnavailable(exception)).IsTrue();
    }

    [Test]
    [Arguments("Get \"https://registry-1.docker.io/v2/\": x509: certificate signed by unknown authority")]
    [Arguments("dial unix /var/run/docker.sock: context deadline exceeded")]
    public async Task IsRegistryUnavailable_ServerErrorWithoutRegistryTimeout_ReturnsFalse(string message)
    {
        var exception = new DockerApiException(HttpStatusCode.InternalServerError, message);

        await Assert.That(ContainerStartupRetry.IsRegistryUnavailable(exception)).IsFalse();
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound)]
    [Arguments(HttpStatusCode.InternalServerError)]
    public async Task IsRegistryUnavailable_NonTransientFailure_ReturnsFalse(
        HttpStatusCode statusCode)
    {
        string message = statusCode == HttpStatusCode.NotFound
            ? "Head \"https://registry-1.docker.io/v2/apache/kafka/manifests/missing\": received unexpected HTTP status: 404 Not Found"
            : "Docker daemon returned an unrelated 500 error";

        var exception = new DockerApiException(statusCode, message);

        await Assert.That(ContainerStartupRetry.IsRegistryUnavailable(exception)).IsFalse();
    }

    [Test]
    public async Task RunAsync_NonTransientDockerFailure_DoesNotRetry()
    {
        int attempts = 0;
        int cleanups = 0;

        Func<Task> action = async () => await ContainerStartupRetry.RunAsync(
            () =>
            {
                attempts++;
                return Task.FromException(new DockerApiException(
                    HttpStatusCode.InternalServerError,
                    "broker configuration is invalid"));
            },
            () =>
            {
                cleanups++;
                return ValueTask.CompletedTask;
            },
            ContainerStartupRetry.IsPortBindingCollision,
            NoDelayAsync);

        await Assert.That(action).Throws<DockerApiException>();
        await Assert.That(attempts).IsEqualTo(1);
        await Assert.That(cleanups).IsEqualTo(1);
    }

    [Test]
    public async Task RunAsync_RepeatedTransientFailure_StopsAfterThreeAttempts()
    {
        int attempts = 0;
        int cleanups = 0;

        Func<Task> action = async () => await ContainerStartupRetry.RunAsync(
            () =>
            {
                attempts++;
                return Task.FromException(new DockerApiException(
                    HttpStatusCode.InternalServerError,
                    "Bind failed: port is already allocated"));
            },
            () =>
            {
                cleanups++;
                return ValueTask.CompletedTask;
            },
            ContainerStartupRetry.IsPortBindingCollision,
            NoDelayAsync);

        await Assert.That(action).Throws<DockerApiException>();
        await Assert.That(attempts).IsEqualTo(3);
        await Assert.That(cleanups).IsEqualTo(3);
    }

    [Test]
    public async Task KafkaStartupCommand_OverwritesTestcontainersDefault()
    {
        string[] effectiveCommand = KafkaTestContainer.StartupCommandOverride
            .Compose(["while [ ! -f /testcontainers.sh ]; do sleep 0.1; done; /testcontainers.sh"])
            .ToArray();

        await Assert.That(effectiveCommand).IsEquivalentTo([KafkaTestContainer.StartupCommand]);
        await Assert.That(KafkaTestContainer.StartupCommand).Contains("wc -c");
        await Assert.That(KafkaTestContainer.StartupCommand).Contains("exec /bin/sh /testcontainers.sh");
    }

    private static Task NoDelayAsync(TimeSpan _)
    {
        return Task.CompletedTask;
    }
}
