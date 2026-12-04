using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Enums;
using ModularPipelines.Extensions;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Reporting;

namespace ModularPipelines.GitHub.UnitTests;

[TUnit.Core.NotInParallel]
public class GitHubMarkdownSummaryGeneratorTests
{
    [Test]
    public async Task IncompleteSummaryRetainsUnknownOutcome()
    {
        var now = DateTimeOffset.UtcNow;
        var summary = new PipelineSummary([new DependencyModule()], [], TimeSpan.Zero, now, now);
        var table = GitHubMarkdownSummaryGenerator.GenerateTableSummary(summary);
        await Assert.That(table).Contains("Unknown");
        await Assert.That(table).DoesNotContain("Failed");
    }

    private static int _skipConditionEvaluations;

    private sealed class DependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult("dependency");
    }

    [ModularPipelines.DependsOnAttribute<DependencyModule>]
    private sealed class TargetModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult("target");
    }

    private sealed class SingleUseSkipConditionModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => Interlocked.Increment(ref _skipConditionEvaluations) == 1
                ? SkipDecision.DoNotSkip
                : throw new InvalidOperationException("Skip condition evaluated twice"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult("executed");
    }

    private const string SummarySecret = "github-summary-secret";

    private sealed class UserSummaryModule : Module<string>
    {
        protected internal override async Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            context.Security.Secrets.AddSecret(SummarySecret);
            await context.Environment.BuildSystem.AppendSummaryAsync($"## User summary\n{SummarySecret}", cancellationToken);
            return "done";
        }
    }

    private sealed class FullUserSummaryModule : Module<string>
    {
        protected internal override async Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            await context.Environment.BuildSystem.AppendSummaryAsync(new string('u', (1024 * 1024) - 1), cancellationToken);
            return "done";
        }
    }

    [Test]
    public async Task AutomaticSummaryPreservesUserContentWhenNoSpaceRemains()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-github-full-summary-");
        var path = Path.Combine(directory.FullName, "summary.md");
        var previousPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        var previousActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<FullUserSummaryModule>();

            await builder.RunAsync();

            await Assert.That(await File.ReadAllTextAsync(path)).IsEqualTo(new string('u', (1024 * 1024) - 1) + "\n");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousPath);
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", previousActions);
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task UserSummaryCoexistsWithMaskedAutomaticSummary()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-github-user-summary-");
        var path = Path.Combine(directory.FullName, "summary.md");
        var previousPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        var previousActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<UserSummaryModule>();

            await builder.RunAsync();

            var summary = await File.ReadAllTextAsync(path);
            await Assert.That(summary).Contains("## User summary");
            await Assert.That(summary).Contains("### Run Summary");
            await Assert.That(summary).Contains("### Dependency Graph");
            await Assert.That(summary).DoesNotContain(SummarySecret);
            await Assert.That(summary.IndexOf("## User summary", StringComparison.Ordinal))
                .IsLessThan(summary.IndexOf("### Run Summary", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousPath);
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", previousActions);
            directory.Delete(recursive: true);
        }
    }

    private sealed class SecretFailureModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            context.Security.Secrets.AddSecret(SummarySecret);
            context.Security.Secrets.AddSecret("{\n  \"key\": \"sample\"\n}");
            context.Summary.KeyValue("Token", SummarySecret);
            throw new InvalidOperationException($"Outer failure {SummarySecret}",
                new ArgumentException($"Inner failure {SummarySecret}"));
        }
    }

    [Test]
    public async Task StepSummaryMasksRegisteredSecretsInEntriesAndExceptions()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-github-summary-");
        var path = Path.Combine(directory.FullName, "summary.md");
        var previousPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<SecretFailureModule>();

            var failure = await Assert.ThrowsAsync<Exception>(() => builder.RunAsync());
            await Assert.That(failure!.ToString()).DoesNotContain(SummarySecret);
            await Assert.That(failure.ToString()).Contains("**********");

            var summary = await File.ReadAllTextAsync(path);
            using (Assert.Multiple())
            {
                await Assert.That(summary).Contains("| SecretFailureModule | 🔴 Failed |");
                await Assert.That(summary).Contains("| **Total** | **🔴 Failed** |");
                await Assert.That(summary).Contains("Token: **********");
                await Assert.That(summary).Contains("Outer failure **********");
                await Assert.That(summary).Contains("Inner failure **********");
                await Assert.That(summary).DoesNotContain(SummarySecret);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousPath);
            directory.Delete(recursive: true);
        }
    }

    private sealed class OversizedDependencyGraphRenderer : IDependencyGraphExporter
    {
        public Task<string> RenderAsync(
            DependencyGraphFormat format,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new string('g', 1024 * 1024));

        public Task<string> RenderSummaryAsync(
            DependencyGraphFormat format,
            PipelineSummary pipelineSummary,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new string('g', 1024 * 1024));

        public Task ExportAsync(
            DependencyGraphFormat format,
            string path,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    [Test]
    public async Task StepSummaryIncludesDependencyGraph()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-github-summary-");
        var path = Path.Combine(directory.FullName, "summary.md");
        var previousPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<DependencyModule>();
            builder.AddModule<TargetModule>();

            await builder.RunAsync();

            var summary = await File.ReadAllTextAsync(path);
            using (Assert.Multiple())
            {
                await Assert.That(summary).Contains("### Dependency Graph");
                await Assert.That(summary).Contains("flowchart TD");
                await Assert.That(summary).Contains("DependencyModule");
                await Assert.That(summary).Contains("TargetModule");
                await Assert.That(summary).Contains(" --> ");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousPath);
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task StepSummaryDoesNotReevaluateSkipConditions()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-github-summary-");
        var path = Path.Combine(directory.FullName, "summary.md");
        var previousPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        try
        {
            _skipConditionEvaluations = 0;
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<SingleUseSkipConditionModule>();

            await builder.RunAsync();

            var summary = await File.ReadAllTextAsync(path);
            using (Assert.Multiple())
            {
                await Assert.That(_skipConditionEvaluations).IsEqualTo(1);
                await Assert.That(summary).Contains(nameof(SingleUseSkipConditionModule));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousPath);
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task OversizedDependencyGraphDoesNotSuppressExistingSummary()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-github-summary-");
        var path = Path.Combine(directory.FullName, "summary.md");
        var previousPath = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", path);
            var builder = Pipeline.CreateBuilder();
            builder.Services.AddSingleton<IDependencyGraphExporter, OversizedDependencyGraphRenderer>();
            builder.AddModule<DependencyModule>();

            await builder.RunAsync();

            var summary = await File.ReadAllTextAsync(path);
            using (Assert.Multiple())
            {
                await Assert.That(summary).Contains("Run Summary");
                await Assert.That(summary).Contains(nameof(DependencyModule));
                await Assert.That(summary).DoesNotContain("### Dependency Graph");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_STEP_SUMMARY", previousPath);
            directory.Delete(recursive: true);
        }
    }
}
