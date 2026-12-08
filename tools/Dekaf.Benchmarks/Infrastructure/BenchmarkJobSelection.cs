using System.Diagnostics;
using System.Text;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.ConsoleArguments;
using BenchmarkDotNet.Filters;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Loggers;

namespace Dekaf.Benchmarks.Infrastructure;

internal enum BenchmarkJob
{
    Dry,
    Short,
    Medium,
    Long,
    VeryLong,
    Default
}

internal static class BenchmarkJobSelection
{
    private const string SelectedJobCategory = "Dekaf.CommandLineJob";

    internal static string[] ExpandResponseFiles(string[] arguments)
    {
        var expanded = new List<string>(arguments.Length);

        foreach (string argument in arguments)
        {
            if (argument is not ['@', .. var path] || !File.Exists(path))
            {
                expanded.Add(argument);
                continue;
            }

            foreach (string line in File.ReadAllLines(path))
            {
                expanded.AddRange(ConsumeTokens(line));
            }
        }

        return expanded.ToArray();
    }

    internal static BenchmarkJob? GetExplicitJob(string[] arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            string argument = arguments[i];
            if (argument is "-j" or "--job")
            {
                return i + 1 < arguments.Length ? Resolve(arguments[i + 1]) : null;
            }

            const string LongPrefix = "--job=";
            const string ShortPrefix = "-j=";
            if (argument.StartsWith(LongPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Resolve(argument[LongPrefix.Length..]);
            }

            if (argument.StartsWith(ShortPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return Resolve(argument[ShortPrefix.Length..]);
            }
        }

        return null;
    }

    internal static ManualConfig ApplyExplicitJob(ManualConfig config, string[] arguments)
    {
        if (GetExplicitJob(arguments) is not { } selectedJob)
        {
            return config;
        }

        (bool parsed, IConfig? commandLineConfig, _) = ConfigParser.Parse(arguments, NullLogger.Instance);
        Job[] configuredJobs = parsed && commandLineConfig is not null ? commandLineConfig.GetJobs().ToArray() : [];

        // BenchmarkDotNet applies customized CLI jobs as mutators to class jobs, so injecting the
        // unmodified preset in that case would duplicate cases and discard the requested settings.
        if (!parsed || configuredJobs.Any(job => job.Meta.IsMutator))
        {
            return config;
        }

        Job[] jobs = configuredJobs.Length == 0 ? [GetPreset(selectedJob)] : configuredJobs;

        // A customized class job keeps the preset's ID, and class settings such as [InvocationCount] change the
        // selected job, so neither the ID nor the job's values identify it. BenchmarkDotNet keeps the category when
        // it applies those settings or merges equal jobs, and does not show it in reports.
        return config
            .AddJob(jobs.Select(job => job.WithCategory(SelectedJobCategory)).ToArray())
            .AddFilter(new SimpleFilter(benchmarkCase => benchmarkCase.Job.Meta.HasCategory(SelectedJobCategory)));
    }

    private static Job GetPreset(BenchmarkJob job)
    {
        return job switch
        {
            BenchmarkJob.Dry => Job.Dry,
            BenchmarkJob.Short => Job.ShortRun,
            BenchmarkJob.Medium => Job.MediumRun,
            BenchmarkJob.Long => Job.LongRun,
            BenchmarkJob.VeryLong => Job.VeryLongRun,
            BenchmarkJob.Default => Job.Default,
            _ => throw new UnreachableException()
        };
    }

    private static BenchmarkJob? Resolve(string value)
    {
        return value.ToUpperInvariant() switch
        {
            "DRY" => BenchmarkJob.Dry,
            "SHORT" => BenchmarkJob.Short,
            "MEDIUM" => BenchmarkJob.Medium,
            "LONG" => BenchmarkJob.Long,
            "VERYLONG" => BenchmarkJob.VeryLong,
            "DEFAULT" => BenchmarkJob.Default,
            _ => null
        };
    }

    // Mirrors BenchmarkDotNet's ConfigParser response-file tokenization.
    private static IEnumerable<string> ConsumeTokens(string line)
    {
        bool insideQuotes = false;
        var token = new StringBuilder();

        for (int i = 0; i < line.Length; i++)
        {
            char character = line[i];
            if (character == ' ' && !insideQuotes)
            {
                if (token.Length > 0)
                {
                    yield return GetToken(token);
                    token.Clear();
                }

                continue;
            }

            if (character == '"')
            {
                insideQuotes = !insideQuotes;
                continue;
            }

            if (character == '\\' && insideQuotes && i + 1 < line.Length)
            {
                if (line[i + 1] == '"')
                {
                    insideQuotes = false;
                    i++;
                    continue;
                }

                if (line[i + 1] == '\\')
                {
                    token.Append('\\');
                    i++;
                    continue;
                }
            }

            token.Append(character);
        }

        if (token.Length > 0)
        {
            yield return GetToken(token);
        }

        static string GetToken(StringBuilder tokenBuilder)
        {
            string value = tokenBuilder.ToString();
            return value.Contains(' ') ? $" {value}" : value;
        }
    }
}
