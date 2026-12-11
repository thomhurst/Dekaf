using System.Buffers;
using Dekaf.Compression;
using Dekaf.Protocol.Records;

namespace Dekaf.Tests.Unit.Compression;

public class CompressionCodecRegistryTests
{
    [Test]
    public async Task Constructor_RegistersNoneByDefault()
    {
        var registry = new CompressionCodecRegistry();
        await Assert.That(registry.IsSupported(CompressionType.None)).IsTrue();
    }

    [Test]
    public async Task Constructor_RegistersGzipByDefault()
    {
        var registry = new CompressionCodecRegistry();
        await Assert.That(registry.IsSupported(CompressionType.Gzip)).IsTrue();
    }

    [Test]
    public async Task IsSupported_RegisteredType_ReturnsTrue()
    {
        var registry = new CompressionCodecRegistry();
        await Assert.That(registry.IsSupported(CompressionType.None)).IsTrue();
    }

    [Test]
    public async Task IsSupported_UnregisteredType_ReturnsFalse()
    {
        var registry = new CompressionCodecRegistry();
        await Assert.That(registry.IsSupported(CompressionType.Lz4)).IsFalse();
    }

    [Test]
    public async Task GetCodec_RegisteredType_ReturnsCodec()
    {
        var registry = new CompressionCodecRegistry();
        ICompressionCodec codec = registry.GetCodec(CompressionType.None);
        await Assert.That(codec).IsNotNull();
        await Assert.That(codec.Type).IsEqualTo(CompressionType.None);
    }

    [Test]
    public async Task GetCodec_RegisteredGzip_ReturnsGzipCodec()
    {
        var registry = new CompressionCodecRegistry();
        ICompressionCodec codec = registry.GetCodec(CompressionType.Gzip);
        await Assert.That(codec).IsNotNull();
        await Assert.That(codec).IsTypeOf<GzipCompressionCodec>();
    }

    [Test]
    public async Task GetCodec_UnregisteredType_ThrowsNotSupportedException()
    {
        var registry = new CompressionCodecRegistry();

        Func<ICompressionCodec> act = () => registry.GetCodec(CompressionType.Snappy);

        await Assert.That(act).Throws<NotSupportedException>();
    }

    [Test]
    [Arguments(CompressionType.Snappy)]
    [Arguments(CompressionType.Lz4)]
    [Arguments(CompressionType.Zstd)]
    [Arguments(CompressionType.Brotli)]
    public async Task GetCodec_UnregisteredOptionalCodec_NamesItsPackageAndRegistration(CompressionType type)
    {
        var registry = new CompressionCodecRegistry();

        NotSupportedException? exception = await Assert.That(() => registry.GetCodec(type))
            .Throws<NotSupportedException>();

        await Assert.That(exception).IsTypeOf<CompressionCodecNotRegisteredException>();
        await Assert.That(((CompressionCodecNotRegisteredException)exception!).Type).IsEqualTo(type);
        await Assert.That(exception!.Message).Contains($"Dekaf.Compression.{type} package");
        await Assert.That(exception.Message).Contains($"CompressionCodecRegistry.Default.Add{type}()");
    }

    [Test]
    public async Task GetCodec_UnknownCompressionType_IsNotReportedAsMissingPackage()
    {
        var registry = new CompressionCodecRegistry();

        NotSupportedException? exception = await Assert.That(() => registry.GetCodec((CompressionType)6))
            .Throws<NotSupportedException>();

        await Assert.That(exception).IsNotTypeOf<CompressionCodecNotRegisteredException>();
    }

    [Test]
    public async Task Register_CustomCodec_ThenGetCodecReturnsIt()
    {
        var registry = new CompressionCodecRegistry();
        var customCodec = new NoneCompressionCodec(); // reuse as a stand-in
        // Create a wrapper to simulate a custom type
        registry.Register(customCodec);

        ICompressionCodec codec = registry.GetCodec(CompressionType.None);
        await Assert.That(codec).IsSameReferenceAs(customCodec);
    }

    [Test]
    public async Task Register_OverwritesExistingCodec()
    {
        var registry = new CompressionCodecRegistry();
        ICompressionCodec originalCodec = registry.GetCodec(CompressionType.None);

        var newCodec = new NoneCompressionCodec();
        registry.Register(newCodec);

        ICompressionCodec codec = registry.GetCodec(CompressionType.None);
        await Assert.That(codec).IsSameReferenceAs(newCodec);
        await Assert.That(codec).IsNotSameReferenceAs(originalCodec);
    }

    [Test]
    public async Task Default_IsNotNull()
    {
        await Assert.That(CompressionCodecRegistry.Default).IsNotNull();
    }

    [Test]
    public async Task Default_SupportsNone()
    {
        await Assert.That(CompressionCodecRegistry.Default.IsSupported(CompressionType.None)).IsTrue();
    }

    [Test]
    public async Task Default_SupportsGzip()
    {
        await Assert.That(CompressionCodecRegistry.Default.IsSupported(CompressionType.Gzip)).IsTrue();
    }

    [Test]
    public async Task WithCompressionLevel_CustomCodec_CreatesLocalCodecAndPreservesOtherRegistrations()
    {
        var registry = new CompressionCodecRegistry { DefaultCompressionLevel = 3 };
        var original = new ConfigurableCodec(3);
        registry.Register(original);
        ICompressionCodec gzip = registry.GetCodec(CompressionType.Gzip);

        CompressionCodecRegistry configured = registry.WithCompressionLevel(CompressionType.Lz4, 9);

        await Assert.That(((ConfigurableCodec)configured.GetCodec(CompressionType.Lz4)).Level).IsEqualTo(9);
        await Assert.That(registry.GetCodec(CompressionType.Lz4)).IsSameReferenceAs(original);
        await Assert.That(original.Level).IsEqualTo(3);
        await Assert.That(configured.GetCodec(CompressionType.Gzip)).IsSameReferenceAs(gzip);
        await Assert.That(registry.DefaultCompressionLevel).IsEqualTo(3);
        await Assert.That(configured.DefaultCompressionLevel).IsEqualTo(3);
    }

    [Test]
    public async Task WithCompressionLevel_CodecWithoutLevels_DoesNotChangeRegistry()
    {
        var registry = new CompressionCodecRegistry();
        ICompressionCodec codec = registry.GetCodec(CompressionType.None);

        CompressionCodecRegistry configured = registry.WithCompressionLevel(CompressionType.None, 9);

        await Assert.That(configured).IsSameReferenceAs(registry);
        await Assert.That(configured.GetCodec(CompressionType.None)).IsSameReferenceAs(codec);
        await Assert.That(configured.DefaultCompressionLevel).IsNull();
    }

    [Test]
    public async Task Register_ReplacesBuiltInCodec_ForEveryLookup()
    {
        var registry = new CompressionCodecRegistry();
        var replacement = new GzipCompressionCodec(9);

        registry.Register(replacement);

        await Assert.That(registry.GetCodec(CompressionType.Gzip)).IsSameReferenceAs(replacement);
        await Assert.That(registry.GetCodecForBatch(CompressionType.Gzip, 42)).IsSameReferenceAs(replacement);
        await Assert.That(registry.IsSupported(CompressionType.Gzip)).IsTrue();
    }

    [Test]
    public async Task Register_TypeOutsideProtocolValues_IsFoundThroughTheDictionary()
    {
        var registry = new CompressionCodecRegistry();
        var custom = new CustomTypeCodec((CompressionType)42);

        registry.Register(custom);

        await Assert.That(registry.GetCodec((CompressionType)42)).IsSameReferenceAs(custom);
        await Assert.That(registry.GetCodecForBatch((CompressionType)42, 7)).IsSameReferenceAs(custom);
        await Assert.That(registry.IsSupported((CompressionType)42)).IsTrue();
        await Assert.That(() => registry.GetCodec((CompressionType)43)).Throws<NotSupportedException>();
        await Assert.That(() => registry.GetCodec((CompressionType)(-1))).Throws<NotSupportedException>();
    }

    [Test]
    public async Task WithCompressionLevel_Copy_DoesNotShareLaterRegistrations()
    {
        var registry = new CompressionCodecRegistry();
        registry.Register(new ConfigurableCodec(1));
        CompressionCodecRegistry configured = registry.WithCompressionLevel(CompressionType.Lz4, 5);
        ICompressionCodec configuredLz4 = configured.GetCodec(CompressionType.Lz4);

        var later = new ConfigurableCodec(9);
        registry.Register(later);
        var laterSnappy = new CustomTypeCodec(CompressionType.Snappy);
        registry.Register(laterSnappy);

        await Assert.That(registry.GetCodec(CompressionType.Lz4)).IsSameReferenceAs(later);
        await Assert.That(configured.GetCodec(CompressionType.Lz4)).IsSameReferenceAs(configuredLz4);
        await Assert.That(((ConfigurableCodec)configuredLz4).Level).IsEqualTo(5);
        await Assert.That(configured.GetCodec(CompressionType.Gzip)).IsSameReferenceAs(registry.GetCodec(CompressionType.Gzip));
        await Assert.That(configured.IsSupported(CompressionType.Snappy)).IsFalse();
        await Assert.That(() => configured.GetCodecForBatch(CompressionType.Snappy, 3)).Throws<CompressionCodecNotRegisteredException>();
    }

    private sealed class CustomTypeCodec(CompressionType type) : ICompressionCodec
    {
        public CompressionType Type => type;
        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
    }

    private sealed class ConfigurableCodec(int level) : ICompressionCodecWithLevel
    {
        public int Level
        {
            get;
        } = level;
        public CompressionType Type => CompressionType.Lz4;
        public ICompressionCodec WithCompressionLevel(int compressionLevel)
        {
            return new ConfigurableCodec(compressionLevel);
        }
        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
    }
}
