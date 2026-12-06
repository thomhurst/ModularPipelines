using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging.Abstractions;
using ModularPipelines.Attributes;
using ModularPipelines.Generated;
using ModularPipelines.Helpers.Internal;
using ModularPipelines.Options;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.Scrapers.Cli;
using ModularPipelines.OptionsGenerator.TypeDetection;

namespace ModularPipelines.OptionsGenerator.Tests.Generators;

public partial class RequiredConstructorValidationTests
{
    private static readonly string[] KubectlResourceUpdates = ["owner=team"];
    private static readonly string[] ManualFilenameArguments = ["--filename", "manifest.yaml"];
    private static readonly string[] TypedFilename = ["manifest.yaml"];
    private static readonly string[] RolloutTerminatorAndBlank = ["--", " "];
    private static readonly string[] ManualRolloutTarget = ["deployment/web"];

    [Test]
    [Arguments("history")]
    [Arguments("status")]
    [Arguments("undo")]
    public async Task Kubectl_Rollout_Alternatives_Accept_Files_And_Resource_Targets(string commandName)
    {
        var command = await ScrapeResourceCommand($"rollout {commandName}", $$"""
            Usage:
              kubectl rollout {{commandName}} (TYPE NAME | TYPE/NAME) [options]

            Options:
              -f, --filename stringArray   Files identifying resources.
              -k, --kustomize string       Kustomization directory.
              -l, --selector string        Label selector.
              -R, --recursive              Process directories recursively.
            """);
        var globalOptions = new CliOptionDefinition[]
        {
            new() { SwitchName = "--context", PropertyName = "Context", CSharpType = "string?" },
            new() { SwitchName = "--namespace", ShortForm = "-n", PropertyName = "Namespace", CSharpType = "string?" },
        };
        var generated = await Generate([.. command.Options], command.PositionalArguments,
            command.RequiredAlternativeGroups, globalOptions);
        var options = Compile(generated, """
            namespace ModularPipelines.Tool.Options
            {
                public partial record ToolOptions
                {
                    public IEnumerable<string>? Arguments { get; init; }
                    public bool ArgumentsContainOptionTerminator { get; init; }
                    public IEnumerable<ModularPipelines.Options.AdditionalCommandLineArgument>? AdditionalArguments { get; init; }
                }
            }
            """).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;

        (string? Type, string? Name, string? TypeOrName, string[]? Filename, string? Kustomize, bool Valid)[] cases =
        [
            (null, null, null, null, null, false),
            ("deployments", null, null, null, null, true),
            (null, "web", null, null, null, false),
            ("deployments", "web", null, null, null, true),
            ("deployments", "", null, null, null, false),
            ("deployments", " ", null, null, null, false),
            (null, null, "deployments/web", null, null, true),
            (null, null, "deployments/", null, null, false),
            (null, null, "/web", null, null, false),
            (null, null, null, ["manifest.yaml"], null, true),
            (null, null, null, null, "overlay", true),
            ("deployments", "web", "deployments/web", null, null, false),
            ("deployments", "web", null, ["manifest.yaml"], null, false),
            ("deployments", "web", null, null, "overlay", false),
            (null, null, "deployments/web", ["manifest.yaml"], null, false),
            (null, null, "deployments/web", null, "overlay", false),
            ("deployments", null, null, ["manifest.yaml"], null, false),
            ("deployments", null, null, null, "overlay", false),
            (null, "web", null, ["manifest.yaml"], null, false),
            (null, "web", null, null, "overlay", false),
            (null, null, null, ["manifest.yaml"], "overlay", false),
            ("deployments", "web", null, [" "], " ", false),
            (null, null, "deployments/web", [], " ", false),
            ("deployments", "web", null, null, " \t", false),
            (null, null, "deployments/web", null, "", false),
            (null, null, "deployments/web", null, " \t", false),
            (null, null, null, ["manifest.yaml"], " ", false),
            (null, null, null, null, " ", false),
        ];
        foreach (var input in cases)
        {
            var instance = Activator.CreateInstance(options)!;
            options.GetProperty("Type")!.SetValue(instance, input.Type);
            options.GetProperty("Name")!.SetValue(instance, input.Name);
            options.GetProperty("TypeOrName")!.SetValue(instance, input.TypeOrName);
            options.GetProperty("Filename")!.SetValue(instance, input.Filename);
            options.GetProperty("Kustomize")!.SetValue(instance, input.Kustomize);
            await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true))
                .IsEqualTo(input.Valid).Because(input.ToString());
        }

        var target = Activator.CreateInstance(options)!;
        options.GetProperty("Selector")!.SetValue(target, "app=web");
        await Assert.That(Validator.TryValidateObject(target, new(target), [], true)).IsFalse();

        options.GetProperty("Type")!.SetValue(target, "deployments");
        Validator.ValidateObject(target, new(target), true);
        await Assert.That(RenderResourceOperands(target)).IsEquivalentTo(["deployments"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(RenderRolloutOption(target, "Selector")).IsEquivalentTo(["--selector=app=web"]);

        options.GetProperty("Name")!.SetValue(target, " ");
        await Assert.That(Validator.TryValidateObject(target, new(target), [], true)).IsFalse();
        options.GetProperty("Name")!.SetValue(target, null);

        options.GetProperty("Type")!.SetValue(target, null);
        options.GetProperty("Selector")!.SetValue(target, null);
        var arguments = options.GetProperty("Arguments")!;
        var additionalArguments = options.GetProperty("AdditionalArguments")!;
        arguments.SetValue(target, RolloutTerminatorAndBlank);
        additionalArguments.SetValue(target, new AdditionalCommandLineArgument[]
        {
            new(" ", CommandLinePhase.EarlyOperand),
            new("--context=staging", IsGlobalOption: true),
        });
        await Assert.That(Validator.TryValidateObject(target, new(target), [], true)).IsFalse();

        (string[] Tokens, bool Valid)[] manualCases =
        [
            (["--context=staging"], false),
            (["--context", "staging"], false),
            (["-n", "staging"], false),
            (["--selector", "app=web"], false),
            (["--context", "staging", "deployment/web"], true),
            (["--", "deployment/web"], true),
            (ManualFilenameArguments, true),
            (["--filename", "-"], true),
            (["-"], false),
            (["--filename=manifest.yaml"], true),
            (["-fmanifest.yaml"], true),
            (["-Rfmanifest.yaml"], true),
            (["-Rf=manifest.yaml"], true),
            (["-Rf", "manifest.yaml"], true),
            (["-Rf="], false),
            (["-R=false"], false),
            (["-Rn", "staging"], false),
            (["-Rnf"], false),
            (["-Rn", "staging", "deployment/web"], true),
            (["--kustomize", "overlay"], true),
            (["--filename"], false),
            (["--filename="], false),
        ];
        additionalArguments.SetValue(target, null);
        foreach (var (tokens, valid) in manualCases)
        {
            arguments.SetValue(target, tokens);
            await Assert.That(Validator.TryValidateObject(target, new(target), [], true))
                .IsEqualTo(valid).Because(string.Join(" ", tokens));
        }

        (AdditionalCommandLineArgument Additional, string[] Tokens, bool Valid)[] splitCases =
        [
            (new("--filename"), ["-"], true),
            (new("--filename", IsGlobalOption: true), ["-"], false),
            (new("--filename", CommandLinePhase.Terminal), ["-"], false),
            (new("--selector"), ["app=web"], false),
            (new("--selector"), ["app=web", "deployment/web"], true),
        ];
        foreach (var (additional, tokens, valid) in splitCases)
        {
            additionalArguments.SetValue(target, new[] { additional });
            arguments.SetValue(target, tokens);
            await Assert.That(Validator.TryValidateObject(target, new(target), [], true))
                .IsEqualTo(valid).Because($"{additional} and {string.Join(" ", tokens)}");
        }

        arguments.SetValue(target, ManualRolloutTarget);
        additionalArguments.SetValue(target, null);
        Validator.ValidateObject(target, new(target), true);

        arguments.SetValue(target, null);
        additionalArguments.SetValue(target, new AdditionalCommandLineArgument[] { new("--") });
        await Assert.That(Validator.TryValidateObject(target, new(target), [], true)).IsFalse();
        additionalArguments.SetValue(target, new AdditionalCommandLineArgument[] { new("deployment/web", CommandLinePhase.EarlyOperand) });
        Validator.ValidateObject(target, new(target), true);

        additionalArguments.SetValue(target, null);
        options.GetProperty("Type")!.SetValue(target, "deployments");
        options.GetProperty("Name")!.SetValue(target, "web");
        await Assert.That(RenderResourceOperands(target)).IsEquivalentTo(["deployments", "web"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);

        options.GetProperty("Type")!.SetValue(target, null);
        options.GetProperty("Name")!.SetValue(target, null);
        options.GetProperty("TypeOrName")!.SetValue(target, "deployments/web");
        var kustomize = options.GetProperty("Kustomize")!;
        foreach (var value in new[] { "", " ", " \t" })
        {
            kustomize.SetValue(target, value);
            await Assert.That(RenderRolloutOption(target, "Kustomize")).IsEquivalentTo([$"--kustomize={value}"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(RenderResourceOperands(target)).IsEquivalentTo(["deployments/web"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(Validator.TryValidateObject(target, new(target), [], true)).IsFalse();
        }
    }

    [Test]
    [Arguments("annotate")]
    [Arguments("label")]
    [Arguments("patch")]
    [Arguments("scale")]
    public async Task Kubectl_Manual_Filename_Does_Not_Satisfy_Typed_Resource_Validation(string commandName)
    {
        var command = await ScrapeResourceCommand(commandName, $$"""
            Usage:
              kubectl {{commandName}} (-f FILENAME | TYPE NAME) [options]

            Options:
              -f, --filename stringArray   Files identifying resources.
            """);
        var generated = await Generate([.. command.Options], command.PositionalArguments,
            command.RequiredAlternativeGroups);
        var options = Compile(generated, """
            namespace ModularPipelines.Tool.Options
            {
                public partial record ToolOptions
                {
                    public System.Collections.Generic.IEnumerable<string>? Arguments { get; init; }
                }
            }
            """).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(options)!;
        options.GetProperty("Arguments")!.SetValue(instance, ManualFilenameArguments);
        var validation = (IValidatableObject) instance;

        await Assert.That(validation.Validate(new(instance))).IsNotEmpty();

        options.GetProperty("Filename")!.SetValue(instance, TypedFilename);
        await Assert.That(validation.Validate(new(instance))).IsEmpty();
    }

    [Test]
    [Arguments("annotate")]
    [Arguments("label")]
    public async Task Kubectl_Resource_Alternatives_Require_A_Complete_Target(string commandName)
    {
        var help = $$"""
            Usage:
              kubectl {{commandName}} (-f FILENAME | TYPE NAME) KEY_1=VAL_1 ... KEY_N=VAL_N [options]

            Options:
              -f, --filename stringArray   Files identifying resources.
              -k, --kustomize string       Kustomization directory.
                  --all=false: Select all resources.
              -l, --selector string       Label selector.
                  --field-selector string  Field selector.
            """;
        var command = await ScrapeResourceCommand(commandName, help);
        var options = Compile(await Generate([.. command.Options], command.PositionalArguments,
            command.RequiredAlternativeGroups)).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        await Assert.That(options.GetProperty("Type")).IsNotNull();
        await Assert.That(options.GetProperty("Name")).IsNotNull();

        (string? Type, string? Name, bool? All, string? Selector, string? FieldSelector, string[]? Filename, string? Kustomize, bool Valid)[] cases =
        [
            ("pods", null, null, null, null, null, null, false),
            ("pods", null, false, null, null, null, null, false),
            ("pods/", null, null, null, null, null, null, false),
            ("/web", null, null, null, null, null, null, false),
            ("pods", " ", null, " ", " ", null, null, false),
            (null, null, true, null, null, null, null, false),
            (null, null, null, "app=web", null, null, null, false),
            ("pods", "web", null, null, null, null, null, true),
            ("pods/web", null, null, null, null, null, null, true),
            ("pods", null, true, null, null, null, null, true),
            ("pods", null, null, "app=web", null, null, null, true),
            ("pods", null, null, null, "metadata.name=web", null, null, true),
            (null, null, null, null, null, ["manifest.yaml"], null, true),
            (null, null, null, null, null, null, "overlay", true),
            ("pods", null, null, null, null, ["manifest.yaml"], null, true),
        ];
        foreach (var input in cases)
        {
            var instance = Activator.CreateInstance(options, [KubectlResourceUpdates])!;
            options.GetProperty("Type")!.SetValue(instance, input.Type);
            options.GetProperty("Name")!.SetValue(instance, input.Name);
            options.GetProperty("All")!.SetValue(instance, input.All);
            options.GetProperty("Selector")!.SetValue(instance, input.Selector);
            options.GetProperty("FieldSelector")!.SetValue(instance, input.FieldSelector);
            options.GetProperty("Filename")!.SetValue(instance, input.Filename);
            options.GetProperty("Kustomize")!.SetValue(instance, input.Kustomize);
            await Assert.That(!((IValidatableObject) instance).Validate(new(instance)).Any())
                .IsEqualTo(input.Valid).Because(input.ToString());
        }

        var target = Activator.CreateInstance(options, [KubectlResourceUpdates])!;
        options.GetProperty("Type")!.SetValue(target, "pods");
        options.GetProperty("Name")!.SetValue(target, "web");
        await Assert.That(RenderResourceOperands(target)).IsEquivalentTo(["pods", "web", "owner=team"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("patch")]
    [Arguments("scale")]
    public async Task Kubectl_Resource_Alternatives_Preserve_Patch_And_Scale_Contracts(string commandName)
    {
        var patchTypeOption = commandName == "patch" ? "--type string           Patch strategy." : string.Empty;
        var help = $$"""
            Usage:
              kubectl {{commandName}} (-f FILENAME | TYPE NAME) [options]

            Options:
              -f, --filename stringArray   Files identifying resources.
              -k, --kustomize string       Kustomization directory.
                  {{patchTypeOption}}
            """;
        var command = await ScrapeResourceCommand(commandName, help);
        var options = Compile(await Generate([.. command.Options], command.PositionalArguments,
            command.RequiredAlternativeGroups)).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var typeProperty = commandName == "patch" ? "TypeArgument" : "Type";
        await Assert.That(options.GetProperty(typeProperty)).IsNotNull();

        (string? Type, string? Name, string[]? Filename, string? Kustomize, bool Valid)[] cases =
        [
            (null, null, null, null, false),
            (null, "web", null, null, false),
            ("pods", null, null, null, false),
            ("pods/", null, null, null, false),
            ("/web", null, null, null, false),
            ("pods", " ", null, null, false),
            ("pods", "web", null, null, true),
            ("pods/web", null, null, null, true),
            (null, null, ["manifest.yaml"], null, true),
            (null, null, null, "overlay", true),
        ];
        foreach (var input in cases)
        {
            var instance = Activator.CreateInstance(options)!;
            options.GetProperty(typeProperty)!.SetValue(instance, input.Type);
            options.GetProperty("Name")!.SetValue(instance, input.Name);
            options.GetProperty("Filename")!.SetValue(instance, input.Filename);
            options.GetProperty("Kustomize")!.SetValue(instance, input.Kustomize);
            if (commandName == "patch")
            {
                options.GetProperty("Type")!.SetValue(instance, "merge");
            }
            await Assert.That(!((IValidatableObject) instance).Validate(new(instance)).Any())
                .IsEqualTo(input.Valid).Because(input.ToString());
            if (input.Type is not null)
            {
                string[] expected = input.Name is null ? [input.Type] : [input.Type, input.Name];
                await Assert.That(RenderResourceOperands(instance)).IsEquivalentTo(expected,
                    TUnit.Assertions.Enums.CollectionOrdering.Matching);
            }
        }

        var tool = new CliToolDefinition
        {
            ToolName = "kubectl",
            NamespacePrefix = "Kubernetes",
            TargetNamespace = "ModularPipelines.Kubernetes",
            OutputDirectory = "output",
            GenerateCommandFacade = true,
            Commands = [command],
        };
        foreach (var generator in new ICodeGenerator[] { new ServiceInterfaceGenerator(), new ServiceImplementationGenerator() })
        {
            var service = (await generator.GenerateAsync(tool)).Single().Content;
            await Assert.That(service).Contains($"{command.ClassName} options,");
            await Assert.That(service).DoesNotContain($"{command.ClassName}? options");
        }
    }

    [Test]
    public async Task Kubectl_Scale_Resource_Alternatives_Accept_Selection_Without_A_Name()
    {
        var command = await ScrapeResourceCommand("scale", """
            Usage:
              kubectl scale (-f FILENAME | TYPE NAME) --replicas=COUNT [options]

            Options:
              -f, --filename stringArray   Files identifying resources.
                  --all=false: Select all resources of the specified types.
              -l, --selector string       Label selector.
                  --replicas int         Number of replicas.
            """);
        await Assert.That(command.Options.Single(option => option.SwitchName == "--replicas").IsRequired).IsTrue();
        var options = Compile(await Generate([.. command.Options], command.PositionalArguments,
            command.RequiredAlternativeGroups)).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        (string? Type, bool? All, string? Selector, bool Valid)[] cases =
        [
            ("deployment", true, null, true),
            ("deployment", null, "app=web", true),
            ("deployment", false, "app=web", true),
            ("deployment", null, null, false),
            ("deployment", false, null, false),
            ("deployment", null, " ", false),
            ("deployment", false, " ", false),
            (null, true, null, false),
            (null, null, "app=web", false),
            (" ", true, null, false),
        ];
        foreach (var input in cases)
        {
            var instance = Activator.CreateInstance(options, [3])!;
            options.GetProperty("Type")!.SetValue(instance, input.Type);
            options.GetProperty("All")!.SetValue(instance, input.All);
            options.GetProperty("Selector")!.SetValue(instance, input.Selector);
            await Assert.That(!((IValidatableObject) instance).Validate(new(instance)).Any())
                .IsEqualTo(input.Valid).Because(input.ToString());
            if (input.Valid)
            {
                await Assert.That(RenderResourceOperands(instance)).IsEquivalentTo([input.Type!],
                    TUnit.Assertions.Enums.CollectionOrdering.Matching);
            }
        }
    }

    private static readonly string[] valueArray = ["manifest.yaml"];

    [Test]
    [Arguments("patch")]
    [Arguments("scale")]
    [Arguments("label")]
    public async Task Kubectl_Direct_Combined_Target_Requires_Both_Type_And_Name(string commandName)
    {
        var command = await ScrapeResourceCommand(commandName, $$"""
            Usage:
              kubectl {{commandName}} (-f FILENAME | TYPE/NAME) [options]

            Options:
              -f, --filename stringArray   Files identifying resources.
            """);
        var options = Compile(await Generate([.. command.Options], command.PositionalArguments,
            command.RequiredAlternativeGroups)).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        string[] targets = ["pods/web", "pods/", "/web", "pods", "pods/web/extra", " "];
        foreach (var target in targets)
        {
            var instance = Activator.CreateInstance(options)!;
            options.GetProperty("TypeOrName")!.SetValue(instance, target);
            await Assert.That(!((IValidatableObject) instance).Validate(new(instance)).Any())
                .IsEqualTo(target == "pods/web").Because(target);
        }
        var file = Activator.CreateInstance(options)!;
        options.GetProperty("Filename")!.SetValue(file, valueArray);
        await Assert.That(((IValidatableObject) file).Validate(new(file))).IsEmpty();
    }

    private static IReadOnlyList<string> RenderRolloutOption(object instance, string propertyName)
    {
        var property = instance.GetType().GetProperty(propertyName)!;
        var attribute = property.CustomAttributes.Single(value => value.AttributeType.Name == nameof(CliOptionAttribute));
        var option = new CliOptionAttribute((string) attribute.ConstructorArguments.Single().Value!)
        {
            Format = (OptionFormat) attribute.NamedArguments.Single(value => value.MemberName == nameof(CliOptionAttribute.Format)).TypedValue.Value!,
        };
        return new CommandArgumentBuilder().BuildArguments([new OptionPart(property.Name, property.GetValue, option)], instance);
    }

    private static IReadOnlyList<string> RenderResourceOperands(object instance)
    {
        var parts = instance.GetType().GetProperties().SelectMany(property => property.CustomAttributes
            .Where(attribute => attribute.AttributeType.Name == nameof(CliArgumentAttribute))
            .Select(attribute => new ArgumentPart(property.Name, property.GetValue,
                new CliArgumentAttribute((int) attribute.ConstructorArguments[0].Value!)
                {
                    Phase = (CommandLinePhase) (int) attribute.NamedArguments.Single(argument => argument.MemberName == "Phase").TypedValue.Value!,
                })));
        return new CommandArgumentBuilder().BuildArguments([.. parts], instance);
    }

    private static async Task<CliCommandDefinition> ScrapeResourceCommand(string commandName, string help)
    {
        var scraper = new KubectlCliScraper(new ResourceFixtureExecutor(commandName, help),
            new HelpTextCache(NullLogger<HelpTextCache>.Instance), NullLogger<KubectlCliScraper>.Instance);
        var commands = new List<CliCommandDefinition>();
        await foreach (var definition in scraper.ScrapeAsync())
        {
            commands.Add(definition);
        }
        return commands.Single(definition => definition.FullCommand == $"kubectl {commandName}");
    }

    private sealed class ResourceFixtureExecutor(string commandName, string help) : ICliCommandExecutor
    {
        public Task<CliCommandResult> ExecuteAsync(string command, string arguments,
            string? workingDirectory = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CliCommandResult
            {
                ExitCode = 0,
                StandardError = string.Empty,
                StandardOutput = arguments switch
                {
                    "--help" => $"Available Commands:\n  {commandName.Split(' ')[0]}  Update resources\n",
                    "options" => """
                        The following options can be passed to any command:
                          --namespace string    Namespace scope.
                          --context string      Context to use.
                          --kubeconfig string   Path to kubeconfig.
                        """,
                    "version --client" => "Client Version: v1.37.1",
                    _ when arguments == commandName + " --help" => help,
                    _ when commandName.Contains(' ') && arguments == commandName.Split(' ')[0] + " --help" =>
                        $"Available Commands:\n  {commandName.Split(' ')[1]}  Update resources\n",
                    _ => throw new InvalidOperationException($"Unexpected command: {arguments}"),
                },
            });

        public Task<bool> IsAvailableAsync(string command, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }
}
