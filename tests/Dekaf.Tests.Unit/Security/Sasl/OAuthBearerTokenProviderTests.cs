using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public sealed partial class OAuthBearerTokenProviderTests
{
    [Test]
    public async Task JwtBearerAssertion_WithRsaKey_SignsAssertionAndWritesClaims()
    {
        using var rsa = RSA.Create(2048);
        var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
        OAuthBearerConfig config = CreateJwtBearerConfig(rsa, additionalClaims: new Dictionary<string, object?>
        {
            ["tenant"] = "alpha"
        });

        string assertion = OAuthBearerJwtAssertion.Create(config, now);

        string[] parts = assertion.Split('.');
        await Assert.That(parts.Length).IsEqualTo(3);

        JsonElement header = DecodeJwtPart(parts[0]);
        await Assert.That(header.GetProperty("alg").GetString()).IsEqualTo("RS256");
        await Assert.That(header.GetProperty("typ").GetString()).IsEqualTo("JWT");
        await Assert.That(header.GetProperty("kid").GetString()).IsEqualTo("key-1");

        JsonElement payload = DecodeJwtPart(parts[1]);
        await Assert.That(payload.GetProperty("iss").GetString()).IsEqualTo("client");
        await Assert.That(payload.GetProperty("sub").GetString()).IsEqualTo("client");
        await Assert.That(payload.GetProperty("aud").GetString()).IsEqualTo("kafka");
        await Assert.That(payload.GetProperty("iat").GetInt64()).IsEqualTo(1_700_000_000);
        await Assert.That(payload.GetProperty("exp").GetInt64()).IsEqualTo(1_700_000_300);
        await Assert.That(payload.GetProperty("tenant").GetString()).IsEqualTo("alpha");
        await Assert.That(payload.GetProperty("jti").GetString()).IsNotNull();

        byte[] signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        byte[] signature = Base64UrlDecode(parts[2]);
        await Assert.That(rsa.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            .IsTrue();
    }

    [Test]
    public async Task JwtBearerAssertion_WithAdditionalClaimValues_WritesAotSafeJson()
    {
        using var rsa = RSA.Create(2048);
        OAuthBearerConfig config = CreateJwtBearerConfig(rsa, additionalClaims: new Dictionary<string, object?>
        {
            ["tenant"] = "alpha",
            ["enabled"] = true,
            ["retries"] = 3,
            ["scopes"] = new List<string> { "read", "write" },
            ["metadata"] = new Dictionary<string, object?>
            {
                ["region"] = "eu",
                ["level"] = 2
            },
            ["optional"] = null
        });

        string assertion = OAuthBearerJwtAssertion.Create(
            config,
            DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

        JsonElement payload = DecodeJwtPart(assertion.Split('.')[1]);
        await Assert.That(payload.GetProperty("tenant").GetString()).IsEqualTo("alpha");
        await Assert.That(payload.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(payload.GetProperty("retries").GetInt32()).IsEqualTo(3);
        await Assert.That(payload.GetProperty("scopes")[0].GetString()).IsEqualTo("read");
        await Assert.That(payload.GetProperty("scopes")[1].GetString()).IsEqualTo("write");
        await Assert.That(payload.GetProperty("metadata").GetProperty("region").GetString()).IsEqualTo("eu");
        await Assert.That(payload.GetProperty("metadata").GetProperty("level").GetInt32()).IsEqualTo(2);
        await Assert.That(payload.GetProperty("optional").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task JwtBearerAssertion_WithUnsupportedAdditionalClaimValue_ThrowsInvalidOperationException()
    {
        using var rsa = RSA.Create(2048);
        OAuthBearerConfig config = CreateJwtBearerConfig(rsa, additionalClaims: new Dictionary<string, object?>
        {
            ["custom"] = new UnsupportedClaimValue("alpha")
        });

        await Assert.That(() => OAuthBearerJwtAssertion.Create(
                config,
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining("unsupported value type");
    }

    [Test]
    public async Task JwtBearerAssertion_WithNonFiniteAdditionalClaimNumber_ThrowsInvalidOperationException()
    {
        using var rsa = RSA.Create(2048);
        OAuthBearerConfig config = CreateJwtBearerConfig(rsa, additionalClaims: new Dictionary<string, object?>
        {
            ["score"] = double.NaN
        });

        await Assert.That(() => OAuthBearerJwtAssertion.Create(
                config,
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)))
            .Throws<InvalidOperationException>()
            .And.HasMessageContaining("score")
            .And.HasMessageContaining("unsupported value type");
    }

    [Test]
    public async Task JwtBearerAssertion_WithEcdsaKey_SignsAssertion()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        OAuthBearerConfig config = CreateJwtBearerConfig(ecdsa, signingAlgorithm: OAuthBearerJwtSigningAlgorithm.Es256);

        string assertion = OAuthBearerJwtAssertion.Create(config, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

        string[] parts = assertion.Split('.');
        JsonElement header = DecodeJwtPart(parts[0]);
        await Assert.That(header.GetProperty("alg").GetString()).IsEqualTo("ES256");

        byte[] signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        byte[] signature = Base64UrlDecode(parts[2]);
        await Assert.That(ecdsa.VerifyData(
                signingInput,
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            .IsTrue();
    }

    [Test]
    public async Task JwtBearerAssertion_WithExplicitRsaAlgorithms_SignsAssertion()
    {
        (OAuthBearerJwtSigningAlgorithm, string, HashAlgorithmName, RSASignaturePadding)[] cases = new[]
        {
            (OAuthBearerJwtSigningAlgorithm.Rs384, "RS384", HashAlgorithmName.SHA384, RSASignaturePadding.Pkcs1),
            (OAuthBearerJwtSigningAlgorithm.Rs512, "RS512", HashAlgorithmName.SHA512, RSASignaturePadding.Pkcs1),
            (OAuthBearerJwtSigningAlgorithm.Ps256, "PS256", HashAlgorithmName.SHA256, RSASignaturePadding.Pss),
            (OAuthBearerJwtSigningAlgorithm.Ps384, "PS384", HashAlgorithmName.SHA384, RSASignaturePadding.Pss),
            (OAuthBearerJwtSigningAlgorithm.Ps512, "PS512", HashAlgorithmName.SHA512, RSASignaturePadding.Pss)
        };

        foreach ((OAuthBearerJwtSigningAlgorithm algorithm, string headerValue, HashAlgorithmName hashAlgorithm, RSASignaturePadding padding) in cases)
        {
            using var rsa = RSA.Create(2048);
            OAuthBearerConfig config = CreateJwtBearerConfig(rsa, signingAlgorithm: algorithm);

            string assertion = OAuthBearerJwtAssertion.Create(config, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

            string[] parts = assertion.Split('.');
            JsonElement header = DecodeJwtPart(parts[0]);
            await Assert.That(header.GetProperty("alg").GetString()).IsEqualTo(headerValue);

            byte[] signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            byte[] signature = Base64UrlDecode(parts[2]);
            await Assert.That(rsa.VerifyData(signingInput, signature, hashAlgorithm, padding)).IsTrue();
        }
    }

    [Test]
    public async Task JwtBearerAssertion_WithEcdsaKey_InfersAlgorithmFromKeySize()
    {
        (ECCurve, string, HashAlgorithmName)[] cases = new[]
        {
            (ECCurve.NamedCurves.nistP256, "ES256", HashAlgorithmName.SHA256),
            (ECCurve.NamedCurves.nistP384, "ES384", HashAlgorithmName.SHA384),
            (ECCurve.NamedCurves.nistP521, "ES512", HashAlgorithmName.SHA512)
        };

        foreach ((ECCurve curve, string headerValue, HashAlgorithmName hashAlgorithm) in cases)
        {
            using var ecdsa = ECDsa.Create(curve);
            OAuthBearerConfig config = CreateJwtBearerConfig(ecdsa);

            string assertion = OAuthBearerJwtAssertion.Create(config, DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));

            string[] parts = assertion.Split('.');
            JsonElement header = DecodeJwtPart(parts[0]);
            await Assert.That(header.GetProperty("alg").GetString()).IsEqualTo(headerValue);

            byte[] signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
            byte[] signature = Base64UrlDecode(parts[2]);
            await Assert.That(ecdsa.VerifyData(
                    signingInput,
                    signature,
                    hashAlgorithm,
                    DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
                .IsTrue();
        }
    }

    [Test]
    public async Task JwtBearerAssertion_WithMismatchedAlgorithmAndKey_ThrowsInvalidOperationException()
    {
        using var rsa = RSA.Create(2048);
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        await Assert.That(() => OAuthBearerJwtAssertion.Create(
                CreateJwtBearerConfig(rsa, signingAlgorithm: OAuthBearerJwtSigningAlgorithm.Es256),
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)))
            .Throws<InvalidOperationException>();

        await Assert.That(() => OAuthBearerJwtAssertion.Create(
                CreateJwtBearerConfig(ecdsa, signingAlgorithm: OAuthBearerJwtSigningAlgorithm.Rs256),
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)))
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments("iss")]
    [Arguments("sub")]
    [Arguments("aud")]
    [Arguments("exp")]
    [Arguments("nbf")]
    [Arguments("iat")]
    [Arguments("jti")]
    public async Task JwtBearerAssertion_WithReservedAdditionalClaim_ThrowsInvalidOperationException(string claim)
    {
        // An additional claim must not replace one the assertion sets itself: a caller's "exp"
        // or "aud" would otherwise change what the token endpoint validates.
        using var rsa = RSA.Create(2048);
        OAuthBearerConfig config = CreateJwtBearerConfig(rsa, additionalClaims: new Dictionary<string, object?>
        {
            [claim] = "caller-value"
        });

        await Assert.That(() => OAuthBearerJwtAssertion.Create(
                config,
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)))
            .Throws<InvalidOperationException>()
            .WithMessageContaining($"'{claim}' conflicts with a reserved assertion claim");
    }

    [Test]
    public async Task JwtBearerAssertion_WithNonPositiveLifetime_ThrowsInvalidOperationException()
    {
        using var rsa = RSA.Create(2048);
        var config = new OAuthBearerConfig
        {
            GrantType = OAuthBearerGrantType.JwtBearer,
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "client",
            JwtBearer = new OAuthBearerJwtBearerOptions
            {
                PrivateKey = rsa,
                Audience = "kafka",
                AssertionLifetime = TimeSpan.Zero
            }
        };

        await Assert.That(() => OAuthBearerJwtAssertion.Create(
                config,
                DateTimeOffset.FromUnixTimeSeconds(1_700_000_000)))
            .Throws<InvalidOperationException>();
    }

    [Test]
    public async Task CreateHttpHandler_SetsPooledConnectionLifetime()
    {
        using HttpMessageHandler handler = OAuthBearerTokenProvider.CreateHttpHandler();

        await Assert.That(handler).IsTypeOf<SocketsHttpHandler>();
        await Assert.That(((SocketsHttpHandler)handler).PooledConnectionLifetime).IsEqualTo(TimeSpan.FromMinutes(2));
    }

    [Test]
    public async Task GetTokenAsync_WithJwtBearer_SendsAssertionGrant()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CapturingTokenEndpointHandler();
        using var provider = new OAuthBearerTokenProvider(CreateJwtBearerConfig(rsa), new HttpClient(handler));

        OAuthBearerToken token = await provider.GetTokenAsync();

        await Assert.That(token.TokenValue).IsEqualTo("access-token-1");
        await Assert.That(token.PrincipalName).IsEqualTo("principal-1");
        await Assert.That(handler.Requests.Count).IsEqualTo(1);

        IReadOnlyDictionary<string, string> form = handler.Requests[0];
        await Assert.That(form["grant_type"]).IsEqualTo("urn:ietf:params:oauth:grant-type:jwt-bearer");
        await Assert.That(form["client_id"]).IsEqualTo("client");
        await Assert.That(form["scope"]).IsEqualTo("kafka:produce kafka:consume");
        await Assert.That(form["resource"]).IsEqualTo("cluster-a");
        await Assert.That(form["assertion"].Split('.').Length).IsEqualTo(3);
    }

    [Test]
    public async Task GetTokenAsync_WithClientAssertion_SendsPrivateKeyJwtAuthentication()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CapturingTokenEndpointHandler();
        var config = new OAuthBearerClientAssertionOptions
        {
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "assertion-client",
            PrivateKey = rsa,
            Audience = "https://auth.example.test/token",
            Issuer = "issuer",
            Subject = "subject",
            KeyId = "key-2",
            Scopes = ["kafka:produce"],
            AdditionalClaims = new Dictionary<string, object?> { ["tenant"] = "alpha" }
        }.ToOAuthBearerConfig();
        using var provider = new OAuthBearerTokenProvider(config, new HttpClient(handler));

        _ = await provider.GetTokenAsync();

        IReadOnlyDictionary<string, string> form = handler.Requests.Single();
        await Assert.That(form["grant_type"]).IsEqualTo("client_credentials");
        await Assert.That(form["client_id"]).IsEqualTo("assertion-client");
        await Assert.That(form["client_assertion_type"])
            .IsEqualTo("urn:ietf:params:oauth:client-assertion-type:jwt-bearer");
        await Assert.That(form.ContainsKey("assertion")).IsFalse();
        await Assert.That(handler.AuthorizationSchemes.Single()).IsNull();

        string[] parts = form["client_assertion"].Split('.');
        JsonElement payload = DecodeJwtPart(parts[1]);
        await Assert.That(payload.GetProperty("iss").GetString()).IsEqualTo("issuer");
        await Assert.That(payload.GetProperty("sub").GetString()).IsEqualTo("subject");
        await Assert.That(payload.GetProperty("aud").GetString())
            .IsEqualTo("https://auth.example.test/token");
        await Assert.That(payload.GetProperty("tenant").GetString()).IsEqualTo("alpha");

        byte[] signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        await Assert.That(rsa.VerifyData(
            signingInput,
            Base64UrlDecode(parts[2]),
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1)).IsTrue();
    }

    [Test]
    public async Task GetTokenAsync_WithClientSecret_PreservesBasicAuthentication()
    {
        var handler = new CapturingTokenEndpointHandler();
        using var provider = new OAuthBearerTokenProvider(new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "client",
            ClientSecret = "secret"
        }, new HttpClient(handler));

        _ = await provider.GetTokenAsync();

        IReadOnlyDictionary<string, string> form = handler.Requests.Single();
        await Assert.That(form["grant_type"]).IsEqualTo("client_credentials");
        await Assert.That(form.ContainsKey("client_assertion")).IsFalse();
        await Assert.That(handler.AuthorizationSchemes.Single()).IsEqualTo("Basic");
    }

    [Test]
    public async Task GetTokenAsync_WithUrlEncodingDisabled_PreservesRawBasicHeaderBytes()
    {
        var handler = new CapturingTokenEndpointHandler();
        using var provider = new OAuthBearerTokenProvider(new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "client id+:%",
            ClientSecret = "sëcret +:%"
        }, new HttpClient(handler));

        _ = await provider.GetTokenAsync();

        await Assert.That(handler.AuthorizationParameters.Single())
            .IsEqualTo("Y2xpZW50IGlkKzolOnPDq2NyZXQgKzol");
    }

    [Test]
    public async Task GetTokenAsync_WithUrlEncodingEnabled_EncodesBasicHeaderComponents()
    {
        var handler = new CapturingTokenEndpointHandler();
        using var provider = new OAuthBearerTokenProvider(new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "client id+:%",
            ClientSecret = "sëcret +:%",
            UrlEncodeHeaderCredentials = true
        }, new HttpClient(handler));

        _ = await provider.GetTokenAsync();

        await Assert.That(handler.AuthorizationParameters.Single())
            .IsEqualTo("Y2xpZW50K2lkJTJCJTNBJTI1OnMlQzMlQUJjcmV0KyUyQiUzQSUyNQ==");
        await Assert.That(handler.Requests.Single()["client_id"]).IsEqualTo("client id+:%");
    }

    [Test]
    [Arguments("", "secret", "OnNlY3JldA==")]
    [Arguments("client", "", "Y2xpZW50Og==")]
    public async Task GetTokenAsync_WithUrlEncodingEnabled_HandlesEmptyComponents(
        string clientId,
        string clientSecret,
        string expectedHeader)
    {
        var handler = new CapturingTokenEndpointHandler();
        using var provider = new OAuthBearerTokenProvider(new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = clientId,
            ClientSecret = clientSecret,
            UrlEncodeHeaderCredentials = true
        }, new HttpClient(handler));

        _ = await provider.GetTokenAsync();

        await Assert.That(handler.AuthorizationParameters.Single()).IsEqualTo(expectedHeader);
    }

    [Test]
    public async Task GetTokenAsync_WithUrlEncodingEnabled_RoundTripsAtRfcCompliantEndpoint()
    {
        const string ClientId = "client id+:%";
        const string ClientSecret = "sëcret +:%";
        var handler = new RfcCompliantTokenEndpointHandler(ClientId, ClientSecret);
        using var provider = new OAuthBearerTokenProvider(new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = ClientId,
            ClientSecret = ClientSecret,
            UrlEncodeHeaderCredentials = true
        }, new HttpClient(handler));

        OAuthBearerToken token = await provider.GetTokenAsync();

        await Assert.That(token.TokenValue).IsEqualTo("access-token");
        await Assert.That(handler.CredentialsMatched).IsTrue();
    }

    [Test]
    public async Task GetTokenAsync_WhenClientAssertionIsRejected_DoesNotFallBackToSecret()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CapturingTokenEndpointHandler
        {
            ResponseStatusCode = HttpStatusCode.Unauthorized
        };
        var assertionOptions = new OAuthBearerClientAssertionOptions
        {
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "client",
            PrivateKey = rsa,
            Audience = "https://auth.example.test/token"
        };
        var config = new OAuthBearerConfig
        {
            TokenEndpointUrl = assertionOptions.TokenEndpoint!,
            ClientId = assertionOptions.ClientId!,
            ClientSecret = "must-not-be-used",
            ClientAssertion = assertionOptions
        };
        using var provider = new OAuthBearerTokenProvider(config, new HttpClient(handler));

        await Assert.That(async () =>
        {
            _ = await provider.GetTokenAsync();
        })
            .Throws<Dekaf.Errors.AuthenticationException>();

        await Assert.That(handler.Requests).Count().IsEqualTo(1);
        await Assert.That(handler.Requests[0].ContainsKey("client_assertion")).IsTrue();
        await Assert.That(handler.AuthorizationSchemes.Single()).IsNull();
    }

    [Test]
    [Arguments("grant_type")]
    [Arguments("client_id")]
    [Arguments("client_secret")]
    [Arguments("client_assertion_type")]
    [Arguments("client_assertion")]
    public async Task GetTokenAsync_WithDirectClientAssertionAndReservedParameter_Throws(
        string parameterName)
    {
        using var rsa = RSA.Create(2048);
        var handler = new CapturingTokenEndpointHandler();
        var config = new OAuthBearerConfig
        {
            TokenEndpointUrl = "https://auth.example.test/token",
            ClientId = "client",
            ClientAssertion = new OAuthBearerClientAssertionOptions
            {
                PrivateKey = rsa,
                Audience = "https://auth.example.test/token"
            },
            AdditionalParameters = new Dictionary<string, string>
            {
                [parameterName] = "override"
            }
        };
        using var provider = new OAuthBearerTokenProvider(config, new HttpClient(handler));

        await Assert.That(async () => _ = await provider.GetTokenAsync())
            .Throws<InvalidOperationException>()
            .WithMessageContaining("reserved");
        await Assert.That(handler.Requests).IsEmpty();
    }

    [Test]
    public async Task GetTokenAsync_WithAzureImds_SendsMetadataGetRequest()
    {
        var handler = new CapturingAzureImdsHandler();
        var options = new OAuthBearerAzureImdsOptions
        {
            TokenEndpoint = "http://169.254.169.254/metadata/identity/oauth2/token",
            Resource = "api://kafka",
            ClientId = "managed-identity-client"
        };
        using var provider = new OAuthBearerTokenProvider(options.ToOAuthBearerConfig(), new HttpClient(handler));

        OAuthBearerToken token = await provider.GetTokenAsync();

        await Assert.That(token.TokenValue).IsEqualTo("azure-access-token");
        await Assert.That(token.PrincipalName).IsEqualTo("managed-identity-client");
        await Assert.That(handler.Requests.Count).IsEqualTo(1);

        AzureImdsRequest request = handler.Requests[0];
        await Assert.That(request.Method).IsEqualTo(HttpMethod.Get);
        await Assert.That(request.HasContent).IsFalse();
        await Assert.That(request.MetadataHeader).IsEqualTo("true");
        await Assert.That(request.Query["api-version"]).IsEqualTo("2018-02-01");
        await Assert.That(request.Query["resource"]).IsEqualTo("api://kafka");
        await Assert.That(request.Query["client_id"]).IsEqualTo("managed-identity-client");
    }

    [Test]
    public async Task GetTokenAsync_WithAzureImdsSystemAssignedIdentity_OmitsClientId()
    {
        var handler = new CapturingAzureImdsHandler();
        var options = new OAuthBearerAzureImdsOptions
        {
            Resource = "https://eventhubs.azure.net/"
        };
        using var provider = new OAuthBearerTokenProvider(options.ToOAuthBearerConfig(), new HttpClient(handler));

        _ = await provider.GetTokenAsync();

        await Assert.That(handler.Requests[0].Query.ContainsKey("client_id")).IsFalse();
    }

    [Test]
    public async Task ToOAuthBearerConfig_WithAzureImdsMissingResource_ThrowsInvalidOperationException()
    {
        var options = new OAuthBearerAzureImdsOptions { Resource = string.Empty };

        await Assert.That(() => options.ToOAuthBearerConfig()).Throws<InvalidOperationException>();
    }

    [Test]
    [Arguments(408, true)]
    [Arguments(429, true)]
    [Arguments(500, true)]
    [Arguments(502, true)]
    [Arguments(503, true)]
    [Arguments(504, true)]
    [Arguments(599, true)]
    [Arguments(302, false)]
    [Arguments(400, false)]
    [Arguments(401, false)]
    [Arguments(403, false)]
    [Arguments(404, false)]
    public async Task GetTokenAsync_UnsuccessfulStatus_IsRetriableOnlyWhenTemporary(int statusCode, bool isRetriable)
    {
        var status = (HttpStatusCode)statusCode;
        using var tokenEndpoint = new OAuthBearerTokenProvider(
            new OAuthBearerConfig
            {
                TokenEndpointUrl = "https://auth.example.test/token",
                ClientId = "client",
                ClientSecret = "secret"
            },
            new HttpClient(new CapturingTokenEndpointHandler { ResponseStatusCode = status }));
        using var azureImds = new OAuthBearerTokenProvider(
            new OAuthBearerAzureImdsOptions { Resource = "api://kafka" }.ToOAuthBearerConfig(),
            new HttpClient(new CapturingAzureImdsHandler { ResponseStatusCode = status }));

        foreach (OAuthBearerTokenProvider provider in new[] { tokenEndpoint, azureImds })
        {
            Dekaf.Errors.AuthenticationException? exception = await Assert.That(() => provider.GetTokenAsync().AsTask())
                .Throws<Dekaf.Errors.AuthenticationException>();

            await Assert.That(exception!.IsRetriable).IsEqualTo(isRetriable);
            await Assert.That(exception.ErrorCode).IsNull();
            await Assert.That(exception.Message).Contains($"failed with status {status}");
        }
    }

    [Test]
    public async Task GetTokenAsync_WithValidCachedToken_ReusesToken()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CapturingTokenEndpointHandler();
        using var provider = new OAuthBearerTokenProvider(CreateJwtBearerConfig(rsa), new HttpClient(handler));

        OAuthBearerToken first = await provider.GetTokenAsync();
        OAuthBearerToken second = await provider.GetTokenAsync();

        await Assert.That(ReferenceEquals(first, second)).IsTrue();
        await Assert.That(handler.Requests.Count).IsEqualTo(1);
    }

    [Test]
    public async Task GetTokenAsync_WhenCachedTokenInsideRefreshBuffer_RefreshesToken()
    {
        using var rsa = RSA.Create(2048);
        var handler = new CapturingTokenEndpointHandler { ExpiresInSeconds = 30 };
        using var provider = new OAuthBearerTokenProvider(CreateJwtBearerConfig(rsa), new HttpClient(handler));

        OAuthBearerToken first = await provider.GetTokenAsync();
        OAuthBearerToken second = await provider.GetTokenAsync();

        await Assert.That(first.TokenValue).IsEqualTo("access-token-1");
        await Assert.That(second.TokenValue).IsEqualTo("access-token-2");
        await Assert.That(handler.Requests.Count).IsEqualTo(2);
    }

    [Test]
    [MatrixDataSource]
    public async Task GetTokenAsync_WhenRefreshFailsTemporarily_ReturnsCachedTokenAndRetries(
        [Matrix(false, true)] bool azureImds,
        [Matrix("connection", "timeout", "408", "429", "500", "503")] string failure)
    {
        var handler = new ScriptedHandler(
            _ => JsonResponse("""{"access_token":"t1","expires_in":3600}"""),
            _ => Fail(failure),
            _ => Fail(failure),
            _ => JsonResponse("""{"access_token":"t2","expires_in":3600}"""));
        var clock = new TestClock();
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(azureImds, handler, clock);

        OAuthBearerToken first = await provider.GetTokenAsync();
        OAuthBearerToken second = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);
        OAuthBearerToken third = await provider.GetTokenAsync();
        clock.Advance(OAuthBearerTokenProvider.RefreshRetryInterval);
        OAuthBearerToken refreshed = await provider.GetTokenAsync();

        await Assert.That(second).IsSameReferenceAs(first);
        await Assert.That(third).IsSameReferenceAs(first);
        await Assert.That(refreshed.TokenValue).IsEqualTo("t2");
        await Assert.That(handler.RequestCount).IsEqualTo(4);
    }

    [Test]
    [MatrixDataSource]
    public async Task GetTokenAsync_WhenRefreshFailsWithoutUsableToken_Throws(
        [Matrix(false, true)] bool azureImds,
        [Matrix(false, true)] bool hasExpiredToken,
        [Matrix("connection", "timeout", "503")] string failure)
    {
        ScriptedHandler handler = hasExpiredToken
            ? new ScriptedHandler(
                _ => JsonResponse("""{"access_token":"t1","expires_in":0}"""),
                _ => Fail(failure))
            : new ScriptedHandler(_ => Fail(failure));
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(azureImds, handler);
        if (hasExpiredToken)
        {
            _ = await provider.GetTokenAsync();
        }

        Exception? exception = await Assert.That(() => provider.GetTokenAsync().AsTask()).Throws<Exception>();

        Type expectedType = failure switch
        {
            "connection" => typeof(HttpRequestException),
            "timeout" => typeof(TaskCanceledException),
            _ => typeof(Dekaf.Errors.AuthenticationException)
        };
        await Assert.That(exception!.GetType()).IsEqualTo(expectedType);
    }

    [Test]
    [MatrixDataSource]
    public async Task GetTokenAsync_WhenRefreshIsRejected_ThrowsDespiteCachedToken(
        [Matrix(false, true)] bool azureImds,
        [Matrix("400", "401", "403")] string failure)
    {
        var handler = new ScriptedHandler(
            _ => JsonResponse("""{"access_token":"t1","expires_in":3600}"""),
            _ => Fail(failure));
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(azureImds, handler);
        _ = await provider.GetTokenAsync();

        await Assert.That(() => provider.GetTokenAsync().AsTask())
            .Throws<Dekaf.Errors.AuthenticationException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetTokenAsync_WhenCallerCancelsRefresh_ThrowsDespiteCachedToken(bool azureImds)
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new ScriptedHandler(
            _ => JsonResponse("""{"access_token":"t1","expires_in":3600}"""),
            cancellationToken =>
            {
                cancellation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException("The caller's cancellation did not reach the request.");
            });
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(azureImds, handler);
        _ = await provider.GetTokenAsync();

        await Assert.That(() => provider.GetTokenAsync(cancellation.Token).AsTask())
            .Throws<OperationCanceledException>();
        await Assert.That(handler.RequestCount).IsEqualTo(2);
    }

    [Test]
    [Arguments("\"expires_in\":300", 300)]
    [Arguments("\"expires_in\":300.0", 300)]
    [Arguments("\"expires_in\":300.9", 300)]
    [Arguments("\"expires_in\":3e2", 300)]
    [Arguments("\"expires_in\":\"300\"", 300)]
    [Arguments("\"expires_in\":\"300.9\"", 300)]
    [Arguments("\"expires_in\":\"300,9\"", 3600)]
    [Arguments("\"expires_in\":\"soon\"", 3600)]
    [Arguments("\"expires_in\":null", 3600)]
    [Arguments("\"expires_in\":1e12", 3600)]
    [Arguments("\"scope\":\"kafka\"", 3600)]
    public async Task GetTokenAsync_ReadsExpiresInAsWholeSeconds(string field, int expectedSeconds)
    {
        // A culture with a decimal comma must not change how the response is read. The culture
        // flows with this test's execution context only.
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
        var handler = new ScriptedHandler(_ => JsonResponse($$"""{"access_token":"t1",{{field}}}"""));
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(azureImds: false, handler);

        DateTimeOffset before = DateTimeOffset.UtcNow;
        OAuthBearerToken token = await provider.GetTokenAsync();
        DateTimeOffset after = DateTimeOffset.UtcNow;

        await Assert.That(token.Expiration).IsGreaterThanOrEqualTo(before.AddSeconds(expectedSeconds));
        await Assert.That(token.Expiration).IsLessThanOrEqualTo(after.AddSeconds(expectedSeconds));
    }

    [Test]
    [Arguments("""{"sub":1,"client_id":42,"object_id":{},"oid":"principal"}""", "principal")]
    [Arguments("""{"sub":null,"client_id":"principal"}""", "principal")]
    [Arguments("""{"sub":"","client_id":42}""", "unknown")]
    public async Task GetTokenAsync_SkipsPrincipalFieldsThatAreNotStrings(string claims, string expectedPrincipal)
    {
        string payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(claims))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var handler = new ScriptedHandler(
            _ => JsonResponse($$"""{"access_token":"opaque",{{claims[1..]}}"""),
            _ => JsonResponse($$"""{"access_token":"header.{{payload}}.signature","client_id":42}"""));
        using OAuthBearerTokenProvider provider = CreateAlwaysRefreshingProvider(azureImds: false, handler);

        OAuthBearerToken fromResponse = await provider.GetTokenAsync();
        OAuthBearerToken fromJwt = await provider.GetTokenAsync();

        await Assert.That(fromResponse.PrincipalName).IsEqualTo(expectedPrincipal);
        await Assert.That(fromJwt.PrincipalName).IsEqualTo(expectedPrincipal);
    }

    [Test]
    public async Task ToOAuthBearerConfig_ClonesMutableJwtBearerOptions()
    {
        using var rsa = RSA.Create(2048);
        var scopes = new List<string> { "kafka:produce" };
        var additionalClaims = new Dictionary<string, object?> { ["tenant"] = "alpha" };
        var additionalParameters = new Dictionary<string, string> { ["resource"] = "cluster-a" };
        var options = new OAuthBearerJwtBearerOptions
        {
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "client",
            PrivateKey = rsa,
            Audience = "kafka",
            Scopes = scopes,
            AdditionalClaims = additionalClaims,
            AdditionalParameters = additionalParameters
        };

        var config = options.ToOAuthBearerConfig();

        scopes[0] = "mutated";
        additionalClaims["tenant"] = "mutated";
        additionalParameters["resource"] = "mutated";

        await Assert.That(config.Scope).IsEqualTo("kafka:produce");
        await Assert.That(config.JwtBearer!.Scopes![0]).IsEqualTo("kafka:produce");
        await Assert.That(config.JwtBearer.AdditionalClaims!["tenant"]).IsEqualTo("alpha");
        await Assert.That(config.AdditionalParameters!["resource"]).IsEqualTo("cluster-a");
    }

    private static OAuthBearerConfig CreateJwtBearerConfig(
        AsymmetricAlgorithm privateKey,
        OAuthBearerJwtSigningAlgorithm? signingAlgorithm = null,
        IReadOnlyDictionary<string, object?>? additionalClaims = null)
    {
        return new OAuthBearerJwtBearerOptions
        {
            TokenEndpoint = "https://auth.example.test/token",
            ClientId = "client",
            PrivateKey = privateKey,
            Audience = "kafka",
            KeyId = "key-1",
            Scopes = ["kafka:produce", "kafka:consume"],
            AdditionalClaims = additionalClaims,
            AdditionalParameters = new Dictionary<string, string> { ["resource"] = "cluster-a" },
            AssertionLifetime = TimeSpan.FromMinutes(5),
            SigningAlgorithm = signingAlgorithm
        }.ToOAuthBearerConfig();
    }

    // The refresh buffer is longer than every token lifetime in these tests, so each call refreshes.
    private static OAuthBearerTokenProvider CreateAlwaysRefreshingProvider(
        bool azureImds,
        HttpMessageHandler handler,
        TestClock? clock = null,
        TimeSpan? refreshTimeout = null)
    {
        const int RefreshBufferSeconds = 7200;
        OAuthBearerConfig config = azureImds
            ? new OAuthBearerAzureImdsOptions
            {
                Resource = "api://kafka",
                TokenRefreshBufferSeconds = RefreshBufferSeconds
            }.ToOAuthBearerConfig()
            : new OAuthBearerConfig
            {
                TokenEndpointUrl = "https://auth.example.test/token",
                ClientId = "client",
                ClientSecret = "secret",
                TokenRefreshBufferSeconds = RefreshBufferSeconds
            };

        return clock is null
            ? new OAuthBearerTokenProvider(config, new HttpClient(handler))
            : new OAuthBearerTokenProvider(
                config,
                new HttpClient(handler),
                () => clock.UtcNow,
                refreshTimeout ?? OAuthBearerTokenProvider.DefaultRefreshTimeout);
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Fail(string failure)
    {
        return failure switch
        {
            "connection" => throw new HttpRequestException("Connection refused"),
            // The shape HttpClient uses when HttpClient.Timeout elapses.
            "timeout" => throw new TaskCanceledException("Request timed out", new TimeoutException()),
            _ => new HttpResponseMessage((HttpStatusCode)int.Parse(failure, CultureInfo.InvariantCulture))
            {
                Content = new StringContent("failure")
            }
        };
    }

    private static JsonElement DecodeJwtPart(string value)
    {
        using var document = JsonDocument.Parse(Base64UrlDecode(value));
        return document.RootElement.Clone();
    }

    private static byte[] Base64UrlDecode(string value)
    {
        string base64 = value.Replace('-', '+').Replace('_', '/');
        int padding = base64.Length % 4;
        if (padding > 0)
        {
            base64 += new string('=', 4 - padding);
        }

        return Convert.FromBase64String(base64);
    }

    private sealed record UnsupportedClaimValue(string Value);

    private sealed class ScriptedHandler(
        params Func<CancellationToken, HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        public int RequestCount
        {
            get; private set;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Yield();
            return responses[RequestCount++](cancellationToken);
        }
    }

    private sealed class CapturingTokenEndpointHandler : HttpMessageHandler
    {
        public List<IReadOnlyDictionary<string, string>> Requests
        {
            get;
        } = [];
        public List<string?> AuthorizationSchemes
        {
            get;
        } = [];
        public List<string?> AuthorizationParameters
        {
            get;
        } = [];
        public int ExpiresInSeconds
        {
            get; init;
        } = 3600;
        public HttpStatusCode ResponseStatusCode
        {
            get; init;
        } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string body = await request.Content!.ReadAsStringAsync(cancellationToken);
            Requests.Add(ParseForm(body));
            AuthorizationSchemes.Add(request.Headers.Authorization?.Scheme);
            AuthorizationParameters.Add(request.Headers.Authorization?.Parameter);

            int count = Requests.Count;
            string json = $$"""{"access_token":"access-token-{{count}}","expires_in":{{ExpiresInSeconds}},"sub":"principal-{{count}}"}""";
            return new HttpResponseMessage(ResponseStatusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        private static IReadOnlyDictionary<string, string> ParseForm(string body)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = pair.Split('=', 2);
                string key = DecodeFormValue(parts[0]);
                string value = parts.Length == 2 ? DecodeFormValue(parts[1]) : string.Empty;
                result[key] = value;
            }

            return result;
        }

        private static string DecodeFormValue(string value)
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
    }

    private sealed class RfcCompliantTokenEndpointHandler(
        string expectedClientId,
        string expectedClientSecret) : HttpMessageHandler
    {
        public bool CredentialsMatched
        {
            get; private set;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            string parameter = request.Headers.Authorization?.Parameter
                ?? throw new InvalidOperationException("Basic Authorization header missing.");
            byte[] credentialBytes = Convert.FromBase64String(parameter);
            string encodedCredentials = Encoding.UTF8.GetString(credentialBytes);
            string[] components = encodedCredentials.Split(':', 2);
            if (components.Length != 2)
            {
                throw new InvalidOperationException("Basic credentials separator missing.");
            }

            string clientId = DecodeFormValue(components[0]);
            string clientSecret = DecodeFormValue(components[1]);
            CredentialsMatched = clientId == expectedClientId && clientSecret == expectedClientSecret;

            HttpStatusCode statusCode = CredentialsMatched ? HttpStatusCode.OK : HttpStatusCode.Unauthorized;
            return Task.FromResult(new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(
                    """{"access_token":"access-token","expires_in":3600,"sub":"principal"}""",
                    Encoding.UTF8,
                    "application/json")
            });
        }

        private static string DecodeFormValue(string value)
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
    }

    private sealed class CapturingAzureImdsHandler : HttpMessageHandler
    {
        public List<AzureImdsRequest> Requests
        {
            get;
        } = [];
        public HttpStatusCode ResponseStatusCode
        {
            get; init;
        } = HttpStatusCode.OK;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(new AzureImdsRequest(
                request.Method,
                request.Content is not null,
                request.Headers.TryGetValues("Metadata", out IEnumerable<string>? metadataValues)
                    ? metadataValues.Single()
                    : null,
                ParseQuery(request.RequestUri!.Query)));

            const string Json = """{"access_token":"azure-access-token","expires_in":"3600","client_id":"managed-identity-client"}""";
            return Task.FromResult(new HttpResponseMessage(ResponseStatusCode)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json")
            });
        }

        private static IReadOnlyDictionary<string, string> ParseQuery(string query)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                string[] parts = pair.Split('=', 2);
                string key = Uri.UnescapeDataString(parts[0]);
                string value = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
                result[key] = value;
            }

            return result;
        }
    }

    private sealed record AzureImdsRequest(
        HttpMethod Method,
        bool HasContent,
        string? MetadataHeader,
        IReadOnlyDictionary<string, string> Query);
}
