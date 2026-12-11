using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using BenchmarkDotNet.Attributes;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;

namespace Dekaf.Benchmarks.Benchmarks.Unit;

/// <summary>
/// Fire-and-forget Produce writes from one or several concurrent writers on one plain-TCP
/// connection to a loopback peer that discards every byte. One writer measures the uncontended
/// write path; several writers contend for the connection's write lock, where queued frames
/// share one gathered send instead of each waking for its own. Small payloads take the
/// contiguous frame path and 16 KiB payloads the scatter/gather path.
/// </summary>
/// <remarks>
/// Each invocation starts the writers on the thread pool and waits for all of them; that
/// harness cost is the same on every revision and amortized over <see cref="TotalWrites"/>.
/// Writes go through the caller-timeout overload with a cancellable token, as the producer's
/// sender issues them, so a contended write pays for its cancellation registration.
/// </remarks>
[MemoryDiagnoser]
[ShortRunJob]
public class KafkaConnectionConcurrentWriteBenchmarks
{
    private const int TotalWrites = 512;
    private const short ProduceVersion = 12;

    private TcpListener _listener = null!;
    private CancellationTokenSource _serverCancellation = null!;
    private CancellationTokenSource _writeCancellation = null!;
    private Task _serverTask = null!;
    private KafkaConnection _connection = null!;
    private ProduceRequest _request = null!;
    private Func<Task> _writerLoop = null!;
    private Task[] _writers = null!;
    private int _writesPerWriter;

    [Params(1, 4)]
    public int Writers
    {
        get; set;
    }

    [Params(256, 16 * 1024)]
    public int PayloadBytes
    {
        get; set;
    }

    [GlobalSetup]
    public async Task Setup()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _serverCancellation = new CancellationTokenSource();
        _writeCancellation = new CancellationTokenSource();
        _serverTask = RunServerAsync(_serverCancellation.Token);

        _connection = new KafkaConnection(1, IPAddress.Loopback.ToString(), port, "benchmark-client");
        await _connection.ConnectAsync().ConfigureAwait(false);

        var batch = new RecordBatch
        {
            BaseOffset = 0,
            LastOffsetDelta = 0,
            BaseTimestamp = 1234,
            MaxTimestamp = 1234,
            ProducerId = -1,
            ProducerEpoch = -1,
            BaseSequence = -1,
            Records = [new Record { IsKeyNull = true, Value = "value"u8.ToArray() }]
        };
        batch.SetPreEncodedRecords(new byte[PayloadBytes]);
        _request = new ProduceRequest
        {
            Acks = 0,
            TimeoutMs = 30_000,
            TopicData =
            [
                new ProduceRequestTopicData
                {
                    Name = "benchmark-topic",
                    PartitionData = [new ProduceRequestPartitionData { Index = 0, Records = [batch] }]
                }
            ]
        };

        _writesPerWriter = TotalWrites / Writers;
        _writers = new Task[Writers];
        _writerLoop = WriteLoopAsync;
    }

    [Benchmark(OperationsPerInvoke = TotalWrites)]
    public Task ConcurrentFireAndForgetWrites()
    {
        for (int i = 0; i < _writers.Length; i++)
        {
            _writers[i] = Task.Run(_writerLoop);
        }

        return Task.WhenAll(_writers);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        await _serverCancellation.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _serverTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
        {
        }

        _serverCancellation.Dispose();
        _writeCancellation.Dispose();
    }

    private async Task WriteLoopAsync()
    {
        CancellationToken cancellationToken = _writeCancellation.Token;
        for (int i = 0; i < _writesPerWriter; i++)
        {
            await _connection.SendFireAndForgetWithCallerTimeoutAsync<ProduceRequest, ProduceResponse>(
                    _request,
                    ProduceVersion,
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task RunServerAsync(CancellationToken cancellationToken)
    {
        using TcpClient client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
        NetworkStream stream = client.GetStream();

        // Answer the ApiVersions handshake, then discard every request.
        byte[] lengthBuffer = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(lengthBuffer, cancellationToken).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32BigEndian(lengthBuffer);
        byte[] request = new byte[length];
        await stream.ReadExactlyAsync(request, cancellationToken).ConfigureAwait(false);
        byte[] response = BuildApiVersionsResponseFrame(BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(4)));
        await stream.WriteAsync(response, cancellationToken).ConfigureAwait(false);

        byte[] discard = new byte[1024 * 1024];
        while (await stream.ReadAsync(discard, cancellationToken).ConfigureAwait(false) > 0)
        {
        }
    }

    private static byte[] BuildApiVersionsResponseFrame(int correlationId)
    {
        var body = new ArrayBufferWriter<byte>();
        var writer = new KafkaProtocolWriter(body);
        writer.WriteInt16(0);
        writer.WriteUnsignedVarInt(3);
        writer.WriteInt16((short)ApiKey.ApiVersions);
        writer.WriteInt16(0);
        writer.WriteInt16(3);
        writer.WriteEmptyTaggedFields();
        writer.WriteInt16((short)ApiKey.Produce);
        writer.WriteInt16(3);
        writer.WriteInt16(ProduceVersion);
        writer.WriteEmptyTaggedFields();
        writer.WriteInt32(0);
        writer.WriteEmptyTaggedFields();

        byte[] frame = new byte[sizeof(int) + sizeof(int) + body.WrittenCount];
        BinaryPrimitives.WriteInt32BigEndian(frame, frame.Length - sizeof(int));
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(sizeof(int)), correlationId);
        body.WrittenSpan.CopyTo(frame.AsSpan(sizeof(int) * 2));
        return frame;
    }
}
