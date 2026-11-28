using Microsoft.Extensions.Logging;
using ModularPipelines;
using ModularPipelines.Context;
using ModularPipelines.DotNet.Options;
using ModularPipelines.Options;

namespace Dekaf.Pipeline.Modules;

[DependsOn<BuildModule>]
public abstract class RunIntegrationTestsModule : Module<IReadOnlyList<CommandResult>?>
{
    /// <summary>
    /// The TUnit test category to filter by (matches [Category("X")] on test classes).
    /// </summary>
    protected abstract string Category
    {
        get;
    }

    protected virtual TimeSpan ModuleTimeout => TimeSpan.FromMinutes(30);

    protected virtual TimeSpan ProcessTimeout => TimeSpan.FromMinutes(12);

    protected override void Configure(ModuleConfigurationBuilder module)
    {
        module.WithTimeout(ModuleTimeout);
    }

    protected override async Task<IReadOnlyList<CommandResult>?> ExecuteAsync(
        IModuleContext context, CancellationToken cancellationToken)
    {
        // Integration tests require Docker with Linux containers
        // Skip on Windows and macOS where Kafka containers don't work
        if (!OperatingSystem.IsLinux())
        {
            context.Logger.LogInformation("Skipping integration tests on {OS} (requires Linux for Docker containers)",
                OperatingSystem.IsWindows() ? "Windows" : "macOS");
            return null;
        }

        var results = new List<CommandResult>();

        ModularPipelines.FileSystem.FilePath? project = (await context.Tools.Git.Information.GetRequiredInfoAsync(cancellationToken)).Root.FindFile(x => x.Name == "Dekaf.Tests.Integration.csproj");

        if (project is null)
        {
            throw new InvalidOperationException("Dekaf.Tests.Integration.csproj not found");
        }

        var arguments = new List<string>
        {
            "--",
            "--hangdump",
            "--hangdump-timeout", "5m", // Creates diagnostic dump then kills process if it hangs
            "--log-level", "Debug",
            "--treenode-filter", $"/**[Category={Category}]"
        };

        context.Logger.LogInformation("Running integration tests for category: {Category}", Category);

        // Process-level timeout as safety fallback (matches TestBaseModule pattern)
        using var timeoutCts = new CancellationTokenSource(ProcessTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        string framework = TestBaseModule.GetTargetFramework();

        try
        {
            CommandResult testResult = await context.Tools.DotNet.RunAsync(
                new DotNetRunOptions
                {
                    NoBuild = true,
                    Configuration = "Release",
                    Framework = framework,
                    Arguments = arguments
                },
                new CommandExecutionOptions
                {
                    WorkingDirectory = project.Folder!.Path,
                    EnvironmentVariables = new Dictionary<string, string?>
                    {
                        ["NET_VERSION"] = framework,
                        ["DOTNET_GCConserveMemory"] = "9", // Aggressive GC to reduce memory pressure on CI
                    }
                },
                linkedCts.Token);

            results.Add(testResult);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Integration tests for category '{Category}' exceeded {ProcessTimeout.TotalMinutes:0} minute process timeout");
        }

        return results;
    }
}
