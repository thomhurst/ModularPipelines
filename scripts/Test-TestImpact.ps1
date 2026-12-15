#!/usr/bin/env pwsh
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$plan = New-TemporaryFile
$output = New-TemporaryFile

function Get-ImpactRoutes([string[]]$Projects, [string[]]$Paths, [string]$Event = 'pull_request') {
    $entries = @(foreach ($project in $Projects) {
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        @{
            version = 1
            project = $project
            isTest = $name -like '*.UnitTests'
            buildOnly = $false
        }
    })
    ConvertTo-Json -InputObject $entries | Set-Content $plan
    Clear-Content $output
    $null = & "$PSScriptRoot/Resolve-FullPipelineValidation.ps1" -EventName $Event -ChangedPath $Paths `
        -ImpactPath $plan -GitHubOutput $output 6>$null
    $routes = @{}
    foreach ($line in Get-Content $output) {
        $key, $value = $line -split '=', 2
        $routes[$key] = $value
    }
    $routes.matrix = ($routes.integration_matrix | ConvertFrom-Json).include
    return $routes
}

$restoreRepo = [IO.Directory]::CreateTempSubdirectory()
try {
    git init -q $restoreRepo.FullName
    if ($LASTEXITCODE) { throw 'Could not initialize the Impact fixture.' }
    $scripts = New-Item -ItemType Directory -Path "$restoreRepo/scripts"
    Copy-Item "$PSScriptRoot/New-ImpactSolution.ps1" $scripts
    Push-Location $restoreRepo.FullName
    try {
        Set-Content .gitignore 'Ignored.csproj'
        'Café.Tests.csproj', 'Old.vbproj' | ForEach-Object { Set-Content $_ '<Project />' }
        git add -- Café.Tests.csproj Old.vbproj
        if ($LASTEXITCODE) { throw 'Could not stage the Impact fixture.' }
        Rename-Item Old.vbproj 'New Name.vbproj'
        Set-Content Ignored.csproj '<Project />'
        & ./scripts/New-ImpactSolution.ps1 -Path impact.slnx
        $projects = ([xml](Get-Content impact.slnx -Raw)).Solution.Project
        $names = $projects | ForEach-Object { $_.Path.Normalize() } | Sort-Object
        if (($names -join ',') -ne 'Café.Tests.csproj,New Name.vbproj') {
            throw "Incorrect Impact restore inventory: $names"
        }
    }
    finally {
        Pop-Location
    }

    $python = 'test/ModularPipelines.Python.UnitTests/ModularPipelines.Python.UnitTests.csproj'
    $distributed = 'test/ModularPipelines.Distributed.UnitTests/ModularPipelines.Distributed.UnitTests.csproj'
    $fixture = 'test/ModularPipelines.TestsForTests/ModularPipelines.TestsForTests.csproj'
    $smoke = 'test/ModularPipelines.Distributed.SmokeTests/ModularPipelines.Distributed.SmokeTests.csproj'
    $build = 'test/ModularPipelines.Build.UnitTests/ModularPipelines.Build.UnitTests.csproj'
    $routes = Get-ImpactRoutes @($python, $distributed, $fixture, $build, $smoke) @('src/ModularPipelines.Python/File.cs')
    if ($routes.run_full_pipeline -ne 'false' -or $routes.run_distributed_template -ne 'true' -or
        $routes.matrix.Count -ne 2 -or $python -notin $routes.matrix.test_project -or
        $distributed -notin $routes.matrix.test_project -or $routes.impact_tests -notlike '*ModularPipelines.Build.UnitTests.csproj*') {
        throw 'Expected direct and transitive test execution once each, with dedicated fixtures and tooling kept separate.'
    }
    $routes = Get-ImpactRoutes @($fixture, 'test/ModularPipelines.DotNet.UnitTests/ModularPipelines.DotNet.UnitTests.csproj') @($fixture)
    if ($routes.impact_tests -ne 'ModularPipelines.DotNet.UnitTests.csproj') {
        throw 'Only runnable consumers should enter the test selection.'
    }
    $routes = Get-ImpactRoutes @($build) @('src/ModularPipelines.Python/ModularPipelines.Python.slnx')
    if ($routes.matrix.Count -ne 1 -or $routes.matrix[0].test_project -or !$routes.matrix[0].build_target) {
        throw 'A solution build must not schedule a suite outside the Impact plan.'
    }
    $routes = Get-ImpactRoutes @($python) @('src/ModularPipelines/Engine.cs', $python)
    if ($routes.run_full_pipeline -ne 'true' -or $routes.matrix[0].test_project -or
        $routes.impact_tests -ne 'ModularPipelines.Python.UnitTests.csproj') {
        throw 'The distributed pipeline must own selected suites when the full build runs.'
    }
    foreach ($event in 'schedule', 'release', 'workflow_dispatch') {
        $routes = Get-ImpactRoutes @($python) @() $event
        if ($routes.impact_tests -ne '*' -or $routes.run_full_pipeline -ne 'true') {
            throw "Impact narrowed a $event run."
        }
    }
    foreach ($invalid in '[]', '{}', '[{"version":2}]', 'invalid') {
        Set-Content $plan $invalid
        $rejected = $false
        try { & "$PSScriptRoot/Read-TestImpact.ps1" -Path $plan | Out-Null } catch { $rejected = $true }
        if (!$rejected) { throw "Accepted invalid plan $invalid." }
    }

    $config = Get-Content "$root/tunit.impact.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($component in $config.components.Values) {
        foreach ($path in @($component.projects) + @($component.tests)) {
            if ($path -and !(Test-Path -LiteralPath "$root/$path" -PathType Leaf)) {
                throw "Stale Impact link to $path."
            }
        }
    }
}
finally {
    $restoreRepo.Delete($true)
    Remove-Item $plan, $output
}
Write-Host 'Impact routing tests passed.'
