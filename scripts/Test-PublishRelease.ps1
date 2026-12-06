#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
$publishScript = Join-Path $PSScriptRoot 'Publish-Release.ps1'
$directory = Join-Path $repositoryRoot "artifacts/publish-release-tests/$([guid]::NewGuid().ToString('N'))"
$originalNugetKey = $env:NUGET_API_KEY
$originalGitHubToken = $env:GH_TOKEN
$originalExitCode = $global:LASTEXITCODE
$calls = [Collections.Generic.List[object]]::new()
$failUpload = $false
$failSymbolUpload = $false
$preflightStatus = 200
$releaseLookupStatus = 200
$releaseDraft = 'false'
$tagCommit = 'a' * 40
$annotatedTag = $false
$failTagLookup = $false
function git {
    $calls.Add(@($args))
    if ($failTagLookup) { $global:LASTEXITCODE = 128; return }
    if (-not $tagCommit) { $global:LASTEXITCODE = 2; return }
    $global:LASTEXITCODE = 0
    $tagRef = $args[-2]
    if ($annotatedTag) {
        "$('b' * 40)`t$tagRef"
        "$tagCommit`t$tagRef^{}"
    }
    else { "$tagCommit`t$tagRef" }
}
function dotnet {
    $calls.Add(@($args))
    $global:LASTEXITCODE = if ($failUpload -or ($failSymbolUpload -and $args[2] -like '*.snupkg')) { 1 } else { 0 }
}
function gh {
    $calls.Add(@($args))
    if ($args[0] -ne 'api') { throw "Unexpected gh command: $args" }
    $status = if ($args[1] -eq 'repos/owner/repo/releases?per_page=1') { $preflightStatus } else { $releaseLookupStatus }
    $global:LASTEXITCODE = if ($status -eq 200) { 0 } else { 1 }
    if ($status -eq 200 -and $args -contains '--jq') { return $releaseDraft }
}

function Write-Fixture([string]$Version = '4.2.3') {
    $package = Join-Path $directory "ModularPipelines.$Version.nupkg"
    if (Test-Path $package) { Remove-Item -LiteralPath $package }
    $archive = [IO.Compression.ZipFile]::Open($package, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $writer = [IO.StreamWriter]::new($archive.CreateEntry('ModularPipelines.nuspec').Open())
        try { $writer.Write("<package xmlns='http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd'><metadata><id>ModularPipelines</id><version>$Version</version></metadata></package>") }
        finally { $writer.Dispose() }
    }
    finally { $archive.Dispose() }
    $symbols = [IO.Path]::ChangeExtension($package, '.snupkg')
    Set-Content -LiteralPath $symbols -Value 'symbols fixture'
    # The manifest order must not control whether a symbol is pushed before its primary.
    $files = @($symbols, $package | ForEach-Object {
        @{ File = [IO.Path]::GetFileName($_); Sha256 = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash }
    })
    @{ PackageCount = 1; RetrySucceeded = $true; Files = $files } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $directory 'manifest.json')
    $calls.Clear()
}

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    $failed = $false
    try { & $Action } catch { $failed = $true }
    if (-not $failed -or $calls.Count -ne 0) { throw "Expected rejection before any external command: $Reason" }
}

try {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    $env:NUGET_API_KEY = 'fixture-key'
    $env:GH_TOKEN = 'fixture-token'
    $parameters = @{ PackageDirectory = $directory; ExpectedVersion = '4.2.3'; Repository = 'owner/repo'; Commit = 'a' * 40 }
    # A zero status simulates a transport failure without an HTTP response.
    foreach ($status in @(401, 403, 404, 500, 0)) {
        Write-Fixture
        $preflightStatus = $status
        & $publishScript @parameters -ValidateOnly | Out-Null
        if ($calls.Count -ne 0) { throw 'Validation must not authenticate, even with unusable credentials.' }
        $failed = $false
        try { & $publishScript @parameters } catch { $failed = $true }
        if (-not $failed -or $calls.Count -ne 2 -or $calls[1][0] -ne 'api' -or
            $calls[1][1] -ne 'repos/owner/repo/releases?per_page=1') {
            throw "GitHub preflight failure ($status) must stop before any upload."
        }
    }
    $preflightStatus = 200
    foreach ($status in @(401, 403, 404, 500, 0)) {
        Write-Fixture
        $releaseLookupStatus = $status
        $failed = $false
        try { & $publishScript @parameters } catch { $failed = $true }
        if (-not $failed -or $calls.Count -ne 3 -or $calls[2][0] -ne 'api' -or
            $calls[2][1] -ne 'repos/owner/repo/releases/tags/v4.2.3') {
            throw "Release lookup failure ($status) must stop before any upload: only a published release ships."
        }
    }
    $releaseLookupStatus = 200
    foreach ($state in @('true', '', 'null')) {
        Write-Fixture
        $releaseDraft = $state
        $failed = $false
        try { & $publishScript @parameters } catch { $failed = $true }
        if (-not $failed -or $calls.Count -ne 3) { throw "A release that is not published ('$state') must not upload." }
    }
    $releaseDraft = 'false'
    foreach ($version in @('4.2.3', '4.2.3-alpha0012', '4.2.3-beta01', '0.0.0', '4.0.0-rc.1')) {
        Write-Fixture $version
        $parameters.ExpectedVersion = $version
        & $publishScript @parameters -ValidateOnly | Out-Null
        if ($calls.Count -ne 0) { throw 'Validation must not authenticate or publish.' }
        & $publishScript @parameters
        if ($calls.Count -ne 5 -or $calls[0][0] -ne 'ls-remote' -or
            $calls[0][3] -ne 'https://github.com/owner/repo.git' -or $calls[0][4] -ne "refs/tags/v$version" -or
            $calls[0][5] -ne "refs/tags/v$version^{}" -or
            $calls[1][0] -ne 'api' -or $calls[1][1] -ne 'repos/owner/repo/releases?per_page=1' -or
            $calls[2][0] -ne 'api' -or $calls[2][1] -ne "repos/owner/repo/releases/tags/$([Uri]::EscapeDataString("v$version"))" -or
            $calls[3][0] -ne 'nuget' -or $calls[4][0] -ne 'nuget' -or
            $calls[3] -notcontains '--skip-duplicate' -or $calls[4] -notcontains '--skip-duplicate' -or
            $calls[3][2] -notlike '*.nupkg' -or $calls[3] -notcontains '--no-symbols' -or
            $calls[4][2] -notlike '*.snupkg' -or $calls[4] -contains '--no-symbols') {
            throw "Publication must check the published release, then upload the verified packages and symbols ($version)."
        }
        if (@($calls | Where-Object { $_[0] -eq 'release' -or $_ -contains 'POST' -or $_ -contains 'PATCH' })) {
            throw 'Publication must never create or edit a release or tag: GitHub creates both when the release is published.'
        }
        if ($version -eq '4.0.0-rc.1') {
            $calls.Clear()
            $parameters.ExpectedVersion = '4.0.0-rc.2'
            Assert-Rejected { & $publishScript @parameters } 'wrong release candidate version'
        }
    }
    $parameters.ExpectedVersion = '4.2.3'
    foreach ($annotated in @($false, $true)) {
        $annotatedTag = $annotated
        Write-Fixture
        $tagCommit = 'a' * 40
        & $publishScript @parameters
        if ($calls.Count -ne 5) { throw 'A matching lightweight or annotated tag must allow publication and retries.' }
        Write-Fixture
        $tagCommit = 'c' * 40
        $failed = $false
        try { & $publishScript @parameters } catch { $failed = $true }
        if (-not $failed -or $calls.Count -ne 1 -or $calls[0][0] -ne 'ls-remote') {
            throw 'A tag on another commit must be rejected before any push.'
        }
    }
    $annotatedTag = $false
    foreach ($case in @(@{ Commit = $null; Reason = 'missing' }, @{ Commit = 'a' * 40; Fail = $true; Reason = 'failed' })) {
        Write-Fixture
        $tagCommit = $case.Commit
        $failTagLookup = [bool]$case.Fail
        $failed = $false
        try { & $publishScript @parameters } catch { $failed = $true }
        if (-not $failed -or $calls.Count -ne 1) { throw "A $($case.Reason) tag lookup must stop publication before any push." }
    }
    $tagCommit = 'a' * 40
    $failTagLookup = $false

    # A tag without the v prefix names the same version; a tag for another version never publishes.
    Write-Fixture
    & $publishScript @parameters -Tag '4.2.3'
    if ($calls.Count -ne 5 -or $calls[0][4] -ne 'refs/tags/4.2.3' -or $calls[2][1] -ne 'repos/owner/repo/releases/tags/4.2.3') {
        throw 'An unprefixed release tag must be looked up as itself.'
    }
    foreach ($wrongTag in @('v4.2.4', 'V4.2.3', 'release-4.2.3')) {
        Write-Fixture
        Assert-Rejected { & $publishScript @parameters -Tag $wrongTag } "tag $wrongTag"
    }

    Write-Fixture
    $failUpload = $true
    $failed = $false
    try { & $publishScript @parameters } catch { $failed = $true }
    if (-not $failed -or $calls.Count -ne 4) { throw 'An upload failure must stop subsequent pushes.' }
    $failUpload = $false

    Write-Fixture
    $failSymbolUpload = $true
    $failed = $false
    try { & $publishScript @parameters } catch { $failed = $_.Exception.Message -like "NuGet upload failed for '*.snupkg'*" }
    if (-not $failed -or $calls.Count -ne 5) { throw 'A symbol upload failure must fail publication.' }
    $failSymbolUpload = $false
    $calls.Clear()
    & $publishScript @parameters
    if ($calls.Count -ne 5 -or $calls[3] -notcontains '--skip-duplicate' -or $calls[4][2] -notlike '*.snupkg') {
        throw 'A retry must push the symbols even when the primary is already published.'
    }

    Write-Fixture
    $manifestPath = Join-Path $directory 'manifest.json'
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    $contentPackage = Join-Path $directory 'ModularPipelines.Templates.4.2.3.nupkg'
    Set-Content -LiteralPath $contentPackage -Value 'content-only package fixture'
    $manifest.PackageCount = 2
    $manifest.Files += @{ File = [IO.Path]::GetFileName($contentPackage); Sha256 = (Get-FileHash -LiteralPath $contentPackage).Hash }
    $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath
    & $publishScript @parameters
    if ($calls.Count -ne 6 -or $calls[4][2] -notlike '*Templates*.nupkg' -or $calls[5][2] -notlike '*.snupkg') {
        throw 'Content-only packages must publish without symbols.'
    }

    Write-Fixture
    $env:NUGET_API_KEY = ''
    Assert-Rejected { & $publishScript @parameters } 'missing credentials'
    $env:NUGET_API_KEY = 'fixture-key'

    Write-Fixture
    Add-Content -LiteralPath (Join-Path $directory 'ModularPipelines.4.2.3.snupkg') -Value 'corrupt'
    Assert-Rejected { & $publishScript @parameters } 'corrupt symbols'
    Write-Fixture
    Remove-Item -LiteralPath (Join-Path $directory 'ModularPipelines.4.2.3.nupkg')
    Assert-Rejected { & $publishScript @parameters } 'missing primary'
    Write-Fixture
    $parameters.ExpectedVersion = '4.2.4'
    Assert-Rejected { & $publishScript @parameters } 'wrong version'
    $parameters.ExpectedVersion = '4.2.3'
    foreach ($version in @('4.2.3+build.1', '4.02.3', '4.2.3-beta.01', '4.2.3-01', '4.2.3-', '4.2.3-beta..1', '65535.0.0', '4.2', 'v4.2.3')) {
        Write-Fixture $version
        $parameters.ExpectedVersion = $version
        Assert-Rejected { & $publishScript @parameters -ValidateOnly } "invalid version $version"
    }
    $parameters.ExpectedVersion = '4.2.3'

    foreach ($mutation in @(
            { param($m) $m.RetrySucceeded = $false },
            { param($m) $m.PackageCount = 0; $m.Files = @() },
            { param($m) $m.PackageCount = 2 },
            { param($m) $m.Files += $m.Files[0] },
            { param($m) $m.Files[0].File = '../outside.nupkg' }
        )) {
        Write-Fixture
        $manifestPath = Join-Path $directory 'manifest.json'
        $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
        & $mutation $manifest
        $manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath
        Assert-Rejected { & $publishScript @parameters } 'invalid rehearsal manifest'
    }
    Write-Output 'Release publication: verified artifacts, version, published release, retry, prerelease, and failure cases passed.'
}
finally {
    $env:NUGET_API_KEY = $originalNugetKey
    $env:GH_TOKEN = $originalGitHubToken
    Remove-Item Function:dotnet, Function:gh, Function:git
    $resolvedDirectory = [IO.Path]::GetFullPath($directory)
    $fixtureRoot = [IO.Path]::GetFullPath((Join-Path $repositoryRoot 'artifacts/publish-release-tests')) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolvedDirectory.StartsWith($fixtureRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to remove a fixture outside the release test directory.'
    }
    if (Test-Path $resolvedDirectory) { Remove-Item -LiteralPath $resolvedDirectory -Recurse -Force }
    $global:LASTEXITCODE = $originalExitCode
}
