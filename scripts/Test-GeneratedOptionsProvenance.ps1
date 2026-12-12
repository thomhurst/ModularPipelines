#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'GeneratedOptionsProvenanceTestCleanup.ps1')
. (Join-Path $PSScriptRoot 'Resolve-GeneratedIntegrationValidation.ps1') `
    -HeadRef ignored `
    -ChangedPath @()

function Invoke-Git {
    param(
        [Parameter(Mandatory)][string]$RepositoryRoot,
        [Parameter(ValueFromRemainingArguments)][string[]]$ArgumentList
    )

    & git -C $RepositoryRoot @ArgumentList | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "git $($ArgumentList -join ' ') failed."
    }
}

function Assert-GeneratedManifestFreshness {
    param([Parameter(Mandatory)][string]$RepositoryRoot)

    $route = Resolve-GeneratedIntegrationValidation `
        -HeadRef 'automated/update-cli-options-fake' `
        -HeadRepository 'owner/repo' `
        -PullRequestAuthor 'owner' `
        -Repository 'owner/repo' `
        -ChangedPath @('src/ModularPipelines.Fake/Generated/Fake.Generation.json') `
        -RepositoryRoot $RepositoryRoot
    if (-not $route.IsGeneratedIntegration) {
        throw "Generation manifest changes bypassed the freshness gate: $($route.Reason)"
    }

    & (Join-Path $PSScriptRoot 'Assert-GeneratedOptionsFreshness.ps1') `
        -RepositoryRoot $RepositoryRoot `
        -Tool $route.Tool `
        -Package $route.Package `
        -NamespacePrefix $route.NamespacePrefix `
        -CurrentBase HEAD
}

function Set-TestCentralPackageVersions {
    param(
        [string]$AngleSharp = '1.0.0',
        [string]$TUnit = '1.0.0',
        [string]$BuildPackage = '1.0.0',
        [switch]$TransitivePinning
    )

    $pinningProperty = if ($TransitivePinning) {
        '<CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled>'
    } else { '' }
    Set-Content -LiteralPath (Join-Path $tempRoot 'Directory.Packages.props') -Value @"
<Project>
  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>$pinningProperty</PropertyGroup>
  <ItemGroup>
    <PackageVersion Include="AngleSharp" Version="$AngleSharp" />
    <PackageVersion Include="TUnit" Version="$TUnit" />
    <PackageVersion Include="Build.Package" Version="$BuildPackage" />
  </ItemGroup>
</Project>
"@
}

$repositoryRoot = Split-Path $PSScriptRoot -Parent
$tempRoot = Join-Path ([IO.Path]::GetTempPath()) "generated-options-provenance-$([Guid]::NewGuid().ToString('N'))"
$writeScript = Join-Path $PSScriptRoot 'Write-GeneratedOptionsProvenance.ps1'
$assertScript = Join-Path $PSScriptRoot 'Assert-GeneratedOptionsFreshness.ps1'
$provenanceFunctions = Join-Path $PSScriptRoot 'GeneratedOptionsProvenance.ps1'
$generationWorkflow = Join-Path $repositoryRoot '.github/workflows/generate-cli-options.yml'
$stageScript = Join-Path `
    $repositoryRoot `
    'tools/ModularPipelines.OptionsGenerator/scripts/Stage-GeneratedChanges.ps1'
$changeManifest = "$tempRoot.manifest"
$assertionError = $null

try {
    . $provenanceFunctions
    $sourcePaths = @(Get-GeneratedOptionsSourcePath)
    $buildInputs = @(
        'Directory.Build.props',
        'Directory.Packages.props',
        'global.json',
        'tools/Directory.Build.props'
    )
    foreach ($buildInput in $buildInputs) {
        if ($sourcePaths -notcontains $buildInput) {
            throw "Generated-options fingerprint omits build input '$buildInput'."
        }
    }

    $workflowContents = Get-Content -LiteralPath $generationWorkflow -Raw
    $normalizedWorkflowContents = $workflowContents.ReplaceLineEndings("`n")
    $provenanceInputs = @(
        'scripts/GeneratedOptionsProvenance.ps1',
        'scripts/Write-GeneratedOptionsProvenance.ps1'
    )
    foreach ($provenanceInput in $provenanceInputs) {
        if ($sourcePaths -notcontains $provenanceInput) {
            throw "Generated-options fingerprint omits provenance input '$provenanceInput'."
        }
    }
    $guardedAutoMergeDisableSteps = [regex]::Matches(
        $workflowContents,
        "(?ms)^      - name: Disable inherited auto-merge`r?`n" +
        "(?:(?!^      - name:).)*?gh pr list" +
        "(?:(?!^      - name:).)*?--json autoMergeRequest" +
        "(?:(?!^      - name:).)*?\.autoMergeRequest != null" +
        "(?:(?!^      - name:).)*?--disable-auto")
    if ($guardedAutoMergeDisableSteps.Count -ne 1) {
        throw 'Publication must guard auto-merge disabling on the current PR state.'
    }
    $linuxJobStart = $normalizedWorkflowContents.IndexOf("  generate:`n", [StringComparison]::Ordinal)
    $windowsJobStart = $normalizedWorkflowContents.IndexOf(
        "  generate-windows:`n",
        [StringComparison]::Ordinal)
    $reportJobStart = $normalizedWorkflowContents.IndexOf(
        "  report-scheduled-failure:`n",
        [StringComparison]::Ordinal)
    $publishJobStart = $normalizedWorkflowContents.IndexOf("  publish:`n", [StringComparison]::Ordinal)
    if ($linuxJobStart -lt 0 -or $windowsJobStart -le $linuxJobStart -or
        $publishJobStart -le $windowsJobStart -or $reportJobStart -le $publishJobStart) {
        throw 'Could not resolve generation job boundaries.'
    }

    $linuxJob = $normalizedWorkflowContents.Substring(
        $linuxJobStart,
        $windowsJobStart - $linuxJobStart)
    $windowsJob = $normalizedWorkflowContents.Substring(
        $windowsJobStart,
        $publishJobStart - $windowsJobStart)
    $publishJob = $normalizedWorkflowContents.Substring($publishJobStart, $reportJobStart - $publishJobStart)
    $disableIndex = $publishJob.IndexOf(
        '- name: Disable inherited auto-merge',
        [StringComparison]::Ordinal)
    $createPrIndex = $publishJob.IndexOf('- name: Create Pull Request', [StringComparison]::Ordinal)
    if ($disableIndex -lt 0 -or $createPrIndex -lt 0 -or $disableIndex -gt $createPrIndex) {
        throw 'Publication must disable inherited auto-merge before updating a PR.'
    }
    if ($linuxJob.Contains('gh pr merge') -or $windowsJob.Contains('gh pr merge')) {
        throw 'Read-only generation jobs must not change PR auto-merge state.'
    }
    $expectedConcurrencyGroup = "group: `${{ github.workflow }}-generated-refresh-`${{ matrix.tool }}"
    foreach ($job in @($linuxJob, $windowsJob)) {
        if (-not $job.Contains($expectedConcurrencyGroup, [StringComparison]::Ordinal) -or
            -not $job.Contains('cancel-in-progress: false', [StringComparison]::Ordinal) -or
            -not $job.Contains('queue: max', [StringComparison]::Ordinal)) {
            throw 'Generated refresh writes must queue and serialize per tool without cancelling active work.'
        }
    }
    if (-not $publishJob.Contains("group: `${{ github.workflow }}-generated-publication-`${{ matrix.tool }}") -or
        -not $publishJob.Contains('cancel-in-progress: false') -or -not $publishJob.Contains('queue: max')) {
        throw 'Publication writes must queue and serialize per tool without cancelling active work.'
    }
    if ($normalizedWorkflowContents -match '(?m)^concurrency:') {
        throw 'Workflow-level concurrency can evict unrelated pending full-refresh jobs.'
    }

    New-Item -ItemType Directory -Path $tempRoot | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $tempRoot '.github/workflows') | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator') | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $tempRoot 'src/ModularPipelines.Fake/Generated') | Out-Null
    Set-Content `
        -LiteralPath (Join-Path $tempRoot 'src/ModularPipelines.Fake/ModularPipelines.Fake.slnx') `
        -Value '<Solution />'
    Set-Content `
        -LiteralPath (Join-Path $tempRoot 'src/ModularPipelines.Fake/ModularPipelines.Fake.csproj') `
        -Value '<Project />'

    foreach ($sourcePath in Get-GeneratedOptionsSourcePath) {
        if ($sourcePath -eq 'tools/ModularPipelines.OptionsGenerator') {
            continue
        }

        $fullSourcePath = Join-Path $tempRoot $sourcePath
        New-Item -ItemType Directory -Path (Split-Path $fullSourcePath -Parent) -Force | Out-Null
        Set-Content -LiteralPath $fullSourcePath -Value "source: $sourcePath"
    }

    Set-Content -LiteralPath (Join-Path $tempRoot 'Directory.Build.props') `
        -Value '<Project><ItemGroup><PackageReference Include="Build.Package" /></ItemGroup></Project>'
    Set-Content -LiteralPath (Join-Path $tempRoot 'tools/Directory.Build.props') -Value '<Project />'
    $generatorProject = Join-Path $tempRoot `
        'tools/ModularPipelines.OptionsGenerator/src/ModularPipelines.OptionsGenerator/ModularPipelines.OptionsGenerator.csproj'
    New-Item -ItemType Directory -Path (Split-Path $generatorProject -Parent) -Force | Out-Null
    Set-Content -LiteralPath $generatorProject `
        -Value '<Project><ItemGroup><PackageReference Include="AngleSharp" /></ItemGroup></Project>'
    Set-TestCentralPackageVersions

    Set-Content `
        -LiteralPath (Join-Path $tempRoot '.github/workflows/generate-cli-options.yml') `
        -Value 'name: Generate CLI Options'
    Set-Content `
        -LiteralPath (Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator/Emitter.cs') `
        -Value 'using Legacy.CommandContext;'
    [ordered]@{
        formatVersion = 1
        toolName = 'fake'
        toolVersion = 'fake 1.2.3'
        commandTreeSha256 = '0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef'
    } | ConvertTo-Json | Set-Content `
        -LiteralPath (Join-Path $tempRoot 'src/ModularPipelines.Fake/Generated/Fake.CommandCoverage.json')
    Set-Content `
        -LiteralPath (Join-Path $tempRoot 'src/ModularPipelines.Fake/Options.Generated.cs') `
        -Value 'using Legacy.CommandContext;'
    Set-Content -LiteralPath $changeManifest -Value 'src/ModularPipelines.Fake/Options.Generated.cs'

    Invoke-Git $tempRoot init -b main
    # This short-lived fixture needs no detached maintenance writing during cleanup.
    Invoke-Git $tempRoot config maintenance.auto false
    Invoke-Git $tempRoot config gc.auto 0
    Invoke-Git $tempRoot config user.email test@example.com
    Invoke-Git $tempRoot config user.name 'Generated Options Test'
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m baseline
    $dispatchCommit = (git -C $tempRoot rev-parse HEAD).Trim()

    $missingProvenanceError = $null
    try {
        & $assertScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -Package ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -CurrentBase HEAD
    }
    catch {
        $missingProvenanceError = $_.Exception.Message
    }
    if ([string]::IsNullOrWhiteSpace($missingProvenanceError) -or
        -not $missingProvenanceError.Contains('no provenance', [StringComparison]::Ordinal)) {
        throw "Missing provenance did not produce a refresh diagnostic: $missingProvenanceError"
    }

    & $writeScript `
        -RepositoryRoot $tempRoot `
        -Tool fake `
        -PackageDirectory src/ModularPipelines.Fake `
        -NamespacePrefix Fake `
        -ChangeManifest $changeManifest
    & $stageScript -RepositoryRoot $tempRoot -ManifestPath $changeManifest
    $stagedPaths = @(git -C $tempRoot diff --cached --name-only)
    if ($stagedPaths -notcontains 'src/ModularPipelines.Fake/Generated/Fake.Generation.json') {
        throw 'Generation provenance was not staged from the change manifest.'
    }

    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m generated

    Assert-GeneratedManifestFreshness -RepositoryRoot $tempRoot

    $originalRevision = (git -C $tempRoot rev-parse HEAD).Trim()
    $originalFingerprint = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
    Set-TestCentralPackageVersions -TUnit '2.0.0'
    Invoke-Git $tempRoot add Directory.Packages.props
    Invoke-Git $tempRoot commit -m 'update unrelated test package'
    Assert-GeneratedManifestFreshness -RepositoryRoot $tempRoot
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -ne $originalFingerprint) {
        throw 'An unrelated test package changed the generator fingerprint.'
    }

    Set-Content -LiteralPath (Join-Path $tempRoot 'README.md') -Value 'unrelated change'
    Invoke-Git $tempRoot add README.md
    Invoke-Git $tempRoot commit -m unrelated
    & $assertScript `
        -RepositoryRoot $tempRoot `
        -Tool fake `
        -Package ModularPipelines.Fake `
        -NamespacePrefix Fake `
        -CurrentBase HEAD

    Set-TestCentralPackageVersions -AngleSharp '2.0.0' -TUnit '2.0.0'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -ne $originalFingerprint) {
        throw 'Uncommitted package versions affected the committed fingerprint.'
    }
    Invoke-Git $tempRoot add Directory.Packages.props
    Invoke-Git $tempRoot commit -m 'update central package version'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake -Revision $originalRevision) -ne
        $originalFingerprint) {
        throw 'Historical fingerprint used current package versions.'
    }

    $centralPackageError = $null
    try {
        Assert-GeneratedManifestFreshness -RepositoryRoot $tempRoot
    }
    catch {
        $centralPackageError = $_.Exception.Message
    }

    if ([string]::IsNullOrWhiteSpace($centralPackageError) -or
        -not $centralPackageError.Contains('are stale', [StringComparison]::Ordinal)) {
        throw "Central package change did not invalidate generated options: $centralPackageError"
    }

    $provenanceStep = [regex]::Match($publishJob,
        '(?ms)^      - name: Validate provenance and stage exact generated paths\n.*?^        run: \|\n(?<script>.*?)\n\n')
    if (-not $provenanceStep.Success) {
        throw 'Could not resolve the publication provenance step.'
    }
    if (-not $provenanceStep.Value.Contains('GENERATION_CREATE_PR: ${{ github.event.inputs.create-pr }}')) {
        throw 'Provenance validation must read the same create-pr input as publication.'
    }
    $validatePublication = [scriptblock]::Create($provenanceStep.Groups['script'].Value)
    $dispatchRef = 'refs/remotes/origin/dispatch'
    $publicationEnvironment = @{
        GITHUB_WORKSPACE = $tempRoot
        GENERATION_CREATE_PR = 'false'
        GENERATION_MANIFEST = $changeManifest
        GENERATION_MAX_FILE_BYTES = '5242880'
        GENERATION_PACKAGE = 'ModularPipelines.Fake'
        GENERATION_PREFIX = 'Fake'
        GENERATION_SOURCE_REF = 'dispatch'
        GENERATION_SOURCE_SHA = $dispatchCommit
        GENERATION_TOOL = 'fake'
    }
    $originalEnvironment = @{}
    Push-Location -LiteralPath $repositoryRoot
    try {
        foreach ($name in $publicationEnvironment.Keys) {
            $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $publicationEnvironment[$name])
        }
        Invoke-Git $tempRoot update-ref $dispatchRef $dispatchCommit
        Invoke-Git $tempRoot update-ref $dispatchRef ('0' * $dispatchCommit.Length) $dispatchCommit
        & $validatePublication

        Invoke-Git $tempRoot update-ref $dispatchRef HEAD
        foreach ($createPr in @('true', '')) {
            $env:GENERATION_CREATE_PR = $createPr
            $publicationError = $null
            try {
                & $validatePublication
            }
            catch {
                $publicationError = $_.Exception.Message
            }
            if ($publicationError -notlike "*are stale*current 'origin/dispatch'*") {
                throw "Publication did not reject stale options for create-pr='$createPr': $publicationError"
            }
        }
    }
    finally {
        Pop-Location
        foreach ($name in $originalEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($name, $originalEnvironment[$name])
        }
    }

    & $writeScript `
        -RepositoryRoot $tempRoot `
        -Tool fake `
        -PackageDirectory src/ModularPipelines.Fake `
        -NamespacePrefix Fake `
        -ChangeManifest $changeManifest
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'refresh after central package update'

    $beforeBuildPackage = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
    Set-TestCentralPackageVersions -AngleSharp '2.0.0' -TUnit '2.0.0' -BuildPackage '2.0.0'
    Invoke-Git $tempRoot add Directory.Packages.props
    Invoke-Git $tempRoot commit -m 'update shared build package'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -eq $beforeBuildPackage) {
        throw 'A shared build package change did not invalidate the generator fingerprint.'
    }
    & $writeScript `
        -RepositoryRoot $tempRoot `
        -Tool fake `
        -PackageDirectory src/ModularPipelines.Fake `
        -NamespacePrefix Fake `
        -ChangeManifest $changeManifest
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'refresh after shared build package update'

    Set-Content `
        -LiteralPath (Join-Path $tempRoot 'scripts/Write-GeneratedOptionsProvenance.ps1') `
        -Value '# updated provenance writer'
    Invoke-Git $tempRoot add scripts/Write-GeneratedOptionsProvenance.ps1
    Invoke-Git $tempRoot commit -m 'update provenance writer'

    $provenanceWriterError = $null
    try {
        & $assertScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -Package ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -CurrentBase HEAD
    }
    catch {
        $provenanceWriterError = $_.Exception.Message
    }

    if ([string]::IsNullOrWhiteSpace($provenanceWriterError) -or
        -not $provenanceWriterError.Contains('are stale', [StringComparison]::Ordinal)) {
        throw "Provenance writer change did not invalidate generated options: $provenanceWriterError"
    }

    $coveragePath = Join-Path $tempRoot 'src/ModularPipelines.Fake/Generated/Fake.CommandCoverage.json'
    $validCoverage = Get-Content -LiteralPath $coveragePath -Raw
    $invalidCoverage = $validCoverage | ConvertFrom-Json
    $invalidCoverage.PSObject.Properties.Remove('toolVersion')
    $invalidCoverage | ConvertTo-Json | Set-Content -LiteralPath $coveragePath
    $missingCommandMetadataError = $null
    try {
        & $writeScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -PackageDirectory src/ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -ChangeManifest $changeManifest
    }
    catch {
        $missingCommandMetadataError = $_.Exception.Message
    }
    Set-Content -LiteralPath $coveragePath -Value $validCoverage
    if ([string]::IsNullOrWhiteSpace($missingCommandMetadataError) -or
        -not $missingCommandMetadataError.Contains('incomplete command metadata', [StringComparison]::Ordinal)) {
        throw "Missing coverage metadata was accepted by the provenance writer: $missingCommandMetadataError"
    }

    $invalidCoverage = $validCoverage | ConvertFrom-Json
    $invalidCoverage.commandTreeSha256 = 'not-a-sha256'
    $invalidCoverage | ConvertTo-Json | Set-Content -LiteralPath $coveragePath
    $malformedCommandMetadataError = $null
    try {
        & $writeScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -PackageDirectory src/ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -ChangeManifest $changeManifest
    }
    catch {
        $malformedCommandMetadataError = $_.Exception.Message
    }
    Set-Content -LiteralPath $coveragePath -Value $validCoverage
    if ([string]::IsNullOrWhiteSpace($malformedCommandMetadataError) -or
        -not $malformedCommandMetadataError.Contains('invalid command tree SHA-256', [StringComparison]::Ordinal)) {
        throw "Malformed coverage metadata was accepted by the provenance writer: $malformedCommandMetadataError"
    }

    & $writeScript `
        -RepositoryRoot $tempRoot `
        -Tool fake `
        -PackageDirectory src/ModularPipelines.Fake `
        -NamespacePrefix Fake `
        -ChangeManifest $changeManifest
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'refresh after provenance writer update'

    $provenancePath = Join-Path $tempRoot 'src/ModularPipelines.Fake/Generated/Fake.Generation.json'
    $validProvenance = Get-Content -LiteralPath $provenancePath -Raw
    $invalidProvenance = $validProvenance | ConvertFrom-Json
    $invalidProvenance.PSObject.Properties.Remove('commandTreeSha256')
    $invalidProvenance | ConvertTo-Json | Set-Content -LiteralPath $provenancePath
    $invalidProvenanceError = $null
    try {
        & $assertScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -Package ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -CurrentBase HEAD
    }
    catch {
        $invalidProvenanceError = $_.Exception.Message
    }
    Set-Content -LiteralPath $provenancePath -Value $validProvenance
    if ([string]::IsNullOrWhiteSpace($invalidProvenanceError) -or
        -not $invalidProvenanceError.Contains('incomplete command metadata', [StringComparison]::Ordinal)) {
        throw "Incomplete provenance metadata passed freshness validation: $invalidProvenanceError"
    }

    $invalidCoverage = $validCoverage | ConvertFrom-Json
    $invalidCoverage.commandTreeSha256 = ''
    $invalidCoverage | ConvertTo-Json | Set-Content -LiteralPath $coveragePath
    $invalidCoverageError = $null
    try {
        & $assertScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -Package ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -CurrentBase HEAD
    }
    catch {
        $invalidCoverageError = $_.Exception.Message
    }
    Set-Content -LiteralPath $coveragePath -Value $validCoverage
    if ([string]::IsNullOrWhiteSpace($invalidCoverageError) -or
        -not $invalidCoverageError.Contains('incomplete command metadata', [StringComparison]::Ordinal)) {
        throw "Incomplete coverage metadata passed freshness validation: $invalidCoverageError"
    }

    Set-Content `
        -LiteralPath (Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator/Emitter.cs') `
        -Value 'using ModularPipelines.Context;'
    Invoke-Git $tempRoot add tools/ModularPipelines.OptionsGenerator/Emitter.cs
    Invoke-Git $tempRoot commit -m 'update generator import'

    $staleError = $null
    try {
        & $assertScript `
            -RepositoryRoot $tempRoot `
            -Tool fake `
            -Package ModularPipelines.Fake `
            -NamespacePrefix Fake `
            -CurrentBase HEAD
    }
    catch {
        $staleError = $_.Exception.Message
    }

    if ([string]::IsNullOrWhiteSpace($staleError) -or
        -not $staleError.Contains('are stale', [StringComparison]::Ordinal) -or
        -not $staleError.Contains('do not rebase old generated commits', [StringComparison]::Ordinal)) {
        throw "Generator import change did not produce the expected stale-snapshot diagnostic: $staleError"
    }

    $manifestPaths = @(Get-Content -LiteralPath $changeManifest)
    if ($manifestPaths -notcontains 'src/ModularPipelines.Fake/Generated/Fake.Generation.json') {
        throw 'Generation provenance was not added to the change manifest.'
    }

    $beforeSettings = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
    $centralPath = Join-Path $tempRoot 'Directory.Packages.props'
    (Get-Content -LiteralPath $centralPath -Raw).Replace(
        '<ManagePackageVersionsCentrally>true', '<ManagePackageVersionsCentrally>false') |
        Set-Content -LiteralPath $centralPath
    Invoke-Git $tempRoot add Directory.Packages.props
    Invoke-Git $tempRoot commit -m 'change central package management settings'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -eq $beforeSettings) {
        throw 'Central package management settings were omitted from the fingerprint.'
    }

    foreach ($pinningLocation in @('central', 'shared')) {
        $sharedPinning = if ($pinningLocation -eq 'shared') {
            '<PropertyGroup><CentralPackageTransitivePinningEnabled>true</CentralPackageTransitivePinningEnabled></PropertyGroup>'
        } else { '' }
        Set-Content -LiteralPath (Join-Path $tempRoot 'tools/Directory.Build.props') `
            -Value "<Project>$sharedPinning</Project>"
        Set-TestCentralPackageVersions -TransitivePinning:($pinningLocation -eq 'central')
        Invoke-Git $tempRoot add .
        Invoke-Git $tempRoot commit -m "enable $pinningLocation transitive pinning"
        $beforePinningUpdate = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
        Set-TestCentralPackageVersions -TUnit '2.0.0' -TransitivePinning:($pinningLocation -eq 'central')
        Invoke-Git $tempRoot add Directory.Packages.props
        Invoke-Git $tempRoot commit -m 'update potentially pinned dependency'
        if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -eq $beforePinningUpdate) {
            throw "$pinningLocation transitive pinning ignored a central version update."
        }
    }

    foreach ($referenceType in @('GlobalPackageReference', 'PackageReference')) {
        Set-Content -LiteralPath (Join-Path $tempRoot 'Directory.Build.props') `
            -Value ('<Project><ItemGroup><{0} Include="Build.Package" /></ItemGroup></Project>' -f $referenceType)
        Invoke-Git $tempRoot add .
        Invoke-Git $tempRoot commit -m "use $referenceType build dependency"
        foreach ($removal in @('conditional-item', 'conditional-group', 'unconditional')) {
            $removeItem = '<{0} Remove="Build.Package" />' -f $referenceType
            $itemGroup = switch ($removal) {
                'conditional-item' { '<ItemGroup><{0} Remove="Build.Package" Condition="false" /></ItemGroup>' -f $referenceType }
                'conditional-group' { "<ItemGroup Condition=`"false`">$removeItem</ItemGroup>" }
                'unconditional' { "<ItemGroup>$removeItem</ItemGroup>" }
            }
            Set-Content -LiteralPath (Join-Path $tempRoot 'tools/Directory.Build.props') -Value "<Project>$itemGroup</Project>"
            Set-TestCentralPackageVersions
            Invoke-Git $tempRoot add .
            Invoke-Git $tempRoot commit -m "apply $removal $referenceType removal"
            $beforeRemovalUpdate = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
            Set-TestCentralPackageVersions -BuildPackage '2.0.0'
            Invoke-Git $tempRoot add Directory.Packages.props
            Invoke-Git $tempRoot commit -m 'update removed package version'
            $versionChanged = (Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -ne $beforeRemovalUpdate
            if ($versionChanged -ne ($removal -ne 'unconditional')) {
                throw "Incorrect invalidation after $removal $referenceType removal."
            }
        }
    }

    Set-Content -LiteralPath $generatorProject `
        -Value '<Project><ItemGroup><PackageReference Include="AngleSharp" /><PackageReference Include="Build.Package" /></ItemGroup></Project>'
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'reinclude removed package in executable'
    $beforeReincludedUpdate = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
    Set-TestCentralPackageVersions -BuildPackage '3.0.0'
    Invoke-Git $tempRoot add Directory.Packages.props
    Invoke-Git $tempRoot commit -m 'update reincluded package version'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -eq $beforeReincludedUpdate) {
        throw 'Reincluded package version was ignored after a prior removal.'
    }
    Set-Content -LiteralPath $generatorProject `
        -Value '<Project><ItemGroup><PackageReference Include="AngleSharp" /></ItemGroup></Project>'
    foreach ($includedType in @('PackageReference', 'GlobalPackageReference')) {
        $removedType = if ($includedType -eq 'PackageReference') { 'GlobalPackageReference' } else { 'PackageReference' }
        Set-Content -LiteralPath (Join-Path $tempRoot 'Directory.Build.props') `
            -Value ('<Project><ItemGroup><{0} Include="Build.Package" /></ItemGroup></Project>' -f $includedType)
        Set-Content -LiteralPath (Join-Path $tempRoot 'tools/Directory.Build.props') `
            -Value ('<Project><ItemGroup><{0} Remove="Build.Package" /></ItemGroup></Project>' -f $removedType)
        Set-TestCentralPackageVersions
        Invoke-Git $tempRoot add .
        Invoke-Git $tempRoot commit -m "remove $removedType while $includedType remains"
        $beforeCrossTypeUpdate = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
        Set-TestCentralPackageVersions -BuildPackage '2.0.0'
        Invoke-Git $tempRoot add Directory.Packages.props
        Invoke-Git $tempRoot commit -m 'update dependency retained by another item type'
        if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -eq $beforeCrossTypeUpdate) {
            throw "$removedType removal discarded an active $includedType dependency."
        }
    }
    Set-Content -LiteralPath (Join-Path $tempRoot 'Directory.Build.props') `
        -Value '<Project><ItemGroup><PackageReference Include="Build.Package" /></ItemGroup></Project>'
    Set-Content -LiteralPath (Join-Path $tempRoot 'tools/Directory.Build.props') -Value '<Project />'
    Set-TestCentralPackageVersions
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'restore package filtering'
    $beforeReferenceRevision = (git -C $tempRoot rev-parse HEAD).Trim()
    $beforeReferenceFingerprint = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
    Set-Content -LiteralPath $generatorProject `
        -Value '<Project><ItemGroup><PackageReference Include="$(GeneratorPackage)" /></ItemGroup></Project>'
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'use computed generator package name'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake -Revision $beforeReferenceRevision) -ne
        $beforeReferenceFingerprint) {
        throw 'Historical fingerprint used current package references.'
    }
    $beforeComputedUpdate = Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake
    Set-TestCentralPackageVersions -TUnit '2.0.0'
    Invoke-Git $tempRoot add Directory.Packages.props
    Invoke-Git $tempRoot commit -m 'update potentially computed dependency'
    if ((Get-GeneratedOptionsSourceFingerprint -RepositoryRoot $tempRoot -Tool fake) -eq $beforeComputedUpdate) {
        throw 'A computed package name allowed unsafe central version filtering.'
    }

    # Scoped fingerprints: each tool's snapshots depend on shared generator sources and
    # its own scraper and overrides, not on other tools' files or generator tests.
    $generatorSource = Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator/src/ModularPipelines.OptionsGenerator'
    $cliScrapers = Join-Path $generatorSource 'Scrapers/Cli'
    New-Item -ItemType Directory -Path $cliScrapers, (Join-Path $generatorSource 'TypeOverrides') -Force | Out-Null
    $generatorTests = Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator/src/ModularPipelines.OptionsGenerator.Tests'
    New-Item -ItemType Directory -Path $generatorTests -Force | Out-Null
    function Set-TestScraper([string]$Name, [string]$Tool, [string]$Body = '') {
        Set-Content -LiteralPath (Join-Path $cliScrapers "${Name}CliScraper.cs") -Value @"
namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;

internal sealed class ${Name}CliScraper : CliScraperBase
{
    public override string ToolName => "$Tool";
$Body
    private sealed class Section;
}
"@
    }
    Set-TestScraper Fake fake
    Set-TestScraper Other other
    Set-Content -LiteralPath (Join-Path $cliScrapers 'CliScraperBase.cs') `
        -Value "namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;`n`ninternal abstract class CliScraperBase;"
    Set-Content -LiteralPath (Join-Path $generatorSource 'OptionsGeneratorCommand.cs') -Value @'
namespace ModularPipelines.OptionsGenerator;

internal static class OptionsGeneratorCommand
{
    static void Register(IServiceCollection services)
    {
        services.AddSingleton<ICliScraper, FakeCliScraper>();
        services.AddSingleton<ICliScraper>(provider => new OtherCliScraper(provider.GetRequiredService<ILogger<OtherCliScraper>>()));
    }
}
'@
    Set-Content -LiteralPath (Join-Path $cliScrapers 'OtherSectionParser.cs') `
        -Value "namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;`n`ninternal static class OtherSectionParser;"
    # `Other` must not claim a helper whose name only starts with the same letters.
    Set-Content -LiteralPath (Join-Path $cliScrapers 'Otherwise.cs') `
        -Value "namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;`n`ninternal static class Otherwise;"
    # Culture-aware and ordinal collation order these names differently.
    foreach ($name in 'Sort_b.cs', 'Sort-b.cs', 'SortB.cs') {
        Set-Content -LiteralPath (Join-Path $generatorSource $name) -Value "// $name"
    }
    Set-Content -LiteralPath (Join-Path $generatorSource 'TypeOverrides/fake.json') -Value '{}'
    Set-Content -LiteralPath (Join-Path $generatorSource 'TypeOverrides/other.json') -Value '{}'
    Set-Content -LiteralPath (Join-Path $generatorTests 'OtherCliScraperTests.cs') -Value 'class OtherCliScraperTests { OtherCliScraper s; }'
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'add scoped generator sources'
    & $writeScript `
        -RepositoryRoot $tempRoot `
        -Tool fake `
        -PackageDirectory src/ModularPipelines.Fake `
        -NamespacePrefix Fake `
        -ChangeManifest $changeManifest
    Invoke-Git $tempRoot add .
    Invoke-Git $tempRoot commit -m 'record scoped provenance'
    Assert-GeneratedManifestFreshness -RepositoryRoot $tempRoot

    $scopedProvenance = Get-Content -LiteralPath $provenancePath -Raw | ConvertFrom-Json
    $scopedEntries = @(Get-GeneratedOptionsSourceEntry -RepositoryRoot $tempRoot -Tool fake)
    $ordinalEntries = [string[]]$scopedEntries.Clone()
    [Array]::Sort($ordinalEntries, [StringComparer]::Ordinal)
    if (($scopedEntries -join "`n") -cne ($ordinalEntries -join "`n")) {
        throw 'Fingerprint entries are not in ordinal order, so the hash could depend on culture.'
    }
    if ($scopedProvenance.formatVersion -ne 2) {
        throw 'The provenance writer did not record format 2.'
    }
    # Unchanged inputs must reproduce byte-identical provenance on a later commit.
    $recordedProvenance = Get-Content -LiteralPath $provenancePath -Raw
    Set-Content -LiteralPath (Join-Path $tempRoot 'README.md') -Value 'later unrelated change'
    Invoke-Git $tempRoot add README.md
    Invoke-Git $tempRoot commit -m 'later unrelated change'
    & $writeScript -RepositoryRoot $tempRoot -Tool fake -PackageDirectory src/ModularPipelines.Fake -NamespacePrefix Fake -ChangeManifest $changeManifest
    if ((Get-Content -LiteralPath $provenancePath -Raw) -ne $recordedProvenance) {
        throw 'Regenerating with unchanged generator inputs changed the provenance file.'
    }

    $unaffected = @(
        @{ Path = "$generatorTests/OtherCliScraperTests.cs"; Value = 'class OtherCliScraperTests { }'; Reason = 'a generator test' }
        @{ Path = (Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator/README.md'); Value = 'docs'; Reason = 'generator documentation' }
        @{ Path = (Join-Path $generatorSource 'PublicAPI.Unshipped.txt'); Value = 'X'; Reason = 'a public API baseline' }
        @{ Path = (Join-Path $cliScrapers 'OtherCliScraper.cs'); Value = $null; Reason = "another tool's scraper" }
        @{ Path = (Join-Path $generatorSource 'TypeOverrides/other.json'); Value = '{ "x": 1 }'; Reason = "another tool's overrides" }
        @{ Path = (Join-Path $cliScrapers 'OtherSectionParser.cs'); Value = 'namespace ModularPipelines.OptionsGenerator.Scrapers.Cli; internal static class OtherSectionParser { }'; Reason = "another tool's scraper helper" }
    )
    foreach ($change in $unaffected) {
        if ($null -eq $change.Value) { Set-TestScraper Other other '    private int changed;' }
        else { Set-Content -LiteralPath $change.Path -Value $change.Value }
        Invoke-Git $tempRoot add .
        Invoke-Git $tempRoot commit -m "change $($change.Reason)"
        try { Assert-GeneratedManifestFreshness -RepositoryRoot $tempRoot }
        catch { throw "Changing $($change.Reason) made another tool's snapshot stale: $($_.Exception.Message)" }
    }

    $affected = @(
        @{ Reason = "the tool's own scraper"; Path = 'Scrapers/Cli/FakeCliScraper.cs'; Apply = { Set-TestScraper Fake fake '    private int changed;' } }
        @{ Reason = "the tool's own overrides"; Path = 'TypeOverrides/fake.json'; Apply = { Set-Content -LiteralPath (Join-Path $generatorSource 'TypeOverrides/fake.json') -Value '{ "x": 1 }' } }
        @{ Reason = 'a shared scraper base'; Path = 'Scrapers/Cli/CliScraperBase.cs'; Apply = { Add-Content -LiteralPath (Join-Path $cliScrapers 'CliScraperBase.cs') -Value '// changed' } }
        @{ Reason = 'a helper that only shares a name prefix'; Path = 'Scrapers/Cli/Otherwise.cs'; Apply = { Add-Content -LiteralPath (Join-Path $cliScrapers 'Otherwise.cs') -Value '// changed' } }
        # Once another scraper uses OtherCliScraper, it is shared, and its changes reach every tool.
        @{ Reason = "a scraper that another scraper uses"; Path = 'Scrapers/Cli/OtherCliScraper.cs'; Apply = {
                Set-TestScraper Fake fake '    private OtherCliScraper inner;'
                Invoke-Git $tempRoot add .
                Invoke-Git $tempRoot commit -m 'use other scraper from fake'
                & $writeScript -RepositoryRoot $tempRoot -Tool fake -PackageDirectory src/ModularPipelines.Fake -NamespacePrefix Fake -ChangeManifest $changeManifest
                Invoke-Git $tempRoot add .
                Invoke-Git $tempRoot commit -m 'make other scraper shared'
                Set-TestScraper Other other '    private int changedAgain;'
            } }
    )
    foreach ($change in $affected) {
        & $change.Apply
        Invoke-Git $tempRoot add .
        Invoke-Git $tempRoot commit -m "change $($change.Reason)"
        $scopedError = $null
        try { Assert-GeneratedManifestFreshness -RepositoryRoot $tempRoot }
        catch { $scopedError = $_.Exception.Message }
        $expectedPath = "tools/ModularPipelines.OptionsGenerator/src/ModularPipelines.OptionsGenerator/$($change.Path)"
        if ([string]::IsNullOrWhiteSpace($scopedError) -or -not $scopedError.Contains('are stale', [StringComparison]::Ordinal) -or
            -not $scopedError.Contains($expectedPath, [StringComparison]::Ordinal)) {
            throw "Changing $($change.Reason) did not report a stale snapshot naming '$expectedPath': $scopedError"
        }
        & $writeScript -RepositoryRoot $tempRoot -Tool fake -PackageDirectory src/ModularPipelines.Fake -NamespacePrefix Fake -ChangeManifest $changeManifest
        Invoke-Git $tempRoot add .
        Invoke-Git $tempRoot commit -m "refresh after $($change.Reason)"
    }

    # The publish job imports freshly generated provenance uncommitted on top of its source
    # checkout, while the base branch may have moved on. The diagnostic must find that
    # checkout as the snapshot's source and list the inputs changed since then.
    $publishBaseline = (git -C $tempRoot rev-parse HEAD).Trim()
    $emitterPath = Join-Path $tempRoot 'tools/ModularPipelines.OptionsGenerator/Emitter.cs'
    Set-Content -LiteralPath $emitterPath -Value 'using ModularPipelines.Generation;'
    Invoke-Git $tempRoot add tools/ModularPipelines.OptionsGenerator/Emitter.cs
    Invoke-Git $tempRoot commit -m 'generator change the publish run generated from'
    $generationSource = (git -C $tempRoot rev-parse HEAD).Trim()
    Set-Content -LiteralPath $emitterPath -Value 'using ModularPipelines.Later;'
    Invoke-Git $tempRoot add tools/ModularPipelines.OptionsGenerator/Emitter.cs
    Invoke-Git $tempRoot commit -m 'base branch moves on during publication'
    Invoke-Git $tempRoot update-ref refs/heads/moved-base HEAD
    Invoke-Git $tempRoot reset --hard $generationSource
    & $writeScript -RepositoryRoot $tempRoot -Tool fake -PackageDirectory src/ModularPipelines.Fake -NamespacePrefix Fake -ChangeManifest $changeManifest
    foreach ($explicitSource in @($null, $generationSource)) {
        $publishError = $null
        $sourceArguments = if ($explicitSource) { @{ SourceRevision = $explicitSource } } else { @{} }
        try {
            & $assertScript -RepositoryRoot $tempRoot -Tool fake -Package ModularPipelines.Fake -NamespacePrefix Fake `
                -CurrentBase moved-base @sourceArguments
        }
        catch { $publishError = $_.Exception.Message }
        $expectedChange = "Changed inputs since $($generationSource): tools/ModularPipelines.OptionsGenerator/Emitter.cs."
        if ([string]::IsNullOrWhiteSpace($publishError) -or
            -not $publishError.Contains('are stale', [StringComparison]::Ordinal) -or
            -not $publishError.Contains($expectedChange, [StringComparison]::Ordinal)) {
            throw "Uncommitted publish provenance (source revision '$explicitSource') did not list changed inputs: $publishError"
        }
    }
    Invoke-Git $tempRoot reset --hard $publishBaseline
    & git -C $tempRoot update-ref -d refs/heads/moved-base
    if ($LASTEXITCODE -ne 0) { throw 'Could not delete moved-base.' }

    $legacyProvenance = Get-Content -LiteralPath $provenancePath -Raw | ConvertFrom-Json
    $legacyProvenance.formatVersion = 1
    $legacyProvenance | ConvertTo-Json | Set-Content -LiteralPath $provenancePath
    $legacyError = $null
    try { & $assertScript -RepositoryRoot $tempRoot -Tool fake -Package ModularPipelines.Fake -NamespacePrefix Fake -CurrentBase HEAD }
    catch { $legacyError = $_.Exception.Message }
    if ([string]::IsNullOrWhiteSpace($legacyError) -or -not $legacyError.Contains('provenance format 1', [StringComparison]::Ordinal)) {
        throw "Whole-generator provenance passed the scoped freshness check: $legacyError"
    }

    Write-Host 'Generated options provenance tests passed.'
}
catch {
    $assertionError = $_
    throw
}
finally {
    Remove-GeneratedOptionsProvenanceTestArtifacts -LiteralPath @($tempRoot, $changeManifest) `
        -AssertionError $assertionError
}
