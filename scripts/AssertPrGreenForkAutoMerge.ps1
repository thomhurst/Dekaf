# The disable mutation targets the PR and cannot be pinned to a particular auto-merge
# request. Observe the old request gone first, then drain writers that could have read
# it. A worker that starts later reads the live request and checks its enabledAt.
function Get-ForkArmDenial {
    param([int]$Pr, [string]$Repository, $Request)

    if ($null -ne $Request) {
        return "fork PR #$Pr already has an auto-merge request; wait for it to clear before re-arming"
    }

    # workflow_run runs on the default branch. Filtering by the fork head SHA here
    # would miss a writer that passed its live-head check just before a second push.
    $endpoint = "repos/$Repository/actions/workflows/disarm-fork-auto-merge.yml/runs?status=in_progress&per_page=100"
    $filter = ".workflow_runs[] | select(.display_title == `"Disarm fork PR #$Pr`") | .id"
    $writers = @(gh api --paginate $endpoint --jq $filter)
    if ($LASTEXITCODE -ne 0) {
        return "could not check running fork disarm workflows (exit $LASTEXITCODE)"
    }
    if ($writers.Count) {
        return "fork disarm run $($writers -join ', ') is still running; re-arm after it finishes"
    }
}
