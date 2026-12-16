#!/usr/bin/env pwsh
# Offline GitHub fixture. Exercise pagination and invalidate a stale disposition.
$ErrorActionPreference = 'Stop'
$reader = Join-Path $PSScriptRoot 'Read-PrFeedback.ps1'
$body = 'initial'
$broken = $false
function gh {
    $global:LASTEXITCODE = 0
    switch ("$($args[0]) $($args[1])") {
        'api graphql' {
            if ('--paginate' -notin $args -or '--slurp' -notin $args) { throw 'missing pagination' }
            $pages = foreach ($more in $true,$false) {
                $node = @{ id="thread-$more"; isResolved=(-not $unresolved) }
                @{data=@{repository=@{pullRequest=@{reviewThreads=@{nodes=@($node);pageInfo=@{hasNextPage=$more}}}}}}
            }
            ConvertTo-Json -InputObject $pages -Depth 10 -Compress
        }
        'pr view' {
            $sha = 'a' * 40
            @{headRefOid=$sha;isDraft=$true;state='OPEN';baseRefName='main';mergeable='MERGEABLE'} | ConvertTo-Json -Compress
        }
        default {
            if ($args[0] -ne 'api' -or '--paginate' -notin $args) { throw "Unexpected gh call $args" }
            if ($args[1] -like '*/reviews' -and $source) { $source | ConvertTo-Json -Compress }
            if ($args[1] -like '*/issues/*') {
                if ($broken) { $global:LASTEXITCODE = 1; return }
                @{id=1;body=$body} | ConvertTo-Json -Compress
                if ($reply) { $reply | ConvertTo-Json -Compress }
                if ($later) { @{id=3;body="new finding"} | ConvertTo-Json -Compress }
            }
        }
    }
}
function Inspect-Feedback { & $reader -Pr 7 -Repo fixture/repo -PassThru }
$first = Inspect-Feedback
if ($first.Threads.Count -ne 2 -or $first.Snapshot -cne (Inspect-Feedback).Snapshot) { throw 'unstable or incomplete read' }
$body = 'edited'
$current = Inspect-Feedback
if ($first.Snapshot -ceq $current.Snapshot) { throw 'missed edit' }
$broken = $true
try { Inspect-Feedback; throw 'accepted partial feedback' }
catch { if ($_.Exception.Message -notlike 'Cannot read issues/*') { throw } }
Write-Host 'PR feedback tests passed'

. (Join-Path $PSScriptRoot 'AssertPrGreenReviewHeuristics.ps1')
$head = 'a' * 40
$review = @{
    author = @{login='coderabbitai'}
    state = 'COMMENTED'
    body = '#### Architecture Findings'
    submittedAt = '2026-07-06T01:00:00Z'
}
$check = @{name='CodeRabbit';status='COMPLETED';conclusion='NEUTRAL';completedAt='2026-07-06T02:00:00Z'}
$source = @{
    id=6380111034; author='coderabbitai[bot]'; state=$review.state
    body=$review.body; submitted_at=$review.submittedAt; commit_id=('b' * 40)
}
$reply = $null
$body = 'initial'
$broken = $false

function Assert-Disposition([bool]$Expected, [string]$Case) {
    $actual = Test-CodeRabbitDisposition -Review $review -Checks @($check) -Head $head -Repository fixture/repo -Pr 7
    if ($actual -ne $Expected) { throw "Disposition '$Case' expected $Expected, got $actual" }
}

$snapshot = (Inspect-Feedback).Snapshot
Assert-Disposition $false 'missing reply'
$marker = "<!-- issue-pr-loop -->`n<!-- review-disposition: 6380111034 $head $snapshot -->"
$reply = @{id=2;author='fixture';body="$marker`nFixed the partition restart in 09455fc22.";created_at='2026-07-06T03:00:00Z'}
Assert-Disposition $true 'owner disposition after neutral check'
if ((Inspect-Feedback).Snapshot -ceq $snapshot) { throw 'reply missing from full snapshot' }
$later = $true
Assert-Disposition $false 'new comment'
$later = $false
$body = 'new feedback'
Assert-Disposition $false 'edited feedback'
$body = 'initial'
foreach ($case in @(
    @($reply,'author','outsider'), @($reply,'body',$marker), @($reply,'body',"$marker`n  "),
    @($reply,'body',$reply.body.Replace('6380111034','6380111035')),
    @($reply,'body',$reply.body.Replace($head,('c' * 40))),
    @($reply,'created_at',$review.submittedAt), @($review,'state','CHANGES_REQUESTED'),
    @($review,'body','another finding'), @($review,'author',@{login='alice'}),
    @($check,'status','IN_PROGRESS'), @($check,'conclusion','FAILURE'),
    @($check,'completedAt',$review.submittedAt), @($check,'name','other')
)) {
    $target,$key,$value = $case
    $original = $target[$key]
    $target[$key] = $value
    Assert-Disposition $false "$key changed"
    $target[$key] = $original
}
function Assert-RejectedWithFreshSnapshot($Case) {
    $saved = $reply
    $reply = $null
    $fresh = (Inspect-Feedback).Snapshot
    $reply = $saved
    $reply.body = "$marker`nFixed.".Replace($snapshot,$fresh)
    Assert-Disposition $false $Case
}
$unresolved = $true
Assert-RejectedWithFreshSnapshot 'unresolved thread'
$unresolved = $false
$source.commit_id = $head
Assert-RejectedWithFreshSnapshot 'current head review'
Write-Host 'CodeRabbit disposition tests passed'
