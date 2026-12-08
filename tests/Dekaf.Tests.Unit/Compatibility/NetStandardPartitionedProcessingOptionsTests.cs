using System.Reflection;
using System.Runtime.Loader;

namespace Dekaf.Tests.Unit.Compatibility;

public sealed class NetStandardPartitionedProcessingOptionsTests
{
    [Test]
    public async Task Validate_LimitsStopTimeoutToNetFrameworkTimerRange()
    {
        var loadContext = new AssemblyLoadContext("netstandard-partitioned-options", isCollectible: true);
        try
        {
            System.Reflection.Assembly assembly = loadContext.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,
                "compatibility", "netstandard2.0", "Dekaf.dll"));
            Type optionsType = assembly.GetType("Dekaf.Consumer.PartitionedProcessingOptions", throwOnError: true)!;
            MethodInfo validate = optionsType.GetMethod("Validate", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var limit = TimeSpan.FromMilliseconds(int.MaxValue);

            await Assert.That(() => Validate(limit)).ThrowsNothing();
            ArgumentOutOfRangeException? exception = await Assert.That(() => Validate(limit + TimeSpan.FromTicks(1)))
                .Throws<ArgumentOutOfRangeException>();
            await Assert.That(exception!.ParamName).IsEqualTo("StopTimeout");

            void Validate(TimeSpan stopTimeout)
            {
                object options = Activator.CreateInstance(optionsType)!;
                optionsType.GetProperty("StopTimeout")!.SetValue(options, stopTimeout);
                validate.Invoke(options, BindingFlags.DoNotWrapExceptions, null, null, null);
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
