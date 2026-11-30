namespace Dekaf.Tests;

/// <summary>
/// Opts the suite into TUnit adaptive parallelism, so the parallel-test limit follows the
/// machine's spare CPU and memory instead of a fixed 2x processor count. The setting lives in
/// the test project, not in CI arguments, so local runs and every CI lane behave the same.
/// The <c>--maximum-parallel-tests</c> and <c>--adaptive-*-parallel-tests</c> options still
/// override it for a single run.
/// </summary>
public static class AdaptiveParallelism
{
    [Before(HookType.TestDiscovery)]
    public static void Enable(BeforeTestDiscoveryContext context)
    {
        // TUNITEXP001: adaptive parallelism is experimental in TUnit.
#pragma warning disable TUNITEXP001
        context.Settings.Parallelism.Adaptive = true;
#pragma warning restore TUNITEXP001
    }
}
