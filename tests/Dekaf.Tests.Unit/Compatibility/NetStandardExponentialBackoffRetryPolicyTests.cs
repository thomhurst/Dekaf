using System.Reflection;
using System.Runtime.Loader;

namespace Dekaf.Tests.Unit.Compatibility;

public sealed class NetStandardExponentialBackoffRetryPolicyTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task GetNextDelay_IsLimitedToNetFrameworkTimerRange(bool jitter)
    {
        var loadContext = new AssemblyLoadContext("netstandard-exponential-backoff-retry-policy", isCollectible: true);
        try
        {
            System.Reflection.Assembly assembly = loadContext.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,
                "compatibility", "netstandard2.0", "Dekaf.dll"));
            Type policyType = assembly.GetType("Dekaf.Retry.ExponentialBackoffRetryPolicy", throwOnError: true)!;
            MethodInfo getNextDelay = policyType.GetMethod("GetNextDelay")!;
            object policy = Activator.CreateInstance(policyType)!;
            var limit = TimeSpan.FromMilliseconds(int.MaxValue);

            policyType.GetProperty("BaseDelay")!.SetValue(policy, TimeSpan.MaxValue);
            policyType.GetProperty("MaxDelay")!.SetValue(policy, TimeSpan.MaxValue);
            policyType.GetProperty("MaxAttempts")!.SetValue(policy, 1);
            policyType.GetProperty("Jitter")!.SetValue(policy, jitter);

            for (int sample = 0; sample < 200; sample++)
            {
                var delay = (TimeSpan)getNextDelay.Invoke(policy, [1, new InvalidOperationException("retry")])!;

                await Assert.That(delay).IsGreaterThanOrEqualTo(jitter ? limit / 2 : limit);
                await Assert.That(delay).IsLessThanOrEqualTo(limit);
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
