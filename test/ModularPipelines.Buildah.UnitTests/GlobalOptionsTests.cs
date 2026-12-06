using System.Reflection;
using ModularPipelines.Attributes;
using ModularPipelines.Buildah.Options;
using ModularPipelines.Secrets;
using ModularPipelines.TestHelpers;
using TUnit.Assertions;
using TUnit.Core;
using static ModularPipelines.TestHelpers.OptionsRenderingTestHelper;

namespace ModularPipelines.Buildah.UnitTests;

public class GlobalOptionsTests : TestBase
{
    [Test]
    public async Task Persistent_Storage_Settings_Render_After_Command_With_Repeated_Values()
    {
        var options = new BuildahImagesOptions
        {
            Root = "storage-root",
            Runroot = "storage-state",
            StorageOpt = ["overlay.mount_program=/usr/bin/fuse-overlayfs", "overlay.ignore_chown_errors=true"],
        };
        await AssertArguments(BuildArguments(options),
            ["--root=storage-root", "--runroot=storage-state", "--storage-opt=overlay.mount_program=/usr/bin/fuse-overlayfs", "--storage-opt=overlay.ignore_chown_errors=true"]);
        await Assert.That(await RenderCommand(options)).IsEqualTo(
            "buildah images --root=storage-root --runroot=storage-state --storage-opt=overlay.mount_program=/usr/bin/fuse-overlayfs --storage-opt=overlay.ignore_chown_errors=true");
    }

    [Test]
    public async Task Local_Mapping_Override_Uses_One_Shared_Value_With_Base_Assignments()
    {
        var options = new BuildahFromOptions { UsernsUidMap = ["0:1000:1"] };
        ((BuildahOptions) options).UsernsUidMap = ["0:2000:1", "1:3000:2"];
        await AssertArguments(BuildArguments(options), ["--userns-uid-map=0:2000:1", "--userns-uid-map=1:3000:2"]);
        await Assert.That(options.UsernsUidMap).IsEquivalentTo(["0:2000:1", "1:3000:2"]);
        await Assert.That(typeof(BuildahFromOptions).GetProperty(nameof(BuildahOptions.UsernsUidMap))!.DeclaringType)
            .IsEqualTo(typeof(BuildahFromOptions));
    }

    [Test]
    public async Task Inheritance_Preserves_Local_Flags_And_Excludes_Hidden_Root_Settings()
    {
        var commandType = typeof(BuildahImagesOptions);
        string[] inheritedProperties =
        [
            nameof(BuildahOptions.CgroupManager),
            nameof(BuildahOptions.LogLevel),
            nameof(BuildahOptions.RegistriesConf),
            nameof(BuildahOptions.RegistriesConfDir),
            nameof(BuildahOptions.Root),
            nameof(BuildahOptions.Runroot),
            nameof(BuildahOptions.ShortNameAliasConf),
            nameof(BuildahOptions.StorageDriver),
            nameof(BuildahOptions.StorageOpt),
            nameof(BuildahOptions.UsernsGidMap),
            nameof(BuildahOptions.UsernsUidMap),
        ];

        foreach (var property in inheritedProperties)
        {
            await Assert.That(commandType.GetProperty(property)?.DeclaringType)
                .IsEqualTo(typeof(BuildahOptions)).Because($"{property} should be inherited by buildah images");
        }

        var all = commandType.GetProperty(nameof(BuildahImagesOptions.All));
        await Assert.That(all?.DeclaringType).IsEqualTo(commandType);
        await Assert.That(all?.GetCustomAttribute<CliFlagAttribute>()?.ShortForm).IsEqualTo("-a");
        await Assert.That(commandType.GetProperty(nameof(BuildahImagesOptions.Format))?.DeclaringType)
            .IsEqualTo(commandType);

        foreach (var property in new[]
        {
            "Debug", "CpuProfile", "MemoryProfile", "DefaultMountsFile",
            nameof(BuildahImagesOptions.All), nameof(BuildahImagesOptions.Format),
        })
        {
            await Assert.That(typeof(BuildahOptions).GetProperty(property)).IsNull()
                .Because($"{property} should be absent from the global options");
        }
    }

    [Test]
    public async Task Persistent_Settings_Preserve_Command_Credential_Masking()
    {
        var options = new BuildahBuildOptions
        {
            Root = "public-storage-root",
            Creds = "private-user:private-password",
        };
        var arguments = BuildArguments(options);
        await Assert.That(arguments).Contains("--root=public-storage-root");
        await Assert.That(arguments).Contains("--creds=private-user:private-password");
        var obfuscator = await GetService<ISecretObfuscator>();
        var output = obfuscator.Obfuscate(string.Join(' ', arguments), options);
        await Assert.That(output).DoesNotContain("private-user:private-password");
        await Assert.That(output).Contains("public-storage-root");
    }

    [Test]
    public async Task Version_Command_Preserves_Json_Output_And_Inherited_Settings()
    {
        var options = new BuildahVersionOptions { Json = true, Root = "storage-root" };
        await Assert.That(await RenderCommand(options)).IsEqualTo("buildah version --json --root=storage-root");
    }
}
