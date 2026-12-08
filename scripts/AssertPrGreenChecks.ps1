#!/usr/bin/env pwsh
# Check evaluation for Assert-PrGreen.ps1, kept free of `gh` calls so it can be unit tested
# (scripts/Test-AssertPrGreenChecks.ps1).

# Workflows whose every job feeds one verdict check, and that check's name (`CI Passed` aggregates
# all of ci.yml; `Micro A1/B/A2 screen` aggregates the performance gate; `Dependency Review` is its
# own workflow). GitHub's auto-merge waits only for the checks the base branch requires, so a
# workflow here may still be pending when auto-merge is armed only while its verdict is required:
# Get-CheckDenial lets all of them be pending, and Get-UnrequiredCheckDenial then denies the ones
# that GitHub would not wait for. Test-AssertPrGreenChecks.ps1 pins both aggregators' coverage.
$AutoMergeAwaitedWorkflows = [ordered]@{
    'CI'                = 'CI Passed'
    'Performance gate'  = 'Micro A1/B/A2 screen'
    'Dependency Review' = 'Dependency Review'
}

$PassingConclusions = @('SUCCESS', 'SKIPPED', 'NEUTRAL')
$PendingStates = @('EXPECTED', 'REQUESTED', 'WAITING', 'QUEUED', 'PENDING', 'IN_PROGRESS')

function Test-IsCheckRun($Check) {
    ([string]$Check.__typename -eq 'CheckRun') -or ($null -ne $Check.status)
}

function Get-CheckLabel($Check) {
    if ($Check.PSObject.Properties['name'] -and $Check.name) { return [string]$Check.name }
    return [string]$Check.context
}

# A check that has not started yet is the newest.
function Get-CheckStart($Check) {
    # ConvertFrom-Json already turns ISO timestamps into DateTime values.
    $value = if ($Check.PSObject.Properties['startedAt']) { $Check.startedAt } else { $null }
    $started = if ($value -is [DateTime]) { [DateTimeOffset]::new($value.ToUniversalTime()) }
    elseif ($value) { [DateTimeOffset]::Parse([string]$value, [Globalization.CultureInfo]::InvariantCulture).ToUniversalTime() }
    else { [DateTimeOffset]::MaxValue }
    if ($started.Year -le 1) { return [DateTimeOffset]::MaxValue }
    return $started
}

# The rollup keeps every execution of a check on the head: a draft run's skipped jobs, a run
# cancelled by `converted_to_draft` or a newer event, and the run that replaced it. Keep the most
# recently started execution per workflow and check name, as GitHub does for required checks.
function Select-CurrentCheck {
    [CmdletBinding()]
    param([AllowNull()][object[]]$Checks)

    $latest = [ordered]@{}
    $statuses = [Collections.Generic.List[object]]::new()
    foreach ($check in @($Checks | Where-Object { $null -ne $_ })) {
        if (-not (Test-IsCheckRun $check)) { $statuses.Add($check); continue }
        $key = '{0}|{1}' -f $check.workflowName, $check.name
        $started = Get-CheckStart $check
        if (-not $latest.Contains($key) -or $started -ge $latest[$key].Started) {
            $latest[$key] = @{ Started = $started; Check = $check }
        }
    }
    return @(@($latest.Values | ForEach-Object { $_.Check }) + $statuses)
}

function Get-CheckState($Check) {
    if (Test-IsCheckRun $Check) {
        if ([string]$Check.status -ne 'COMPLETED') { return [string]$Check.status }
        return [string]$Check.conclusion
    }
    return [string]$Check.state
}

# Returns one denial per check that blocks a merge (or, with -ForAutoMerge, arming).
function Get-CheckDenial {
    [CmdletBinding()]
    param(
        [AllowNull()][object[]]$Checks,
        [switch]$ForAutoMerge
    )

    foreach ($check in @($Checks)) {
        $label = Get-CheckLabel $check
        $state = Get-CheckState $check
        if ([string]::IsNullOrWhiteSpace($label) -or [string]::IsNullOrWhiteSpace($state)) {
            "unrecognized check entry: $($check | ConvertTo-Json -Compress)"
            continue
        }
        $passing = if (Test-IsCheckRun $check) { $PassingConclusions -contains $state } else { $state -eq 'SUCCESS' }
        if ($passing) { continue }
        if ($ForAutoMerge -and $PendingStates -contains $state -and
            $AutoMergeAwaitedWorkflows.Contains([string]$check.workflowName)) {
            continue
        }
        "${label}: state=$state"
    }
}

# Returns one denial per awaited workflow whose verdict check the base branch does not require and
# that has not passed on this head. GitHub creates an aggregator's check only after the jobs it needs
# finish, so a missing verdict is not a pass, and neither is one older than another job of its
# workflow: that job belongs to a newer run whose verdict does not exist yet. The performance gate
# starts no job on a PR without the `performance` label, so it is awaited only once a job ran;
# Get-PerformanceGateDenial denies a labeled head that was not measured.
function Get-UnrequiredCheckDenial {
    [CmdletBinding()]
    param([AllowNull()][object[]]$Checks, [AllowNull()][string[]]$RequiredChecks)

    foreach ($workflow in $AutoMergeAwaitedWorkflows.Keys) {
        $name = $AutoMergeAwaitedWorkflows[$workflow]
        if ($RequiredChecks -ccontains $name) { continue }
        $jobs = @($Checks | Where-Object { [string]$_.workflowName -eq $workflow -and (Get-CheckState $_) -ne 'SKIPPED' })
        if ($workflow -eq 'Performance gate' -and $jobs.Count -eq 0) { continue }
        $verdict = $jobs | Where-Object { (Get-CheckLabel $_) -ceq $name } | Select-Object -Last 1
        if ($verdict -and (Get-CheckState $verdict) -eq 'SUCCESS') {
            $start = Get-CheckStart $verdict
            $newer = @($jobs | Where-Object { $PendingStates -contains (Get-CheckState $_) -or (Get-CheckStart $_) -gt $start })
            if ($newer.Count -eq 0) { continue }
        }
        "'$name' (workflow '$workflow')"
    }
}

# The performance gate measures only PRs that carry this label.
function Test-PerformanceLabel([AllowNull()][object[]]$Labels) {
    @($Labels | Where-Object { $null -ne $_ } | ForEach-Object { [string]$_.name }) -contains 'performance'
}

# A labeled head must be measured: only a run that selected benchmark classes on it did so. With
# -ForAutoMerge that selection may still be queued: Get-UnrequiredCheckDenial waits for the verdict.
function Get-PerformanceGateDenial {
    [CmdletBinding()]
    param([AllowNull()][object[]]$Checks, [AllowNull()][object[]]$Labels, [switch]$ForAutoMerge)

    if (-not (Test-PerformanceLabel $Labels)) { return }
    $plan = @($Checks | Where-Object { [string]$_.workflowName -eq 'Performance gate' -and (Get-CheckLabel $_) -eq 'Select benchmark classes' })
    $state = if ($plan.Count) { Get-CheckState $plan[-1] } else { '' }
    if ($state -eq 'SUCCESS' -or ($ForAutoMerge -and $PendingStates -contains $state)) { return }
    "'Performance gate' has not measured this head, and the PR carries the performance label (remove and re-add the label to measure it)"
}

# The Claude review workflow posts one issue comment per run that starts with
# `<!-- REVIEW_RUN: <run>/<attempt>; HEAD: <sha> -->`.
function Test-ClaudeReviewForHead {
    [CmdletBinding()]
    param([AllowNull()][object[]]$Comments, [Parameter(Mandatory)][string]$Head)

    $marker = "; HEAD: $Head -->"
    foreach ($comment in @($Comments | Where-Object { $null -ne $_ })) {
        $first = (([string]$comment.body) -split "`n", 2)[0].Trim()
        if ([string]$comment.user.login -eq 'github-actions[bot]' -and
            $first.StartsWith('<!-- REVIEW_RUN: ') -and $first.EndsWith($marker)) {
            return $true
        }
    }
    return $false
}
