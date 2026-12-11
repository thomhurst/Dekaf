using System.Buffers;
using System.Buffers.Binary;
using BenchmarkDotNet.Attributes;
using Dekaf.Compression;
using Dekaf.Consumer;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

[MemoryDiagnoser]
[ShortRunJob]
public class FetchBufferMemoryPoolBenchmarks
{
    private const int ChargedBatchCount = 16;
    private const int ChargedBatchPayloadBytes = 64;

    private FetchBufferMemoryPool _pool = null!;
    private CompressionCodecRegistry _codecs = null!;
    private byte[] _compressedBatches = null!;
    private PooledResponseMemory _responseMemory = null!;

    [GlobalSetup]
    public void Setup()
    {
        _pool = new FetchBufferMemoryPool(100 * 1024 * 1024);

        // Seed the pooled reservation owner before measurement.
        IResponseMemoryReservation reservation = _pool.ReserveAsync(1024, CancellationToken.None).Result;
        reservation.Dispose();

        // A copying codec keeps decompression cheap, so the per-batch budget charge and release stay visible.
        _codecs = new CompressionCodecRegistry();
        _codecs.Register(new CopyCodec());
        _compressedBatches = CreateCompressedBatches(ChargedBatchCount, ChargedBatchPayloadBytes);
        _responseMemory = PooledResponseMemory.Create(_compressedBatches, _compressedBatches.Length, isPooled: false, offset: 0);

        DisposeFetchWithChargedBatches();
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _responseMemory.Dispose();
        _pool.Dispose();
    }

    [Benchmark]
    public long ReserveAndRelease()
    {
        ValueTask<IResponseMemoryReservation> reservation = _pool.ReserveAsync(1024, CancellationToken.None);
        if (!reservation.IsCompletedSuccessfully)
        {
            throw new InvalidOperationException("Uncontended reservation did not complete synchronously");
        }

        reservation.Result.Dispose();
        return _pool.UsedBytes;
    }

    /// <summary>
    /// Parses a fetch of compressed batches against this pool's decompressed-memory budget, decompresses each
    /// batch (one budget charge per batch), then disposes the fetch, which gives every charge back.
    /// </summary>
    [Benchmark]
    public long DisposeFetchWithChargedBatches()
    {
        List<RecordBatch> batches = FetchResponsePartition.RentRecordBatchList();
        using (ResponseParsingContext.SetPooledMemory(_responseMemory, decompressedBudget: _pool))
        {
            var reader = new KafkaProtocolReader(_compressedBatches);
            for (int i = 0; i < ChargedBatchCount; i++)
            {
                batches.Add(RecordBatch.Read(ref reader, _codecs));
            }
        }

        var pending = PendingFetchData.Create("fetch-budget", 0, batches);
        for (int i = 0; i < batches.Count; i++)
        {
            batches[i].EnsureRecordDataDecompressed();
        }

        pending.Dispose();
        long used = _pool.UsedBytes;
        if (used != 0)
        {
            throw new InvalidOperationException($"Disposing the fetch left {used} bytes charged");
        }

        return used;
    }

    // v2 batch headers that each claim one record, followed by an opaque payload. Records are parsed lazily
    // and never read here, so the payload does not have to hold valid records.
    private static byte[] CreateCompressedBatches(int count, int payloadBytes)
    {
        int batchBytes = RecordBatch.TotalBatchHeaderSize + payloadBytes;
        byte[] buffer = new byte[count * batchBytes];
        for (int i = 0; i < count; i++)
        {
            Span<byte> s = buffer.AsSpan(i * batchBytes, batchBytes);
            BinaryPrimitives.WriteInt64BigEndian(s, i);                                       // base offset
            BinaryPrimitives.WriteInt32BigEndian(s[8..], RecordBatch.BatchHeaderSize + payloadBytes);
            s[16] = 2;                                                                        // magic
            BinaryPrimitives.WriteInt16BigEndian(s[21..], (short)CompressionType.Snappy);     // attributes
            BinaryPrimitives.WriteInt64BigEndian(s[43..], -1);                                // producer id
            BinaryPrimitives.WriteInt16BigEndian(s[51..], -1);                                // producer epoch
            BinaryPrimitives.WriteInt32BigEndian(s[53..], -1);                                // base sequence
            BinaryPrimitives.WriteInt32BigEndian(s[57..], 1);                                 // record count
            s[RecordBatch.TotalBatchHeaderSize..].Fill(0x5A);
        }

        return buffer;
    }

    private sealed class CopyCodec : ICompressionCodec
    {
        public CompressionType Type => CompressionType.Snappy;

        public void Compress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            Copy(source, destination);
        }

        public void Decompress(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            Copy(source, destination);
        }

        private static void Copy(ReadOnlySequence<byte> source, IBufferWriter<byte> destination)
        {
            foreach (ReadOnlyMemory<byte> segment in source)
            {
                destination.Write(segment.Span);
            }
        }
    }
}
