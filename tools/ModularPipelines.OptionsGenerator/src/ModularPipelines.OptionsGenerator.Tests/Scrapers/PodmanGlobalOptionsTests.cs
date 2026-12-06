using Microsoft.Extensions.Logging.Abstractions;
using ModularPipelines.Attributes;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.Scrapers.Cli;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Tests.Scrapers;

public class PodmanGlobalOptionsTests
{
    private static readonly string[] GlobalSwitches =
    [
        "--cdi-spec-dir", "--cgroup-manager", "--config", "--conmon", "--connection",
        "--events-backend", "--hooks-dir", "--identity", "--imagestore", "--log-level",
        "--module", "--network-config-dir", "--out", "--remote", "--root", "--runroot",
        "--runtime", "--runtime-flag", "--ssh", "--storage-driver", "--storage-opt",
        "--syslog", "--tls-ca", "--tls-cert", "--tls-details", "--tls-key", "--tmpdir",
        "--transient-store", "--url", "--volumepath",
    ];

    [Test]
    [Arguments("\n")]
    [Arguments("\r\n")]
    public async Task Root_Settings_Preserve_Types_Aliases_And_Explicit_False(string newline)
    {
        var options = new TestScraper().Globals(Fixture("root-help").ReplaceLineEndings(newline));
        await Assert.That(options.Select(option => option.SwitchName)).IsEquivalentTo(GlobalSwitches);
        foreach (var option in options)
        {
            var expectedType = ExpectedType(option.SwitchName);
            var boolean = expectedType == "bool?";
            var repeated = expectedType == "IEnumerable<string>?";
            await Assert.That(option.CSharpType).IsEqualTo(expectedType);
            await Assert.That(option.IsFlag).IsFalse();
            await Assert.That(option.IsSecret).IsFalse();
            await Assert.That(option.ValueArity).IsEqualTo(boolean
                ? CliOptionValueArity.Optional : CliOptionValueArity.Required);
            if (boolean)
            {
                await Assert.That(option.ValueSeparator).IsEqualTo("=");
            }

            if (repeated)
            {
                await Assert.That(option.CollectionSeparator).IsNull();
                await Assert.That(option.GroupValues).IsFalse();
            }
        }

        await Assert.That(options.Single(option => option.SwitchName == "--connection").ShortForm).IsEqualTo("-c");
        await Assert.That(options.Single(option => option.SwitchName == "--remote").ShortForm).IsEqualTo("-r");
        await Assert.That(options.Single(option => option.SwitchName == "--tmpdir").Description).Contains("TMPDIR");
        await Assert.That(options.Single(option => option.SwitchName == "--tmpdir").Description).DoesNotContain("storage-run-1000");
        await Assert.That(options.Single(option => option.SwitchName == "--url").Description).DoesNotContain("storage-run-1000");
        await Assert.That(options.Single(option => option.SwitchName == "--log-level").Description).Contains("(default \"warn\")");
    }

    private static string ExpectedType(string switchName) => switchName switch
    {
        "--remote" or "--syslog" or "--transient-store" => "bool?",
        "--cdi-spec-dir" or "--hooks-dir" or "--module" or "--runtime-flag" or "--storage-opt" => "IEnumerable<string>?",
        "--log-level" => "PodmanLogLevel?",
        _ => "string?",
    };

    [Test]
    [Arguments("--volume", "Mounts (default [/Users/alice:/data])", "Mounts")]
    [Arguments("--volume", "Mounts (default [C:\\Users\\alice:/data])", "Mounts")]
    [Arguments("--volume", "Mounts (default [~/.config:/data])", "Mounts")]
    [Arguments("--url", "Service (default \"unix:///run/user/2000/podman.sock\")", "Service")]
    [Arguments("--socket-path", "Socket (default '/run/user/{uid}/podman.sock')", "Socket (default '/run/user/{uid}/podman.sock')")]
    [Arguments("--cpus", "Number of CPUs (default 64)", "Number of CPUs")]
    [Arguments("--log-driver", "Logging driver (default \"journald\")", "Logging driver")]
    [Arguments("--pids-limit", "PID limit (default 4096)", "PID limit")]
    [Arguments("--tls-verify", "Verify TLS (default true)", "Verify TLS (default true)")]
    [Arguments("--memory", "Memory (default 2048)", "Memory (default 2048)")]
    [Arguments("--volume", null, null)]
    public async Task Description_Defaults_Keep_Stable_Values(string switchName, string? description, string? expected)
    {
        var option = new CliOptionDefinition
        {
            SwitchName = switchName,
            PropertyName = "Setting",
            CSharpType = "string?",
            Description = description,
        };
        await Assert.That(new TestScraper().Fix(option).Description).IsEqualTo(expected);
    }

    [Test]
    public async Task Full_Traversal_Preserves_Local_Identity_And_Compose_Provider_Scope()
    {
        var scraper = new TestScraper();
        var commands = await scraper.ScrapeAsync().ToListAsync();
        var tool = InheritedPropertyCollisionResolver.Resolve(scraper.CreateToolDefinition() with { Commands = commands });
        await Assert.That(commands).Count().IsEqualTo(262);
        foreach (var commandName in new[] { "podman system renumber", "podman volume reload" })
        {
            var command = commands.Single(command => command.FullCommand == commandName);
            await Assert.That(command.Options).IsEmpty();
            await Assert.That(command.PositionalArguments).IsEmpty();
        }

        var version = tool.Commands.Single(command => command.FullCommand == "podman version");
        var format = version.Options.Single(option => option.SwitchName == "--format");
        await Assert.That(format.CSharpType).IsEqualTo("string?");
        await Assert.That(format.ShortForm).IsEqualTo("-f");
        var services = await new ServiceInterfaceGenerator().GenerateAsync(tool);
        await Assert.That(services.Select(file => file.Content))
            .Contains(content => content.Contains($"VersionAsync({version.ClassName}"));
        var composeVersion = tool.Commands.Single(command => command.FullCommand == "podman compose version");
        await Assert.That(composeVersion.Options.Single(option => option.SwitchName == "--format").ShortForm)
            .IsEqualTo("-f");
        await Assert.That(composeVersion.Options.Single(option => option.SwitchName == "--short").IsFlag).IsTrue();
        await Assert.That(tool.GlobalOptionsBeforeSubcommands).IsTrue();
        await Assert.That(tool.GlobalOptions.Select(option => option.SwitchName)).IsEquivalentTo(GlobalSwitches);
        var rootIdentity = tool.GlobalOptions.Single(option => option.SwitchName == "--identity");
        var localIdentity = tool.Commands.Single(command => command.FullCommand == "podman system connection add")
            .Options.Single(option => option.SwitchName == "--identity");
        await Assert.That(localIdentity.PropertyName).IsNotEqualTo(rootIdentity.PropertyName);
        await Assert.That(localIdentity.ShadowsGlobalOption).IsFalse();
        var compose = tool.Commands.Single(command => command.FullCommand == "podman compose");
        await Assert.That(compose.Options.Select(option => option.SwitchName)).Contains("--project-name");
        await Assert.That(compose.Options.Select(option => option.SwitchName)).Contains("--file");
        await Assert.That(tool.GlobalOptions.Any(option => option.SwitchName == "--project-name")).IsFalse();
        var machine = tool.Commands.Single(command => command.FullCommand == "podman machine init");
        await Assert.That(machine.Options.Single(option => option.SwitchName == "--cpus").Description).IsEqualTo("Number of CPUs");
        await Assert.That(machine.Options.Single(option => option.SwitchName == "--volume").Description).IsEqualTo("Volumes to mount, source:target");
        await Assert.That(machine.Options.Single(option => option.SwitchName == "--tls-verify").IsFlag).IsFalse();
        var run = tool.Commands.Single(command => command.FullCommand == "podman run");
        await Assert.That(run.Options.Single(option => option.SwitchName == "--log-driver").Description).DoesNotContain("(default");
        await Assert.That(run.Options.Single(option => option.SwitchName == "--pids-limit").Description).DoesNotContain("(default");
    }

    internal static async Task<CliCommandDefinition> ParseScannerHelp(string verb)
    {
        var help = Fixture(verb.Replace(' ', '-') + "-help");
        return (await new TestScraper().Parse(help, ["podman", .. verb.Split(' ')]))!;
    }

    private static string Fixture(string name) => File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "Podman", "6.1.3", name + ".txt"));

    private sealed class TestScraper() : PodmanCliScraper(
        new HelpExecutor(), new HelpTextCache(NullLogger<HelpTextCache>.Instance),
        NullLogger<PodmanCliScraper>.Instance)
    {
        protected override string? ComposeProviderPath => "fixture-compose";

        public Task<CliCommandDefinition?> Parse(string help, string[] commandPath) => ParseCommandAsync(commandPath, help,
            ParseUsageSynopsis(commandPath, help), CancellationToken.None);

        public IReadOnlyList<CliOptionDefinition> Globals(string help) => ParseGlobalOptions(help);

        public CliOptionDefinition Fix(CliOptionDefinition option) => ApplyOptionFixes(["machine", "init"], [option])[0];
    }

    private sealed class HelpExecutor : ICliCommandExecutor
    {
        public Task<bool> IsAvailableAsync(string command, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task<CliCommandResult> ExecuteAsync(string command, string arguments,
            string? workingDirectory = null, CancellationToken cancellationToken = default)
        {
            var fixture = arguments switch
            {
                "--help" => "root-help",
                "--version" => "version",
                _ when arguments.EndsWith(" --help", StringComparison.Ordinal) =>
                    arguments[..^7].Replace(' ', '-') + "-help",
                _ => throw new InvalidOperationException($"Unexpected help command: {command} {arguments}"),
            };
            if (command == "fixture-compose")
            {
                fixture = fixture == "root-help" ? "compose-help" : "compose-" + fixture;
            }

            return Task.FromResult(new CliCommandResult
            {
                StandardOutput = Fixture(fixture),
                StandardError = string.Empty,
                ExitCode = 0,
            });
        }
    }
}
