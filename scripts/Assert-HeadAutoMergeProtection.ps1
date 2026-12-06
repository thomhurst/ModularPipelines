#!/usr/bin/env pwsh
# Check the server-side rule before requesting native auto-merge.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Repo,
    [Parameter(Mandatory)][string]$Branch
)

$ErrorActionPreference = 'Stop'
$encodedBranch = [Uri]::EscapeDataString($Branch)
$protection = gh api "repos/$Repo/branches/$encodedBranch/protection/required_status_checks"
if ($LASTEXITCODE -ne 0) {
    throw "Could not verify required status checks on $Repo/$Branch."
}

$requiredChecks = ($protection | ConvertFrom-Json).checks
$githubActionsAppId = 15368
foreach ($context in 'pipeline (ubuntu-latest)', 'merge/approved-head') {
    if (-not ($requiredChecks | Where-Object { $_.context -ceq $context -and $_.app_id -eq $githubActionsAppId })) {
        throw "Require $context from GitHub Actions on $Repo/$Branch before using native auto-merge."
    }
}