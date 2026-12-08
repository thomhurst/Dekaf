using System.Net;
using System.Net.Sockets;
using System.Text;
using Dekaf.Errors;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Integration.Security;

[Category("Authentication")]
[NotInParallel("AwsEnvironment")]
public sealed class AwsContainerCredentialsIntegrationTests
{
    [Test]
    public async Task FullUri_FetchesCredentialsFromLoopbackHttpServer()
    {
        DateTimeOffset expiration = DateTimeOffset.Parse("2099-01-01T00:00:00Z");

        await RunWithServerAsync(
            [CredentialsResponse("loopback", expiration)],
            async (provider, server, cancellationToken) =>
            {
                AwsCredentials credentials = await provider.GetCredentialsAsync(cancellationToken);
                string[] request = (await server)[0];

                await Assert.That(credentials.AccessKeyId).IsEqualTo("loopback-access");
                await Assert.That(credentials.SecretAccessKey).IsEqualTo("loopback-secret");
                await Assert.That(credentials.SessionToken).IsEqualTo("loopback-token");
                await Assert.That(credentials.Expiration).IsEqualTo(expiration);
                await Assert.That(request[0]).IsEqualTo("GET /credentials HTTP/1.1");
                await Assert.That(request).Contains("Authorization: container-token");
            });
    }

    [Test]
    public async Task RenewalFailure_KeepsValidCredentialsUntilServerRecovers()
    {
        // The first credentials are inside the five-minute refresh window, so every later call renews them.
        DateTimeOffset firstExpiration = DateTimeOffset.UtcNow.AddMinutes(4);

        await RunWithServerAsync(
            [
                CredentialsResponse("first", firstExpiration),
                HttpResponse("503 Service Unavailable", string.Empty),
                CredentialsResponse("renewed", DateTimeOffset.UtcNow.AddHours(1))
            ],
            async (provider, server, cancellationToken) =>
            {
                AwsCredentials first = await provider.GetCredentialsAsync(cancellationToken);
                AwsCredentials afterFailure = await provider.GetCredentialsAsync(cancellationToken);
                AwsCredentials renewed = await provider.GetCredentialsAsync(cancellationToken);
                string[][] requests = await server;

                await Assert.That(first.AccessKeyId).IsEqualTo("first-access");
                await Assert.That(afterFailure).IsSameReferenceAs(first);
                await Assert.That(renewed.AccessKeyId).IsEqualTo("renewed-access");
                await Assert.That(requests.Length).IsEqualTo(3);
            });
    }

    [Test]
    public async Task FirstLookupFailure_IsRetriableAndNextCallRecovers()
    {
        await RunWithServerAsync(
            [
                HttpResponse("503 Service Unavailable", string.Empty),
                CredentialsResponse("recovered", DateTimeOffset.UtcNow.AddHours(1))
            ],
            async (provider, server, cancellationToken) =>
            {
                AuthenticationException? exception = await Assert.That(
                    async () => await provider.GetCredentialsAsync(cancellationToken)).Throws<AuthenticationException>();
                AwsCredentials recovered = await provider.GetCredentialsAsync(cancellationToken);
                string[][] requests = await server;

                await Assert.That(exception!.IsRetriable).IsTrue();
                await Assert.That(exception.Message).Contains("container credentials");
                await Assert.That(recovered.AccessKeyId).IsEqualTo("recovered-access");
                await Assert.That(requests.Length).IsEqualTo(2);
            });
    }

    private static async Task RunWithServerAsync(
        string[] responses,
        Func<AwsMskIamDefaultCredentialsProvider, Task<string[][]>, CancellationToken, Task> test)
    {
        string[] names =
        [
            "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_ROLE_ARN",
            "AWS_WEB_IDENTITY_TOKEN_FILE", "AWS_PROFILE", "AWS_SHARED_CREDENTIALS_FILE", "AWS_CONFIG_FILE",
            "AWS_CONTAINER_CREDENTIALS_FULL_URI", "AWS_CONTAINER_CREDENTIALS_RELATIVE_URI",
            "AWS_CONTAINER_AUTHORIZATION_TOKEN", "AWS_CONTAINER_AUTHORIZATION_TOKEN_FILE", "AWS_EC2_METADATA_DISABLED"
        ];
        Dictionary<string, string?> snapshot = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Task<string[][]>? server = null;
        try
        {
            foreach (string name in names)
            {
                Environment.SetEnvironmentVariable(name, null);
            }

            Environment.SetEnvironmentVariable("AWS_PROFILE", "dekaf-test-missing-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("AWS_EC2_METADATA_DISABLED", "true");
            Environment.SetEnvironmentVariable("AWS_CONTAINER_AUTHORIZATION_TOKEN", "container-token");
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Environment.SetEnvironmentVariable("AWS_CONTAINER_CREDENTIALS_FULL_URI", $"http://127.0.0.1:{port}/credentials");
            server = ServeAsync(listener, responses, timeout.Token);

            await test(new AwsMskIamDefaultCredentialsProvider(), server, timeout.Token);
        }
        finally
        {
            try
            {
                await timeout.CancelAsync();
                listener.Stop();
                if (server is not null)
                {
                    try
                    {
                        await server;
                    }
                    catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                    {
                    }
                }
            }
            finally
            {
                foreach ((string name, string? value) in snapshot)
                {
                    Environment.SetEnvironmentVariable(name, value);
                }
            }
        }
    }

    private static async Task<string[][]> ServeAsync(
        TcpListener listener,
        string[] responses,
        CancellationToken cancellationToken)
    {
        var requests = new List<string[]>();
        foreach (string response in responses)
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken);
            await using NetworkStream stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var headers = new List<string>();
            while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
            {
                headers.Add(line);
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes(response), cancellationToken);
            requests.Add(headers.ToArray());
        }

        return requests.ToArray();
    }

    private static string CredentialsResponse(string prefix, DateTimeOffset expiration)
    {
        return HttpResponse("200 OK", $$"""
            {"AccessKeyId":"{{prefix}}-access","SecretAccessKey":"{{prefix}}-secret","Token":"{{prefix}}-token","Expiration":"{{expiration:O}}"}
            """);
    }

    private static string HttpResponse(string status, string content)
    {
        return $"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {Encoding.ASCII.GetByteCount(content)}\r\nConnection: close\r\n\r\n{content}";
    }
}
