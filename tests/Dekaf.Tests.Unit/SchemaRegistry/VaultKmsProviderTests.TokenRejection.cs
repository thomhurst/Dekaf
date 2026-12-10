using System.Net;
using Dekaf.SchemaRegistry.Kms.Vault;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public partial class VaultKmsProviderTests
{
    private static readonly byte[] s_transitPlaintext = [1, 2, 3];
    private static readonly byte[] s_transitCiphertext = "vault:v1:wrapped"u8.ToArray();

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AppRole_RejectedTokenIsReplacedAndRequestSentAgain(bool encrypt)
    {
        var vault = new FakeVault(static (token, _) => token != "token-1");
        using var http = new HttpClient(vault);
        var client = new VaultTransitHttpClient(http, new VaultAppRoleTokenProvider(http, "role", "secret"));

        for (int call = 0; call < 5; call++)
        {
            byte[] result = encrypt
                ? await client.EncryptAsync(s_vaultAddress, "transit", "orders-kek", "finance", s_transitPlaintext)
                : await client.DecryptAsync(s_vaultAddress, "transit", "orders-kek", "finance", s_transitCiphertext);
            await Assert.That(result).IsEquivalentTo(encrypt ? s_transitCiphertext : s_transitPlaintext);
        }

        await Assert.That(vault.Logins).IsEqualTo(2);
        await Assert.That(vault.TransitRequests.Count).IsEqualTo(6);

        // The second request must repeat the first one exactly, apart from the token.
        TransitRequest rejected = vault.TransitRequests[0];
        await Assert.That(vault.TransitRequests[1]).IsEqualTo(rejected with
        {
            Token = "token-2"
        });
        await Assert.That(rejected.Namespace).IsEqualTo("finance");
    }

    [Test]
    public async Task AppRole_PermanentForbiddenAddsOneLoginAndOneRequestPerCall()
    {
        var vault = new FakeVault(static (_, _) => false);
        using var http = new HttpClient(vault);
        var client = new VaultTransitHttpClient(http, new VaultAppRoleTokenProvider(http, "role", "secret"));

        for (int call = 1; call <= 3; call++)
        {
            HttpRequestException? exception = await Assert.ThrowsAsync<HttpRequestException>(
                () => DecryptAsync(client));

            await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
            // Not ToString(): its stack trace has source paths, and a checkout path can contain "token-".
            await Assert.That(exception.Message).DoesNotContain("token-");
            await Assert.That(exception.InnerException).IsNull();
            await Assert.That(exception.ToString()).DoesNotContain(FakeVault.ErrorBody);
            await Assert.That(vault.Logins).IsEqualTo(call + 1);
            await Assert.That(vault.TransitRequests.Count).IsEqualTo(call * 2);
        }
    }

    [Test]
    public async Task AppRole_ConcurrentRejectionsShareOneLogin()
    {
        const int Callers = 16;
        var allSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int sent = 0;
        var vault = new FakeVault(static (token, _) => token != "token-1")
        {
            BeforeTransitResponse = async (token, cancellationToken) =>
            {
                // Hold every rejection until all callers have used the first token.
                if (token == "token-1")
                {
                    if (Interlocked.Increment(ref sent) == Callers)
                    {
                        allSent.SetResult();
                    }

                    await allSent.Task.WaitAsync(cancellationToken);
                }
            }
        };
        using var http = new HttpClient(vault);
        var client = new VaultTransitHttpClient(http, new VaultAppRoleTokenProvider(http, "role", "secret"));

        byte[][] results = await Task.WhenAll(Enumerable.Range(0, Callers).Select(_ => DecryptAsync(client)))
            .WaitAsync(TimeSpan.FromSeconds(30));

        foreach (byte[] result in results)
        {
            await Assert.That(result).IsEquivalentTo(s_transitPlaintext);
        }

        await Assert.That(vault.Logins).IsEqualTo(2);
        await Assert.That(vault.TransitRequests.Count).IsEqualTo(Callers * 2);
    }

    [Test]
    public async Task AppRole_LateRejectionOfOldTokenKeepsNewerToken()
    {
        var lateStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int oldTokenRequests = 0;
        var vault = new FakeVault(static (token, _) => token != "token-1")
        {
            BeforeTransitResponse = async (token, cancellationToken) =>
            {
                if (token == "token-1" && Interlocked.Increment(ref oldTokenRequests) == 1)
                {
                    lateStarted.SetResult();
                    await releaseLate.Task.WaitAsync(cancellationToken);
                }
            }
        };
        using var http = new HttpClient(vault);
        var client = new VaultTransitHttpClient(http, new VaultAppRoleTokenProvider(http, "role", "secret"));

        Task<byte[]> late = DecryptAsync(client);
        try
        {
            await lateStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _ = await DecryptAsync(client);
            await Assert.That(vault.Logins).IsEqualTo(2);
        }
        finally
        {
            releaseLate.TrySetResult();
        }

        await Assert.That(await late.WaitAsync(TimeSpan.FromSeconds(10))).IsEquivalentTo(s_transitPlaintext);
        _ = await DecryptAsync(client);

        await Assert.That(vault.Logins).IsEqualTo(2);
        await Assert.That(vault.TransitRequests[^1].Token).IsEqualTo("token-2");
    }

    [Test]
    public async Task AppRole_FailedLoginAfterPolicyRejectionKeepsTokenForOtherKeys()
    {
        // The policy denies one key, and the secret ID allows only one login.
        var vault = new FakeVault(static (_, path) => !path.EndsWith("/denied-kek", StringComparison.Ordinal))
        {
            MaximumLogins = 1
        };
        using var http = new HttpClient(vault);
        var client = new VaultTransitHttpClient(http, new VaultAppRoleTokenProvider(http, "role", "secret"));

        HttpRequestException? exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => DecryptAsync(client, "denied-kek"));
        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        await Assert.That(await DecryptAsync(client)).IsEquivalentTo(s_transitPlaintext);
        await Assert.That(vault.Logins).IsEqualTo(2);
    }

    [Test]
    public async Task AppRole_OtherFailureStatusDoesNotLogInAgain()
    {
        var vault = new FakeVault(static (_, _) => false) { RejectionStatus = HttpStatusCode.ServiceUnavailable };
        using var http = new HttpClient(vault);
        var client = new VaultTransitHttpClient(http, new VaultAppRoleTokenProvider(http, "role", "secret"));

        await Assert.ThrowsAsync<HttpRequestException>(() => DecryptAsync(client));

        await Assert.That(vault.Logins).IsEqualTo(1);
        await Assert.That(vault.TransitRequests.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FixedOrCustomTokenProvider_ForbiddenIsNotRetried(bool custom)
    {
        var vault = new FakeVault(static (_, _) => false);
        using var http = new HttpClient(vault);
        var customProvider = new CountingTokenProvider();
        IVaultTokenProvider tokenProvider = custom ? customProvider : new VaultStaticTokenProvider("fixed-token");
        var client = new VaultTransitHttpClient(http, tokenProvider);

        HttpRequestException? exception = await Assert.ThrowsAsync<HttpRequestException>(() => DecryptAsync(client));

        await Assert.That(exception!.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(vault.Logins).IsEqualTo(0);
        await Assert.That(vault.TransitRequests.Count).IsEqualTo(1);
        await Assert.That(customProvider.Calls).IsEqualTo(custom ? 1 : 0);
    }

    private static Task<byte[]> DecryptAsync(VaultTransitHttpClient client, string keyName = "orders-kek")
    {
        return client.DecryptAsync(s_vaultAddress, "transit", keyName, null, s_transitCiphertext).AsTask();
    }

    private sealed record TransitRequest(string Path, string Token, string? Namespace, string Body);

    private sealed class CountingTokenProvider : IVaultTokenProvider
    {
        internal int Calls
        {
            get; private set;
        }

        public ValueTask<string> GetTokenAsync(
            Uri vaultAddress,
            string? vaultNamespace,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return new ValueTask<string>("custom-token");
        }
    }

    /// <summary>
    /// Issues token-1, token-2, ... with Vault's default lease and accepts Transit requests by token and path.
    /// </summary>
    private sealed class FakeVault(Func<string, string, bool> accepts) : HttpMessageHandler
    {
        internal const string ErrorBody = "permission denied detail";

        private readonly Lock _lock = new();
        private int _logins;

        internal int Logins => Volatile.Read(ref _logins);

        internal int MaximumLogins
        {
            get; init;
        } = int.MaxValue;

        internal HttpStatusCode RejectionStatus
        {
            get; init;
        } = HttpStatusCode.Forbidden;

        internal Func<string, CancellationToken, Task>? BeforeTransitResponse
        {
            get; init;
        }

        internal List<TransitRequest> TransitRequests
        {
            get;
        } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/auth/approle/login")
            {
                int login = Interlocked.Increment(ref _logins);
                return login > MaximumLogins
                    ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                    : JsonResponse(
                        $"{{\"auth\":{{\"client_token\":\"token-{login}\",\"lease_duration\":2764800}}}}");
            }

            string token = request.Headers.GetValues("X-Vault-Token").Single();
            string? vaultNamespace = request.Headers.TryGetValues("X-Vault-Namespace", out IEnumerable<string>? values)
                ? values.Single()
                : null;
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            lock (_lock)
            {
                TransitRequests.Add(new TransitRequest(path, token, vaultNamespace, body));
            }

            if (BeforeTransitResponse is { } beforeTransitResponse)
            {
                await beforeTransitResponse(token, cancellationToken);
            }

            return accepts(token, path)
                ? JsonResponse("{\"data\":{\"ciphertext\":\"vault:v1:wrapped\",\"plaintext\":\"AQID\"}}")
                : new HttpResponseMessage(RejectionStatus) { Content = new StringContent(ErrorBody) };
        }
    }
}
