using System.Diagnostics;
using System.Reflection;

namespace Dekaf.Tests;

/// <summary>
/// Temporarily detaches TUnit's HTML trace collector, which otherwise requests at least
/// PropagationData from every source and prevents testing ActivitySamplingResult.None.
/// Only use in keyless [NotInParallel] tests: while detached, every ActivitySource in the process
/// (including TUnit's per-test activities) loses that listener, and overlapping isolations would
/// re-add it twice. Restore the same listener to preserve report collection.
/// </summary>
internal sealed class ActivityListenerIsolation : IDisposable
{
    private readonly ActivityListener? _reportListener;

    public ActivityListenerIsolation()
    {
        // TUnit 1.76.28 exposes no public per-source opt-out. Keep the version-sensitive
        // lookup explicit so a framework change fails these tests instead of hiding sampling bugs.
        Type collectorType = Type.GetType("TUnit.Engine.Reporters.Html.ActivityCollector, TUnit.Engine", throwOnError: true)!;
        object? collector = collectorType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
        if (collector is not null)
        {
            _reportListener = (ActivityListener?)collectorType
                .GetField("_listener", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(collector);
            _reportListener?.Dispose();
        }
    }

    public void Dispose()
    {
        if (_reportListener is not null)
        {
            ActivitySource.AddActivityListener(_reportListener);
        }
    }
}
