using System.Net;
using Amazon.KeyManagementService;
using Amazon.KeyManagementService.Model;
using Amazon.Runtime;
using Dekaf.SchemaRegistry;
using Dekaf.SchemaRegistry.Kms.Aws;
using NSubstitute;

namespace Dekaf.Tests.Unit.SchemaRegistry;

public partial class AwsKmsProviderTests
{
    private const string KeyArn = "arn:aws:kms:eu-west-2:123456789012:key/1234";

    // Only ends a hung test. A tight limit would measure how busy the machine is.
    private static readonly TimeSpan s_disposeHangTimeout = TimeSpan.FromSeconds(30);

    [Test]
    public async Task WrapAndUnwrap_UseAwsKmsEnvelopeOperations()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        EncryptRequest? encryptRequest = null;
        DecryptRequest? decryptRequest = null;
        client.EncryptAsync(Arg.Do<EncryptRequest>(request => encryptRequest = request), Arg.Any<CancellationToken>())
            .Returns(new EncryptResponse { CiphertextBlob = new MemoryStream([4, 5, 6]) });
        client.DecryptAsync(Arg.Do<DecryptRequest>(request => decryptRequest = request), Arg.Any<CancellationToken>())
            .Returns(new DecryptResponse { Plaintext = new MemoryStream([1, 2, 3]) });
        using var provider = new AwsKmsProvider(client);
        SchemaRegistryKmsKeyReference keyReference = CreateKeyReference();

        byte[] encrypted = await provider.WrapKeyAsync(new byte[] { 1, 2, 3 }, keyReference);
        byte[] decrypted = await provider.UnwrapKeyAsync(encrypted, keyReference);

        await Assert.That(encrypted).IsEquivalentTo(new byte[] { 4, 5, 6 });
        await Assert.That(decrypted).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(encryptRequest!.KeyId).IsEqualTo(KeyArn);
        await Assert.That(ReadAll(encryptRequest.Plaintext)).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(decryptRequest!.KeyId).IsEqualTo(KeyArn);
        await Assert.That(ReadAll(decryptRequest.CiphertextBlob)).IsEquivalentTo(new byte[] { 4, 5, 6 });
    }

    [Test]
    public async Task ConfluentKeyUri_StripsProviderPrefix()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        EncryptRequest? captured = null;
        client.EncryptAsync(Arg.Do<EncryptRequest>(request => captured = request), Arg.Any<CancellationToken>())
            .Returns(new EncryptResponse { CiphertextBlob = new MemoryStream([9]) });
        using var provider = new AwsKmsProvider(client);

        await provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference(AwsKmsProvider.KeyUriPrefix + KeyArn));

        await Assert.That(captured!.KeyId).IsEqualTo(KeyArn);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AwsFailure_IsSanitizedWithoutSensitiveCause(bool wrap)
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        var failure = new AmazonKeyManagementServiceException("secret provider response");
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromException<EncryptResponse>(failure));
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>()).Returns(_ => Task.FromException<DecryptResponse>(failure));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = wrap
            ? await Assert.ThrowsAsync<SchemaRegistryKmsException>(() => provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask())
            : await Assert.ThrowsAsync<SchemaRegistryKmsException>(() => provider.UnwrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message).IsEqualTo(wrap ? "AWS KMS wrap failed." : "AWS KMS unwrap failed.");
        await Assert.That(exception.InnerException).IsNull();
        await Assert.That(exception.ToString()).DoesNotContain("secret provider response");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AwsClientFailure_IsSanitizedWithoutSensitiveCause(bool wrap)
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        var failure = new AmazonClientException("credential provider response: sensitive");
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<EncryptResponse>(failure));
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DecryptResponse>(failure));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = wrap
            ? await Assert.ThrowsAsync<SchemaRegistryKmsException>(
                () => provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask())
            : await Assert.ThrowsAsync<SchemaRegistryKmsException>(
                () => provider.UnwrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message)
            .IsEqualTo(wrap ? "AWS KMS wrap failed." : "AWS KMS unwrap failed.");
        await Assert.That(exception.Message).DoesNotContain("sensitive");
        await Assert.That(exception.InnerException).IsNull();
        await Assert.That(exception.ToString()).DoesNotContain("sensitive");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TransportFailure_IsSanitizedWithoutSensitiveCause(bool wrap)
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        Exception failure = wrap
            ? new HttpRequestException("transport response: sensitive")
            : new TimeoutException("timeout response: sensitive");
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<EncryptResponse>(failure));
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DecryptResponse>(failure));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = wrap
            ? await Assert.ThrowsAsync<SchemaRegistryKmsException>(
                () => provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask())
            : await Assert.ThrowsAsync<SchemaRegistryKmsException>(
                () => provider.UnwrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message)
            .IsEqualTo(wrap ? "AWS KMS wrap failed." : "AWS KMS unwrap failed.");
        await Assert.That(exception.InnerException).IsNull();
        await Assert.That(exception.ToString()).DoesNotContain("sensitive");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DisposedTransportFailure_IsSanitizedWithoutSensitiveCause(bool wrap)
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        var failure = new ObjectDisposedException("HttpClient", "disposed transport: sensitive");
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<EncryptResponse>(failure));
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DecryptResponse>(failure));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = wrap
            ? await Assert.ThrowsAsync<SchemaRegistryKmsException>(
                () => provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask())
            : await Assert.ThrowsAsync<SchemaRegistryKmsException>(
                () => provider.UnwrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message)
            .IsEqualTo(wrap ? "AWS KMS wrap failed." : "AWS KMS unwrap failed.");
        await Assert.That(exception.InnerException).IsNull();
        await Assert.That(exception.ToString()).DoesNotContain("sensitive");
    }

    [Test]
    public async Task MalformedCiphertext_IsReportedWithoutMaterial()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DecryptResponse>(new InvalidCiphertextException("ciphertext: sensitive")));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            () => provider.UnwrapKeyAsync(new byte[] { 1, 2, 3 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message).IsEqualTo("AWS KMS unwrap failed.");
        await Assert.That(exception.Message).DoesNotContain("sensitive");
    }

    [Test]
    public async Task Unwrap_ZeroesNonExposablePlaintextStream()
    {
        byte[] plaintext = new byte[] { 1, 2, 3 };
        var stream = new MemoryStream(plaintext);
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(new DecryptResponse { Plaintext = stream });
        using var provider = new AwsKmsProvider(client);

        byte[] unwrapped = await provider.UnwrapKeyAsync(new byte[] { 4, 5, 6 }, CreateKeyReference());

        await Assert.That(stream.TryGetBuffer(out _)).IsFalse();
        await Assert.That(unwrapped).IsEquivalentTo(new byte[] { 1, 2, 3 });
        await Assert.That(plaintext).IsEquivalentTo(new byte[] { 0, 0, 0 });
    }

    [Test]
    public async Task WrongKey_IsReportedWithoutKeyMaterial()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.DecryptAsync(Arg.Any<DecryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<DecryptResponse>(new IncorrectKeyException("wrong key: sensitive")));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            () => provider.UnwrapKeyAsync(new byte[] { 1, 2, 3 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message).IsEqualTo("AWS KMS unwrap failed.");
        await Assert.That(exception.Message).DoesNotContain("sensitive");
    }

    [Test]
    public async Task AuthorizationFailure_IsReportedWithoutProviderResponse()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        var denied = new AmazonKeyManagementServiceException(
            "access response: sensitive",
            ErrorType.Sender,
            "AccessDeniedException",
            "request-id",
            HttpStatusCode.Forbidden);
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<EncryptResponse>(denied));
        using var provider = new AwsKmsProvider(client);

        SchemaRegistryKmsException? exception = await Assert.ThrowsAsync<SchemaRegistryKmsException>(
            () => provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask());

        await Assert.That(exception!.Message).IsEqualTo("AWS KMS wrap failed.");
        await Assert.That(exception.Message).DoesNotContain("sensitive");
        await Assert.That(exception.InnerException).IsNull();
        await Assert.That(exception.ToString()).DoesNotContain("sensitive");
    }

    [Test]
    public async Task Cancellation_IsPropagatedToInFlightAwsCall()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        using var cancellation = new CancellationTokenSource();
        CancellationToken operationToken = default;
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                operationToken = call.Arg<CancellationToken>();
                return WaitForCancellationAsync(operationToken);
            });
        using var provider = new AwsKmsProvider(client);
        Task<byte[]> operation = provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference(), cancellation.Token).AsTask();

        cancellation.Cancel();

        await Assert.That(async () => await operation)
            .Throws<OperationCanceledException>();
        await Assert.That(operationToken.IsCancellationRequested).IsTrue();
        await client.Received(1).EncryptAsync(Arg.Any<EncryptRequest>(), operationToken);
    }

    [Test]
    public async Task SharedProvider_IsThreadSafe()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => EchoAfterYieldAsync(call.Arg<EncryptRequest>()));
        using var provider = new AwsKmsProvider(client);

        Task<byte[]>[] operations = Enumerable.Range(1, 32)
            .Select(value => provider.WrapKeyAsync(new byte[] { (byte)value }, CreateKeyReference()).AsTask())
            .ToArray();
        byte[][] results = await Task.WhenAll(operations);

        for (int index = 0; index < results.Length; index++)
        {
            await Assert.That(results[index]).IsEquivalentTo(new byte[] { (byte)(index + 1) });
        }
    }

    [Test]
    public async Task OwnedClient_IsDisposedWithProvider()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        using var provider = new AwsKmsProvider(client, ownsClient: true);

        provider.Dispose();
        provider.Dispose();

        client.Received(1).Dispose();
        await Assert.That(async () => await provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()))
            .Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task Dispose_CancelsActiveOperationBeforeDisposingOwnedClient()
    {
        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                operationStarted.SetResult();
                return WaitForCancellationAsync(call.Arg<CancellationToken>());
            });
        using var provider = new AwsKmsProvider(client, ownsClient: true);

        Task<byte[]> wrapTask = provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask();
        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await Task.Run(provider.Dispose).WaitAsync(s_disposeHangTimeout);

        await Assert.That(async () => await wrapTask).Throws<OperationCanceledException>();
        client.Received(1).Dispose();
    }

    [Test]
    public async Task Dispose_ReturnsPromptlyWhenActiveOperationIgnoresCancellation()
    {
        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operationCompletion = new TaskCompletionSource<EncryptResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                operationStarted.SetResult();
                return operationCompletion.Task;
            });
        using var provider = new AwsKmsProvider(client, ownsClient: true);
        Task<byte[]> wrapTask = provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask();
        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            // The operation completes only after this returns, so Dispose cannot have waited for it.
            await Task.Run(provider.Dispose).WaitAsync(s_disposeHangTimeout);

            await Assert.That(wrapTask.IsCompleted).IsFalse();
            client.Received(1).Dispose();
            operationCompletion.SetResult(CreateEncryptResponse());
            await Assert.That(await wrapTask.WaitAsync(TimeSpan.FromSeconds(5)))
                .IsEquivalentTo(new byte[] { 4, 5, 6 });
        }
        finally
        {
            operationCompletion.TrySetResult(CreateEncryptResponse());
            await wrapTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task Dispose_ReturnsPromptlyWhenCancellationCallbackBlocks()
    {
        var operationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callbackRelease = new ManualResetEventSlim();
        var operationCompletion = new TaskCompletionSource<EncryptResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                _ = call.Arg<CancellationToken>().Register(() =>
                {
                    callbackEntered.SetResult();
                    callbackRelease.Wait();
                });
                operationStarted.SetResult();
                return operationCompletion.Task;
            });
        using var provider = new AwsKmsProvider(client, ownsClient: true);
        Task<byte[]> wrapTask = provider.WrapKeyAsync(new byte[] { 1 }, CreateKeyReference()).AsTask();
        await operationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var disposeTask = Task.Run(provider.Dispose);

        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await disposeTask.WaitAsync(s_disposeHangTimeout);
            client.Received(1).Dispose();
        }
        finally
        {
            callbackRelease.Set();
            operationCompletion.TrySetResult(CreateEncryptResponse());
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));
            await wrapTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    public async Task InvalidReference_IsRejectedBeforeAwsCall()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        using var provider = new AwsKmsProvider(client);
        var reference = new SchemaRegistryKmsKeyReference
        {
            KmsType = "gcp-kms",
            KmsKeyId = KeyArn
        };

        await Assert.That(async () => await provider.WrapKeyAsync(new byte[] { 1 }, reference))
            .Throws<SchemaRegistryKmsException>();
        await client.DidNotReceiveWithAnyArgs().EncryptAsync(default!, default);
    }

    [Test]
    public async Task CustomType_ResolvesMatchingRegionalProvider()
    {
        const string RegionalType = "aws-kms-eu-west-2";
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        client.EncryptAsync(Arg.Any<EncryptRequest>(), Arg.Any<CancellationToken>())
            .Returns(new EncryptResponse { CiphertextBlob = new MemoryStream([9]) });
        using var provider = new AwsKmsProvider(client, type: RegionalType);

        byte[] encrypted = await provider.WrapKeyAsync(
            new byte[] { 1 },
            CreateKeyReference(KeyArn, RegionalType));

        await Assert.That(provider.Type).IsEqualTo(RegionalType);
        await Assert.That(encrypted).IsEquivalentTo(new byte[] { 9 });
        await client.Received(1).EncryptAsync(
            Arg.Is<EncryptRequest>(request => request.KeyId == KeyArn),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task EmptyCustomType_IsRejected()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();

        await Assert.That(() => new AwsKmsProvider(client, type: " "))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task EmptyKeyIdentifier_IsRejectedBeforeAwsCall()
    {
        IAmazonKeyManagementService client = Substitute.For<IAmazonKeyManagementService>();
        using var provider = new AwsKmsProvider(client);
        var reference = new SchemaRegistryKmsKeyReference
        {
            KmsType = AwsKmsProvider.DefaultType,
            KmsKeyId = null!
        };

        await Assert.That(async () => await provider.WrapKeyAsync(new byte[] { 1 }, reference))
            .Throws<SchemaRegistryKmsException>();
        await client.DidNotReceiveWithAnyArgs().EncryptAsync(default!, default);
    }

    private static SchemaRegistryKmsKeyReference CreateKeyReference(
        string keyId = KeyArn,
        string type = AwsKmsProvider.DefaultType)
    {
        return new()
        {
            KmsType = type,
            KmsKeyId = keyId
        };
    }

    private static byte[] ReadAll(MemoryStream stream)
    {
        return stream.ToArray();
    }

    private static EncryptResponse CreateEncryptResponse()
    {
        return new()
        {
            CiphertextBlob = new MemoryStream([4, 5, 6])
        };
    }

    private static async Task<EncryptResponse> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Cancellation was not observed.");
    }

    private static async Task<EncryptResponse> EchoAfterYieldAsync(EncryptRequest request)
    {
        await Task.Yield();
        return new EncryptResponse { CiphertextBlob = new MemoryStream(ReadAll(request.Plaintext)) };
    }
}
