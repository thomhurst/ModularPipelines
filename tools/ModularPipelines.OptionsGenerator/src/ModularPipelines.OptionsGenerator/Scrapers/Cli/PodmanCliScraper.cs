using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;
using ModularPipelines.Attributes;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;

/// <summary>
/// CLI-first scraper for Podman - daemonless container engine.
/// Podman uses Cobra for its CLI and is compatible with Docker CLI.
///
/// podman help format (podman --help):
/// Manage pods, containers and images
///
/// Usage:
///   podman [options] [command]
///
/// Available Commands:
///   attach      Attach to a running container
///   build       Build an image using instructions from Containerfiles
///   commit      Create new image based on the changed container
///   ...
///
/// Flags:
///   -h, --help   Help for podman
/// </summary>
public partial class PodmanCliScraper(ICliCommandExecutor executor, IHelpTextCache helpCache, ILogger<PodmanCliScraper> logger) : CobraCliScraper(executor, helpCache, logger)
{
    public override string ToolName => "podman";

    public override string NamespacePrefix => "Podman";

    public override string TargetNamespace => "ModularPipelines.Podman";

    public override string OutputDirectory => "src/ModularPipelines.Podman";

    protected override bool TreatParseErrorsAsFatal => true;

    // Buildah's pflag StringArray uses the value label "command" in help instead of its type.
    protected override bool IsRepeatableOption(
        string[] commandParts,
        string switchName,
        string typeHint,
        string description,
        string helpText) =>
        switchName == "--sbom-scanner-command"
        || base.IsRepeatableOption(commandParts, switchName, typeHint, description, helpText);

    // Podman's TraverseChildren root settings are omitted from leaf help. Keep
    // them before subcommands so command-local flags retain their own scope.
    protected override IReadOnlyList<CliOptionDefinition> ParseGlobalOptions(string helpText) =>
        [.. ParseNamedOptionSection(helpText, "Options", [])
            .Where(option => option.SwitchName is not ("--help" or "--version"))
            .Select(RemoveHostDefault)
            .Select(option => option.CSharpType == "bool?"
                ? option with
                {
                    IsFlag = false,
                    ValueArity = CliOptionValueArity.Optional,
                    ValueSeparator = "=",
                }
                : option)];

    protected virtual string? ComposeProviderPath =>
        Environment.GetEnvironmentVariable("PODMAN_COMPOSE_PROVIDER");

    protected override async Task<string?> GetHelpTextAsync(
        string[] commandPath,
        CancellationToken cancellationToken)
    {
        var composeProvider = ComposeProviderPath;
        if (commandPath.Length < 2
            || !commandPath[1].Equals("compose", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(composeProvider))
        {
            return await base.GetHelpTextAsync(commandPath, cancellationToken);
        }

        var cacheKey = string.Join(" ", commandPath);
        if (HelpCache.TryGet(cacheKey, out var cached))
        {
            return cached;
        }

        var arguments = commandPath.Length > 2
            ? string.Join(" ", commandPath.Skip(2)) + " --help"
            : "--help";
        var result = await ExecuteAndRecordHelpCommandAsync(
            commandPath,
            composeProvider,
            arguments,
            cancellationToken);
        var helpText = !string.IsNullOrEmpty(result.StandardOutput)
            ? result.StandardOutput
            : result.StandardError;
        if (string.IsNullOrWhiteSpace(helpText))
        {
            LogRejectedHelp(result, cacheKey);
            return null;
        }

        helpText = NormalizeComposeProviderHelp(helpText);
        if (!IsValidCommandHelp(helpText, [.. commandPath.Skip(1)]))
        {
            var helpPreview = string.Join(
                " | ",
                helpText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Take(3));
            Logger.LogWarning(
                "Compose provider returned help for the wrong command: {Command}. Help starts: {HelpPreview}",
                cacheKey,
                helpPreview);
            return null;
        }

        HelpCache.Set(cacheKey, helpText);
        return helpText;
    }

    private static string NormalizeComposeProviderHelp(string helpText) =>
        helpText
            .Replace("docker compose", "podman compose", StringComparison.OrdinalIgnoreCase)
            .Replace("docker-compose", "podman compose", StringComparison.OrdinalIgnoreCase)
            .Replace("podman-compose", "podman compose", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Skip utility commands.
    /// </summary>
    protected override IReadOnlySet<string> AdditionalSkipSubcommands => new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "--help", "-h", "--version", "help", "completion", "info"
    };

    /// <summary>
    /// Correct Podman 4.x positional metadata where the synopsis does not reflect
    /// the command implementation's required operands.
    /// </summary>
    protected override IReadOnlyList<CliPositionalArgument> ApplyPositionalArgumentFixes(
        string[] commandParts,
        IReadOnlyList<CliPositionalArgument> positionalArguments)
    {
        return string.Join(' ', commandParts) switch
        {
            "inspect" => RenamePositionalArgument(positionalArguments, 0, "Container"),
            "manifest add" or "manifest annotate" or "manifest remove" =>
                RenamePositionalArgument(positionalArguments, 1, "Image"),
            "artifact add" => SetPositionalArgument(
                positionalArguments,
                index: 1,
                propertyName: "Path",
                isRequired: true,
                isVariadic: true),
            "container clone" or "pod clone" => SetRequiredCount(positionalArguments, 1),
            "exec" or "container exec" => SetRequiredCount(positionalArguments, 2),
            "artifact rm" or "quadlet rm" => SetPositionalArgument(
                positionalArguments,
                index: 0,
                propertyName: null,
                isRequired: false,
                isVariadic: true),
            "kube down" or "kube play" => PreserveRequiredScalarAndAddVariadic(
                positionalArguments,
                index: 0,
                scalarPropertyName: "Kubefile",
                variadicPropertyName: "AdditionalKubefiles"),
            "secret exists" or "secret inspect" or "secret rm" => [.. positionalArguments.Select(argument => argument with { IsSecret = false })],
            _ => positionalArguments,
        };
    }

    protected override IReadOnlyList<CliOptionDefinition> ApplyOptionFixes(
        string[] commandParts,
        IReadOnlyList<CliOptionDefinition> options)
    {
        options = [.. options.Select(RemoveHostDefault)];
        var command = string.Join(' ', commandParts);
        if (command is not ("build" or "farm build" or "image build"))
        {
            return options;
        }

        return [.. options.Select(option => (command, option.PropertyName) switch
            {
                ("build" or "image build", "Output") => option with { PropertyName = "Outputs" },
                (_, "Timestamp") => option with { PropertyName = "TimestampValue" },
                _ => option,
            })];
    }

    private static CliOptionDefinition RemoveHostDefault(CliOptionDefinition option)
    {
        if (option.Description is null)
        {
            return option;
        }

        // These defaults come from containers.conf, the host's resources, or
        // resolved user paths. Keep Boolean defaults for value-arity detection.
        var hostSetting = option.SwitchName is "--cpus" or "--log-driver" or "--pids-limit"
            or "--cgroup-manager" or "--events-backend" or "--runtime";
        var description = DefaultDescriptionRegex().Replace(option.Description, match =>
            hostSetting || HostPathRegex().IsMatch(match.Value) ? string.Empty : match.Value);
        return option with { Description = description.Trim() };
    }

    [GeneratedRegex(@"\s*\(default (?:[^()]|\([^()]*\))*\)")]
    private static partial Regex DefaultDescriptionRegex();

    [GeneratedRegex(@"/home/|/Users/|/tmp/|/run/user/\d+|storage-run-\d+|\$HOME|~[/\\]|[A-Za-z]:\\Users\\", RegexOptions.IgnoreCase)]
    private static partial Regex HostPathRegex();

    private static IReadOnlyList<CliPositionalArgument> RenamePositionalArgument(
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        int index,
        string propertyName)
    {
        EnsurePositionalArgumentExists(positionalArguments, index);
        var argument = positionalArguments[index];

        return SetPositionalArgument(
            positionalArguments,
            index,
            propertyName,
            argument.IsRequired,
            argument.IsVariadic);
    }

    private static IReadOnlyList<CliPositionalArgument> SetPositionalArgument(
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        int index,
        string? propertyName,
        bool isRequired,
        bool isVariadic)
    {
        EnsurePositionalArgumentExists(positionalArguments, index);

        return [.. positionalArguments
            .Select((argument, argumentIndex) => argumentIndex == index
                ? ConfigurePositionalArgument(
                    argument,
                    propertyName,
                    isRequired,
                    isVariadic)
                : argument)];
    }

    private static void EnsurePositionalArgumentExists(
        IReadOnlyCollection<CliPositionalArgument> positionalArguments,
        int index)
    {
        if (positionalArguments.Count <= index)
        {
            throw new InvalidDataException(
                $"Podman positional fix expected argument at index {index}, but parsed {positionalArguments.Count}.");
        }
    }

    private static CliPositionalArgument ConfigurePositionalArgument(
        CliPositionalArgument argument,
        string? propertyName,
        bool isRequired,
        bool isVariadic)
    {
        var resolvedPropertyName = propertyName ?? argument.PropertyName;
        var elementType = GetPositionalElementType(argument.CSharpType);
        var csharpType = isVariadic
            ? $"IEnumerable<{elementType}>"
            : elementType;
        return argument with
        {
            PropertyName = resolvedPropertyName,
            CSharpType = isRequired ? csharpType : $"{csharpType}?",
            IsRequired = isRequired,
            IsVariadic = isVariadic,
            Description = propertyName is null
                ? argument.Description
                : $"The {resolvedPropertyName.ToUpperInvariant()} operand.",
        };
    }

    private static IReadOnlyList<CliPositionalArgument> PreserveRequiredScalarAndAddVariadic(
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        int index,
        string scalarPropertyName,
        string variadicPropertyName)
    {
        EnsurePositionalArgumentExists(positionalArguments, index);

        return [.. positionalArguments
            .SelectMany((argument, argumentIndex) => argumentIndex == index
                ? new[]
                {
                    ConfigurePositionalArgument(
                        argument,
                        scalarPropertyName,
                        isRequired: true,
                        isVariadic: false),
                    ConfigurePositionalArgument(
                        argument with { PositionIndex = argument.PositionIndex + 1 },
                        variadicPropertyName,
                        isRequired: false,
                        isVariadic: true),
                }
                : [argumentIndex > index
                    ? argument with { PositionIndex = argument.PositionIndex + 1 }
                    : argument])];
    }

    private static string GetPositionalElementType(string csharpType)
    {
        var nonNullableType = csharpType.TrimEnd('?');
        const string enumerablePrefix = "IEnumerable<";
        return nonNullableType.StartsWith(enumerablePrefix, StringComparison.Ordinal)
               && nonNullableType.EndsWith('>')
            ? nonNullableType[enumerablePrefix.Length..^1]
            : nonNullableType;
    }

    private static IReadOnlyList<CliPositionalArgument> SetRequiredCount(
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        int requiredCount) =>
        [.. positionalArguments
            .Select((argument, index) => ConfigurePositionalArgument(
                argument,
                propertyName: null,
                isRequired: index < requiredCount,
                isVariadic: argument.IsVariadic))];
}
