#!/usr/bin/env pwsh
# Enable-AutoMerge.ps1
# Arms GitHub native auto-merge (squash) for PR #<N>, pinned to the head the gate validated.
#
#   1. runs  Assert-PrGreen.ps1 -ForAutoMerge -Json  (not a draft, no conflicts, no failed
#      checks, a CLEAR Claude Code Review verdict for the current head, no actionable
#      reviews or unresolved threads) and stops on any denial
#   2. verifies the default branch requires the GitHub Actions approval status
#   3. dispatches approval for the validated head and arms native auto-merge
#
# Use it right after `gh pr ready`: readiness starts build/test CI, and GitHub merges once
# branch protection's required checks pass. A later head needs its own approval
# status, review cycle, and call to this script.
#
# The caller must read and disposition every review body, inline finding, and issue
# comment (including Codex's verdict) BEFORE running this; the gate cannot judge them all.
#
# Auto-merge leaves the PR's worktree in place. scripts/Remove-MergedWorktrees.ps1 cleans
# it up after the merge.
#
# -ExpectedHeadSha refuses to arm unless the gate validated exactly that head, so a caller
# that checked something else about a specific head (for example the Codex review state)
# cannot arm a different one.
#
# Usage: pwsh scripts/Enable-AutoMerge.ps1 -Pr 1234 [-Repo owner/name] [-ExpectedHeadSha <40-hex>]
# Exit:  0 = armed; 1 = not armed (reason printed to stderr).

[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$Pr,
    [ValidatePattern('^[A-F0-9]{64}$')][string]$ReviewedSnapshot,
    [string]$Repo,
    [ValidatePattern('^[0-9a-f]{40}$')][string]$ExpectedHeadSha
)

$ErrorActionPreference = 'Stop'

function Fail([string]$reason) {
    [Console]::Error.WriteLine("NOT ARMED #${Pr} -- $reason")
    exit 1
}

$repoArgs = @()
if ($Repo) { $repoArgs = @('--repo', $Repo) }

# Only use after all required reviewers approved and all findings were dispositioned.
if ($ReviewedSnapshot) {
    $inspection = & (Join-Path $PSScriptRoot 'Read-PrFeedback.ps1') -Pr $Pr -Repo $Repo -PassThru
    $draft = $inspection.View
    if ($inspection.Snapshot -cne $ReviewedSnapshot -or -not $draft.isDraft -or $draft.mergeable -ne 'MERGEABLE') {
        Fail 'draft or feedback changed, inspect again'
    }
    if ($inspection.Threads | Where-Object { $_.isResolved -isnot [bool] -or -not $_.isResolved }) { Fail 'unresolved feedback' }
    # CI can start only after promotion. An explicitly empty rollup is valid on a draft.
    if ($draft.statusCheckRollup -isnot [array]) { Fail 'cannot verify draft check inventory' }
    if ($draft.statusCheckRollup.Count) {
        $checks = @(gh pr checks $Pr @repoArgs --json name,state | ConvertFrom-Json)
        if ($LASTEXITCODE -notin 0,8 -or -not $checks.Count -or
            ($checks | Where-Object { $_.state -notin 'SUCCESS','SKIPPED','NEUTRAL','IN_PROGRESS','PENDING','QUEUED','WAITING','REQUESTED','EXPECTED' })) {
            Fail 'cannot verify draft checks'
        }
    }
    if ($ExpectedHeadSha -and $ExpectedHeadSha -cne $draft.headRefOid) { Fail 'unexpected draft head' }
    $ExpectedHeadSha = $draft.headRefOid
    gh pr ready $Pr @repoArgs
    if ($LASTEXITCODE -ne 0) { Fail 'could not mark ready' }
    $ready = gh pr view $Pr @repoArgs --json headRefOid,isDraft | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $ready.headRefOid -notmatch '^[a-f0-9]{40}$' -or $ready.isDraft -isnot [bool] -or $ready.isDraft) { Fail 'cannot verify promotion' }
    if ($ready.headRefOid -cne $draft.headRefOid) {
        gh pr ready $Pr @repoArgs --undo
        if ($LASTEXITCODE -ne 0) { Fail 'head changed and draft restoration failed' }
        Fail 'head changed, restored draft'
    }
}


$gateOutput = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'Assert-PrGreen.ps1') -Pr $Pr @repoArgs -ForAutoMerge -Json
if ($LASTEXITCODE -ne 0) { Fail "auto-merge gate denied (see above)" }
try {
    $headSha = [string](($gateOutput -join "`n") | ConvertFrom-Json).headRefOid
}
catch {
    Fail "could not parse the gate result: $($_.Exception.Message)"
}
if ($headSha -notmatch '^[0-9a-f]{40}$') { Fail "the gate did not return a validated head SHA" }
if ($ExpectedHeadSha -and $headSha -ne $ExpectedHeadSha) {
    Fail "the gate validated $headSha, not the expected head $ExpectedHeadSha"
}

$repoTarget = @(if ($Repo) { $Repo })
$repository = gh repo view @repoTarget --json nameWithOwner,defaultBranchRef | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $repository.nameWithOwner -or -not $repository.defaultBranchRef.name) {
    Fail 'could not identify the repository and default branch'
}
$repoName = $repository.nameWithOwner
$defaultBranch = $repository.defaultBranchRef.name
$base = gh pr view $Pr --repo $repoName --json baseRefName --jq .baseRefName
if ($LASTEXITCODE -ne 0 -or $base -cne $defaultBranch) {
    Fail 'the PR must target the default branch'
}
try {
    & (Join-Path $PSScriptRoot 'Assert-HeadAutoMergeProtection.ps1') -Repo $repoName -Branch $defaultBranch
}
catch {
    Fail $_.Exception.Message
}

gh workflow run authorize-auto-merge.yml --repo $repoName --ref $defaultBranch -f "pr_number=$Pr" -f "head_sha=$headSha"
if ($LASTEXITCODE -ne 0) { Fail 'could not dispatch approval for the validated head' }

# --match-head-commit makes GitHub refuse if a push moved the head after the gate ran.
gh pr merge $Pr --repo $repoName --auto --squash --match-head-commit $headSha
if ($LASTEXITCODE -ne 0) { Fail "gh pr merge --auto failed (exit $LASTEXITCODE)" }

Write-Host "Armed auto-merge for #${Pr} at $headSha."
exit 0
