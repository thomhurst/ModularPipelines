using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Kevlar;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModularPipelines;
using ModularPipelines.Attributes;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Build.Settings;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Distributed;
using ModularPipelines.DotNet.Enums;
using ModularPipelines.DotNet.Options;
using ModularPipelines.DotNet.Parsers.Trx;
using ModularPipelines.Enums;
using ModularPipelines.FileSystem;
using ModularPipelines.Logging;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using Spectre.Console;

namespace ModularPipelines.Build.Modules.UnitTests;

/// <summary>
/// Runs a unit test project and renders its failures and skipped tests as structured output.
/// </summary>
/// <remarks>
/// A standalone run tests the outputs of <see cref="BuildSolutionsModule"/>. In a distributed
/// run each module builds its own projects on the worker that claims it, so workers build
/// in parallel instead of waiting for one runner to build every solution.
/// </remarks>
[DependsOn<NugetVersionGeneratorModule>]
[RunIf<ModularPipelines.OnLinux>]
[RequiresCapability("linux")]
[RequiresCapability(DistributedBuildConfiguration.TestRunnerCapability)]
[ExecutionHint(ExecutionHint.CpuBound)]
public abstract partial class RunUnitTestModule(IOptions<PipelineSettings> pipelineSettings) : Module<CommandResult>
{
    private const int MaximumFailuresToDisplay = 10;
    private const int MaximumFailureMessageLength = 500;
    private const int MaximumFailureMessageLines = 3;
    private const string HangDumpFileName = "hangdump-{pname}-{pid}-{time}.dmp";
    private const string TrxFileName = "test-results.trx";
    private static readonly TimeSpan ReportingTimeout = TimeSpan.FromSeconds(10);

    protected abstract string TestProjectFileName { get; }

    internal string ProjectFileName => TestProjectFileName;

    /// <summary>
    /// Gets the projects this module builds before running its tests, when it builds its own.
    /// </summary>
    internal virtual IReadOnlyList<string> BuildProjectFileNames => [ProjectFileName];

    private protected PipelineSettings Settings => pipelineSettings.Value;

    protected override void Configure(ModuleConfigurationBuilder module) => module
        .WithShield(Shield.Retry(0))
        .DependsOnIf<BuildSolutionsModule>(!Settings.ModulesBuildTheirProjects);

    protected override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        var repositoryInfo = await context.Tools.Git.Information.GetInfoAsync(cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Git repository information is unavailable.");
        if (Settings.ModulesBuildTheirProjects)
        {
            await BuildProjectsAsync(context, repositoryInfo.Root, cancellationToken).ConfigureAwait(false);
        }

        var testProject = FindProject(repositoryInfo.Root, TestProjectFileName);
        // Static instrumentation of large generated assemblies can outlast MTP's startup
        // handshake timeout. Dynamic instrumentation is supported on our Linux x64 runners;
        // other architectures retain the collector's default instrumentation settings.
        string[] coverageArguments;
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            coverageArguments =
            [
                "--coverage",
                "--coverage-output-format",
                "cobertura",
                "--coverage-settings",
                repositoryInfo.Root.GetFile("test/coverage-linux-x64.config").Path,
            ];
        }
        else
        {
            coverageArguments = ["--coverage", "--coverage-output-format", "cobertura"];
        }

        return await RunTestProjectAsync(
            context,
            testProject,
            pipelineSettings.Value.TestFramework,
            coverageArguments,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task BuildProjectsAsync(IModuleContext context, FolderPath repositoryRoot, CancellationToken cancellationToken)
    {
        var packageVersion = await context.GetModule<NugetVersionGeneratorModule>();
        var projects = BuildProjectFileNames.Select(name => FindProject(repositoryRoot, name).Path).ToArray();
        await context.Services.GetRequiredService<ModuleBuildLock>().RunAsync(
            async () =>
            {
                foreach (var project in projects)
                {
                    await context.Tools.DotNet.BuildAsync(
                        ReleaseBuild.CreateOptions(project, packageVersion.Value),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }

                return true;
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static FilePath FindProject(FolderPath repositoryRoot, string projectFileName) => repositoryRoot
        .GetFiles(file => file.Name.Equals(projectFileName, StringComparison.OrdinalIgnoreCase))
        .Single();

    /// <summary>
    /// Runs an already-built test project and renders its failures and skipped tests.
    /// </summary>
    internal static async Task<CommandResult> RunTestProjectAsync(
        IModuleContext context,
        FilePath testProject,
        string testFramework,
        IReadOnlyList<string> coverageArguments,
        CancellationToken cancellationToken)
    {
        var trxFile = GetTrxFile(testProject, testFramework);

        if (trxFile.Exists)
        {
            await trxFile.DeleteAsync(cancellationToken);
        }

        try
        {
            return await context.Tools.DotNet.RunAsync(new DotNetRunOptions
            {
                Project = testProject.Path,
                NoBuild = true,
                Framework = testFramework,
                Arguments =
                [
                    .. coverageArguments,
                    "--hangdump",
                    "--hangdump-filename", HangDumpFileName,
                    "--hangdump-timeout", "20m",
                    "--results-directory", trxFile.Folder!.Path,
                    "--diagnostic",
                    "--diagnostic-verbosity", "Debug",
                    "--diagnostic-output-directory", trxFile.Folder.GetFolder("Diagnostics").Path,
                    "--report-trx",
                    "--report-trx-filename", TrxFileName,
                ],
                Configuration = "Release",
                Properties =
                [
                    new("RunAnalyzersDuringBuild", "false"),
                    new("RunAnalyzers", "false"),
                ],
            },
            new CommandExecutionOptions
            {
                EnvironmentVariables = new Dictionary<string, string?>
                {
                    ["GITHUB_ACTIONS"] = null,
                    ["GITHUB_STEP_SUMMARY"] = null,

                    // Clear distributed mode env vars to prevent test subprocesses
                    // from inheriting coordinator/artifact store connections
                    ["MODULARPIPELINES_INSTANCE_INDEX"] = null,
                    ["MODULARPIPELINES_TOTAL_INSTANCES"] = null,
                    ["REDIS_ENDPOINT"] = null,
                    ["REDIS_KEY"] = null,
                    ["MODULARPIPELINES_RUN_ID"] = null,
                    ["MODULAR_PIPELINES_DIRECTORY"] = null,
                    ["MODULARPIPELINES_GITHUB_ARTIFACTS"] = null,
                    ["ACTIONS_RUNTIME_TOKEN"] = null,
                    ["ACTIONS_RESULTS_URL"] = null,
                    ["GITHUB_TOKEN"] = null,
                    ["GitHub__StandardToken"] = null,
                    ["GitHub__AdminToken"] = null,
                },
                OutputLoggingManipulator = RemoveSkippedTestOutput,
            },
            cancellationToken);
        }
        finally
        {
            await PrintTestResults(context, trxFile).ConfigureAwait(false);
        }
    }

    private static FilePath GetTrxFile(FilePath testProject, string testFramework)
    {
        return testProject.Folder!
            .GetFolder($"bin/Release/{testFramework}/TestResults")
            .GetFile(TrxFileName);
    }

    private static async Task PrintTestResults(IModuleContext context, FilePath trxFile)
    {
        try
        {
            // Reporting must survive execution cancellation, but must not hold up shutdown indefinitely.
            using var reportingCancellation = new CancellationTokenSource(ReportingTimeout);
#pragma warning disable MP0016 // Final reporting intentionally uses its own lifetime after execution is canceled.
            await PrintTestResultsCore(context, trxFile, reportingCancellation.Token).ConfigureAwait(false);
#pragma warning restore MP0016
        }
        catch (Exception exception)
        {
            context.Logger.LogWarning(
                exception,
                "Unable to render test results from {TrxFile}",
                trxFile.Path);
        }
    }

    private static async Task PrintTestResultsCore(IModuleContext context, FilePath trxFile, CancellationToken cancellationToken)
    {
        if (!trxFile.Exists)
        {
            return;
        }

        // Parsing includes synchronous work that may ignore cancellation. Keep it off the
        // reporting caller so the deadline also bounds the wait for that work.
        var testResults = await Task.Run(
            () => context.Tools.Trx.ParseTrxFileAsync(trxFile, cancellationToken),
            cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var consoleWriter = context.Console;
        PrintFailedTests(consoleWriter, testResults.UnitTestResults, trxFile.Path);
        PrintSkippedTests(consoleWriter, testResults.UnitTestResults);
    }

    private static void PrintFailedTests(
        IConsoleWriter consoleWriter,
        IReadOnlyCollection<UnitTestResult> testResults,
        string trxFilePath)
    {
        var failedTests = testResults
            .Where(result => result.Outcome is not TestOutcome.Passed
                and not TestOutcome.Completed
                and not TestOutcome.NotExecuted)
            .ToList();

        if (failedTests.Count == 0)
        {
            return;
        }

        var table = new Table
        {
            Border = TableBorder.Rounded,
        };

        table.AddColumn(new TableColumn("[bold]Test[/]").LeftAligned());
        table.AddColumn(new TableColumn("[bold]Outcome[/]").LeftAligned());
        table.AddColumn(new TableColumn("[bold]Message[/]").LeftAligned());
        table.AddColumn(new TableColumn("[bold]Location[/]").LeftAligned());

        foreach (var failedTest in failedTests.Take(MaximumFailuresToDisplay))
        {
            table.AddRow(
                Markup.Escape(failedTest.TestName ?? string.Empty),
                Markup.Escape(failedTest.Outcome?.ToString() ?? TestOutcome.Unknown.ToString()),
                Markup.Escape(GetFailureMessage(failedTest)),
                Markup.Escape(GetFailureLocation(failedTest)));
        }

        consoleWriter.WriteMarkupLine($"[red]✗ {failedTests.Count} failed[/]");
        consoleWriter.Write(table);

        if (failedTests.Count > MaximumFailuresToDisplay)
        {
            consoleWriter.WriteMarkupLine(
                $"[dim]Showing first {MaximumFailuresToDisplay}; "
                + $"{failedTests.Count - MaximumFailuresToDisplay} more in {Markup.Escape(trxFilePath)}[/]");
        }
    }

    private static void PrintSkippedTests(IConsoleWriter consoleWriter, IReadOnlyCollection<UnitTestResult> testResults)
    {
        var skippedTests = testResults
            .Where(result => result.Outcome == TestOutcome.NotExecuted)
            .ToList();

        if (skippedTests.Count == 0)
        {
            return;
        }

        var table = new Table
        {
            Border = TableBorder.Rounded,
        };

        table.AddColumn(new TableColumn("[bold]Test[/]").LeftAligned());
        table.AddColumn(new TableColumn("[bold]Reason[/]").LeftAligned());

        foreach (var skippedTest in skippedTests)
        {
            table.AddRow(
                Markup.Escape(skippedTest.TestName ?? string.Empty),
                Markup.Escape(GetSkipReason(skippedTest)));
        }

        consoleWriter.WriteMarkupLine($"[dim]⏭ {skippedTests.Count} skipped[/]");
        consoleWriter.Write(table);
    }

    private static string GetFailureMessage(UnitTestResult testResult)
    {
        var failureText = testResult.Output?.ErrorInfo?.Message
            ?? testResult.Output?.DebugTrace
            ?? testResult.Output?.StdOut;

        return SummarizeText(failureText, "No failure message recorded.");
    }

    private static string GetFailureLocation(UnitTestResult testResult)
    {
        return GetNonEmptyLines(testResult.Output?.ErrorInfo?.StackTrace)
            .FirstOrDefault()
            ?? "No stack trace recorded.";
    }

    private static string SummarizeText(string? value, string fallback)
    {
        var summary = string.Join(
            Environment.NewLine,
            GetNonEmptyLines(value).Take(MaximumFailureMessageLines));

        if (string.IsNullOrEmpty(summary))
        {
            return fallback;
        }

        return summary.Length <= MaximumFailureMessageLength
            ? summary
            : $"{summary[..(MaximumFailureMessageLength - 3)]}...";
    }

    private static string[] GetNonEmptyLines(string? value)
    {
        return (value ?? string.Empty)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static string GetSkipReason(UnitTestResult testResult)
    {
        const string skippedPrefix = "Skipped:";
        var debugTrace = testResult.Output?.DebugTrace?.Trim();

        return debugTrace?.StartsWith(skippedPrefix, StringComparison.OrdinalIgnoreCase) == true
            ? debugTrace[skippedPrefix.Length..].Trim()
            : debugTrace ?? string.Empty;
    }

    private static string RemoveSkippedTestOutput(string output)
    {
        return SkippedTestOutputRegex().Replace(output, string.Empty).TrimStart();
    }

    [GeneratedRegex(
        @"(?m)^skipped .+ \([^)]+\)\r?\n(?:  .*(?:\r?\n|$))?\r?\n?")]
    private static partial Regex SkippedTestOutputRegex();
}
