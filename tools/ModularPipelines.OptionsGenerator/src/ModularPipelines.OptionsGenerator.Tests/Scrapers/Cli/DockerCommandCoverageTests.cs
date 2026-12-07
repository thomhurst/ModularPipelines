using Microsoft.Extensions.Logging.Abstractions;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.Scrapers.Cli;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Tests.Scrapers.Cli;

public class DockerCommandCoverageTests
{
    private static readonly string[] FormerBuiltInCommands =
    [
        "docker trust",
        "docker trust inspect",
        "docker trust key",
        "docker trust key generate",
        "docker trust key load",
        "docker trust revoke",
        "docker trust sign",
        "docker trust signer",
        "docker trust signer add",
        "docker trust signer remove",
    ];

    [Test]
    public async Task Docker_29_Allows_Only_Verified_BuiltIn_Removals()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mp-docker-coverage-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var oldTool = await CreateToolAsync("Docker version 28.0.4, build b8034c0");
            var baseline = CommandCoverageGuard.Evaluate(
                oldTool with
                {
                    Commands = [Command("docker run"), Command("docker pull"), .. FormerBuiltInCommands.Select(Command)],
                },
                directory,
                approveShrinkage: false);
            await CommandCoverageGuard.WriteManifestAsync(baseline, CancellationToken.None);

            var currentTool = await CreateToolAsync("Docker version 29.4.2, build 055a478");
            var current = CommandCoverageGuard.Evaluate(
                currentTool with { Commands = [Command("docker run"), Command("docker pull")] },
                directory,
                approveShrinkage: false);
            var unrelatedRemoval = CommandCoverageGuard.Evaluate(
                currentTool with { Commands = [Command("docker run")] },
                directory,
                approveShrinkage: false);

            using (Assert.Multiple())
            {
                await Assert.That(current.Manifest.ToolVersion).IsEqualTo("29.4.2");
                await Assert.That(current.Manifest.Exclusions.Select(exclusion => exclusion.Command))
                    .IsEquivalentTo(FormerBuiltInCommands);
                await Assert.That(current.RemovedCommands).IsEquivalentTo(FormerBuiltInCommands);
                await Assert.That(current.Violations).IsEmpty();
                await Assert.That(unrelatedRemoval.Violations)
                    .IsEquivalentTo(["Removed commands require explicit approval: docker pull."]);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Test]
    [Arguments("Docker version 28.0.4, build b8034c0")]
    [Arguments("unknown Docker version")]
    public async Task Older_Or_Unknown_Versions_Keep_Trust_Coverage(string versionOutput)
    {
        var tool = await CreateToolAsync(versionOutput);

        await Assert.That(tool.CommandCoverage.Exclusions).IsEmpty();
    }

    private static Task<CliToolDefinition> CreateToolAsync(string versionOutput) => new DockerCliScraper(
        new VersionExecutor(versionOutput),
        new HelpTextCache(NullLogger<HelpTextCache>.Instance),
        NullLogger<DockerCliScraper>.Instance).CreateToolDefinitionAsync();

    private static CliCommandDefinition Command(string path) => new()
    {
        FullCommand = path,
        CommandParts = [.. path.Split(' ').Skip(1)],
        ClassName = path.Replace(" ", string.Empty, StringComparison.Ordinal) + "Options",
        ParentClassName = "DockerOptions",
        ToolNamespacePrefix = "Docker",
        Options = [],
    };

    private sealed class VersionExecutor(string output) : ICliCommandExecutor
    {
        public Task<bool> IsAvailableAsync(string command, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<CliCommandResult> ExecuteAsync(string command, string arguments,
            string? workingDirectory = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliCommandResult
            {
                StandardOutput = output,
                StandardError = string.Empty,
                ExitCode = 0,
            });
    }
}
