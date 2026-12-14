# Selecting affected tests

[TUnit Impact](https://tunit.dev/docs/execution/impact.md) is a beta feature. Keep TUnit, its logging package and the matching Impact beta on the same release. Use a trusted checkout with the SDK in `global.json`, the .NET 10 runtime, restored projects and enough history for a merge base.

## Local runs

Run from the repository root. A single built TUnit DLL provides the repository tool. It sees committed changes since the merge base plus staged, unstaged and untracked inputs.

```bash
git fetch origin main
dotnet restore
dotnet build tests/Dekaf.Tests.Unit -c Release -f net10.0 --no-restore
host=tests/Dekaf.Tests.Unit/bin/Release/net10.0/Dekaf.Tests.Unit.dll
dotnet "$host" impact --action explain --configuration Release --base origin/main
dotnet "$host" impact --action run --configuration Release --base origin/main
```

The repository run can start Docker and requires the same services and platform tools as a full run. Use `--base HEAD` for local edits alone. Keep generated reports outside the checkout. For a single project, inspect or validate the selection with the host options below.

```bash
dotnet test --project tests/Dekaf.Tests.Unit -c Release -f net10.0 --impact --base HEAD --impact-explain --list-tests
dotnet test --project tests/Dekaf.Tests.Unit -c Release -f net10.0 --impact --base HEAD --impact-shadow
```

Add `--impact-semantic` to try method selection for an isolated test edit. Validate with shadow mode, which reports failures outside the selection. Add a tree filter to compare a shard. For example, replay against the same trusted build and base without repeating Git analysis:

```bash
plan=$(mktemp)
dotnet "$host" --impact --base origin/main --list-tests --impact-export "$plan"
dotnet "$host" --impact-plan "$plan" --impact-shadow --treenode-filter '/*/*/CustomCaServerCertificateValidationTests/*'
rm "$plan"
```

The test host can return exit code 8 for zero tests. Use the repository tool for an empty selection. Omit Impact flags to run everything.

## CI policy

The [build job](../.github/workflows/ci.yml) runs `impact --action list --json` once on same-repository PRs against the event's base SHA. The build summary shows the decisions. The [adapter](../.github/scripts/impact.py) maps selected projects to existing jobs, including the three standalone NativeAOT smoke applications. It never examines changed paths. The integration host owns Kafka, Event Hubs, Redpanda, GSSAPI package round trips and NativeAOT integration. For framework-specific package changes, `targetFrameworks` selects the matching unit artifacts and integration jobs. A wildcard retains both frameworks. Debug leak checks follow the net10.0 unit host. GSSAPI verifies the package on both frameworks whenever integration is selected, so it still needs both integration archives.

Selection is conservative because the client uses runtime dispatch and shared fixtures. A project plan works across artifact-only jobs without running an SDK analysis on each shard. A missing, empty, invalid or timed-out plan leaves all test jobs enabled. Fork PRs, schedules, releases and manual runs bypass selection. Set the Actions variable `DEKAF_FULL_TESTS=true` to disable narrowing for PRs. The existing build, documentation, tooling and publication gates remain independent.

## Maintaining links

MSBuild provides project references, linked source, embedded fixtures, snapshots, Protobuf inputs and analyzers. For example, `tests/Dekaf.Tests.Unit/Protos/confluent/meta.proto` is compiled by both unit and integration hosts. Keep new file inputs in the consuming project, using `RepositoryInput` for files read at runtime.

[Repository components](../tunit.impact.json) cover cross-project and external inputs. The unit category check reads integration source. The GSSAPI test launches a separately packaged application. Aspire's test AppHost uses custom resource builders for `messaging` and `schema-registry`. Explicit links supplement automatic service discovery. Keep workflow and build files out of the ignore list.

Prefer JSON links for project scheduling. A host containing `[Covers*]` attributes can become an unindexed candidate for every change on a fresh runner. Before adopting test-specific links, index the host and compare shadow results. For a new host add the package, register its job and run `python3 -m unittest discover -s .github/scripts -p test_impact.py`. Check an isolated edit with `impact --action explain --base HEAD` in a clean checkout and verify both dependent and unaffected hosts.
