#!/usr/bin/env pwsh
# Exercise Enable-AutoMerge.ps1 with the gate and GitHub CLI stubbed out.
$ErrorActionPreference = 'Stop'

$scriptPath = Join-Path $PSScriptRoot 'Enable-AutoMerge.ps1'
$testDirectory = Join-Path ([IO.Path]::GetTempPath()) "modularpipelines-automerge-test-$([guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $testDirectory
try {
    $harnessPath = Join-Path $testDirectory 'harness.ps1'
    $gateLogPath = Join-Path $testDirectory 'gate-arguments.json'
    $mergeLogPath = Join-Path $testDirectory 'merge-arguments.json'
    @'
param([string]$ArmScript, [string]$GateLogPath, [string]$MergeLogPath, [string]$GateOutput, [int]$GateExit, [int]$MergeExit, [string]$ExpectedHeadSha, [string]$Protection, [int]$DispatchExit)
$ErrorActionPreference = 'Stop'
function pwsh {
    ConvertTo-Json -InputObject @($args) -Compress | Set-Content -LiteralPath $GateLogPath
    $global:LASTEXITCODE = $GateExit
    $GateOutput
}
function gh {
    $global:LASTEXITCODE = 0
    switch ("$($args[0]) $($args[1])") {
        'repo view' { '{"nameWithOwner":"owner/repo","defaultBranchRef":{"name":"main"}}' }
        'pr view' { 'main' }
        'api repos/owner/repo/branches/main/protection/required_status_checks' { $Protection }
        'workflow run' {
            ConvertTo-Json -InputObject @($args) -Compress | Set-Content -LiteralPath "$MergeLogPath.dispatch"
            $global:LASTEXITCODE = $DispatchExit
        }
        'pr merge' {
            ConvertTo-Json -InputObject @($args) -Compress | Set-Content -LiteralPath $MergeLogPath
            $global:LASTEXITCODE = $MergeExit
        }
        default { throw "Unexpected GitHub operation: $args" }
    }
}
$expected = if ($ExpectedHeadSha) { @{ ExpectedHeadSha = $ExpectedHeadSha } } else { @{} }
& $ArmScript -Pr 123 @expected
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $harnessPath

    function Invoke-Arm([string]$GateOutput, [int]$GateExit = 0, [int]$MergeExit = 0, [string]$ExpectedHeadSha = '',
        [string]$Protection = '{"checks":[{"context":"pipeline (ubuntu-latest)","app_id":15368},{"context":"merge/approved-head","app_id":15368}]}', [int]$DispatchExit = 0) {
        Remove-Item -LiteralPath $gateLogPath, $mergeLogPath, "$mergeLogPath.dispatch" -ErrorAction SilentlyContinue
        $output = & pwsh -NoProfile -File $harnessPath -ArmScript $scriptPath -GateLogPath $gateLogPath `
            -MergeLogPath $mergeLogPath -GateOutput $GateOutput -GateExit $GateExit -MergeExit $MergeExit `
            -ExpectedHeadSha $ExpectedHeadSha -Protection $Protection -DispatchExit $DispatchExit 2>&1
        [pscustomobject]@{ Exit = $LASTEXITCODE; Output = ($output -join "`n") }
    }

    $validatedSha = 'a' * 40
    $gateResult = @{ headRefOid = $validatedSha; headRefName = 'test-branch' } | ConvertTo-Json -Compress
    $result = Invoke-Arm $gateResult
    if ($result.Exit -ne 0 -or $result.Output -notmatch "Armed auto-merge for #123 at $validatedSha") {
        throw "A passing gate must arm auto-merge. Output: $($result.Output)"
    }
    $gateArguments = @(Get-Content -LiteralPath $gateLogPath -Raw | ConvertFrom-Json)
    foreach ($required in '-ForAutoMerge', '-Json') {
        if ($gateArguments -notcontains $required) { throw "The arming gate must run with $required." }
    }
    $dispatchArguments = @(Get-Content -LiteralPath "$mergeLogPath.dispatch" -Raw | ConvertFrom-Json)
    foreach ($required in 'authorize-auto-merge.yml', 'pr_number=123', "head_sha=$validatedSha", 'main') {
        if ($dispatchArguments -notcontains $required) { throw "Approval must dispatch with $required." }
    }
    $mergeArguments = @(Get-Content -LiteralPath $mergeLogPath -Raw | ConvertFrom-Json)
    foreach ($required in '--auto', '--squash') {
        if ($mergeArguments -notcontains $required) { throw "Auto-merge must be armed with $required." }
    }
    $shaIndex = [Array]::IndexOf($mergeArguments, '--match-head-commit')
    if ($shaIndex -lt 0 -or $mergeArguments[$shaIndex + 1] -ne $validatedSha) {
        throw 'Auto-merge must be pinned to exactly the SHA the gate validated.'
    }

    $result = Invoke-Arm $gateResult -ExpectedHeadSha $validatedSha
    if ($result.Exit -ne 0 -or $result.Output -notmatch 'Armed auto-merge') {
        throw "A gate result matching the expected head must arm. Output: $($result.Output)"
    }
    $result = Invoke-Arm $gateResult -ExpectedHeadSha ('b' * 40)
    if ($result.Exit -ne 1 -or (Test-Path -LiteralPath $mergeLogPath)) {
        throw 'A gate result for a different head than expected must stop before arming.'
    }

    $result = Invoke-Arm '' 1
    if ($result.Exit -ne 1 -or (Test-Path -LiteralPath $mergeLogPath)) {
        throw 'A gate denial must stop before arming.'
    }
    $result = Invoke-Arm '{}'
    if ($result.Exit -ne 1 -or (Test-Path -LiteralPath $mergeLogPath)) {
        throw 'A gate result without a validated SHA must stop before arming.'
    }
    $invalidProtection = @(
        '{"checks":[{"context":"pipeline (ubuntu-latest)","app_id":15368}]}',
        '{"checks":[{"context":"pipeline (ubuntu-latest)","app_id":15368},{"context":"merge/approved-head","app_id":null}]}',
        '{"checks":[{"context":"merge/approved-head","app_id":15368}]}'
    )
    foreach ($protection in $invalidProtection) {
        $result = Invoke-Arm $gateResult -Protection $protection
        if ($result.Exit -ne 1 -or (Test-Path "$mergeLogPath.dispatch") -or (Test-Path $mergeLogPath)) {
            throw 'Missing approval protection or the wrong status source must prevent dispatch and arming.'
        }
    }
    $result = Invoke-Arm $gateResult -DispatchExit 1
    if ($result.Exit -ne 1 -or (Test-Path $mergeLogPath)) {
        throw 'A failed approval dispatch must prevent arming.'
    }
    $result = Invoke-Arm $gateResult 0 1
    if ($result.Exit -ne 1 -or $result.Output -notmatch 'NOT ARMED') {
        throw 'A rejected arming request (for example a moved head) must report failure.'
    }
}
finally {
    $resolvedTestDirectory = [IO.Path]::GetFullPath($testDirectory)
    $expectedParent = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar)
    if ([IO.Path]::GetDirectoryName($resolvedTestDirectory) -ne $expectedParent -or
        [IO.Path]::GetFileName($resolvedTestDirectory) -notlike 'modularpipelines-automerge-test-*') {
        throw 'Refusing cleanup outside the temporary auto-merge test directory.'
    }
    Remove-Item -LiteralPath $resolvedTestDirectory -Recurse -Force
}

Write-Output 'OK Enable-AutoMerge gate, validated-head binding, expected-head pinning, and failure semantics passed.'

function Test-ApprovalPublication([bool]$ShouldPublish, [hashtable]$Pull) {
    $head = 'a' * 40
    $operations = [Collections.Generic.List[string]]::new()
    function gh {
        $global:LASTEXITCODE = 0
        if ($args[1] -eq 'repos/owner/repo/pulls/123') {
            $Pull | ConvertTo-Json -Depth 4 -Compress
            return
        }
        $operations.Add(($args -join ' '))
    }

    $failed = $false
    try {
        & (Join-Path $PSScriptRoot 'Publish-HeadAutoMergeApproval.ps1') -Repo owner/repo -DefaultBranch main -Pr 123 -HeadSha $head
    }
    catch {
        if ($_.Exception.Message -notmatch 'no longer eligible') { throw }
        $failed = $true
    }
    if ($ShouldPublish) {
        if ($failed -or $operations.Count -ne 1 -or
            $operations[0] -notmatch "^api repos/owner/repo/statuses/$head -f state=success -f context=merge/approved-head ") {
            throw 'The publisher must grant approval only to the requested head SHA.'
        }
    }
    elseif (-not $failed -or $operations.Count -ne 0) {
        throw 'The publisher must reject changed, draft, closed, or retargeted PRs without writing approval.'
    }
}

$pull = @{ state = 'open'; draft = $false; base = @{ ref = 'main' }; head = @{ sha = 'a' * 40 } }
Test-ApprovalPublication $true $pull
foreach ($override in @(
    @{ head = @{ sha = 'b' * 40 } }
    @{ base = @{ ref = 'release' } }
    @{ draft = $true }
    @{ state = 'closed' }
)) {
    $ineligible = $pull.Clone()
    foreach ($key in $override.Keys) { $ineligible[$key] = $override[$key] }
    Test-ApprovalPublication $false $ineligible
}
Write-Output 'OK approval publication targets only the eligible PR head.'

# Expected child failures must not leak into the GitHub Actions PowerShell wrapper.
$global:LASTEXITCODE = 0
