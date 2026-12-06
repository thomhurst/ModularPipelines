#!/usr/bin/env pwsh
# Publish from the default branch with the GitHub Actions token.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$DefaultBranch,
    [Parameter(Mandatory)][ValidateRange(1, [int]::MaxValue)][int]$Pr,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$HeadSha
)

$ErrorActionPreference = 'Stop'
$pull = gh api "repos/$Repo/pulls/$Pr" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Could not read PR #$Pr." }
if ($pull.state -cne 'open' -or $pull.draft -ne $false -or
    $pull.base.ref -cne $DefaultBranch -or $pull.head.sha -cne $HeadSha) {
    throw "PR #$Pr is no longer eligible at $HeadSha."
}

gh api "repos/$Repo/statuses/$HeadSha" -f state=success -f context=merge/approved-head `
    -f "description=Approved head of PR #$Pr" `
    -f "target_url=$env:GITHUB_SERVER_URL/$Repo/actions/runs/$env:GITHUB_RUN_ID" | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Could not publish approval for $HeadSha." }
