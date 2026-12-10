using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Dekaf.Errors;
using Dekaf.Metadata;
using Dekaf.Networking;
using Dekaf.Protocol;
using Dekaf.Protocol.Messages;
using NSubstitute;

namespace Dekaf.Tests.Unit.Metadata;

/// <summary>
/// The topic metadata fetch shared by <see cref="MetadataManager.WaitForTopicMetadataSync"/> callers
/// keeps running after a caller times out. When it then fails with nobody waiting, the failure
/// must not reach <see cref="TaskScheduler.UnobservedTaskException"/>.
/// </summary>
public sealed class MetadataManagerFaultObservationTests
{
    private const string Topic = "late-failure";

    [Test]
    public async Task WaitForTopicMetadataSync_FetchFailsAfterCallerTimedOut_FailureIsObserved()
    {
        var failure = new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "late metadata failure");
        using var probe = new UnobservedTaskExceptionProbe(failure);

        (bool TimedOut, bool Faulted, bool EntryRemoved) outcome = default;
        bool unobserved = await probe.RunAndCollectAsync(() =>
        {
            outcome = TimeOutThenFail(failure);
            return Task.CompletedTask;
        });

        await Assert.That(outcome.TimedOut).IsTrue();
        await Assert.That(outcome.Faulted).IsTrue();
        await Assert.That(outcome.EntryRemoved).IsTrue();
        await Assert.That(unobserved).IsFalse();
    }

    [Test]
    public async Task WaitForTopicMetadataSync_StaleFetchCompletesAfterTimeout_NewerEntryIsKept()
    {
        var gate = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var manager = new MetadataManager(
            CreatePool(gate.Task),
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });

        await Assert.That(() => manager.WaitForTopicMetadataSync(Topic, timeoutMs: 50))
            .Throws<KafkaTimeoutException>();

        // Stand in for a newer caller whose fetch replaced the timed-out caller's entry.
        ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>> pending = GetPendingTopicFetches(manager);
        Task<TopicInfo?> staleFetch = pending[Topic].Value;
        var newer = new Lazy<Task<TopicInfo?>>(() => Task.FromResult<TopicInfo?>(null));
        pending[Topic] = newer;

        // Synchronous continuations run in registration order, so this one runs after the
        // timed-out caller's cleanup continuation.
        Task cleanupRan = staleFetch.ContinueWith(
            static _ =>
            {
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        gate.SetException(new AuthorizationException(ErrorCode.TopicAuthorizationFailed, "late metadata failure"));
        await cleanupRan.WaitAsync(TimeSpan.FromSeconds(30));

        await Assert.That(staleFetch.IsFaulted).IsTrue();
        await Assert.That(pending.TryGetValue(Topic, out Lazy<Task<TopicInfo?>>? current)).IsTrue();
        await Assert.That(ReferenceEquals(current, newer)).IsTrue();
    }

    /// <summary>
    /// Runs synchronously so that no async state machine keeps the shared fetch reachable past the
    /// collection that should surface an unobserved fault.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool TimedOut, bool Faulted, bool EntryRemoved) TimeOutThenFail(Exception failure)
    {
        var gate = new TaskCompletionSource<MetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new MetadataManager(
            CreatePool(gate.Task),
            ["localhost:9092"],
            new MetadataOptions { EnableBackgroundRefresh = false });
        try
        {
            bool timedOut = false;
            try
            {
                manager.WaitForTopicMetadataSync(Topic, timeoutMs: 50);
            }
            catch (KafkaTimeoutException)
            {
                timedOut = true;
            }

            ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>> pending = GetPendingTopicFetches(manager);
            Task<TopicInfo?> sharedFetch = pending[Topic].Value;

            gate.SetException(failure);

            // Polling IsCompleted waits for the fetch without observing its fault.
            bool completed = SpinWait.SpinUntil(() => sharedFetch.IsCompleted, TimeSpan.FromSeconds(30));
            bool faulted = completed && sharedFetch.IsFaulted;
            bool entryRemoved = SpinWait.SpinUntil(() => !pending.ContainsKey(Topic), TimeSpan.FromSeconds(30));
            return (timedOut, faulted, entryRemoved);
        }
        finally
        {
            manager.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static IConnectionPool CreatePool(Task<MetadataResponse> metadataResponse)
    {
        IKafkaConnection connection = Substitute.For<IKafkaConnection>();
        connection.SendAsync<ApiVersionsRequest, ApiVersionsResponse>(
                Arg.Any<ApiVersionsRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(new ValueTask<ApiVersionsResponse>(new ApiVersionsResponse
            {
                ErrorCode = ErrorCode.None,
                ApiKeys =
                [
                    new ApiVersion(
                        ApiKey.Metadata,
                        MetadataRequest.LowestSupportedVersion,
                        MetadataRequest.HighestSupportedVersion)
                ]
            }));
        connection.SendAsync<MetadataRequest, MetadataResponse>(
                Arg.Any<MetadataRequest>(),
                Arg.Any<short>(),
                Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<MetadataResponse>(metadataResponse));

        IConnectionPool pool = Substitute.For<IConnectionPool>();
        pool.GetConnectionAsync("localhost", 9092, Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IKafkaConnection>(connection));
        return pool;
    }

    private static ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>> GetPendingTopicFetches(MetadataManager manager)
    {
        return (ConcurrentDictionary<string, Lazy<Task<TopicInfo?>>>)typeof(MetadataManager)
            .GetField("_pendingTopicFetches", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(manager)!;
    }
}
