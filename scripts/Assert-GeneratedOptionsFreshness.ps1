#!/usr/bin/env pwsh
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$RepositoryRoot,
    [Parameter(Mandatory)][string]$Tool,
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$NamespacePrefix,
    [string]$CurrentBase = 'origin/main',
    # The revision the snapshot was generated from, when the caller knows it (for example
    # the publish job's checkout). Used only to list changed inputs in the stale diagnostic.
    [string]$SourceRevision
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'GeneratedOptionsProvenance.ps1')

Assert-GeneratedOptionsToken -Name Tool -Value $Tool
Assert-GeneratedOptionsToken -Name Package -Value $Package
Assert-GeneratedOptionsToken -Name NamespacePrefix -Value $NamespacePrefix
$provenancePath = Join-Path $RepositoryRoot "src/$Package/Generated/$NamespacePrefix.Generation.json"
if (-not (Test-Path -LiteralPath $provenancePath -PathType Leaf)) {
    throw "Generated snapshots for '$Tool' have no provenance. Rerun Generate CLI Options from current '$CurrentBase'; do not rebase old generated commits."
}

$provenance = Get-Content -LiteralPath $provenancePath -Raw | ConvertFrom-Json
Assert-GeneratedOptionsCommandMetadata `
    -Name 'Generated provenance' `
    -ToolVersion ([string]$provenance.toolVersion) `
    -CommandTreeSha256 ([string]$provenance.commandTreeSha256)
if ($provenance.formatVersion -eq 1) {
    throw "Generated snapshots for '$Tool' use provenance format 1, which fingerprints the whole generator. Rerun Generate CLI Options from current '$CurrentBase'; do not rebase old generated commits."
}
if ($provenance.formatVersion -ne 2 -or
    -not [string]::Equals(
        [string]$provenance.toolName,
        $Tool,
        [StringComparison]::OrdinalIgnoreCase) -or
    $provenance.generatorSourceSha256 -notmatch '^[a-f0-9]{64}$') {
    throw "Generated snapshots for '$Tool' contain invalid provenance. Rerun Generate CLI Options from current '$CurrentBase'."
}

$coveragePath = Join-Path $RepositoryRoot "src/$Package/Generated/$NamespacePrefix.CommandCoverage.json"
if (-not (Test-Path -LiteralPath $coveragePath -PathType Leaf)) {
    throw "Command coverage manifest does not exist for '$Tool': $coveragePath"
}

$coverage = Get-Content -LiteralPath $coveragePath -Raw | ConvertFrom-Json
Assert-GeneratedOptionsCommandMetadata `
    -Name 'Command coverage manifest' `
    -ToolVersion ([string]$coverage.toolVersion) `
    -CommandTreeSha256 ([string]$coverage.commandTreeSha256)
if ($provenance.toolVersion -ne $coverage.toolVersion -or
    $provenance.commandTreeSha256 -ne $coverage.commandTreeSha256) {
    throw "Generated snapshots for '$Tool' do not match their command coverage manifest. Rerun Generate CLI Options."
}

$currentFingerprint = Get-GeneratedOptionsSourceFingerprint `
    -RepositoryRoot $RepositoryRoot `
    -Tool $Tool `
    -Revision $CurrentBase
if ($provenance.generatorSourceSha256 -ne $currentFingerprint) {
    # Find the revision whose generator inputs this provenance fingerprints, so the error can
    # list what changed since then. Committed provenance (a rebased generated commit) was
    # recorded in its commit or that commit's parent. Uncommitted provenance (the publish job
    # imports it on top of its checkout) was generated from the given source revision or HEAD.
    $relativeProvenance = [IO.Path]::GetRelativePath([IO.Path]::GetFullPath($RepositoryRoot), [IO.Path]::GetFullPath($provenancePath)).Replace('\', '/')
    $recordedIn = git -C $RepositoryRoot log -1 --format=%H HEAD -- $relativeProvenance 2>$null
    $candidates = @($SourceRevision)
    if ($recordedIn) { $candidates += @("$recordedIn", "$recordedIn^") }
    $candidates += git -C $RepositoryRoot rev-parse --verify --quiet HEAD 2>$null
    $matchedRevision = $candidates | Where-Object {
        $_ -and $(try {
                (Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $RepositoryRoot -Tool $Tool -Revision $_ -ErrorAction Stop) -eq
                    $provenance.generatorSourceSha256
            } catch { $false })
    } | Select-Object -First 1
    $changed = if ($matchedRevision) {
        $paths = @(Get-GeneratedOptionsChangedSource -RepositoryRoot $RepositoryRoot -Tool $Tool `
                -FromRevision $matchedRevision -ToRevision $CurrentBase)
        if ($paths.Count -gt 0) { " Changed inputs since $($matchedRevision): $($paths -join ', ')." } else { '' }
    } else { ' The commit that produced this snapshot is not available locally, so the changed inputs cannot be listed.' }
    throw "Generated snapshots for '$Tool' are stale. Generator inputs changed after this snapshot was produced.$changed Rerun Generate CLI Options from current '$CurrentBase'; do not rebase old generated commits."
}

Write-Host "Generated snapshots for '$Tool' match the generator on '$CurrentBase'."
