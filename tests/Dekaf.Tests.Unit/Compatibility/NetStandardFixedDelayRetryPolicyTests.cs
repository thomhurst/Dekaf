using System.Reflection;
using System.Runtime.Loader;

namespace Dekaf.Tests.Unit.Compatibility;

public sealed class NetStandardFixedDelayRetryPolicyTests
{
    [Test]
    public async Task Delay_IsLimitedToNetFrameworkTimerRange()
    {
        var loadContext = new AssemblyLoadContext("netstandard-fixed-delay-retry-policy", isCollectible: true);
        try
        {
            System.Reflection.Assembly assembly = loadContext.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,
                "compatibility", "netstandard2.0", "Dekaf.dll"));
            Type policyType = assembly.GetType("Dekaf.Retry.FixedDelayRetryPolicy", throwOnError: true)!;
            PropertyInfo delayProperty = policyType.GetProperty("Delay")!;
            object policy = Activator.CreateInstance(policyType)!;
            var limit = TimeSpan.FromMilliseconds(int.MaxValue);

            SetDelay(limit);
            await Assert.That((TimeSpan)delayProperty.GetValue(policy)!).IsEqualTo(limit);

            ArgumentOutOfRangeException? exception = await Assert.That(() => SetDelay(limit + TimeSpan.FromTicks(1)))
                .Throws<ArgumentOutOfRangeException>();
            await Assert.That(exception!.ParamName).IsEqualTo("Delay");

            void SetDelay(TimeSpan delay)
            {
                delayProperty.SetValue(policy, delay, BindingFlags.DoNotWrapExceptions, null, null, null);
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
