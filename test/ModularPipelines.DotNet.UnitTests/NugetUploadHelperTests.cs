using ModularPipelines.Build.Helpers;
using ModularPipelines.Context;
using ModularPipelines.DotNet.Options;
using ModularPipelines.DotNet.Services;
using ModularPipelines.FileSystem;
using ModularPipelines.Options;
using Moq;

namespace ModularPipelines.DotNet.UnitTests;

public class NugetUploadHelperTests
{
    [Test]
    [Arguments(false, true, false)]
    [Arguments(true, true, true)]
    [Arguments(true, false, false)]
    public async Task Pushes_Symbols_Separately_For_Http_Feeds(bool hasSymbols, bool remote, bool pushesSymbols)
    {
        var directory = Directory.CreateTempSubdirectory("nuget upload ");
        try
        {
            var packagePath = Path.Combine(directory.FullName, "Example.1.0.0.nupkg");
            var symbolsPath = Path.ChangeExtension(packagePath, ".snupkg");
            await File.WriteAllTextAsync(packagePath, "package");
            if (hasSymbols)
            {
                await File.WriteAllTextAsync(symbolsPath, "symbols");
            }

            using var cancellation = new CancellationTokenSource();
            var source = remote ? "https://api.nuget.org/v3/index.json" : directory.FullName;
            var pushes = new List<DotNetNuGetPushOptions>();
            var duplicateResult = CommandResult.Ok("Package already exists; skipping duplicate.");
            var nuget = new Mock<IDotNetNuGet>(MockBehavior.Strict);
            nuget.Setup(x => x.PushAsync(It.IsAny<DotNetNuGetPushOptions>(), null, cancellation.Token))
                .Callback<DotNetNuGetPushOptions, CommandExecutionOptions?, CancellationToken>(
                    (options, _, _) => pushes.Add(options))
                .ReturnsAsync(duplicateResult);
            var dotnet = Mock.Of<IDotNet>(x => x.NuGet == nuget.Object);
            var tools = Mock.Of<IToolsContext>(x => x.Get<IDotNet>() == dotnet);
            var context = Mock.Of<IModuleContext>(x => x.Tools == tools);

            var results = await NugetUploadHelper.UploadPackagesAsync(
                context, [new FilePath(packagePath)], source, "test-key", cancellation.Token,
                options => options.NoServiceEndpoint = true);

            var expectedPaths = pushesSymbols ? new[] { packagePath, symbolsPath } : [packagePath];
            await Assert.That(pushes.Select(options => options.PackagePaths.Single()).SequenceEqual(expectedPaths)).IsTrue();
            await Assert.That(pushes[0].NoSymbols == true).IsEqualTo(pushesSymbols);
            if (pushesSymbols)
            {
                await Assert.That(pushes[1].NoSymbols).IsNotEqualTo(true);
            }

            foreach (var options in pushes)
            {
                await Assert.That(options.SkipDuplicate).IsTrue();
                await Assert.That(options.Source).IsEqualTo(source);
                await Assert.That(options.ApiKey).IsEqualTo("test-key");
                await Assert.That(options.NoServiceEndpoint).IsTrue();
            }

            await Assert.That(results.Length).IsEqualTo(expectedPaths.Length);
            await Assert.That(results.All(result => result == duplicateResult)).IsTrue();
            nuget.Verify(x => x.PushAsync(It.IsAny<DotNetNuGetPushOptions>(), null, cancellation.Token), Times.Exactly(expectedPaths.Length));
            nuget.VerifyNoOtherCalls();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
