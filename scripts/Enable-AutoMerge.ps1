#!/usr/bin/env pwsh
# Enable-AutoMerge.ps1
# Arms GitHub native auto-merge (squash) for PR #<N>, pinned to the reviewed head.
#
#   0. with -MarkReady, refuses while a check the gate does not await (a review app, for
#      example) is pending on the draft, promotes the approved draft (`gh pr ready`), undoes
#      the promotion if the head moved, and, on a PR with the `performance` label, waits for
#      the ready run's performance-gate selection to register
#   1. captures the head, then runs  Assert-PrGreen.ps1 -ForAutoMerge  (ready, no failed
#      check, nothing pending except the CI, Performance gate and Dependency Review workflows
#      whose verdict check the base branch requires, a Claude review of this head, no
#      unresolved threads) and stops on any denial
#   2. arms  gh pr merge --auto --squash --match-head-commit <head>
#
# GitHub then merges once the checks that the base branch's rules require pass on that head, and
# waits for nothing else. The gate reads those rules on every call. A PR without the `performance`
# label is not benchmarked, so -MarkReady arms it right away. On a labeled PR, while the rules do not
# require `Micro A1/B/A2 screen`, -MarkReady marks the PR ready, which starts the benchmarks, and
# exits 1 without arming; run the script again without -MarkReady once that check passes. Draft runs never report the `CI Passed` or
# `Micro A1/B/A2 screen` names, so arming waits for the ready runs. CI enforces disarming on
# a later push (the default-branch disarm-fork-auto-merge.yml handles the write for forks),
# so each new head needs its own review cycle and a new call to this script.
#
# The caller must read and dispose of every review body, inline finding and issue comment,
# including both required reviewers' verdicts on this head, BEFORE running this; the gate
# cannot judge review content.
#
# Auto-merge leaves the PR's worktree in place; scripts/Remove-MergedWorktrees.ps1 removes it
# after the merge. Use scripts/Merge-Pr.ps1 instead to merge an already green PR immediately.
#
# Usage: pwsh scripts/Enable-AutoMerge.ps1 -Pr 1234 [-MarkReady] [-Repo owner/name]
# Exit:  0 = armed; 1 = not armed (reason printed to stderr).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$Pr,
    [switch]$MarkReady,
    [string]$Repo
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AssertPrGreenChecks.ps1')

function Fail([string]$reason) {
    [Console]::Error.WriteLine("NOT ARMED #${Pr} -- $reason")
    exit 1
}

$repoArgs = @()
if ($Repo) { $repoArgs = @('--repo', $Repo) }

if ($MarkReady) {
    $before = gh pr view $Pr @repoArgs --json isDraft,headRefOid,statusCheckRollup 2>$null | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or -not $before) { Fail "could not read PR state (exit $LASTEXITCODE)" }
    if ($before.isDraft) {
        # The gate would deny these after promotion and leave the PR ready but unarmed. Only
        # pending checks count: the ready run replaces a CI run cancelled by `converted_to_draft`.
        $pending = @(Select-CurrentCheck @($before.statusCheckRollup) | Where-Object { $PendingStates -contains (Get-CheckState $_) })
        $blocking = @(Get-CheckDenial -Checks $pending -ForAutoMerge)
        if ($blocking.Count -gt 0) { Fail "still a draft; checks to finish and read before promotion: $($blocking -join '; ')" }
        gh pr ready $Pr @repoArgs
        if ($LASTEXITCODE -ne 0) { Fail "gh pr ready failed (exit $LASTEXITCODE)" }
    }
    $after = gh pr view $Pr @repoArgs --json isDraft,headRefOid,labels 2>$null | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or -not $after -or $after.isDraft) { Fail 'PR is still a draft after gh pr ready' }
    if ($after.headRefOid -ne $before.headRefOid) {
        gh pr ready $Pr @repoArgs --undo
        Fail "head moved from $($before.headRefOid) to $($after.headRefOid) during promotion; restored the draft, review the new head"
    }
    # On a labeled PR the gate denies until the ready run's selection registers; that takes seconds.
    $selection = '[.statusCheckRollup[] | select(.workflowName == "Performance gate" and .name == "Select benchmark classes" and (.status != "COMPLETED" or .conclusion == "SUCCESS"))] | length'
    $deadline = [DateTimeOffset]::UtcNow.AddMinutes(3)
    while ((Test-PerformanceLabel @($after.labels)) -and [int](gh pr view $Pr @repoArgs --json statusCheckRollup --jq $selection 2>$null) -eq 0) {
        if ([DateTimeOffset]::UtcNow -ge $deadline) { Fail 'the performance gate did not start on the ready head within 3 minutes; re-run this script without -MarkReady once it does' }
        Start-Sleep -Seconds 10
    }
}

# Capture the head before the gate so a push racing the gate cannot be armed unreviewed:
# --match-head-commit makes GitHub refuse if the head moved since.
$head = gh pr view $Pr @repoArgs --json headRefOid --jq '.headRefOid' 2>$null
if ($LASTEXITCODE -ne 0 -or -not $head) { Fail "could not read PR head (exit $LASTEXITCODE)" }
$head = $head.Trim()

$gateArgs = @{ Pr = $Pr; ForAutoMerge = $true }
if ($Repo) { $gateArgs.Repo = $Repo }
& (Join-Path $PSScriptRoot 'Assert-PrGreen.ps1') @gateArgs
if ($LASTEXITCODE -ne 0) { Fail "$(if ($MarkReady) { 'the PR is ready for review, but the' } else { 'the' }) auto-merge gate denied (see above)" }

gh pr merge $Pr @repoArgs --auto --squash --match-head-commit $head
if ($LASTEXITCODE -ne 0) { Fail "gh pr merge --auto failed (exit $LASTEXITCODE)" }

# gh merges at once instead of arming when nothing required is left to wait for.
Write-Host "Armed auto-merge for #${Pr} at $head (already merged if its required checks had passed)."
exit 0
