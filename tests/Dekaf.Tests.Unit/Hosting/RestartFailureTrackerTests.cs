using Dekaf.Errors;
using Dekaf.Extensions.Hosting;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;

namespace Dekaf.Tests.Unit.Hosting;

public sealed class RestartFailureTrackerTests
{
    [Test]
    public async Task Observe_FirstAuthorizationFailure_ReportsNewCauseAtError()
    {
        var tracker = new RestartFailureTracker(new ManualTimeProvider());

        RestartFailureReport report = tracker.Observe(TopicAuthorizationFailure());

        await Assert.That(report.Kind).IsEqualTo(RestartFailureReportKind.NewCause);
        await Assert.That(report.Level).IsEqualTo(LogLevel.Error);
        await Assert.That(report.FailureCount).IsEqualTo(1);
    }

    [Test]
    public async Task Observe_FirstTransientFailure_ReportsNewCauseAtWarning()
    {
        var tracker = new RestartFailureTracker(new ManualTimeProvider());

        RestartFailureReport report = tracker.Observe(new KafkaTimeoutException("Broker unreachable"));

        await Assert.That(report.Kind).IsEqualTo(RestartFailureReportKind.NewCause);
        await Assert.That(report.Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task Observe_AggregateWithAuthorizationFailure_ReportsAtError()
    {
        var tracker = new RestartFailureTracker(new ManualTimeProvider());

        RestartFailureReport report = tracker.Observe(new AggregateException(
            new KafkaTimeoutException("producer"),
            new KafkaException(ErrorCode.GroupAuthorizationFailed, "group denied")));

        await Assert.That(report.Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task Observe_SameCauseRepeats_SummarisesOncePerInterval()
    {
        var time = new ManualTimeProvider();
        var tracker = new RestartFailureTracker(time);
        tracker.Observe(TopicAuthorizationFailure());

        time.Advance(TimeSpan.FromSeconds(30));
        RestartFailureReport repeat = tracker.Observe(TopicAuthorizationFailure());
        time.Advance(RestartFailureTracker.SummaryInterval);
        RestartFailureReport summary = tracker.Observe(TopicAuthorizationFailure());
        time.Advance(TimeSpan.FromSeconds(30));
        RestartFailureReport afterSummary = tracker.Observe(TopicAuthorizationFailure());

        await Assert.That(repeat.Kind).IsEqualTo(RestartFailureReportKind.Repeat);
        await Assert.That(repeat.Level).IsEqualTo(LogLevel.Debug);
        await Assert.That(repeat.FailureCount).IsEqualTo(2);
        await Assert.That(summary.Kind).IsEqualTo(RestartFailureReportKind.Summary);
        await Assert.That(summary.Level).IsEqualTo(LogLevel.Error);
        await Assert.That(summary.FailureCount).IsEqualTo(3);
        await Assert.That(summary.Elapsed).IsEqualTo(TimeSpan.FromSeconds(30) + RestartFailureTracker.SummaryInterval);
        await Assert.That(afterSummary.Kind).IsEqualTo(RestartFailureReportKind.Repeat);
    }

    [Test]
    public async Task Observe_PersistentTransientFailure_SummarisesAtError()
    {
        var time = new ManualTimeProvider();
        var tracker = new RestartFailureTracker(time);
        tracker.Observe(new KafkaTimeoutException("Broker unreachable"));

        time.Advance(RestartFailureTracker.SummaryInterval);
        RestartFailureReport summary = tracker.Observe(new KafkaTimeoutException("Broker unreachable"));

        await Assert.That(summary.Kind).IsEqualTo(RestartFailureReportKind.Summary);
        await Assert.That(summary.Level).IsEqualTo(LogLevel.Error);
    }

    [Test]
    public async Task Observe_CauseChanges_ReportsNewCause()
    {
        var tracker = new RestartFailureTracker(new ManualTimeProvider());
        tracker.Observe(TopicAuthorizationFailure());
        tracker.Observe(TopicAuthorizationFailure());

        RestartFailureReport otherErrorCode = tracker.Observe(
            new AuthorizationException(ErrorCode.GroupAuthorizationFailed, "group denied"));
        RestartFailureReport otherType = tracker.Observe(new KafkaTimeoutException("Broker unreachable"));

        await Assert.That(otherErrorCode.Kind).IsEqualTo(RestartFailureReportKind.NewCause);
        await Assert.That(otherErrorCode.FailureCount).IsEqualTo(1);
        await Assert.That(otherType.Kind).IsEqualTo(RestartFailureReportKind.NewCause);
        await Assert.That(otherType.Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task IsCurrentCause_MatchesTypeAndErrorCodeOfTrackedFailure()
    {
        var tracker = new RestartFailureTracker(new ManualTimeProvider());
        await Assert.That(tracker.IsCurrentCause(TopicAuthorizationFailure())).IsFalse();

        tracker.Observe(TopicAuthorizationFailure());

        await Assert.That(tracker.IsCurrentCause(TopicAuthorizationFailure())).IsTrue();
        await Assert.That(tracker.IsCurrentCause(
            new AuthorizationException(ErrorCode.GroupAuthorizationFailed, "group denied"))).IsFalse();
        await Assert.That(tracker.IsCurrentCause(new InvalidOperationException("handler"))).IsFalse();
    }

    [Test]
    public async Task TryRecover_AfterFailures_ReportsEpisodeAndResets()
    {
        var time = new ManualTimeProvider();
        var tracker = new RestartFailureTracker(time);
        await Assert.That(tracker.TryRecover(out _, out _)).IsFalse();

        tracker.Observe(TopicAuthorizationFailure());
        time.Advance(TimeSpan.FromSeconds(10));
        tracker.Observe(new KafkaTimeoutException("Broker unreachable"));
        time.Advance(TimeSpan.FromSeconds(20));

        bool recovered = tracker.TryRecover(out int failureCount, out TimeSpan elapsed);

        await Assert.That(recovered).IsTrue();
        await Assert.That(failureCount).IsEqualTo(2);
        await Assert.That(elapsed).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(tracker.IsCurrentCause(TopicAuthorizationFailure())).IsFalse();
        await Assert.That(tracker.TryRecover(out _, out _)).IsFalse();
        await Assert.That(tracker.Observe(TopicAuthorizationFailure()).Kind).IsEqualTo(RestartFailureReportKind.NewCause);
    }

    private static AuthorizationException TopicAuthorizationFailure()
    {
        return new AuthorizationException(
            ErrorCode.TopicAuthorizationFailed,
            "ConsumerGroupHeartbeat failed: TopicAuthorizationFailed -");
    }
}
