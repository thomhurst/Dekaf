#!/usr/bin/env pwsh
# Exercises the merge/auto-merge check gate in AssertPrGreenChecks.ps1 and pins the workflow
# contracts it relies on, without GitHub.
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AssertPrGreenChecks.ps1')
$workflows = Join-Path $PSScriptRoot '../.github/workflows'

function Assert-Equal($Actual, $Expected, [string]$Message) {
    $actualJson = ConvertTo-Json -InputObject $Actual -Compress -Depth 10
    $expectedJson = ConvertTo-Json -InputObject $Expected -Compress -Depth 10
    if ($actualJson -ne $expectedJson) { throw "$Message. Expected $expectedJson, got $actualJson." }
}

function New-Check([string]$Name, [string]$Workflow, [string]$Status, [string]$Conclusion = '', $StartedAt = '2026-10-28T12:00:00Z') {
    [pscustomobject]@{ __typename = 'CheckRun'; name = $Name; workflowName = $Workflow; status = $Status; conclusion = $Conclusion; startedAt = $StartedAt }
}

# Superseded executions on the same head: the newest per workflow and name wins.
$draftSkip = New-Check 'Detect Changes' 'CI' 'COMPLETED' 'SKIPPED' '2026-10-28T10:00:00Z'
$cancelled = New-Check 'Detect Changes' 'CI' 'COMPLETED' 'CANCELLED' '2026-10-28T11:00:00Z'
$current = New-Check 'Detect Changes' 'CI' 'COMPLETED' 'SUCCESS' ([DateTime]::new(2026, 10, 28, 12, 0, 0, [DateTimeKind]::Utc))
$selected = @(Select-CurrentCheck @($cancelled, $current, $draftSkip))
Assert-Equal $selected.Count 1 'Only the newest execution of a check counts'
Assert-Equal $selected[0].conclusion 'SUCCESS' 'A cancelled or skipped superseded execution must not deny'
$queued = New-Check 'Detect Changes' 'CI' 'QUEUED' '' '0001-01-01T00:00:00Z'
Assert-Equal (@(Select-CurrentCheck @($current, $queued))[0].status) 'QUEUED' 'A check that has not started is the newest execution'
$status = [pscustomobject]@{ __typename = 'StatusContext'; context = 'legacy'; state = 'SUCCESS' }
Assert-Equal (@(Select-CurrentCheck @($status, $current)).Count) 2 'Status contexts pass through'
Assert-Equal (@(Select-CurrentCheck @(New-Check 'Build' 'CI' 'COMPLETED' 'SUCCESS'; New-Check 'Build' 'Other' 'COMPLETED' 'FAILURE')).Count) 2 'Same-named checks of different workflows are distinct'

# Merge mode: everything terminal and passing.
$green = @((New-Check 'CI Passed' 'CI' 'COMPLETED' 'SUCCESS'), (New-Check 'Docs' 'CI' 'COMPLETED' 'SKIPPED'), (New-Check 'CodeRabbit' '' 'COMPLETED' 'NEUTRAL'))
Assert-Equal @(Get-CheckDenial $green).Count 0 'Passing, skipped and neutral checks allow a merge'
$pendingCi = New-Check 'Build & Pack' 'CI' 'IN_PROGRESS'
Assert-Equal @(Get-CheckDenial @($pendingCi)) @('Build & Pack: state=IN_PROGRESS') 'Merge mode denies pending checks'
Assert-Equal @(Get-CheckDenial @([pscustomobject]@{ context = 'legacy'; state = 'PENDING' })) @('legacy: state=PENDING') 'Merge mode denies a pending status context'

# Auto-merge mode: only the awaited workflows may still be pending.
Assert-Equal @(Get-CheckDenial @($pendingCi, (New-Check 'Dependency Review' 'Dependency Review' 'QUEUED')) -ForAutoMerge).Count 0 'Awaited workflows may be pending when arming'
Assert-Equal @(Get-CheckDenial @(New-Check 'Unit Tests' 'CI' 'COMPLETED' 'FAILURE') -ForAutoMerge) @('Unit Tests: state=FAILURE') 'A failed check denies arming'
Assert-Equal @(Get-CheckDenial @(New-Check 'Micro A1/B/A2 screen' 'Performance gate' 'IN_PROGRESS') -ForAutoMerge).Count 0 'The performance gate may be pending here; Get-UnrequiredCheckDenial decides whether GitHub waits for it'
Assert-Equal @(Get-CheckDenial @(New-Check 'Greptile Review' '' 'IN_PROGRESS') -ForAutoMerge) @('Greptile Review: state=IN_PROGRESS') 'A pending app check denies arming'

# A PR with the performance label must be measured: only a selection run measured its head.
$labels = @([pscustomobject]@{ name = 'enhancement' }, [pscustomobject]@{ name = 'performance' })
$unlabeled = @([pscustomobject]@{ name = 'enhancement' })
$draftPlan = @(Select-CurrentCheck @(New-Check 'Select benchmark classes' 'Performance gate' 'COMPLETED' 'SKIPPED'))
foreach ($none in @(@{ Labels = $unlabeled }, @{ Labels = @() }, @{ Labels = $null })) {
    Assert-Equal @(Get-PerformanceGateDenial -Checks $draftPlan -Labels $none.Labels).Count 0 'A PR without the label may merge unmeasured'
}
Assert-Equal @(Get-PerformanceGateDenial -Checks @() -Labels $labels).Count 1 'A labeled head without a run denies a merge'
Assert-Equal @(Get-PerformanceGateDenial -Checks $draftPlan -Labels $labels -ForAutoMerge).Count 1 'A skipped selection is not a measurement'
$selecting = @(Select-CurrentCheck @($draftPlan[0], (New-Check 'Select benchmark classes' 'Performance gate' 'QUEUED' '' '0001-01-01T00:00:00Z')))
Assert-Equal @(Get-PerformanceGateDenial -Checks $selecting -Labels $labels -ForAutoMerge).Count 0 'Arming may proceed once the ready run is selecting'
Assert-Equal @(Get-PerformanceGateDenial -Checks $selecting -Labels $labels).Count 1 'Merging waits for the selection'
$selected = @(New-Check 'Select benchmark classes' 'Performance gate' 'COMPLETED' 'SUCCESS')
Assert-Equal @(Get-PerformanceGateDenial -Checks $selected -Labels $labels).Count 0 'A measured head may merge'

# A workflow whose verdict the base branch does not require must have passed already.
$withoutScreen = @('CI Passed', 'Dependency Review')
$withScreen = $withoutScreen + 'Micro A1/B/A2 screen'
$awaitsScreen = @("'Micro A1/B/A2 screen' (workflow 'Performance gate')")
$plan = New-Check 'Select benchmark classes' 'Performance gate' 'COMPLETED' 'SUCCESS' '2026-10-28T12:00:00Z'
$measuring = New-Check 'SomeBenchmarks' 'Performance gate' 'IN_PROGRESS' '' '2026-10-28T12:01:00Z'
$measured = New-Check 'SomeBenchmarks' 'Performance gate' 'COMPLETED' 'SUCCESS' '2026-10-28T12:01:00Z'
$passed = New-Check 'Micro A1/B/A2 screen' 'Performance gate' 'COMPLETED' 'SUCCESS' '2026-10-28T12:20:00Z'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $measuring, $pendingCi) -RequiredChecks $withScreen) @() 'GitHub waits for every required verdict'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $measuring, $pendingCi) -RequiredChecks $withoutScreen) $awaitsScreen 'Running benchmarks block while their verdict is not required'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $measured) -RequiredChecks $withoutScreen) $awaitsScreen 'A verdict that is not registered yet has not passed'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $measured, $passed, $pendingCi) -RequiredChecks $withoutScreen) @() 'A passed verdict allows arming while required CI runs'
$failedScreen = New-Check 'Micro A1/B/A2 screen' 'Performance gate' 'COMPLETED' 'FAILURE' '2026-10-28T12:20:00Z'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $measured, $failedScreen) -RequiredChecks $withoutScreen) $awaitsScreen 'A failed verdict has not passed'
$laterPlan = New-Check 'Select benchmark classes' 'Performance gate' 'COMPLETED' 'SUCCESS' '2026-10-28T13:00:00Z'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($laterPlan, $measured, $passed) -RequiredChecks $withoutScreen) $awaitsScreen 'The verdict of an earlier run on the same head does not cover a newer run'
$laterSkip = New-Check 'matrix.name' 'Performance gate' 'COMPLETED' 'SKIPPED' '2026-10-28T13:00:00Z'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $measured, $passed, $laterSkip) -RequiredChecks $withoutScreen) @() 'A later skipped job does not invalidate the verdict'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($draftPlan[0], $laterSkip, $pendingCi) -RequiredChecks $withoutScreen) @() 'A gate that started no job is not awaited'
Assert-Equal @(Get-UnrequiredCheckDenial -Checks @($plan, $passed, $pendingCi) -RequiredChecks @()).Count 2 'Without any required check, CI and Dependency Review must pass first too'

# Claude review of the current head.
$review = [pscustomobject]@{ user = [pscustomobject]@{ login = 'github-actions[bot]' }; body = "<!-- REVIEW_RUN: 1/1; HEAD: abc -->`nLooks good." }
Assert-Equal (Test-ClaudeReviewForHead -Comments @($review) -Head 'abc') $true 'A review comment for the head counts'
Assert-Equal (Test-ClaudeReviewForHead -Comments @($review) -Head 'def') $false 'A review of an older head does not count'
$forged = [pscustomobject]@{ user = [pscustomobject]@{ login = 'someone' }; body = $review.body }
Assert-Equal (Test-ClaudeReviewForHead -Comments @($forged) -Head 'abc') $false 'Only the workflow account posts reviews'

# A maintainer cleared the old request while a writer was between its read and write.
. (Join-Path $PSScriptRoot 'AssertPrGreenForkAutoMerge.ps1')
& {
    $calls = [Collections.Generic.List[string]]::new()
    function gh {
        $calls.Add($args -join ' ')
        $global:LASTEXITCODE = $apiExit
        $runningWriter
    }
    $apiExit = 0
    $runningWriter = 123
    Assert-Equal ([bool](Get-ForkArmDenial 42 'owner/repo' @{ enabledAt = 'yesterday' })) $true 'Require the prior request to clear first'
    Assert-Equal $calls.Count 0 'An existing request already denies arming'
    Assert-Equal ([bool](Get-ForkArmDenial 42 'owner/repo' $null)) $true 'A writer that can still clear the new request blocks re-arming'
    Assert-Equal $calls[0] 'api --paginate repos/owner/repo/actions/workflows/disarm-fork-auto-merge.yml/runs?status=in_progress&per_page=100 --jq .workflow_runs[] | select(.display_title == "Disarm fork PR #42") | .id' 'Check running writers for the PR across heads'
    $runningWriter = @()
    Assert-Equal ([bool](Get-ForkArmDenial 42 'owner/repo' $null)) $false 'Arming can proceed once the writer exits'
    $apiExit = 1
    Assert-Equal ([bool](Get-ForkArmDenial 42 'owner/repo' $null)) $true 'An unreadable writer list blocks arming'
}

# -MarkReady must not promote a draft while a check that would deny arming is pending.
& {
    $calls = [Collections.Generic.List[string]]::new()
    function gh {
        $calls.Add($args -join ' ')
        if ($args[1] -eq 'ready') { $global:LASTEXITCODE = 1; return }
        $global:LASTEXITCODE = 0
        @{ isDraft = $true; headRefOid = 'abc'; statusCheckRollup = $rollup } | ConvertTo-Json -Depth 5
    }
    $enable = Join-Path $PSScriptRoot 'Enable-AutoMerge.ps1'
    $rollup = @(New-Check 'CodeRabbit' '' 'IN_PROGRESS')
    & $enable -Pr 42 -MarkReady
    Assert-Equal $LASTEXITCODE 1 'A pending app check denies promotion'
    Assert-Equal @($calls | Where-Object { $_ -like 'pr ready*' }).Count 0 'A pending app check leaves the PR a draft'
    # The fake `gh pr ready` fails, so the script stops right after attempting the promotion.
    $rollup = @((New-Check 'CodeRabbit' '' 'COMPLETED' 'SUCCESS'), (New-Check 'Dependency Review' 'Dependency Review' 'QUEUED'), (New-Check 'Detect Changes' 'CI' 'COMPLETED' 'CANCELLED'))
    & $enable -Pr 42 -MarkReady
    Assert-Equal @($calls | Where-Object { $_ -like 'pr ready*' }) @('pr ready 42') 'Finished app checks, awaited checks and a cancelled CI run allow promotion'
}

# The full arming script against both ruleset settings. Every other condition is satisfied.
& {
    $calls = [Collections.Generic.List[string]]::new()
    $state = @{ Draft = $true; Pr = 'OPEN'; Labels = $labels }
    # GitHub's successive mergeability answers; the last one repeats.
    $merge = @{ States = @('MERGEABLE/BLOCKED'); Reads = 0; Sleeps = 0 }
    function Start-Sleep { $merge.Sleeps++ }
    function gh {
        # An unquoted `a,b` list reaches a function as a nested array; gh receives it comma-joined.
        $call = @($args | ForEach-Object { $_ -join ',' }) -join ' '
        $calls.Add($call)
        $global:LASTEXITCODE = 0
        switch -Wildcard ($call) {
            'pr ready *' { $state.Draft = $false; return }
            'pr merge *' { return }
            'pr view * --jq .headRefOid' { return 'abc' }
            'pr view * --jq *' { return '1' }
            'pr view * --json *,mergeable,*' {
                $mergeable, $mergeState = $merge.States[[Math]::Min($merge.Reads++, $merge.States.Count - 1)] -split '/'
                return @{
                    state = $state.Pr; isDraft = $state.Draft; isCrossRepository = $false; baseRefName = 'release/1.x'; headRefOid = 'abc'; labels = $state.Labels
                    mergeable = $mergeable; mergeStateStatus = $mergeState; statusCheckRollup = $rollup; latestReviews = @(); commits = @()
                } | ConvertTo-Json -Depth 5
            }
            'pr view *' { return @{ isDraft = $state.Draft; headRefOid = 'abc'; labels = $state.Labels; statusCheckRollup = $rollup } | ConvertTo-Json -Depth 5 }
            'api --paginate repos/owner/repo/rules/branches/release%2F1.x*' { $global:LASTEXITCODE = $rulesExit; return $rules }
            'api repos/owner/repo/issues/42/comments *' { return '<!-- REVIEW_RUN: 1/1; HEAD: abc -->' }
            'api graphql *' { return '{"data":{"repository":{"pullRequest":{"reviewThreads":{"pageInfo":{"hasNextPage":false},"nodes":[]}}}}}' }
            default { throw "Unexpected gh call: $call" }
        }
    }
    function Invoke-Enable([switch]$MarkReady) {
        $calls.Clear()
        $merge.Reads = $merge.Sleeps = 0
        $state.Draft = [bool]$MarkReady
        # The scripts write denials to the process's stderr, which PowerShell redirection misses.
        $stderr = [Console]::Error
        $captured = [IO.StringWriter]::new()
        [Console]::SetError($captured)
        try { & (Join-Path $PSScriptRoot 'Enable-AutoMerge.ps1') -Pr 42 -Repo owner/repo -MarkReady:$MarkReady 6>$null }
        finally { [Console]::SetError($stderr) }
        @{
            Exit   = $LASTEXITCODE
            Ready  = @($calls | Where-Object { $_ -like 'pr ready*' })
            Merges = @($calls | Where-Object { $_ -like 'pr merge*' })
            Error  = $captured.ToString()
            Sleeps = $merge.Sleeps
        }
    }
    $ready = @('pr ready 42 --repo owner/repo')
    $armed = @('pr merge 42 --repo owner/repo --auto --squash --match-head-commit abc')
    $rulesExit = 0

    $rollup = @($plan, $measuring, $pendingCi)
    $rules = $withScreen
    $result = Invoke-Enable -MarkReady
    Assert-Equal @($result.Exit, $result.Ready, $result.Merges, $result.Sleeps) @(0, $ready, $armed, 0) 'A required benchmark check may be pending when arming, and nothing waits'

    # GitHub reports UNKNOWN while it recomputes mergeability after the promotion.
    foreach ($case in @(
        @{ States = @('UNKNOWN/UNKNOWN', 'UNKNOWN/UNKNOWN', 'MERGEABLE/BLOCKED'); Exit = 0; Merges = $armed; Sleeps = 2; Because = 'UNKNOWN is read again until it is MERGEABLE' }
        @{ States = @('MERGEABLE/UNKNOWN', 'MERGEABLE/BLOCKED'); Exit = 0; Merges = $armed; Sleeps = 1; Because = 'An UNKNOWN merge state is read again too' }
        @{ States = @('UNKNOWN/UNKNOWN'); Exit = 1; Merges = @(); Sleeps = 12; Error = 'mergeable=UNKNOWN'; Because = 'UNKNOWN denies when the time is up' }
        @{ States = @('CONFLICTING/DIRTY', 'MERGEABLE/BLOCKED'); Exit = 1; Merges = @(); Sleeps = 0; Error = 'mergeable=CONFLICTING'; Because = 'A conflict denies at once' }
        @{ States = @('UNKNOWN/UNKNOWN', 'CONFLICTING/DIRTY', 'MERGEABLE/BLOCKED'); Exit = 1; Merges = @(); Sleeps = 1; Error = 'mergeable=CONFLICTING'; Because = 'A conflict found after UNKNOWN denies at once' }
        @{ Pr = 'MERGED'; States = @('UNKNOWN/UNKNOWN'); Exit = 1; Merges = @(); Sleeps = 0; Error = 'state=MERGED'; Because = 'A merged PR is not waited for' }
    )) {
        $merge.States = $case.States
        $state.Pr = $case.Pr ?? 'OPEN'
        $result = Invoke-Enable -MarkReady
        Assert-Equal @($result.Exit, $result.Ready, $result.Merges, $result.Sleeps) @($case.Exit, $ready, $case.Merges, $case.Sleeps) $case.Because
        if ($case.Error -and -not $result.Error.Contains($case.Error)) { throw "$($case.Because). Expected '$($case.Error)', got: $($result.Error)" }
    }
    $merge.States = @('MERGEABLE/BLOCKED')
    $state.Pr = 'OPEN'

    $rules = $withoutScreen
    $result = Invoke-Enable -MarkReady
    Assert-Equal @($result.Exit, $result.Ready, $result.Merges) @(1, $ready, @()) 'Without that rule the PR is marked ready but not armed'
    foreach ($text in @("waiting for 'Micro A1/B/A2 screen'", 'run: pwsh scripts/Enable-AutoMerge.ps1 -Pr 42 -Repo owner/repo')) {
        if (-not $result.Error.Contains($text)) { throw "The wait message must contain: $text. Got: $($result.Error)" }
    }

    $rollup = @($plan, $measured, $passed, $pendingCi)
    $result = Invoke-Enable
    Assert-Equal @($result.Exit, $result.Ready, $result.Merges) @(0, @(), $armed) 'The next call arms once the benchmarks passed'

    # Without the label the gate starts no job, so the promotion arms at once and waits for no selection.
    $state.Labels = $unlabeled
    $rollup = @($draftPlan[0], $pendingCi)
    $result = Invoke-Enable -MarkReady
    Assert-Equal @($result.Exit, $result.Ready, $result.Merges, $result.Sleeps) @(0, $ready, $armed, 0) 'An unlabeled PR is armed at promotion'
    Assert-Equal @($calls | Where-Object { $_ -like '*Select benchmark classes*' }).Count 0 'An unlabeled PR waits for no benchmark selection'
    $state.Labels = $labels
    $rollup = @($plan, $measured, $passed, $pendingCi)

    $rules = @()
    $rulesExit = 1
    $result = Invoke-Enable
    Assert-Equal @($result.Exit, $result.Merges) @(1, @()) 'Unreadable rules deny arming'
    if (-not $result.Error.Contains("could not read the rules of branch 'release/1.x'")) { throw "Name the unreadable rules. Got: $($result.Error)" }
}

# Workflow contracts the auto-merge gate relies on.
$disarm = Get-Content -Raw (Join-Path $workflows 'disarm-fork-auto-merge.yml')
Assert-Equal ([regex]::Match($disarm, '(?m)^run-name: (.+)$').Groups[1].Value.Trim()) '${{ github.event.workflow_run.display_title }}' 'Expose the same PR-specific writer title to the arming gate'
$ci = Get-Content -Raw (Join-Path $workflows 'ci.yml')
Assert-Equal ([regex]::Match($ci, '(?m)^name:\s*(.+)$').Groups[1].Value.Trim()) 'CI' 'ci.yml is the awaited CI workflow'
Assert-Equal ([regex]::Match((Get-Content -Raw (Join-Path $workflows 'dependency-review.yml')), '(?m)^name:\s*(.+)$').Groups[1].Value.Trim()) 'Dependency Review' 'dependency-review.yml is the awaited Dependency Review workflow'
Assert-Equal (@($AutoMergeAwaitedWorkflows.Keys) -join ',') 'CI,Performance gate,Dependency Review' 'Only workflows with one verdict check are awaited'
Assert-Equal (@($AutoMergeAwaitedWorkflows.Values) -join ',') 'CI Passed,Micro A1/B/A2 screen,Dependency Review' 'Each awaited workflow names its verdict check'
$perf = Get-Content -Raw (Join-Path $workflows 'performance-gate.yml')
Assert-Equal ([regex]::Match($perf, '(?m)^name:\s*(.+)$').Groups[1].Value.Trim()) 'Performance gate' 'performance-gate.yml is the awaited Performance gate workflow'
if ($perf -match '(?m)^    paths:') { throw 'The performance gate must report its verdict check on every labeled PR, so it takes no paths filter' }
$labeledOnly = "github.event.pull_request.draft == false && contains(github.event.pull_request.labels.*.name, 'performance') && (github.event.action != 'labeled' || github.event.label.name == 'performance')"
Assert-Equal ([regex]::Matches(($perf -replace '\s+', ' '), [regex]::Escape($labeledOnly)).Count) 2 'The concurrency group and the selection job start only for the performance label'
$screen = [regex]::Match($perf, '(?ms)^  gate:\r?\n(.*?)(?=^  \S|\z)').Groups[1].Value
if ($screen -notmatch "(?m)^    name: \$\{\{ needs\.plan\.result != 'cancelled' && 'Micro A1/B/A2 screen' \|\| 'Micro A1/B/A2 screen \(cancelled\)' \}\}\s*$") {
    throw 'The Micro A1/B/A2 screen name must be computed so a skipped draft run cannot report it'
}
$aggregator = [regex]::Match($ci, '(?ms)^  ci-passed:\r?\n(.*?)(?=^  \S|\z)').Groups[1].Value
if (-not $aggregator) { throw 'ci.yml has no ci-passed job' }
if ($aggregator -notmatch "(?m)^    name: \$\{\{ needs\.changes\.result == 'success' && 'CI Passed' \|\| 'CI Passed \(incomplete\)' \}\}\s*$") {
    throw 'The required CI Passed name must be computed so a skipped draft run cannot report it'
}
if ($aggregator -notmatch "(?m)^    if: always\(\) && \(github\.event_name != 'pull_request' \|\| github\.event\.pull_request\.draft == false\)\s*$") {
    throw 'ci-passed must skip draft PR events'
}
$jobsSection = [regex]::Match($ci, '(?ms)^jobs:\s*$(.*)').Groups[1].Value
$jobs = @([regex]::Matches($jobsSection, '(?m)^  ([A-Za-z0-9_-]+):\s*$') | ForEach-Object { $_.Groups[1].Value } | Where-Object { $_ -ne 'ci-passed' })
$needs = @(([regex]::Match($aggregator, '(?m)^    needs: \[(.*)\]').Groups[1].Value -split ',') | ForEach-Object { $_.Trim() })
$missing = @($jobs | Where-Object { $needs -notcontains $_ })
Assert-Equal $missing @() 'ci-passed must need every ci.yml job, or the required check misses its failure'

# An armed synchronize must run exactly the job its token can support. Pin the full
# routing conditions, including the title that wakes the default-branch fork handler.
$armedPush = "github.event_name == 'pull_request' && github.event.action == 'synchronize' && github.event.pull_request.auto_merge != null"
$sameRepo = 'github.event.pull_request.head.repo.id == github.event.repository.id'
$fork = 'github.event.pull_request.head.repo.id != github.event.repository.id'
foreach ($case in @(
    @{ Job = 'disarm-auto-merge'; Guard = "$armedPush && github.actor != 'dependabot[bot]' && $sameRepo" }
    @{ Job = 'verify-fork-auto-merge'; Guard = "$armedPush && $fork" }
)) {
    $block = [regex]::Match($ci, "(?ms)^  $($case.Job):\r?\n(.*?)(?=^  \S|\z)").Groups[1].Value
    $guard = [regex]::Match($block, '(?m)^    if: >-\r?\n((?:      [^\r\n]+\r?\n)+)').Groups[1].Value.Trim() -replace '\s+', ' '
    Assert-Equal $guard $case.Guard "Armed-push routing for $($case.Job)"
    if ($case.Job -eq 'verify-fork-auto-merge' -and ($block -match ': write' -or $block -notmatch 'fork_auto_merge.py verify')) {
        throw 'The fork CI job must verify disarming with read-only permissions'
    }
}
$title = [regex]::Match($ci, '(?ms)^run-name: >-\r?\n(.*?)(?=^\S)').Groups[1].Value -replace '\s+', ' '
if (-not $title.Contains("github.event.action == 'synchronize' && github.event.pull_request.auto_merge != null && $fork && format('Disarm fork PR #{0}', github.event.pull_request.number)")) {
    throw 'An armed push to a fork must signal the trusted disarm workflow'
}

Write-Host 'Assert-PrGreen check gate tests passed.'
