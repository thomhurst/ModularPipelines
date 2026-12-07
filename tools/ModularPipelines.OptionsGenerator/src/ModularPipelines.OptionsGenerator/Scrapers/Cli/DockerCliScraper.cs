using Microsoft.Extensions.Logging;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;

/// <summary>
/// CLI-first scraper for Docker.
/// Docker is a Cobra-based CLI with consistent help formatting.
/// </summary>
public class DockerCliScraper(ICliCommandExecutor executor, IHelpTextCache helpCache, ILogger<DockerCliScraper> logger) : CobraCliScraper(executor, helpCache, logger)
{
    // Docker's custom pflag values collect repeated occurrences without a Slice/Array type hint.
    private static readonly HashSet<string> RepeatableOptionTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "mount", "ulimit", "network", "gpu-request",
    ];

    private static readonly CliCommandCoverageExclusion[] FormerBuiltInTrustCommands =
    [
        .. new[]
        {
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
        }.Select(command => new CliCommandCoverageExclusion
        {
            Command = command,
            Reason = "Docker CLI 29.0.0 moved the built-in trust commands to the separate docker-trust plugin.",
        }),
    ];

    private static readonly CliOptionDefinition ComposeExecNoTtyOption = new()
    {
        SwitchName = "--no-TTY",
        ShortForm = "-T",
        PropertyName = "NoTty",
        CSharpType = "bool?",
        Description = "Disable pseudo-TTY allocation (default: auto-detected)",
        IsFlag = false,
        ValueSeparator = "=",
    };

    public override string ToolName => "docker";
    public override string NamespacePrefix => "Docker";
    public override string TargetNamespace => "ModularPipelines.Docker";
    public override string OutputDirectory => "src/ModularPipelines.Docker";

    /// <inheritdoc />
    public override async Task<CliToolDefinition> CreateToolDefinitionAsync(CancellationToken cancellationToken = default)
    {
        var version = await GetVersionAsync(cancellationToken).ConfigureAwait(false);
        var tool = CreateToolDefinition() with { ToolVersion = version };

        return Version.TryParse(version, out var cliVersion) && cliVersion.Major >= 29
            ? tool with
            {
                CommandCoverage = tool.CommandCoverage with { Exclusions = FormerBuiltInTrustCommands },
            }
            : tool;
    }

    /// <summary>
    /// Docker commands can dispatch to separate CLI plugins. Keep concurrent plugin
    /// processes bounded so command discovery does not exhaust runner memory.
    /// </summary>
    protected override int MaxParallelism => 4;

    /// <inheritdoc />
    protected override bool HelpMatchesCommandPath(string[] commandPath, string helpText)
    {
        if (commandPath is ["docker", "swarm", "init"]
            && helpText.Contains("docker-init is a Docker CLI plugin", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "docker swarm init --help returned help for the docker-init CLI plugin. "
                + "Use a Docker CLI installation that returns the built-in swarm init help.");
        }

        return base.HelpMatchesCommandPath(commandPath, helpText);
    }

    /// <inheritdoc />
    protected override bool IsRepeatableOption(
        string[] commandParts,
        string switchName,
        string typeHint,
        string description,
        string helpText) =>
        RepeatableOptionTypes.Contains(typeHint)
        || base.IsRepeatableOption(commandParts, switchName, typeHint, description, helpText);

    /// <inheritdoc />
    protected override IReadOnlyList<CliOptionDefinition> ParseGlobalOptions(string helpText) =>
        [.. ParseNamedOptionSection(helpText, "Global Options", [])
            .Where(option => option.SwitchName != "--version")];

    /// <inheritdoc />
    protected override string NormalizeOptionSwitchName(
        string[] commandParts,
        string switchName) =>
        commandParts is ["compose", ..]
        && switchName.Equals("--no-tty", StringComparison.OrdinalIgnoreCase)
            ? "--no-TTY"
            : switchName;

    /// <inheritdoc />
    protected override IReadOnlyList<CliOptionDefinition> ApplyOptionFixes(
        string[] commandParts,
        IReadOnlyList<CliOptionDefinition> options)
    {
        if (commandParts is not ["compose", "exec"])
        {
            return options;
        }

        if (options.All(option => option.PropertyName != ComposeExecNoTtyOption.PropertyName))
        {
            return [.. options, ComposeExecNoTtyOption];
        }

        return [.. options
            .Select(option => option.PropertyName == ComposeExecNoTtyOption.PropertyName
                ? ComposeExecNoTtyOption
                : option)];
    }
}
