---
title: Timeouts
---

# Timeouts

Modules have a 30-minute timeout by default. Configure the pipeline default when your workloads need a different limit, or use `Timeout.InfiniteTimeSpan` to disable it:

```csharp
var builder = Pipeline.CreateBuilder();
builder.ConfigureOptions(options => options with
{
    DefaultModuleTimeout = TimeSpan.FromHours(2),
});

// Disable the default. Per-module timeouts still apply.
builder.ConfigureOptions(options => options with
{
    DefaultModuleTimeout = Timeout.InfiniteTimeSpan,
});
```

You can override the pipeline default for one module using `Configure(ModuleConfigurationBuilder)`. Bear in mind some build runners, like GitHub Actions, have their own timeouts, so extending past these won't help.

`AlwaysRun` teardown has a separate 30-second scheduler-progress watchdog. This prevents a
constraint-deferred `AlwaysRun` module from waiting indefinitely for a hung active module, even
when ordinary module timeouts are disabled. Configure it independently when needed:

```csharp
builder.ConfigureOptions(options => options with
{
    AlwaysRunProgressTimeout = TimeSpan.FromMinutes(1),
});
```

Set `AlwaysRunProgressTimeout` to `Timeout.InfiniteTimeSpan` only when an unlimited teardown wait is intentional.
The timeout is one cumulative budget for the entire `AlwaysRun` teardown wait, not a fresh budget
for each retry, so increase it for pipelines whose blocking modules can legitimately run longer.

## Using ModuleConfiguration

```csharp
public class MyModule : Module<CommandResult>
{
    protected override void Configure(ModuleConfigurationBuilder module) => module
        .WithTimeout(TimeSpan.FromSeconds(120));

    protected override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        // Do something - will be canceled after 120 seconds
    }
}
```

The timeout must be positive. Pass `Timeout.InfiniteTimeSpan` to run a module without a timeout even when
the pipeline sets a default timeout; zero and other negative values throw `ArgumentOutOfRangeException`.

`ModuleConfiguration.Timeout` is `null` when the module inherits `PipelineOptions.DefaultModuleTimeout`,
not when timeouts are disabled. An explicit disabled timeout remains `Timeout.InfiniteTimeSpan`
in the built configuration. `DefaultModuleTimeout` and `AlwaysRunProgressTimeout` also require a
positive duration or `Timeout.InfiniteTimeSpan`; zero is rejected.

Finite module and `AlwaysRun` timeouts cannot exceed 4,294,967,294 milliseconds
(about 49.7 days), the maximum supported timer duration. Use `Timeout.InfiniteTimeSpan`
to wait indefinitely instead of `TimeSpan.MaxValue`.

## Command timeouts

`CommandExecutionOptions.ExecutionTimeout` defaults to 30 minutes. Finite values must be
positive and no greater than 4,294,967,294 milliseconds. Set it to `null` or
`Timeout.InfiniteTimeSpan` to disable the command deadline.

On Unix, `CommandExecutionOptions.GracefulShutdownTimeout` controls the wait after a graceful
interrupt before forceful termination. It accepts zero for immediate forceful termination,
a positive duration up to the same timer limit, or `Timeout.InfiniteTimeSpan` to wait
indefinitely for graceful shutdown. Windows always schedules immediate forceful termination.
Both options are validated before launching a process, including on Windows.

### Output drain deadline

`CommandExecutionOptions.OutputDrainTimeout` starts when the process launched by the command
exits. By default, the framework waits up to two seconds for stdout and stderr to reach end of
file (EOF). A descendant can keep either pipe open after the command exits. If the deadline
expires, the framework stops reading and sets `CommandResult.OutputMayBeIncomplete`. The drain
deadline itself leaves descendants running. Finite values from zero through 4,294,967,294
milliseconds are supported. Zero schedules cancellation of pending reads immediately. Set
`OutputDrainTimeout` to `Timeout.InfiniteTimeSpan` to wait for EOF without a drain deadline.

Check the flag before parsing, even when the command exits successfully. If you need complete
stdout, also check for output omitted by the capture limit. This example checks both before
parsing JSON from stdout.

```csharp
if (result.OutputMayBeIncomplete || result.StandardOutputTruncatedCharacters > 0)
{
    throw new InvalidOperationException("Command output may be incomplete.");
}

using var json = System.Text.Json.JsonDocument.Parse(result.StandardOutput);
```

## HTTP request timeouts

`ConfigureHttp` accepts a default timeout greater than zero and up to 4,294,967,294 ms
(about 49.7 days). With the framework's default client, an unset pipeline default
falls back to 100 seconds.
`HttpOptions.Timeout` and `DownloadOptions.Timeout` override that default and accept finite
durations from zero through the same maximum. Zero is an immediate deadline, and
`Timeout.InfiniteTimeSpan` disables the per-operation deadline. If you supply an
`HttpClient`, its own timeout is the fallback and can impose a shorter limit on
the wait for response headers even when you configure an operation timeout.

## Download timeouts

For downloads without an explicit timeout, the pipeline timeout or fallback applies
until the response headers arrive. Reading the response body can continue until it
finishes or the caller cancels. Set a finite `DownloadOptions.Timeout` to apply one
deadline to the request and the body reads.

```csharp
var file = await context.Network.Downloader.DownloadFileAsync(
    new DownloadFileOptions(new Uri("https://example.com/archive.zip"))
    {
        Timeout = TimeSpan.FromMinutes(5),
    },
    cancellationToken);
```

## Combining with Other Behaviors

Timeouts can be combined with other module behaviors:

```csharp
public class ResilientModule : Module<CommandResult>
{
    protected override void Configure(ModuleConfigurationBuilder module) => module
        .WithTimeout(TimeSpan.FromMinutes(5))
        .WithRetry(3)  // Retry if timeout or other failure occurs
        .WithIgnoreFailures(); // Don't fail the pipeline if module times out

    protected override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        // Long-running operation with timeout protection
    }
}
```

## Timeout Behavior

Timeouts apply to each execution attempt. With retries enabled, every attempt receives the full
timeout and retry backoff delays do not consume it. A module configured with a five-minute timeout
and three retries can therefore spend up to five minutes in each of its four attempts, plus retry
delays.

When a timeout occurs:

- The engine cancels the `CancellationToken` passed to `ExecuteAsync` and waits up to one second
  for the attempt to stop.
- The engine treats the attempt as a failure with a `ModuleTimeoutException`. If the attempt stops
  within that second, the retry policy can retry it. If the attempt is still running after one
  second, the engine skips retries to avoid concurrent executions of the same module instance.
- If `WithIgnoreFailures()` is configured, the pipeline will continue despite the timeout.

`PipelineOptions.ModuleCancellationGracePeriod` controls how long the engine waits for a running
module to finish cleanup after pipeline cancellation. It defaults to 30 seconds. The one-second
wait after a module timeout is fixed.
