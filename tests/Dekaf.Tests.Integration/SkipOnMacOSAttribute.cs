namespace Dekaf.Tests.Integration;

public sealed class SkipOnMacOSAttribute(string reason) : SkipAttribute(reason)
{
    public override Task<bool> ShouldSkip(TestRegisteredContext context)
    {
        return Task.FromResult(OperatingSystem.IsMacOS());
    }
}
