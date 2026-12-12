using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Context;
using ModularPipelines.Options;
using ModularPipelines.TestHelpers;

namespace ModularPipelines.UnitTests.Commands;

public class CommandTimeoutValidationTests : TestBase
{
    [Test]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), 0L)]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), -2L)]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), 4294967295L)]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), long.MaxValue / TimeSpan.TicksPerMillisecond)]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout), -2L)]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout), 4294967295L)]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout), long.MaxValue / TimeSpan.TicksPerMillisecond)]
    [Arguments(nameof(CommandExecutionOptions.OutputDrainTimeout), -2L)]
    [Arguments(nameof(CommandExecutionOptions.OutputDrainTimeout), 4294967295L)]
    public async Task Invalid_Timeout_Throws_Synchronously_Before_Process_Launch(string optionName, long milliseconds)
    {
        var (command, pipeline) = await GetService<ICommandContext>(null);
        await using var pipelineLifetime = pipeline;
        var options = WithTimeout(new CommandExecutionOptions { InternalDryRun = true }, optionName, TimeSpan.FromMilliseconds(milliseconds));

        // Dry run keeps this process-free even if timeout validation is missing.
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            _ = command.ExecuteCommandLineToolAsync(new CommandLineToolOptions("unused"), options);
        });

        await Assert.That(exception!.ParamName).IsEqualTo(optionName);
    }

    [Test]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), -1L)]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), 10000L)]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout), 4294967294L)]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout), -1L)]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout), 0L)]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout), 4294967294L)]
    [Arguments(nameof(CommandExecutionOptions.OutputDrainTimeout), -1L)]
    [Arguments(nameof(CommandExecutionOptions.OutputDrainTimeout), 0L)]
    [Arguments(nameof(CommandExecutionOptions.OutputDrainTimeout), 4294967294L)]
    public async Task Supported_Timeout_Is_Accepted(string optionName, long milliseconds)
    {
        var (command, pipeline) = await GetService<ICommandContext>(null);
        await using var pipelineLifetime = pipeline;
        var options = WithTimeout(new CommandExecutionOptions { InternalDryRun = true }, optionName, TimeSpan.FromMilliseconds(milliseconds));

        var result = await command.ExecuteCommandLineToolAsync(new CommandLineToolOptions("unused"), options);

        await Assert.That(result.ExitCode).IsEqualTo(0);
    }

    [Test]
    public async Task Null_ExecutionTimeout_Disables_Deadline()
    {
        var (command, pipeline) = await GetService<ICommandContext>(null);
        await using var pipelineLifetime = pipeline;

        var result = await command.ExecuteCommandLineToolAsync(new CommandLineToolOptions("unused"),
            new CommandExecutionOptions { ExecutionTimeout = null, InternalDryRun = true });

        await Assert.That(result.ExitCode).IsEqualTo(0);
    }

    [Test]
    [Arguments(nameof(CommandExecutionOptions.ExecutionTimeout))]
    [Arguments(nameof(CommandExecutionOptions.GracefulShutdownTimeout))]
    [Arguments(nameof(CommandExecutionOptions.OutputDrainTimeout))]
    public async Task Interceptor_Cannot_Introduce_Invalid_Timeout(string optionName)
    {
        var (command, pipeline) = await GetService<ICommandContext>(services =>
            services.AddSingleton<ICommandInterceptor>(new InvalidTimeoutInterceptor(optionName)));
        await using var pipelineLifetime = pipeline;

        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            command.ExecuteCommandLineToolAsync(new CommandLineToolOptions("unused"), new CommandExecutionOptions { InternalDryRun = true }));

        await Assert.That(exception!.ParamName).IsEqualTo(optionName);
    }

    private sealed class InvalidTimeoutInterceptor(string optionName) : ICommandInterceptor
    {
        public ValueTask<CommandResult> InvokeAsync(CommandInvocation invocation, CommandDelegate next, CancellationToken cancellationToken) =>
            next(invocation with
            {
                ExecutionOptions = WithTimeout(invocation.ExecutionOptions, optionName, TimeSpan.MaxValue),
            }, cancellationToken);
    }

    private static CommandExecutionOptions WithTimeout(CommandExecutionOptions options, string optionName, TimeSpan timeout) =>
        optionName switch
        {
            nameof(CommandExecutionOptions.ExecutionTimeout) => options with { ExecutionTimeout = timeout },
            nameof(CommandExecutionOptions.GracefulShutdownTimeout) => options with { GracefulShutdownTimeout = timeout },
            nameof(CommandExecutionOptions.OutputDrainTimeout) => options with { OutputDrainTimeout = timeout },
            _ => throw new ArgumentOutOfRangeException(nameof(optionName)),
        };
}
