#!/usr/bin/env pwsh
# Exercise the real status verb with a fake Docker command; no shared Redis state is touched.
$ErrorActionPreference = 'Stop'
# These fixtures exercise only the explicitly single-machine Docker mode.
$previousRedisMode = $env:MODULARPIPELINES_AGENT_REDIS_MODE
$previousRedisEndpoint = $env:MODULARPIPELINES_AGENT_REDIS_ENDPOINT
$env:MODULARPIPELINES_AGENT_REDIS_MODE = 'local'
$env:MODULARPIPELINES_AGENT_REDIS_ENDPOINT = ''
$agentLocks = Join-Path $PSScriptRoot 'AgentLocks.ps1'
$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) "agent-lock-status-$([Guid]::NewGuid().ToString('N'))"
$runner = Join-Path $fixtureRoot 'runner.ps1'
$calls = Join-Path $fixtureRoot 'calls.txt'

try {
    New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
    @'
param([string]$AgentLocks, [string]$Scenario, [string]$Calls)
function docker {
    Add-Content -LiteralPath $Calls -Value ($args -join ' ')
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        inspect {
            if ($Scenario -eq 'Missing') { $global:LASTEXITCODE = 1; return }
            if ($Scenario -eq 'Stopped') { return 'false sh' }
            return 'true sh'
        }
        { $_ -in 'run', 'start' } { return 'fake-container' }
        exec {
            if ($args -contains 'PING') { return 'PONG' }
            if ($Scenario -eq 'Unavailable') {
                $global:LASTEXITCODE = 1
                return
            }
            if ($Scenario -eq 'Held') { return 'another-owner-token' }
            return ''
        }
        default { throw "Unexpected Docker operation: $args" }
    }
}
& $AgentLocks status -LockName fixture-status -OwnerId fixture-status-reader
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $runner

    foreach ($scenario in @('Missing', 'Stopped', 'Unavailable', 'Free', 'Held')) {
        Set-Content -LiteralPath $calls -Value ''
        $output = @(& pwsh -NoProfile -File $runner -AgentLocks $agentLocks -Scenario $scenario -Calls $calls 2>&1)
        $exitCode = $LASTEXITCODE
        $operations = Get-Content -LiteralPath $calls
        # Redis stops itself when idle, so status wakes or creates it and leaves a running one alone.
        $expectedStart = @{ Missing = 'run'; Stopped = 'start' }[$scenario]
        $actualStart = @($operations | Where-Object { $_ -match '^(run|start) ' } | ForEach-Object { ($_ -split ' ')[0] }) -join ','
        if ($actualStart -cne [string]$expectedStart) {
            throw "Status ran '$actualStart' instead of '$expectedStart' for $scenario."
        }

        if ($scenario -eq 'Unavailable') {
            if ($exitCode -ne 1 -or $output -contains 'FREE') {
                throw "Status did not fail closed for $scenario (exit $exitCode)."
            }
        }
        else {
            $expected = if ($scenario -eq 'Held') { 'HELD' } else { 'FREE' }
            if ($exitCode -ne 0 -or ($output -join "`n").Trim() -cne $expected) {
                throw "Status returned an incorrect ownership state for $scenario."
            }
        }
    }
}
finally {
    try {
        $resolvedRoot = [IO.Path]::GetFullPath($fixtureRoot)
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([char[]]@('/', '\')) + [IO.Path]::DirectorySeparatorChar
        if (-not $resolvedRoot.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -or
            (Split-Path $resolvedRoot -Leaf) -notlike 'agent-lock-status-*') {
            throw 'Refusing cleanup outside the disposable fixture root.'
        }
        Remove-Item -LiteralPath $resolvedRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
    finally {
        $env:MODULARPIPELINES_AGENT_REDIS_MODE = $previousRedisMode
        $env:MODULARPIPELINES_AGENT_REDIS_ENDPOINT = $previousRedisEndpoint
    }
}

Write-Output 'OK AgentLocks status passed.'
