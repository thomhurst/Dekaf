# The status checks that the rulesets of a branch require. GitHub's auto-merge waits for these and
# for nothing else. Throws when the rules cannot be read, so the caller can deny.
function Get-RequiredCheck {
    param([Parameter(Mandatory)][string]$Repository, [Parameter(Mandatory)][string]$Branch)

    $endpoint = "repos/$Repository/rules/branches/$([Uri]::EscapeDataString($Branch))?per_page=100"
    $filter = '.[] | select(.type == "required_status_checks") | .parameters.required_status_checks[].context'
    $contexts = @(gh api --paginate $endpoint --jq $filter 2>$null)
    if ($LASTEXITCODE -ne 0) { throw "could not read the rules of branch '$Branch' (exit $LASTEXITCODE)" }
    return $contexts
}
