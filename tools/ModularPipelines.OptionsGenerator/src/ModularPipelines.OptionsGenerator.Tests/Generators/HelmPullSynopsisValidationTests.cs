using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.Scrapers.Cli;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Tests.Generators;

public partial class RequiredConstructorValidationTests
{
    [Test]
    public async Task Helm_Pull_Accepts_One_Or_More_Chart_References()
    {
        var scraper = new HelmCliScraper(new HelmPullHelpExecutor(),
            new HelpTextCache(NullLogger<HelpTextCache>.Instance), NullLogger<HelmCliScraper>.Instance);
        var commands = new List<CliCommandDefinition>();
        await foreach (var command in scraper.ScrapeAsync())
        {
            commands.Add(command);
        }

        var pull = commands.Single(command => command.FullCommand == "helm pull");
        var operand = pull.PositionalArguments.Single();
        await Assert.That(operand.PropertyName).IsEqualTo("ChartReferences");
        await Assert.That(operand.IsRequired).IsTrue();
        await Assert.That(operand.IsVariadic).IsTrue();

        var options = await CompileSetOptions(pull);
        var constructor = options.GetConstructors().Single();
        var error = await Assert.That(() => constructor.Invoke([Array.Empty<string>()])).Throws<TargetInvocationException>();
        await Assert.That(error!.InnerException).IsAssignableTo<ArgumentException>();

        const string url = "https://example.com/chart-1.0.0.tgz";
        const string repositoryChart = "bitnami/nginx";
        string[][] references = [[url], [repositoryChart], [url, repositoryChart]];
        foreach (var group in references)
        {
            var instance = constructor.Invoke([group]);
            await Assert.That(RenderResourceOperands(instance)).IsEquivalentTo(group,
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
    }

    private sealed class HelmPullHelpExecutor : ICliCommandExecutor
    {
        public Task<CliCommandResult> ExecuteAsync(string command, string arguments,
            string? workingDirectory = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliCommandResult
            {
                ExitCode = 0,
                StandardError = string.Empty,
                StandardOutput = arguments switch
                {
                    "--help" => "Available Commands:\n  pull  Download a chart\n",
                    "pull --help" => "Usage:\n  helm pull [chart URL | repo/chartname] [...] [flags]\n",
                    "version" => "version.BuildInfo{Version:\"v3.22.1\"}",
                    _ => throw new InvalidOperationException($"Unexpected command: {arguments}"),
                },
            });

        public Task<bool> IsAvailableAsync(string command, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
