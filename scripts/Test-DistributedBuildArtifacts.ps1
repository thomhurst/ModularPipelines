#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
$workflowPath = Join-Path (Split-Path $PSScriptRoot -Parent) '.github/workflows/dotnet.yml'
$workflow = Get-Content -LiteralPath $workflowPath -Raw
$artifactSteps = [regex]::Matches($workflow,
    '(?m)^      - (?:uses: actions/(?:upload|download)-artifact@|name:)[\s\S]*?(?=^      - |^  [a-z0-9-]+:|\z)') |
    Where-Object { $_.Value -match 'uses: actions/(upload|download)-artifact@' }
$uploads = @()
$downloads = @()
foreach ($step in $artifactSteps) {
    $name = [regex]::Match($step.Value, '(?m)^          name: (.+)$').Groups[1].Value.Trim()
    if ($step.Value -match 'uses: actions/upload-artifact@') {
        if (-not $name.Contains('${{ github.run_attempt }}', [StringComparison]::Ordinal)) {
            throw "Artifact '$name' must be attempt-scoped so full retries cannot collide with earlier uploads."
        }
        $uploads += $name
    }
    else { $downloads += $name }
}
if ($uploads.Count -ne 12 -or $downloads.Count -ne 3) {
    throw 'Expected twelve attempt-scoped uploads and three producer-bound downloads.'
}
$producers = @(
    @{ Job = 'fast-fail'; Output = 'test_results_artifact' },
    @{ Job = 'pipeline-host'; Output = 'artifact_name' },
    @{ Job = 'pipeline'; Output = 'release_artifact' }
)
foreach ($producer in $producers) {
    $reference = '${{ needs.' + $producer.Job + '.outputs.' + $producer.Output + ' }}'
    if ($reference -cnotin $downloads) {
        throw "Downloads must use '$reference' so standalone partial retries retain the successful producer's artifact."
    }
    $job = [regex]::Match($workflow, '(?ms)^  ' + $producer.Job + ':.*?(?=^  [a-z0-9-]+:|\z)').Value
    $name = [regex]::Match($job, '(?m)^      ' + $producer.Output + ': (.+)$').Groups[1].Value.Trim()
    if ($name -cnotin $uploads) { throw "Producer output '$name' does not match an attempt-scoped upload." }
}

foreach ($jobName in @('pipeline', 'cross-platform-build')) {
    $job = [regex]::Match($workflow, '(?ms)^  ' + $jobName + ':.*?(?=^  [a-z0-9-]+:|\z)').Value
    $steps = [regex]::Matches($job, '(?m)^      - [\s\S]*?(?=^      - |\z)')
    $startup = @($steps | Where-Object { $_.Value -match '(?m)^        id: powershell-startup\s*$' })
    if ($startup.Count -ne 1 -or $startup[0].Value -notmatch 'run: node .github/actions/run-pipeline/powershell-cache\.mjs' -or
        $startup[0].Value -notmatch "(?m)^        if: runner\.os == 'macOS'\s*$") {
        throw "$jobName must run the PowerShell startup helper on macOS."
    }
    $nextStep = $steps[[array]::IndexOf($steps, $startup[0]) + 1].Value
    if ($nextStep -notmatch "(?m)^        if: failure\(\) && steps\.powershell-startup\.outcome == 'failure'\s*$" -or
        $nextStep -notmatch 'uses: actions/upload-artifact@' -or
        $nextStep -notmatch 'path: \$\{\{ runner\.temp \}\}/powershell-startup-crash-reports/\*\.ips') {
        throw "$jobName must upload just the staged crash reports immediately after the startup step fails."
    }
}
$workerJob = [regex]::Match($workflow, '(?ms)^  pipeline-workers:.*?(?=^  [a-z0-9-]+:|\z)').Value
if ($workerJob -notmatch '(?m)^    steps: \*pipeline-steps\s*$') {
    throw 'Distributed workers must use the pipeline steps, including PowerShell crash report collection.'
}
Write-Output 'Distributed artifacts: retry-safe uploads, producer-bound downloads and macOS crash report routing passed.'
