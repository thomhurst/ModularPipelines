using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ModularPipelines.Attributes;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;

/// <summary>
/// CLI-first scraper for Cobra-based CLIs (helm, docker, kubectl).
/// Cobra has a consistent help format that makes it ideal for CLI-first parsing.
///
/// Cobra help format:
/// Usage:
///   command [subcommand] [flags]
///
/// Available Commands:
///   subcommand    Description
///
/// Flags:
///   -s, --long type    Description
///       --flag         Boolean flag
///
/// Global Flags:
///   -g, --global type  Global option
/// </summary>
public abstract partial class CobraCliScraper(ICliCommandExecutor executor, IHelpTextCache helpCache, ILogger logger) : CliScraperBase(executor, helpCache, logger)
{
    // ScrapeAsync is now provided by CliScraperBase - no need to override

    protected override UsageSynopsisParseResult ParseUsageSynopsis(string[] commandPath, string helpText) =>
        base.ParseUsageSynopsis(commandPath, PreserveCommandGroupPlaceholders ? helpText
            : UsageSynopsisParser.NormalizeSubcommandChoices(helpText,
                ExtractSubcommands(commandPath, helpText).ToHashSet(StringComparer.Ordinal)));

    /// <inheritdoc />
    protected override bool HelpMatchesCommandPath(string[] commandPath, string helpText)
    {
        if (commandPath.Length == 1)
        {
            return true;
        }

        var usage = ParseUsageSynopsis(commandPath, helpText);
        return !usage.HasExtractedSynopses || usage.CommandMatched;
    }

    /// <summary>
    /// Extracts subcommand names from Cobra-style help text.
    /// Handles multiple command sections (Common Commands, Management Commands, etc.)
    /// </summary>
    protected override IEnumerable<string> ExtractSubcommands(string helpText)
    {
        var subcommands = new List<string>();
        var seenCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Normalize line endings for consistent parsing
        var normalizedText = helpText.Replace("\r\n", "\n").Replace("\r", "\n");

        // Find ALL command sections (Common Commands, Management Commands, Swarm Commands, Commands)
        var commandsSectionMatches = CommandsSectionPattern().Matches(normalizedText);
        if (commandsSectionMatches.Count == 0)
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("[{Tool}] No command sections found in help text using CommandsSectionPattern", ToolName);
            }
            return subcommands;
        }

        if (Logger.IsEnabled(LogLevel.Debug))
        {
            Logger.LogDebug("[{Tool}] Found {Count} command sections in help text", ToolName, commandsSectionMatches.Count);
        }

        foreach (Match commandsSectionMatch in commandsSectionMatches)
        {
            var section = GetSectionContent(normalizedText, commandsSectionMatch);

            // Some CLIs omit the colon on real section headings. For those headings,
            // require an indented command row so title-cased prose cannot open a section.
            if (!commandsSectionMatch.Value.TrimEnd().EndsWith(':')
                && !ContainsIndentedCommandRow(section))
            {
                continue;
            }

            var sectionCommandCount = AddSectionSubcommands(section, seenCommands, subcommands);

            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("[{Tool}] Extracted {Count} commands from section '{Section}'",
                    ToolName, sectionCommandCount, commandsSectionMatch.Value.Trim());
            }
        }

        // If no subcommands found, log diagnostic info
        if (subcommands.Count == 0)
        {
            Logger.LogWarning(
                "[{Tool}] No subcommands extracted from Cobra help. Help text length: {Length}. First 500 chars: {Preview}",
                ToolName,
                normalizedText.Length,
                normalizedText.Length > 500 ? normalizedText[..500] : normalizedText);
        }

        return subcommands;
    }

    private static string GetSectionContent(string helpText, Match header)
    {
        var sectionStart = header.Index + header.Length;
        var nextSection = SectionHeaderPattern().Match(helpText, sectionStart);
        var sectionEnd = nextSection.Success ? nextSection.Index : helpText.Length;
        return helpText[sectionStart..sectionEnd];
    }

    private static int AddSectionSubcommands(
        string section,
        HashSet<string> seenCommands,
        List<string> subcommands)
    {
        var count = 0;
        foreach (var line in section.Split('\n'))
        {
            // Cobra separates its command table from trailing guidance with a blank line.
            if (count > 0 && string.IsNullOrWhiteSpace(line))
            {
                break;
            }

            var match = SubcommandLinePattern().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var commandName = match.Groups["name"].Value.Trim();
            if (!IsValidCommandPart(commandName)
                || commandName.Contains(' ')
                || !seenCommands.Add(commandName))
            {
                continue;
            }

            subcommands.Add(commandName);
            count++;
        }

        return count;
    }

    protected override bool IsValidDiscoveredSubcommand(string subcommand) =>
        IsValidCommandPart(subcommand);

    private static bool ContainsIndentedCommandRow(string section) =>
        section.Split('\n')
            .Where(static line => line.Length > 0 && char.IsWhiteSpace(line[0]))
            .Select(line => SubcommandLinePattern().Match(line))
            .Any(match => match.Success
                          && IsValidCommandPart(match.Groups["name"].Value.Trim()));

    /// <summary>
    /// Parses a Cobra command from its help text.
    /// </summary>
    protected override Task<CliCommandDefinition?> ParseCommandAsync(
        string[] commandPath,
        string helpText,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Shared traversal must pass its parsed synopsis.");

    protected override Task<CliCommandDefinition?> ParseCommandAsync(
        string[] commandPath,
        string helpText,
        UsageSynopsisParseResult usage,
        CancellationToken cancellationToken)
    {
        var commandParts = commandPath.Skip(1).ToArray(); // Skip tool name

        if (commandParts.Length == 0)
        {
            // This is just the root command, skip it
            return Task.FromResult<CliCommandDefinition?>(null);
        }

        // Skip commands with invalid parts (e.g., "docker --tlsverify container", "docker run HEALTHCHECK")
        if (commandParts.Any(part => part.StartsWith("--") || !IsValidCommandPart(part)))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("Skipping invalid command path: {Command}", string.Join(" ", commandPath));
            }
            return Task.FromResult<CliCommandDefinition?>(null);
        }

        // Validate that help output represents a real command (not an error or wrong command)
        if (!IsValidCommandHelp(helpText, commandParts))
        {
            if (Logger.IsEnabled(LogLevel.Debug))
            {
                Logger.LogDebug("Skipping command with invalid help output: {Command}", string.Join(" ", commandPath));
            }
            return Task.FromResult<CliCommandDefinition?>(null);
        }

        // Get the first subcommand for grouping. Record only tool-specific identifier
        // overrides so they do not affect naming for other Cobra tools.
        var commandGroupIdentifier = NormalizeCommandIdentifier(commandParts[0]);
        var commandGroupIdentifierOverride = commandGroupIdentifier.Equals(
            ToPascalCase(commandParts[0]),
            StringComparison.Ordinal)
            ? null
            : commandGroupIdentifier;
        var subDomain = commandParts.Length > 1 ? commandGroupIdentifier : null;

        // Parse description from synopsis or first line
        var description = ExtractDescription(helpText);

        // Parse options from the help text
        var options = ApplyOptionFixes(commandParts, ParseOptions(helpText, commandParts));
        options = ApplyUsageRequiredOptions([.. options], usage);

        // Parse positional arguments from usage/synopsis text
        var positionalArgs = ApplyPositionalArgumentFixes(
            commandParts,
            GetPositionalArguments(usage, options));

        // Extract enums from options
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
            DocumentationUrl = null, // CLI-first, no URL
            Options = options,
            PositionalArguments = positionalArgs,
            UsageSynopsis = usage.Synopsis,
            HasOperandTakingUsage = usage.HasOperandTokens,
            SubDomainGroup = subDomain,
            CommandGroupIdentifierOverride = commandGroupIdentifierOverride,
            Enums = enums,
        };

        return Task.FromResult<CliCommandDefinition?>(command);
    }

    /// <summary>
    /// Extracts description from help text.
    /// </summary>
    private static string? ExtractDescription(string helpText)
    {
        var lines = helpText.Split('\n');
        var insideUsageSection = false;
        var description = new List<string>();

        // Skip empty lines and look for the first non-usage, non-section line
        foreach (var line in lines)
        {
            var trimmed = line.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                if (description.Count > 0)
                {
                    break;
                }

                insideUsageSection = false;
                continue;
            }

            if (trimmed.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase))
            {
                if (description.Count > 0)
                {
                    break;
                }

                insideUsageSection = true;
                continue;
            }

            if (insideUsageSection)
            {
                continue;
            }

            if (DescriptionSectionHeaderPattern().IsMatch(trimmed))
            {
                break;
            }

            // Skip section headers
            if (trimmed.EndsWith(':'))
            {
                if (description.Count > 0)
                {
                    break;
                }

                continue;
            }

            // Skip usage lines
            if (trimmed.Contains("[command]") ||
                trimmed.Contains("[flags]") ||
                trimmed.StartsWith("> ") ||
                trimmed.StartsWith("$ "))
            {
                continue;
            }

            description.Add(trimmed);
        }

        return description.Count == 0 ? null : string.Join(" ", description);
    }
    /// <summary>
    /// Parses options from Cobra-style help text.
    /// Handles both standard Cobra format (Docker, Helm) and kubectl's variant.
    /// </summary>
    protected virtual IReadOnlyList<CliOptionDefinition> ParseOptions(string helpText, string[] commandParts)
    {
        helpText = NormalizeQuotedOptionDefaults(helpText);

        // Find Flags, Options, and Global Flags sections
        var flagsSections = ExtractFlagsSections(helpText);

        // Also check for "Options:" section (kubectl style)
        var optionsSections = ExtractOptionsSections(helpText);
        flagsSections.AddRange(optionsSections);
        return ParseOptionSections(helpText, commandParts, flagsSections);
    }

    /// <summary>
    /// Omits root persistent flags from inherited sections while retaining local replacements
    /// and flags inherited from intermediate commands. Tools opt in after auditing their root.
    /// </summary>
    protected IReadOnlyList<CliOptionDefinition> ParseOptionsWithoutRootGlobals(string helpText, string[] commandParts)
    {
        var sections = ExtractFlagsSections(helpText, excludeGlobalFlags: true);
        sections.AddRange(ExtractOptionsSections(helpText));
        var localOptions = ParseOptionSections(helpText, commandParts, sections);
        var inheritedOptions = ParseNamedOptionSection(helpText, "Global Flags", commandParts);
        var globals = EffectiveGlobalOptions;
        var globalSwitches = globals.Select(option => option.SwitchName).ToHashSet(StringComparer.Ordinal);
        CliGlobalOptionMerger.Merge(globals,
            inheritedOptions.Where(option => globalSwitches.Contains(option.SwitchName)));
        var occupiedSwitches = localOptions.Select(option => option.SwitchName)
            .Concat(globalSwitches)
            .ToHashSet(StringComparer.Ordinal);
        return [.. localOptions, .. inheritedOptions
            .Where(option => !occupiedSwitches.Contains(option.SwitchName))];
    }

    /// <summary>
    /// Parses one explicitly identified option section without treating ordinary root flags as inherited.
    /// </summary>
    protected IReadOnlyList<CliOptionDefinition> ParseNamedOptionSection(string helpText, string sectionName, string[] commandParts)
    {
        helpText = NormalizeQuotedOptionDefaults(helpText);
        var header = SectionHeaderPattern().Matches(helpText)
            .FirstOrDefault(match => match.Value.Trim().TrimEnd(':').Equals(sectionName, StringComparison.OrdinalIgnoreCase));
        return header is null
            ? []
            : ParseOptionSections(helpText, commandParts, [GetSectionContent(helpText, header)]);
    }

    // Defaults only supply a type hint. Join their physical lines before section/row
    // discovery so template content cannot masquerade as headings or option rows.
    private static string NormalizeQuotedOptionDefaults(string helpText) =>
        QuotedOptionDefaultPattern().Replace(helpText, static match => match.Value.ReplaceLineEndings(" "));

    private List<CliOptionDefinition> ParseOptionSections(string helpText, string[] commandParts, IReadOnlyList<string> sections)
    {
        var options = new List<CliOptionDefinition>();
        var seenOptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var className = GenerateClassName([ToolName, .. commandParts]);

        foreach (var section in sections)
        {
            var lines = section.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var match = MatchOptionRow(lines[i]);
                if (!match.Success)
                {
                    continue;
                }

                var shortForm = match.Groups["short"].Value.Trim();
                var longForm = match.Groups["long"].Value.Trim();
                var typeHint = match.Groups["type"].Value.Trim();
                var hasOptionalValue = TryNormalizeOptionalValueTypeHint(ref typeHint);
                var hasDefaultValue = match.Groups["default"].Success;

                // Consumes the description wrapped beneath the declaration so it is not re-read as a row.
                var description = NormalizeOptionDescription(
                    AccumulateWrappedDescription(lines, ref i, match.Groups["desc"], IsOptionRow, CaptureOptionDescription,
                        allowParagraphBreaks: true));

                if (string.IsNullOrEmpty(longForm))
                {
                    continue;
                }

                var scrapedLongForm = longForm;
                longForm = NormalizeOptionSwitchName(commandParts, longForm);

                // Skip duplicates
                if (seenOptions.TryGetValue(longForm, out var existingScrapedLongForm))
                {
                    if (!existingScrapedLongForm.Equals(
                            scrapedLongForm,
                            StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Option switch normalization for '{string.Join(' ', commandParts)}' "
                            + $"maps both '{existingScrapedLongForm}' and '{scrapedLongForm}' to '{longForm}'.");
                    }

                    continue;
                }

                seenOptions.Add(longForm, scrapedLongForm);

                var propertyName = NormalizeOptionPropertyName(longForm);
                if (propertyName is null)
                {
                    continue;
                }

                var actualType = NormalizeTypeHint(typeHint, hasDefaultValue);

                actualType = NormalizeOptionTypeHint(commandParts, longForm, actualType, description);

                var isBoolean = string.IsNullOrEmpty(actualType) || IsKnownBooleanType(actualType);
                var isDefaultTrueBoolean = isBoolean &&
                    ((hasDefaultValue && typeHint.Equals("true", StringComparison.OrdinalIgnoreCase)) ||
                     description.Contains("(default true)", StringComparison.OrdinalIgnoreCase));
                var isFlag = isBoolean
                             && !isDefaultTrueBoolean
                             && !IsBooleanValueOption(commandParts, longForm, description);
                var isInteger = IsKnownIntegerType(actualType);
                var isFloat = IsKnownFloatType(actualType);
                var isDuration = IsKnownDurationType(actualType);
                var isArray = IsKnownArrayType(actualType)
                              || IsRepeatableOption(
                                  commandParts,
                                  longForm,
                                  actualType,
                                  description,
                                  helpText);
                var isKeyValue = IsKnownKeyValueType(actualType);

                // Try to detect enum values
                var enumDef = ShouldGenerateEnum(commandParts, longForm)
                    ? TryDetectEnumFromDescription(propertyName, className, longForm, actualType, description)
                    : null;

                var csharpType = DetermineCSharpType(actualType, isBoolean, isArray, isKeyValue, isInteger, isFloat, isDuration, enumDef);
                var separator = isFlag ? " " : "=";

                options.Add(new CliOptionDefinition
                {
                    SwitchName = longForm,
                    ShortForm = string.IsNullOrEmpty(shortForm) ? null : shortForm,
                    PropertyName = propertyName,
                    CSharpType = csharpType,
                    Description = OptionEnumFactory.PreserveValueHint(enumDef, description, actualType),
                    IsFlag = isFlag,
                    IsRequired = false,
                    AcceptsMultipleValues = isArray,
                    IsKeyValue = isKeyValue,
                    IsNumeric = isInteger || isFloat,
                    ValueSeparator = separator,
                    ValueArity = hasOptionalValue
                        ? CliOptionValueArity.Optional
                        : CliOptionValueArity.Required,
                    EnumDefinition = enumDef,
                    IsSecret = !isBoolean && IsSecretOption(propertyName, isFlag, description)
                });
            }
        }

        return options;
    }

    private static bool TryNormalizeOptionalValueTypeHint(ref string typeHint)
    {
        var optionalValueStart = typeHint.IndexOf("[=", StringComparison.Ordinal);
        if (optionalValueStart <= 0 || !typeHint.EndsWith(']'))
        {
            return false;
        }

        typeHint = typeHint[..optionalValueStart];
        return true;
    }

    private static string NormalizeTypeHint(string typeHint, bool hasDefaultValue)
    {
        if (!hasDefaultValue)
        {
            return typeHint;
        }

        if (typeHint.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            typeHint.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            return "bool";
        }

        if (typeHint.StartsWith('[') && typeHint.EndsWith(']'))
        {
            return "stringArray";
        }

        if (int.TryParse(typeHint, out _))
        {
            return "int";
        }

        if (long.TryParse(typeHint, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return "int64";
        }

        if (ulong.TryParse(typeHint, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return "uint64";
        }

        if (double.TryParse(typeHint, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            return "float64";
        }

        return "string";
    }

    /// <summary>
    /// Determines whether a tool option value must be masked in command logs.
    /// </summary>
    protected virtual bool IsSecretOption(
        string propertyName,
        bool isFlag,
        string description) =>
        GeneratorUtils.IsSecretOption(propertyName, isFlag, description);

    /// <summary>
    /// Determines whether an option's documented values form a closed set.
    /// </summary>
    protected virtual bool ShouldGenerateEnum(string[] commandParts, string switchName) => true;

    /// <summary>
    /// Applies tool-specific corrections to an option's canonical switch spelling.
    /// </summary>
    protected virtual string NormalizeOptionSwitchName(
        string[] commandParts,
        string switchName) => switchName;

    /// <summary>
    /// Applies tool-specific corrections when CLI help omits or misreports an option type.
    /// </summary>
    protected virtual string NormalizeOptionTypeHint(
        string[] commandParts,
        string switchName,
        string typeHint,
        string description) => typeHint;

    /// <summary>
    /// Applies tool-specific normalization before option descriptions are generated.
    /// </summary>
    protected virtual string NormalizeOptionDescription(string description) => description;

    /// <summary>
    /// Normalizes an option switch to its public property name. Tool-specific scrapers may
    /// override established spellings that predate the shared compound-word conventions.
    /// </summary>
    protected virtual string? NormalizeOptionPropertyName(string switchName) =>
        NormalizePropertyName(switchName);

    /// <summary>
    /// Determines whether an option accepts repeated values when the source type is scalar.
    /// Tool adapters may extend this for repeatability that their help format does not encode
    /// directly; the resulting cardinality remains shared <see cref="CliOptionDefinition"/>
    /// metadata.
    /// </summary>
    protected virtual bool IsRepeatableOption(
        string[] commandParts,
        string switchName,
        string typeHint,
        string description,
        string helpText) =>
        (!IsKnownKeyValueType(typeHint) && description.Contains("(default [])", StringComparison.OrdinalIgnoreCase))
        || HelpDeclaresRepeatableOption(helpText, switchName, description);

    /// <summary>
    /// Extracts the Flags and Global Flags sections from help text.
    /// </summary>
    private static List<string> ExtractFlagsSections(string helpText, bool excludeGlobalFlags = false)
    {
        var sections = new List<string>();

        var flagMatches = FlagsSectionPattern().Matches(helpText);
        foreach (Match match in flagMatches)
        {
            if (excludeGlobalFlags && match.Value.Trim().TrimEnd(':')
                    .Equals("Global Flags", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var sectionStart = match.Index + match.Length;

            // Find where this section ends
            var sectionEnd = helpText.Length;
            var nextMatch = SectionHeaderPattern().Match(helpText, sectionStart);
            if (nextMatch.Success)
            {
                sectionEnd = nextMatch.Index;
            }

            var section = helpText[sectionStart..sectionEnd];
            sections.Add(section);
        }

        return sections;
    }

    /// <summary>
    /// Extracts "Options:" sections from help text (kubectl style).
    /// </summary>
    private static List<string> ExtractOptionsSections(string helpText)
    {
        var sections = new List<string>();

        var optionsMatch = OptionsSectionPattern().Match(helpText);
        if (optionsMatch.Success)
        {
            var sectionStart = optionsMatch.Index + optionsMatch.Length;

            // Find where this section ends
            var sectionEnd = helpText.Length;
            var nextMatch = SectionHeaderPattern().Match(helpText, sectionStart);
            if (nextMatch.Success)
            {
                sectionEnd = nextMatch.Index;
            }

            var section = helpText[sectionStart..sectionEnd];
            sections.Add(section);
        }

        return sections;
    }

    /// <summary>
    /// Matches a standard Cobra row (Docker, Helm) or a kubectl <c>-s, --long=default:</c> row.
    /// </summary>
    private static Match MatchOptionRow(string line)
    {
        var match = CobraOptionPattern().Match(line);
        return match.Success ? match : KubectlOptionPattern().Match(line);
    }

    private static bool IsOptionRow(string line) => MatchOptionRow(line).Success;

    private static Group? CaptureOptionDescription(string line)
    {
        var match = MatchOptionRow(line);
        return match.Success ? match.Groups["desc"] : null;
    }

    /// <summary>
    /// Tries to detect enum values from description.
    /// </summary>
    private static CliEnumDefinition? TryDetectEnumFromDescription(
        string propertyName,
        string className,
        string switchName,
        string typeHint,
        string description)
    {
        var descriptionMatch = DescriptionEnumValueParser.TryParse(description);
        if (descriptionMatch is not null)
        {
            return OptionEnumFactory.TryCreate(className, propertyName, switchName, descriptionMatch.Values);
        }

        foreach (Match match in AllowedValuesPattern().Matches(description))
        {
            if (!DescriptionEnumValueParser.DescribesComponentChoices(description, match)
                && TryCreateEnumDefinition(propertyName, className, switchName, match) is { } definition)
            {
                return definition;
            }
        }

        return TryCreateEnumDefinitionFromTypeHint(propertyName, className, switchName, typeHint);
    }

    private static CliEnumDefinition? TryCreateEnumDefinition(
        string propertyName,
        string className,
        string switchName,
        Match match)
    {
        if (!match.Success)
        {
            return null;
        }

        var values = ParseEnumValues(match.Groups["values"].Value);
        return OptionEnumFactory.TryCreateFromHint(className, propertyName, switchName, values);
    }

    private static CliEnumDefinition? TryCreateEnumDefinitionFromTypeHint(
        string propertyName,
        string className,
        string switchName,
        string typeHint)
    {
        if (!typeHint.Contains('|'))
        {
            return null;
        }

        var values = ParseEnumValues(OptionEnumFactory.UnwrapChoiceHint(typeHint));
        return OptionEnumFactory.TryCreateFromHint(className, propertyName, switchName, values);
    }

    private static string[] ParseEnumValues(string valuesText)
    {
        var bulletValues = EnumBulletValuePattern()
            .Matches(valuesText)
            .Select(match => match.Groups["value"].Value)
            .ToArray();
        if (bulletValues.Length > 0)
        {
            return bulletValues;
        }

        return [.. valuesText
            .Replace(" or ", "|")
            .Replace(" and ", "|")
            .Split(['|', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(ExtractQuotedEnumValue)
            // Remove any embedded newlines, carriage returns, or other control characters
            .Select(SanitizeEnumValue)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct()];
    }

    private static string ExtractQuotedEnumValue(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > 1 && trimmed[0] is '"' or '\'' or '`')
        {
            var closingQuote = trimmed.IndexOf(trimmed[0], 1);
            if (closingQuote > 1)
            {
                return trimmed[1..closingQuote];
            }
        }

        return trimmed.Trim('"', '\'', '`');
    }

    /// <summary>
    /// Removes newlines, control characters, and other problematic characters from enum values.
    /// </summary>
    private static string SanitizeEnumValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        // Remove newlines, carriage returns, and other control characters
        var sanitized = new System.Text.StringBuilder(value.Length);
        foreach (var c in value)
        {
            // Skip control characters including newlines, tabs, etc.
            if (!char.IsControl(c) && c != '\u2028' && c != '\u2029')
            {
                sanitized.Append(c);
            }
        }

        return sanitized.ToString().Trim();
    }

    /// <summary>
    /// Applies tool-specific corrections when Cobra's usage line omits or misrepresents
    /// positional arguments.
    /// </summary>
    protected virtual IReadOnlyList<CliPositionalArgument> ApplyPositionalArgumentFixes(
        string[] commandParts,
        IReadOnlyList<CliPositionalArgument> positionalArguments) => positionalArguments;

    /// <summary>
    /// Applies tool-specific corrections to Cobra option metadata.
    /// </summary>
    protected virtual IReadOnlyList<CliOptionDefinition> ApplyOptionFixes(
        string[] commandParts,
        IReadOnlyList<CliOptionDefinition> options) => options;

    /// <summary>
    /// Determines whether a Boolean must be emitted with an explicit value instead of
    /// as a presence-only flag.
    /// </summary>
    protected virtual bool IsBooleanValueOption(
        string[] commandParts,
        string switchName,
        string description) =>
        description.Contains("(default true)", StringComparison.OrdinalIgnoreCase)
        || HelpDeclaresExplicitBooleanValue(description);

    #region Type Detection - HashSet-based for extensibility

    /// <summary>
    /// Known boolean type hints.
    /// </summary>
    private static readonly HashSet<string> KnownBooleanTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "bool", "boolean"
    ];

    /// <summary>
    /// Pflag integer type hints, including its count type. Usage placeholders such
    /// as "number" do not prove that an option accepts only numeric values.
    /// </summary>
    private static readonly HashSet<string> KnownIntegerTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "int", "int8", "int16", "int32", "int64", "uint", "uint8", "uint16", "uint32", "uint64", "count"
    ];

    /// <summary>
    /// Numeric fractional type hints. Pflag displays float64 as "float" in help; Docker uses "decimal".
    /// </summary>
    private static readonly HashSet<string> KnownFloatTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "float", "float32", "float64", "decimal"
    ];

    /// <summary>
    /// Known duration/time type hints.
    /// </summary>
    private static readonly HashSet<string> KnownDurationTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "duration", "time", "timeout", "interval"
    ];

    /// <summary>
    /// Known array/list type hints.
    /// </summary>
    private static readonly HashSet<string> KnownArrayTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "list", "array", "strings", "ints", "uints", "bools", "slice"
    ];

    /// <summary>
    /// Known key-value/map type hints.
    /// </summary>
    private static readonly HashSet<string> KnownKeyValueTypes =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "map", "stringtostring", "keyvalue", "dict", "dictionary", "mapping"
    ];

    private static bool IsKnownBooleanType(string typeHint)
    {
        return string.IsNullOrEmpty(typeHint) || KnownBooleanTypes.Contains(typeHint);
    }

    private static bool IsKnownIntegerType(string typeHint)
    {
        return KnownIntegerTypes.Contains(typeHint);
    }

    private static bool IsKnownFloatType(string typeHint)
    {
        return KnownFloatTypes.Contains(typeHint);
    }

    private static bool IsKnownDurationType(string typeHint)
    {
        return KnownDurationTypes.Contains(typeHint);
    }

    private static bool IsKnownArrayType(string typeHint)
    {
        return KnownArrayTypes.Contains(typeHint)
               || typeHint.EndsWith("Slice", StringComparison.OrdinalIgnoreCase)
               || typeHint.EndsWith("Array", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsKnownKeyValueType(string typeHint)
    {
        return KnownKeyValueTypes.Contains(typeHint);
    }

    #endregion

    private static string DetermineCSharpType(
        string typeHint,
        bool isBoolean,
        bool isArray,
        bool isKeyValue,
        bool isInteger,
        bool isFloat,
        bool isDuration,
        CliEnumDefinition? enumDef)
    {
        if (isBoolean)
        {
            return "bool?";
        }

        if (enumDef is not null)
        {
            return isArray ? $"IEnumerable<{enumDef.EnumName}>?" : $"{enumDef.EnumName}?";
        }

        if (isKeyValue)
        {
            return "IReadOnlyList<KeyValue>?";
        }

        if (isArray)
        {
            return "IEnumerable<string>?";
        }

        if (isInteger)
        {
            return CliTypeMapper.ToCSharpType(CliTypeMapper.FromCobraTypeHint(typeHint));
        }

        if (isFloat)
        {
            return "double?";
        }

        if (isDuration)
        {
            return "string?"; // Duration as string (e.g., "30s", "5m") - CLI handles parsing
        }

        return "string?";
    }

    // Regex patterns

    /// <summary>
    /// Matches command section headers like "Available Commands:", "Commands:",
    /// "Common Commands:", "Management Commands:", "Swarm Commands:", "Scanning Commands:",
    /// "Utility Commands:", etc. Uses a flexible pattern to match any word prefix.
    /// </summary>
    [GeneratedRegex(
        @"^(?:[A-Z][\w-]*(?:[ \t]+[A-Za-z][\w-]*)*[ \t]+)?(?:Commands|COMMANDS)(?:[ \t]+\([^\r\n)]*\))?:?[ \t]*$",
        RegexOptions.Multiline)]
    private static partial Regex CommandsSectionPattern();

    /// <summary>
    /// Matches known Cobra list-section headers that terminate a description.
    /// Supports prefixed and qualified headers without matching arbitrary labels such as "Note:".
    /// </summary>
    [GeneratedRegex(
        @"^(?:(?:Commands|Flags|Options|Examples)|(?:[A-Za-z][\w /-]*[ \t]+)?(?:Commands|Flags|Options|Examples|Aliases|Arguments|Subcommands|Help[ \t]+Topics|See[ \t]+Also)(?:[ \t]*\([^)]*\))?[ \t]*:.*)[ \t]*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex DescriptionSectionHeaderPattern();

    /// <summary>
    /// Matches section headers like "Flags:", "Usage:", etc.
    /// </summary>
    [GeneratedRegex(
        @"^(?:[A-Z][\w \t]*(?:\([^\r\n)]*\))?:|[A-Z][\w ]*(?:Commands|Flags|Options|Usage|Examples))\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex SectionHeaderPattern();

    /// <summary>
    /// Matches subcommand lines with or without indentation: "  command    description"
    /// or "command    description".
    /// Also handles Docker's asterisk markers for extensions: "  buildx*    description"
    /// </summary>
    [GeneratedRegex(@"^\s*(?<name>[\w-]+)\*?:?\s+", RegexOptions.Multiline)]
    private static partial Regex SubcommandLinePattern();

    /// <summary>
    /// Matches Cobra-style option lines.
    /// Examples:
    ///   -d, --detach                 Run container in background
    ///   -e, --env list               Set environment variables
    ///       --name string            Assign a name
    ///   -r, --recursive[=true|false]  Recursively copy directories
    /// </summary>
    [GeneratedRegex(@"^\s*(?:(?<short>-\w),\s*)?(?<long>--[\w.-]+)(?:\[=true\|false\]|(?:\s+(?<type>\S+))?)(?:\s{2,}(?<desc>.*))?$", RegexOptions.Multiline)]
    private static partial Regex CobraOptionPattern();

    /// <summary>
    /// Matches Cobra flag section headers, including grouped headers such as "Image Flags".
    /// </summary>
    [GeneratedRegex(@"^[ \t]*(?:[\w/]+[ \t]+)*Flags:?[ \t]*\r?$", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex FlagsSectionPattern();

    /// <summary>
    /// Matches "Options:" section header (kubectl style).
    /// </summary>
    [GeneratedRegex(@"^Options:\s*\n", RegexOptions.Multiline)]
    private static partial Regex OptionsSectionPattern();

    /// <summary>
    /// Matches kubectl-style option lines.
    /// Examples:
    ///     -A, --all-namespaces=false:
    ///     --chunk-size=500:
    /// </summary>
    // Quoted defaults and bracketed lists are captured whole so their colons do not start
    // the description. A list item may contain its own brackets, as in an IPv6 URL.
    [GeneratedRegex(@"^\s*(?:(?<short>-\w),\s*)?(?<long>--[\w.-]+)(?:(?<default>=)(?<type>'[^']*'|""[^""]*""|\[(?:[^\[\]\r\n]|\[[^\[\]\r\n]*\])*\]|[^\s]*?))?:(?=[ \t\r]|$)\s*(?<desc>.*)?$", RegexOptions.Multiline)]
    private static partial Regex KubectlOptionPattern();

    [GeneratedRegex(@"^[ \t]*(?:-\w,[ \t]*)?--[\w-]+=(?:'[^']*'|""[^""]*"")(?=:(?:[ \t\r\n]|$))", RegexOptions.Multiline)]
    private static partial Regex QuotedOptionDefaultPattern();

    [GeneratedRegex(@"allowed values:\s*(?<values>[\w-]+(?:\s*,\s*[\w-]+)+|(?:-\s*[\w-]+\s*){2,})", RegexOptions.IgnoreCase)]
    private static partial Regex AllowedValuesPattern();

    /// <summary>
    /// Matches values in Cobra's multi-line "Allowed values" bullet list.
    /// </summary>
    [GeneratedRegex(@"(?:^|\s)-\s*(?<value>[\w-]+)(?=\s|$)")]
    private static partial Regex EnumBulletValuePattern();

    /// <summary>
    /// Matches usage line.
    /// </summary>
    [GeneratedRegex(@"^[ \t]*Usage:?[ \t]*(?:\r?\n[ \t]*)?(?<usage>[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex UsageLinePattern();

    /// <summary>
    /// Validates that a command part looks like a real CLI command/subcommand.
    /// Uses structural validation - real Cobra subcommands follow consistent naming conventions.
    /// </summary>
    private static bool IsValidCommandPart(string part)
    {
        if (string.IsNullOrWhiteSpace(part) || part.Length < 2)
        {
            return false;
        }

        // Cobra CLIs use lowercase subcommand names (uppercase = not a command)
        // This filters: HEALTHCHECK, ENTRYPOINT, ENV, ARG, etc.
        if (part.Any(char.IsUpper))
        {
            return false;
        }

        // Valid subcommands only contain letters, digits, and hyphens
        // This filters: --flags, special chars, etc.
        return part.All(c => char.IsLetter(c) || char.IsDigit(c) || c == '-');
    }

    /// <summary>
    /// Checks if help text represents a valid Cobra command (not an error or wrong command).
    /// Validates that the help output is actually for the expected command.
    /// </summary>
    protected static bool IsValidCommandHelp(string helpText, string[] expectedCommandParts)
    {
        if (string.IsNullOrWhiteSpace(helpText))
        {
            return false;
        }

        // Valid Cobra command help always has "Usage:" section
        var usageLineMatch = UsageLinePattern().Match(helpText);
        if (!usageLineMatch.Success)
        {
            return false;
        }

        // Error messages typically contain these patterns
        if (helpText.Contains("unknown command") ||
            helpText.Contains("Error:") ||
            helpText.Contains("unknown flag") ||
            helpText.Contains("invalid argument"))
        {
            return false;
        }

        // Verify the Usage line contains the expected command (not a parent command's help)
        // This catches garbage like "docker ps templates" which returns "docker ps" help
        if (expectedCommandParts.Length > 0)
        {
            var lastPart = expectedCommandParts[^1];
            var usageLine = usageLineMatch.Groups["usage"].Value;
            // The last command part should appear in the usage line
            if (!usageLine.Contains(lastPart, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }
}
