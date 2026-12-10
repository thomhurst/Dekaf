using System.Reflection;
using System.Runtime.Loader;

namespace Dekaf.Tests.Unit.Compatibility;

public sealed class NetStandardMetadataMaxAgeTests
{
    // Every builder uses this validator. The builders need package dependencies that the fixture does not copy.
    [Test]
    public async Task ValidateMetadataMaxAge_IsLimitedToNetFrameworkTimerRange()
    {
        var loadContext = new AssemblyLoadContext("netstandard-metadata-max-age", isCollectible: true);
        try
        {
            System.Reflection.Assembly assembly = loadContext.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory,
                "compatibility", "netstandard2.0", "Dekaf.dll"));
            MethodInfo validate = assembly.GetType("Dekaf.Internal.ConnectionOptionValidation", throwOnError: true)!
                .GetMethod("ValidateMetadataMaxAge", [typeof(TimeSpan), typeof(string)])!;
            var limit = TimeSpan.FromMilliseconds(int.MaxValue);

            await Assert.That(Validate(limit)).IsEqualTo(limit);
            ArgumentOutOfRangeException? exception = await Assert.That(() => Validate(limit + TimeSpan.FromTicks(1)))
                .Throws<ArgumentOutOfRangeException>();
            await Assert.That(exception!.ParamName).IsEqualTo("interval");

            TimeSpan Validate(TimeSpan interval)
            {
                return (TimeSpan)validate.Invoke(null, BindingFlags.DoNotWrapExceptions, null, [interval, "interval"], null)!;
            }
        }
        finally
        {
            loadContext.Unload();
        }
    }
}
