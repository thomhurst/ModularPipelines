using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ModularPipelines.Attributes;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;

/// <summary>
/// CLI-first scraper for Google Cloud CLI (gcloud).
/// gcloud uses a Python argparse-based format with GROUPS/COMMANDS/FLAGS sections.
/// </summary>
public partial class GcloudCliScraper : CliScraperBase
{
    private static readonly string[] GcloudUsageSynopsisHeadings = ["SYNOPSIS"];

    private static readonly string[] StructuredExampleEndMarkers =
        ["JSON Example:", "YAML Example:", "File Example:"];

    private const string EdgeCloudVpnConnectionsRemovalReason =
        "Removed upstream in Google Cloud SDK 587.0.0: \"(Distributed Cloud Edge) Removed deprecated "
        + "gcloud edge-cloud container vpn-connections command group.\"";

    private const string Sdk589RemovalReason =
        "Verified absent in Google Cloud SDK 589.0.0: direct --help for this exact path exits 2 with Invalid choice. "
        + "Confirmed against the official SDK archive; see issue #6000 and "
        + "Fixtures/Gcloud/589.0.0/command-removal-help.json for provenance and captured responses.";

    private static readonly CliCommandCoverageExclusion[] UpstreamRemovedCommands =
    [
        .. new[]
        {
            "gcloud edge-cloud container vpn-connections",
            "gcloud edge-cloud container vpn-connections create",
            "gcloud edge-cloud container vpn-connections delete",
            "gcloud edge-cloud container vpn-connections describe",
            "gcloud edge-cloud container vpn-connections list",
        }.Select(command => new CliCommandCoverageExclusion
        {
            Command = command,
            Reason = EdgeCloudVpnConnectionsRemovalReason,
        }),
        new CliCommandCoverageExclusion
        {
            Command = "gcloud storage buckets anywhere-caches pause",
            Reason = "Removed upstream in Google Cloud SDK 587.0.0: \"(Cloud Storage) Removed "
                     + "gcloud storage buckets anywhere-caches pause command.\"",
        },
        .. new[]
        {
            "gcloud assured v2",
            "gcloud assured v2 workloads",
            "gcloud assured v2 workloads create",
            "gcloud assured v2 workloads delete",
            "gcloud assured v2 workloads describe",
            "gcloud assured v2 workloads list",
            "gcloud assured v2 workloads update",
            "gcloud telco-automation",
            "gcloud telco-automation operations",
            "gcloud telco-automation operations describe",
            "gcloud telco-automation operations wait",
            "gcloud telco-automation orchestration-cluster",
            "gcloud telco-automation orchestration-cluster create",
            "gcloud telco-automation orchestration-cluster delete",
            "gcloud telco-automation orchestration-cluster describe",
            "gcloud telco-automation orchestration-cluster list",
        }.Select(command => new CliCommandCoverageExclusion
        {
            Command = command,
            Reason = Sdk589RemovalReason,
        }),
    ];

    #region Required Abstract Properties

    public override string ToolName => "gcloud";
    public override string NamespacePrefix => "Gcloud";
    public override string TargetNamespace => "ModularPipelines.Google";
    public override string OutputDirectory => "src/ModularPipelines.Google";

    protected override string? ParseVersionOutput(CliCommandResult result) =>
        CliVersionParser.Parse(result, @"Google\s+Cloud\s+SDK\s+");

    #endregion

    #region Gcloud-Specific Configuration

    /// <summary>
    /// On Windows, gcloud is installed as gcloud.cmd in the SDK directory.
    /// </summary>
    protected override string ExecutablePath { get; }

    protected override IReadOnlyList<string> UsageSynopsisHeadings => GcloudUsageSynopsisHeadings;

    protected override bool GlobalOptionsBeforeSubcommands => false;

    protected override IReadOnlyList<CliOptionDefinition> ParseGlobalOptions(string helpText)
    {
        var options = new List<CliOptionDefinition>();
        foreach (var (name, content) in ExtractSections(helpText, "GLOBAL FLAGS", "OTHER FLAGS", "GCLOUD WIDE FLAGS"))
        {
            var group = ParseSectionArgumentGroup(name, content, []);
            foreach (var argument in group.FlattenArguments().Where(argument => !argument.IsPositional))
            {
                if (argument.Documentation?.Contains("only available at the global level", StringComparison.OrdinalIgnoreCase) == true)
                {
                    continue;
                }

                options.AddRange(CreateOptions(argument, [], helpText)
                    .Select(option => NormalizeRepeatability(option, helpText, [], argument.Description)));
            }
        }

        CoalesceNegatedFlags(options);
        return [.. options.DistinctBy(option => option.SwitchName, StringComparer.Ordinal)];
    }

    // ParseUsageSynopsis distinguishes documented operands from dispatch selectors,
    // including SDK command groups that currently expose no child commands.
    protected override bool PreserveCommandGroupPlaceholders => true;

    /// <summary>
    /// Scheduled generation cannot use blanket shrinkage approval, so each reviewed
    /// upstream removal is recorded as an explicit coverage exclusion.
    /// </summary>
    public override CliToolDefinition CreateToolDefinition() =>
        base.CreateToolDefinition() with
        {
            CommandCoverage = new CliCommandCoveragePolicy
            {
                Exclusions = UpstreamRemovedCommands,
            },
        };

    #endregion

    public GcloudCliScraper(ICliCommandExecutor executor, IHelpTextCache helpCache, ILogger<GcloudCliScraper> logger)
        : base(executor, helpCache, logger)
    {
        ExecutablePath = ResolveGcloudPath();
        if (Logger.IsEnabled(LogLevel.Information))
        {
            Logger.LogInformation("Resolved gcloud path: {Path}", ExecutablePath);
        }
    }

    #region Path Resolution

    private static string ResolveGcloudPath()
    {
        // Check common installation paths on Windows
        var commonPaths = new[]
        {
            @"C:\Program Files (x86)\Google\Cloud SDK\google-cloud-sdk\bin\gcloud.cmd",
            @"C:\Program Files\Google\Cloud SDK\google-cloud-sdk\bin\gcloud.cmd",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Cloud SDK\google-cloud-sdk\bin\gcloud.cmd"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @"AppData\Local\Google\Cloud SDK\google-cloud-sdk\bin\gcloud.cmd"),
        };

        foreach (var path in commonPaths)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        // Fall back to hoping it's in PATH
        return OperatingSystem.IsWindows() ? "gcloud.cmd" : "gcloud";
    }

    #endregion

    #region Abstract Method Implementations

    /// <summary>
    /// Extracts subcommands from gcloud's GROUPS and COMMANDS sections.
    /// </summary>
    protected override IEnumerable<string> ExtractSubcommands(string helpText)
    {
        var subcommands = new List<string>();

        // Extract from GROUPS section
        subcommands.AddRange(ExtractFromSection(helpText, "GROUPS"));

        // Extract from COMMANDS section
        subcommands.AddRange(ExtractFromSection(helpText, "COMMANDS"));

        return subcommands.Distinct();
    }

    /// <summary>
    /// Parses a gcloud command's help text into a CliCommandDefinition.
    /// </summary>
    protected override Task<CliCommandDefinition?> ParseCommandAsync(
        string[] commandPath,
        string helpText,
        CancellationToken cancellationToken) =>
        ParseCommandAsync(commandPath, helpText, ParseUsageSynopsis(commandPath, helpText), cancellationToken);

    protected override Task<CliCommandDefinition?> ParseCommandAsync(
        string[] commandPath,
        string helpText,
        UsageSynopsisParseResult usage,
        CancellationToken cancellationToken)
    {
        var commandParts = commandPath.Skip(1).ToArray();

        if (commandParts.Length == 0)
        {
            return Task.FromResult<CliCommandDefinition?>(null);
        }

        var subDomain = commandParts.Length > 1 ? ToPascalCase(commandParts[0]) : null;
        var description = ExtractDescription(helpText);
        var parsedOptions = ParseArguments(helpText, commandParts, commandPath, usage);
        var options = parsedOptions.Options;
        var positionalArgs = parsedOptions.PositionalArguments;

        var enums = options
            .Where(o => o.EnumDefinition is not null)
            .Select(o => o.EnumDefinition!)
            .ToList();

        var className = GenerateClassName(commandPath);

        var command = new CliCommandDefinition
        {
            FullCommand = string.Join(" ", commandPath),
            CommandParts = commandParts,
            ClassName = className,
            ParentClassName = BaseOptionsClassName,
            ToolNamespacePrefix = NamespacePrefix,
            Description = description,
            DocumentationUrl = $"https://cloud.google.com/sdk/gcloud/reference/{string.Join("/", commandParts)}",
            Options = options,
            ArgumentGroups = parsedOptions.ArgumentGroups,
            RequiredAlternativeGroups = parsedOptions.RequiredAlternativeGroups,
            PositionalArguments = positionalArgs,
            UsageSynopsis = parsedOptions.Usage.Synopsis,
            SubDomainGroup = subDomain,
            Enums = enums
        };

        return Task.FromResult<CliCommandDefinition?>(command);
    }

    #endregion

    #region Virtual Method Overrides

    protected override UsageSynopsisParseResult ParseUsageSynopsis(string[] commandPath, string helpText)
    {
        var argumentGroupSynopses = new List<(string Deferred, string Original)>();
        var groups = ExtractSections(helpText, "FLAGS", "REQUIRED FLAGS", "OPTIONAL FLAGS", "POSITIONAL ARGUMENTS")
            .Select(section => ParseSectionArgumentGroup(section.Name, section.Content)).ToArray();
        var declaredArguments = groups.SelectMany(group => group.FlattenArguments()).ToArray();
        var arguments = declaredArguments
            .Where(argument => !argument.IsPositional && !string.IsNullOrEmpty(argument.ValueHint))
            .DistinctBy(argument => (argument.SwitchName, argument.ValueHint))
            .OrderByDescending(argument => argument.ValueHint!.Length)
            .ToArray();
        foreach (var (_, synopsis) in ExtractSections(helpText, "SYNOPSIS"))
        {
            var normalized = synopsis;
            foreach (var argument in arguments)
            {
                // The declared value grammar can wrap across lines. Its brackets and
                // spaces describe an option value, not additional positional operands.
                // Keep whitespace after the final value character so separate synopses stay separate.
                var valuePattern = string.Join(@"\s*", argument.ValueHint!.Select(character => char.IsWhiteSpace(character)
                    ? @"\s+" : Regex.Escape(character.ToString())));
                normalized = Regex.Replace(normalized,
                    @"(?<![\w-])" + Regex.Escape(argument.SwitchName) + "=" + valuePattern + @"(?![\w])"
                    + @"(?:,\s*-[\w-]+(?:\s+|=)" + valuePattern + @"(?![\w]))?",
                    argument.SwitchName + "=VALUE ");
            }
            // Defaults annotate the preceding option; they do not add operands or
            // change the nesting of option groups in the synopsis.
            normalized = SynopsisDefaultAnnotationPattern().Replace(normalized, "${option} ");
            var candidates = UsageSynopsisParser.ExtractSynopses("SYNOPSIS\n" + normalized, ["SYNOPSIS"])
                .Select(candidate => (Deferred: UsageSynopsisParser.DeferDocumentedOptionGroups(candidate, groups), Original: candidate))
                .ToArray();
            argumentGroupSynopses.AddRange(candidates);
            // Keep one invocation per line after deferral: removed multiline groups
            // must not leave blank lines that prematurely terminate the synopsis.
            normalized = candidates.Length == 0 ? normalized
                : "\n" + string.Join('\n', candidates.Select(candidate => "    " + candidate.Deferred)) + "\n\n";
            helpText = helpText.Replace(synopsis, normalized, StringComparison.Ordinal);
        }
        var dispatchPlaceholders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Group", "Command" };
        dispatchPlaceholders.ExceptWith(declaredArguments
            .Where(argument => argument.IsPositional)
            .Select(argument => NormalizePropertyName(argument.SwitchName)!));
        var usage = UsageSynopsisParser.RemoveCommandGroupPlaceholders(
            base.ParseUsageSynopsis(commandPath, helpText), dispatchPlaceholders);
        return usage with
        {
            ArgumentGroupSynopsis = FindArgumentGroupSynopsis(usage.Synopsis),
            RequirednessCandidates = [.. usage.RequirednessCandidates.Select(candidate => candidate with
            {
                ArgumentGroupSynopsis = FindArgumentGroupSynopsis(candidate.Synopsis),
            })],
        };

        string? FindArgumentGroupSynopsis(string? synopsis)
        {
            var selected = argumentGroupSynopses
                .Where(candidate => NormalizeWhitespace(candidate.Deferred) == NormalizeWhitespace(synopsis ?? ""))
                .Select(candidate => candidate.Original).Distinct(StringComparer.Ordinal).ToArray();
            return selected is [var selectedSynopsis] ? selectedSynopsis : null;
        }

        static string NormalizeWhitespace(string value) => string.Join(' ', value.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries));
    }

    protected override UsageSynopsisParseResult NormalizeUsageSynopsis(
        CliCommandDefinition command, UsageSynopsisParseResult usage)
    {
        // This synopsis placeholder denotes inherited flags, not a positional operand.
        var operands = usage.PositionalArguments
            .Where(argument => argument.PropertyName != "GcloudWideFlag")
            .ToList();
        return usage with
        {
            PositionalArguments = operands,
            HasOperandTokens = operands.Count > 0 || usage.UnparsedOperandTokens.Count > 0,
        };
    }

    /// <summary>
    /// gcloud can split flags into required and optional sections.
    /// </summary>
    protected override bool HasOptions(string helpText)
    {
        return ExtractSections(helpText, "FLAGS", "REQUIRED FLAGS", "OPTIONAL FLAGS", "POSITIONAL ARGUMENTS").Any()
               || base.HasOptions(helpText);
    }

    /// <summary>
    /// Skip alpha/beta (unstable), help, topic (documentation only).
    /// </summary>
    protected override bool IsSkippableSubcommand(string subcommand)
    {
        var lower = subcommand.ToLowerInvariant();
        return lower is "help" or "topic" or "alpha" or "beta" ||
               base.IsSkippableSubcommand(subcommand);
    }

    protected override bool ShouldTreatOptionAsScalar(
        IReadOnlyList<string> commandParts,
        string switchName) =>
        switchName.Equals("--external-ipv6-prefix-length", StringComparison.OrdinalIgnoreCase)
        || (switchName.Contains("service-account", StringComparison.OrdinalIgnoreCase)
            && !switchName.Equals("--impersonate-service-account", StringComparison.OrdinalIgnoreCase));

    #endregion

    #region Gcloud-Specific Parsing Helpers

    private static CliArgumentGroup ParseSectionArgumentGroup(
        string name, string content, IReadOnlyList<IReadOnlySet<string>>? optionalOptionGroups = null) =>
        ParseArgumentGroups(content, name == "POSITIONAL ARGUMENTS" ? ParseGcloudResourceArgument : ParseGcloudArgument,
            optionalOptionGroups);

    private static List<string> ExtractFromSection(string helpText, string sectionName)
    {
        var subcommands = new List<string>();

        foreach (var (_, content) in ExtractSections(helpText, sectionName))
        {
            // gcloud command names are indented with five spaces at line start.
            var matches = SubcommandPattern().Matches(content);
            foreach (Match match in matches)
            {
                var name = match.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    subcommands.Add(name);
                }
            }
        }

        return subcommands;
    }

    private static IEnumerable<(string Name, string Content)> ExtractSections(string helpText, params string[] sectionNames)
    {
        var headings = SectionHeadingPattern().Matches(helpText);
        for (var index = 0; index < headings.Count; index++)
        {
            var heading = headings[index];
            if (!sectionNames.Contains(heading.Value.Trim(), StringComparer.Ordinal))
            {
                continue;
            }

            var start = heading.Index + heading.Length;
            var end = index + 1 < headings.Count ? headings[index + 1].Index : helpText.Length;
            yield return (heading.Value.Trim(), helpText[start..end]);
        }
    }

    [GeneratedRegex(@"^[A-Z][A-Z_ ]*[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex SectionHeadingPattern();

    private static string? ExtractDescription(string helpText)
    {
        // NAME section: "gcloud command - description"
        var match = CommandDescriptionPattern().Match(helpText);
        if (match.Success)
        {
            return match.Groups[1].Value.Trim().Replace("\n", " ").Replace("  ", " ");
        }
        return null;
    }

    private (List<CliOptionDefinition> Options, IReadOnlyList<CliArgumentGroup> ArgumentGroups,
        IReadOnlyList<CliRequiredAlternativeGroup> RequiredAlternativeGroups,
        IReadOnlyList<CliPositionalArgument> PositionalArguments, UsageSynopsisParseResult Usage) ParseArguments(
        string helpText,
        IReadOnlyList<string> commandParts,
        string[] commandPath,
        UsageSynopsisParseResult usage)
    {
        var options = new List<CliOptionDefinition>();
        var seenOptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var argumentGroups = new List<CliArgumentGroup>();
        var sections = new List<(string Name, CliArgumentGroup Group)>();
        var requiredAlternativeGroups = new List<CliRequiredAlternativeGroup>();
        var optionalGroups = UsageSynopsisParser.GetOptionalOptionGroups(usage.Synopsis).ToArray();
        var synopsisChoices = UsageSynopsisParser.GetOptionChoiceBranches(usage.Synopsis).ToArray();
        var synopsisBundles = UsageSynopsisParser.GetOptionBundles(usage.Synopsis).ToArray();
        foreach (var (name, content) in ExtractSections(helpText, "FLAGS", "REQUIRED FLAGS", "OPTIONAL FLAGS", "POSITIONAL ARGUMENTS"))
        {
            var parsedGroup = ParseSectionArgumentGroup(name, content, optionalGroups);
            parsedGroup = GcloudSynopsisGroupReconciler.Reconcile(parsedGroup, synopsisChoices, synopsisBundles);
            var documentedOptionalGroups = UsageSynopsisParser.GetOptionalResourceOptionGroups(usage.Synopsis, [parsedGroup]).ToArray();
            var argumentGroup = MarkOptionalResourceGroups(parsedGroup, documentedOptionalGroups);
            argumentGroups.Add(argumentGroup);
            sections.Add((name, argumentGroup));
            foreach (var argument in argumentGroup.FlattenArguments().Where(argument => !argument.IsPositional))
            {
                foreach (var option in CreateOptions(argument, commandParts, helpText))
                {
                    if (!seenOptions.Add(option.SwitchName))
                    {
                        var existingIndex = options.FindIndex(existing => existing.SwitchName.Equals(option.SwitchName, StringComparison.OrdinalIgnoreCase));
                        if (options[existingIndex].IsGeneratedNegation && !option.IsGeneratedNegation)
                        {
                            options[existingIndex] = NormalizeRepeatability(option, helpText, commandParts, argument.Description);
                        }

                        continue;
                    }

                    options.Add(NormalizeRepeatability(option, helpText, commandParts, argument.Description));
                }
            }
        }

        // Help can list a negated flag separately as well as name it on the positive
        // flag. Coalesce after parsing all sections so declaration order is irrelevant.
        CoalesceNegatedFlags(options);
        ApplyDocumentedEmptyValueAliases(options, argumentGroups);

        usage = UsageSynopsisParser.ResolveOptionUsage(usage, GetUsageOptions(options));
        var positionalArguments = ParsePositionalArguments(usage, commandPath, argumentGroups, options);
        foreach (var (name, argumentGroup) in sections)
        {
            ApplyRequiredGroups(argumentGroup, options, positionalArguments, requiredAlternativeGroups,
                name == "REQUIRED FLAGS", allowPresenceRequirements: name != "OPTIONAL FLAGS");
        }

        ReconcileRequiredSynopsisChoices(usage.ArgumentGroupSynopsis ?? usage.Synopsis, options, requiredAlternativeGroups);
        ApplyNamedConditionalRequirements(options, requiredAlternativeGroups);

        return (options, argumentGroups, requiredAlternativeGroups, positionalArguments, usage);
    }

    private static void ApplyDocumentedEmptyValueAliases(
        List<CliOptionDefinition> options, IReadOnlyList<CliArgumentGroup> argumentGroups)
    {
        // A reset flag can document the empty value on behalf of a named option.
        var targets = argumentGroups.SelectMany(group => group.FlattenArguments())
            .Where(argument => !argument.IsPositional)
            .SelectMany(argument => EmptyStringAliasTargetPattern().Matches(argument.Description ?? string.Empty))
            .Select(match => match.Groups["switch"].Value)
            .ToHashSet(StringComparer.Ordinal);

        for (var index = 0; index < options.Count; index++)
        {
            var option = options[index];
            if (targets.Contains(option.SwitchName) && option.PropertyType is "string" or "string?")
            {
                options[index] = option with { AllowsEmptyValue = true };
            }
        }
    }

    private static void CoalesceNegatedFlags(List<CliOptionDefinition> options)
    {
        var negatedSwitches = options.Where(option => option.IsFlag)
            .Select(option => option.NegatedSwitchName).OfType<string>().ToHashSet(StringComparer.Ordinal);
        options.RemoveAll(option => option.IsFlag && negatedSwitches.Contains(option.SwitchName));
    }

    private static void ReconcileRequiredSynopsisChoices(string? synopsis, IReadOnlyList<CliOptionDefinition> options,
        List<CliRequiredAlternativeGroup> constraints)
    {
        foreach (var syntax in UsageSynopsisParser.GetRequiredOptionChoiceGroups(synopsis))
        {
            var switches = syntax.EnumerateMembers().Select(member => member.OptionSwitch!).ToArray();
            if (switches.Distinct(StringComparer.Ordinal).Count() != switches.Length
                || switches.Any(optionSwitch => CliOptionDefinition.FindIndexBySwitch(options, optionSwitch) < 0))
            {
                continue;
            }

            var replacement = ConvertSynopsisConstraint(syntax, options);
            var names = replacement.PropertyNames.ToHashSet(StringComparer.Ordinal);
            // Explicit required synopsis choices preserve both nested alternatives and
            // conjunctions. Replace only a complete matching constraint; keep help prose
            // and partially documented groups under the existing scraper rules.
            var index = constraints.FindIndex(group => names.SetEquals(group.PropertyNames));
            if (index >= 0)
            {
                var previous = constraints[index];
                replacement = PreserveDocumentedChoices(replacement, [.. EnumerateConstraints(previous)]);
                constraints[index] = replacement with { IsRequired = previous.IsRequired };
            }
        }
    }

    private static IEnumerable<CliRequiredAlternativeGroup> EnumerateConstraints(CliRequiredAlternativeGroup group) =>
        new[] { group }.Concat(group.Groups.SelectMany(EnumerateConstraints));

    private static CliRequiredAlternativeGroup PreserveDocumentedChoices(CliRequiredAlternativeGroup group,
        IReadOnlyList<CliRequiredAlternativeGroup> documented)
    {
        group = RestoreFlattenedDocumentedChoices(group, documented);
        // Flattened synopsis syntax can hide a documented, nonexclusive "at least one"
        // rule. Preserve its complete shape, including exclusive nested alternatives.
        var choice = documented.FirstOrDefault(candidate => candidate.IsChoice
            && !candidate.IsMutuallyExclusive
            && candidate.Members.All(member => !member.IsRequired)
            && group.PropertyNames.ToHashSet(StringComparer.Ordinal).SetEquals(candidate.PropertyNames));
        return choice ?? group with
        {
            // Adjacent flags inside a synopsis branch can all be optional. Only the
            // documented FLAGS constraints establish mandatory companion members.
            Members = [.. group.Members.Select(member => member with
            {
                IsRequired = member.IsRequired && documented.SelectMany(candidate => candidate.Members)
                    .Any(candidate => candidate.PropertyName == member.PropertyName && candidate.IsRequired),
            })],
            IsRequired = group.IsChoice ? documented.FirstOrDefault(candidate => candidate.IsChoice
                && group.PropertyNames.ToHashSet(StringComparer.Ordinal).SetEquals(candidate.PropertyNames))?.IsRequired ?? group.IsRequired : group.IsRequired,
            Groups = [.. group.Groups.Select(child => PreserveDocumentedChoices(child, documented))],
        };
    }

    private static CliRequiredAlternativeGroup ConvertSynopsisConstraint(UsageRequiredAlternativeGroup syntax,
        IReadOnlyList<CliOptionDefinition> options)
    {
        var groups = syntax.Groups.Select(child => ConvertSynopsisConstraint(child, options)).ToList();
        var members = new List<CliRequiredAlternativeMember>();
        foreach (var member in syntax.Members)
        {
            var alternatives = GetRequiredAlternativeMembers(new CliArgumentDefinition
            {
                SwitchName = member.OptionSwitch!,
            }, options, []).ToArray();
            if (alternatives.Length > 1)
            {
                groups.Add(new CliRequiredAlternativeGroup
                {
                    IsRequired = member.IsRequired,
                    IsMutuallyExclusive = true,
                    Members = alternatives,
                });
            }
            else
            {
                members.AddRange(alternatives.Select(alternative => alternative with { IsRequired = member.IsRequired }));
            }
        }

        if (syntax.IsChoice)
        {
            var scalarBranches = groups.Where(group => !group.IsChoice && group.Groups.Count == 0
                && group.Members.Count == 1).ToArray();
            members.AddRange(scalarBranches.Select(group => group.Members[0] with { IsRequired = false }));
            groups.RemoveAll(scalarBranches.Contains);
        }

        return new CliRequiredAlternativeGroup
        {
            IsRequired = syntax.IsRequired,
            IsChoice = syntax.IsChoice,
            IsMutuallyExclusive = syntax.IsChoice,
            Members = CoalesceAlternativeMembers(members),
            Groups = groups,
        };
    }

    private static CliRequiredAlternativeGroup RestoreFlattenedDocumentedChoices(CliRequiredAlternativeGroup group,
        IReadOnlyList<CliRequiredAlternativeGroup> documented)
    {
        if (!group.IsChoice)
        {
            return group;
        }

        // SYNOPSIS can omit the wrappers around a documented nonexclusive branch.
        // Restore that branch only when it covers complete synopsis alternatives;
        // a partial overlap cannot establish where the missing boundaries belong.
        foreach (var candidate in documented.Where(candidate => candidate.IsChoice && !candidate.IsMutuallyExclusive
                     && candidate.Members.All(member => !member.IsRequired)).OrderByDescending(candidate => candidate.PropertyNames.Count))
        {
            var names = candidate.PropertyNames.ToHashSet(StringComparer.Ordinal);
            if (names.SetEquals(group.PropertyNames))
            {
                continue;
            }

            var members = group.Members.Where(member => names.Contains(member.PropertyName)).ToArray();
            var children = group.Groups.Where(child => child.PropertyNames.Any(names.Contains)).ToArray();
            if (members.Length + children.Length < 2
                || !names.SetEquals(members.Select(member => member.PropertyName).Concat(children.SelectMany(child => child.PropertyNames))))
            {
                continue;
            }

            group = group with
            {
                Members = [.. group.Members.Except(members)],
                Groups = [.. group.Groups.Except(children), candidate],
            };
        }

        return group;
    }

    private static CliArgumentGroup MarkOptionalResourceGroups(CliArgumentGroup group, IReadOnlyList<IReadOnlySet<string>> optionalGroups)
    {
        var arguments = group.FlattenArguments().ToArray();
        var optional = arguments.Length > 0 && arguments.All(argument => !argument.IsPositional)
            && (optionalGroups.Any(switches => switches.SetEquals(arguments.Select(argument => argument.SwitchName)))
                || arguments.All(argument => IsIndependentlyOptional(argument, optionalGroups)));
        return group with
        {
            Kind = optional ? group.Kind | CliArgumentGroupKind.Optional : group.Kind,
            Groups = [.. group.Groups.Select(nested => MarkOptionalResourceGroups(nested, optionalGroups))],
        };
    }

    private static bool IsIndependentlyOptional(CliArgumentDefinition argument, IReadOnlyList<IReadOnlySet<string>> optionalGroups)
    {
        var negativeSwitch = GetNegativeSwitch(argument);
        // Prose can collect several independent optional selectors into one group. A
        // default-enabled flag may appear only in its negative form in the synopsis.
        return optionalGroups.Any(switches => switches.Count == 1
            && (switches.Contains(argument.SwitchName) || (negativeSwitch is not null && switches.Contains(negativeSwitch))));
    }

    private static void ApplyRequiredGroups(
        CliArgumentGroup group,
        List<CliOptionDefinition> options,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        List<CliRequiredAlternativeGroup> requiredAlternativeGroups,
        bool required,
        bool allowPresenceRequirements)
    {
        // A group introduced by "Or" is conditional on selecting that alternative.
        if (group.Kind.HasFlag(CliArgumentGroupKind.Alternative)
            && group.Description?.TrimStart().StartsWith("Or ", StringComparison.OrdinalIgnoreCase) == true)
        {
            return;
        }

        if (group.Kind.HasFlag(CliArgumentGroupKind.AtLeastOne)
            || group.Kind.HasFlag(CliArgumentGroupKind.AtMostOne))
        {
            var constraint = CreateAlternativeConstraint(group, options, positionalArguments);
            requiredAlternativeGroups.Add(constraint with
            {
                IsRequired = allowPresenceRequirements && constraint.IsRequired,
            });
            return;
        }

        if (allowPresenceRequirements
            && !group.Kind.HasFlag(CliArgumentGroupKind.Optional)
            && (required || DescribesRequiredBundle(group)))
        {
            if (ApplyMandatoryGroup(group, options, positionalArguments, requiredAlternativeGroups, required))
            {
                return;
            }
        }
        else if (group.Arguments.Any(ArgumentIsConditionallyRequired))
        {
            // Optional bundles still require their mandatory members when any member is supplied.
            requiredAlternativeGroups.Add(CreateAlternativeConstraint(group, options, positionalArguments) with { IsRequired = false });
            return;
        }
        foreach (var nested in group.Groups)
        {
            var inheritsRequiredness = required && IsOrdinaryArgumentBundle(nested);
            ApplyRequiredGroups(nested, options, positionalArguments, requiredAlternativeGroups, inheritsRequiredness, allowPresenceRequirements);
        }
    }

    private static bool DescribesRequiredBundle(CliArgumentGroup group) =>
        CliArgumentGroupParser.DescribesRequiredBundle(group.Description);

    private static bool IsOrdinaryArgumentBundle(CliArgumentGroup group) =>
        group.Kind == CliArgumentGroupKind.None
        && !DescribesRequiredBundle(group)
        && !group.Arguments.Any(ArgumentIsConditionallyRequired);

    private static bool ApplyMandatoryGroup(
        CliArgumentGroup group,
        List<CliOptionDefinition> options,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        List<CliRequiredAlternativeGroup> requiredAlternativeGroups,
        bool requireAllArguments)
    {
        if (!requireAllArguments && !group.Kind.HasFlag(CliArgumentGroupKind.Resource)
            && !group.Arguments.Any(ArgumentIsConditionallyRequired))
        {
            // A mandatory bundle still needs input when no individual member is mandatory.
            requiredAlternativeGroups.Add(CreateAlternativeConstraint(group, options, positionalArguments) with { IsRequired = true });
            return true;
        }

        ApplyRequiredArguments(group, options, positionalArguments, requiredAlternativeGroups, requireAllArguments);
        return false;
    }

    private static CliRequiredAlternativeGroup CreateAlternativeConstraint(
        CliArgumentGroup group,
        IReadOnlyList<CliOptionDefinition> options,
        IReadOnlyList<CliPositionalArgument> positionalArguments)
    {
        var isChoice = group.Kind.HasFlag(CliArgumentGroupKind.AtLeastOne)
                       || group.Kind.HasFlag(CliArgumentGroupKind.AtMostOne);
        var members = new List<CliRequiredAlternativeMember>();
        var nestedGroups = group.Groups.Select(nested => CreateAlternativeConstraint(nested, options, positionalArguments)).ToList();
        foreach (var argument in group.Arguments)
        {
            var argumentMembers = GetRequiredAlternativeMembers(argument, options, positionalArguments).ToArray();
            var required = ArgumentIsRequiredInGroup(group, argument);
            if (argumentMembers.Length > 1)
            {
                // Positive and negated forms are one exclusive branch in any containing group.
                nestedGroups.Add(new CliRequiredAlternativeGroup
                {
                    IsRequired = required,
                    IsMutuallyExclusive = true,
                    Members = argumentMembers,
                });
            }
            else
            {
                members.AddRange(argumentMembers.Select(member => member with { IsRequired = required }));
            }
        }

        return new CliRequiredAlternativeGroup
        {
            IsRequired = !group.Kind.HasFlag(CliArgumentGroupKind.Optional)
                         && (group.Kind.HasFlag(CliArgumentGroupKind.AtLeastOne) || DescribesRequiredBundle(group)),
            IsChoice = isChoice,
            IsMutuallyExclusive = group.Kind.HasFlag(CliArgumentGroupKind.AtMostOne),
            Members = CoalesceAlternativeMembers(members),
            Groups = nestedGroups,
        };
    }

    private static CliRequiredAlternativeMember[] CoalesceAlternativeMembers(IEnumerable<CliRequiredAlternativeMember> members) =>
        [.. members.GroupBy(member => (member.PropertyName, member.OptionSwitch,
            member.PositionalArgumentPhase, member.PositionalArgumentPositionIndex))
            .Select(group => group.First() with { IsRequired = group.Any(member => member.IsRequired) })];

    private static bool ArgumentIsRequiredInGroup(CliArgumentGroup group, CliArgumentDefinition argument) =>
        (group.Kind.HasFlag(CliArgumentGroupKind.Resource) && group.Arguments.Count == 1)
        || ArgumentIsConditionallyRequired(argument);

    internal static bool ArgumentIsConditionallyRequired(CliArgumentDefinition argument) =>
        argument.Description is { } description && (description.Contains(
            "This flag argument must be specified if any of the other arguments in this group are specified.",
            StringComparison.OrdinalIgnoreCase)
            || description.Contains(
                "This positional argument must be specified if any of the other arguments in this group are specified.",
                StringComparison.OrdinalIgnoreCase));

    private static void ApplyRequiredArguments(
        CliArgumentGroup group,
        List<CliOptionDefinition> options,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        List<CliRequiredAlternativeGroup> requiredAlternativeGroups,
        bool requireAllArguments)
    {
        var isResource = group.Kind.HasFlag(CliArgumentGroupKind.Resource);
        foreach (var argument in group.Arguments)
        {
            // Mandatory groups can contain optional settings. Only explicitly mandatory
            // members (or a resource's sole selector) inherit the group's requirement.
            if ((!requireAllArguments || isResource)
                && !ArgumentIsRequiredInGroup(group, argument))
            {
                continue;
            }

            var members = GetRequiredAlternativeMembers(argument, options, positionalArguments).ToArray();
            if (argument.IsPositional)
            {
                if (members.Any(member => positionalArguments.Any(positional =>
                        positional.PropertyName == member.PropertyName && !positional.IsRequired)))
                {
                    requiredAlternativeGroups.Add(new CliRequiredAlternativeGroup { Members = members });
                }

                continue;
            }

            var index = options.FindIndex(option => option.SwitchName == argument.SwitchName
                || option.NegatedSwitchName == argument.SwitchName);
            if (index >= 0)
            {
                if (options[index].IsFlag || members.Length > 1)
                {
                    // Require an emitted flag or one of the documented positive/negated forms.
                    requiredAlternativeGroups.Add(new CliRequiredAlternativeGroup
                    {
                        IsMutuallyExclusive = members.Length > 1,
                        Members = members,
                    });
                }
                else
                {
                    options[index] = options[index] with { IsRequired = true };
                }
            }
        }
    }

    private static IEnumerable<CliRequiredAlternativeMember> GetRequiredAlternativeMembers(
        CliArgumentDefinition argument,
        IReadOnlyList<CliOptionDefinition> options,
        IReadOnlyList<CliPositionalArgument> positionalArguments)
    {
        if (argument.IsPositional)
        {
            var propertyName = NormalizePropertyName(argument.SwitchName);
            return positionalArguments.Where(positional => positional.PropertyName == propertyName)
                .Select(positional => new CliRequiredAlternativeMember
                {
                    PropertyName = positional.PropertyName,
                    PositionalArgumentPhase = positional.Phase,
                    PositionalArgumentPositionIndex = positional.PositionIndex,
                });
        }

        return options.Where(option => option.SwitchName == argument.SwitchName
                || option.NegatedSwitchName == argument.SwitchName
                || (option.IsGeneratedNegation && option.IsFlag && option.SwitchName == $"--no-{argument.SwitchName[2..]}"))
            .Select(option => new CliRequiredAlternativeMember
            {
                OptionSwitch = option.SwitchName,
                PropertyName = option.PropertyName,
            });
    }

    private CliOptionDefinition NormalizeRepeatability(
        CliOptionDefinition option,
        string helpText,
        IReadOnlyList<string> commandParts,
        string? optionDescription)
    {
        if (option.IsFlag
            || option.CSharpType is "bool" or "bool?"
            || option.AcceptsMultipleValues
            || ShouldTreatOptionAsScalar(commandParts, option.SwitchName)
            || !HelpDeclaresRepeatableOption(
                helpText,
                option.SwitchName,
                optionDescription ?? string.Empty))
        {
            return option;
        }

        return option with
        {
            AcceptsMultipleValues = true,
            CSharpType = option.IsKeyValue
                ? option.CSharpType
                : AsCSharpType(option.CSharpType, acceptsMultipleValues: true),
        };
    }

    private IEnumerable<CliOptionDefinition> CreateOptions(
        CliArgumentDefinition argument,
        IReadOnlyList<string> commandParts,
        string helpText)
    {
        var longForm = argument.SwitchName;
        if (string.IsNullOrEmpty(longForm))
        {
            yield break;
        }

        var propertyName = NormalizePropertyName(longForm);
        if (propertyName is null)
        {
            yield break;
        }

        var option = CreateOptionDefinition(argument, longForm, propertyName, commandParts, helpText);
        var negativeSwitch = GetNegativeSwitch(argument);
        if (option.IsFlag && negativeSwitch is not null)
        {
            yield return option with { NegatedSwitchName = negativeSwitch };
            yield break;
        }

        yield return option;

        // A value-taking option can have a separate reset flag. It cannot be
        // represented by a nullable boolean without losing its value contract.
        if (negativeSwitch is not null)
        {
            yield return CreateNegatedOption(option, negativeSwitch, argument.Documentation);
        }
    }

    private static string? GetNegativeSwitch(CliArgumentDefinition argument)
    {
        var negativeSwitch = $"--no-{argument.SwitchName[2..]}";
        return argument.IsNegatable || DescriptionMentionsSwitch(argument.Documentation, negativeSwitch)
            ? negativeSwitch : null;
    }

    private CliOptionDefinition CreateOptionDefinition(
        CliArgumentDefinition argument,
        string longForm,
        string propertyName,
        IReadOnlyList<string> commandParts,
        string helpText)
    {
        var valueHint = argument.ValueHint ?? string.Empty;
        var description = argument.Documentation;
        // Inherited binding documentation must not override an option's own credential syntax or prose.
        var isResourceReference = GeneratorUtils.IsSecretReference(valueHint, argument.Description, description);
        var isFlag = string.IsNullOrEmpty(valueHint) || argument.IsNegatable;
        var hasCompositeSyntax = IsCompositeValueHint(valueHint);
        var isStructuredValue = hasCompositeSyntax
                                || DescriptionDeclaresStructuredValue(description);
        var isKeyValue = IsKeyValue(valueHint, isStructuredValue);
        var (acceptsMultipleValues, isDelimitedList) = GetCollectionBehavior(
            argument, commandParts, helpText, isFlag, hasCompositeSyntax, isStructuredValue, isKeyValue);
        var isNumeric = IsNumericValue(longForm, valueHint, description, isStructuredValue)
                        && !DurationDescriptionPattern().IsMatch(argument.Description ?? string.Empty);
        // A declaration can follow an unpunctuated command example in its own paragraph.
        // Keep those boundaries for inference while generated documentation stays normalized.
        var enumDescription = argument.RawDescription is { } rawDescription
            ? $"{argument.GroupDescription}\n\n{rawDescription}"
            : description;
        var enumDefinition = isStructuredValue ? null : TryDetectEnum(
            GenerateClassName([ToolName, .. commandParts]), propertyName, longForm, valueHint, enumDescription);

        return new CliOptionDefinition
        {
            SwitchName = longForm,
            Aliases = [.. argument.Aliases.Skip(1)],
            ShortForm = argument.Aliases.Count > 0 ? argument.Aliases[0] : null,
            PropertyName = propertyName,
            CSharpType = DetermineCSharpType(
                isFlag,
                acceptsMultipleValues,
                isKeyValue,
                isNumeric,
                enumDefinition),
            Description = AddDelimitedListGuidance(description, isDelimitedList, isNumeric, enumDefinition),
            ValueShapeDescription = argument.Description ?? string.Empty,
            AllowsEmptyValue = AllowsEmptyScalarValue(argument.Description, isFlag, acceptsMultipleValues),
            // Cloud Tasks encodes explicitly supplied inline body data verbatim.
            AllowsBlankValue = longForm == "--body-content" && valueHint == "BODY_CONTENT",
            IsFlag = isFlag,
            IsRequired = false,
            AcceptsMultipleValues = acceptsMultipleValues,
            CollectionSeparator = isDelimitedList ? "," : null,
            IsKeyValue = isKeyValue,
            IsNumeric = isNumeric,
            ValueSeparator = isFlag ? " " : "=",
            EnumDefinition = enumDefinition,
            IsResourceReference = isResourceReference,
            IsSecret = !isResourceReference && GeneratorUtils.IsSecretOption(propertyName, isFlag, argument.Description)
        };
    }

    private static bool AllowsEmptyScalarValue(string? description, bool isFlag, bool acceptsMultipleValues) =>
        !isFlag && !acceptsMultipleValues && EmptyStringValuePattern().IsMatch(description ?? string.Empty);

    private (bool AcceptsMultipleValues, bool IsDelimitedList) GetCollectionBehavior(
        CliArgumentDefinition argument,
        IReadOnlyList<string> commandParts,
        string helpText,
        bool isFlag,
        bool hasCompositeSyntax,
        bool isStructuredValue,
        bool isKeyValue)
    {
        var valueHint = argument.ValueHint ?? string.Empty;
        var isKnownScalar = ShouldTreatOptionAsScalar(commandParts, argument.SwitchName);
        var repeatsSwitch = !isFlag && (DescriptionDeclaresRepeatedSwitch(argument.Description, argument.SwitchName)
            || GroupRepeatedSwitchDescriptionPattern().IsMatch(argument.GroupDescription ?? string.Empty)
            || HelpOptionBlockMatches(helpText, argument.SwitchName,
                block => DescriptionDeclaresRepeatedSwitch(block, argument.SwitchName)));
        var isDelimitedList = UsesCommaSeparatedList(
            valueHint, argument.Description, isFlag, isStructuredValue, isKeyValue, isKnownScalar, repeatsSwitch);
        var acceptsMultipleValues = isDelimitedList
                                    || (!isKnownScalar && repeatsSwitch)
                                    || ((!isKnownScalar || valueHint.Contains("...", StringComparison.Ordinal))
                                        && AcceptsMultipleValues(argument.SwitchName, valueHint, argument.Description, isFlag, hasCompositeSyntax));
        return (acceptsMultipleValues, isDelimitedList);
    }

    private static bool DescriptionDeclaresRepeatedSwitch(string? description, string switchName) =>
        RepeatedSwitchDescriptionPattern().IsMatch(description ?? string.Empty)
        || NamedRepeatedSwitchDescriptionPattern().Matches(description ?? string.Empty)
            .Any(match => match.Groups["switch"].Value.Equals(switchName, StringComparison.OrdinalIgnoreCase));

    private static bool UsesCommaSeparatedList(
        string valueHint,
        string? description,
        bool isFlag,
        bool isStructuredValue,
        bool isKeyValue,
        bool isKnownScalar,
        bool repeatsSwitch) =>
        !isFlag
        && (!isStructuredValue || isKeyValue || RepeatedPairValueHintPattern().IsMatch(valueHint))
        && !isKnownScalar
        // Repeating a switch preserves boundaries between structured records. Merely
        // accepting multiple values does not distinguish a list from repeated switches.
        && !repeatsSwitch
        && ((valueHint.Contains(',') && valueHint.Contains("...", StringComparison.Ordinal))
            || CommaSeparatedListDescriptionPattern().IsMatch(description ?? string.Empty));

    private static string? AddDelimitedListGuidance(
        string? description,
        bool isDelimitedList,
        bool isNumeric,
        CliEnumDefinition? enumDefinition)
    {
        if (!isDelimitedList || isNumeric || enumDefinition is not null)
        {
            return description;
        }

        const string guidance = "Collection entries are joined with commas into one option value. "
            + "For entries containing commas, supply one pre-escaped list value using gcloud topic escaping "
            + "(https://cloud.google.com/sdk/gcloud/reference/topic/escaping).";
        return string.IsNullOrWhiteSpace(description) ? guidance : $"{description} {guidance}";
    }

    private static bool AcceptsMultipleValues(
        string switchName,
        string valueHint,
        string? description,
        bool isFlag,
        bool hasCompositeSyntax) =>
        !isFlag
        && (DescriptionDeclaresValueList(description)
            || DescriptionDeclaresRepeatedSwitch(description, switchName)
            || DescriptionDeclaresRepeatableOption(description ?? string.Empty)
            || (!hasCompositeSyntax && valueHint.Contains("..."))
            || DescriptionRepeatsStructuredOption(description, switchName));

    private static bool IsNumericValue(
        string switchName,
        string valueHint,
        string? description,
        bool isStructuredValue) =>
        !IsTextualIdentifierOption(switchName)
        && !IsFilePathHint(switchName, valueHint)
        && !isStructuredValue
        && !DescriptionDeclaresTextualCategories(description)
        && IsNumericHint(valueHint);

    private static bool IsKeyValue(string valueHint, bool isStructuredValue) =>
        valueHint.Contains("KEY=VALUE")
        || (!isStructuredValue && valueHint.Contains("=VALUE,"));

    private static CliOptionDefinition CreateNegatedOption(
        CliOptionDefinition option,
        string negativeSwitch,
        string? description)
    {
        var propertyName = $"No{option.PropertyName}";
        return option with
        {
            SwitchName = negativeSwitch,
            Aliases = [],
            ShortForm = null,
            PropertyName = propertyName,
            CSharpType = "bool?",
            Description = $"Negates {option.SwitchName}. {description}",
            IsGeneratedNegation = true,
            IsFlag = true,
            ValueArity = CliOptionValueArity.Required,
            AcceptsMultipleValues = false,
            GroupValues = false,
            CollectionSeparator = null,
            IsCollection = false,
            IsKeyValue = false,
            IsNumeric = false,
            IsSecret = GeneratorUtils.IsSecretOption(propertyName, isFlag: true),
            SecretValueKeys = [],
            ValueSeparator = " ",
            EnumDefinition = null,
            ValidationConstraints = null,
        };
    }

    private static bool DescriptionMentionsSwitch(string? description, string switchName) =>
        !string.IsNullOrEmpty(description)
        && Regex.IsMatch(
            description,
            $@"(?<![\w-]){Regex.Escape(switchName)}(?![\w-])",
            RegexOptions.IgnoreCase);

    private static CliArgumentDefinition? ParseGcloudArgument(string line)
    {
        var match = GcloudFlagPattern().Match(line);
        if (!match.Success)
        {
            return null;
        }

        var negatable = match.Groups["negatable"].Success;
        var name = negatable
            ? $"--{match.Groups["negatableName"].Value}"
            : match.Groups["long"].Value;

        return new CliArgumentDefinition
        {
            SwitchName = name,
            Aliases = match.Groups["alias"].Success ? [match.Groups["alias"].Value] : [],
            ValueHint = match.Groups["value"].Value,
            IsNegatable = negatable,
            // Same tab-aware units as the CliArgumentGroupParser comparisons.
            Indentation = GetIndentation(match.Groups["indent"].Value),
        };
    }

    private static CliArgumentDefinition? ParseGcloudResourceArgument(string line)
    {
        if (ParseGcloudArgument(line) is { } option)
        {
            return option;
        }

        var match = ResourceOperandPattern().Match(line);
        if (!match.Success)
        {
            return null;
        }

        return new CliArgumentDefinition
        {
            SwitchName = UsageSynopsisParser.GetOperandPropertyName(match.Groups["operand"].Value)!,
            IsPositional = true,
            ValueHint = line.Trim(),
            Indentation = GetIndentation(line),
        };
    }

    [GeneratedRegex(@"^[ \t]+\[?(?:--[ \t]+)?(?<operand>(?:(?:\[[^\s]+\]|\([^()\s]+\)):?)?(?<name>[A-Z][A-Z0-9_/-]*))(?:[ \t]+\[?\k<operand>)?(?:[ \t]*\.\.\.)?\]*[ \t]*$")]
    private static partial Regex ResourceOperandPattern();

    private IReadOnlyList<CliPositionalArgument> ParsePositionalArguments(
        UsageSynopsisParseResult usage, string[] commandPath, IReadOnlyList<CliArgumentGroup> groups,
        IReadOnlyList<CliOptionDefinition> options)
    {
        var usageArguments = GetPositionalArguments(usage, options);
        var arguments = groups.SelectMany(group => group.FlattenArguments())
            .Where(argument => argument.IsPositional)
            .Select((argument, index) =>
            {
                var propertyName = NormalizePropertyName(argument.SwitchName)!;
                var synopsisArgument = usageArguments.FirstOrDefault(candidate =>
                    candidate.PropertyName.Equals(propertyName, StringComparison.OrdinalIgnoreCase));
                if (synopsisArgument is null && usage.HasExtractedSynopses)
                {
                    throw new InvalidOperationException(
                        $"{string.Join(" ", commandPath)} synopsis omits declared positional operand '{argument.SwitchName}'; "
                        + "its order and requiredness cannot be inferred safely.");
                }

                var variadic = argument.ValueHint?.Contains("...", StringComparison.Ordinal) == true;
                var required = argument.ValueHint?.StartsWith('[') != true;
                return (synopsisArgument ?? new CliPositionalArgument
                {
                    PropertyName = propertyName,
                    CSharpType = (variadic ? "IEnumerable<string>" : "string") + (required ? "" : "?"),
                    PositionIndex = index,
                    IsRequired = required,
                    IsVariadic = variadic,
                }) with
                {
                    Description = argument.Documentation,
                    IsSecret = GeneratorUtils.IsSecretOption(propertyName, false, argument.Description),
                };
            })
            .OrderBy(argument => argument.PositionIndex);
        return CliPositionalArgument.MergeDuplicates(arguments);
    }

    private static bool IsNumericHint(string hint)
        => NumericHintPattern().IsMatch(hint);

    private static bool IsTextualIdentifierOption(string switchName)
        => switchName.Equals("--project", StringComparison.OrdinalIgnoreCase)
            || switchName.Equals("--billing-account", StringComparison.OrdinalIgnoreCase)
            || switchName.EndsWith("-serial-number", StringComparison.OrdinalIgnoreCase)
            || (switchName.Contains("service-account", StringComparison.OrdinalIgnoreCase)
                && !switchName.EndsWith("-project-number", StringComparison.OrdinalIgnoreCase));

    private static bool IsCompositeValueHint(string valueHint)
        => (valueHint.StartsWith('[') && valueHint.Contains('='))
            || valueHint.Count(character => character == '=') > 1;

    private static bool IsFilePathHint(string switchName, string valueHint)
        => switchName.EndsWith("-file", StringComparison.OrdinalIgnoreCase)
            || switchName.EndsWith("-path", StringComparison.OrdinalIgnoreCase)
            || FilePathHintPattern().IsMatch(valueHint);

    private static bool DescriptionDeclaresTextualCategories(string? description)
        => !string.IsNullOrEmpty(description)
            && TextualCategoriesPattern().IsMatch(description);

    private static bool DescriptionDeclaresStructuredValue(string? description)
        => description?.Contains("Shorthand Example:", StringComparison.OrdinalIgnoreCase) is true
           || description?.Contains("JSON Example:", StringComparison.OrdinalIgnoreCase) is true
           || description?.Contains("YAML Example:", StringComparison.OrdinalIgnoreCase) is true
           || description?.Contains("File Example:", StringComparison.OrdinalIgnoreCase) is true;

    private static bool DescriptionRepeatsStructuredOption(string? description, string switchName)
    {
        if (string.IsNullOrEmpty(description))
        {
            return false;
        }

        const string shorthandMarker = "Shorthand Example:";
        var shorthandStart = description.IndexOf(shorthandMarker, StringComparison.OrdinalIgnoreCase);
        if (shorthandStart < 0)
        {
            return false;
        }

        shorthandStart += shorthandMarker.Length;
        var exampleEnd = StructuredExampleEndMarkers
            .Select(marker => description.IndexOf(marker, shorthandStart, StringComparison.OrdinalIgnoreCase))
            .Where(index => index >= 0)
            .DefaultIfEmpty(description.Length)
            .Min();
        var shorthandExample = description[shorthandStart..exampleEnd];

        return Regex.Count(
            shorthandExample,
            $@"(?<![\w-]){Regex.Escape(switchName)}=",
            RegexOptions.IgnoreCase) > 1;
    }

    private static bool DescriptionDeclaresValueList(string? description)
        => description?.StartsWith("List of ", StringComparison.OrdinalIgnoreCase) is true;

    private static CliEnumDefinition? TryDetectEnum(
        string className, string propertyName, string switchName, string valueHint, string? description)
    {
        if (string.IsNullOrEmpty(description))
        {
            return null;
        }

        // Standalone declarations may spell the metavar's underscores as whitespace.
        // Only this metavar or generic "Value" describes the option's complete choices.
        // Conditional clauses and lists belonging to other options must not narrow its type.
        var metavar = valueHint.TrimStart('[').Split([',', '[', ']'], 2)[0].Trim();
        var declarations = RequiredEnumValuesPattern().Matches(description)
            .Where(match => !match.Groups["subject"].Success
                || match.Groups["subject"].Value.Equals("value", StringComparison.OrdinalIgnoreCase)
                || string.Join('_', match.Groups["subject"].Value.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries))
                    .Equals(metavar, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (declarations.Length > 0)
        {
            var values = declarations
                .SelectMany(match => match.Groups["value"].Captures.Select(capture => capture.Value))
                .Distinct()
                .ToArray();

            if (values.Length >= 2 && values.Length <= 12 && values.All(v => v.Length < 25))
            {
                return OptionEnumFactory.TryCreate(className, propertyName, switchName, values);
            }
        }

        // Pattern 2: "; one of value1, value2" at end of description
        var match = InlineEnumValuesPattern().Match(description);
        if (match.Success)
        {
            var values = match.Groups["value"].Captures.Select(capture => capture.Value)
                .Distinct()
                .ToArray();

            if (values.Length >= 2 && values.Length <= 12 && values.All(v => v.Length < 25))
            {
                return OptionEnumFactory.TryCreate(className, propertyName, switchName, values);
            }
        }

        return null;
    }

    private static string DetermineCSharpType(
        bool isFlag,
        bool acceptsMultipleValues,
        bool isKeyValue,
        bool isNumeric,
        CliEnumDefinition? enumDef)
    {
        if (isFlag)
        {
            return "bool?";
        }

        if (enumDef is not null)
        {
            return AsCSharpType($"{enumDef.EnumName}?", acceptsMultipleValues);
        }

        if (isKeyValue)
        {
            return "IReadOnlyList<KeyValue>?";
        }

        var scalarType = isNumeric ? "int" : "string";
        return acceptsMultipleValues ? $"IEnumerable<{scalarType}>?" : $"{scalarType}?";
    }

    #endregion

    #region Regex Patterns

    private const string RepeatableSwitchRegex =
        @"(?:repeatable"
        + @"|repeat\s+to\s+add\s+more"
        + @"|repeat\s+or\s+comma-separate\s+for\s+multiple"
        + @"|(?:(?:can|must|should)\s+be|may\s*be)\s+repeated"
        + @"|(?:is|are)\s+(?:(?:a|an)\s+)?(?:repeatable|repeated)"
        + @"|repeated\s+(?:flag|argument|option)"
        + @"|(?:multiples?|multiple\s+[\w-]+)\s+(?:are\s+)?supported\s+by\s+passing\s+"
        + @"(?:--?[\w-]+|(?<exampleQuote>['""`])--?[\w-]+(?:\s+[^'""`\r\n]+)?\k<exampleQuote>)\s+multiple\s+times"
        + @"|(?:(?:can|must|should)\s+be|may\s*be|is)\s+"
        + @"(?:specified|supplied|provided|used|passed|set|given)\s+"
        + @"(?:(?:one|zero)\s+or\s+more\s+times|multiple\s+times|more\s+than\s+once)"
        + @"|(?:to\s+[^.!?;\r\n]+,\s*)?(?:specify|supply|provide|use|pass|set|give)\s+"
        + @"(?:this|the)\s+(?:flag|argument|option)\s+(?:multiple\s+times|more\s+than\s+once)"
        + @"|(?:accepts?|specify|supply|provide|use|pass|set|give|supports?|takes?|contains?)\s+"
        + @"(?:multiple\s+times|more\s+than\s+once))";

    private const string StatusPrefixPattern = @"(?:\((?:DEPRECATED|ALPHA|BETA)\)\s+)*";

    [GeneratedRegex(@"(?:^|[.!?]\s+)\s*" + StatusPrefixPattern
        + @"(?:(?:this|the)\s+)?(?:(?:flag|argument|option)\s+)?"
        + RepeatableSwitchRegex + @"\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex RepeatedSwitchDescriptionPattern();

    [GeneratedRegex(@"(?:^|[.!?]\s+)\s*(?:these|the following)\s+(?:flags|arguments|options)\s+"
        + RepeatableSwitchRegex + @"\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex GroupRepeatedSwitchDescriptionPattern();

    [GeneratedRegex(@"(?:^|[.!?]\s+)\s*" + StatusPrefixPattern
        + @"(?:(?:to\s+[^.!?;\r\n]+,\s*)?(?:specify|supply|provide|use|pass|set|give)\s+"
        + @"(?:the\s+)?(?<switch>--?[\w-]+)\s+(?:(?:flag|argument|option)\s+)?"
        + @"(?:multiple\s+times|more\s+than\s+once)"
        + @"|(?:the\s+)?(?<switch>--?[\w-]+)\s+(?:(?:flag|argument|option)\s+)?"
        + RepeatableSwitchRegex
        + @"|(?:additionally,\s*)?each\s+(?<switch>--?[\w-]+)\s+(?:arg|argument|flag|option)\b)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex NamedRepeatedSwitchDescriptionPattern();

    [GeneratedRegex(@"(?:^|[.!?]\s+)" + StatusPrefixPattern
        + @"(?:(?:(?:at (?:most|least)|exactly) one) of these (?:can|must) be specified:\s+)*"
        + @"(?:(?:(?:this|the)\s+(?:flag|option|argument|value)|(?:the\s+)?string\s+value)\s+"
        + @"(?:must|should|can|may)\s+(?:follow|use|be)\s+(?:(?!--)[^.!?:])*:\s*)?"
        + @"(?:(?:this|the)\s+(?:flag|argument|option|value)\s+|(?:this|it)\s+)?"
        + @"(?:(?:is|accepts?|expects?|specif(?:y|ies)|takes?|contains?|(?:must|can|may)\s+be)\s+)?"
        + @"(?:(?:a|the)\s+)?(?:single\s+[\w-]+(?:\s+[\w-]+)*\s+or\s+(?:a\s+)?)?"
        + @"comma[- ](?:sep[ae]rated|delimited)\s+(?:list|string)\b"
        // Unqualified subjects describe the option only in its opening sentence. Later
        // sentences may describe fields inside a configuration file instead.
        + @"|(?:^|[.!?]\s+(?:this|the)\s+(?:flag|argument|option)\s+)"
        + @"(?:(?!--)[^.!?])*?[,([]\s*sep[ae]rated\s+by\s+commas\b"
        // A repeated subject links the passive sentence to the option's string value.
        + @"|^" + StatusPrefixPattern + @"(?:a|the)\s+string\s+of\s+(?:[\w-]+\s+)*(?<subject>[\w-]+)\.\s+"
        + @"\k<subject>\s+are\s+sep[ae]rated\s+by\s+commas\b"
        + @"|(?:^|[.!?]\s+)" + StatusPrefixPattern + @"(?:provide|supply|pass|specify|use)\s+"
        + @"(?:[a-z][\w-]*\s+)+as\s+(?:a\s+)?comma[- ](?:sep[ae]rated|delimited)\s+(?:list|string)\b"
        + @"|(?:^|[.!?]\s+)(?:you\s+can\s+)?specify\s+(?:a\s+)?list\s+of\s+[^.!?]+,\s*"
        + @"sep[ae]rated\s+(?:by|with)\s+commas\b"
        + @"|(?:^|[.!?]\s+)" + StatusPrefixPattern + @"use\s+commas\s+to\s+(?:separate|delimit)\s+"
        + @"(?:(?:the|individual|multiple)\s+)?[a-z][\w-]*(?=\s*(?:[.!?]|$))", RegexOptions.IgnoreCase)]
    private static partial Regex CommaSeparatedListDescriptionPattern();

    [GeneratedRegex(@"^(?<outer>\[)?(?<key>[A-Z][A-Z0-9_-]*)=(?<value>[A-Z][A-Z0-9_-]*),(?:\[\k<key>=\k<value>,\.{3}\]|\.{3})(?(outer)\])$")]
    private static partial Regex RepeatedPairValueHintPattern();

    /// <summary>
    /// Matches gcloud flag patterns:
    /// --flag
    /// --[no-]flag
    /// --option=VALUE
    /// Default annotations are display text and may contain spaces, such as Python enum representations.
    /// </summary>
    [GeneratedRegex(
        @"^(?<indent>[ \t]+)(?:(?<negatable>--\[no-\])(?<negatableName>\w[\w-]*)|(?<long>--\w[\w-]*))(?:=(?<value>[^\r\n;]+?))?(?:,\s*(?<alias>-[\w-]+)(?:[ =]\S+)?)?(?:;\s*default=[^\r\n]+)?$")]
    private static partial Regex GcloudFlagPattern();

    [GeneratedRegex("(?<option>--[\\w-]+=VALUE)\\s*;\\s*default=(?:\"(?:\\\\.|[^\"\\\\])*\"|'(?:\\\\.|[^'\\\\])*'|<[^>\\r\\n]+>|[^\\s\\]\\)]+)")]
    private static partial Regex SynopsisDefaultAnnotationPattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:counts?|numbers?|sizes?|timeouts?|seconds|iops)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase)]
    private static partial Regex NumericHintPattern();

    [GeneratedRegex(@"\bdurations?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DurationDescriptionPattern();

    [GeneratedRegex(@"(?:(?<![\w-])(?:an?\s+)?empty\s+string\s+means\s+(?:that\s+)?(?:the\s+)?default(?:\s+\w+)*\s+behaviou?r(?:\s+is\s+used)?(?=\s*(?:[.!?]|$))"
        + @"|(?:^|[.!?]\s+)(?:specify|set|pass|provide|use)\s+(?:an?\s+)?empty\s+string\s+to\s+(?:clear|reset|revert|restore)\b"
        + @"|(?:^|[.!?]\s+)to\s+(?:clear|reset|revert|restore)\b[^.!?]*,\s*(?:specify|set|pass|provide|use)\s+(?:an?\s+)?empty\s+string\b"
        + @"|(?:^|[.!?]\s+)specifying\s+an?\s+empty\s+string\s+will\s+assign\s+an?\s+ephemeral\s+IP\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyStringValuePattern();

    [GeneratedRegex(
        @"(?:^|[.!?]\s+)(?:this\s+is\s+)?an\s+alias\s+for\s+passing\s+(?:an?|the)\s+empty\s+string\s+to\s+['\u0060]?(?<switch>--[\w-]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmptyStringAliasTargetPattern();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9])(?:file|filename|filepath|path)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase)]
    private static partial Regex FilePathHintPattern();

    [GeneratedRegex(
        @"\bmust be one of:\s*[A-Za-z][A-Za-z0-9_-]*\b",
        RegexOptions.IgnoreCase)]
    private static partial Regex TextualCategoriesPattern();
    [GeneratedRegex(@"^\s{5}(\w[\w-]*)\s*$", RegexOptions.Multiline)]
    private static partial Regex SubcommandPattern();

    [GeneratedRegex(@"^NAME\s*\n\s+gcloud[^\n]+-\s*(.+?)(?=\n\n|\nSYNOPSIS)", RegexOptions.Singleline)]
    private static partial Regex CommandDescriptionPattern();

    // Capture each choice separately so final conjunctions cannot become values. Reject a
    // remaining separator, conjunction, or prose tail rather than generating a partial enum.
    private const string EnumChoiceListRegex = @"(?<value>[a-zA-Z][a-zA-Z0-9_-]*)(?:(?:,\s*(?:(?:or|and)\s+)?|\s+(?:or|and)\s+)(?<value>[a-zA-Z][a-zA-Z0-9_-]*))+(?![a-zA-Z0-9_-]|\s*(?:,|\b(?:and|or)\b))(?=\s*(?:[.!?]|\z))";

    // A command example may end without sentence punctuation. Only that paragraph
    // boundary starts a new declaration; a blank line after conditional prose does not.
    private const string EnumDeclarationBoundaryRegex = @"(?:^\s*|(?<=[.!?])\s+|(?:^|\n)[ \t]*\$[ \t]+gcloud\b[^\n]*(?:\n[ \t]+\S[^\n]*)*\n[ \t]*\n\s*)";

    [GeneratedRegex(EnumDeclarationBoundaryRegex + @"(?:(?:the\s+)?(?<subject>[a-zA-Z][a-zA-Z0-9_-]*(?:\s+[a-zA-Z][a-zA-Z0-9_-]*)*)\s+)?must\s+be\s+one\s+of:?\s*" + EnumChoiceListRegex, RegexOptions.IgnoreCase)]
    private static partial Regex RequiredEnumValuesPattern();

    [GeneratedRegex(@";\s*one\s+of\s+" + EnumChoiceListRegex, RegexOptions.IgnoreCase)]
    private static partial Regex InlineEnumValuesPattern();

    #endregion
}
