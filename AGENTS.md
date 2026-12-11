# Dekaf Development Guide

Dekaf is a high-performance, pure C# Apache Kafka client. Performance is the product: improve throughput, latency, CPU, and allocations together.

## Performance requirements

- Protected metrics are throughput, p50/p99 latency, CPU per message, allocations per message, and stability. Do not trade one for another without explicit maintainer approval, including for refactoring or review feedback.
- Hot paths include serialization, batch append/drain, channel writes, per-message produce/consume, and receive/parse loops. Keep per-message fast paths synchronous with `ValueTask`, allocate 0 B per message, and amortize necessary work per batch, connection, or epoch. Say in the PR which costs are per message and which are amortized.
- Hot paths must avoid LINQ, capturing lambdas, uncached delegates, boxing, string formatting, allocating collection conversions/iterators, interface-enumerator allocations, per-message async state machines, `Task.Run`, thread-pool hops, locks, exceptions as control flow, and O(n) scans or cleanup loops. Prefer spans, pooled buffers, static callbacks with explicit state, channels, and `Interlocked`. Remove completed operations from tracking collections and coordinate disposal of in-flight work, observing failures.
- Add or extend a benchmark fixture only when a change can materially move steady-state per-message or per-batch cost. That means it adds or removes an allocation, lock, `Interlocked` operation, await, copy, loop, scan, or data-structure operation on that path; or it changes an algorithm, buffer strategy, or threading; or it is a performance change. Such a change needs a steady-state `[MemoryDiagnoser]` fixture in `tools/Dekaf.Benchmarks/Benchmarks/Unit` that exercises the changed code, added or extended in the same PR as the product change; the gate builds the PR's fixture source against both revisions, so nothing has to land on `main` first.
- Do not add or require a benchmark for any other change. This includes bug fixes whose hot-path cost is a constant-time branch, field read, or flag check with no new allocation; error, retry, recovery, rebalance, and shutdown branches; control-plane and admin APIs, admin protocol messages, metadata/bootstrap/rebootstrap, options and builders, configuration validation, error mapping, `Dekaf.Testing`, docs, and tests. A file in a hot-path directory is not by itself a hot-path change. State the per-message cost in one line in the PR (for example "one bool check per record, 0 B") instead; the nightly gate run on `main` still measures hot-path directories. Reviewers must not ask for a fixture in these cases, and a review finding that asks for one is non-blocking. Every fixture adds CI time to every PR that touches it, so extend an existing fixture before adding a class.

## Performance gate

PRs that change hot-path directories (`src/Dekaf/{Producer,Consumer,ShareConsumer,Networking,Protocol,Serialization,Compression}/`, except `*Options.cs`), benchmark fixtures or build inputs can be measured by the [performance gate](.github/workflows/performance-gate.yml). It selects benchmark classes with `.github/scripts/performance_gate.py` (four hot-path sentinels, at most three classes per hot component directory, plus every fixture class the PR touches; a C# file that differs only in comments selects nothing) and runs one `ubuntu-latest` job per class. Each job measures baseline, candidate, baseline (A1/B/A2) back to back on one VM and compares medians. A class finishes in about 10 to 25 minutes, or up to about 50 when a regression is re-measured.

- The gate measures a PR only while it has the `performance` label: when it opens ready or leaves draft, on every later push, and when the label is added. Drafts are never measured. Without the label the gate starts no job, and `Enable-AutoMerge.ps1 -MarkReady` arms right away.
- Add the label (`gh pr edit <N> --add-label performance`) before promotion when the change needs a benchmark under [Performance requirements](#performance-requirements), or touches a fixture. Do not add it to other PRs: each measured PR takes up to twelve runner slots for about half an hour.
- A labeled head reports its verdict as the `Micro A1/B/A2 screen` check. `Assert-PrGreen.ps1` requires a gate run that measured that head, and `Enable-AutoMerge.ps1` arms only after the check has passed. Do not make the check required in the `Main` ruleset: unlabeled PRs never report it.
- Every night the gate measures `main` against the previous nightly head, which covers PRs merged without the label. Treat a red nightly run as a regression: find the PR with `workflow_dispatch` (`base_sha`, `head_sha`, `filters`), then fix or revert it. Use `workflow_dispatch` with `filters` for any other one-off targeted run.
- Do not add classes to `COMPONENTS` in `performance_gate.py` for a new fixture: touching the fixture already selects it, and a unit test caps each entry.
- `REGRESSION` fails the check only when the candidate is slower than both controls beyond the tolerance for that case size (20% under 100 ns, 15% under 1 µs, 10% from 1 µs), or allocates at least 24 B/op and 1% more than both controls, and the loss reproduces on an immediate repeat of those cases. Everything else passes; control drift and one-sided differences are notes. When the PR fixtures do not compile against the baseline, cases from fixture files the PR changed are reported as `NOT COMPARED`, and a class the PR adds is measured on the candidate alone, as is a case that a baseline phase fails to measure.
- Hosted runners drift 10% to 30% between processes on nanosecond cases even for identical binaries. A single delta inside the tolerance is noise, not a win or a loss. Local measurements are diagnostic only.
- On a red gate, open the job summary table and download the artifact (original BenchmarkDotNet exports and logs), then fix the product or state the tradeoff in the PR for maintainer approval. Do not rerun until green, widen tolerances, add PR-specific rules to `performance_gate.py`, or split fixtures into a separate PR. A `PASS` needs no rerun.
- Fixtures the gate runs must be steady-state: no `[IterationSetup]`/`[IterationCleanup]`, `InvocationCount` or cold-start strategies (those are skipped with a reason), and under about 16 expanded cases per class.
- CI runs the benchmarks. Build a new or changed fixture before pushing, but do not run benchmark suites locally for evidence; read the gate's job summary instead.
- CI also runs the stress tests. Do not dispatch stress-lane runs yourself, and do not block a PR on a manual stress run.
- Do not commit benchmark outputs, logs, reports, traces or evidence Markdown. Job summaries and artifacts are the evidence store; PR comments link them. The repository artifact-policy check enforces this.

## Library conventions and contracts

- For C# changes, follow the local [.editorconfig](.editorconfig) and the [shared C# style guide](https://github.com/thomhurst/editorconfig/blob/main/csharp.md). Use braces for control-flow bodies and one blank line between logical groups.
- Run `curb format <changed-path>` and `curb check <changed-path>` on changed C# files. Keep Roslyn build style analysis enabled for rules that require compilation.
- Use nullable reference types, init-only options, fluent builders, and existing modern C# conventions. Public APIs expose interfaces; implementations are internal or sealed.
- All awaits in `src/` use `ConfigureAwait(false)`; tests do not require it. Do not block on tasks with `.Result` or `.Wait()`.
- Kafka-specific exceptions derive from `KafkaException`; use `IsRetriable` for retry decisions.
- Producer `BufferMemory` limits apply to every append path, including the arena fast path. Exhaustion backpressures `ProduceAsync` until space is available.
- `ProduceAsync` cancellation before append prevents delivery, including during metadata lookup, channel writes, and memory reservation. After append, cancellation stops the caller's wait while delivery continues.
- `FlushAsync` cancellation stops waiting while batches continue sending. `FireAsync` has no cancellation-token overload; use `FlushAsync(cancellationToken)` for cancellable delivery waiting.

## Build and test

`global.json` is the source of truth for SDK selection and Microsoft.Testing.Platform (MTP). Install the .NET 10 runtime as well: the SDK is .NET 11, and the net10.0 tests and tools run on .NET 10. Benchmarks, stress tests and the profiling tools target net11.0. net11.0 builds compile with Runtime Async (`runtime-async=on`, set in `Directory.Build.targets`).

```powershell
dotnet build
dotnet test --project tests/Dekaf.Tests.Unit --configuration Release --framework net10.0
dotnet test --project tests/Dekaf.Tests.Integration --configuration Release --framework net10.0
```

- Add a project to the solution with `dotnet sln Dekaf.sln add --include-references false <project>`. Without that flag, SDK 11 also tries to add the project's references, stops at the first one already in the solution (`Solution folder 'src' already contains a project with the filename 'Dekaf.csproj'`), and writes nothing ([dotnet/sdk#53825](https://github.com/dotnet/sdk/issues/53825)).
- TUnit uses `--treenode-filter "/*/*/ClassName/TestName"` with `/<Assembly>/<Namespace>/<Class>/<Test>` segments. With MTP, use `--project` and pass test options directly, without an extra `--` or VSTest's `--filter`.
- Wildcards and segment-local OR are supported: `/*/*/(ClassA|ClassB)/*`. Use separate commands for different path shapes. Built test executables also accept these options.
- Features require TUnit unit tests; client behavior changes require integration tests; performance changes require benchmarks only as [Performance requirements](#performance-requirements) defines.
- Integration tests require Docker/Testcontainers.Kafka. `KafkaIntegrationTest` uses `KAFKA_TEST_IMAGE_TAG`; consult its fixture and CI for the current default and release-gate version matrix. The full broker-version matrix must pass before NuGet publishing.
- PR CI runs integration tests on net11.0 only, and skips the broker and NativeAOT integration lanes when every changed file is on the exclusion list in `ci.yml` (`Dekaf.Testing` or unit tests, for example). The nightly `CI` run on `main` covers every lane on net10.0 and net11.0. Run integration tests locally on net10.0 when a change has framework-specific code (`#if NET11_0_OR_GREATER`, for example).
- Producer/consumer benchmarks require Kafka; memory/serialization benchmarks do not require Docker.
- Mutation testing uses [Mutato](https://mutato.dev/llms.txt) over `Dekaf.Tests.Unit` (`.mutato/config.json`); the weekly `Mutation Tests` workflow runs the campaigns. Locally, always scope a run (`dotnet tool run mutato --files "**/Retry/*.cs"`, or `run --detach`, which defaults to the diff against `origin/main`): the coverage pass alone runs the whole suite. A survivor is a lead, not a mandate; leave equivalent mutants and the `untrusted` group alone.
- Investigate intermittent test failures instead of rerunning CI to obtain green. Use deterministic synchronization for timing-dependent tests and library serializers for protocol fixtures.
- Review final changes for reuse, quality, and efficiency before opening a PR (`/simplify` when available). Preserve the performance requirements above.
- Bundle open issues that overlap or touch similar functionality into one PR instead of opening one PR per issue, as long as the diff stays coherent and reviewable. Before starting an issue, search for such companions. Deliver each bundled issue in full, with its own tests and its own `Closes #<N>` line. Keep unrelated work in separate PRs. Details: [Related issues](.agents/skills/issue-pr-loop/SKILL.md#related-issues).
- Changes that only edit documentation (including agent instructions and skills), code comments, or both can be pushed straight to `main` without a PR or review cycle, including when that bypasses the PR and status-check rules on `main`. Read the full diff first: every changed line must be documentation text or a comment. Comments that tools act on (such as `// @ts-ignore` or `// ReSharper disable`), docs-site code, configuration and dependencies, and workflow files are not included. Run the checks that cover the changed files first (for example the docs build, or a compile for XML doc comments), rebase on the latest `origin/main`, and never force-push. A change that also touches anything else goes through a PR.
- Open every agent-created PR as a draft (`gh pr create --draft`) and follow the [draft review lifecycle](.agents/skills/issue-pr-loop/SKILL.md#draft-review-lifecycle), inside or outside the issue/PR loop: reviewers approve the draft's head before it is marked ready, and build/test CI runs only on ready PRs. Once both reviewers approve the current head, mark it ready and arm auto-merge in one step with `scripts/Enable-AutoMerge.ps1 -Pr <N> -MarkReady` (never a bare `gh pr ready`, never `gh pr merge --auto` directly). If the script marks the PR ready but reports that it is waiting for a check (the benchmarks of a PR with the `performance` label), run it again without `-MarkReady` once that check passes. GitHub squash-merges that head when the required checks pass, so there is no separate squash step. Any later push, including a rebase, disarms auto-merge and needs a new review cycle.
- Every review cycle, check both review threads (`pulls/<N>/reviews`, `pulls/<N>/comments`, GraphQL `reviewThreads`) and PR conversation comments (`issues/<N>/comments`). Reviewers differ: Claude often posts its review as a conversation comment, while other agents use review threads. A finding on either surface needs a disposition before merge.
- Resolve each PR review thread, whether a human or a bot opened it, as soon as you have dispositioned it: the fix is pushed to the PR head and your reply names the commit, or your reply pushes back on the finding with evidence. Leave a thread open only while it has no disposition. If the reviewer replies after your disposition, unresolve the thread and handle the reply.

## Stress testing (loaded evidence)

CI runs the stress tests (`.github/workflows/stress-tests.yml`). Agents do not dispatch, rerun or cancel stress-lane runs; they are paid runs owned by the maintainer and CI.

- When a stress run exists, read its verdict. A-B-A runs compare baseline → candidate → baseline on one VM; `stress_warmup.py` marks a run that never reaches steady state `INCONCLUSIVE`, and `stress_aba.py` gates throughput, p50/p95/p99, CPU/msg, allocations/msg and stability against both controls.
- Accept `PASS`. A `REGRESSION` needs a product fix or an explicitly recorded maintainer tradeoff.

## Repository map

- `src/Dekaf/`: core client; `Protocol/` contains unsafe, allocation-sensitive reader/writer ref structs; `Networking/` reads and writes sockets directly over multiplexed connections; `Producer/`, `Consumer/`, and `Serialization/` implement the main paths.
- `src/Dekaf.Compression.*/`, `Dekaf.Serialization.Json/`, `Dekaf.Extensions.*/`, and `Dekaf.SchemaRegistry*/`: optional integrations.
- `tests/Dekaf.Tests.Unit/`, `tests/Dekaf.Tests.Integration/`: TUnit suites.
- `tools/Dekaf.Benchmarks/`, `tools/Dekaf.StressTests/`: performance validation.
- `tools/profile-stress-test.sh`, `tools/Dekaf.TraceAnalyzer/`: phased trace capture and analysis.

## Autonomous self-improvement

Treat every problem you notice as work to act on, whether you find it while testing, developing, reading code, reviewing, or doing anything else. Examples include bugs, flaky or failing tests, incorrect docs, misleading comments, broken tooling, and gaps in these instructions.

- If the fix is trivial and low-risk, fix it as part of the current work and mention it in the PR description.
- If the fix is out of scope for the current work, raise a GitHub issue at the point you discover it so it can be fixed later. Include what you saw, where you saw it (file and line, command, or CI run), how to reproduce it, and the expected behavior. Search existing issues first, and add to a matching issue instead of opening a duplicate. Write it as [Writing issues](#writing-issues) describes.
- Do not ignore a problem because it existed before your change or is unrelated to it.

Keep agent instructions focused on non-obvious project requirements. Prefer links to maintained code or workflows over duplicated tutorials, examples, and inventories.

### Writing issues

Every issue must be understood by a reader who has never seen Dekaf, from its title and first paragraph alone. This matters most in another project's repository: its maintainers do not know our code, terms or constraints, and an issue they cannot follow gets ignored or closed.

- **Title:** the observed problem or the requested capability in that project's own API terms, for example "`BasicPublishAsync` rejects `ReadOnlyMemory<byte>` header values". No Dekaf names or shorthand.
- **Summary first:** open with two or three plain sentences: what happens, what you expected, and why a user of that project would care. Details come after.
- **Their vocabulary, not ours:** do not use Dekaf's internal type, component or decision names, or our own targets and budgets; say what the code does instead. Use the project's issue template when it has one.
- **Short sections:** Summary, Reproduction, Expected and actual, Environment (exact versions); for a feature, Proposal instead of Expected and actual. The reproduction is minimal and self-contained, never needs Dekaf, and source links are pinned to the tag you checked.
- **One ask, stated once:** one problem per issue. End with a direct question or request, not a menu of options.
- **Cut what the maintainer does not need to act:** investigation narrative, hedging, our workarounds, local paths, worktree names, internal CI details. Mention Dekaf once, at the end, with a link to the tracking issue.
- **Check before filing:** search the project's open and closed issues, and its `main` branch and unreleased release notes, not only the version we use.
- **Reread as the maintainer:** could they tell within 30 seconds what is wrong and what you are asking? If a maintainer says an issue is unclear, rewrite the body in place, then reply with a short plain summary.

When a parked intermittent failure recurs, link the failing run on its issue and remove `on-hold` so the [issue/PR loop](.agents/skills/issue-pr-loop/SKILL.md) can pick it up again.
