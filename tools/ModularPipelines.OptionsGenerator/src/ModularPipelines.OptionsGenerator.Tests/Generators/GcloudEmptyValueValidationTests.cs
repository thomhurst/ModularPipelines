using System.ComponentModel.DataAnnotations;
using ModularPipelines.Attributes;
using ModularPipelines.Generated;
using ModularPipelines.Helpers.Internal;
using ModularPipelines.OptionsGenerator.Models;
using ModularPipelines.OptionsGenerator.Tests.Scrapers.Cli;

namespace ModularPipelines.OptionsGenerator.Tests.Generators;

public partial class RequiredConstructorValidationTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Gcloud_Password_Choice_Distinguishes_Blank_Password_From_Conflict(bool required)
    {
        var generated = await Generate(
            [
                new() { SwitchName = "--password", PropertyName = "Password", CSharpType = "string?" },
                new() { SwitchName = "--prompt-for-password", PropertyName = "PromptForPassword", CSharpType = "bool?", IsFlag = true },
            ],
            alternativeGroups:
            [new()
            {
                IsRequired = required,
                IsMutuallyExclusive = true,
                Members =
                [
                    new() { PropertyName = "Password", OptionSwitch = "--password" },
                    new() { PropertyName = "PromptForPassword", OptionSwitch = "--prompt-for-password" },
                ],
            }]);
        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        var passwordProperty = optionsType.GetProperty("Password")!;
        var promptProperty = optionsType.GetProperty("PromptForPassword")!;
        const string blank = "Password must not be blank.";
        var conflict = required
            ? "Exactly one of Password or PromptForPassword must be specified."
            : "At most one of Password or PromptForPassword may be specified.";

        foreach (var (password, prompt, expectedMessage) in new (string, bool?, string)[]
                 { ("", null, blank), (" \t", null, blank), (" \t", false, blank),
                     ("", true, conflict), (" \t", true, conflict), ("test-password", true, conflict) })
        {
            passwordProperty.SetValue(instance, password);
            promptProperty.SetValue(instance, prompt);

            var error = ((IValidatableObject) instance).Validate(new(instance)).Single();
            await Assert.That(error.ErrorMessage).IsEqualTo(expectedMessage);
            string[] expectedMembers = prompt == true ? ["Password", "PromptForPassword"] : ["Password"];
            await Assert.That(error.MemberNames).IsEquivalentTo(expectedMembers);
        }
    }

    [Test]
    [Arguments("compute instances network-interfaces add", "Address", "NoAddress")]
    [Arguments("preview compute instances network-interfaces add", "Address", "NoAddress")]
    [Arguments("dataproc clusters update", "AutoscalingPolicy", "DisableAutoscaling")]
    public async Task Gcloud_Optional_Choices_Accept_Documented_Empty_Values(
        string path, string valuePropertyName, string flagPropertyName)
    {
        var command = await ScrapeGcloudOptionalChoiceFixture(path);
        var group = command.RequiredAlternativeGroups.Single(group => group.PropertyNames.Contains(valuePropertyName));
        var generated = await Generate([.. command.Options.Where(option => group.PropertyNames.Contains(option.PropertyName))],
            alternativeGroups: [group]);
        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        var valueProperty = optionsType.GetProperty(valuePropertyName)!;
        var flagProperty = optionsType.GetProperty(flagPropertyName)!;
        foreach (var (value, flag, valid) in new (string?, bool?, bool)[]
                 { (null, null, true), ("", null, true), ("named", null, true), (" \t", null, false),
                     (null, true, true), ("", true, false), ("named", true, false) })
        {
            valueProperty.SetValue(instance, value);
            flagProperty.SetValue(instance, flag);
            await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsEqualTo(valid)
                .Because($"{valuePropertyName} '{value ?? "<omitted>"}', {flagPropertyName} '{flag}'.");
        }

        valueProperty.SetValue(instance, "");
        flagProperty.SetValue(instance, null);
        var valueOption = command.Options.Single(option => option.PropertyName == valuePropertyName);
        await Assert.That(RenderGcloudOption(instance, valueProperty)).IsEquivalentTo([$"{valueOption.SwitchName}="]);
    }

    [Test]
    [Arguments("tasks create-http-task")]
    [Arguments("tasks create-app-engine-task")]
    public async Task Gcloud_Task_Body_Choices_Preserve_Blank_Inline_Content(string path)
    {
        // Body flags shared by both commands in Google Cloud CLI 589.0.0 help.
        var help = $$"""
            NAME
                gcloud {{path}} - create a task
            SYNOPSIS
                gcloud {{path}} [--body-content=BODY_CONTENT | --body-file=BODY_FILE]
            FLAGS
                 At most one of these can be specified:

                   --body-content=BODY_CONTENT
                      HTTP Body data sent to the task worker processing the task.

                   --body-file=BODY_FILE
                      File containing HTTP body data sent to the task worker processing the
                      task.
            """;
        var command = (await GcloudResourceArgumentTests.ScrapeFixture(path, help)).Single();
        var group = command.RequiredAlternativeGroups.Single(group => group.PropertyNames.Contains("BodyContent"));
        var generated = await Generate([.. command.Options.Where(option => group.PropertyNames.Contains(option.PropertyName))],
            alternativeGroups: [group]);
        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        var contentProperty = optionsType.GetProperty("BodyContent")!;
        var fileProperty = optionsType.GetProperty("BodyFile")!;

        foreach (var (content, file, valid) in new (string?, string?, bool)[]
                 { (null, null, true), ("", null, true), (" \t", null, true), ("data", null, true),
                     (null, "data.txt", true), (null, "", false), (null, " ", false),
                     ("", "data.txt", false), (" \t", "data.txt", false), ("data", " ", false) })
        {
            contentProperty.SetValue(instance, content);
            fileProperty.SetValue(instance, file);
            await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsEqualTo(valid)
                .Because($"Body content '{content ?? "<omitted>"}', body file '{file ?? "<omitted>"}'.");

            if (valid && content is not null)
            {
                await Assert.That(RenderGcloudOption(instance, contentProperty)).IsEquivalentTo([$"--body-content={content}"]);
            }
        }
    }

    [Test]
    public async Task Gcloud_Optional_Collection_Choices_Only_Check_Cardinality()
    {
        var command = await ScrapeGcloudOptionalChoiceFixture("access-context-manager authorized-orgs update");
        var group = command.RequiredAlternativeGroups.Single(group => group.PropertyNames.Contains("AddOrgs"));
        var generated = await Generate([.. command.Options.Where(option => group.PropertyNames.Contains(option.PropertyName))],
            alternativeGroups: [group]);
        await Assert.That(generated).Contains("> 1)");
        await Assert.That(generated).DoesNotContain("> 1 ||");

        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsTrue();
        string[] organizations = ["organizations/123"];
        optionsType.GetProperty("AddOrgs")!.SetValue(instance, organizations);
        await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsTrue();
        optionsType.GetProperty("ClearOrgs")!.SetValue(instance, true);
        await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsFalse();
    }

    private static async Task<CliCommandDefinition> ScrapeGcloudOptionalChoiceFixture(string path)
    {
        var file = $"gcloud-{path.Replace(' ', '-')}.txt";
        var help = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Gcloud", "589.0.0", file));
        return (await GcloudResourceArgumentTests.ScrapeFixture(path, help)).Single();
    }

    [Test]
    [Arguments("585.0.0")]
    [Arguments("586.0.0")]
    public async Task Gcloud_Kafka_Empty_Mapping_Rules_Count_As_An_Update(string version)
    {
        var help = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Gcloud", version,
            "gcloud-managed-kafka-clusters-update.txt"));
        var command = (await GcloudResourceArgumentTests.ScrapeFixture("managed-kafka clusters update", help)).Single();
        var group = command.RequiredAlternativeGroups.Single(group => group.PropertyNames.Contains("SslPrincipalMappingRules"));
        var generated = await Generate([.. command.Options.Where(option => group.PropertyNames.Contains(option.PropertyName))],
            alternativeGroups: [group]);
        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        var mappingRules = optionsType.GetProperty("SslPrincipalMappingRules")!;

        foreach (var (value, valid) in new (string?, bool)[]
                 { (null, false), ("", true), ("DEFAULT", true), (" \t", false) })
        {
            mappingRules.SetValue(instance, value);
            var errors = new List<ValidationResult>();
            await Assert.That(Validator.TryValidateObject(instance, new(instance), errors, true)).IsEqualTo(valid)
                .Because($"Mapping rules '{value ?? "<omitted>"}': {string.Join("; ", errors)}");
        }

        mappingRules.SetValue(instance, null);
        optionsType.GetProperty("Cpu")!.SetValue(instance, "");
        await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsFalse();

        mappingRules.SetValue(instance, "");
        await Assert.That(RenderGcloudOption(instance, mappingRules)).IsEquivalentTo(["--ssl-principal-mapping-rules="]);
    }

    private static IReadOnlyList<string> RenderGcloudOption(object instance, System.Reflection.PropertyInfo property)
    {
        var attribute = property.GetCustomAttributesData().Single(attribute => attribute.AttributeType.Name == nameof(CliOptionAttribute));
        var optionAttribute = new CliOptionAttribute((string) attribute.ConstructorArguments.Single().Value!)
        {
            Format = (OptionFormat) attribute.NamedArguments.Single(argument => argument.MemberName == nameof(CliOptionAttribute.Format)).TypedValue.Value!,
        };
        return new CommandArgumentBuilder().BuildArguments(
            [new OptionPart(property.Name, property.GetValue, optionAttribute)], instance);
    }

    [Test]
    public async Task Gcloud_Sql_Empty_Backup_Location_Remains_Exclusive_With_NoBackup()
    {
        var help = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Gcloud",
            "sql-instances-patch-550.0.0.txt"));
        var command = (await GcloudResourceArgumentTests.ScrapeFixture("sql instances patch", help)).Single();
        var group = command.RequiredAlternativeGroups.Single(group => group.PropertyNames.Contains("BackupLocation"));
        var generated = await Generate([.. command.Options.Where(option => group.PropertyNames.Contains(option.PropertyName))],
            alternativeGroups: [group]);
        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        foreach (var (location, time, valid) in new (string?, string?, bool)[]
                 { (null, null, true), ("", null, true), ("", "03:00", true),
                     (null, "03:00", true), ("europe-west1", "03:00", true) })
        {
            optionsType.GetProperty("BackupLocation")!.SetValue(instance, location);
            optionsType.GetProperty("BackupStartTime")!.SetValue(instance, time);
            await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsEqualTo(valid)
                .Because($"Backup location '{location ?? "<omitted>"}', time '{time ?? "<omitted>"}'.");
        }

        optionsType.GetProperty("BackupLocation")!.SetValue(instance, "");
        optionsType.GetProperty("BackupStartTime")!.SetValue(instance, null);
        optionsType.GetProperty("NoBackup")!.SetValue(instance, true);
        await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Explicit_Empty_Values_Participate_In_Exclusive_Groups_Without_Allowing_Blank_Operands(bool required)
    {
        var generated = await Generate(
            [new() { SwitchName = "--reset", PropertyName = "Reset", CSharpType = "string?", AllowsEmptyValue = true }],
            positionalArguments: [new() { PropertyName = "Resource", CSharpType = "string?", PositionIndex = 0 }],
            alternativeGroups:
            [new()
            {
                IsRequired = required,
                IsMutuallyExclusive = true,
                Members =
                [
                    new() { PropertyName = "Reset", OptionSwitch = "--reset" },
                    new() { PropertyName = "Resource", PositionalArgumentPhase = CommandLinePhase.EarlyOperand, PositionalArgumentPositionIndex = 0 },
                ],
            }]);
        var optionsType = Compile(generated).GetType("ModularPipelines.Tool.Options.ToolRunOptions")!;
        var instance = Activator.CreateInstance(optionsType)!;
        foreach (var (reset, resource, valid) in new (string?, string?, bool)[]
                 { (null, null, !required), ("", null, true), ("", "resource", false), (null, "", false),
                     (null, " \t", false), (null, "resource", true), ("rule", null, true), (" \t", null, false),
                     (" \t", "resource", false), ("rule", " \t", false), ("rule", "", false) })
        {
            optionsType.GetProperty("Reset")!.SetValue(instance, reset);
            optionsType.GetProperty("Resource")!.SetValue(instance, resource);
            await Assert.That(Validator.TryValidateObject(instance, new(instance), [], true)).IsEqualTo(valid)
                .Because($"Reset '{reset ?? "<omitted>"}', resource '{resource ?? "<omitted>"}'.");
        }
    }
}
