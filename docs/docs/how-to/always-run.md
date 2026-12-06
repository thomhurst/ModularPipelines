---
title: Always Run
---

# Always Run

## Module Run Types

By default, modules only run if their dependencies succeed. If a dependency fails, the module waiting will not start and will abort.

Use `WithAlwaysRun()` to allow a cleanup module to run even if a dependency fails.
The cleanup module's own [skip conditions](./skipping.md) still apply. If a condition skips the module, its cleanup code does not run.

## Using ModuleConfiguration

```csharp
public class CleanupModule : Module<CommandResult>
{
    protected override void Configure(ModuleConfigurationBuilder module) => module
        .WithAlwaysRun();

    protected override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        // Clean up resources, even after a dependency fails, if this module is not skipped
    }
}
```

## Combining with Other Behaviors

Always run can be combined with other module behaviors:

```csharp
[DependsOn<BuildModule>]
[DependsOn<TestModule>]
public class CleanupModule : Module<CommandResult>
{
    protected override void Configure(ModuleConfigurationBuilder module) => module
        .WithAlwaysRun()
        .WithIgnoreFailures()  // Don't fail the pipeline if cleanup fails
        .WithTimeout(TimeSpan.FromMinutes(5));

    protected override async Task<CommandResult> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken)
    {
        // Clean up resources, even if Build or Test failed, if this module is not skipped
        // Won't fail the pipeline even if cleanup itself fails
    }
}
```

## Use Cases

Common scenarios for `WithAlwaysRun()`:
- **Resource cleanup**: Deleting temporary files, stopping services
- **Notifications**: Sending pipeline status notifications
- **Logging**: Final summary logging regardless of pipeline outcome
- **State reset**: Resetting environment state after tests
