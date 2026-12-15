#!/usr/bin/env pwsh
<#
.SYNOPSIS
Writes a restore-only solution for Impact, including projects missing from hand-maintained solutions.
.DESCRIPTION
Use an output path outside the checkout so the plan excludes the temporary solution.
Impact follows project references and MSBuild items. Declare runtime dependencies
in tunit.impact.json so a cold checkout can select projects without discovering tests.
.EXAMPLE
$solution = Join-Path ([IO.Path]::GetTempPath()) 'impact.slnx'
./scripts/New-ImpactSolution.ps1 -Path $solution
& scripts/Invoke-AgentDotNet.ps1 -DotNetArguments @('restore', $solution, '-p:Configuration=Release', '-m:1')
& scripts/Invoke-AgentDotNet.ps1 -SingleNode -DotNetArguments @('build', 'test/ModularPipelines.TestsForTests', '-c', 'Release', '--no-restore')
$hostDll = 'test/ModularPipelines.TestsForTests/bin/Release/net11.0/ModularPipelines.TestsForTests.dll'
& scripts/Invoke-AgentDotNet.ps1 -DotNetArguments @($hostDll, 'impact', '--action', 'explain', '--configuration', 'Release', '--base', 'origin/main')

Use --base HEAD for working tree edits. Run a selected TUnit project through the guard
with test --project <path> -c Release --impact --base origin/main --impact-explain.
TestsForTests deliberately fails when run directly. Its parent suite verifies that report.
The template needs package substitution and runs through the template smoke check.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Path)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
# Match Impact's working tree, including new projects and excluding unstaged deletions.
$paths = git -C $root ls-files -z --cached --others --exclude-standard --deduplicate -- `
    ':(icase)*.csproj' ':(icase)*.vbproj' ':(icase)*.fsproj' `
    ':!src/ModularPipelines.Templates/templates/**' ':(exclude,icase)**/*.Vsix.csproj'
if ($LASTEXITCODE -ne 0 -or !$paths) { throw 'Could not enumerate projects for Impact restore.' }
$outputPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
$outputDirectory = Split-Path -LiteralPath $outputPath
$solution = [xml]'<Solution />'
foreach ($project in $paths.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
    $file = Join-Path $root $project
    if (![IO.File]::Exists($file)) { continue }
    $element = $solution.CreateElement('Project')
    $element.SetAttribute('Path', [IO.Path]::GetRelativePath($outputDirectory, $file))
    $null = $solution.DocumentElement.AppendChild($element)
}
if (!$solution.DocumentElement.HasChildNodes) { throw 'No projects found for Impact restore.' }
$solution.Save($outputPath)
