using System.Net.Sockets;
using System.Reflection;
using Dekaf.Consumer;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using Dekaf.Protocol.Records;
using Dekaf.Serialization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Dekaf.Tests.Unit.Consumer;

/// <summary>
/// Recoverable fetch-path errors log below Warning and escalate only when they repeat without a
/// successful fetch in between.
/// </summary>
public sealed class ConsumerFetchLogLevelTests
{
    private const string Topic = "test-topic";
    private const int BrokerId = 1;

    [Test]
    [Arguments(ErrorCode.FetchSessionIdNotFound)]
    [Arguments(ErrorCode.InvalidFetchSessionEpoch)]
    public async Task FetchSessionReset_FollowedBySuccess_LogsAtDebugOnly(ErrorCode errorCode)
    {
        await using var fixture = new Fixture();
        fixture.Respond(TopLevelError(errorCode), Success(), TopLevelError(errorCode));

        await fixture.FetchAsync();
        await fixture.FetchAsync();
        await fixture.FetchAsync();

        (LogLevel Level, string Message)[] resets = fixture.Logs("Fetch session on broker");
        await Assert.That(resets.Length).IsEqualTo(2);
        await Assert.That(resets.All(static entry => entry.Level == LogLevel.Debug)).IsTrue();
        await Assert.That(fixture.Logs("Fetch session error")).IsEmpty();
    }

    [Test]
    [Arguments(ErrorCode.FetchSessionIdNotFound)]
    [Arguments(ErrorCode.InvalidFetchSessionEpoch)]
    public async Task FetchSessionReset_RepeatedBeforeAnySuccess_Warns(ErrorCode errorCode)
    {
        await using var fixture = new Fixture();
        fixture.Respond(TopLevelError(errorCode), TopLevelError(errorCode));

        await fixture.FetchAsync();
        await fixture.FetchAsync();

        (LogLevel Level, string Message)[] resets = fixture.Logs("Fetch session on broker");
        await Assert.That(resets.Length).IsEqualTo(2);
        await Assert.That(resets[0].Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(resets[1].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(resets[1].Message).Contains("2 session resets in a row");
    }

    [Test]
    public async Task OtherTopLevelFetchError_StillWarns()
    {
        await using var fixture = new Fixture();
        fixture.Respond(TopLevelError(ErrorCode.FetchSessionTopicIdError));

        await fixture.FetchAsync();

        (LogLevel Level, string Message)[] errors = fixture.Logs("Fetch session error");
        await Assert.That(errors.Length).IsEqualTo(1);
        await Assert.That(errors[0].Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    [Arguments(ErrorCode.NotLeaderOrFollower)]
    [Arguments(ErrorCode.FencedLeaderEpoch)]
    [Arguments(ErrorCode.UnknownLeaderEpoch)]
    public async Task LeaderError_RecoveredBySuccess_LogsAtDebugOnly(ErrorCode errorCode)
    {
        await using var fixture = new Fixture();
        fixture.Respond(
            LeaderError(errorCode, leaderEpoch: 6),
            LeaderError(errorCode, leaderEpoch: 7),
            Success(),
            LeaderError(errorCode, leaderEpoch: 8),
            LeaderError(errorCode, leaderEpoch: 9));

        for (int i = 0; i < 5; i++)
        {
            await fixture.FetchAsync();
        }

        (LogLevel Level, string Message)[] refreshes = fixture.Logs("refreshing leader metadata");
        await Assert.That(refreshes.Length).IsEqualTo(4);
        await Assert.That(refreshes.All(static entry => entry.Level == LogLevel.Debug)).IsTrue();
    }

    [Test]
    public async Task LeaderError_PersistingAcrossRefreshes_WarnsOnceAtThirdError()
    {
        await using var fixture = new Fixture();
        fixture.Respond(
            LeaderError(ErrorCode.FencedLeaderEpoch, leaderEpoch: 6),
            LeaderError(ErrorCode.FencedLeaderEpoch, leaderEpoch: 7),
            LeaderError(ErrorCode.FencedLeaderEpoch, leaderEpoch: 8),
            LeaderError(ErrorCode.FencedLeaderEpoch, leaderEpoch: 9));

        for (int i = 0; i < 4; i++)
        {
            await fixture.FetchAsync();
        }

        LogLevel[] levels = fixture.Logs("refreshing leader metadata").Select(static entry => entry.Level).ToArray();
        await Assert.That(levels).IsEquivalentTo(
            [LogLevel.Debug, LogLevel.Debug, LogLevel.Warning, LogLevel.Debug],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fixture.Logs("persists after metadata refreshes (3 in a row").Length).IsEqualTo(1);
    }

    [Test]
    public async Task PrefetchConnectionClosedByBroker_LogsInformationThenWarnsOnRepeat()
    {
        await using var fixture = new Fixture();
        fixture.FailWith(
            new KafkaException(ErrorCode.NetworkException, "Connection closed by remote peer (EOF)", isRetriable: true));

        await fixture.PrefetchAsync();
        await fixture.PrefetchAsync();

        LogLevel[] levels = fixture.Logs("Failed to prefetch").Select(static entry => entry.Level).ToArray();
        await Assert.That(levels).IsEquivalentTo(
            [LogLevel.Information, LogLevel.Warning],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PrefetchConnectionReset_AfterSuccessfulFetch_LogsInformationAgain()
    {
        await using var fixture = new Fixture();
        fixture.FailWith(new SocketException((int)SocketError.ConnectionReset));
        await fixture.PrefetchAsync();

        fixture.Respond(Success());
        await fixture.PrefetchAsync();

        fixture.FailWith(new IOException("reset"));
        await fixture.PrefetchAsync();

        LogLevel[] levels = fixture.Logs("Failed to prefetch").Select(static entry => entry.Level).ToArray();
        await Assert.That(levels).IsEquivalentTo(
            [LogLevel.Information, LogLevel.Information],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task PrefetchNonTransportFailure_StillLogsError()
    {
        await using var fixture = new Fixture();
        fixture.FailWith(new InvalidOperationException("unexpected"));

        await fixture.PrefetchAsync();

        (LogLevel Level, string Message)[] failures = fixture.Logs("Failed to prefetch");
        await Assert.That(failures.Length).IsEqualTo(1);
        await Assert.That(failures[0].Level).IsEqualTo(LogLevel.Error);
    }

    private static FetchResponse TopLevelError(ErrorCode errorCode)
    {
        return new FetchResponse { ErrorCode = errorCode, Responses = [] };
    }

    private static FetchResponse Success()
    {
        return new FetchResponse
        {
            Responses =
            [
                new FetchResponseTopic
                {
                    Topic = Topic,
                    Partitions =
                    [
                        new FetchResponsePartition
                        {
                            PartitionIndex = 0,
                            HighWatermark = 1,
                            Records =
                            [
                                new RecordBatch
                                {
                                    BaseOffset = 0,
                                    Records = [new Record { OffsetDelta = 0, Value = "value"u8.ToArray() }]
                                }
                            ]
                        }
                    ]
                }
            ]
        };
    }

    // The leader hint names the current leader, so the consumer applies it without a background
    // metadata refresh.
    private static FetchResponse LeaderError(ErrorCode errorCode, int leaderEpoch)
    {
        return new FetchResponse
        {
            Responses =
            [
                new FetchResponseTopic
                {
                    Topic = Topic,
                    Partitions =
                    [
                        new FetchResponsePartition
                        {
                            PartitionIndex = 0,
                            ErrorCode = errorCode,
                            CurrentLeader = new LeaderIdAndEpoch { LeaderId = BrokerId, LeaderEpoch = leaderEpoch }
                        }
                    ]
                }
            ],
            NodeEndpoints = [new NodeEndpoint { NodeId = BrokerId, Host = "broker-1", Port = 9093 }]
        };
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CapturingLogger _logger = new();
        private readonly IKafkaConnection _connection = Substitute.For<IKafkaConnection>();
        private readonly MetadataManager _metadataManager;
        private readonly KafkaConsumer<string, string> _consumer;
        private readonly Queue<FetchResponse> _responses = new();
        private Exception? _failure;

        public Fixture()
        {
            IConnectionPool pool = Substitute.For<IConnectionPool>();
            pool.GetConnectionByIndexAsync(BrokerId, 0, Arg.Any<CancellationToken>())
                .Returns(_ => ValueTask.FromResult(_connection));
            _connection.SendAsync<FetchRequest, FetchResponse>(
                    Arg.Any<FetchRequest>(),
                    Arg.Any<short>(),
                    Arg.Any<CancellationToken>())
                .Returns(_ => _failure is { } failure
                    ? ValueTask.FromException<FetchResponse>(failure)
                    : ValueTask.FromResult(_responses.Dequeue()));

            ILoggerFactory loggerFactory = Substitute.For<ILoggerFactory>();
            loggerFactory.CreateLogger(Arg.Any<string>()).Returns(_logger);

            _metadataManager = new MetadataManager(pool, ["localhost:9092"]);
            _metadataManager.SetApiVersion(ApiKey.Fetch, FetchRequest.LowestSupportedVersion, FetchRequest.HighestSupportedVersion);
            _metadataManager.Metadata.Update(new MetadataResponse
            {
                ClusterId = "test-cluster",
                ControllerId = BrokerId,
                Brokers = [new BrokerMetadata { NodeId = BrokerId, Host = "broker-1", Port = 9093 }],
                Topics =
                [
                    new TopicMetadata
                    {
                        ErrorCode = ErrorCode.None,
                        Name = Topic,
                        Partitions =
                        [
                            new PartitionMetadata
                            {
                                ErrorCode = ErrorCode.None,
                                PartitionIndex = 0,
                                LeaderId = BrokerId,
                                LeaderEpoch = 5,
                                ReplicaNodes = [BrokerId],
                                IsrNodes = [BrokerId]
                            }
                        ]
                    }
                ]
            });

            _consumer = new KafkaConsumer<string, string>(
                new ConsumerOptions
                {
                    BootstrapServers = ["localhost:9092"],
                    ClientId = "test-consumer",
                    RetryBackoffMs = 1,
                    RetryBackoffMaxMs = 1
                },
                Serializers.String,
                Serializers.String,
                pool,
                _metadataManager,
                loggerFactory);
            _consumer.IncrementalAssign([new TopicPartitionOffset(Topic, 0, 0)]);
        }

        public void Respond(params FetchResponse[] responses)
        {
            _failure = null;
            foreach (FetchResponse response in responses)
            {
                _responses.Enqueue(response);
            }
        }

        public void FailWith(Exception failure)
        {
            _failure = failure;
        }

        public (LogLevel Level, string Message)[] Logs(string fragment)
        {
            return _logger.Messages.Where(entry => entry.Message.Contains(fragment, StringComparison.Ordinal)).ToArray();
        }

        public async Task FetchAsync()
        {
            MethodInfo method = typeof(KafkaConsumer<string, string>)
                .GetMethod("FetchFromBrokerAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("FetchFromBrokerAsync method not found");

            object? result = method.Invoke(
                _consumer,
                [BrokerId, new List<TopicPartition> { new(Topic, 0) }, GetFetchBufferEpoch(), CancellationToken.None]);
            List<PendingFetchData>? pendingItems = await (ValueTask<List<PendingFetchData>?>)result!;
            if (pendingItems is not null)
            {
                foreach (PendingFetchData pending in pendingItems)
                {
                    pending.Dispose();
                }
            }
        }

        public async Task PrefetchAsync()
        {
            MethodInfo method = typeof(KafkaConsumer<string, string>)
                .GetMethod("PrefetchFromBrokerWithErrorHandlingAsync", BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("PrefetchFromBrokerWithErrorHandlingAsync method not found");

            object? result = method.Invoke(
                _consumer,
                [
                    BrokerId,
                    new List<TopicPartition> { new(Topic, 0) },
                    0,
                    1,
                    0,
                    GetFetchBufferEpoch(),
                    CancellationToken.None,
                    CancellationToken.None
                ]);
            await (Task)result!;
        }

        public async ValueTask DisposeAsync()
        {
            await _consumer.DisposeAsync();
            await _metadataManager.DisposeAsync();
        }

        private int GetFetchBufferEpoch()
        {
            FieldInfo field = typeof(KafkaConsumer<string, string>).GetField(
                "_fetchBufferEpoch",
                BindingFlags.NonPublic | BindingFlags.Instance)
                ?? throw new InvalidOperationException("_fetchBufferEpoch field not found.");

            return (int)field.GetValue(_consumer)!;
        }
    }
}
