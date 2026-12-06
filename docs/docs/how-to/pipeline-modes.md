---
title: Pipeline Failure Modes
---

# Pipeline Failure Modes

A pipeline has two failure modes:

- `FailFast`
- `ContinueOnFailure`

By default, a pipeline uses `FailFast`. If a module still fails after any applicable
retries and failure handling, the pipeline stops scheduling ordinary work and
requests [cooperative cancellation](./cancellation-tokens.md) of ordinary modules
already running. Running modules need to observe their cancellation tokens to stop
in response.

Use `ContinueOnFailure` to let independent modules finish before the pipeline reports
failures. A module whose required dependency fails does not run unless it is
configured to always run.

Cleanup modules configured with [`WithAlwaysRun()`](./always-run.md) can run during
failure teardown. Fail-fast cancellation does not cancel their execution tokens.
Their own cancellation rules, including configured module timeouts, still apply.

## Example

```csharp
var builder = Pipeline.CreateBuilder(args);

builder
    .AddModule<Module1>()
    .AddModule<Module2>()
    .AddModule<Module3>();

builder.ConfigureOptions(options => options with
{
    FailureMode = FailureMode.ContinueOnFailure,
});

await builder.RunAsync();
```
