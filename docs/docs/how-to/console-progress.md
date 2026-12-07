---
title: Console Progress
---

# Console Progress

Modular Pipelines shows a progress dialog by default when the host console is interactive.
The dialog shows the progress of running modules and estimates the remaining time.

To hide the dialog even in an interactive terminal, set `Console.ShowProgress` to `false`.
Module log capture and grouping stay active.

```csharp
builder.ConfigureConsole(console => console with { ShowProgress = false });
```

![image](https://github.com/thomhurst/ModularPipelines/assets/30480171/7d85af1e-abfd-40c4-8ef6-5df06baa88d6)

## Long-running module output

Buffered output from modules that are still running is flushed once per minute by default.
This preserves recent diagnostic output if the process is killed before normal pipeline
teardown. Incremental sections use an ellipsis (`…`) because the module has not completed.

Configure a global interval from 1 to 4,294,967,294 milliseconds, inclusive. Setting it to
zero disables time-based flushing. The entry threshold still protects against unbounded buffering:

```csharp
builder.ConfigureConsole(console => console with
{
    ModuleOutputFlushInterval = TimeSpan.FromSeconds(30),
});
```

To keep all output buffered until each module completes, disable both triggers:

```csharp
builder.ConfigureConsole(console => console with
{
    ModuleOutputFlushInterval = TimeSpan.Zero,
    ModuleOutputFlushThreshold = 0,
});
```

`Console.ModuleOutputFlushThreshold` counts entries, not bytes. Its default is 1,000 entries per
module.
