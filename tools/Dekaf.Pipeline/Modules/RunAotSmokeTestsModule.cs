using Microsoft.Extensions.Logging;
using ModularPipelines;
using ModularPipelines.Context;
using ModularPipelines.DotNet.Options;
using ModularPipelines.Options;

namespace Dekaf.Pipeline.Modules;

[DependsOn<BuildModule>]
public class RunAotSmokeTestsModule : Module<IReadOnlyList<CommandResult>?>
{
    private static readonly AotSmokeProject[] s_projects =
    [
        new("Dekaf.Tests.Aot.csproj", "core"),
        new("Dekaf.Tests.Aot.DependencyInjection.csproj", "dependency-injection")
    ];

    protected override void Configure(ModuleConfigurationBuilder module)
    {
        module.WithTimeout(TimeSpan.FromMinutes(20));
    }

    protected override async Task<IReadOnlyList<CommandResult>?> ExecuteAsync(
        IModuleContext context,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            context.Logger.LogInformation("Skipping NativeAOT smoke tests on non-Linux OS.");
            return null;
        }

        ModularPipelines.FileSystem.FolderPath rootDirectory = (await context.Tools.Git.Information.GetRequiredInfoAsync(cancellationToken)).Root;
        var results = new List<CommandResult>(s_projects.Length * 2);

        foreach (AotSmokeProject smokeProject in s_projects)
        {
            ModularPipelines.FileSystem.FilePath? project = rootDirectory.FindFile(x => x.Name == smokeProject.ProjectFileName);
            if (project is null)
            {
                throw new InvalidOperationException($"{smokeProject.ProjectFileName} not found");
            }

            string outputDirectory = Path.Combine(
                rootDirectory.Path,
                "artifacts",
                "aot",
                smokeProject.OutputName);

            CommandResult publishResult = await context.Tools.DotNet.PublishAsync(
                new DotNetPublishOptions
                {
                    ProjectSolution = project.Path,
                    Configuration = "Release",
                    Framework = "net11.0",
                    Runtime = "linux-x64",
                    NoRestore = true,
                    Output = outputDirectory,
                    Properties =
                    [
                        new KeyValue("PublishAot", "true"),
                        new KeyValue("SelfContained", "true"),
                        new KeyValue("ContinuousIntegrationBuild", "true"),
                        new KeyValue("TreatWarningsAsErrors", "true")
                    ]
                },
                null,
                cancellationToken);
            results.Add(publishResult);

            string executablePath = Path.Combine(
                outputDirectory,
                Path.GetFileNameWithoutExtension(smokeProject.ProjectFileName));
            CommandResult runResult = await context.Shell.RunAsync(
                new CommandLineToolOptions(executablePath),
                new CommandExecutionOptions
                {
                    WorkingDirectory = outputDirectory
                },
                cancellationToken);
            results.Add(runResult);
        }

        return results;
    }

    private sealed record AotSmokeProject(string ProjectFileName, string OutputName);
}
