using System.Reflection;
using ModularPipelines.Attributes;
using ModularPipelines.Generated;
using ModularPipelines.Helpers.Internal;
using ModularPipelines.OptionsGenerator.Generators;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.Tests.Scrapers;

namespace ModularPipelines.OptionsGenerator.Tests.Generators;

public class SbomScannerCommandRenderingTests
{
    private static readonly string[] ScannerCommands =
    [
        "scanner scan {ROOTFS} --format json,spdx",
        "scanner scan {CONTEXT} --output {OUTPUT}",
    ];

    [Test]
    [Arguments("buildah", "build")]
    [Arguments("buildah", "commit")]
    [Arguments("podman", "build")]
    [Arguments("podman", "image build")]
    [Arguments("podman", "farm build")]
    public async Task Generated_Scanner_Commands_Render_As_Separate_Flags_In_Order(string toolName, string verb)
    {
        var parsed = toolName == "buildah"
            ? await BuildahGlobalOptionsTests.ParseScannerHelp(verb)
            : await PodmanGlobalOptionsTests.ParseScannerHelp(verb);
        var option = parsed.Options.Single(option => option.SwitchName == "--sbom-scanner-command");
        await Assert.That(option.CSharpType).IsEqualTo("IEnumerable<string>?");

        var command = parsed with
        {
            ParentClassName = "global::ModularPipelines.Options.CommandLineToolOptions",
            Options = [option],
            PositionalArguments = [],
            Enums = [],
            RequiredAlternativeGroups = [],
        };
        var tool = new CliToolDefinition
        {
            ToolName = toolName,
            NamespacePrefix = command.ToolNamespacePrefix,
            TargetNamespace = "ModularPipelines." + command.ToolNamespacePrefix,
            OutputDirectory = "src",
            Commands = [command],
        };
        var files = await new OptionsClassGenerator().GenerateAsync(tool);
        var type = PackageManagerGlobalRenderingTests.Compile(files.Select(file => file.Content))
            .GetType($"{tool.TargetNamespace}.Options.{command.ClassName}")!;
        var instance = Activator.CreateInstance(type)!;
        var property = type.GetProperty("SbomScannerCommand")!;
        property.SetValue(instance, ScannerCommands);
        var part = new OptionPart(property.Name, property.GetValue, property.GetCustomAttribute<CliOptionAttribute>()!);

        await Assert.That(new CommandArgumentBuilder().BuildArguments([part], instance))
            .IsEquivalentTo(
                ["--sbom-scanner-command=scanner scan {ROOTFS} --format json,spdx", "--sbom-scanner-command=scanner scan {CONTEXT} --output {OUTPUT}"],
                TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
