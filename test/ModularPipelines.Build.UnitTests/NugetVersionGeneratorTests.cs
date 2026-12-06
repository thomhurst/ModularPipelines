using Microsoft.Extensions.Options;
using ModularPipelines.Build.Modules;
using ModularPipelines.Build.Settings;
using ModularPipelines.Git;
using Moq;

namespace ModularPipelines.Build.UnitTests;

public class NugetVersionGeneratorTests
{
    [Test]
    [Arguments(false, "4.1.0")]
    [Arguments(true, "4.1.0")]
    [Arguments(true, "0.0.0")]
    [Arguments(true, "4.1.0-rc.1")]
    [Arguments(true, "1.2.3-beta01")]
    [Arguments(true, "1.2.3-0")]
    [Arguments(true, "5.0.0-beta.2.x-y")]
    [Arguments(true, "65534.65534.65534")]
    public async Task Release_Version_Overrides_GitVersion_And_Alpha(bool shouldPublish, string version)
    {
        var (module, context) = CreateModule(shouldPublish, true, version, "3.2.2838");

        await Assert.That(await module.Execute(context)).IsEqualTo(version);
        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    [Test]
    [Arguments("v4.0.0")]
    [Arguments("4.0")]
    [Arguments("4.0.0.0")]
    [Arguments("04.0.0")]
    [Arguments("1.02.3")]
    [Arguments("4.0.0-")]
    [Arguments("4.0.0-rc..1")]
    [Arguments("1.2.3-beta.01")]
    [Arguments("1.2.3-01")]
    [Arguments("65535.0.0")]
    [Arguments("1.65535.0")]
    [Arguments("1.0.9999999999")]
    [Arguments("release-1")]
    [Arguments("4.0.0+build.1")]
    [Arguments("4.0.0\n")]
    [Arguments(" ")]
    public async Task Rejects_A_Release_Version_That_Is_Not_SemVer(string version)
    {
        var (module, context) = CreateModule(true, false, version, "3.2.2838");

        await Assert.That(async () => { await module.Execute(context); })
            .Throws<InvalidOperationException>().And.HasMessageContaining("Publish:ReleaseVersion must be");
        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    [Test]
    [Arguments("4.1.0-rc.1", true)]
    [Arguments("4.1.0-rc.2", false)]
    public async Task Release_Version_Must_Match_Prebuild(string prebuiltVersion, bool matches)
    {
        var (module, context) = CreateModule(false, true, "4.1.0-rc.1", "3.2.2838",
            new PipelineSettings { BuildAlreadyCompleted = true, PackageVersion = prebuiltVersion });

        if (matches)
        {
            await Assert.That(await module.Execute(context)).IsEqualTo(prebuiltVersion);
        }
        else
        {
            await Assert.That(async () => { await module.Execute(context); })
                .Throws<InvalidOperationException>().And.HasMessageContaining("prebuilt");
        }

        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    public async Task Publishing_Requires_A_Release_Version(string? releaseVersion)
    {
        var (module, context) = CreateModule(true, false, releaseVersion, "4.0.0");

        await Assert.That(async () => { await module.Execute(context); })
            .Throws<InvalidOperationException>().And.HasMessageContaining("Publishing requires Publish:ReleaseVersion");
        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    [Test]
    [Arguments(false, "4.0.0", "4.0.0")]
    [Arguments(true, "4.0.0", "4.0.0-alpha0002")]
    [Arguments(false, "4.0.0-feature.1+2", "4.0.0-feature.1+2")]
    [Arguments(true, "4.0.0-feature.1+2", "4.0.0-feature.1.alpha0002")]
    public async Task Validation_Uses_GitVersion_Without_A_Release_Version(bool isAlpha, string computedVersion, string packageVersion)
    {
        var (module, context) = CreateModule(false, isAlpha, null, computedVersion);

        await Assert.That(await module.Execute(context)).IsEqualTo(packageVersion);
    }

    [Test]
    [Arguments(false, "4.2.3")]
    [Arguments(true, "4.2.3-alpha0012")]
    public async Task Packing_Reuses_The_Exact_Prebuild_Version(bool shouldPublish, string version)
    {
        var (module, context) = CreateModule(shouldPublish, false, version, "different-git-version",
            new PipelineSettings { BuildAlreadyCompleted = true, PackageVersion = version });

        await Assert.That(await module.Execute(context)).IsEqualTo(version);
        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(" ")]
    public async Task Rejects_Prebuild_Without_Its_Version(string? version)
    {
        var (module, context) = CreateModule(false, false, null, "4.2.3",
            new PipelineSettings { BuildAlreadyCompleted = true, PackageVersion = version });

        await Assert.That(async () => { await module.Execute(context); })
            .Throws<InvalidOperationException>().And.HasMessageContaining("Pipeline:PackageVersion");
        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    [Test]
    [Arguments(null)]
    [Arguments("4.2.4")]
    public async Task Publishing_Validates_The_Prebuild_Version(string? releaseVersion)
    {
        var (module, context) = CreateModule(true, false, releaseVersion, "4.2.3",
            new PipelineSettings { BuildAlreadyCompleted = true, PackageVersion = "4.2.3" });

        await Assert.That(async () => { await module.Execute(context); }).Throws<InvalidOperationException>();
        Mock.Get(context).Verify(x => x.Tools.Get<IGit>(), Times.Never);
    }

    private static (ExposedVersionModule Module, IModuleContext Context) CreateModule(
        bool shouldPublish, bool isAlpha, string? releaseVersion, string computedVersion,
        PipelineSettings? pipelineSettings = null)
    {
        var git = new Mock<IGit> { DefaultValue = DefaultValue.Mock };
        git.Setup(x => x.Versioning.GetVersioningInformationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitVersionInformation
            {
                FullSemVer = computedVersion,
                SemVer = computedVersion.Split('+', 2)[0],
                CommitsSinceVersionSource = 2,
            });
        var context = new Mock<IModuleContext> { DefaultValue = DefaultValue.Mock };
        context.Setup(x => x.Tools.Get<IGit>()).Returns(git.Object);
        var module = new ExposedVersionModule(Microsoft.Extensions.Options.Options.Create(new PublishSettings
        {
            ShouldPublish = shouldPublish,
            IsAlpha = isAlpha,
            ReleaseVersion = releaseVersion,
        }), Microsoft.Extensions.Options.Options.Create(pipelineSettings ?? new PipelineSettings()));
        return (module, context.Object);
    }

    // Exercise the module body independently of its CI capability requirement.
    private class ExposedVersionModule(IOptions<PublishSettings> settings, IOptions<PipelineSettings> pipelineSettings) : NugetVersionGeneratorModule(settings, pipelineSettings)
    {
        public Task<string> Execute(IModuleContext context) => base.ExecuteAsync(context, CancellationToken.None);
    }
}
