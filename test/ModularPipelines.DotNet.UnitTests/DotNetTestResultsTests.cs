using System.IO;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Context;
using ModularPipelines.DotNet.Options;
using ModularPipelines.DotNet.Parsers.Trx;
using ModularPipelines.Exceptions;
using ModularPipelines.Extensions;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.TestHelpers;
using ModularPipelines.TestHelpers.Assertions;
using ModularPipelines.FileSystem;

namespace ModularPipelines.DotNet.UnitTests;

[TUnit.Core.NotInParallel]
public class DotNetTestResultsTests : TestBase
{
    private static readonly FilePath TrxFixture = new(
        Path.Combine(AppContext.BaseDirectory, "Data", "test-results.trx"));

    private class DotNetTestWithFailureModule : Module<CommandResult>
    {
        protected internal override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
        {
            var testProject = TestProjectPaths.TestsForTestsProject;
            var configuration = typeof(DotNetTestResultsTests).Assembly
                .GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;

            return await context.Tools.DotNet.TestAsync(
                new DotNetTestOptions
                {
                    Project = testProject.Path,
                    Configuration = configuration,
                    // The integration project's reference already builds the fixture.
                    NoBuild = true,
                },
                new CommandExecutionOptions
                {
                    WorkingDirectory = testProject.Folder!.Path,
                },
                cancellationToken);
        }
    }

    [Test]
    public async Task Has_Errored()
    {
        var exception = await Assert.ThrowsAsync<ModuleFailedException>(() => RunModule<DotNetTestWithFailureModule>(
            new TestHostSettings
            {
                ClearLogProviders = false,
                CommandLogging = CommandLoggingOptions.Diagnostic,
            }));

        await Assert.That(exception!.InnerException).IsTypeOf<CommandException>();
        var commandException = (CommandException) exception.InnerException!;
        await Assert.That(commandException.Result.ExitCode).IsNotEqualTo(0);
        await Assert.That(commandException.Result.StandardOutput).Contains("This test is meant to fail");
    }

    [Test]
    public async Task Can_Parse_Trx_Manually()
    {
        var parsedResults = new TrxParser().ParseTrxContents(await TrxFixture.ReadAsync());

        await Assert.That(parsedResults.UnitTestResults).Count().IsEqualTo(4);
    }

    [Test]
    public async Task Trx_Helper_Propagates_Read_Cancellation()
    {
        await using var host = await TestPipelineBuilder.Create()
            .AddModule<TrueModule>()
            .BuildAsync();
        await using var scope = host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IPipelineContext>();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            context.Tools.Trx.ParseTrxFileAsync(TrxFixture, cancellation.Token));
    }

    [Test]
    public async Task Can_Parse_Trx_Using_Helper()
    {
        var host = await TestPipelineBuilder.Create()
            .AddModule<TrueModule>()
            .BuildAsync();

        // Get the Trx helper from a pipeline context
        // IPipelineContext is a scoped service, so we need to create a scope
        await using var scope = host.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IPipelineContext>();
        var parsedResults = await context.Tools.Trx.ParseTrxFileAsync(TrxFixture);

        await Assert.That(parsedResults.UnitTestResults).Count().IsEqualTo(4);
    }
}
