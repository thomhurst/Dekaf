#!/usr/bin/env pwsh
# Exercises the loop driver's PR survey and deferral fingerprints without GitHub, Redis or an agent.
$ErrorActionPreference = 'Stop'

$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'Start-IssuePrLoop.ps1'), [ref]$null, [ref]$parseErrors)
if ($parseErrors.Count) { throw ($parseErrors -join "`n") }
foreach ($definition in $ast.EndBlock.Statements) {
    if ($definition -is [Management.Automation.Language.FunctionDefinitionAst]) {
        . ([scriptblock]::Create($definition.Extent.Text))
    }
}

function Assert-Equal($Actual, $Expected, [string]$Message) {
    $actualJson = ConvertTo-Json -InputObject $Actual -Compress -Depth 10
    $expectedJson = ConvertTo-Json -InputObject $Expected -Compress -Depth 10
    if ($actualJson -ne $expectedJson) { throw "$Message. Expected $expectedJson, got $actualJson." }
}

# The survey's issue sources are stubbed; the open-PR limit test supplies issues.
function Get-MainCandidate { }
function Get-OpenIssues { }
function Get-StrandedBranches { @{} }
function Get-IssuePriority { 0 }
$script:activity = @{}
function Get-PrActivity { $script:activity }
function gh { $global:LASTEXITCODE = 0; ConvertTo-Json -InputObject $script:prs -Depth 20 }

$repoSlug = 'test/repo'
$prFields = ''
$excludedPrLabels = @('needs-human', 'on-hold')
$loopMarker = '<!-- issue-pr-loop -->'
$MaxOpenPrs = 8
$surveyStats = [ordered]@{}
$script:promoted = [Collections.Generic.HashSet[int]]::new()

$draft = [pscustomobject]@{
    number = 1; state = 'OPEN'; title = 'Draft awaiting review'; isDraft = $true
    headRefOid = 'head-sha'; mergeable = 'MERGEABLE'; mergeStateStatus = 'DRAFT'
    author = @{ login = 'author' }; labels = @(); reviews = @(); comments = @()
    statusCheckRollup = @(@{ name = 'claude-review'; status = 'COMPLETED'; conclusion = 'SUCCESS' })
}
$ready = $draft.PSObject.Copy()
$ready.number = 2
$ready.isDraft = $false
$ready.mergeStateStatus = 'CLEAN'
$script:prs = @($draft, $ready)

Reset-SurveyStats
$candidates = @(Get-Candidates)
Assert-Equal @($candidates.Number | Sort-Object) @(1, 2) 'Draft and ready PRs must both enter the queue'
Assert-Equal $surveyStats['pr-draft'] 1 'The draft count must describe open drafts'
Assert-Equal ($candidates | Where-Object Number -eq 1).Light $false 'A draft needs review processing, not a light merge unit'
Assert-Equal ($candidates | Where-Object Number -eq 2).Light $true 'A clean ready PR stays a light merge candidate'

$draft.statusCheckRollup = @(@{ name = 'claude-review'; status = 'IN_PROGRESS' })
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(2) 'A draft waiting only for checks must yield to other work'
$draft.mergeable = 'CONFLICTING'
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number | Sort-Object) @(1, 2) 'A conflicting draft stays actionable while checks run'
$draft.mergeable = 'MERGEABLE'
foreach ($label in $excludedPrLabels) {
    $draft.labels = @(@{ name = $label })
    $draft.statusCheckRollup = @()
    Reset-SurveyStats
    Assert-Equal @((Get-Candidates).Number) @(2) "A draft labelled $label must stay parked"
}
$draft.labels = @()

# Review feedback without a disposition is actionable while checks still run.
$draft.statusCheckRollup = @(@{ name = 'claude-review'; status = 'IN_PROGRESS' })
$script:activity = @{ 1 = [pscustomobject]@{ HeadCommittedAt = '2026-10-28T10:00:00Z'; UnresolvedThreads = 1 } }
Reset-SurveyStats
$feedbackCandidate = @(Get-Candidates) | Where-Object Number -eq 1
Assert-Equal $feedbackCandidate.Rank 2 'An unresolved review thread must make a pending PR actionable'
Assert-Equal ($feedbackCandidate.Hint -like '*review feedback*') $true 'A pending PR with feedback must say why it was chosen'
$script:activity[1].UnresolvedThreads = 0
$draft.reviews = @(@{ author = @{ login = 'reviewer' }; state = 'CHANGES_REQUESTED'; submittedAt = '2026-10-28T11:00:00Z' })
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number | Sort-Object) @(1, 2) 'A changes-requested review after the last push is feedback'
$draft.reviews += @{ author = @{ login = 'author' }; state = 'COMMENTED'; submittedAt = '2026-10-28T11:30:00Z' }
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(2) 'Feedback the loop already answered must not wake a pending PR'
$draft.reviews = @(@{ author = @{ login = 'reviewer' }; state = 'CHANGES_REQUESTED'; submittedAt = '2026-10-28T11:00:00Z' })
$draft.comments = @([pscustomobject]@{ id = 'answer'; body = '<!-- issue-pr-loop --> Disposition'; createdAt = '2026-10-28T11:30:00Z'; reactionGroups = @() })
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(2) 'A loop comment after the review must count as its disposition'
$draft.comments = @()
$draft.reviews = @(@{ author = @{ login = 'reviewer' }; state = 'CHANGES_REQUESTED'; submittedAt = '2026-10-28T09:00:00Z' })
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(2) 'Feedback older than the last push must not wake a pending PR'
$draft.reviews = @(@{ author = @{ login = 'reviewer' }; state = 'COMMENTED'; submittedAt = '2026-10-28T11:00:00Z' })
$draft.comments = @([pscustomobject]@{ id = 'review'; body = 'Review: no blocking issues found.'; createdAt = '2026-10-28T11:00:00Z'; reactionGroups = @() })
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(2) 'Comments and comment-only reviews without open threads must not wake a pending PR'
$script:activity[2] = [pscustomobject]@{ HeadCommittedAt = '2026-10-28T10:00:00Z'; UnresolvedThreads = 2 }
Reset-SurveyStats
Assert-Equal (@(Get-Candidates) | Where-Object Number -eq 2).Light $false 'A green PR with open threads needs full effort, not the merge gate'
$script:activity = @{}
$draft.comments = @()
$draft.reviews = @()
$draft.statusCheckRollup = @()

$before = Get-PrFingerprint $draft
$draft.isDraft = $false
Assert-Equal ((Get-PrFingerprint $draft) -ne $before) $true 'Marking a PR ready must invalidate a deferral'
$draft.isDraft = $true

$request = [pscustomobject]@{
    id = 'request'; createdAt = '2026-10-28T12:00:00Z'
    body = "<!-- issue-pr-loop -->`n<!-- codex-review:head-sha -->`n@codex review"
    reactionGroups = @()
}
$draft.comments = @($request)
$before = Get-PrFingerprint $draft
$request.reactionGroups = @(@{ content = 'THUMBS_UP'; users = @{ totalCount = 1 } })
Assert-Equal ((Get-PrFingerprint $draft) -ne $before) $true 'A Codex reaction on the current-head request must wake a waiting draft'

$before = Get-PrFingerprint $draft
$draft.comments += [pscustomobject]@{ id = 'reply'; body = '<!-- issue-pr-loop --> Disposition'; createdAt = '2026-10-28T13:00:00Z'; reactionGroups = @() }
Assert-Equal (Get-PrFingerprint $draft) $before 'An ordinary loop comment must not invalidate a deferral'

$draft.headRefOid = 'new-head'
$before = Get-PrFingerprint $draft
$request.reactionGroups = @(@{ content = 'EYES'; users = @{ totalCount = 1 } })
Assert-Equal (Get-PrFingerprint $draft) $before 'A reaction on an older head''s request must not wake the new head'

Assert-Equal @(Get-ReasonReferences 'Blocked on #12 and #4019; CI run #6494214847 failed, see #12' 4019) @(12) 'Deferral references must skip the item itself and ids too long for issue numbers'

# At the open-PR limit, existing PRs and claims still run but no new issue starts.
function New-TestIssue([int]$Number, [string[]]$Labels) {
    [pscustomobject]@{
        number = $Number; title = "Issue $Number"; lastEditedAt = $null; author = @{ login = 'author'; __typename = 'User' }
        labels = @{ nodes = @($Labels | ForEach-Object { @{ name = $_ } }) }; assignees = @{ nodes = @() }
        comments = @{ totalCount = 0; nodes = @() }; subIssuesSummary = @{ total = 0; completed = 0 }; subIssues = @{ nodes = @() }
        issueDependenciesSummary = @{ blockedBy = 0; blocking = 0 }; closedByPullRequestsReferences = @{ nodes = @() }
    }
}
$parkedLabels = @('needs-human', 'on-hold')
$excludedIssueLabels = @('wontfix', 'duplicate', 'question', 'needs-human', 'on-hold')
$script:issues = @((New-TestIssue 10 @()), (New-TestIssue 11 @()), (New-TestIssue 12 @('in-progress')))
function Get-OpenIssues { $script:issues }
$MaxOpenPrs = 2
$parked = $draft.PSObject.Copy(); $parked.number = 3; $parked.labels = @(@{ name = 'on-hold' })
$script:prs = @($draft, $parked)
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(1, 10, 11, 12) 'Parked PRs must not count toward the open-PR limit'
$script:prs = @($draft, $ready)
Reset-SurveyStats
Assert-Equal @((Get-Candidates).Number) @(2, 1, 12) 'At the open-PR limit only existing work may be queued'
Assert-Equal $surveyStats['issue-wip'] 2 'Issues held by the open-PR limit must be counted'
$MaxOpenPrs = 0
Reset-SurveyStats
Assert-Equal @(Get-Candidates).Count 5 'A zero open-PR limit must not hold issues'

# Exercise a PR that changes between the list query and the Redis claim.
$loopMarker = '<!-- issue-pr-loop -->'
$surveyStats = @{}
$runCompleted = @{}
$script:promoted = [Collections.Generic.HashSet[int]]::new()
$script:lockCalls = @()
$script:item = New-Candidate 'pr' 7 2 'open' $false ''
function Get-Candidates { $script:item }
function Get-Deferrals { @{} }
function Get-ReferenceStates { @{} }
function Get-CurrentFingerprint { $script:fresh }
function Get-DeferralNote {}
function Invoke-Locks($Arguments) {
    $script:lockCalls += $Arguments[0]
    @{ ExitCode = 0; Output = '' }
}
$script:fresh = 'merged'
if ($null -ne (Select-Item) -or ($script:lockCalls -join ',') -ne 'acquire,release') {
    throw 'A PR changed under its claim. Release it before dispatch.'
}
$script:fresh = 'open'
if ((Select-Item).Number -ne 7) { throw 'An unchanged PR must still dispatch.' }

$pr = [pscustomobject]@{
    number = 7; state = 'OPEN'; headRefOid = 'head'; mergeable = 'MERGEABLE'
    mergeStateStatus = 'CLEAN'; autoMergeRequest = $null; isDraft = $false
    author = @{ login = 'author' }; statusCheckRollup = @(); labels = @(); comments = @(); reviews = @()
}
$open = Get-PrFingerprint $pr
$pr.state = 'MERGED'
if ($open -eq (Get-PrFingerprint $pr)) { throw 'Closing the PR must invalidate its assignment.' }
$pr.state = 'OPEN'
$pr.autoMergeRequest = @{ enabledAt = '2026-10-01' }
if ($open -eq (Get-PrFingerprint $pr)) { throw 'Arming auto-merge must invalidate its assignment.' }

$pr.statusCheckRollup = @([pscustomobject]@{ name = 'ci'; status = 'IN_PROGRESS' })
$review = Get-PrFingerprint $pr -ReviewWait
$pr.statusCheckRollup = @([pscustomobject]@{ name = 'ci'; conclusion = 'SUCCESS' })
if ($review -ne (Get-PrFingerprint $pr -ReviewWait)) { throw 'Passing checks must not wake a review wait.' }
$pr.statusCheckRollup[0].conclusion = 'FAILURE'
if ($review -eq (Get-PrFingerprint $pr -ReviewWait)) { throw 'A failed check must wake a review wait.' }

$ParkedAuditHours = 24
$AuditDays = 90
$script:records = @{}
function Invoke-Locks($Arguments) {
    $script:records[$Arguments[2]] = $Arguments
    @{ ExitCode = 0; Output = '' }
}
$entries = @(foreach ($id in 1..3) {
    [pscustomobject]@{ Number = $id; LockName = "audit-$id"; Fingerprint = 'same'; Count = 3; Order = [int]($id -eq 3) }
})
Save-TriageAudits $entries 'triaged: no changes; skipped #2'
if ($script:records['audit-1'][-1] -ne 8 * 86400) { throw 'The weekly parked audit needs a day of retention beyond its due date.' }
if ((Split-Deferral $script:records['audit-2'][4]).Count -ne 3) { throw 'Peer contention cannot count as a completed audit.' }
if ($script:records['audit-3'][-1] -ne 91 * 86400) { throw 'A 90-day audit needs 91 days of retention.' }

$summary = [pscustomobject]@{ id = 'summary'; body = 'Review pending'; createdAt = '2026-12-01T00:00:00Z' }
$pr.comments = @($summary)
$script:item | Add-Member ReviewFingerprint (Get-PrFingerprint $pr -ReviewWait) -Force
$deferrals = @{ 'pr-7' = "$($script:item.ReviewFingerprint)|wait=review" }
if (-not (Test-Deferred $script:item $deferrals @{})) { throw 'The unchanged review wait must remain deferred.' }
$summary.body = 'Review complete'
$script:item.ReviewFingerprint = Get-PrFingerprint $pr -ReviewWait
if (Test-Deferred $script:item $deferrals @{}) { throw 'An edited reviewer verdict must wake the waiting PR.' }

# Changed evidence and expiry each independently make a parked audit eligible.
$pr.labels = @(@{ name = 'on-hold' })
$script:lastIssues = @()
$script:lastPrs = @($pr)
$parkedLabels = @('on-hold')
$TriageBatch = 1
$script:savedAudit = Get-PrFingerprint $pr -ReviewWait
$script:auditUntil = [DateTimeOffset]::UtcNow.AddDays(1).ToUnixTimeSeconds()
function Get-Deferrals { @{ 'audit-7' = "$($script:savedAudit)|until=$script:auditUntil|n=3" } }
function Get-QueueableCount { 0 }
function Invoke-Locks { @{ ExitCode = 0; Output = '' } }
if (Get-TriageItem) { throw 'An unchanged audit before expiry should stay parked.' }
$script:auditUntil = 1
if ((Get-TriageItem).Items[0].Count -ne 3) { throw 'An expired audit must retain its backoff count.' }
$script:auditUntil = [DateTimeOffset]::UtcNow.AddDays(1).ToUnixTimeSeconds()
$pr.headRefOid = 'revised'
$changed = Get-TriageItem
if ($null -eq $changed -or $changed.Items[0].Count -ne 0) { throw 'Changed evidence must restart the audit interval immediately.' }

$stopFile = New-TemporaryFile
try {
    $requestTime = $stopFile.LastWriteTimeUtc
    if (-not (Test-StopRequested $stopFile $requestTime.AddMinutes(-1))) { throw 'An active worker missed the stop request.' }
    if (Test-StopRequested $stopFile $requestTime.AddMinutes(1)) { throw 'A new worker consumed an old stop request.' }
}
finally { Remove-Item -LiteralPath $stopFile }

if (((Get-ReasonReferences 'blocked by #12; run #45983690868' 7) -join ',') -ne '12') {
    throw 'Workflow run IDs must not become issue references.'
}

Write-Host 'Issue/PR loop survey and fingerprint tests passed.'
