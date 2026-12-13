#!/usr/bin/env pwsh
# Local checkout lifecycle. Keep branches; retain detached commits before removal.
# Called while AgentLocks still owns the lock, before another worker can acquire it.
function Remove-ReleasedWorktree {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Worktree,
        [Parameter(Mandatory)][string]$LockName
    )

    if (-not (Test-Path -LiteralPath $Worktree)) { return }
    . (Join-Path $PSScriptRoot 'WorktreeCleanup.ps1')
    # Git reports paths with symbolic links resolved; compare in that form.
    $target = Get-WorktreePhysicalPath -Path $Worktree
    $common = git rev-parse --path-format=absolute --git-common-dir 2>$null
    if ($LASTEXITCODE -ne 0) { throw 'Cannot identify the calling repository.' }
    $targetCommon = git -C $target rev-parse --path-format=absolute --git-common-dir 2>$null
    if ($LASTEXITCODE -ne 0 -or -not (Test-SameWorktreePath -Left $targetCommon -Right $common)) {
        throw "Worktree belongs to another repository: $target"
    }
    $top = git -C $target rev-parse --show-toplevel 2>$null
    if ($LASTEXITCODE -ne 0 -or -not (Test-SameWorktreePath -Left $top -Right $target)) {
        throw "Not a worktree root: $target"
    }
    $gitDirectory = git -C $target rev-parse --absolute-git-dir 2>$null
    if ($LASTEXITCODE -ne 0 -or (Test-SameWorktreePath -Left $gitDirectory -Right $common) -or
        (Test-Path -LiteralPath (Join-Path $gitDirectory 'locked'))) {
        Write-Host "Preserving main or Git-locked worktree: $target"
        return
    }
    $marker = git -C $target config --worktree --get agent.lockName 2>$null
    $markerOwner = git -C $target config --worktree --get agent.lockWorktree 2>$null
    # A marker copied in by `git worktree add` names another checkout's path.
    if ($marker -cne $LockName -or -not $markerOwner -or
        -not (Test-SameWorktreePath -Left $markerOwner.Trim() -Right $target)) {
        Write-Host "Preserving worktree without a matching lock marker: $target"
        return
    }
    $entries = @(git worktree list --porcelain)
    if ($LASTEXITCODE -ne 0) { throw 'Cannot list registered worktrees.' }
    $paths = @($entries | Where-Object { $_.StartsWith('worktree ') } |
        ForEach-Object { Get-WorktreePhysicalPath -Path $_.Substring(9) })
    if (@($paths | Where-Object { Test-SameWorktreePath -Left $_ -Right $target }).Count -eq 0) {
        throw "Unregistered worktree: $target"
    }
    $repo = $paths[0]
    $relative = [IO.Path]::GetRelativePath($repo, $target)
    if ($relative -eq '.' -or (-not [IO.Path]::IsPathRooted($relative) -and
        $relative -ne '..' -and -not $relative.StartsWith("..$([IO.Path]::DirectorySeparatorChar)"))) {
        Write-Host "Preserving main or harness-managed worktree: $target"
        return
    }

    $status = @(git -C $target status --porcelain=v1 --untracked-files=all --ignored=matching 2>$null)
    if ($LASTEXITCODE -ne 0) { throw "Cannot inspect worktree: $target" }
    $work = @(Get-WorktreeUncommittedWork -Status $status)
    if ($work.Count -gt 0) {
        Write-Host "Preserving dirty worktree: $target ($($work[0]))"
        return
    }
    Save-DetachedWorktreeHead -Repo $repo -Worktree $target
    # Move this child shell out of the directory before deleting it on Windows. A parent
    # shell started inside the worktree still blocks deletion; the sweep retries it.
    Set-Location -LiteralPath $repo
    [Environment]::CurrentDirectory = $repo
    $pending = Register-PendingWorktreeRemoval -Repo $repo -Worktree $target -LockNames @($LockName)
    if (-not (Remove-WorktreeDirectoryLinks -Worktree $target)) {
        Write-Host "Preserving released worktree with directory links that could not be detached: $target"
        return
    }
    git -C $repo -c core.longpaths=true worktree remove --force -- $target
    if ($LASTEXITCODE -ne 0) {
        if (-not $pending) { throw "Could not remove released worktree: $target" }
        Write-Host "Released worktree removal is pending: $target is in use. Remove-MergedWorktrees.ps1 retries it; release from the shared checkout to avoid this."
        return
    }
    if ($pending) { Remove-Item -LiteralPath $pending -Force -ErrorAction SilentlyContinue }
    Write-Host "Removed released worktree: $target"
}
