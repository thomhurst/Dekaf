using Microsoft.Extensions.Logging;
using ModularPipelines;
using ModularPipelines.Context;

namespace Dekaf.Pipeline.Modules;

public record VersionInfo(string SemVer, string? NuGetVersion);

public class GenerateVersionModule : Module<VersionInfo>
{
    protected override Task<VersionInfo> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        // In CI, .github/scripts/resolve-version.sh has already chosen the version and exported it
        // as DEKAF_VERSION: the tag of a published release, or the version GitVersion computed for
        // any other run. Reuse it so the packages carry the version the workflow resolved.
        string? resolvedVersion = Environment.GetEnvironmentVariable("DEKAF_VERSION");

        if (!string.IsNullOrEmpty(resolvedVersion))
        {
            context.Logger.LogInformation("Using the version CI resolved: {SemVer}", resolvedVersion);
            return Task.FromResult(new VersionInfo(resolvedVersion, resolvedVersion));
        }

        // A release must ship the version of its tag; never fall back to a computed one.
        if (Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME") == "release")
        {
            throw new InvalidOperationException(
                "DEKAF_VERSION is not set on a release run; run .github/scripts/resolve-version.sh first.");
        }

        // Local development, or a CI run where GitVersion failed: use the version GitVersion.MsBuild
        // compiled into this pipeline. It runs the GitVersion version pinned in Directory.Packages.props
        // against this repository's GitVersion.yml, so it understands the config the CI action reads.
        // ModularPipelines.Git's GetVersioningInformationAsync is not used: it installs its own pinned
        // GitVersion.Tool, which can lag the config format. SemVer excludes the +build metadata (which
        // NuGet ignores), so it is the value we pack.
        string semVer = GitVersionInformation.SemVer;
        context.Logger.LogInformation("Version is: {SemVer}", semVer);
        return Task.FromResult(new VersionInfo(semVer, semVer));
    }
}
