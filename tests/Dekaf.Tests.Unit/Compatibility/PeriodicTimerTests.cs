using System.Runtime.Loader;

namespace Dekaf.Tests.Unit.Compatibility;

public sealed class NetStandardPeriodicTimerTests
{
    [Test]
    public async Task Dispose_IsIdempotentAndCompletesPendingWaitWithFalse()
    {
        var loadContext = new AssemblyLoadContext("netstandard-periodic-timer", isCollectible: true);
        try
        {
            System.Reflection.Assembly assembly = loadContext.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,
                "compatibility", "netstandard2.0", "Dekaf.dll"));
            Type timerType = assembly.GetType(
                "System.Threading.PeriodicTimer",
                throwOnError: true)!;
            using var timer = (IDisposable)Activator.CreateInstance(
                timerType,
                TimeSpan.FromMinutes(1))!;
            System.Reflection.MethodInfo waitForNextTick = timerType.GetMethod(
                "WaitForNextTickAsync",
                [typeof(CancellationToken)])!;
            Task<bool> pendingTick = ((ValueTask<bool>)waitForNextTick.Invoke(
                timer,
                [CancellationToken.None])!).AsTask();

            timer.Dispose();
            timer.Dispose();

            await Assert.That(await pendingTick).IsFalse();
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
