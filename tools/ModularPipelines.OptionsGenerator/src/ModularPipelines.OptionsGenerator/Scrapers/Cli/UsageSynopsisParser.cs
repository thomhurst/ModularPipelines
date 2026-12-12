using System.Text;
using System.Text.RegularExpressions;
using ModularPipelines.Attributes;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;

namespace ModularPipelines.OptionsGenerator.Scrapers.Cli;

/// <summary>
/// Parses positional operands from CLI usage and synopsis text.
/// </summary>
public static partial class UsageSynopsisParser
{
    private static readonly string[] DefaultUsageHeadings = ["usage"];

    private static readonly HashSet<string> ControlTokens =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "arg",
        "args",
        "argument",
        "arguments",
        "command",
        "commands",
        "flag",
        "flags",
        "global option",
        "global options",
        "help",
        "option",
        "options",
        "subcommand",
        "subcommands",
    ];

    private static readonly HashSet<string> OptionControlTokens =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "flag",
        "flags",
        "global option",
        "global options",
        "option",
        "options",
    ];

    private static readonly HashSet<string> CommandGroupPlaceholderNames =
    [
        with(StringComparer.OrdinalIgnoreCase),
        "Command",
        "Commands",
        "Subcommand",
        "Subcommands",
    ];

    /// <summary>
    /// Parses the best matching synopsis for a command.
    /// </summary>
    public static UsageSynopsisParseResult Parse(
        string helpText,
        IReadOnlyList<string> commandPath,
        IEnumerable<string>? additionalSynopses = null,
        IReadOnlyList<string>? acceptedHeadings = null)
    {
        ArgumentNullException.ThrowIfNull(helpText);
        ArgumentNullException.ThrowIfNull(commandPath);

        // Discovery can pack nested commands into one path entry (for example, "npm tag add").
        var commandTokens = commandPath
            .SelectMany(part => part.Split((char[]?) null, StringSplitOptions.RemoveEmptyEntries))
            .ToArray();
        var suppliedSynopses = (additionalSynopses ?? [])
            .Where(synopsis => !string.IsNullOrWhiteSpace(synopsis))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var suppliedSynopsisSet = suppliedSynopses.ToHashSet(StringComparer.Ordinal);
        var synopses = ExtractSynopses(helpText, acceptedHeadings ?? DefaultUsageHeadings)
            .Concat(suppliedSynopses)
            .Where(synopsis => !string.IsNullOrWhiteSpace(synopsis))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var candidates = synopses
            .Select(synopsis => ParseSynopsis(synopsis, commandTokens))
            .Where(result => result.CommandMatched)
            .ToList();
        if (candidates.Count == 0)
        {
            return UsageSynopsisParseResult.Empty with
            {
                HasExtractedSynopses = synopses.Count > 0,
                Synopsis = synopses.FirstOrDefault(),
            };
        }

        var rankedCandidates = candidates
            .OrderByDescending(result => result.MatchedCommandPartCount)
            .ThenByDescending(result => result.PositionalArguments.Count)
            .ThenBy(result => result.UnparsedOperandTokens.Count)
            .ToList();
        var selected = rankedCandidates[0];
        var sameCommandCandidates = candidates
            .Where(candidate =>
                candidate.MatchedCommandPartCount == selected.MatchedCommandPartCount)
            .ToList();
        var requirednessCandidates =
            suppliedSynopsisSet.Contains(selected.Synopsis ?? "")
            ? [.. sameCommandCandidates
                .Where(candidate => suppliedSynopsisSet.Contains(candidate.Synopsis ?? ""))]
            : sameCommandCandidates;
        return selected with
        {
            HasExtractedSynopses = true,
            MatchedSynopsisCount = candidates.Count,
            HasAmbiguousMatch = rankedCandidates
                .Skip(1)
                .Any(candidate => HasSameScore(selected, candidate)),
            PositionalArguments = RelaxArgumentsMissingFromAlternatives(
                selected.PositionalArguments,
                requirednessCandidates),
            RequirednessCandidates = requirednessCandidates,
            RequiredAlternativeGroups = GetRequiredAlternativeGroups(selected, requirednessCandidates),
        };
    }

    /// <summary>
    /// Returns true when a discovered token is placeholder syntax, not a command name.
    /// </summary>
    public static bool IsPlaceholderToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var trimmed = token.Trim();
        return IsWrapped(trimmed)
               || trimmed.Contains('|')
               || trimmed.EndsWith("...", StringComparison.Ordinal)
               || (trimmed.Length > 1 && trimmed.All(character =>
                   !char.IsLetter(character) || char.IsUpper(character)));
    }

    internal static UsageSynopsisParseResult RemoveCommandGroupPlaceholders(
        UsageSynopsisParseResult result,
        IReadOnlySet<string>? placeholderNames = null)
    {
        placeholderNames ??= CommandGroupPlaceholderNames;
        var commandGroupPlaceholders = result.PositionalArguments
            .Where(argument => placeholderNames.Contains(argument.PropertyName))
            .Select(static argument => argument.PropertyName)
            .ToHashSet(StringComparer.Ordinal);
        var positionalArguments = result.PositionalArguments
            .Where(argument => !commandGroupPlaceholders.Contains(argument.PropertyName))
            .ToList();

        return result with
        {
            HasOperandTokens = positionalArguments.Count > 0 || result.UnparsedOperandTokens.Count > 0,
            PositionalArguments = positionalArguments,
            RequirednessCandidates = [.. result.RequirednessCandidates.Select(candidate => RemoveCommandGroupPlaceholders(candidate, placeholderNames))],
            RequiredAlternativeGroups =
            [
                .. result.RequiredAlternativeGroups.Where(group => group.EnumerateMembers().All(member =>
                    member.PositionalPropertyName is not { } propertyName
                    || !commandGroupPlaceholders.Contains(propertyName))),
            ],
        };
    }

    internal static bool IsCommandGroupPlaceholder(CliPositionalArgument argument) =>
        CommandGroupPlaceholderNames.Contains(argument.PropertyName);

    internal static string NormalizeSubcommandChoices(string helpText, IReadOnlySet<string> subcommands) =>
        subcommands.Count == 0 ? helpText : SubcommandChoicePattern().Replace(helpText, match =>
            GetAlternatives(match.Groups["choices"].Value).All(subcommands.Contains)
                ? "[command]"
                : match.Value);

    // Only discovered child names identify dispatch syntax; literal operand choices stay operands.
    [GeneratedRegex(@"\((?<choices>[\w-]+(?:\s*\|\s*[\w-]+)+)\)|\[(?<choices>[\w-]+(?:\s*\|\s*[\w-]+)+)\]")]
    private static partial Regex SubcommandChoicePattern();

    // Numbered endpoints describe one repeated operand, not two independent properties.
    private static List<string> CollapseNumberedRepeats(List<string> tokens)
    {
        var result = new List<string>();
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            if (index + 2 < tokens.Count && tokens[index + 1] is "..." or "…"
                && !TrimControlWrappers(token).StartsWith('-'))
            {
                var first = NumberedFirstOperandPattern().Replace(token, "");
                var last = NumberedLastOperandPattern().Replace(tokens[index + 2], "");
                if (first != token && last != tokens[index + 2] && first == last)
                {
                    result.Add(first + "...");
                    index += 2;
                    continue;
                }
            }

            if (IsWrapped(token))
            {
                var inner = Tokenize(TrimWrapper(token));
                var collapsed = CollapseNumberedRepeats(inner);
                if (!inner.SequenceEqual(collapsed))
                {
                    token = token[0] + string.Join(" ", collapsed) + token[^1];
                }
            }
            result.Add(token);
        }
        return result;
    }

    [GeneratedRegex(@"_1(?=\W|$)")]
    private static partial Regex NumberedFirstOperandPattern();

    [GeneratedRegex(@"_N(?=\W|$)")]
    private static partial Regex NumberedLastOperandPattern();

    private static UsageSynopsisParseResult ParseSynopsis(
        string synopsis,
        IReadOnlyList<string> commandPath)
    {
        var tokens = CollapseNumberedRepeats(Tokenize(synopsis));
        var commandMatch = FindCommand(tokens, commandPath);
        if (commandMatch is null)
        {
            return UsageSynopsisParseResult.Unmatched(synopsis);
        }

        var phase = CollapseAlternatives(tokens
                .Take(commandMatch.EndIndex + 1))
            .Any(IsPhaseControlToken)
                ? CommandLinePhase.Passthrough
                : CommandLinePhase.EarlyOperand;
        var operandTokens = tokens.Skip(commandMatch.EndIndex + 1);
        if (tokens[commandMatch.EndIndex].TrimEnd().EndsWith(','))
        {
            operandTokens = SkipCommandAliases(operandTokens);
        }

        var materializedOperandTokens = operandTokens.ToArray();
        var parsedOperands = ParseOperandTokens(materializedOperandTokens, phase);
        return new UsageSynopsisParseResult
        {
            Synopsis = synopsis,
            OperandTokens = materializedOperandTokens,
            CommandMatched = true,
            MatchedCommandPartCount = commandMatch.PartCount,
            HasOperandTokens = parsedOperands.Arguments.Count > 0
                               || parsedOperands.UnparsedTokens.Count > 0,
            PositionalArguments = CliPositionalArgument.MergeDuplicates(parsedOperands.Arguments),
            UnparsedOperandTokens = parsedOperands.UnparsedTokens,
            RequiredOptionSwitches = parsedOperands.RequiredOptionSwitches,
            SupportsRequiredAlternativeInference = SupportsRequiredAlternativeInference(
                materializedOperandTokens),
            RequiredAlternativeGroups = ParseInlineRequiredAlternativeGroups(
                materializedOperandTokens,
                phase),
        };
    }

    private static List<UsageRequiredAlternativeGroup> ParseInlineRequiredAlternativeGroups(
        IEnumerable<string> operandTokens,
        CommandLinePhase phase,
        IReadOnlyList<CliOptionDefinition>? options = null)
    {
        var groups = new List<UsageRequiredAlternativeGroup>();
        foreach (var token in operandTokens)
        {
            var normalizedToken = TrimTrailingOperandPunctuation(token)
                .TrimEnd('.', '…')
                .Trim();
            if (!IsWrapped(normalizedToken))
            {
                continue;
            }
            if (normalizedToken.StartsWith('['))
            {
                var optionalAlternatives = SplitTopLevelAlternatives(TrimWrapper(normalizedToken));
                if (GetPositionalAlternativeBranches(optionalAlternatives, phase) is { } positionalBranches)
                {
                    groups.Add(CreatePositionalAlternativeGroup(positionalBranches) with { IsRequired = false });
                    continue;
                }
                if (ParseOptionalOperandBundle(normalizedToken, phase, options) is { } bundle)
                {
                    groups.Add(bundle);
                }
                continue;
            }

            var alternatives = SplitTopLevelAlternatives(TrimWrapper(normalizedToken));
            if (alternatives.Count <= 1)
            {
                groups.AddRange(ParseInlineRequiredAlternativeGroups(Tokenize(TrimWrapper(normalizedToken)), phase, options));
                continue;
            }

            if (ParseRequiredAlternativeGroup(alternatives, phase, options) is { } choice)
            {
                groups.Add(choice);
            }
        }

        return groups;
    }

    private static UsageRequiredAlternativeGroup? ParseRequiredAlternativeGroup(
        IReadOnlyList<string> alternatives,
        CommandLinePhase phase,
        IReadOnlyList<CliOptionDefinition>? options)
    {
        if (GetPositionalAlternativeBranches(alternatives, phase) is { } positionalBranches)
        {
            return CreatePositionalAlternativeGroup(positionalBranches);
        }

        alternatives = FlattenNestedChoiceBranches(alternatives, phase, options);
        var branches = alternatives
            .Select(alternative =>
            {
                var tokens = Tokenize(NormalizeCommaSeparatedOptionAliases(alternative));
                // A conjunctive branch's own required choices apply only when that branch is selected.
                // A remaining single wrapped token is the branch itself, whose alternatives are aliases.
                UsageRequiredAlternativeGroup[] nestedGroups = tokens.Count > 1
                    ? [.. ParseInlineRequiredAlternativeGroups(tokens, phase, options).Where(static group => group.IsRequired)]
                    : [];
                var nestedKeys = nestedGroups.SelectMany(static group => group.EnumerateMembers())
                    .Select(GetAlternativeMemberKey).ToHashSet(StringComparer.Ordinal);
                return new UsageRequiredAlternativeGroup
                {
                    IsChoice = false,
                    Members = [.. CollapseOptionAliases(
                            GetRequiredAlternativeMembers(ParseOperandTokens(tokens, phase), options),
                            alternative)
                        .Where(member => !nestedKeys.Contains(GetAlternativeMemberKey(member)))],
                    Groups = nestedGroups,
                };
            })
            .ToArray();
        if (branches.Any(static branch => branch.Members.Count == 0))
        {
            return null;
        }

        // Conjunction inference follows the same operand-bearing branch extraction.
        // Option-only conjunctions beside an operand branch need no extraction;
        // option-only choices retain their existing option-specific reconciliation.
        if (branches.Any(IsConjunctiveBranch)
            && GetBundledOperandBranch(alternatives, options) is null
            && !HasOptionConjunctionsBesideOperand(branches))
        {
            return null;
        }

        var members = DistinctAlternativeMembers(branches.SelectMany(static branch => branch.Members));
        if (members.Count <= 1 || !members.Any(static member => member.OptionSwitch is not null))
        {
            return null;
        }

        return new UsageRequiredAlternativeGroup
        {
            Members = DistinctAlternativeMembers(branches
                .Where(static branch => !IsConjunctiveBranch(branch)).SelectMany(static branch => branch.Members)),
            Groups = [.. branches.Where(IsConjunctiveBranch)],
        };
    }

    // A required wrapped branch of distinct options is a nested choice: (A | (B | C)) accepts A, B or C.
    private static IReadOnlyList<string> FlattenNestedChoiceBranches(
        IReadOnlyList<string> alternatives,
        CommandLinePhase phase,
        IReadOnlyList<CliOptionDefinition>? options) =>
        [.. alternatives.SelectMany(alternative =>
        {
            var branch = alternative.Trim();
            if (!IsWrapped(branch)
                || !IsRequiredUsageToken(branch)
                || Tokenize(branch).Count != 1
                || SplitTopLevelAlternatives(TrimWrapper(branch)) is not { Count: > 1 } nested)
            {
                return [alternative];
            }

            var members = CollapseOptionAliases(
                GetRequiredAlternativeMembers(
                    ParseOperandTokens(Tokenize(NormalizeCommaSeparatedOptionAliases(branch)), phase), options),
                branch);
            return members.Count > 1 ? FlattenNestedChoiceBranches(nested, phase, options) : [alternative];
        })];

    private static bool IsConjunctiveBranch(UsageRequiredAlternativeGroup branch) =>
        branch.Members.Count > 1 || branch.Groups.Count > 0;

    private static ParsedOperands[]? GetPositionalAlternativeBranches(
        IReadOnlyList<string> alternatives, CommandLinePhase phase)
    {
        if (alternatives.Count <= 1 || alternatives.Any(alternative => EnumerateInlineOptionSwitches(Tokenize(alternative)).Any()))
        {
            return null;
        }

        var branches = alternatives.Select(alternative => ParseOperandTokens(Tokenize(alternative), phase)).ToArray();
        if (!branches.Any(static branch => branch.Arguments.Count > 1)
            || branches.Any(static branch => branch.Arguments.Count == 0 || branch.UnparsedTokens.Count > 0
                || branch.RequiredOptionSwitches.Count > 0 || branch.Arguments.Any(static argument => argument.AssociatedOptionSwitch is not null)))
        {
            return null;
        }

        var arguments = branches.SelectMany(static branch => branch.Arguments).ToArray();
        if (arguments.Select(static argument => argument.PropertyName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != arguments.Length)
        {
            throw new InvalidOperationException($"Usage synopsis has overlapping positional alternatives '{string.Join(" | ", alternatives)}'.");
        }

        return branches;
    }

    private static UsageRequiredAlternativeGroup CreatePositionalAlternativeGroup(ParsedOperands[] branches) => new()
    {
        IsMutuallyExclusive = true,
        Members = [.. branches.Where(static branch => branch.Arguments.Count == 1).Select(branch =>
            new UsageRequiredAlternativeMember { PositionalPropertyName = branch.Arguments[0].PropertyName })],
        Groups = [.. branches.Where(static branch => branch.Arguments.Count > 1).Select(branch => new UsageRequiredAlternativeGroup
        {
            IsChoice = false,
            Members = [.. branch.Arguments.Select(argument => new UsageRequiredAlternativeMember
            {
                PositionalPropertyName = argument.PropertyName,
                IsRequired = argument.IsRequired,
            })],
        })],
    };

    private static bool HasOptionConjunctionsBesideOperand(
        UsageRequiredAlternativeGroup[] branches)
    {
        var isOptionOnly = branches.Select(static branch =>
            branch.EnumerateMembers().All(static member => member.OptionSwitch is not null)).ToArray();
        return isOptionOnly.Contains(false)
            && isOptionOnly.Select((optionOnly, index) => optionOnly || !IsConjunctiveBranch(branches[index])).All(static supported => supported);
    }

    private static IReadOnlySet<string> GetRequiredAlternativeMemberKeys(
        UsageSynopsisParseResult candidate) =>
        GetRequiredAlternativeMembers(new ParsedOperands(
                candidate.PositionalArguments,
                candidate.UnparsedOperandTokens,
                candidate.RequiredOptionSwitches))
            .Concat(candidate.RequiredAlternativeGroups.Where(static group => group.IsRequired).SelectMany(static candidateGroup =>
                candidateGroup.EnumerateMembers()))
            .Select(GetAlternativeMemberKey)
            .ToHashSet(StringComparer.Ordinal);

    private static UsageRequiredAlternativeGroup? ParseOptionalOperandBundle(string token, CommandLinePhase phase, IReadOnlyList<CliOptionDefinition>? options)
    {
        var tokens = Tokenize(TrimWrapper(token));
        // Colons denote resource selectors, whose requirements come from help metadata.
        if (tokens.Contains(":") || tokens.Contains("|"))
        {
            return null;
        }
        var parsed = ParseOperandTokens(tokens, phase);
        var operands = parsed.Arguments.Where(argument => IsPositionalSlot(argument, options)).ToArray();
        var nestedGroups = ParseInlineRequiredAlternativeGroups(tokens, phase, options);
        if (operands.Length == 0)
        {
            return null;
        }
        var nestedSwitches = nestedGroups.SelectMany(static group => group.EnumerateMembers())
            .Select(static member => member.OptionSwitch).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var switches = tokens.SelectMany(GetOptionSwitches).Concat(parsed.RequiredOptionSwitches)
            .Where(optionSwitch => !nestedSwitches.Contains(optionSwitch)).Distinct(StringComparer.Ordinal).ToArray();
        if (switches.Length == 0 && nestedGroups.Count == 0)
        {
            return null;
        }
        return new UsageRequiredAlternativeGroup
        {
            IsRequired = false,
            IsChoice = false,
            Groups = nestedGroups,
            Members = [.. operands.Select(argument => new UsageRequiredAlternativeMember
            {
                PositionalPropertyName = argument.PropertyName, IsRequired = argument.IsRequired,
            }), .. switches.Select(optionSwitch => new UsageRequiredAlternativeMember
            {
                OptionSwitch = optionSwitch, IsRequired = parsed.RequiredOptionSwitches.Contains(optionSwitch, StringComparer.Ordinal),
            })],
        };
    }

    private static IReadOnlyList<UsageRequiredAlternativeGroup> GetRequiredAlternativeGroups(
        UsageSynopsisParseResult selected,
        IReadOnlyList<UsageSynopsisParseResult> candidates)
    {
        if (candidates.Count > 1 && candidates.Any(candidate => candidate.RequiredAlternativeGroups
                .Any(static group => group.IsRequired && group.Groups.Count > 0)))
        {
            return GetBundledCrossSynopsisGroups(selected, candidates);
        }

        var candidateMemberKeys = candidates.Select(GetRequiredAlternativeMemberKeys).ToArray();
        return
        [
            .. selected.RequiredAlternativeGroups.Where(group =>
                group.IsRequired
                    ? candidateMemberKeys.All(keys => group.EnumerateMembers().Any(member => keys.Contains(GetAlternativeMemberKey(member))))
                    : candidates.All(candidate => candidate.RequiredAlternativeGroups.Any(alternative =>
                        HaveSameConstraint(group, alternative)))),
            .. GetCrossSynopsisRequiredAlternativeGroups(candidates, selected.PositionalArguments),
        ];
    }

    private static IReadOnlyList<UsageRequiredAlternativeGroup> GetBundledCrossSynopsisGroups(
        UsageSynopsisParseResult selected,
        IReadOnlyList<UsageSynopsisParseResult> candidates)
    {
        var commonOptionalGroups = selected.RequiredAlternativeGroups.Where(group => !group.IsRequired
            && candidates.All(candidate => candidate.RequiredAlternativeGroups.Any(alternative => HaveSameConstraint(group, alternative))));
        var forms = candidates.Select(candidate => CreateRequiredSynopsisForm(candidate, selected.PositionalArguments)).ToArray();
        var selectedNames = selected.PositionalArguments.Select(static argument => argument.PropertyName).ToHashSet(StringComparer.Ordinal);
        if (forms.Any(static form => form.Members.Count == 0 && form.Groups.Count == 0)
            || forms.SelectMany(static form => form.EnumerateMembers()).Any(member =>
                member.PositionalPropertyName is { } name && !selectedNames.Contains(name)))
        {
            return [.. commonOptionalGroups];
        }

        // Accepted synopses are alternatives. Preserve each whole form, including its
        // nested conjunctions, rather than retaining a constraint from partial overlap.
        return [.. commonOptionalGroups, new UsageRequiredAlternativeGroup { Members = [], Groups = forms }];
    }

    private static UsageRequiredAlternativeGroup CreateRequiredSynopsisForm(
        UsageSynopsisParseResult candidate,
        IReadOnlyList<CliPositionalArgument> selectedArguments)
    {
        var mappedArguments = MapAlternativeArguments(candidate, selectedArguments);
        var names = candidate.PositionalArguments.Zip(mappedArguments)
            .GroupBy(static pair => pair.First.PropertyName, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First().Second.PropertyName, StringComparer.Ordinal);
        var groups = candidate.RequiredAlternativeGroups.Where(static group => group.IsRequired)
            .Select(group => MapGroupPositionalNames(group, names)).ToArray();
        var unconditional = ParseOperandTokens(GetUnconditionalTokens(candidate.OperandTokens), CommandLinePhase.EarlyOperand);
        var members = GetRequiredAlternativeMembers(new ParsedOperands(
            mappedArguments, candidate.UnparsedOperandTokens, unconditional.RequiredOptionSwitches));
        return new UsageRequiredAlternativeGroup
        {
            IsChoice = false,
            Members = CollapseOptionAliases(members, candidate.Synopsis ?? ""),
            Groups = groups,
        };
    }

    private static IEnumerable<string> GetUnconditionalTokens(IEnumerable<string> tokens)
    {
        foreach (var token in tokens)
        {
            if (!IsWrapped(token))
            {
                yield return token;
                continue;
            }

            if (IsRequiredUsageToken(token) && SplitTopLevelAlternatives(TrimWrapper(token)).Count == 1)
            {
                foreach (var nested in GetUnconditionalTokens(Tokenize(TrimWrapper(token))))
                {
                    yield return nested;
                }
            }
        }
    }

    private static UsageRequiredAlternativeGroup MapGroupPositionalNames(
        UsageRequiredAlternativeGroup group, IReadOnlyDictionary<string, string> names) => group with
        {
            Members = [.. group.Members.Select(member => member.PositionalPropertyName is { } name && names.TryGetValue(name, out var mapped)
            ? member with { PositionalPropertyName = mapped } : member)],
            Groups = [.. group.Groups.Select(nested => MapGroupPositionalNames(nested, names))],
        };

    // An optional constraint may apply globally only when every accepted form declares it.
    private static bool HaveSameConstraint(UsageRequiredAlternativeGroup left, UsageRequiredAlternativeGroup right) =>
        left.IsRequired == right.IsRequired
        && left.IsChoice == right.IsChoice
        && left.IsMutuallyExclusive == right.IsMutuallyExclusive
        && left.Members.ToHashSet().SetEquals(right.Members)
        && left.Groups.Count == right.Groups.Count
        && left.Groups.All(group => right.Groups.Any(alternative => HaveSameConstraint(group, alternative)));

    private static IReadOnlyList<UsageRequiredAlternativeGroup> GetCrossSynopsisRequiredAlternativeGroups(
        IReadOnlyList<UsageSynopsisParseResult> candidates,
        IReadOnlyList<CliPositionalArgument> selectedArguments)
    {
        if (candidates.Count <= 1
            || candidates.Any(static candidate => !candidate.SupportsRequiredAlternativeInference))
        {
            return [];
        }

        var candidateMembers = candidates
            .Select(candidate => CollapseOptionAliases(
                MapAlternativePositionalNames(candidate, selectedArguments),
                candidate.Synopsis ?? ""))
            .ToArray();
        if (candidateMembers.Any(static members => members.Count == 0))
        {
            return [];
        }

        var commonKeys = candidateMembers[0]
            .Select(GetAlternativeMemberKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var members in candidateMembers.Skip(1))
        {
            commonKeys.IntersectWith(members.Select(GetAlternativeMemberKey));
        }

        var branchMembers = candidateMembers
            .Select(members => members
                .Where(member => !commonKeys.Contains(GetAlternativeMemberKey(member)))
                .ToArray())
            .ToArray();
        if (branchMembers.Any(static members => members.Length == 0))
        {
            return [];
        }

        var alternatives = DistinctAlternativeMembers(branchMembers.SelectMany(static members => members));
        var selectedPropertyNames = selectedArguments
            .Select(static argument => argument.PropertyName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (alternatives.Any(member => member.PositionalPropertyName is { } propertyName
                                       && !selectedPropertyNames.Contains(propertyName)))
        {
            return [];
        }

        return alternatives.Count > 1
            ? [new UsageRequiredAlternativeGroup
            {
                Members = DistinctAlternativeMembers(branchMembers
                    .Where(static members => members.Length == 1).SelectMany(static members => members)),
                Groups = [.. branchMembers.Where(static members => members.Length > 1)
                    .Select(static members => new UsageRequiredAlternativeGroup { IsChoice = false, Members = members })],
            }]
            : [];
    }

    private static IReadOnlyList<UsageRequiredAlternativeMember> MapAlternativePositionalNames(
        UsageSynopsisParseResult candidate,
        IReadOnlyList<CliPositionalArgument> selectedArguments) =>
        GetRequiredAlternativeMembers(new ParsedOperands(
            MapAlternativeArguments(candidate, selectedArguments), candidate.UnparsedOperandTokens, candidate.RequiredOptionSwitches));

    private static CliPositionalArgument[] MapAlternativeArguments(
        UsageSynopsisParseResult candidate,
        IReadOnlyList<CliPositionalArgument> selectedArguments)
    {
        var selectedPositionals = selectedArguments.Where(static argument => argument.AssociatedOptionSwitch is null).ToArray();
        var arguments = candidate.PositionalArguments.ToArray();

        // Alternate forms may name the same operand slot differently (package, URL, or path).
        // Map occurrences before member deduplication so repeated display names keep every slot.
        if (selectedPositionals.Length == arguments.Count(static argument => argument.AssociatedOptionSwitch is null))
        {
            var position = 0;
            for (var index = 0; index < arguments.Length; index++)
            {
                var argument = arguments[index];
                if (argument.AssociatedOptionSwitch is not null)
                {
                    continue;
                }

                var selected = selectedPositionals[position++];
                if (argument.Phase == selected.Phase && argument.IsVariadic == selected.IsVariadic)
                {
                    arguments[index] = argument with { PropertyName = selected.PropertyName };
                }
            }
        }

        return arguments;
    }

    private static bool SupportsRequiredAlternativeInference(IEnumerable<string> operandTokens)
    {
        foreach (var token in CollapseAlternatives(operandTokens))
        {
            if (GetOptionSwitches(token).Count > 0)
            {
                return true;
            }

            if (IsNonOperandSyntax(token))
            {
                continue;
            }

            return IsPlaceholderToken(token);
        }

        return false;
    }

    private static IReadOnlyList<UsageRequiredAlternativeMember> GetRequiredAlternativeMembers(
        ParsedOperands operands,
        IReadOnlyList<CliOptionDefinition>? options = null) =>
        DistinctAlternativeMembers(
            operands.Arguments
                .Where(static argument => argument.IsRequired)
                .Select(argument => argument.AssociatedOptionSwitch is { } optionSwitch
                                    && !IsPositionalSlot(argument, options)
                                    && operands.RequiredOptionSwitches.Contains(
                                        optionSwitch,
                                        StringComparer.Ordinal)
                    ? new UsageRequiredAlternativeMember { OptionSwitch = optionSwitch }
                    : new UsageRequiredAlternativeMember { PositionalPropertyName = argument.PropertyName })
                .Concat(operands.RequiredOptionSwitches.Select(static optionSwitch =>
                    new UsageRequiredAlternativeMember { OptionSwitch = optionSwitch })));

    private static IReadOnlyList<UsageRequiredAlternativeMember> DistinctAlternativeMembers(
        IEnumerable<UsageRequiredAlternativeMember> members) =>
        [.. members.DistinctBy(GetAlternativeMemberKey, StringComparer.Ordinal)];

    private static IReadOnlyList<UsageRequiredAlternativeMember> CollapseOptionAliases(
        IReadOnlyList<UsageRequiredAlternativeMember> members,
        string synopsis)
    {
        var commaSeparatedAliases = synopsis.Contains(',')
            ? [GetOptionSwitches(synopsis)]
            : Array.Empty<IReadOnlyList<string>>();
        var aliasGroups = Tokenize(synopsis)
            .Where(static token => token.Contains('|'))
            .Select(GetOptionSwitches)
            .Concat(commaSeparatedAliases)
            .Where(static switches => switches.Count == 2
                                      && switches.Any(IsShortOptionSwitch)
                                      && switches.Any(IsLongOptionSwitch))
            .DistinctBy(static switches => string.Join("\0", switches), StringComparer.Ordinal)
            .ToArray();

        return DistinctAlternativeMembers(members.Select(member =>
        {
            if (member.OptionSwitch is not { } optionSwitch)
            {
                return member;
            }

            var aliases = aliasGroups.FirstOrDefault(group =>
                group.Contains(optionSwitch, StringComparer.Ordinal));
            return aliases is null
                ? member
                : member with { OptionSwitch = SelectPreferredOptionSwitch(aliases) };
        }));
    }

    private static string NormalizeCommaSeparatedOptionAliases(string alternative)
    {
        if (!alternative.Contains(','))
        {
            return alternative;
        }

        var optionSwitches = GetOptionSwitches(alternative);
        return optionSwitches.Count == 2
               && optionSwitches.Any(IsShortOptionSwitch)
               && optionSwitches.Any(IsLongOptionSwitch)
            ? string.Join('|', optionSwitches)
            : alternative;
    }

    private static bool IsShortOptionSwitch(string optionSwitch) =>
        optionSwitch.Length > 1 && optionSwitch[0] == '-' && optionSwitch[1] != '-';

    private static bool IsLongOptionSwitch(string optionSwitch) =>
        optionSwitch.StartsWith("--", StringComparison.Ordinal);

    private static string GetAlternativeMemberKey(UsageRequiredAlternativeMember member) =>
        member.OptionSwitch is { } optionSwitch
            ? $"option:{optionSwitch}"
            : $"operand:{member.PositionalPropertyName?.ToUpperInvariant()}";

    private static IReadOnlyList<string> SplitTopLevelAlternatives(string content, char separator = '|')
    {
        var alternatives = new List<string>();
        var closingDelimiters = new Stack<char>();
        var start = 0;
        for (var index = 0; index < content.Length; index++)
        {
            var character = content[index];
            if (TryGetClosingDelimiter(character, out var closingDelimiter))
            {
                closingDelimiters.Push(closingDelimiter);
            }
            else if (closingDelimiters.TryPeek(out var expectedDelimiter)
                     && character == expectedDelimiter)
            {
                closingDelimiters.Pop();
            }
            else if (character == separator && closingDelimiters.Count == 0)
            {
                alternatives.Add(content[start..index].Trim());
                start = index + 1;
            }
        }

        alternatives.Add(content[start..].Trim());
        return [.. alternatives.Where(static alternative => alternative.Length > 0)];
    }

    private static ParsedOperands ParseOperandTokens(
        IEnumerable<string> operandTokens,
        CommandLinePhase phase,
        IReadOnlyList<CliOptionDefinition>? options = null)
    {
        var arguments = new List<CliPositionalArgument>();
        var unparsedTokens = new List<string>();
        var requiredOptionSwitches = new List<string>();
        var prependOptionTerminatorToNextOperand = false;
        string? associatedOptionSwitch = null;

        foreach (var token in TrimTrailingUsageExplanation(CollapseAlternatives(operandTokens)))
        {
            var operandPhase = TransitionPhase(token, ref phase);

            if (IsStandaloneOptionTerminator(token))
            {
                prependOptionTerminatorToNextOperand = true;
                associatedOptionSwitch = null;
                continue;
            }

            var groupedBehindOptionTerminator =
                TryUnwrapOptionTerminatedOperand(token, out var unwrappedOperand);
            var operandToken = groupedBehindOptionTerminator ? unwrappedOperand : token;
            ClearAssociatedOptionSwitch(
                groupedBehindOptionTerminator,
                ref associatedOptionSwitch);

            if (!HasKnownOperandBundle(operandToken, options) && TryHandleOptionToken(
                    operandToken,
                    requiredOptionSwitches,
                    ref associatedOptionSwitch))
            {
                continue;
            }

            if (TryApplyStandaloneRepeat(operandToken, arguments))
            {
                continue;
            }

            if (TryParseNestedOperandGroup(
                    operandToken,
                    arguments.Count,
                    operandPhase,
                    out var nestedArguments,
                    out var nestedRequiredOptions,
                    options))
            {
                nestedArguments = PreserveOptionTerminatorOnNestedGroup(
                    nestedArguments,
                    groupedBehindOptionTerminator || prependOptionTerminatorToNextOperand);
                if (groupedBehindOptionTerminator && token.StartsWith('['))
                {
                    nestedArguments = [.. nestedArguments.Select(argument => argument with
                    {
                        IsRequired = false,
                        CSharpType = GetCSharpType(false, argument.IsVariadic),
                    })];
                }
                arguments.AddRange(nestedArguments);
                requiredOptionSwitches.AddRange(nestedRequiredOptions);
                if (nestedArguments.Count > 0)
                {
                    prependOptionTerminatorToNextOperand = false;
                }

                AdvancePastOptionTerminatedOperand(groupedBehindOptionTerminator, ref phase);

                continue;
            }

            ParseAndAddOperand(
                operandToken,
                operandPhase,
                groupedBehindOptionTerminator,
                groupedBehindOptionTerminator && token.StartsWith('['),
                arguments,
                unparsedTokens,
                ref prependOptionTerminatorToNextOperand,
                ref associatedOptionSwitch);
            AdvancePastOptionTerminatedOperand(groupedBehindOptionTerminator, ref phase);
        }

        return new ParsedOperands(
            arguments,
            unparsedTokens,
            requiredOptionSwitches);
    }

    private static IReadOnlyList<CliPositionalArgument> PreserveOptionTerminatorOnNestedGroup(
        IReadOnlyList<CliPositionalArgument> arguments,
        bool prependOptionTerminator)
    {
        if (!prependOptionTerminator || arguments.Count == 0)
        {
            return arguments;
        }

        return [.. arguments.Select(static argument => argument with { PrependOptionTerminator = true })];
    }

    private static void ClearAssociatedOptionSwitch(
        bool groupedBehindOptionTerminator,
        ref string? associatedOptionSwitch)
    {
        if (groupedBehindOptionTerminator)
        {
            associatedOptionSwitch = null;
        }
    }

    private static void AdvancePastOptionTerminatedOperand(
        bool groupedBehindOptionTerminator,
        ref CommandLinePhase phase)
    {
        if (groupedBehindOptionTerminator)
        {
            phase = CommandLinePhase.LateOperand;
        }
    }

    private static bool TryHandleOptionToken(
        string operandToken,
        List<string> requiredOptionSwitches,
        ref string? associatedOptionSwitch)
    {
        operandToken = TrimTrailingOperandPunctuation(operandToken).TrimEnd('.', '…');
        var optionSwitches = GetOptionSwitches(operandToken);
        if (optionSwitches.Count == 0)
        {
            return false;
        }

        // A closed optional switch group does not consume a value outside its brackets.
        associatedOptionSwitch = HasInlineOptionValue(operandToken)
                                 || (operandToken.StartsWith('[') && IsWrapped(operandToken))
            ? null
            : SelectPreferredOptionSwitch(optionSwitches);
        if (IsRequiredUsageToken(operandToken))
        {
            requiredOptionSwitches.AddRange(optionSwitches);
        }

        return true;
    }

    private static void ParseAndAddOperand(
        string operandToken,
        CommandLinePhase operandPhase,
        bool groupedBehindOptionTerminator,
        bool isOptionalGroup,
        List<CliPositionalArgument> arguments,
        List<string> unparsedTokens,
        ref bool prependOptionTerminatorToNextOperand,
        ref string? associatedOptionSwitch)
    {
        if (!groupedBehindOptionTerminator
            && !prependOptionTerminatorToNextOperand
            && IsNonOperandSyntax(operandToken))
        {
            return;
        }

        var argument = ParseOperand(operandToken, arguments.Count, operandPhase);
        if (argument is null)
        {
            unparsedTokens.Add(operandToken);
            associatedOptionSwitch = null;
            return;
        }

        if (associatedOptionSwitch is not null)
        {
            argument = argument with { AssociatedOptionSwitch = associatedOptionSwitch };
        }

        if (groupedBehindOptionTerminator || prependOptionTerminatorToNextOperand)
        {
            argument = argument with { PrependOptionTerminator = true };
        }

        if (isOptionalGroup)
        {
            argument = argument with { IsRequired = false, CSharpType = GetCSharpType(false, argument.IsVariadic) };
        }
        arguments.Add(argument);
        prependOptionTerminatorToNextOperand = false;
        associatedOptionSwitch = null;
    }

    private static CommandLinePhase TransitionPhase(
        string token,
        ref CommandLinePhase phase)
    {
        var operandPhase = phase;
        if (IsOptionControlToken(token))
        {
            phase = CommandLinePhase.Passthrough;
            return phase;
        }

        if (IsPhaseControlToken(token))
        {
            phase = CommandLinePhase.Passthrough;
        }

        return operandPhase;
    }

    private readonly record struct ParsedOperands(
        IReadOnlyList<CliPositionalArgument> Arguments,
        IReadOnlyList<string> UnparsedTokens,
        IReadOnlyList<string> RequiredOptionSwitches);

    private static IEnumerable<string> SkipCommandAliases(IEnumerable<string> operandTokens)
    {
        using var enumerator = operandTokens.GetEnumerator();
        while (enumerator.MoveNext())
        {
            if (!enumerator.Current.TrimEnd().EndsWith(','))
            {
                break;
            }
        }

        while (enumerator.MoveNext())
        {
            yield return enumerator.Current;
        }
    }

    private static bool HasSameScore(
        UsageSynopsisParseResult left,
        UsageSynopsisParseResult right) =>
        left.MatchedCommandPartCount == right.MatchedCommandPartCount
        && left.PositionalArguments.Count == right.PositionalArguments.Count
        && left.UnparsedOperandTokens.Count == right.UnparsedOperandTokens.Count;

    /// <summary>
    /// Resolves usage against known option shapes. Must remain idempotent because adapters
    /// and the shared parsing pipeline can apply it more than once.
    /// </summary>
    internal static UsageSynopsisParseResult ResolveOptionUsage(
        UsageSynopsisParseResult usage,
        IReadOnlyList<CliOptionDefinition> options)
    {
        var original = usage.RequirednessCandidates.FirstOrDefault(candidate => candidate.Synopsis == usage.Synopsis);
        // Adapter suppression clears the selected usage only; placeholder removal also
        // clears its candidate, allowing another legitimate synopsis to be selected.
        if (original is null
            || (!usage.HasOperandTokens && original.HasOperandTokens))
        {
            return usage;
        }

        usage = RecoverFlagBundleOperands(usage, original, options) with
        {
            RequirednessCandidates = [.. usage.RequirednessCandidates.Select(candidate =>
                RecoverFlagBundleOperands(candidate, candidate, options))],
        };
        original = usage.RequirednessCandidates.First(candidate => candidate.Synopsis == usage.Synopsis);

        if (usage.RequirednessCandidates.Count == 1)
        {
            // There are no alternate forms to rerank. Preserve adapter-requiredness
            // decisions while still checking inline choices against option shapes.
            return usage with { RequiredAlternativeGroups = ResolveInlineAlternativeGroups(usage, options) };
        }

        var candidates = NormalizeUsageCandidates(usage, original, options);
        var selected = candidates
            .OrderByDescending(candidate => candidate.PositionalArguments.Count(argument => IsPositionalSlot(argument, options)))
            .ThenByDescending(candidate => candidate.PositionalArguments.Count)
            .ThenBy(candidate => candidate.UnparsedOperandTokens.Count)
            .First();
        if (selected.Synopsis != usage.Synopsis)
        {
            usage = usage with
            {
                Synopsis = selected.Synopsis,
                OperandTokens = selected.OperandTokens,
                ArgumentGroupSynopsis = selected.ArgumentGroupSynopsis,
                HasOperandTokens = selected.PositionalArguments.Count > 0 || selected.UnparsedOperandTokens.Count > 0,
                PositionalArguments = selected.PositionalArguments,
                UnparsedOperandTokens = selected.UnparsedOperandTokens,
                RequiredOptionSwitches = selected.RequiredOptionSwitches,
            };
        }

        var resolved = RelaxArgumentsMissingFromAlternatives(
            selected.PositionalArguments,
            candidates,
            options);
        return usage with
        {
            PositionalArguments = ProjectRequiredness(usage.PositionalArguments, resolved, options),
            RequiredAlternativeGroups = GetRequiredAlternativeGroups(selected, candidates),
        };
    }

    // Revisit bundles once flag shapes are known. Preserve adapter edits and omissions
    // to existing operands; only restore operands that the unresolved parser never saw.
    private static UsageSynopsisParseResult RecoverFlagBundleOperands(
        UsageSynopsisParseResult usage, UsageSynopsisParseResult original,
        IReadOnlyList<CliOptionDefinition> options)
    {
        if (!options.Any(option => option.IsFlag)
            || !original.OperandTokens.Any(token => HasKnownOperandBundle(token, options)))
        {
            return usage;
        }
        var tokens = Tokenize(original.Synopsis ?? "");
        var phase = CollapseAlternatives(tokens.Take(tokens.Count - original.OperandTokens.Count)).Any(IsPhaseControlToken)
            ? CommandLinePhase.Passthrough : CommandLinePhase.EarlyOperand;
        var parsed = ParseOperandTokens(original.OperandTokens, phase, options);
        var originalNames = original.PositionalArguments.Concat(ParseOperandTokens(original.OperandTokens, phase).Arguments)
            .Select(argument => argument.PropertyName).ToHashSet(StringComparer.Ordinal);
        var recovered = parsed.Arguments.Where(argument => !originalNames.Contains(argument.PropertyName)).ToArray();
        if (recovered.Length == 0)
        {
            return usage;
        }
        var arguments = usage.PositionalArguments.Select(argument =>
        {
            var position = argument.PositionIndex;
            foreach (var operand in recovered)
            {
                if (operand.PositionIndex <= position)
                {
                    position++;
                }
            }
            return argument with { PositionIndex = position };
        }).Concat(recovered).OrderBy(argument => argument.PositionIndex).ToArray();
        return usage with
        {
            PositionalArguments = arguments,
            HasOperandTokens = arguments.Length > 0 || usage.UnparsedOperandTokens.Count > 0,
        };
    }

    private static UsageSynopsisParseResult[] NormalizeUsageCandidates(
        UsageSynopsisParseResult usage,
        UsageSynopsisParseResult original,
        IReadOnlyList<CliOptionDefinition> options)
    {
        // Preserve operands deliberately removed by traversal or adapter normalization when
        // reconsidering alternate forms. In particular, never restore command-group placeholders.
        var omittedArguments = original.PositionalArguments
            .Where(argument => !usage.PositionalArguments.Any(candidate =>
                candidate.PropertyName == argument.PropertyName
                && IsPositionalSlot(candidate, options) == IsPositionalSlot(argument, options)))
            .Select(argument => (argument.PropertyName, IsPositionalSlot(argument, options)))
            .ToHashSet();
        return [.. usage.RequirednessCandidates.Select(candidate => candidate with
        {
            PositionalArguments = [.. candidate.PositionalArguments.Where(argument =>
                    !omittedArguments.Contains((argument.PropertyName, IsPositionalSlot(argument, options))))
                .Select(argument => IsPositionalSlot(argument, options)
                    ? argument with { AssociatedOptionSwitch = null }
                    : argument)],
            RequiredAlternativeGroups = [.. ResolveInlineAlternativeGroups(candidate, options).Where(group =>
                group.Members.All(member => member.PositionalPropertyName is not { } name
                    || !omittedArguments.Contains((name, true))))],
        })];
    }

    private static List<UsageRequiredAlternativeGroup> ResolveInlineAlternativeGroups(
        UsageSynopsisParseResult candidate,
        IReadOnlyList<CliOptionDefinition> options) =>
        ParseInlineRequiredAlternativeGroups(
            Tokenize(candidate.Synopsis ?? ""), CommandLinePhase.EarlyOperand, options);

    private static IReadOnlyList<CliPositionalArgument> ProjectRequiredness(
        IReadOnlyList<CliPositionalArgument> arguments,
        IReadOnlyList<CliPositionalArgument> resolved,
        IReadOnlyList<CliOptionDefinition> options) =>
        [.. arguments.Select(argument =>
        {
            var resolvedArgument = resolved.FirstOrDefault(candidate =>
                candidate.PropertyName == argument.PropertyName
                && candidate.Phase == argument.Phase
                && candidate.PositionIndex == argument.PositionIndex
                && IsPositionalSlot(candidate, options) == IsPositionalSlot(argument, options));
            return resolvedArgument is null ? argument : argument with
            {
                IsRequired = resolvedArgument.IsRequired,
                CSharpType = resolvedArgument.IsRequired ? argument.CSharpType.TrimEnd('?') : $"{argument.CSharpType.TrimEnd('?')}?",
            };
        })];

    private static IReadOnlyList<CliPositionalArgument> RelaxArgumentsMissingFromAlternatives(
        IReadOnlyList<CliPositionalArgument> selectedArguments,
        IReadOnlyList<UsageSynopsisParseResult> alternatives,
        IReadOnlyList<CliOptionDefinition>? options = null)
    {
        if (alternatives.Count <= 1)
        {
            return selectedArguments;
        }

        var selectedPositionals = selectedArguments.Where(argument => IsPositionalSlot(argument, options)).ToArray();
        return [.. selectedArguments
            .Select(argument => alternatives.All(alternative =>
                IsRequiredInAlternative(
                    argument,
                    Array.IndexOf(selectedPositionals, argument),
                    selectedPositionals.Length,
                    alternative.PositionalArguments,
                    options))
                    ? argument
                    : argument with
                    {
                        CSharpType = $"{argument.CSharpType.TrimEnd('?')}?",
                        IsRequired = false,
                    })];
    }

    private static bool IsRequiredInAlternative(
        CliPositionalArgument selectedArgument,
        int selectedPosition,
        int selectedArgumentCount,
        IReadOnlyList<CliPositionalArgument> alternativeArguments,
        IReadOnlyList<CliOptionDefinition>? options)
    {
        if (alternativeArguments.Any(candidate =>
                candidate.IsRequired
                && IsPositionalSlot(candidate, options) == IsPositionalSlot(selectedArgument, options)
                && candidate.PropertyName.Equals(
                    selectedArgument.PropertyName,
                    StringComparison.Ordinal)))
        {
            return true;
        }

        // An operand attached to an option ("--path <PATH>") is that option's value, not a
        // positional slot. Compare ordinals after filtering those operands from both forms.
        var positionalCandidates = alternativeArguments.Where(argument => IsPositionalSlot(argument, options)).ToArray();
        return selectedPosition >= 0
               && positionalCandidates.Length == selectedArgumentCount
               && positionalCandidates[selectedPosition].IsRequired
               && positionalCandidates[selectedPosition].Phase == selectedArgument.Phase;
    }

    internal static bool IsPositionalSlot(
        CliPositionalArgument argument,
        IReadOnlyList<CliOptionDefinition>? options)
    {
        if (argument.AssociatedOptionSwitch is null)
        {
            return true;
        }

        if (options is null)
        {
            return false;
        }

        var optionIndex = CliOptionDefinition.FindIndexBySwitch(options, argument.AssociatedOptionSwitch);
        return optionIndex >= 0 && options[optionIndex].IsFlag;
    }

    internal static List<string> ExtractSynopses(
        string helpText,
        IReadOnlyList<string> acceptedHeadings)
    {
        var lines = helpText
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var synopses = new List<string>();

        for (var index = 0; index < lines.Length; index++)
        {
            var trimmed = lines[index].Trim();
            if (!TryReadSynopsisHeading(trimmed, acceptedHeadings, out var inlineSynopsis))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(inlineSynopsis))
            {
                index = ReadInlineSynopsis(
                    lines,
                    index + 1,
                    inlineSynopsis,
                    synopses);
                continue;
            }

            index = ReadIndentedSynopses(lines, index + 1, synopses);
        }

        return synopses;
    }

    private static int ReadInlineSynopsis(
        string[] lines,
        int startIndex,
        string inlineSynopsis,
        List<string> synopses)
    {
        var parts = new List<string> { inlineSynopsis };
        var commandToken = inlineSynopsis.Split(' ', 2)[0];
        var index = startIndex;
        for (; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.Trim();
            if (line.Length != trimmed.Length
                && trimmed.Split(' ', 2)[0].Equals(
                    commandToken,
                    StringComparison.OrdinalIgnoreCase))
            {
                synopses.Add(string.Join(' ', parts));
                parts.Clear();
                parts.Add(trimmed);
                continue;
            }

            if (!IsSynopsisContinuationCore(trimmed))
            {
                break;
            }

            parts.Add(trimmed);
        }

        synopses.Add(string.Join(' ', parts));
        return index - 1;
    }

    private static bool IsSynopsisContinuationCore(string trimmed)
    {
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        var firstToken = TrimTrailingOperandPunctuation(trimmed.Split(' ', 2)[0]);
        if (LooksLikeSectionHeading(trimmed) && !IsWrapped(firstToken))
        {
            return false;
        }

        if (IsPlaceholderToken(firstToken))
        {
            return true;
        }

        return firstToken.StartsWith('-')
               || firstToken is "|" or "...";
    }

    internal static bool IsSynopsisContinuation(string line) =>
        IsSynopsisContinuationCore(line.Trim());

    private static bool TryReadSynopsisHeading(
        string line,
        IReadOnlyList<string> acceptedHeadings,
        out string synopsis)
    {
        synopsis = "";
        var normalizedLine = line.Trim(' ', '\t', '━', '─');
        var heading = acceptedHeadings.FirstOrDefault(candidate =>
            normalizedLine.Equals(candidate, StringComparison.OrdinalIgnoreCase)
            || normalizedLine.StartsWith(candidate, StringComparison.OrdinalIgnoreCase));
        if (heading is null)
        {
            return false;
        }

        var remainder = normalizedLine[heading.Length..];
        if (remainder.Length == 0)
        {
            return true;
        }

        if (remainder[0] != ':' && !char.IsWhiteSpace(remainder[0]))
        {
            return false;
        }

        synopsis = remainder.TrimStart(':', ' ', '\t');
        if (!remainder.StartsWith(':')
            && synopsis.StartsWith("example ", StringComparison.OrdinalIgnoreCase))
        {
            synopsis = "";
            return false;
        }

        return true;
    }

    private static int ReadIndentedSynopses(string[] lines, int startIndex, List<string> synopses)
    {
        var initialSynopsisCount = synopses.Count;
        var synopsisIndentation = int.MaxValue;
        var index = startIndex;
        for (; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                if (synopses.Count == initialSynopsisCount)
                {
                    continue;
                }

                break;
            }

            var indentation = line.Length - line.TrimStart().Length;
            if (indentation > synopsisIndentation)
            {
                synopses[^1] += " " + trimmed;
                continue;
            }

            if (LooksLikeSectionHeading(trimmed))
            {
                break;
            }

            synopses.Add(trimmed);
            synopsisIndentation = indentation;
        }

        return index;
    }

    private static bool LooksLikeSectionHeading(string line) =>
        line.EndsWith(':')
        || (line.Length < 50
            && line.Any(char.IsLetter)
            && line.Where(char.IsLetter).All(char.IsUpper));

    private static List<string> Tokenize(string synopsis)
    {
        var tokens = new List<string>();
        var index = 0;
        while (index < synopsis.Length)
        {
            while (index < synopsis.Length && char.IsWhiteSpace(synopsis[index]))
            {
                index++;
            }

            if (index >= synopsis.Length)
            {
                break;
            }

            var start = index;
            var closingDelimiters = new Stack<char>();
            while (index < synopsis.Length)
            {
                var character = synopsis[index];
                if (closingDelimiters.Count == 0 && char.IsWhiteSpace(character))
                {
                    break;
                }

                if (TryGetClosingDelimiter(character, out var closingDelimiter))
                {
                    closingDelimiters.Push(closingDelimiter);
                }
                else if (closingDelimiters.TryPeek(out var expectedDelimiter)
                         && character == expectedDelimiter)
                {
                    closingDelimiters.Pop();
                }

                index++;
            }

            tokens.Add(synopsis[start..index]);
        }

        return tokens;
    }

    private static CommandMatch? FindCommand(
        List<string> tokens,
        IReadOnlyList<string> commandPath)
    {
        for (var pathStart = 0; pathStart < commandPath.Count; pathStart++)
        {
            var pathIndex = pathStart;
            for (var tokenIndex = 0; tokenIndex < tokens.Count; tokenIndex++)
            {
                // A literal command may itself be named help or command; wrapped placeholders still skip.
                if (IsControlToken(tokens[tokenIndex])
                    && !tokens[tokenIndex].Equals(commandPath[pathIndex], StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!TokenMatchesCommandPart(tokens[tokenIndex], commandPath[pathIndex]))
                {
                    continue;
                }

                pathIndex++;
                if (pathIndex == commandPath.Count)
                {
                    return new CommandMatch(
                        tokenIndex,
                        commandPath.Count - pathStart);
                }
            }
        }

        return null;
    }

    internal static string? GetOperandPropertyName(string token) =>
        ParseOperand(token, 0, CommandLinePhase.EarlyOperand)?.PropertyName;

    private static CliPositionalArgument? ParseOperand(
        string token,
        int positionIndex,
        CommandLinePhase phase)
    {
        var trimmed = TrimTrailingOperandPunctuation(token);
        var isRequired = IsRequiredUsageToken(trimmed);
        var content = TrimWrapper(trimmed).Trim();
        var canonicalName = SelectCanonicalAlternative(content);
        if (HasMixedOptionOperandAlternatives(content))
        {
            isRequired = false;
        }
        if (TrySelectRequiredCompoundPlaceholder(trimmed, out var requiredPlaceholder))
        {
            isRequired = true;
            canonicalName = requiredPlaceholder;
        }

        _ = TrimControlWrappers(canonicalName, out var hasNestedRepetition);
        var isVariadic = trimmed.EndsWith("...", StringComparison.Ordinal)
                         || trimmed.EndsWith('…')
                         || content.EndsWith("...", StringComparison.Ordinal)
                         || content.EndsWith('…')
                         || hasNestedRepetition
                         || IsForwardedOptionTail(trimmed, content);
        canonicalName = canonicalName.TrimEnd('.', '…').Trim();
        var documentationName = GetOperandDocumentationName(trimmed, canonicalName);

        if (canonicalName.StartsWith('-'))
        {
            return null;
        }

        var propertyName = NormalizeOperandName(canonicalName);
        if (string.IsNullOrWhiteSpace(propertyName))
        {
            return null;
        }

        return new CliPositionalArgument
        {
            PropertyName = propertyName,
            CSharpType = GetCSharpType(isRequired, isVariadic),
            IsSecret = GeneratorUtils.IsSecretOption(propertyName, isFlag: false),
            IsRequired = isRequired,
            IsVariadic = isVariadic,
            PositionIndex = positionIndex,
            Phase = phase,
            Description = $"The {documentationName} operand.",
        };
    }

    private static string GetOperandDocumentationName(string token, string canonicalName)
    {
        if (GetWrappedPrefixSuffix(token) is "..." or "…" && token.StartsWith('['))
        {
            var alternatives = SplitTopLevelAlternatives(TrimWrapper(token.TrimEnd('.', '…')));
            if (alternatives.Count > 1 && alternatives.All(static alternative =>
                    IsOperandAlternative(alternative) && Tokenize(alternative).Count == 1))
            {
                return token;
            }
        }

        var placeholder = $"<{canonicalName}>";
        if (token.Contains(placeholder, StringComparison.Ordinal))
        {
            return placeholder;
        }

        var variadicPlaceholder = $"<{canonicalName}...>";
        return token.Contains(variadicPlaceholder, StringComparison.Ordinal)
            ? variadicPlaceholder
            : canonicalName;
    }

    private static bool IsRequiredUsageToken(string token) =>
        !token.StartsWith('[')
        || HasRequiredSuffixOutsideOptionalPrefix(token);

    private static bool IsForwardedOptionTail(string token, string content) =>
        token.StartsWith('[') && IsForwardedOptionLabel(content);

    // A literal command followed by options denotes forwarded arguments, e.g. [ps OPTIONS].
    private static bool IsForwardedOptionLabel(string content) =>
        content.EndsWith(" OPTIONS", StringComparison.OrdinalIgnoreCase)
        && !ControlTokens.Contains(content[..^" OPTIONS".Length]);

    private static bool TryParseNestedOperandGroup(
        string token,
        int positionIndex,
        CommandLinePhase phase,
        out IReadOnlyList<CliPositionalArgument> arguments,
        out IReadOnlyList<string> requiredOptionSwitches,
        IReadOnlyList<CliOptionDefinition>? options = null)
    {
        arguments = [];
        requiredOptionSwitches = [];
        var normalizedToken = TrimTrailingOperandPunctuation(token);
        if (!IsWrapped(normalizedToken))
        {
            return false;
        }

        var content = TrimWrapper(normalizedToken).Trim();
        var nestedTokens = TokenizeNestedGroup(content);
        if (normalizedToken.StartsWith('[') && nestedTokens.Count > 1 && ContainsOnlyInlineOptions(nestedTokens))
        {
            // Optional option choices can share selector flags without declaring operands.
            return true;
        }

        ValidateNestedColonGroup(normalizedToken, content, nestedTokens);

        if (TryParseColonSeparatedOperands(
                nestedTokens, IsRequiredUsageToken(normalizedToken), positionIndex, phase, out arguments, out requiredOptionSwitches))
        {
            return true;
        }

        var alternatives = SplitTopLevelAlternatives(content);
        if (alternatives.Count > 1)
        {
            return TryParseAlternativeOperands(alternatives, positionIndex, phase, out arguments, out requiredOptionSwitches, options);
        }

        if (!content.Contains('[') && !nestedTokens.Any(nestedToken => GetOptionSwitches(nestedToken).Count > 0))
        {
            return false;
        }

        if (nestedTokens.Count <= 1)
        {
            return false;
        }

        return TryParseNestedOperands(nestedTokens, IsRequiredUsageToken(normalizedToken), positionIndex, phase, out arguments, out requiredOptionSwitches, options);
    }

    private static bool TryParseAlternativeOperands(
        IReadOnlyList<string> alternatives,
        int positionIndex,
        CommandLinePhase phase,
        out IReadOnlyList<CliPositionalArgument> arguments,
        out IReadOnlyList<string> requiredOptionSwitches,
        IReadOnlyList<CliOptionDefinition>? options)
    {
        arguments = [];
        requiredOptionSwitches = [];
        if (GetPositionalAlternativeBranches(alternatives, phase) is { } positionalBranches)
        {
            arguments = [.. positionalBranches.SelectMany(static branch => branch.Arguments).Select((argument, index) => argument with
            {
                PositionIndex = positionIndex + index,
                IsRequired = false,
                CSharpType = GetCSharpType(false, argument.IsVariadic),
            })];
            return true;
        }

        if (GetBundledOperandBranch(alternatives, options) is not { } branch)
        {
            return false;
        }

        // A single operand-bearing branch can bundle an operand with flags.
        // Its operands stay optional; the enclosing choice validates complete branches.
        return TryParseNestedOperands(branch, false, positionIndex, phase, out arguments, out requiredOptionSwitches, options);
    }

    private static void ValidateNestedColonGroup(string token, string content, List<string> nestedTokens)
    {
        if (!nestedTokens.Any(static nestedToken =>
                nestedToken == ":" || (nestedToken.EndsWith(':') && IsWrapped(nestedToken[..^1]))))
        {
            return;
        }

        if (SplitTopLevelAlternatives(content).Count > 1)
        {
            throw new InvalidOperationException(
                $"Usage synopsis has ambiguous alternatives in colon group '{token}'.");
        }

        if (IsRequiredUsageToken(token) && ContainsOnlyInlineOptions(nestedTokens))
        {
            throw new InvalidOperationException(
                $"Usage synopsis has unsupported required option-only colon group '{token}'.");
        }
    }

    private static bool HasKnownOperandBundle(string token, IReadOnlyList<CliOptionDefinition>? options)
    {
        var normalized = TrimTrailingOperandPunctuation(token);
        return options is not null && IsWrapped(normalized)
            && SplitTopLevelAlternatives(TrimWrapper(normalized)) is { Count: > 1 } alternatives
            && GetBundledOperandBranch(alternatives, options) is not null;
    }

    private static List<string>? GetBundledOperandBranch(IReadOnlyList<string> alternatives,
        IReadOnlyList<CliOptionDefinition>? options = null)
    {
        var operandBranches = alternatives.Select(TokenizeNestedGroup)
            .Where(tokens => HasUnboundOperand(tokens, options)).ToArray();
        return operandBranches is [var branch]
            && (branch.Count > 1 || (branch[0].Contains('/') && IsPlaceholderToken(branch[0]))) ? branch : null;
    }

    private static bool HasUnboundOperand(List<string> tokens, IReadOnlyList<CliOptionDefinition>? options)
    {
        var consumesOptionValue = false;
        foreach (var token in tokens)
        {
            if (GetOptionSwitches(token).Count > 0)
            {
                consumesOptionValue = ConsumesOptionValue(token, options);
                continue;
            }
            if (consumesOptionValue)
            {
                consumesOptionValue = false;
                continue;
            }
            if (!IsNonOperandSyntax(token))
            {
                return true;
            }
        }
        return false;
    }

    private static bool ConsumesOptionValue(string token, IReadOnlyList<CliOptionDefinition>? options)
    {
        if (HasInlineOptionValue(token) || IsWrapped(token))
        {
            return false;
        }
        var optionSwitch = SelectPreferredOptionSwitch(GetOptionSwitches(token));
        var optionIndex = options is not null && optionSwitch is not null
            ? CliOptionDefinition.FindIndexBySwitch(options, optionSwitch) : -1;
        return optionIndex < 0 || !options![optionIndex].IsFlag;
    }

    internal static string DeferDocumentedOptionGroups(string synopsis, IReadOnlyList<CliArgumentGroup> groups)
    {
        // A colon can encode nested option cardinality that cannot be inferred from usage alone.
        // Defer only complete, option-only groups with one exact documented constraint counterpart.
        var result = new StringBuilder();
        var offset = 0;
        foreach (var token in Tokenize(synopsis))
        {
            var start = synopsis.IndexOf(token, offset, StringComparison.Ordinal);
            result.Append(synopsis, offset, start - offset);
            result.Append(IsDocumentedOptionGroup(token, groups) ? " " : token);
            offset = start + token.Length;
        }
        return result.Append(synopsis, offset, synopsis.Length - offset).ToString();
    }

    internal static IEnumerable<CliSynopsisOptionBundle> GetOptionBundles(string? synopsis)
    {
        return synopsis is null ? [] : Tokenize(synopsis).SelectMany(token => Visit(token, false));

        static IEnumerable<CliSynopsisOptionBundle> Visit(string token, bool optional)
        {
            if (!IsWrapped(token))
            {
                yield break;
            }

            optional |= token.StartsWith('[');
            var tokens = TokenizeOptionGroup(TrimWrapper(token));
            var separator = tokens.IndexOf(":");
            if (separator > 0 && !tokens.Contains("|") && ContainsOnlyInlineOptions(tokens))
            {
                var primary = EnumerateInlineOptionSwitches(tokens.Take(separator)).ToArray();
                yield return new CliSynopsisOptionBundle(primary is [var primarySwitch] ? primarySwitch : null,
                    EnumerateInlineOptionSwitches(tokens).ToHashSet(StringComparer.Ordinal),
                    tokens.Skip(separator + 1).Where(part => !IsWrapped(part)).SelectMany(GetOptionSwitches)
                        .ToHashSet(StringComparer.Ordinal), optional);
            }

            foreach (var nested in tokens.SelectMany(part => Visit(part, optional && tokens.Count == 1)))
            {
                yield return nested;
            }
        }
    }

    internal static IEnumerable<IReadOnlyList<IReadOnlySet<string>>> GetOptionChoiceBranches(string? synopsis)
    {
        return synopsis is null ? [] : Tokenize(synopsis).SelectMany(Visit);

        static IEnumerable<IReadOnlyList<IReadOnlySet<string>>> Visit(string token)
        {
            if (!IsWrapped(token))
            {
                yield break;
            }

            var content = TrimWrapper(token);
            var tokens = TokenizeOptionGroup(content);
            var alternatives = SplitTopLevelAlternatives(content);
            if (alternatives.Count > 1 && !tokens.Contains(":"))
            {
                yield return alternatives.Select(alternative => (IReadOnlySet<string>)
                    EnumerateInlineOptionSwitches(TokenizeOptionGroup(alternative)).ToHashSet(StringComparer.Ordinal)).ToArray();
            }

            foreach (var nested in tokens.SelectMany(Visit))
            {
                yield return nested;
            }
        }
    }

    internal static IEnumerable<UsageRequiredAlternativeGroup> GetRequiredOptionChoiceGroups(string? synopsis) =>
        synopsis is null ? [] : Tokenize(synopsis)
            .Where(token => token.StartsWith('(') && IsWrapped(token))
            .Select(token => ParseOptionConstraint(token, true))
            .OfType<UsageRequiredAlternativeGroup>()
            .Where(group => group.IsChoice);

    private static UsageRequiredAlternativeGroup? ParseOptionConstraint(string text, bool required)
    {
        if (IsWrapped(text) && Tokenize(text).Count == 1)
        {
            required &= !text.StartsWith('[');
            text = TrimWrapper(text);
        }

        var tokens = TokenizeOptionGroup(text);
        var alternatives = SplitTopLevelAlternatives(text);
        if (!ContainsOnlyInlineOptions(tokens) || (tokens.Contains(":") && alternatives.Count > 1))
        {
            return null;
        }

        if (alternatives.Count > 1)
        {
            var branches = alternatives.Select(branch => ParseOptionConstraint(branch, true)).ToArray();
            return branches.Any(branch => branch is null) ? null : new UsageRequiredAlternativeGroup
            {
                IsRequired = required,
                Members = [],
                Groups = [.. branches.OfType<UsageRequiredAlternativeGroup>()],
            };
        }

        return ParseOptionBundle(tokens, required);
    }

    private static UsageRequiredAlternativeGroup? ParseOptionBundle(IReadOnlyList<string> tokens, bool required)
    {
        var members = new List<UsageRequiredAlternativeMember>();
        var groups = new List<UsageRequiredAlternativeGroup>();
        var requiredMember = true;
        foreach (var token in tokens)
        {
            if (token == ":")
            {
                requiredMember = false;
            }
            else if (IsWrapped(token))
            {
                var nested = ParseOptionConstraint(token, requiredMember);
                if (nested is null)
                {
                    return null;
                }

                groups.Add(nested);
            }
            else
            {
                members.AddRange(GetOptionSwitches(token).Select(optionSwitch => new UsageRequiredAlternativeMember
                {
                    OptionSwitch = optionSwitch.Replace("--[no-]", "--", StringComparison.Ordinal),
                    IsRequired = requiredMember,
                }));
            }
        }

        return new UsageRequiredAlternativeGroup
        {
            IsRequired = required,
            IsChoice = false,
            Members = members,
            Groups = groups,
        };
    }

    internal static IEnumerable<IReadOnlySet<string>> GetOptionalOptionGroups(string? synopsis) =>
        GetOptionalOptionGroups(synopsis, null, includePlainBundles: true);

    internal static IEnumerable<IReadOnlySet<string>> GetOptionalResourceOptionGroups(string? synopsis,
        IReadOnlyList<CliArgumentGroup>? documentedGroups = null) =>
        GetOptionalOptionGroups(synopsis, documentedGroups, includePlainBundles: false);

    private static IEnumerable<IReadOnlySet<string>> GetOptionalOptionGroups(string? synopsis,
        IReadOnlyList<CliArgumentGroup>? documentedGroups, bool includePlainBundles)
    {
        return synopsis is null ? [] : Tokenize(synopsis).SelectMany(token => Visit(token, false));

        IEnumerable<IReadOnlySet<string>> Visit(string token, bool optional)
        {
            if (!IsWrapped(token))
            {
                yield break;
            }

            optional |= token.StartsWith('[');
            var tokens = TokenizeOptionGroup(TrimWrapper(token));
            var colon = tokens.IndexOf(":");
            if (includePlainBundles && optional && colon < 0 && tokens.Count > 1
                && !tokens.Contains("|") && ContainsOnlyInlineOptions(tokens))
            {
                yield return EnumerateInlineOptionSwitches(tokens).ToHashSet(StringComparer.Ordinal);
            }

            if (colon >= 0 && !tokens.Take(colon).Contains("|") && ContainsOnlyInlineOptions(tokens))
            {
                if (optional)
                {
                    yield return EnumerateInlineOptionSwitches(tokens).ToHashSet(StringComparer.Ordinal);
                }

                // Selectors after ':' belong to the optional side of this resource bundle.
                // Their own nested requirements still apply when they are selected.
                var selectors = tokens.Skip(colon + 1).ToArray();
                // Alternatives select whole branches. Splitting their members would
                // make required children within the selected branch optional too.
                var optionalSelectors = selectors.Contains("|")
                    ? SplitTopLevelAlternatives(string.Join(" ", selectors))
                    : selectors.Where(item => item != ":");
                foreach (var selector in optionalSelectors)
                {
                    var selectorTokens = TokenizeOptionGroup(selector);
                    var switches = EnumerateInlineOptionSwitches(selectorTokens).ToHashSet(StringComparer.Ordinal);
                    // gcloud can print common optional selectors before a nested choice
                    // without wrapping that choice. Keep a whole branch only when its
                    // documented group confirms the same members.
                    if (documentedGroups is not null && selectorTokens.Count > 1
                        && !EnumerateArgumentGroups(documentedGroups).Any(group => switches.SetEquals(
                            group.FlattenArguments().Select(argument => argument.SwitchName))))
                    {
                        foreach (var selectorToken in selectorTokens.Where(item => item is not (":" or "|")))
                        {
                            yield return EnumerateInlineOptionSwitches([selectorToken]).ToHashSet(StringComparer.Ordinal);
                        }
                    }
                    else
                    {
                        yield return switches;
                    }
                }
            }

            foreach (var nested in tokens.SelectMany(item => Visit(item, optional && tokens.Count == 1)))
            {
                yield return nested;
            }
        }
    }

    private static bool IsDocumentedOptionGroup(string token, IReadOnlyList<CliArgumentGroup> groups)
    {
        if (!IsWrapped(token) || !token.Contains(':'))
        {
            return false;
        }

        var tokens = TokenizeOptionGroup(TrimWrapper(token));
        if (!ContainsOnlyInlineOptions(tokens))
        {
            return false;
        }

        var switches = EnumerateInlineOptionSwitches(tokens).ToHashSet(StringComparer.Ordinal);
        return EnumerateArgumentGroups(groups).Count(group => MatchesDocumentedOptionGroup(group, switches)) == 1;
    }

    private static IEnumerable<CliArgumentGroup> EnumerateArgumentGroups(IEnumerable<CliArgumentGroup> groups)
    {
        foreach (var group in groups)
        {
            yield return group;
            foreach (var nested in EnumerateArgumentGroups(group.Groups))
            {
                yield return nested;
            }
        }
    }

    private static IEnumerable<string> EnumerateInlineOptionSwitches(IEnumerable<string> tokens) =>
        tokens.SelectMany(static token => IsWrapped(token)
            ? EnumerateInlineOptionSwitches(TokenizeOptionGroup(TrimWrapper(token)))
            : GetOptionSwitches(token));

    private static List<string> TokenizeOptionGroup(string content) =>
        [.. SplitTopLevelAlternatives(content, ':').SelectMany((part, index) =>
            index == 0 ? Tokenize(part) : [":", .. Tokenize(part)])];

    private static List<string> TokenizeNestedGroup(string content)
    {
        var options = TokenizeOptionGroup(content);
        // Colons inside resource names and values retain their original operand grammar.
        return ContainsOnlyInlineOptions(options) ? options : Tokenize(content);
    }

    private static bool MatchesDocumentedOptionGroup(CliArgumentGroup group, HashSet<string> switches)
    {
        var arguments = group.FlattenArguments().ToArray();
        // An at-most-one rule alone cannot preserve a required synopsis group's minimum cardinality.
        return group.Kind.HasFlag(CliArgumentGroupKind.AtLeastOne)
            && arguments.All(static argument => !argument.IsPositional)
            && switches.SetEquals(arguments.Select(static argument => argument.SwitchName));
    }

    private static bool ContainsOnlyInlineOptions(IEnumerable<string> tokens)
    {
        var optionTokens = tokens.Where(static token => token is not (":" or "|")).ToArray();
        return optionTokens.Length > 0 && optionTokens.All(static token => IsWrapped(token)
            ? ContainsOnlyInlineOptions(TokenizeOptionGroup(TrimWrapper(token)))
            : GetOptionSwitches(token).Count > 0);
    }

    private static bool TryParseNestedOperands(
        List<string> nestedTokens,
        bool isRequiredGroup,
        int positionIndex,
        CommandLinePhase phase,
        out IReadOnlyList<CliPositionalArgument> arguments,
        out IReadOnlyList<string> requiredOptionSwitches,
        IReadOnlyList<CliOptionDefinition>? options = null)
    {
        arguments = [];
        requiredOptionSwitches = [];
        var parsedRequiredOptions = new List<string>();
        var parsedArguments = new List<CliPositionalArgument>();
        string? associatedOptionSwitch = null;
        foreach (var nestedToken in nestedTokens)
        {
            if (TryParseNestedOperandGroup(nestedToken, positionIndex + parsedArguments.Count, phase,
                    out var nestedArguments, out var nestedRequiredOptions, options))
            {
                parsedArguments.AddRange(nestedArguments);
                parsedRequiredOptions.AddRange(nestedRequiredOptions);
                associatedOptionSwitch = null;
                continue;
            }

            var isOptionSwitch = TryGetOptionSwitch(nestedToken, out var optionSwitch);
            if (isOptionSwitch)
            {
                associatedOptionSwitch = optionSwitch;
            }
            if (IsRequiredUsageToken(nestedToken)
                && SplitTopLevelAlternatives(TrimWrapper(nestedToken)).Count <= 1)
            {
                parsedRequiredOptions.AddRange(GetOptionSwitches(nestedToken));
            }

            if (TryApplyStandaloneRepeat(nestedToken, parsedArguments))
            {
                continue;
            }

            if (IsNonOperandSyntax(nestedToken))
            {
                if (!isOptionSwitch)
                {
                    associatedOptionSwitch = null;
                }

                continue;
            }

            var argument = ParseOperand(
                nestedToken,
                positionIndex + parsedArguments.Count,
                phase);
            if (argument is null)
            {
                return false;
            }

            parsedArguments.Add(argument with
            {
                AssociatedOptionSwitch = associatedOptionSwitch,
            });
            associatedOptionSwitch = null;
        }

        arguments = [.. parsedArguments.Select(argument => argument with
        {
            IsRequired = isRequiredGroup && argument.IsRequired,
            CSharpType = GetCSharpType(isRequiredGroup && argument.IsRequired, argument.IsVariadic),
        })];
        requiredOptionSwitches = isRequiredGroup ? parsedRequiredOptions : [];
        return true;
    }

    private static bool TryParseColonSeparatedOperands(
        List<string> tokens,
        bool groupRequired,
        int positionIndex,
        CommandLinePhase phase,
        out IReadOnlyList<CliPositionalArgument> arguments,
        out IReadOnlyList<string> requiredOptionSwitches)
    {
        arguments = [];
        requiredOptionSwitches = [];
        var separator = tokens.IndexOf(":");
        if (separator <= 0)
        {
            return false;
        }

        // A selector-only suffix can come from a fully qualified resource or configuration.
        // Other colon groups retain operands on both sides of the separator.
        var hasOnlySelectors = separator < tokens.Count - 1
                               && tokens.Skip(separator + 1).All(static token =>
                                   IsOptionControlToken(token) && GetOptionSwitches(token).Count > 0);
        var operandTokens = hasOnlySelectors
            ? tokens.Take(separator)
            : tokens.Where(static token => token != ":");
        var parsed = ParseOperandTokens(operandTokens, phase);
        requiredOptionSwitches = groupRequired ? parsed.RequiredOptionSwitches : [];
        var groupArguments = parsed.Arguments;
        arguments = [.. groupArguments.Select((argument, index) => argument with
        {
            PositionIndex = positionIndex + index,
            IsRequired = argument.IsRequired && groupRequired,
            CSharpType = GetCSharpType(argument.IsRequired && groupRequired, argument.IsVariadic),
        })];
        return arguments.Count > 0;
    }

    private static string TrimTrailingOperandPunctuation(string token) =>
        token.Trim().TrimEnd(',', ';', ':');

    private static bool HasRequiredSuffixOutsideOptionalPrefix(string token) =>
        token.StartsWith('[') && GetWrappedPrefixSuffix(token)?.Any(char.IsLetterOrDigit) == true;

    private static string? GetWrappedPrefixSuffix(string token)
    {
        if (token.Length == 0 || token[0] is not ('[' or '('))
        {
            return null;
        }

        var opening = token[0];
        var closing = opening == '[' ? ']' : ')';
        var depth = 0;
        for (var index = 0; index < token.Length; index++)
        {
            if (token[index] == opening)
            {
                depth++;
            }
            else if (token[index] == closing && --depth == 0)
            {
                return token[(index + 1)..];
            }
        }

        return null;
    }

    private static bool TrySelectRequiredCompoundPlaceholder(
        string token,
        out string requiredPlaceholder)
    {
        var optionalDepth = 0;
        var requiredPlaceholders = new List<string>();
        var hasOptionalPlaceholder = false;

        for (var index = 0; index < token.Length; index++)
        {
            if (token[index] == '[')
            {
                optionalDepth++;
                continue;
            }

            if (token[index] == ']')
            {
                optionalDepth = Math.Max(0, optionalDepth - 1);
                continue;
            }

            if (token[index] != '<')
            {
                continue;
            }

            var end = token.IndexOf('>', index + 1);
            if (end < 0)
            {
                break;
            }

            var placeholder = token[(index + 1)..end].Trim();
            if (!string.IsNullOrWhiteSpace(placeholder))
            {
                if (optionalDepth == 0)
                {
                    requiredPlaceholders.Add(placeholder);
                }
                else
                {
                    hasOptionalPlaceholder = true;
                }
            }

            index = end;
        }

        requiredPlaceholder = requiredPlaceholders.Count > 0
            ? requiredPlaceholders[^1]
            : string.Empty;
        return hasOptionalPlaceholder && requiredPlaceholders.Count > 0;
    }

    private static string SelectCanonicalAlternative(string content)
    {
        if (content.StartsWith('(') && GetWrappedPrefixSuffix(content)?.StartsWith(':') == true)
        {
            return content;
        }

        var alternatives = content.Split(
            '|',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (alternatives.Length > 1)
        {
            return alternatives.FirstOrDefault(static alternative =>
                       TrimControlWrappers(alternative) != "-"
                       && IsOperandAlternative(alternative))
                   ?? alternatives.FirstOrDefault(IsOperandAlternative)
                   ?? alternatives[0];
        }

        return content
            .Replace("/", " Or ", StringComparison.Ordinal)
            .Replace("\\", " Or ", StringComparison.Ordinal);
    }

    private static List<string> CollapseAlternatives(IEnumerable<string> sourceTokens)
    {
        var tokens = sourceTokens.ToList();
        var collapsed = new List<string>();
        for (var index = 0; index < tokens.Count; index++)
        {
            var token = tokens[index];
            while (index + 2 < tokens.Count && tokens[index + 1] == "|")
            {
                token = $"{token}|{tokens[index + 2]}";
                index += 2;
            }

            collapsed.Add(token);
        }

        return collapsed;
    }

    private static List<string> TrimTrailingUsageExplanation(IEnumerable<string> sourceTokens)
    {
        var tokens = sourceTokens.ToList();
        var punctuationBoundaryIndex = tokens.FindIndex(static token =>
            token.Length > 1
            && token[^1] == '.'
            && token[^2] is ']' or '>' or '}' or ')');
        var optionDescriptionBoundaryIndex = tokens.FindIndex(static token =>
            token.StartsWith('-')
            && token.EndsWith(','));
        var boundaryIndex = new[] { punctuationBoundaryIndex, optionDescriptionBoundaryIndex }
            .Where(index => index >= 0)
            .DefaultIfEmpty(-1)
            .Min();
        if (boundaryIndex < 0)
        {
            return tokens;
        }

        if (boundaryIndex == punctuationBoundaryIndex)
        {
            tokens[boundaryIndex] = tokens[boundaryIndex][..^1];
            boundaryIndex++;
        }

        return [.. tokens.Take(boundaryIndex)];
    }

    private static string? NormalizeOperandName(string content)
    {
        var cleaned = new string([.. content.Select(character => char.IsLetterOrDigit(character) ? character : ' ')]);
        var words = cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0
            ? null
            : string.Concat(words.Select(GeneratorUtils.ToPascalCase));
    }

    private static bool TryApplyStandaloneRepeat(
        string token,
        List<CliPositionalArgument> arguments)
    {
        if (token is not ("..." or "…" or "[...]" or "[…]") || arguments.Count == 0)
        {
            return false;
        }

        arguments[^1] = arguments[^1] with
        {
            CSharpType = GetCSharpType(arguments[^1].IsRequired, isVariadic: true),
            IsVariadic = true,
        };
        return true;
    }

    private static bool TryUnwrapOptionTerminatedOperand(
        string token,
        out string operand)
    {
        var content = TrimWrapper(token).Trim();
        if (!content.StartsWith("--", StringComparison.Ordinal)
            || content.Length == 2
            || !char.IsWhiteSpace(content[2]))
        {
            operand = "";
            return false;
        }

        operand = content[2..].Trim();
        return !string.IsNullOrWhiteSpace(operand);
    }

    private static bool IsStandaloneOptionTerminator(string token) =>
        TrimWrapper(token).Trim() == "--";

    private static bool IsControlToken(string token)
    {
        var content = TrimControlWrappers(token);
        return string.IsNullOrWhiteSpace(content)
               || content.StartsWith('-')
               || ControlTokens.Contains(content)
               || content.All(character => !char.IsLetterOrDigit(character));
    }

    private static bool IsNonOperandSyntax(string token)
    {
        if (IsParentheticalExplanation(token))
        {
            return true;
        }

        var content = TrimControlWrappers(token);
        if (HasMixedOptionOperandAlternatives(content)
            || HasLoneDashOperandAlternatives(content))
        {
            return false;
        }

        if (HasOnlyOptionControlAlternatives(content))
        {
            return true;
        }

        return string.IsNullOrWhiteSpace(content)
               || content.StartsWith('-')
               || IsOptionControlLabel(content)
               || content.All(character => !char.IsLetterOrDigit(character));
    }

    private static bool IsParentheticalExplanation(string token)
    {
        var trimmed = token.Trim();
        return trimmed.StartsWith("(in ", StringComparison.OrdinalIgnoreCase)
               && trimmed.EndsWith(')');
    }

    private static bool IsOptionControlLabel(string content) =>
        OptionControlTokens.Contains(content)
        || content.EndsWith(" flags", StringComparison.OrdinalIgnoreCase)
        || (content.EndsWith(" options", StringComparison.OrdinalIgnoreCase)
            && !IsForwardedOptionLabel(content));

    private static bool IsOptionControlToken(string token)
    {
        var content = TrimControlWrappers(token);
        return !HasMixedOptionOperandAlternatives(content)
               && !HasLoneDashOperandAlternatives(content)
               && (IsOptionAlternative(content)
                   || IsOptionControlLabel(content));
    }

    private static bool IsPhaseControlToken(string token)
    {
        var content = TrimControlWrappers(token);
        return IsOptionControlToken(token)
               || GetAlternatives(content).Any(IsOptionAlternative);
    }

    private static bool TryGetOptionSwitch(string token, out string optionSwitch)
    {
        var content = TrimControlWrappers(token).TrimEnd('[', ',', ':');
        if (content.IndexOfAny([' ', '\t', '=']) >= 0
            || content.Length <= 1
            || !content.StartsWith('-')
            || content == "--")
        {
            optionSwitch = "";
            return false;
        }

        optionSwitch = content;
        return true;
    }

    private static IReadOnlyList<string> GetOptionSwitches(string token)
    {
        var content = TrimControlWrappers(token);
        // Cobra can attach value choices to a parenthesized alias prefix: (-o|--output=)json|yaml.
        var attachedAliases = GetAttachedOptionAliases(content);
        if (attachedAliases.Count > 0)
        {
            return attachedAliases;
        }
        var alternatives = SplitTopLevelAlternatives(content);
        if (alternatives.Count > 1
            && alternatives.Any(IsOptionAlternative)
            && alternatives.Any(IsOperandAlternative))
        {
            return [];
        }

        return [.. alternatives
            .SelectMany(GetOptionSwitchesFromAlternative)
            .Distinct(StringComparer.Ordinal)];
    }

    private static IReadOnlyList<string> GetAttachedOptionAliases(string content)
    {
        if (GetWrappedPrefixSuffix(content) is not { Length: > 0 } suffix
            || !char.IsLetterOrDigit(suffix[0]))
        {
            return [];
        }

        var alternatives = SplitTopLevelAlternatives(TrimWrapper(content[..^suffix.Length]));
        return alternatives.Count > 1
               && alternatives.All(alternative => TryGetOptionSwitch(alternative.TrimEnd('='), out _))
            ? [.. alternatives.Select(alternative => alternative.TrimEnd('='))]
            : [];
    }

    private static IReadOnlyList<string> GetOptionSwitchesFromAlternative(string alternative)
    {
        var tokens = Tokenize(alternative);
        var nestedSwitches = tokens
            .Select(GetOptionSwitch)
            .OfType<string>()
            .ToArray();
        if (nestedSwitches.Length > 1 && nestedSwitches.Length == tokens.Count)
        {
            return nestedSwitches;
        }

        return GetOptionSwitch(alternative) is { } optionSwitch
            ? [optionSwitch]
            : [];
    }

    private static string? GetOptionSwitch(string alternative)
    {
        var content = TrimControlWrappers(alternative);
        var endIndex = content.IndexOfAny([' ', '\t', '=']);
        var optionSwitch = (endIndex < 0 ? content : content[..endIndex])
            .TrimEnd('[', ',', ':');
        if (optionSwitch.Length > 1
            && optionSwitch.StartsWith('-')
            && optionSwitch != "--")
        {
            return optionSwitch;
        }

        return null;
    }

    private static string? SelectPreferredOptionSwitch(IReadOnlyList<string> optionSwitches) =>
        optionSwitches.FirstOrDefault(static optionSwitch => optionSwitch.StartsWith("--", StringComparison.Ordinal))
        ?? (optionSwitches.Count > 0 ? optionSwitches[0] : null);

    private static bool HasInlineOptionValue(string token)
    {
        var content = TrimControlWrappers(token);
        return content.IndexOfAny([' ', '\t', '=']) > 1
               || GetAttachedOptionAliases(content).Count > 0;
    }

    private static bool HasMixedOptionOperandAlternatives(string content)
    {
        if (ContainsOnlyInlineOptions(TokenizeNestedGroup(content)))
        {
            return false;
        }

        var alternatives = GetAlternatives(content);
        return !HasOptionValueAlternatives(content)
               && alternatives.Length > 1
               && alternatives.Any(IsOptionAlternative)
               && alternatives.Any(IsOperandAlternative);
    }

    private static bool HasOptionValueAlternatives(string content)
    {
        var normalized = TrimControlWrappers(content);
        var alternatives = SplitTopLevelAlternatives(normalized);
        if (alternatives.Count > 1
            && (GetBundledOperandBranch(alternatives) is not null
                || HasOptionConjunctionAndOperand(alternatives)))
        {
            return false;
        }

        if (HasOptionAssignment(normalized))
        {
            return true;
        }

        var valueStartIndex = GetOptionValueStartIndex(normalized);

        return valueStartIndex > 1
               && valueStartIndex < normalized.Length
               && normalized.StartsWith('-')
               && normalized[valueStartIndex] != '|'
               && !StartsWithOptionSwitch(normalized, valueStartIndex)
               && normalized.IndexOf('|', valueStartIndex + 1) >= 0;
    }

    private static bool HasOptionConjunctionAndOperand(IReadOnlyList<string> alternatives)
    {
        var branches = alternatives.Select(static alternative => GetRequiredAlternativeMembers(
            ParseOperandTokens(TokenizeNestedGroup(TrimControlWrappers(alternative)), CommandLinePhase.EarlyOperand))).ToArray();

        // Pure option groups keep their option-specific reconciliation, including nested choices.
        return branches.Any(static members => members.Any(static member => member.PositionalPropertyName is not null))
               && branches.Any(static members =>
                   members.Count > 1 && members.All(static member => member.OptionSwitch is not null));
    }

    // A following switch starts a conjunction; a lone dash can still be a value such as stdin.
    private static bool StartsWithOptionSwitch(string content, int index) =>
        content[index] == '-'
        && index + 1 < content.Length
        && (content[index + 1] == '-' || char.IsLetter(content[index + 1]));

    private static int GetOptionValueStartIndex(string content)
    {
        var valueStartIndex = SkipWhitespace(content, content.IndexOfAny([' ', '\t']));
        while (valueStartIndex >= 0
               && valueStartIndex < content.Length
               && content[valueStartIndex] == '|')
        {
            var aliasStartIndex = SkipWhitespace(content, valueStartIndex + 1);
            if (aliasStartIndex >= content.Length || content[aliasStartIndex] != '-')
            {
                return valueStartIndex;
            }

            var aliasEndIndex = content.IndexOfAny([' ', '\t', '='], aliasStartIndex);
            if (aliasEndIndex < 0)
            {
                return content.Length;
            }

            valueStartIndex = SkipWhitespace(content, aliasEndIndex);
        }

        return valueStartIndex;
    }

    private static int SkipWhitespace(string content, int startIndex)
    {
        while (startIndex >= 0
               && startIndex < content.Length
               && char.IsWhiteSpace(content[startIndex]))
        {
            startIndex++;
        }

        return startIndex;
    }

    private static bool HasOptionAssignment(string content)
    {
        var assignmentIndex = content.IndexOf('=');
        if (assignmentIndex <= 1 || !content.StartsWith('-'))
        {
            return false;
        }

        var branchStartIndex = content.LastIndexOf('|', assignmentIndex) + 1;
        while (branchStartIndex < assignmentIndex && char.IsWhiteSpace(content[branchStartIndex]))
        {
            branchStartIndex++;
        }

        return branchStartIndex + 1 < assignmentIndex
               && content[branchStartIndex] == '-';
    }

    private static bool HasLoneDashOperandAlternatives(string content)
    {
        var alternatives = GetAlternatives(content);
        return alternatives.Length > 1
               && alternatives.Any(static alternative => TrimControlWrappers(alternative) == "-")
               && alternatives.Any(static alternative =>
                   TrimControlWrappers(alternative) != "-"
                   && IsOperandAlternative(alternative));
    }

    private static bool HasOnlyOptionControlAlternatives(string content)
    {
        var alternatives = SplitTopLevelAlternatives(content);
        return alternatives.Count > 1
               && alternatives.All(static alternative =>
               {
                   var normalized = TrimControlWrappers(alternative);
                   return ContainsOnlyInlineOptions(TokenizeNestedGroup(normalized))
                          || IsOptionControlLabel(normalized);
               });
    }

    private static string[] GetAlternatives(string content) => content.Split(
        '|',
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool IsOptionAlternative(string alternative)
    {
        var content = TrimControlWrappers(alternative);
        return content.Length > 1 && content.StartsWith('-');
    }

    private static bool IsOperandAlternative(string alternative)
    {
        var content = TrimControlWrappers(alternative);
        return !string.IsNullOrWhiteSpace(content)
               && !IsOptionAlternative(content)
               && !IsOptionControlLabel(content);
    }

    private static string TrimControlWrappers(string token) => TrimControlWrappers(token, out _);

    private static string TrimControlWrappers(string token, out bool hasRepetition)
    {
        hasRepetition = false;
        var content = token.Trim();
        while (true)
        {
            content = content.TrimEnd(',', ':', ';');
            if (content.EndsWith("...", StringComparison.Ordinal) || content.EndsWith('…'))
            {
                hasRepetition = true;
                content = content.TrimEnd('.', '…').TrimEnd();
            }
            if (!IsWrapped(content))
            {
                return content;
            }

            content = TrimWrapper(content).Trim();
        }
    }

    private static bool TokenMatchesCommandPart(string token, string commandPart)
    {
        var normalized = NormalizeLiteral(token);
        return normalized.Equals(commandPart, StringComparison.OrdinalIgnoreCase)
               || normalized.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Contains(commandPart, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeLiteral(string token) =>
        TrimWrapper(token.Trim().TrimEnd(',', ':')).Trim();

    private static string TrimWrapper(string token)
    {
        if (!IsWrapped(token))
        {
            return token;
        }

        return token[1..^1];
    }

    private static bool IsWrapped(string token) =>
        token.Length >= 2
        && TryGetClosingDelimiter(token[0], out var closingDelimiter)
        && token[^1] == closingDelimiter;

    private static bool TryGetClosingDelimiter(char openingDelimiter, out char closingDelimiter)
    {
        closingDelimiter = openingDelimiter switch
        {
            '[' => ']',
            '<' => '>',
            '{' => '}',
            '(' => ')',
            _ => '\0',
        };
        return closingDelimiter != '\0';
    }

    private static string GetCSharpType(bool isRequired, bool isVariadic)
    {
        var type = isVariadic ? "IEnumerable<string>" : "string";
        return isRequired ? type : $"{type}?";
    }

    private sealed record CommandMatch(int EndIndex, int PartCount);
}

/// <summary>
/// Result of parsing a CLI usage synopsis.
/// </summary>
public sealed record UsageSynopsisParseResult
{
    internal IReadOnlyList<string> OperandTokens { get; init; } = [];

    // Retains option-group syntax that a tool defers while parsing positional operands.
    internal string? ArgumentGroupSynopsis { get; init; }

    internal static UsageSynopsisParseResult Empty { get; } = new();

    internal static UsageSynopsisParseResult Unmatched(string synopsis) => new()
    {
        Synopsis = synopsis,
    };

    public string? Synopsis { get; init; }

    public bool CommandMatched { get; init; }

    public bool HasExtractedSynopses { get; init; }

    public int MatchedCommandPartCount { get; init; }

    public int MatchedSynopsisCount { get; init; }

    public bool HasAmbiguousMatch { get; init; }

    public bool HasOperandTokens { get; init; }

    internal bool SupportsRequiredAlternativeInference { get; init; }

    internal IReadOnlyList<string> RequiredOptionSwitches { get; init; } = [];

    internal IReadOnlyList<UsageSynopsisParseResult> RequirednessCandidates { get; init; } = [];

    public IReadOnlyList<CliPositionalArgument> PositionalArguments { get; init; } = [];

    public IReadOnlyList<string> UnparsedOperandTokens { get; init; } = [];

    public IReadOnlyList<UsageRequiredAlternativeGroup> RequiredAlternativeGroups { get; init; } = [];
}

/// <summary>
/// A required choice recovered from one or more usage synopses.
/// </summary>
public sealed record UsageRequiredAlternativeGroup
{
    internal bool IsMutuallyExclusive { get; init; }

    internal bool AllowManualArguments { get; init; }

    /// <summary>Whether this constraint requires the group to be supplied.</summary>
    public bool IsRequired { get; init; } = true;

    /// <summary>
    /// Whether members and nested groups are alternatives rather than one required bundle.
    /// </summary>
    public bool IsChoice { get; init; } = true;

    /// <summary>
    /// Option switches and positional properties participating in the choice.
    /// </summary>
    public required IReadOnlyList<UsageRequiredAlternativeMember> Members { get; init; }

    /// <summary>
    /// Required bundles participating as branches in this choice.
    /// </summary>
    public IReadOnlyList<UsageRequiredAlternativeGroup> Groups { get; init; } = [];

    internal IEnumerable<UsageRequiredAlternativeMember> EnumerateMembers() =>
        Members.Concat(Groups.SelectMany(static group => group.EnumerateMembers()));
}

/// <summary>
/// An option or positional operand participating in a required usage choice.
/// </summary>
public sealed record UsageRequiredAlternativeMember
{
    // Distinguishes a combined operand from a bare value in a usage alternative.
    internal string? ValuePattern { get; init; }

    // A negatable flag can complete a usage form only through its selecting value.
    internal bool? RequiredFlagValue { get; init; }

    /// <summary>Whether this member is mandatory when its bundle is supplied.</summary>
    public bool IsRequired { get; init; } = true;

    /// <summary>
    /// Option spelling when this member is supplied through a named option.
    /// </summary>
    public string? OptionSwitch { get; init; }

    /// <summary>
    /// Generated positional property name when this member is a true operand.
    /// </summary>
    public string? PositionalPropertyName { get; init; }
}
