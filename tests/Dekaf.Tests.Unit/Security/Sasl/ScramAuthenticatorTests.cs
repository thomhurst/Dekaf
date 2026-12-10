using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dekaf.Security.Sasl;

namespace Dekaf.Tests.Unit.Security.Sasl;

public class ScramAuthenticatorTests
{
    [Test]
    public async Task Hmac_ScramSha256_MatchesInstanceHmac()
    {
        byte[] key = "test-key"u8.ToArray();
        byte[] message = "test-message"u8.ToArray();

        byte[] result = InvokeHmac(SaslMechanism.ScramSha256, key, message);

        using var hmac = new HMACSHA256(key);
        await Assert.That(result).IsEquivalentTo(hmac.ComputeHash(message));
    }

    [Test]
    public async Task Hmac_ScramSha512_MatchesInstanceHmac()
    {
        byte[] key = "test-key"u8.ToArray();
        byte[] message = "test-message"u8.ToArray();

        byte[] result = InvokeHmac(SaslMechanism.ScramSha512, key, message);

        using var hmac = new HMACSHA512(key);
        await Assert.That(result).IsEquivalentTo(hmac.ComputeHash(message));
    }

    [Test]
    public async Task GetInitialResponse_DefaultScram_DoesNotIncludeTokenAuthExtension()
    {
        var authenticator = new ScramAuthenticator(SaslMechanism.ScramSha256, "user", "password");

        string message = Encoding.UTF8.GetString(authenticator.GetInitialResponse());

        await Assert.That(message).DoesNotContain("tokenauth=true");
    }

    [Test]
    public async Task GetInitialResponse_TokenAuth_IncludesTokenAuthExtension()
    {
        var authenticator = new ScramAuthenticator(
            SaslMechanism.ScramSha256,
            "token-id",
            "token-hmac",
            tokenAuth: true);

        string message = Encoding.UTF8.GetString(authenticator.GetInitialResponse());

        await Assert.That(message).StartsWith("n,,n=token-id,r=");
        await Assert.That(message).Contains(",tokenauth=true");
    }

    [Test]
    public async Task GetInitialResponse_UsernameWithEqualsAndComma_EscapesThemAsSaslName()
    {
        // RFC 5802 saslname: '=' becomes "=3D" and ',' becomes "=2C". '=' goes first, so the
        // '=' that "=2C" introduces is not escaped again.
        var authenticator = new ScramAuthenticator(SaslMechanism.ScramSha256, "team,a=b", "password");

        string message = Encoding.UTF8.GetString(authenticator.GetInitialResponse());

        await Assert.That(message).StartsWith("n,,n=team=2Ca=3Db,r=");
    }

    [Test]
    [Arguments(SaslMechanism.ScramSha256, "SCRAM-SHA-256")]
    [Arguments(SaslMechanism.ScramSha512, "SCRAM-SHA-512")]
    public async Task MechanismName_IsTheNameTheHandshakeSends(SaslMechanism mechanism, string expected)
    {
        var authenticator = new ScramAuthenticator(mechanism, "user", "password");

        await Assert.That(authenticator.MechanismName).IsEqualTo(expected);
    }

    private static byte[] InvokeHmac(SaslMechanism mechanism, byte[] key, byte[] message)
    {
        var authenticator = new ScramAuthenticator(mechanism, "user", "password");
        MethodInfo? method = typeof(ScramAuthenticator).GetMethod(
            "Hmac",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: [typeof(byte[]), typeof(byte[])],
            modifiers: null);

        return (byte[])method!.Invoke(authenticator, [key, message])!;
    }
}
