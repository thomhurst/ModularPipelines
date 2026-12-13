---
title: Testing
sidebar_position: 9
---

Install `ModularPipelines.Testing` to execute one module without starting the full
pipeline scheduler:

```bash
dotnet add package ModularPipelines.Testing
```

The test harness uses the normal module execution pipeline, so skip conditions,
timeouts, retries, and direct module hooks behave as they do in a pipeline. It
provides test-safe defaults:

- external commands are intercepted and return a successful result;
- file and directory operations use an isolated in-memory filesystem;
- progress, logos, dependency chains, and result printing are disabled;
- module failures are returned for assertions instead of escaping from the harness.

HTTP requests use the real network by default. Call [`InterceptHttp`](#intercept-http)
to isolate requests and downloads made through the framework's default HTTP client.
Explicitly supplied, named, or directly created clients can still use the real
network; configure their handlers separately.

## Generate a test project

The pipeline template can include a TUnit project that references `ModularPipelines.Testing`:

```bash
dotnet new modularpipeline -n MyPipeline --tests
cd MyPipeline
dotnet run --project Tests/MyPipeline.Tests.csproj
```

Install `ModularPipelines.Templates` first as shown in [Getting started](../getting-started.md).
`--tests` defaults to `false`; enable it to generate `Tests/MyPipeline.Tests.csproj` and
`BuildModuleTests`. The example seeds the restore result, supplies build settings, and inspects
the recorded build command without running a real build.

## Execute a module

Specify the module and result types for strongly typed value access:

```csharp
using ModularPipelines.Testing;

[Test]
public async Task Build_returns_the_artifact()
{
    var run = await ModuleTester.For<BuildModule, BuildArtifact>()
        .ExecuteAsync();

    await Assert.That(run.Value!.Name).IsEqualTo("application.zip");
    await Assert.That(run.Exception).IsNull();
}
```

If only the module type is convenient, use the type-erased overload. `Value` is
then `object?`, while `Result` still contains the full module metadata:

```csharp
var run = await ModuleTester.For<BuildModule>().ExecuteAsync();

var artifact = (BuildArtifact)run.Value!;
```

Both builders are sealed and are created through `ModuleTester.For`; direct
construction and subclassing are not supported. Configuration methods preserve
the concrete builder type, including when shared test helpers use the common base:

```csharp
public static TBuilder WithTestSettings<TModule, TBuilder>(
    this ModuleTestBuilderBase<TModule, TBuilder> builder)
    where TModule : class, IModule
    where TBuilder : ModuleTestBuilderBase<TModule, TBuilder>
    => builder.WithFile("settings.json", "{}");
```

Return `TBuilder` from shared configuration extensions to keep strongly typed
`ExecuteAsync` results available to their callers.

## Seed dependency results

Register a dependency result without executing that dependency:

```csharp
var restoredPackages = CommandResult.Ok("Restore succeeded.");

var run = await ModuleTester.For<BuildModule, BuildArtifact>()
    .WithDependencyResult<RestoreModule, CommandResult>(restoredPackages)
    .ExecuteAsync();
```

The dependency module is registered normally, then its successful result is
completed before the target module starts. Calls such as
`await context.GetModule<RestoreModule>()` therefore receive the seeded value.
If a required dependency has no seeded result, `ExecuteAsync` fails immediately
and names the missing dependency instead of waiting for the module timeout.

Use `WithDependencyFailure<RestoreModule, CommandResult>(exception)` or
`WithSkippedDependency<RestoreModule, CommandResult>("not needed")` to seed other
outcomes. Both register and complete the dependency without executing it. Normal
dependency failure and skip rules still apply. A failed registered dependency
produces `ModuleStatus.DependencyFailed` without executing the target, unless the
target uses `WithAlwaysRun`. A skipped required dependency skips the target,
including an always-run target; a skipped optional dependency does not. Optional
means that registration is optional, so a registered optional dependency's failure
still blocks a target without `WithAlwaysRun`.

## Seed files and configure the pipeline

```csharp
var run = await ModuleTester.For<BuildModule, BuildArtifact>()
    .WithFile("inputs/settings.json", "{\"environment\":\"test\"}")
    .WithFile("inputs/data.bin", new byte[] { 1, 2, 3 })
    .ConfigurePipeline(builder =>
    {
        builder.Configuration["Build:Configuration"] = "Release";
        builder.ConfigureOptions(options => options with
        {
            Concurrency = options.Concurrency with { MaxParallelism = 1 },
        });
    })
    .ExecuteAsync();
```

File paths resolve exactly as `context.Files.GetFile`: relative paths use the
pipeline working directory, and absolute paths retain their location. The harness
creates parent directories and writes seeds before pipeline service initialization,
so initializers registered through `ConfigurePipeline` can read them. Strings use
UTF-8; byte arrays are copied when registered. Repeating the same seed path replaces
its contents. Each execution gets a fresh in-memory provider by default.

To supply your own provider, call `WithService<IFileSystemProvider>(provider)`.
File seeds and module operations both use that provider, which is also returned as
`run.FileSystem`. A supplied provider is shared across runs and may perform real I/O;
use `InMemoryFileSystemProvider` to retain isolation.

`ConfigurePipeline` callbacks run after harness defaults, in registration order,
before `BuildAsync`. They can configure options, configuration, capabilities, and
services through the normal `PipelineBuilder` API. Overrides can replace the
harness's safe defaults, including command interception and console services.

## Seed consumed artifacts

Seed each artifact declared by the module before executing it:

```csharp
var run = await ModuleTester.For<DeployModule, string>()
    .WithDependencyResult<BuildModule, BuildArtifact>(buildArtifact)
    .WithArtifact<BuildModule>("application", "artifact contents")
    .ExecuteAsync();
```

The harness writes a seeded single-file artifact to the declaration's `RestorePath`, using the
artifact name as the file name. Binary contents can be passed as a `byte[]`. A consumed artifact
that was not seeded fails the run before the module body executes.

The isolated harness does not exercise artifact upload/download, archive extraction, or produced
artifact glob matching. Assert files produced through `context.Files` via `run.FileSystem`; use an
integration pipeline test when the artifact transport lifecycle itself is under test.

## Intercept and inspect commands

Commands never start real processes unless you explicitly replace the test
harness behavior. The default interceptor returns `CommandResult.Ok()`.

Provide a handler when a module needs command output:

```csharp
var run = await ModuleTester.For<BuildModule, BuildArtifact>()
    .InterceptCommands(invocation =>
    {
        if (invocation.CommandLine.Tool == "dotnet")
        {
            return CommandResult.Ok("Build succeeded.");
        }

        return CommandResult.Ok();
    })
    .ExecuteAsync();

await Assert.That(run.Commands).Count().IsEqualTo(1);
await Assert.That(run.Commands[0].CommandLine.Arguments)
    .IsEquivalentTo(["build", "--configuration", "Release"]);
```

Each `RecordedCommand` contains the parsed `CommandInvocation` and the simulated
`CommandResult`. This avoids assertions against a quoted display string.
Intercepted exit codes follow `CommandExecutionOptions` normally and throw
`CommandException` when `ThrowOnNonZeroExitCode` is enabled and the exit code is
outside `SuccessExitCodes` (which defaults to `[0]`). See
[Accepted exit codes](custom-commands.md#accepted-exit-codes) to accept additional codes.

Use `CommandResult.Fail(exitCode: 17, standardError: "build failed")` for failed
commands. It defaults to exit code 1 and rejects zero; standard output and standard
error are preserved for assertions.

`ICommandInterceptor` is also a public framework seam: middleware that wraps every
command after it is parsed and before the process starts. Register one with
`builder.AddCommandInterceptor<TInterceptor>()` (adding the same type twice has no
effect) or `builder.AddCommandInterceptor(instance)`. Interceptors run in
registration order, so the first registered one is outermost.

```csharp
public sealed class ForceVerbosityInterceptor : ICommandInterceptor
{
    public async ValueTask<CommandResult> InvokeAsync(
        CommandInvocation invocation,
        CommandDelegate next,
        CancellationToken cancellationToken)
    {
        var changed = invocation with
        {
            CommandLine = new CommandLine(
                invocation.CommandLine.Tool,
                [.. invocation.CommandLine.Arguments, "--verbosity", "minimal"]),
        };

        var result = await next(changed, cancellationToken);
        // Observe or replace the result here.
        return result;
    }
}
```

Call `next` to continue to the next interceptor or the process executor, optionally
with a modified `CommandLine`, `ExecutionOptions`, or `WorkingDirectory`.
`CommandInput` and `EnvironmentVariables` are secret-masked views that the framework
regenerates; change environment variables through `ExecutionOptions`. Return a
result without calling `next` to short-circuit: the framework applies command
metadata, logs it, and throws `CommandException` for an exit code outside
`SuccessExitCodes` when `ThrowOnNonZeroExitCode` is enabled. The execution timeout
starts before the interceptors run and cannot be changed by them.

## Intercept HTTP

HTTP requests are **not intercepted by default**. Without `InterceptHttp`, the
framework's default HTTP client can send real network requests, and
`run.HttpRequests` is empty. An empty recording does not prove that no requests
were sent.

Call `InterceptHttp` to supply responses for requests sent through the framework's
default HTTP client, including downloads. The handler receives the request and its
effective cancellation token and returns a `ValueTask<HttpResponseMessage>`:

```csharp
using System.Net;
using System.Net.Http;
using ModularPipelines;
using ModularPipelines.Testing;

public class FetchReleaseTests
{
    [Test]
    public async Task Fetch_release_uses_the_expected_endpoint()
    {
        var run = await ModuleTester.For<FetchReleaseModule, string>()
            .InterceptHttp((request, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("release-42"),
                });
            })
            .ExecuteAsync();

        await Assert.That(run.Exception).IsNull();
        await Assert.That(run.Value).IsEqualTo("release-42");
        await Assert.That(run.HttpRequests.Count).IsEqualTo(1);
        await Assert.That(run.HttpRequests[0].Method).IsEqualTo(HttpMethod.Get);
        await Assert.That(run.HttpRequests[0].RequestUri)
            .IsEqualTo(new Uri("https://releases.example.test/latest"));
    }
}

public sealed class FetchReleaseModule : Module<string>
{
    protected override async Task<string> ExecuteAsync(
        IModuleContext context, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Get, "https://releases.example.test/latest");
        using var response = await context.Network.Http.SendAsync(request, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }
}
```

`run.HttpRequests` contains snapshots taken before the handler runs, including
headers and buffered request content. These remain readable after the module
disposes its requests, so assertions can inspect `request.Headers` and await
`request.Content!.ReadAsStringAsync()` when the request has a body. HTTP resilience
still applies: each retry attempt that reaches the handler creates another entry.
Return a fresh response for each handler call.

Interception covers only the framework's default HTTP client. Explicitly supplied
`HttpClient` instances, other named clients, and clients created directly by module
code are not intercepted or recorded; configure their handlers separately to avoid
real network calls.

## Use the in-memory filesystem

Files obtained through `context.Files` automatically use the harness filesystem:

```csharp
var run = await ModuleTester.For<ManifestModule, string>()
    .ExecuteAsync();

var manifest = await run.FileSystem.ReadAllTextAsync("/output/manifest.json");
```

`InMemoryFileSystemProvider` implements `IFileSystemProvider`, including file and
directory creation, reads, writes, streams, copies, moves, deletion, enumeration,
path helpers, and metadata (attributes, UTC timestamps, and file length). You can also
construct and register it directly in other tests. `FilePath` and `FolderPath` read and
write metadata through the provider, so an in-memory-backed path never touches the real
filesystem, and `FolderPath.CopyTo(target, preserveTimestamps: true)` copies the in-memory
timestamps.

To write your own provider, implement the primitive members of `IFileSystemProvider`
(`Open`, file and directory management, existence checks, enumeration, and the metadata
getters and setters). The text, bytes, lines, append, `OpenRead`, `Create`, `CopyFile`,
`GetFileLength`, and path-helper members have default implementations built on those
primitives.

During module construction and execution, `new FilePath(...)` and `new FolderPath(...)`
capture the active module’s filesystem provider. With `ModuleTester` defaults, that
provider is the in-memory filesystem. For relative paths, use `context.Files.GetFile`
or `context.Files.GetFolder` to resolve them against the pipeline working directory.
The constructors resolve relative paths against the process working directory.

Outside a provider scope, the constructors use the physical `SystemFileSystemProvider`.
A path keeps the provider it captured. For example, if you create a `FilePath` in test
setup before the module runs and pass it to the module, writes through that path
still go to disk. A path returned by the module keeps its in-memory provider after
the run ends.

## Register constructor services

Generated CLI tool interfaces, such as `IDocker`, provide a seam for mocks in tests.
Their command methods and service properties have no default implementations. A
handwritten fake must implement every member; an omitted member fails at compile
time. Adding a generated command or service property can therefore break a fake
when you update the integration package. These interfaces are not intended as an
extension point for custom CLI implementations.

Prefer `InterceptCommands` when testing modules that use CLI integrations. It lets
the real generated services construct commands while your test controls command
results and inspects `run.Commands`, without maintaining a fake of the tool API.

Use `WithService` for module constructor dependencies:

```csharp
var settings = new BuildSettings { Configuration = "Release" };

var run = await ModuleTester.For<BuildModule, BuildArtifact>()
    .WithService(settings)
    .ExecuteAsync();
```

## Assert skipped and failed runs

The harness configures `ThrowOnPipelineFailure = false`, so failed modules are
returned for assertions. Successful runs expose `ModuleStatus.Succeeded`.

The run object exposes safe outcome properties:

```csharp
var skipped = await ModuleTester.For<OptionalModule, string>().ExecuteAsync();
await Assert.That(skipped.SkipDecision!.Reason).IsEqualTo("Feature disabled");

var failed = await ModuleTester.For<FailingModule, string>().ExecuteAsync();
await Assert.That(failed.Exception).IsTypeOf<InvalidOperationException>();
await Assert.That(failed.Result).IsTypeOf<ModuleResult<string>.Failure>();
```

Use `Result` when assertions need timing, status, or the discriminated result
variant. Use `Value`, `Exception`, and `SkipDecision` for concise safe access.

## Verify a custom distributed coordinator

The `ModularPipelines.Testing` package ships
`ModularPipelines.Testing.Distributed.DistributedCoordinatorContract`. It contains
the shared behavioral checks used for the in-memory, Redis, and SignalR coordinator backends.
Call these asynchronous methods from any test framework; violations throw
`InvalidOperationException`, and timed-out waits fail with `TimeoutException`.

```csharp
using ModularPipelines.Testing.Distributed;

// Your factory supplies a fresh backend with an isolated queue/key namespace.
await using var coordinator = await CreateIsolatedCoordinatorAsync(
    workerTimeout: DistributedCoordinatorContract.LeaseTimeout);
await DistributedCoordinatorContract.EnqueueAndDequeueRoundTripsAsync(coordinator);
```

Run each check with a fresh coordinator and dispose its resources afterward. Checks
cover assignment/result round trips, completion, cancellation, withdrawal, leases,
heartbeats, worker registration, capability matching, and queue ordering. Run all
public asynchronous checks for full coverage; passing one method covers only that
behavior. The factory helpers create sample assignments/results, not backend instances.

Configure lease checks with `LeaseTimeout` (500 ms). Registration, duplicate-worker,
and capability-scarcity checks should use a longer worker timeout, such as 30 seconds,
so workers stay live during the check. For `FinalMetricsKeepRegistrationAfterHeartbeatExpiresAsync`,
configure a short worker lifetime and pass a `heartbeatExpiration` delay longer than
that lifetime. Subscription-based backends can pass `waitUntilReady` to applicable
methods to signal that their pending subscription is installed before publishing.
