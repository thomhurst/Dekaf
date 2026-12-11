using System.Buffers;
using System.Reflection;
using BenchmarkDotNet.Attributes;
using Dekaf.Benchmarks.Infrastructure;
using Dekaf.Compression;
using Dekaf.Compression.Brotli;
using Dekaf.Compression.Lz4;
using Dekaf.Compression.Snappy;
using Dekaf.Compression.Zstd;
using Dekaf.Networking;
using Dekaf.Producer;
using Dekaf.Protocol;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Compression codec benchmarks.
/// Tests Snappy codecs, producer precompression buffer ownership across codecs (including the Brotli add-on),
/// and fetched batch reads.
/// </summary>
[MemoryDiagnoser]
[ThroughputJob]
public class CompressionBenchmarks
{
    private readonly SnappyCompressionCodec _codec = new();

    private byte[] _smallData = null!;
    private byte[] _largeData = null!;
    private byte[] _smallCompressed = null!;
    private byte[] _largeCompressed = null!;
    private ArrayBufferWriter<byte> _outputBuffer = null!;

    private RecordBatch _batch1MB = null!;
    private RecordBatch _batch5MB = null!;
    private Action _zstd1MB = null!;
    private Action _zstd5MB = null!;
    private Action _lz41MB = null!;
    private Action _lz45MB = null!;
    private Action _snappy1MB = null!;
    private Action _snappy5MB = null!;
    private Action _gzip1MB = null!;
    private Action _brotli1MB = null!;
    private CompressionCodecRegistry _registry = null!;
    private byte[] _zstdBatchWire = null!;
    private PooledResponseMemory _zstdBatchFrame = null!;
    private byte[] _zstdStreamedBatchWire = null!;
    private PooledResponseMemory _zstdStreamedBatchFrame = null!;
    private byte[] _gzipBatchWire = null!;
    private PooledResponseMemory _gzipBatchFrame = null!;
    private byte[] _brotliBatchWire = null!;
    private PooledResponseMemory _brotliBatchFrame = null!;
    private byte[] _lz4BatchWire = null!;
    private PooledResponseMemory _lz4BatchFrame = null!;
    private byte[] _snappyBatchWire = null!;
    private PooledResponseMemory _snappyBatchFrame = null!;
    private Dekaf.Consumer.FetchBufferMemoryPool _fetchBudget = null!;

    [GlobalSetup]
    public void Setup()
    {
        _smallData = GenerateTestData(1024);           // 1 KB
        _largeData = GenerateTestData(1024 * 1024);    // 1 MB

        var registry = new CompressionCodecRegistry();
        registry.AddZstd().AddLz4().AddSnappy().AddBrotli();
        byte[] data1MB = GenerateMixedData(1024 * 1024);
        byte[] data5MB = GenerateMixedData(5 * 1024 * 1024);
        _batch1MB = new RecordBatch();
        _batch1MB.SetPreEncodedRecords(data1MB);
        _batch5MB = new RecordBatch();
        _batch5MB.SetPreEncodedRecords(data5MB);
        _zstd1MB = BindPreCompression(_batch1MB, registry, CompressionType.Zstd, data1MB);
        _zstd5MB = BindPreCompression(_batch5MB, registry, CompressionType.Zstd, data5MB);
        _lz41MB = BindPreCompression(_batch1MB, registry, CompressionType.Lz4, data1MB);
        _lz45MB = BindPreCompression(_batch5MB, registry, CompressionType.Lz4, data5MB);
        _snappy1MB = BindPreCompression(_batch1MB, registry, CompressionType.Snappy, data1MB);
        _snappy5MB = BindPreCompression(_batch5MB, registry, CompressionType.Snappy, data5MB);
        _gzip1MB = BindPreCompression(_batch1MB, registry, CompressionType.Gzip, data1MB);
        _brotli1MB = BindPreCompression(_batch1MB, registry, CompressionType.Brotli, data1MB);
        _registry = registry;
        _zstdBatchWire = CreateBatchWire(registry, CompressionType.Zstd);
        _zstdBatchFrame = PooledResponseMemory.Create(_zstdBatchWire, _zstdBatchWire.Length, isPooled: false, offset: 0);
        var streamedRegistry = new CompressionCodecRegistry();
        streamedRegistry.Register(new StreamedZstdCodec());
        _zstdStreamedBatchWire = CreateBatchWire(streamedRegistry, CompressionType.Zstd);
        _zstdStreamedBatchFrame = PooledResponseMemory.Create(_zstdStreamedBatchWire, _zstdStreamedBatchWire.Length, isPooled: false, offset: 0);
        _gzipBatchWire = CreateBatchWire(registry, CompressionType.Gzip);
        _gzipBatchFrame = PooledResponseMemory.Create(_gzipBatchWire, _gzipBatchWire.Length, isPooled: false, offset: 0);
        _brotliBatchWire = CreateBatchWire(registry, CompressionType.Brotli);
        _brotliBatchFrame = PooledResponseMemory.Create(_brotliBatchWire, _brotliBatchWire.Length, isPooled: false, offset: 0);
        _lz4BatchWire = CreateBatchWire(registry, CompressionType.Lz4);
        _lz4BatchFrame = PooledResponseMemory.Create(_lz4BatchWire, _lz4BatchWire.Length, isPooled: false, offset: 0);
        _snappyBatchWire = CreateBatchWire(registry, CompressionType.Snappy);
        _snappyBatchFrame = PooledResponseMemory.Create(_snappyBatchWire, _snappyBatchWire.Length, isPooled: false, offset: 0);
        _fetchBudget = new Dekaf.Consumer.FetchBufferMemoryPool(100L * 1024 * 1024);

        _outputBuffer = new ArrayBufferWriter<byte>(2 * 1024 * 1024);

        _codec.Compress(new ReadOnlySequence<byte>(_smallData), _outputBuffer);
        _smallCompressed = _outputBuffer.WrittenSpan.ToArray();
        _outputBuffer.Clear();

        _codec.Compress(new ReadOnlySequence<byte>(_largeData), _outputBuffer);
        _largeCompressed = _outputBuffer.WrittenSpan.ToArray();
        _outputBuffer.Clear();
    }

    // No [IterationSetup]: its presence would force single-invocation iterations
    // (cold single-shot Tier-0 samples, meaningless statistics for microsecond ops).
    // Each benchmark clears _outputBuffer itself instead.

    // ===== Compression =====

    [Benchmark(Description = "Snappy Compress 1KB")]
    public void Snappy_Compress_1KB()
    {
        _outputBuffer.Clear();
        _codec.Compress(new ReadOnlySequence<byte>(_smallData), _outputBuffer);
    }

    [Benchmark(Description = "Snappy Compress 1MB")]
    public void Snappy_Compress_1MB()
    {
        _outputBuffer.Clear();
        _codec.Compress(new ReadOnlySequence<byte>(_largeData), _outputBuffer);
    }

    // ===== Decompression =====

    [Benchmark(Description = "Snappy Decompress 1KB")]
    public void Snappy_Decompress_1KB()
    {
        _outputBuffer.Clear();
        _codec.Decompress(new ReadOnlySequence<byte>(_smallCompressed), _outputBuffer);
    }

    [Benchmark(Description = "Snappy Decompress 1MB")]
    public void Snappy_Decompress_1MB()
    {
        _outputBuffer.Clear();
        _codec.Decompress(new ReadOnlySequence<byte>(_largeCompressed), _outputBuffer);
    }

    // Includes the producer's output rent, growth, estimate snapshot, CRC, and pool return.
    // The 5 MiB case exceeds both default BatchSize and the producer pool's 4 MiB cap.
    [Benchmark]
    public int Zstd_PreCompress_1MB()
    {
        return PreCompressAndReturn(_batch1MB, _zstd1MB);
    }

    [Benchmark]
    public int Zstd_PreCompress_5MB()
    {
        return PreCompressAndReturn(_batch5MB, _zstd5MB);
    }

    [Benchmark]
    public int Lz4_PreCompress_1MB()
    {
        return PreCompressAndReturn(_batch1MB, _lz41MB);
    }

    [Benchmark]
    public int Lz4_PreCompress_5MB()
    {
        return PreCompressAndReturn(_batch5MB, _lz45MB);
    }

    [Benchmark]
    public int Snappy_PreCompress_1MB()
    {
        return PreCompressAndReturn(_batch1MB, _snappy1MB);
    }

    [Benchmark]
    public int Snappy_PreCompress_5MB()
    {
        return PreCompressAndReturn(_batch5MB, _snappy5MB);
    }

    // Gzip is the built-in codec: this covers the registry lookup and the per-batch stream wrappers.
    [Benchmark]
    public int Gzip_PreCompress_1MB()
    {
        return PreCompressAndReturn(_batch1MB, _gzip1MB);
    }

    // Brotli is not a Kafka codec, but the batch path is the one a custom storage round trip takes.
    [Benchmark]
    public int Brotli_PreCompress_1MB()
    {
        return PreCompressAndReturn(_batch1MB, _brotli1MB);
    }

    // A fetched zstd batch of 256 KiB records data, read the way fetch parsing reads it: inside the
    // response parsing scope, decompressed into a pooled buffer charged to the fetch budget, returned
    // and released on dispose. Per batch.
    [Benchmark]
    public long Zstd_FetchedBatchRead()
    {
        return ReadFetchedBatch(_zstdBatchFrame, _zstdBatchWire);
    }

    // The same batch in a frame that declares no content size, as streaming compressors (the Java
    // client's among them) write it, so it is decoded in steps rather than in one call.
    [Benchmark]
    public long Zstd_FetchedStreamedBatchRead()
    {
        return ReadFetchedBatch(_zstdStreamedBatchFrame, _zstdStreamedBatchWire);
    }

    [Benchmark]
    public long Gzip_FetchedBatchRead()
    {
        return ReadFetchedBatch(_gzipBatchFrame, _gzipBatchWire);
    }

    [Benchmark]
    public long Brotli_FetchedBatchRead()
    {
        return ReadFetchedBatch(_brotliBatchFrame, _brotliBatchWire);
    }

    [Benchmark]
    public long Lz4_FetchedBatchRead()
    {
        return ReadFetchedBatch(_lz4BatchFrame, _lz4BatchWire);
    }

    [Benchmark]
    public long Snappy_FetchedBatchRead()
    {
        return ReadFetchedBatch(_snappyBatchFrame, _snappyBatchWire);
    }

    private long ReadFetchedBatch(PooledResponseMemory frame, byte[] wire)
    {
        using ResponseParsingContext.ParsingScope scope = ResponseParsingContext.SetPooledMemory(
            frame,
            decompressedBudget: _fetchBudget);
        var reader = new KafkaProtocolReader(wire);
        using var batch = RecordBatch.Read(ref reader, _registry);

        // Read leaves a fetched batch compressed in the response buffer; the consumer decompresses it on
        // first record access. Do that here so the case measures the decode, buffer growth, and budget charge.
        batch.EnsureRecordDataDecompressed();
        return batch.BaseOffset;
    }

    private static byte[] CreateBatchWire(CompressionCodecRegistry registry, CompressionType compression)
    {
        var records = new Record[256];
        byte[] value = GenerateMixedData(1024);
        for (int i = 0; i < records.Length; i++)
        {
            records[i] = new Record { OffsetDelta = i, TimestampDelta = i, Value = value };
        }

        using var batch = new RecordBatch
        {
            BaseOffset = 0,
            BaseTimestamp = 1_700_000_000_000L,
            MaxTimestamp = 1_700_000_000_000L + records.Length - 1,
            LastOffsetDelta = records.Length - 1,
            Records = records
        };
        var writer = new ArrayBufferWriter<byte>();
        batch.Write(writer, compression, registry);
        return writer.WrittenSpan.ToArray();
    }

    private static int PreCompressAndReturn(RecordBatch batch, Action preCompress)
    {
        preCompress();
        int length = batch.PreCompressedLength;
        batch.ReturnPreCompressedBuffer();
        return length;
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _batch1MB.Dispose();
        _batch5MB.Dispose();
        _zstdBatchFrame.Dispose();
        _zstdStreamedBatchFrame.Dispose();
        _gzipBatchFrame.Dispose();
        _brotliBatchFrame.Dispose();
        _lz4BatchFrame.Dispose();
        _snappyBatchFrame.Dispose();
        _fetchBudget.Dispose();
    }

    private static Action BindPreCompression(
        RecordBatch batch, CompressionCodecRegistry registry, CompressionType compression, byte[] data)
    {
        var scratch = new ArrayBufferWriter<byte>();
        registry.GetCodec(compression).Compress(new ReadOnlySequence<byte>(data), scratch);
        double ratio = (double)scratch.WrittenCount / data.Length;

        // Bind once so the gate can compile this fixture against the pre-estimate baseline.
        // Both revisions measure one cached delegate call; no reflection runs per batch.
        MethodInfo? estimatedMethod = typeof(RecordBatch).GetMethod("PreCompress", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(CompressionType), typeof(CompressionCodecRegistry), typeof(double)], null);
        if (estimatedMethod is not null)
        {
            var estimator = new CompressionRatioEstimator();
            for (int i = 0; i < 200; i++)
            {
                estimator.Update("benchmark", compression, ratio);
            }

            Action<CompressionType, CompressionCodecRegistry, double> compress = estimatedMethod.CreateDelegate<Action<CompressionType, CompressionCodecRegistry, double>>(batch);
            return () => compress(compression, registry, estimator.Get("benchmark", compression));
        }

        MethodInfo method = typeof(RecordBatch).GetMethod("PreCompress", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(CompressionType), typeof(CompressionCodecRegistry)], null)!;
        Action<CompressionType, CompressionCodecRegistry> baselineCompress = method.CreateDelegate<Action<CompressionType, CompressionCodecRegistry>>(batch);
        return () => baselineCompress(compression, registry);
    }

    private static byte[] GenerateMixedData(int size)
    {
        byte[] data = new byte[size];
        var random = new Random(3827);
        // Independent random quarters mixed with repeated bytes model a roughly 25% ratio.
        for (int offset = 0; offset < data.Length; offset += 4096)
        {
            random.NextBytes(data.AsSpan(offset, Math.Min(1024, data.Length - offset)));
        }

        return data;
    }

    private static byte[] GenerateTestData(int size)
    {
        byte[] pattern = System.Text.Encoding.UTF8.GetBytes(
            """{"id":12345,"name":"test-message","timestamp":1234567890123,"data":"sample payload content here"}"""
        );

        byte[] data = new byte[size];
        for (int i = 0; i < size; i++)
        {
            data[i] = pattern[i % pattern.Length];
        }

        return data;
    }

    // Compresses through a stream, which writes no content size into the frame header. Setup only.
    private sealed class StreamedZstdCodec : ICompressionCodec
    {
        public CompressionType Type => CompressionType.Zstd;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            using var output = new MemoryStream();
            using (var stream = new ZstdSharp.CompressionStream(output, level: 3))
            {
                foreach (ReadOnlyMemory<byte> segment in source)
                {
                    stream.Write(segment.Span);
                }
            }

            destination.Write(output.ToArray());
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            throw new NotSupportedException();
        }
    }
}
