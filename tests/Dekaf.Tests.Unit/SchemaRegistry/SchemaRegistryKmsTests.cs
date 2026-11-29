using System.Security.Cryptography;
using System.Text;
using Dekaf.SchemaRegistry;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed class SchemaRegistryKmsTests
{
    private static readonly byte[] s_kekMaterial =
    [
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F,
        0x10, 0x11, 0x12, 0x13, 0x14, 0x15, 0x16, 0x17,
        0x18, 0x19, 0x1A, 0x1B, 0x1C, 0x1D, 0x1E, 0x1F
    ];

    private static readonly byte[] s_rfc5649Kek =
        Convert.FromHexString("5840DF6E29B02AF1AB493B705BF16EA1AE8338F4DCC176A8");

    [Test]
    public async Task LocalKmsProvider_WrapIsDeterministicAndUnwrapRestoresPlaintext()
    {
        LocalKmsProvider provider = CreateLocalProvider();
        SchemaRegistryKmsKeyReference keyReference = CreateKeyReference();
        byte[] plaintext = Encoding.UTF8.GetBytes("data-encryption-key-material");

        byte[] wrapped1 = await provider.WrapKeyAsync(plaintext, keyReference);
        byte[] wrapped2 = await provider.WrapKeyAsync(plaintext, keyReference);
        byte[] unwrapped = await provider.UnwrapKeyAsync(wrapped1, keyReference);

        await Assert.That(wrapped1).IsEquivalentTo(wrapped2);
        await Assert.That(wrapped1).IsNotEquivalentTo(plaintext);
        await Assert.That(unwrapped).IsEquivalentTo(plaintext);
    }

    [Test]
    public async Task LocalKmsProvider_WrapUnwrap_ShortPlaintextRestoresPlaintext()
    {
        LocalKmsProvider provider = CreateLocalProvider();
        SchemaRegistryKmsKeyReference keyReference = CreateKeyReference();
        byte[] plaintext = "short"u8.ToArray();

        byte[] wrapped = await provider.WrapKeyAsync(plaintext, keyReference);
        byte[] unwrapped = await provider.UnwrapKeyAsync(wrapped, keyReference);

        await Assert.That(wrapped.Length).IsEqualTo(16);
        await Assert.That(unwrapped).IsEquivalentTo(plaintext);
    }

    [Test]
    public async Task LocalKmsProvider_UnwrapRejectsTamperedCiphertext()
    {
        LocalKmsProvider provider = CreateLocalProvider();
        SchemaRegistryKmsKeyReference keyReference = CreateKeyReference();
        byte[] plaintext = "schema-registry-dek"u8.ToArray();
        byte[] wrapped = await provider.WrapKeyAsync(plaintext, keyReference);
        wrapped[0] ^= 0x80;

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            async () => await provider.UnwrapKeyAsync(wrapped, keyReference));

        await Assert.That(exception!.InnerException).IsTypeOf<CryptographicException>();
    }

    [Test]
    public async Task LocalKmsProvider_UnwrapRejectsTruncatedCiphertext()
    {
        LocalKmsProvider provider = CreateLocalProvider();
        SchemaRegistryKmsKeyReference keyReference = CreateKeyReference();
        byte[] plaintext = "schema-registry-dek"u8.ToArray();
        byte[] wrapped = await provider.WrapKeyAsync(plaintext, keyReference);
        byte[] truncated = wrapped[..^1];

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            async () => await provider.UnwrapKeyAsync(truncated, keyReference));

        await Assert.That(exception!.Message).Contains("invalid");
    }

    [Test]
    public async Task ProviderRegistry_WrapUnwrap_RoutesByKmsType()
    {
        LocalKmsProvider provider = CreateLocalProvider(type: "test-local");
        var registry = new SchemaRegistryKmsProviderRegistry([provider]);
        SchemaRegistryKmsKeyReference keyReference = CreateKeyReference(kmsType: "test-local");
        byte[] plaintext = "schema-registry-dek"u8.ToArray();

        byte[] wrapped = await registry.WrapKeyAsync(plaintext, keyReference);
        byte[] unwrapped = await registry.UnwrapKeyAsync(wrapped, keyReference);

        await Assert.That(registry.TryGetProvider("TEST-LOCAL", out ISchemaRegistryKmsProvider? resolved)).IsTrue();
        await Assert.That(resolved).IsSameReferenceAs(provider);
        await Assert.That(unwrapped).IsEquivalentTo(plaintext);
    }

    [Test]
    public async Task ProviderRegistry_DuplicateProviderType_Throws()
    {
        LocalKmsProvider provider1 = CreateLocalProvider(type: "local-kms");
        LocalKmsProvider provider2 = CreateLocalProvider(type: "LOCAL-KMS");

        await Assert.That(() => new SchemaRegistryKmsProviderRegistry([provider1, provider2]))
            .Throws<ArgumentException>()
            .WithMessageContaining("LOCAL-KMS");
    }

    [Test]
    public async Task Options_CreateProviderRegistry_UsesConfiguredProviders()
    {
        var options = new SchemaRegistryKmsOptions();
        LocalKmsProvider provider = CreateLocalProvider();
        options.Providers.Add(provider);
        SchemaRegistryKmsProviderRegistry registry = options.CreateProviderRegistry();

        byte[] wrapped = await registry.WrapKeyAsync(
            "offline-dek"u8.ToArray(),
            CreateKeyReference());

        await Assert.That(wrapped).IsNotEmpty();
    }

    [Test]
    public async Task LocalKmsProvider_CopiesConfiguredKeyMaterial()
    {
        byte[] originalKek = s_kekMaterial.ToArray();
        var provider = new LocalKmsProvider(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["local://payments"] = originalKek
        });
        originalKek.AsSpan().Clear();

        byte[] plaintext = "copied-key-material"u8.ToArray();
        byte[] wrapped = await provider.WrapKeyAsync(plaintext, CreateKeyReference());
        byte[] unwrapped = await provider.UnwrapKeyAsync(wrapped, CreateKeyReference());

        await Assert.That(unwrapped).IsEquivalentTo(plaintext);
    }

    [Test]
    public async Task LocalKmsProvider_InvalidKeyMaterialLength_Throws()
    {
        await Assert.That(() =>
            new LocalKmsProvider(new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["local://bad"] = [1, 2, 3]
            }))
            .Throws<ArgumentException>()
            .WithMessageContaining("128, 192, or 256 bits");
    }

    [Test]
    public async Task Registry_UnknownProvider_DoesNotLeakKeyMaterial()
    {
        var registry = new SchemaRegistryKmsProviderRegistry([]);
        byte[] secret = Encoding.UTF8.GetBytes("super-secret-dek-material");

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            async () => await registry.WrapKeyAsync(
                secret,
                CreateKeyReference(kmsType: "missing-kms")));

        await Assert.That(exception!.Message).DoesNotContain("super-secret");
        await Assert.That(exception.Message).DoesNotContain(Convert.ToBase64String(secret));
    }

    [Test]
    public async Task LocalKmsProvider_UnwrapFailure_DoesNotLeakEncryptedMaterial()
    {
        LocalKmsProvider provider = CreateLocalProvider();
        byte[] encrypted = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            async () => await provider.UnwrapKeyAsync(encrypted, CreateKeyReference()));

        await Assert.That(exception!.Message).DoesNotContain(Convert.ToHexString(encrypted));
        await Assert.That(exception.Message).Contains("invalid");
    }

    private static LocalKmsProvider CreateLocalProvider(string type = LocalKmsProvider.DefaultType)
    {
        return new(new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["local://payments"] = s_kekMaterial
        }, type);
    }

    private static SchemaRegistryKmsKeyReference CreateKeyReference(
        string kmsType = LocalKmsProvider.DefaultType)
    {
        return new()
        {
            KmsType = kmsType,
            KmsKeyId = "local://payments",
            KmsProps = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["environment"] = "test"
            }
        };
    }
}
