using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Build.Helpers;
using ModularPipelines.Extensions;

namespace ModularPipelines.Build.UnitTests;

public class CoordinatorProgressTests
{
    [Test]
    public async Task Pipeline_Reports_Module_Starts_And_Ends()
    {
        var directory = Directory.CreateTempSubdirectory();
        var progressPath = Path.Combine(directory.FullName, "progress");

        try
        {
            var builder = Pipeline.CreateBuilder();
            builder.Services.AddSingleton(new CoordinatorProgress(progressPath));
            builder.AddModuleEventHandler<CoordinatorProgress>();
            builder.AddModule<FirstModule>().AddModule<SecondModule>();

            await using var pipeline = await builder.BuildAsync();
            await pipeline.RunAsync();

            await Assert.That(await File.ReadAllTextAsync(progressPath)).IsEqualTo("2 2");
            await Assert.That(File.Exists(progressPath + ".tmp")).IsFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    public sealed class FirstModule : Module<string>
    {
        protected override Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult("first");
    }

    public sealed class SecondModule : Module<string>
    {
        protected override Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
            => Task.FromResult("second");
    }
}
