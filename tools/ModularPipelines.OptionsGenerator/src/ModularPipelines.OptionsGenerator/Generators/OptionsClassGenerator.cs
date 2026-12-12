using System.Text;
using ModularPipelines.Attributes;
using ModularPipelines.OptionsGenerator.Models;

namespace ModularPipelines.OptionsGenerator.Generators;

/// <summary>
/// Generates strongly-typed C# options classes using the new CLI attribute system.
/// </summary>
public class OptionsClassGenerator : ICodeGenerator
{
    public Task<IReadOnlyList<GeneratedFile>> GenerateAsync(CliToolDefinition tool, CancellationToken cancellationToken = default)
    {
        tool = InheritedPropertyCollisionResolver.Resolve(tool);
        var files = new List<GeneratedFile>();

        foreach (var command in tool.Commands)
        {
            var content = GenerateOptionsClass(command, tool);
            var fileName = $"{command.ClassName}.Generated.cs";
            var relativePath = Path.Combine(tool.OutputDirectory, "Options", fileName);

            files.Add(new GeneratedFile
            {
                RelativePath = relativePath,
                Content = content
            });
        }

        return Task.FromResult<IReadOnlyList<GeneratedFile>>(files);
    }

    private static string GenerateOptionsClass(CliCommandDefinition command, CliToolDefinition tool)
    {
        var sb = new StringBuilder();

        // File header
        GenerateFileHeader(sb, command.DocumentationUrl);

        GenerateUsings(sb, command, tool);

        // Namespace
        sb.AppendLine($"namespace {tool.TargetNamespace}.Options;");
        sb.AppendLine();

        var positionalArguments = CliPositionalArgument.MergeDuplicates(command.PositionalArguments);
        var constructorParameters = GeneratorUtils.GetRequiredConstructorParameters(command, positionalArguments);

        var supportsAlternateInputModes = SupportsAlternateInputModes(command, positionalArguments);
        var requiresValueValidation = constructorParameters.Any(parameter =>
            IsCollectionParameter(parameter)
            || RequiresNullGuard(parameter));
        var usesExplicitRequiredConstructor = supportsAlternateInputModes || requiresValueValidation
            || command.RequiredOptions.Any(static option => option.IsFlag || option.ShadowsGlobalOption);

        // Parameter tags belong on the primary declaration or the explicit constructor.
        GeneratorUtils.GenerateConstructorXmlDocumentation(
            sb, command, constructorParameters, includeParameters: !usesExplicitRequiredConstructor);
        GenerateClassAttributes(sb, command);

        // Class declaration. The returned set contains the names emitted as
        // primary-constructor parameters, so a name scraped as both required and
        // optional can't produce two members (CS0102).
        var existingPropertyNames = GenerateClassDeclaration(
            sb,
            command,
            positionalArguments,
            usePrimaryConstructor: !usesExplicitRequiredConstructor);

        sb.AppendLine("{");
        if (usesExplicitRequiredConstructor)
        {
            GenerateRequiredConstructor(
                sb,
                command,
                positionalArguments,
                includePrivateParameterlessConstructor: supportsAlternateInputModes);
            if (!supportsAlternateInputModes)
            {
                // Alternate-input factories leave operation values unset, so they cannot
                // promise the non-null outputs of positional record deconstruction.
                GenerateRequiredDeconstruct(sb, command, positionalArguments);
            }
        }

        if (supportsAlternateInputModes)
        {
            GenerateAlternateInputFactories(sb, command);
        }

        var emittedOptions = GenerateProperties(
            sb,
            command,
            positionalArguments,
            existingPropertyNames,
            usesExplicitRequiredConstructor,
            requiredPropertiesAreNonNullable: usesExplicitRequiredConstructor && !supportsAlternateInputModes);
        GenerateValidation(sb, command, positionalArguments, emittedOptions);
        var manualUsage = command.RequiredAlternativeGroups.SingleOrDefault(static group => group.AllowManualArguments);
        if (manualUsage is not null)
        {
            GenerateManualUsageCheck(sb, command, tool, manualUsage);
        }
        GeneratorUtils.GenerateRedactingPrintMembers(sb);
        sb.AppendLine("}");

        return sb.ToString();
    }

    private static void GenerateUsings(StringBuilder sb, CliCommandDefinition command, CliToolDefinition tool)
    {
        if (command.Options.Any(static option => option.IsSecret)
            || command.PositionalArguments.Any(static argument => argument.IsSecret))
        {
            sb.AppendLine("using ModularPipelines.Secrets;");
        }

        sb.AppendLine("using System.CodeDom.Compiler;");
        sb.AppendLine("using System.Diagnostics.CodeAnalysis;");
        sb.AppendLine("using ModularPipelines.Attributes;");

        // Include the existing Options namespace where the base class lives
        sb.AppendLine($"using {tool.TargetNamespace}.Options;");

        // Validation and snapshot helpers inspect CLI values even for ordinary collection properties.
        if (RequiresCommandValidation(command)
            || command.Options.Any(static option => option.RequiresRootNamespace)
            || command.PositionalArguments.Any(static argument =>
                CliOptionDefinition.TypeRequiresRootNamespace(argument.CSharpType)))
        {
            sb.AppendLine("using ModularPipelines;");
        }

        if (command.Options.Any(o => o.ValidationConstraints is not null)
            || RequiresCommandValidation(command))
        {
            sb.AppendLine("using System.ComponentModel.DataAnnotations;");
        }

        // Include enums namespace if any options use enum types
        if (GeneratorUtils.UsesGeneratedEnums(tool, command))
        {
            sb.AppendLine($"using {tool.TargetNamespace}.Enums;");
        }

        sb.AppendLine();
    }

    private static void GenerateClassAttributes(StringBuilder sb, CliCommandDefinition command)
    {
        sb.AppendLine(GeneratorUtils.GeneratedCodeAttribute);
        sb.AppendLine("[ExcludeFromCodeCoverage]");
        // CliSubCommand attribute - contains only the subcommand parts (tool name comes from base class)
        if (command.CommandParts.Length > 0)
        {
            var args = string.Join(
                ", ",
                command.CommandParts.Select(GeneratorUtils.FormatStringLiteral));
            sb.AppendLine($"[CliSubCommand({args})]");
        }
    }

    private static List<CliOptionDefinition> GenerateProperties(
        StringBuilder sb,
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        HashSet<string> existingPropertyNames,
        bool includeRequiredProperties,
        bool requiredPropertiesAreNonNullable)
    {
        // Primary-constructor options already have properties; explicit constructors do not.
        List<CliOptionDefinition> emittedOptions = includeRequiredProperties ? [] : [.. command.RequiredOptions];
        // Required definitions own colliding names, including with explicit constructors.
        var alternativeProperties = command.RequiredAlternativeGroups
            .SelectMany(static group => group.PropertyNames).ToHashSet(StringComparer.Ordinal);
        foreach (var option in command.Options
                     .Where(option => includeRequiredProperties || !option.IsRequired)
                     .OrderByDescending(static option => option.IsRequired))
        {
            if (!existingPropertyNames.Add(option.PropertyName))
            {
                continue; // Skip duplicates
            }
            GenerateProperty(sb, option, requiredPropertiesAreNonNullable,
                alternativeProperties.Contains(option.PropertyName));
            emittedOptions.Add(option);
            sb.AppendLine();
        }

        // Positional arguments - skip duplicates
        foreach (var positional in positionalArguments.Where(positional =>
                     includeRequiredProperties || !positional.IsRequired))
        {
            if (existingPropertyNames.Contains(positional.PropertyName))
            {
                continue; // Skip duplicates
            }
            GeneratePositionalArgument(sb, positional, requiredPropertiesAreNonNullable,
                alternativeProperties.Contains(positional.PropertyName));
            existingPropertyNames.Add(positional.PropertyName);
            sb.AppendLine();
        }

        return emittedOptions;
    }

    private static void GenerateFileHeader(StringBuilder sb, string? documentationUrl)
    {
        GeneratorUtils.GenerateFileHeaderWithNullable(sb, documentationUrl);
    }

    /// <summary>
    /// Emits the class declaration and returns the member names emitted as
    /// primary-constructor parameters, so property emission can skip duplicates.
    /// </summary>
    private static HashSet<string> GenerateClassDeclaration(
        StringBuilder sb,
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        bool usePrimaryConstructor)
    {
        var constructorParameters = GeneratorUtils.GetRequiredConstructorParameters(command, positionalArguments);
        var existingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (constructorParameters.Count > 0 && usePrimaryConstructor)
        {
            // Use primary constructor for required parameters
            var parameters = new List<string>();

            foreach (var parameter in constructorParameters)
            {
                var attribute = parameter.Option is { } option
                    ? GeneratorUtils.GenerateCliAttributeString(option)
                    : GetPositionalAttributeString(parameter.PositionalArgument!);
                var secretAttribute = parameter.Option is { IsSecret: true } secretOption
                    ? $"{GeneratorUtils.GenerateSecretAttribute(secretOption)}, "
                    : parameter.IsSecret ? "SecretValue, " : "";
                parameters.Add(
                    $"    [property: {secretAttribute}{attribute}] " +
                    $"{GetConstructorParameterType(parameter)} {parameter.PropertyName}");
                existingNames.Add(parameter.PropertyName);
            }

            sb.AppendLine($"public record {command.ClassName}(");
            sb.AppendLine(string.Join($",{Environment.NewLine}", parameters));
            sb.AppendLine($") : {GetBaseTypes(command)}");
        }
        else
        {
            sb.AppendLine($"public record {command.ClassName} : {GetBaseTypes(command)}");
        }

        return existingNames;
    }

    private static string GetBaseTypes(CliCommandDefinition command) =>
        RequiresCommandValidation(command)
            ? $"{command.ParentClassName}, IValidatableObject"
            : command.ParentClassName;

    private static bool RequiresCommandValidation(CliCommandDefinition command) =>
        command.RequiredAlternativeGroups.Count > 0
        || command.Options.Any(static option => option.RejectBlankCollectionValues)
        || SupportsAlternateInputModes(command, CliPositionalArgument.MergeDuplicates(command.PositionalArguments));

    private static bool SupportsAlternateInputModes(
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments) =>
        command.RequiredOptions.Count > 0
        && positionalArguments.All(static positional => !positional.IsRequired)
        && (HasOption(command, "--cli-input-json")
            || HasOption(command, "--generate-cli-skeleton"));

    private static bool HasOption(CliCommandDefinition command, string switchName) =>
        command.Options.Any(option =>
            option.SwitchName.Equals(switchName, StringComparison.OrdinalIgnoreCase));

    private static void GenerateRequiredConstructor(
        StringBuilder sb,
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        bool includePrivateParameterlessConstructor)
    {
        var constructorParameters = GeneratorUtils.GetRequiredConstructorParameters(
            command,
            positionalArguments);
        var parameterDeclarations = constructorParameters.Select(parameter =>
            $"        {GetConstructorParameterType(parameter)} {parameter.PropertyName}");

        if (includePrivateParameterlessConstructor)
        {
            // Record copies retain the factory invariant when public input selectors change.
            sb.AppendLine("    private readonly bool _requiresAlternateInput;");
            sb.AppendLine();
        }

        GeneratorUtils.GenerateConstructorXmlDocumentation(sb, command, constructorParameters, indent: "    ");
        sb.AppendLine($"    public {command.ClassName}(");
        sb.AppendLine(string.Join($",{Environment.NewLine}", parameterDeclarations));
        sb.AppendLine("    )");
        sb.AppendLine("    {");
        foreach (var parameter in constructorParameters)
        {
            if (parameter.Option is { IsFlag: true, NegatedSwitchName: null })
            {
                sb.AppendLine($"        if (!{parameter.PropertyName})");
                sb.AppendLine("        {");
                sb.AppendLine("            throw new global::System.ArgumentException(");
                sb.AppendLine("                \"Required flag must be enabled to emit its switch.\",");
                sb.AppendLine($"                nameof({parameter.PropertyName}));");
                sb.AppendLine("        }");
            }
            else if (IsCollectionParameter(parameter))
            {
                GenerateCollectionSnapshot(sb, parameter);
            }
            else if (RequiresNullGuard(parameter))
            {
                sb.AppendLine($"        global::System.ArgumentNullException.ThrowIfNull({parameter.PropertyName});");
            }

            sb.AppendLine($"        this.{parameter.PropertyName} = {parameter.PropertyName};");
        }

        sb.AppendLine("    }");
        sb.AppendLine();
        if (!includePrivateParameterlessConstructor)
        {
            return;
        }

        sb.AppendLine($"    private {command.ClassName}()");
        sb.AppendLine("    {");
        sb.AppendLine("        _requiresAlternateInput = true;");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void GenerateCollectionSnapshot(
        StringBuilder sb,
        GeneratorUtils.RequiredConstructorParameter parameter)
    {
        var required = RequiresConstructorValue(parameter);
        var snapshot = CliOptionDefinition.GetCollectionSnapshotExpression(
            parameter.CSharpType.TrimEnd('?'), parameter.PropertyName);
        if (!required)
        {
            sb.AppendLine($"        if ({parameter.PropertyName} is not null)");
        }

        sb.AppendLine("        {");
        if (required)
        {
            sb.AppendLine($"            global::System.ArgumentNullException.ThrowIfNull({parameter.PropertyName});");
        }

        sb.AppendLine($"            var materialized = {snapshot};");
        if (required)
        {
            sb.AppendLine("            if (!global::System.Linq.Enumerable.Any(global::System.Linq.Enumerable.Cast<object>(materialized), static value => value is not null))");
            sb.AppendLine("            {");
            sb.AppendLine("                throw new global::System.ArgumentException(");
            sb.AppendLine("                    \"Required collection must contain at least one value.\",");
            sb.AppendLine($"                    nameof({parameter.PropertyName}));");
            sb.AppendLine("            }");
        }

        sb.AppendLine();
        sb.AppendLine($"            {parameter.PropertyName} = materialized;");
        sb.AppendLine("        }");
    }

    private static void GenerateRequiredDeconstruct(
        StringBuilder sb,
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments)
    {
        var constructorParameters = GeneratorUtils.GetRequiredConstructorParameters(
            command,
            positionalArguments);
        var parameters = constructorParameters.Select(parameter =>
            $"out {GetConstructorParameterType(parameter)} {parameter.PropertyName}");
        sb.AppendLine($"    public void Deconstruct({string.Join(", ", parameters)})");
        sb.AppendLine("    {");
        foreach (var parameter in constructorParameters)
        {
            var value = RequiresNullableFlagProperty(parameter.Option)
                ? $"this.{parameter.PropertyName}.GetValueOrDefault()"
                : $"this.{parameter.PropertyName}";
            sb.AppendLine($"        {parameter.PropertyName} = {value};");
        }

        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static bool RequiresConstructorValue(GeneratorUtils.RequiredConstructorParameter parameter) =>
        parameter.PositionalArgument?.IsValidationRequired != false;

    // Optional-value options retain enum metadata while exposing a CliOptionValue wrapper.
    private static bool RequiresNullGuard(GeneratorUtils.RequiredConstructorParameter parameter) =>
        RequiresConstructorValue(parameter)
        && parameter.CSharpType.TrimEnd('?') != parameter.Option?.EnumDefinition?.EnumName
        && CliOptionDefinition.MayBeReferenceType(parameter.CSharpType);

    private static string GetConstructorParameterType(GeneratorUtils.RequiredConstructorParameter parameter) =>
        parameter.CSharpType.TrimEnd('?') + (RequiresConstructorValue(parameter) ? "" : "?");

    private static bool IsCollectionParameter(
        GeneratorUtils.RequiredConstructorParameter parameter) =>
        CliOptionDefinition.IsCollectionType(parameter.CSharpType.TrimEnd('?'),
            parameter.Option?.IsCollection ?? parameter.PositionalArgument?.IsVariadic);

    private static bool RequiresNullableFlagProperty(CliOptionDefinition? option) =>
        option is { IsFlag: true, NegatedSwitchName: not null };

    private static void GenerateAlternateInputFactories(
        StringBuilder sb,
        CliCommandDefinition command)
    {
        if (HasOption(command, "--cli-input-json"))
        {
            sb.AppendLine($"    public static {command.ClassName} FromCliInputJson(string cliInputJson)");
            sb.AppendLine("    {");
            sb.AppendLine("        global::System.ArgumentException.ThrowIfNullOrWhiteSpace(cliInputJson);");
            sb.AppendLine("        return new() { CliInputJson = cliInputJson };");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        if (HasOption(command, "--generate-cli-skeleton"))
        {
            sb.AppendLine($"    public static {command.ClassName} ForCliSkeleton(string generateCliSkeleton = \"input\") =>");
            sb.AppendLine("        generateCliSkeleton is \"input\" or \"yaml-input\"");
            sb.AppendLine("            ? new() { GenerateCliSkeleton = generateCliSkeleton }");
            sb.AppendLine("            : throw new global::System.ArgumentOutOfRangeException(");
            sb.AppendLine("                nameof(generateCliSkeleton),");
            sb.AppendLine("                generateCliSkeleton,");
            sb.AppendLine("                \"Required operation values may only be omitted for input or yaml-input skeletons.\");");
            sb.AppendLine();
        }
    }

    private static void GenerateValidation(
        StringBuilder sb,
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        IReadOnlyList<CliOptionDefinition> emittedOptions)
    {
        var supportsAlternateInputModes = SupportsAlternateInputModes(command, positionalArguments);
        if (!RequiresCommandValidation(command))
        {
            return;
        }

        sb.AppendLine("    /// <inheritdoc />");
        sb.AppendLine("    IEnumerable<ValidationResult> IValidatableObject.Validate(ValidationContext validationContext)");
        sb.AppendLine("    {");
        foreach (var option in emittedOptions
                     .Where(static option => option.RejectBlankCollectionValues))
        {
            // Use the ordinary non-generic view explicitly; Cast<object> can select
            // a covariant renderer view on collections exposing multiple views.
            sb.AppendLine($$"""
                    if ({{option.PropertyName}} is not null)
                    {
                        foreach (var item in (global::System.Collections.IEnumerable){{option.PropertyName}})
                        {
                            if (item is not null and not string)
                            {
                                yield return new ValidationResult("{{option.PropertyName}} cannot contain non-string values.", [nameof({{option.PropertyName}})]);
                                break;
                            }

                            if (string.IsNullOrWhiteSpace((string?)item))
                            {
                                yield return new ValidationResult("{{option.PropertyName}} cannot contain null, empty, or whitespace values.", [nameof({{option.PropertyName}})]);
                                break;
                            }
                        }
                    }
                """);
            sb.AppendLine();
        }

        if (supportsAlternateInputModes)
        {
            List<string> alternateInputs = [];
            if (HasOption(command, "--cli-input-json"))
            {
                alternateInputs.Add("!string.IsNullOrWhiteSpace(CliInputJson)");
            }

            if (HasOption(command, "--generate-cli-skeleton"))
            {
                alternateInputs.Add("GenerateCliSkeleton is \"input\" or \"yaml-input\"");
            }

            var alternateInputSelected = string.Join(" || ", alternateInputs);
            sb.AppendLine($"        if (_requiresAlternateInput && !({alternateInputSelected}))");
            sb.AppendLine("        {");
            sb.AppendLine("            yield return new ValidationResult(\"An alternate input must remain selected for an instance created without required operation values.\");");
            sb.AppendLine("            yield break;");
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine($"        if ({alternateInputSelected})");
            sb.AppendLine("        {");
            sb.AppendLine("            yield break;");
            sb.AppendLine("        }");
            sb.AppendLine();
        }

        foreach (var group in command.RequiredAlternativeGroups)
        {
            GenerateGroupValidation(sb, command, positionalArguments, group, group.IsRequired, activation: null);
        }

        sb.AppendLine("        yield break;");
        sb.AppendLine("    }");
        sb.AppendLine();
    }

    private static void GenerateManualUsageCheck(
        StringBuilder sb, CliCommandDefinition command, CliToolDefinition tool, CliRequiredAlternativeGroup group)
    {
        var targetSwitches = group.Members.Select(static member => member.OptionSwitch).ToHashSet(StringComparer.Ordinal);
        var switches = command.Options.Concat(tool.GetGlobalOptions())
            .SelectMany(option => option.GetSwitchNames().Select(name => (Name: name, Option: option)))
            .DistinctBy(static entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        var targetOptions = switches.Where(entry => targetSwitches.Contains(entry.Option.SwitchName))
            .Select(static entry => GeneratorUtils.FormatStringLiteral(entry.Name));
        var otherValueOptions = switches.Where(entry => !targetSwitches.Contains(entry.Option.SwitchName)
                && !entry.Option.IsFlag && entry.Option.ValueArity == CliOptionValueArity.Required)
            .Select(static entry => GeneratorUtils.FormatStringLiteral(entry.Name));
        var shortFlags = switches.Where(static entry => entry.Name.Length == 2 && entry.Name[0] == '-'
                && (entry.Option.IsFlag || entry.Option.ValueArity == CliOptionValueArity.Optional))
            .Select(static entry => GeneratorUtils.FormatStringLiteral(entry.Name));
        var targetPattern = string.Join(" or ", targetOptions.DefaultIfEmpty("null"));
        var valuePattern = string.Join(" or ", otherValueOptions.DefaultIfEmpty("null"));
        var shortFlagPattern = string.Join(" or ", shortFlags.DefaultIfEmpty("null"));

        sb.AppendLine($$"""
                private bool HasManualUsageInput()
                {
                    // Recognize target tokens without trying to validate the full CLI syntax.
                    var optionsEnded = false;
                    using var tokens = GetManualUsageTokens().GetEnumerator();
                    while (tokens.MoveNext())
                    {
                        var argument = tokens.Current;
                        if (argument == "--")
                        {
                            optionsEnded = true;
                            continue;
                        }

                        if (string.IsNullOrWhiteSpace(argument))
                        {
                            continue;
                        }

                        if (optionsEnded || argument[0] != '-')
                        {
                            return true;
                        }

                        // A short flag can precede another switch in the same token.
                        var isShortSwitch = argument.Length >= 2 && argument[1] != '-';
                        var valueSeparator = argument.IndexOf('=');
                        var valueStart = isShortSwitch ? 2
                            : valueSeparator >= 0 ? valueSeparator : argument.Length;
                        var switchName = argument[..valueStart];
                        while (isShortSwitch && valueStart < argument.Length && argument[valueStart] != '='
                            && switchName is ({{shortFlagPattern}}))
                        {
                            switchName = "-" + argument[valueStart];
                            valueStart++;
                        }

                        if (switchName is {{targetPattern}})
                        {
                            var value = valueStart == argument.Length
                                ? (tokens.MoveNext() ? tokens.Current : null)
                                : argument[(argument[valueStart] == '=' ? valueStart + 1 : valueStart)..];
                            if (!string.IsNullOrWhiteSpace(value) && value != "--")
                            {
                                return true;
                            }
                        }
                        else if (valueStart == argument.Length && switchName is {{valuePattern}})
                        {
                            _ = tokens.MoveNext();
                        }
                    }

                    return false;
                }

                private IEnumerable<string> GetManualUsageTokens()
                {
                    if (AdditionalArguments is null)
                    {
                        return Arguments ?? [];
                    }

                    var additional = AdditionalArguments
                        .Where(static argument => argument is { IsGlobalOption: false })
                        .OrderBy(static argument => argument.Phase == CommandLinePhase.Terminal)
                        .ThenBy(static argument => argument.Phase)
                        .ToList();

                    // An explicit manual terminator moves Arguments ahead of late operands.
                    var manualIndex = additional.FindIndex(argument =>
                        argument.Phase == CommandLinePhase.Terminal
                        || (ArgumentsContainOptionTerminator && argument.Phase == CommandLinePhase.LateOperand));
                    if (manualIndex < 0)
                    {
                        manualIndex = additional.Count;
                    }

                    return additional.Take(manualIndex).Select(static argument => argument.Value)
                        .Concat(Arguments ?? [])
                        .Concat(additional.Skip(manualIndex).Select(static argument => argument.Value));
                }
            """);
        sb.AppendLine();
    }

    private static void GenerateGroupValidation(
        StringBuilder sb,
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        CliRequiredAlternativeGroup group,
        bool required,
        string? activation)
    {
        var propertyNames = group.PropertyNames.Distinct(StringComparer.Ordinal).ToArray();
        if (propertyNames.Length == 0)
        {
            throw new InvalidOperationException($"Required alternative group for {command.FullCommand} has no properties.");
        }

        string Presence(string propertyName) => GetPresenceExpression(command, positionalArguments, propertyName);
        (required, activation) = ResolveConditionalActivation(group, required, activation, Presence);

        if (group.IsUsageFormChoice)
        {
            // Usage forms describe sufficient combinations. A complete form remains valid
            // when unrelated options also supply part of another form.
            if (required)
            {
                var completeUsage = GetCompleteUsageExpression(group, Presence);
                var missingUsage = $"!{completeUsage}";
                if (group.AllowManualArguments)
                {
                    missingUsage += " && !HasManualUsageInput()";
                }

                WriteValidationFailure(sb, missingUsage, activation,
                    "At least one complete usage alternative must be specified.", propertyNames);
            }

            return;
        }

        string GroupPresence(Func<string, string> getPresence) =>
            $"({string.Join(" || ", propertyNames.Select(getPresence))})";

        var presence = GroupPresence(Presence);
        string RenderedPresence(string propertyName) =>
            GetPresenceExpression(command, positionalArguments, propertyName, includeBlankValues: true);
        var renderedPresence = GroupPresence(RenderedPresence);
        GenerateGroupPresenceValidation(sb, group, required, activation, propertyNames, presence, Presence, RenderedPresence);

        // Rendered blank operands activate a branch, but cannot satisfy its required members.
        var activeGroup = activation is null ? renderedPresence : $"{activation} && {renderedPresence}";
        GenerateRequiredGroupMemberValidation(sb, group, propertyNames, activeGroup, Presence);
        if (!group.IsChoice)
        {
            foreach (var member in group.Members.Where(static member => !member.IsRequired && member.ValuePattern is not null))
            {
                WriteValidationFailure(sb, $"{RenderedPresence(member.PropertyName)} && !{GetCompleteUsageMemberExpression(member, Presence)}",
                    activation, $"{member.PropertyName} must have a valid value when supplied.", [member.PropertyName]);
            }
        }

        foreach (var nested in group.Groups)
        {
            // A choice activates only the selected branches. A bundle can require
            // one of its nested groups whenever any part of the bundle is supplied.
            GenerateGroupValidation(sb, command, positionalArguments, nested,
                required: !group.IsChoice && nested.IsRequired, activeGroup);
        }
    }

    private static void GenerateRequiredGroupMemberValidation(
        StringBuilder sb,
        CliRequiredAlternativeGroup group,
        string[] propertyNames,
        string activation,
        Func<string, string> presence)
    {
        if (group.IsChoice || propertyNames.Length <= 1)
        {
            return;
        }

        foreach (var member in group.Members.Where(member => member.IsRequired))
        {
            WriteValidationFailure(sb, $"!({presence(member.PropertyName)})", activation,
                $"{member.PropertyName} must be specified when other arguments in this group are specified.",
                [member.PropertyName]);
        }
    }

    private static (bool Required, string? Activation) ResolveConditionalActivation(CliRequiredAlternativeGroup group,
        bool required, string? activation, Func<string, string> presence)
    {
        if (group.RequiredWhen is not { } trigger)
        {
            return (required, activation);
        }

        var triggerPresence = trigger.RequiredFlagValue is { } flagValue
            ? $"{trigger.PropertyName} == {(flagValue ? "true" : "false")}"
            : presence(trigger.PropertyName);
        return (true, activation is null ? triggerPresence : $"({activation}) && ({triggerPresence})");
    }

    private static string GetCompleteUsageExpression(CliRequiredAlternativeGroup group, Func<string, string> presence)
    {
        var expressions = group.Members.Select(member => GetCompleteUsageMemberExpression(member, presence))
            .Concat(group.Groups.Select(nested => GetCompleteUsageExpression(nested, presence)));
        return $"({string.Join(group.IsChoice ? " || " : " && ", expressions)})";
    }

    private static string GetCompleteUsageMemberExpression(CliRequiredAlternativeMember member, Func<string, string> presence)
    {
        if (member.RequiredFlagValue is { } flagValue)
        {
            return $"{member.PropertyName} == {(flagValue ? "true" : "false")}";
        }

        if (member.ValuePattern is { } pattern)
        {
            return $"({presence(member.PropertyName)} && global::System.Text.RegularExpressions.Regex.IsMatch({member.PropertyName}!, {GeneratorUtils.FormatStringLiteral(pattern)}, global::System.Text.RegularExpressions.RegexOptions.CultureInvariant, global::System.TimeSpan.FromSeconds(1)))";
        }

        return presence(member.PropertyName);
    }

    private static void GenerateGroupPresenceValidation(
        StringBuilder sb,
        CliRequiredAlternativeGroup group,
        bool required,
        string? activation,
        string[] propertyNames,
        string presence,
        Func<string, string> getPresence,
        Func<string, string> getRenderedPresence)
    {
        if (group.IsChoice && group.IsMutuallyExclusive)
        {
            var branches = group.Members.Select(member => member.PropertyName).Distinct(StringComparer.Ordinal)
                .Select(getRenderedPresence).Concat(group.Groups.Select(nested =>
                    $"({string.Join(" || ", nested.PropertyNames.Distinct(StringComparer.Ordinal).Select(getRenderedPresence))})"));
            var count = string.Join(" + ", branches.Select(expression => $"({expression} ? 1 : 0)"));
            var branchNames = group.Members.Select(member => member.PropertyName).Distinct(StringComparer.Ordinal)
                .Concat(group.Groups.Select(nested =>
                    $"({FormatChoice([.. nested.PropertyNames.Distinct(StringComparer.Ordinal)])})")).ToArray();
            var cardinality = required ? "Exactly one" : "At most one";
            var invalid = required ? $"{count} != 1" : $"{count} > 1";
            WriteValidationFailure(sb, invalid, activation,
                $"{cardinality} of {FormatChoice(branchNames)} {(required ? "must" : "may")} be specified.", propertyNames);

            // A single rendered branch can contain only blank values. Report its invalid value
            // after checking cardinality so a blank choice still conflicts with another choice.
            foreach (var propertyName in propertyNames)
            {
                var rendered = getRenderedPresence(propertyName);
                if (!string.Equals(rendered, getPresence(propertyName), StringComparison.Ordinal))
                {
                    WriteValidationFailure(sb, $"{rendered} && !{presence}", activation,
                        $"{propertyName} must not be blank.", [propertyName], otherwise: true);
                }
            }
        }
        else if (required)
        {
            WriteValidationFailure(sb, $"!{presence}", activation,
                $"At least one of {FormatChoice(propertyNames)} must be specified.", propertyNames);
        }
    }

    private static void WriteValidationFailure(
        StringBuilder sb, string invalidExpression, string? activation, string message, string[] propertyNames, bool otherwise = false)
    {
        var condition = activation is null ? invalidExpression : $"{activation} && ({invalidExpression})";
        var memberNames = string.Join(", ", propertyNames.Select(propertyName => $"nameof({propertyName})"));
        sb.AppendLine($"        {(otherwise ? "else if" : "if")} ({condition})");
        sb.AppendLine("        {");
        sb.AppendLine($"            yield return new ValidationResult({GeneratorUtils.FormatStringLiteral(message)}, [{memberNames}]);");
        sb.AppendLine("        }");
    }

    private static string GetPresenceExpression(
        CliCommandDefinition command,
        IReadOnlyList<CliPositionalArgument> positionalArguments,
        string propertyName,
        bool includeBlankValues = false)
    {
        var option = command.Options.FirstOrDefault(candidate => candidate.PropertyName == propertyName);
        var positional = positionalArguments.FirstOrDefault(candidate => candidate.PropertyName == propertyName);
        var csharpType = option?.PropertyType
                         ?? positional?.PropertyType
                         ?? throw new InvalidOperationException(
                             $"Required alternative property {propertyName} was not generated for {command.FullCommand}.");

        if (option is { IsFlag: true, NegatedSwitchName: null })
        {
            return $"{propertyName} == true";
        }

        if (csharpType.TrimEnd('?').Equals("string", StringComparison.Ordinal))
        {
            if (includeBlankValues || option?.AllowsBlankValue == true)
            {
                return $"{propertyName} is not null";
            }

            var nonBlank = $"!string.IsNullOrWhiteSpace({propertyName})";
            return option?.AllowsEmptyValue == true
                ? $"({propertyName} == string.Empty || {nonBlank})"
                : nonBlank;
        }

        if (!CliOptionDefinition.IsCollectionType(csharpType, option?.IsCollection ?? positional?.IsVariadic))
        {
            // Required constructors can unwrap nullable value types; boxing keeps presence checks valid.
            return $"(object?){propertyName} is not null";
        }

        return GetCollectionPresenceExpression(propertyName, option);
    }

    private static string GetCollectionPresenceExpression(string propertyName, CliOptionDefinition? option)
    {
        if (option?.ValueArity == CliOptionValueArity.Optional)
        {
            if (option.UsesValueGroups)
            {
                return GetTypedCollectionPresenceExpression(propertyName, "CliValueGroup", "false");
            }

            return GetTypedCollectionPresenceExpression(propertyName, "CliOptionValue", "false");
        }

        var ordinaryPresence = $"({propertyName} is not null && {GetNonNullCollectionPresenceExpression($"global::System.Linq.Enumerable.Cast<object>((global::System.Collections.IEnumerable)(object){propertyName})")})";
        var collectionPresence = GetTypedCollectionPresenceExpression(propertyName, "KeyValue", ordinaryPresence);
        // Character sequences use scalar rendering; validation must not consume them.
        var presence = $"((object?){propertyName} is global::System.Collections.Generic.IEnumerable<char>"
               + $" ? (object?){propertyName} is not string || !string.IsNullOrWhiteSpace({propertyName}?.ToString())"
               + $" : {collectionPresence})";
        if (option is null || option.CollectionSeparator is not null)
        {
            return presence;
        }

        // Option rendering selects the pair interface before the ordinary collection
        // view. Mutations visible only through the object view do not emit pair values.
        return GetTypedCollectionPresenceExpression(propertyName, "CliValuePair", presence);
    }

    private static string GetTypedCollectionPresenceExpression(string propertyName, string elementName, string fallback)
    {
        var enumerableType = $"global::System.Collections.Generic.IEnumerable<{elementName}>";
        return $"((object?){propertyName} is {enumerableType} ? {GetNonNullCollectionPresenceExpression($"({enumerableType})(object){propertyName}")} : {fallback})";
    }

    // A predicate matches rendering's null filtering and avoids unrelated collection Count shortcuts.
    private static string GetNonNullCollectionPresenceExpression(string values) =>
        $"global::System.Linq.Enumerable.Any({values}, static item => item is not null)";

    private static string FormatChoice(string[] propertyNames) =>
        propertyNames.Length switch
        {
            0 => "a required value",
            1 => propertyNames[0],
            2 => $"{propertyNames[0]} or {propertyNames[1]}",
            _ => $"{string.Join(", ", propertyNames.Take(propertyNames.Length - 1))}, or {propertyNames[^1]}",
        };

    private static void GenerateProperty(
        StringBuilder sb,
        CliOptionDefinition option,
        bool requiredPropertiesAreNonNullable,
        bool participatesInAlternative)
    {
        // XML documentation
        GeneratorUtils.GenerateXmlDocumentation(sb, option.Description);

        // Validation attributes
        if (option.ValidationConstraints is not null)
        {
            GeneratorUtils.GenerateValidationAttributes(
                sb,
                option.ValidationConstraints,
                useCliOptionValueAttributes: option.ValueArity == CliOptionValueArity.Optional);
        }

        // Secret attribute for sensitive values
        if (option.IsSecret)
        {
            sb.AppendLine($"    [{GeneratorUtils.GenerateSecretAttribute(option)}]");
        }

        // Command attribute
        var attribute = GeneratorUtils.GenerateCliAttributeString(option);
        sb.AppendLine($"    [{attribute}]");

        // Property
        var propertyType = option.IsRequired && requiredPropertiesAreNonNullable && !RequiresNullableFlagProperty(option)
            ? option.PropertyType.TrimEnd('?')
            : option.PropertyType;
        GeneratePropertyDeclaration(sb, propertyType, option.PropertyName, option.IsRequired, participatesInAlternative, option.IsCollection, option);
    }

    private static void GeneratePositionalArgument(
        StringBuilder sb,
        CliPositionalArgument positional,
        bool requiredPropertiesAreNonNullable,
        bool participatesInAlternative)
    {
        GeneratorUtils.GenerateXmlDocumentation(sb, positional.Description);

        if (positional.IsSecret)
        {
            sb.AppendLine("    [SecretValue]");
        }

        var attrString = GetPositionalAttributeString(positional);
        sb.AppendLine($"    [{attrString}]");
        var propertyType = positional.PropertyType;
        if (positional.IsValidationRequired == false)
        {
            propertyType = propertyType.TrimEnd('?') + "?";
        }
        else if (positional.IsRequired && requiredPropertiesAreNonNullable)
        {
            propertyType = propertyType.TrimEnd('?');
        }

        GeneratePropertyDeclaration(sb, propertyType, positional.PropertyName, positional.IsRequired, participatesInAlternative, positional.IsVariadic);
    }

    private static void GeneratePropertyDeclaration(
        StringBuilder sb, string propertyType, string propertyName, bool isRequired, bool participatesInAlternative, bool? collectionOverride = null,
        CliOptionDefinition? option = null)
    {
        var modifier = GetPropertyModifier(propertyName, option);
        var declaration = $"    public {modifier}{propertyType} {propertyName}";
        // Nullable reference annotations do not require separate storage. Nullable value
        // types do: forwarding a required int to int? would change its runtime contract.
        var narrowsGlobalReference = option?.GlobalOptionPropertyType == propertyType + "?"
            && CliOptionDefinition.IsKnownReferenceType(propertyType);
        var forwardsToGlobal = option?.GlobalOptionPropertyType == propertyType || narrowsGlobalReference;
        var globalGetter = $"base.{propertyName}{(narrowsGlobalReference ? "!" : "")}";
        // Constructors materialize required collections, but forwarding properties can
        // receive later base assignments. Retain those values for validation and rendering.
        if ((!isRequired || forwardsToGlobal) && (participatesInAlternative || option?.RejectBlankCollectionValues == true)
            && (!forwardsToGlobal || option?.RejectBlankCollectionValues == true)
            && CliOptionDefinition.IsCollectionType(propertyType, collectionOverride))
        {
            GenerateCollectionSnapshotProperty(sb, declaration, propertyType, propertyName, isRequired, option, forwardsToGlobal, globalGetter);
            return;
        }

        if (forwardsToGlobal)
        {
            // Keep command-specific metadata separate while base-typed callers use the same value.
            sb.AppendLine(declaration);
            sb.AppendLine("    {");
            sb.AppendLine($"        get => {globalGetter};");
            sb.AppendLine($"        {GetPropertyAccessor(isRequired)} => base.{propertyName} = value;");
            sb.AppendLine("    }");
            return;
        }

        sb.AppendLine($"{declaration} {{ get; {GetPropertyAccessor(isRequired)}; }}");
    }

    private static void GenerateCollectionSnapshotProperty(
        StringBuilder sb, string declaration, string propertyType, string propertyName, bool isRequired, CliOptionDefinition? option, bool forwardsToGlobal, string globalGetter)
    {
        var valueArity = option?.ValueArity ?? CliOptionValueArity.Required;
        var preserveValuePairs = option is not null && option.CollectionSeparator is null;
        var snapshotDeclaredValues = option?.RejectBlankCollectionValues == true;
        var typedSnapshotPrefix = $"__{propertyName}Snapshot";
        var snapshot = CliOptionDefinition.GetCollectionSnapshotExpression(
            propertyType, "values", retainUnsupportedCollections: true, typedSnapshotPrefix, preserveValuePairs, valueArity, snapshotDeclaredValues);
        if (option is { CollectionSeparator: not null, ValueArity: not CliOptionValueArity.Optional }
            && option.ValueSeparator != " ")
        {
            // The renderer checks pair format before joining the selected values.
            // Keep invalid pair inputs recognizable so snapshotting cannot hide that error.
            snapshot = $"(object)values is global::System.Collections.Generic.IEnumerable<CliValuePair> ? values : ({snapshot})";
        }

        var storage = forwardsToGlobal ? $"base.{propertyName}" : "field";
        sb.AppendLine(declaration);
        sb.AppendLine("    {");
        sb.AppendLine(forwardsToGlobal ? $"        get => {globalGetter};" : "        get;");
        sb.AppendLine(forwardsToGlobal
            ? $"        {GetPropertyAccessor(isRequired)} => {storage} = value;"
            : $"        set => {storage} = value is {{ }} values ? {snapshot} : default;");
        sb.AppendLine("    }");
        if (forwardsToGlobal)
        {
            // Keep a separate metadata slot while intercepting assignments through the base setter.
            sb.AppendLine();
            sb.AppendLine("    /// <inheritdoc />");
            var globalPropertyType = option!.GlobalOptionPropertyType;
            sb.AppendLine($"    protected override {globalPropertyType} {GetGlobalCollectionSnapshotMethodName(propertyName)}({globalPropertyType} value) =>");
            sb.AppendLine($"        value is {{ }} values ? {snapshot} : default;");
        }

        if (valueArity != CliOptionValueArity.Optional)
        {
            GenerateTypedSnapshotAdapters(sb, propertyType, typedSnapshotPrefix, preserveValuePairs,
                snapshotDeclaredValues);
        }
    }

    private static void GenerateTypedSnapshotAdapters(
        StringBuilder sb, string propertyType, string typePrefix, bool preserveValuePairs, bool snapshotDeclaredValues)
    {
        var collectionType = CliOptionDefinition.GetTypedSnapshotCollectionType(propertyType, snapshotDeclaredValues);
        if (snapshotDeclaredValues)
        {
            var characterCollectionType = CliOptionDefinition.GetCharacterSnapshotCollectionType(propertyType);
            if (characterCollectionType is not null)
            {
                GenerateSnapshotAdapterForCollection(sb, propertyType, typePrefix, "Characters", characterCollectionType, snapshotDeclaredValues: true);
            }
        }

        if (collectionType is null or "HashSet")
        {
            return;
        }

        if (collectionType == "IReadOnlySet" && snapshotDeclaredValues)
        {
            GenerateReadOnlySetSnapshotMethod(sb, propertyType, typePrefix);
            GenerateReadOnlySetSnapshotAdapter(sb, propertyType, typePrefix);
        }

        foreach (var elementName in new[] { "KeyValue", "CliValuePair" })
        {
            if ((elementName == "CliValuePair" && !preserveValuePairs)
                || CliOptionDefinition.IsSnapshotElementType(propertyType, elementName))
            {
                continue;
            }

            GenerateSnapshotAdapterForCollection(sb, propertyType, typePrefix, elementName, collectionType, snapshotDeclaredValues);
        }
    }

    private static void GenerateSnapshotAdapterForCollection(
        StringBuilder sb, string propertyType, string typePrefix, string elementName, string collectionType, bool snapshotDeclaredValues)
    {
        switch (collectionType)
        {
            case "List":
                GenerateTypedSnapshotAdapter(sb, typePrefix, elementName);
                break;
            case "ListWithDeclaredValues":
                GenerateMutableDeclaredSnapshotAdapter(sb, propertyType, typePrefix, elementName);
                break;
            default:
                GenerateReadOnlyTypedSnapshotAdapter(sb, propertyType, typePrefix, elementName, collectionType, snapshotDeclaredValues);
                break;
        }
    }

    private static void GenerateReadOnlyTypedSnapshotAdapter(
        StringBuilder sb, string propertyType, string typePrefix, string elementName, string collectionType, bool snapshotDeclaredValues)
    {
        var elementType = GetSnapshotRendererElementType(elementName);
        var declaredElement = CliOptionDefinition.GetSnapshotElementTypeName(propertyType);
        var sourceType = propertyType.TrimEnd('?');
        var retainedSource = snapshotDeclaredValues ? "_source" : "source";
        var enumerableSource = snapshotDeclaredValues
            ? $"((global::System.Collections.Generic.IEnumerable<{declaredElement}>)_source)"
            : "source";
        sb.AppendLine();
        sb.AppendLine($$"""
                private sealed class {{typePrefix}}{{elementName}}(
                    {{sourceType}} source,
                    global::System.Collections.Generic.IEnumerable<{{elementType}}> values)
                    : {{sourceType}}, global::System.Collections.Generic.IEnumerable<{{elementType}}>
                {
                    private readonly {{elementType}}[] _values = global::System.Linq.Enumerable.ToArray(values);
            """);
        if (snapshotDeclaredValues)
        {
            // Validation reads the declared view, independently of the renderer view.
            sb.AppendLine(collectionType == "IReadOnlySet"
                ? $"        private readonly {sourceType} _source = {typePrefix}Set(source);"
                : $"        private readonly {declaredElement}[] _source = global::System.Linq.Enumerable.ToArray(global::System.Linq.Enumerable.Cast<{declaredElement}>((global::System.Collections.IEnumerable)source));");
        }

        GenerateCharacterScalarSnapshot(sb, elementName);

        if (collectionType != "NonGenericIEnumerable")
        {
            sb.AppendLine($$"""

                        global::System.Collections.Generic.IEnumerator<{{declaredElement}}>
                            global::System.Collections.Generic.IEnumerable<{{declaredElement}}>.GetEnumerator() => {{enumerableSource}}.GetEnumerator();
                """);
        }

        sb.AppendLine($$"""

                    global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator() =>
                        ((global::System.Collections.IEnumerable){{retainedSource}}).GetEnumerator();

                    global::System.Collections.Generic.IEnumerator<{{elementType}}>
                        global::System.Collections.Generic.IEnumerable<{{elementType}}>.GetEnumerator() =>
                            ((global::System.Collections.Generic.IEnumerable<{{elementType}}>)_values).GetEnumerator();
            """);
        if (collectionType is "IReadOnlyCollection" or "IReadOnlyList" or "IReadOnlySet")
        {
            sb.AppendLine();
            var count = snapshotDeclaredValues
                ? collectionType switch { "IReadOnlySet" => "_source.Count", _ => "_source.Length" }
                : "source.Count";
            sb.AppendLine($"        public int Count => {count};");
        }

        if (collectionType == "IReadOnlyList")
        {
            sb.AppendLine();
            sb.AppendLine($"        public {declaredElement} this[int index] => {retainedSource}[index];");
        }

        if (collectionType == "IReadOnlySet")
        {
            GenerateDelegatedSetOperations(sb, declaredElement, retainedSource);
        }

        sb.AppendLine("    }");
    }

    private static void GenerateReadOnlySetSnapshotAdapter(StringBuilder sb, string propertyType, string typePrefix)
    {
        var declaredElement = CliOptionDefinition.GetSnapshotElementTypeName(propertyType);
        var sourceType = propertyType.TrimEnd('?');
        sb.AppendLine();
        sb.AppendLine($$"""
                private sealed class {{typePrefix}}DeclaredValues({{sourceType}} source) : {{sourceType}}
                {
                    private readonly {{sourceType}} _values = {{typePrefix}}Set(source);

                    public int Count => _values.Count;

                    public global::System.Collections.Generic.IEnumerator<{{declaredElement}}> GetEnumerator() =>
                        ((global::System.Collections.Generic.IEnumerable<{{declaredElement}}>)_values).GetEnumerator();

                    global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator() =>
                        ((global::System.Collections.IEnumerable)_values).GetEnumerator();
            """);
        GenerateDelegatedSetOperations(sb, declaredElement, "_values");
        sb.AppendLine("    }");
    }

    private static void GenerateReadOnlySetSnapshotMethod(StringBuilder sb, string propertyType, string typePrefix)
    {
        var declaredElement = CliOptionDefinition.GetSnapshotElementTypeName(propertyType);
        var sourceType = propertyType.TrimEnd('?');
        sb.AppendLine();
        // IReadOnlySet does not expose equality semantics. Clone known mutable sets with their
        // comparer; retain opaque sets consistently rather than mix live membership with copied values.
        sb.AppendLine($$"""
                private static {{sourceType}} {{typePrefix}}Set({{sourceType}} source) => source switch
                {
                    global::System.Collections.Generic.HashSet<{{declaredElement}}> set =>
                        new global::System.Collections.Generic.HashSet<{{declaredElement}}>(
                            global::System.Linq.Enumerable.Select(source, static item => item), set.Comparer),
                    global::System.Collections.Generic.SortedSet<{{declaredElement}}> set =>
                        new global::System.Collections.Generic.SortedSet<{{declaredElement}}>(
                            global::System.Linq.Enumerable.Select(source, static item => item), set.Comparer),
                    _ => source,
                };
            """);
    }

    private static void GenerateDelegatedSetOperations(StringBuilder sb, string declaredElement, string retainedSource)
    {
        sb.AppendLine();
        sb.AppendLine($"        public bool Contains({declaredElement} item) => {retainedSource}.Contains(item);");
        foreach (var method in new[] { "IsProperSubsetOf", "IsProperSupersetOf", "IsSubsetOf", "IsSupersetOf", "Overlaps", "SetEquals" })
        {
            sb.AppendLine();
            sb.AppendLine($"        public bool {method}(global::System.Collections.Generic.IEnumerable<{declaredElement}> other) => {retainedSource}.{method}(other);");
        }
    }

    private static void GenerateMutableDeclaredSnapshotAdapter(StringBuilder sb, string propertyType, string typePrefix, string elementName)
    {
        var elementType = GetSnapshotRendererElementType(elementName);
        var declaredElement = CliOptionDefinition.GetSnapshotElementTypeName(propertyType);
        sb.AppendLine();
        // Keep mutable ordinary values separate from the reusable renderer view.
        sb.AppendLine($$"""
                private sealed class {{typePrefix}}{{elementName}}(
                    global::System.Collections.IEnumerable source,
                    global::System.Collections.Generic.IEnumerable<{{elementType}}> values)
                    : global::System.Collections.Generic.List<{{declaredElement}}>(EnumerateSource(source)),
                        global::System.Collections.Generic.IEnumerable<{{declaredElement}}>,
                        global::System.Collections.Generic.IEnumerable<{{elementType}}>
                {
                    private readonly {{elementType}}[] _values = global::System.Linq.Enumerable.ToArray(values);

                    private static global::System.Collections.Generic.IEnumerable<{{declaredElement}}> EnumerateSource(global::System.Collections.IEnumerable source)
                    {
                        foreach (var item in source)
                        {
                            yield return ({{declaredElement}})item;
                        }
                    }

                    global::System.Collections.IEnumerator global::System.Collections.IEnumerable.GetEnumerator() => base.GetEnumerator();

                    global::System.Collections.Generic.IEnumerator<{{declaredElement}}>
                        global::System.Collections.Generic.IEnumerable<{{declaredElement}}>.GetEnumerator() => base.GetEnumerator();

                    global::System.Collections.Generic.IEnumerator<{{elementType}}>
                        global::System.Collections.Generic.IEnumerable<{{elementType}}>.GetEnumerator() =>
                            ((global::System.Collections.Generic.IEnumerable<{{elementType}}>)_values).GetEnumerator();
            """);
        GenerateCharacterScalarSnapshot(sb, elementName);
        sb.AppendLine("    }");
    }

    private static string GetSnapshotRendererElementType(string elementName) =>
        elementName == "Characters" ? "char" : elementName;

    private static void GenerateCharacterScalarSnapshot(StringBuilder sb, string elementName)
    {
        if (elementName != "Characters")
        {
            return;
        }

        // The renderer recognizes IEnumerable<char> but obtains its scalar value through ToString.
        sb.AppendLine();
        sb.AppendLine("        private readonly string? _scalarValue = source.ToString();");
        sb.AppendLine();
        sb.AppendLine("        public override string? ToString() => _scalarValue;");
    }

    private static void GenerateTypedSnapshotAdapter(StringBuilder sb, string typePrefix, string elementName)
    {
        var elementType = elementName;
        sb.AppendLine();
        sb.AppendLine($$"""
                private sealed class {{typePrefix}}{{elementName}}(global::System.Collections.Generic.IEnumerable<{{elementType}}> values)
                    : global::System.Collections.Generic.List<object>(global::System.Linq.Enumerable.Select(values, static pair => (object)pair)),
                        global::System.Collections.Generic.IEnumerable<{{elementType}}>
                {
                    global::System.Collections.Generic.IEnumerator<{{elementType}}>
                        global::System.Collections.Generic.IEnumerable<{{elementType}}>.GetEnumerator()
                    {
                        foreach (var value in this)
                        {
                            if (value is {{elementType}} pair)
                            {
                                yield return pair;
                            }
                        }
                    }
                }
            """);
    }

    private static string GetPropertyAccessor(bool isRequired) =>
        isRequired ? "private init" : "set";

    internal static string GetGlobalCollectionSnapshotMethodName(string propertyName) => $"__{propertyName}SnapshotValue";

    // A new slot keeps command metadata independent of the inherited command attribute.
    private static string GetPropertyModifier(string propertyName, CliOptionDefinition? option) =>
        option?.ShadowsGlobalOption == true ? "new " : GetNewModifier(propertyName);

    private static string GetNewModifier(string propertyName) =>
        InheritedPropertyCollisionResolver.IsInheritedPropertyName(propertyName) ? "new " : "";

    private static string GetPositionalAttributeString(CliPositionalArgument positional)
    {
        var parts = new List<string>
        {
            positional.PositionIndex.ToString(),
            $"Phase = CommandLinePhase.{positional.Phase}"
        };

        if (positional.PrependOptionTerminator)
        {
            parts.Add("PrependOptionTerminator = true");
        }

        if (positional.RepeatOptionTerminator)
        {
            parts.Add("RepeatOptionTerminator = true");
        }

        if (positional.PrependOptionTerminatorIfValueStartsWithDash)
        {
            parts.Add("PrependOptionTerminatorIfValueStartsWithDash = true");
        }

        if (positional.IsValidationRequired ?? positional.IsRequired)
        {
            parts.Add("Required = true");
        }

        return $"CliArgument({string.Join(", ", parts)})";
    }
}
