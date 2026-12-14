#!/usr/bin/env pwsh
# Parse the pinned Impact list schema before publishing anything to GITHUB_OUTPUT.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Path, [string]$RepositoryRoot = (Split-Path $PSScriptRoot -Parent))

$ErrorActionPreference = 'Stop'
$plan = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -NoEnumerate
if ($plan -isnot [array] -or !$plan.Count) {
    throw 'Expected a nonempty Impact plan for this pull request.'
}
foreach ($entry in $plan) {
    if ($entry.version -ne 1 -or $entry.isTest -isnot [bool] -or $entry.buildOnly -isnot [bool] -or
        $entry.project -cnotmatch '^(src|test|tools)/[a-zA-Z0-9_.-]+(/[a-zA-Z0-9_.-]+)*\.(cs|fs|vb)proj$' -or
        $entry.project.Contains('..') -or
        !(Test-Path -LiteralPath (Join-Path $RepositoryRoot $entry.project) -PathType Leaf)) {
        throw "Unexpected Impact project or schema in $Path."
    }
    Write-Host "$($entry.project)  $($entry.reason)"
}
# Project mode has no method pruning. A build-only result can safely run the whole suite.
return $plan
