using Dekaf.SchemaRegistry;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public sealed partial class SchemaRegistryCsfleRuleTests
{
    [Test]
    [Arguments(DekAlgorithm.Aes256Gcm, false, false)]
    [Arguments(DekAlgorithm.Aes256Gcm, false, true)]
    [Arguments(DekAlgorithm.Aes256Gcm, true, false)]
    [Arguments(DekAlgorithm.Aes256Gcm, true, true)]
    [Arguments(DekAlgorithm.Aes256Siv, false, false)]
    [Arguments(DekAlgorithm.Aes256Siv, false, true)]
    [Arguments(DekAlgorithm.Aes256Siv, true, false)]
    [Arguments(DekAlgorithm.Aes256Siv, true, true)]
    public async Task FreshReader_DecryptsWithSoftDeletedKey(DekAlgorithm algorithm, bool versioned, bool deleteKek)
    {
        FakeDekRegistryClient client = CreateDekClient();
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(AlgorithmRule(algorithm, rotate: versioned));
        byte[] payload = "historical ciphertext"u8.ToArray();
        byte[] ciphertext = CreateHandler(client).TransformSerializedPayload(payload, context).ToArray();
        Dek originalDek = await client.GetDekAsync("payments-kek", "orders-value", 1, algorithm);
        client.AddDek(new Dek
        {
            KekName = originalDek.KekName,
            Subject = originalDek.Subject,
            Version = originalDek.Version,
            Algorithm = originalDek.Algorithm,
            EncryptedKeyMaterial = originalDek.EncryptedKeyMaterial,
            Timestamp = originalDek.Timestamp,
            Deleted = !deleteKek
        });
        client.AddKek(new Kek
        {
            Name = "payments-kek",
            KmsType = LocalKmsProvider.DefaultType,
            KmsKeyId = "local://payments",
            Deleted = deleteKek
        });
        if (versioned)
        {
            // The reader must fetch the ciphertext's version, even when a newer key exists.
            client.AddDek(new Dek
            {
                KekName = originalDek.KekName,
                Subject = originalDek.Subject,
                Version = 2,
                Algorithm = algorithm,
                KeyMaterial = Convert.ToBase64String(new byte[algorithm == DekAlgorithm.Aes256Siv ? 64 : 32])
            });
        }

        int kekRegistrations = 0;
        client.BeforeRegisterKek = () => kekRegistrations++;
        int dekRegistrations = client.RegisterDekCallCount;
        SchemaRegistryCsfleRuleHandler reader = CreateHandler(client);

        ReadOnlyMemory<byte> decrypted = reader.TransformDeserializedPayload(ciphertext, context);

        await Assert.That(decrypted.Span.SequenceEqual(payload)).IsTrue();
        await Assert.That(kekRegistrations).IsEqualTo(0);
        await Assert.That(client.RegisterDekCallCount).IsEqualTo(dekRegistrations);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task FreshReader_MissingKey_NeverRegistersKeys(bool versioned, bool missingKek)
    {
        SchemaRule rule = CreateRule(parameters: new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["encrypt.kek.name"] = "payments-kek",
            ["encrypt.kms.type"] = LocalKmsProvider.DefaultType,
            ["encrypt.kms.key.id"] = "local://payments",
            ["encrypt.dek.expiry.days"] = versioned ? "1" : "0"
        });
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(rule);
        byte[] ciphertext = CreateHandler(CreateDekClient())
            .TransformSerializedPayload("historical ciphertext"u8.ToArray(), context).ToArray();
        FakeDekRegistryClient readerClient = missingKek ? new FakeDekRegistryClient() : CreateDekClient();
        int kekRegistrations = 0;
        readerClient.BeforeRegisterKek = () => kekRegistrations++;
        SchemaRegistryCsfleRuleHandler reader = CreateHandler(readerClient);

        await Assert.That(() => reader.TransformDeserializedPayload(ciphertext, context))
            .Throws<SchemaRegistryException>();
        await Assert.That(kekRegistrations).IsEqualTo(0);
        await Assert.That(readerClient.RegisterDekCallCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task FreshWriter_ExcludesSoftDeletedKeys(bool deleteKek)
    {
        FakeDekRegistryClient client = CreateDekClient();
        client.AddKek(new Kek
        {
            Name = "payments-kek",
            KmsType = LocalKmsProvider.DefaultType,
            KmsKeyId = "local://payments",
            Deleted = deleteKek
        });
        client.AddDek(new Dek
        {
            KekName = "payments-kek",
            Subject = "orders-value",
            Version = 1,
            Algorithm = DekAlgorithm.Aes256Gcm,
            KeyMaterial = Convert.ToBase64String(new byte[32]),
            Deleted = !deleteKek
        });
        SchemaRegistryCsfleRuleHandler writer = CreateHandler(client);
        SchemaRegistryRuleHandlerContext context = CreateHandlerContext(CreateRule());

        if (deleteKek)
        {
            await Assert.That(() => writer.TransformSerializedPayload("payload"u8.ToArray(), context))
                .Throws<SchemaRegistryRuleException>();
        }
        else
        {
            await Assert.That(() => writer.TransformSerializedPayload("payload"u8.ToArray(), context))
                .Throws<SchemaRegistryException>();
        }
    }
}
