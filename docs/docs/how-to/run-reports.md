---
title: Run reports and history
---

ModularPipelines can write a schema-versioned JSON report after every pipeline run. Reports contain
pipeline and module statuses, timings, skip reasons, exception details, command counts, execution
metrics, duration changes from the previous retained run, and correlation metadata.

## Write a report

Configure an explicit output path on the pipeline builder:

```csharp
using ModularPipelines;

var builder = Pipeline.CreateBuilder(args);
builder.WriteRunReport("artifacts/run-report.json");
```

CI runs (a detected build system, or a truthy `CI` environment variable) automatically write `artifacts/run-report.json` when no explicit path is set. To
disable that behavior while keeping an explicitly configured path available, set `AutoWriteInCi`:

```csharp
builder.ConfigureOptions(options => options with
{
    RunReport = options.RunReport with
    {
        AutoWriteInCi = false,
    },
});
```

Relative report and history paths are resolved from the Git repository root when it is available.
Outside a Git repository, they are resolved from the pipeline working directory. Within a Git
repository, launching the pipeline from different subdirectories keeps the same storage location.

The current schema version is available as `PipelineRunReport.CurrentSchemaVersion`. The completed
report is also exposed through `PipelineSummary.RunReport`.
After a successful write, an information log records the report's resolved path.

In a distributed run, only the master writes the JSON report or saves run history when the
respective destination is enabled. A completed worker report is available in memory through
`PipelineSummary.RunReport`, even when the worker has a report path or history retention configured.

Each report has a unique `RunId`, `RunCorrelation` metadata for the machine and detected
build system, and the previous run's finish time when it supplies a duration-delta baseline.
Registering the Git or GitHub integration also adds the available commit, branch, and CI run URL.
Correlation strings pass through secret obfuscation before persistence.

## Report schemas and rerun compatibility

The current report schema is v8 (`PipelineRunReport.CurrentSchemaVersion`).

### Schema v8: machine resource usage

Schema v8 adds the optional `PipelineRunReport.ResourceUsage` section with peak and average machine
CPU utilization, peak machine memory utilization, and sustained saturation periods with the modules
running during each period. Saturation can come from utilization meeting or exceeding the configured
threshold or from platform pressure signals. A period's peak is measured utilization and can be below
the configured threshold when pressure signals trigger the period. See
[Machine resource monitoring](./resource-monitoring.md) for platform details.

### Schema v7: stable module identifiers

Module reports expose `ModuleRunReport.ModuleId` using the root `ModularPipelines.ModuleId`
type. Reports retain the JSON field name `moduleTypeName` for readers of older report files;
schema v7 writes the stable identifier used by estimates and distributed execution. Older
supported reports remain readable as history. A duration is reused only when its stored key equals
the new identifier; explicit identifiers and some generic type keys differ from earlier keys.
Use `[ModuleId("build")]` on a module to preserve its key across renames.

### Schema v6: failed-module rerun metadata

Schema v6 introduced failed-module rerun metadata:

- `PipelineRunReport.GraphFingerprint`, which identifies module types, compiled module assemblies,
  result types, and dependency edges for rerun compatibility; and
- `ModuleRunReport.ResultStartTime` and `ResultEndTime`, which retain the original result timestamps,
  including when the current run reuses a result. These are separate from the module's current-run
  `ModuleRunReport.StartTime` and `EndTime` execution timestamps. The current-run timestamps retain
  the JSON field names `start` and `end` for compatibility with older report files.

### Rerun baseline requirements

`--rerun-failed` uses this metadata to match retained reports to typed results from an
`IModuleResultRepository`. Reports contain status and telemetry, not typed result values.
Older supported schemas, including v6, remain queryable as history, but cannot supply a compatible
rerun baseline. A baseline must use the exact current schema (currently v8), the same pipeline
identity, a matching graph fingerprint, and the same set of module identifiers. The graph fingerprint
covers module types, compiled module assemblies, result types, and dependency edges. If no
compatible baseline exists, selected modules execute normally.
See [Rerun Failed Modules](command-line.md#rerun-failed-modules) for repository requirements
and fallback behavior.

## Inspect distributed utilization

Schema v5 adds `PipelineRunReport.Distributed` when the master collected distributed worker
telemetry. It contains:

- each module's worker index, queue-wait time, execution interval, and measured overhead for
  assignment/dependency-result transfer, dependency-result processing, artifact download/upload,
  and result collection;
- each worker's module count, busy and idle durations, and utilization percentage; and
- utilization across the configured worker fleet, including workers that executed no modules.

Worker busy time spans assignment claim through result serialization, so dependency processing and
artifact transfer count as useful worker activity. Module intervals and worker indexes provide the
per-worker timeline. The final console output also calls out fleet idle percentage and the module
with the longest queue wait. Concurrent modules contribute the union of their intervals to worker
busy time, so utilization measures whether a worker is active, not how many of its slots are occupied.

Dependency transfer measures waits for referenced results, including the worker cache; processing
measures deserialization and application separately. Queue wait and result transfer compare master
and worker timestamps and assume synchronized clocks; negative differences are clamped to zero.

## Include module output excerpts

Schema v4 adds the optional per-module `Output` excerpt.
Module output is excluded by default. Opt in when reports need enough output to diagnose recent
failures without opening the full CI log:

```csharp
builder.ConfigureOptions(options => options with
{
    RunReport = options.RunReport with
    {
        IncludeModuleOutput = true,
        MaxOutputBytesPerModule = 8 * 1024,
    },
});
```

Each module gets one shared UTF-8 byte budget across its `stdoutTail` and `stderrTail`; the newest
output wins when the limit is reached. Console error and command-error output is retained in
`stderrTail`, while console output and other module logs are retained in `stdoutTail`. Excerpts are
taken only from secret-masked module buffers and are masked again when the report is created.

## Add correlation metadata

Use `IRunReportEnricher` to add application-specific correlation metadata. Enrichers run when
a JSON report will be written or run history is enabled, so retained reports can include this
metadata even without a separate JSON report file.

```csharp
public sealed class DeploymentRunEnricher : IRunReportEnricher
{
    public ValueTask EnrichAsync(
        RunReportEnrichmentContext context,
        CancellationToken cancellationToken)
    {
        context.GitBranch ??= "deployment";
        return ValueTask.CompletedTask;
    }
}

builder.AddRunReportEnricher<DeploymentRunEnricher>();
```

Enrichers run sequentially in registration order. Use `??=` for fallback metadata so an earlier
value survives. Overwrite an existing value only when the current source is authoritative; later
authoritative enrichers take precedence. The built-in Git enricher fills gaps, while the GitHub
enricher replaces Git values with CI-provided commit and branch metadata when available.

## Local history and deltas

By default, the `IRunHistoryStore` saves reports under `.modularpipelines/run-history` on local and
CI runs, even when JSON report writing is disabled. It retains the latest 20 reports and uses the
newest compatible report to calculate module and total-duration deltas. When a previous duration
exists, the final results table includes a `Δ previous` column. Deltas compare only successful
runs and successful module executions, so failed or timed-out durations do not create false
regressions on a later run. A footer below the table identifies the baseline run by its UTC finish
time.

To attach application-specific metadata to retained reports, see
[Add correlation metadata](#add-correlation-metadata).

Add the default history directory to `.gitignore` if you do not want to commit local run data:

```gitignore
.modularpipelines/run-history/
```

Configure or disable retention with `RunReportOptions`:

```csharp
builder.ConfigureOptions(options => options with
{
    RunReport = options.RunReport with
    {
        HistoryDirectory = "artifacts/run-history",
        HistoryRetention = 10, // Use 0 to disable history.
        GlobalHistoryRetention = 100, // Use 0 for no global limit.
        PipelineIdentity = "release-pipeline",
    },
});
```

History is partitioned by pipeline identity and pruning only removes files owned by the built-in
history store. When `PipelineIdentity` is omitted, Modular Pipelines derives one from the registered
module types; changing only the report path does not fork history. After each save, the default store
applies the per-identity `HistoryRetention` limit, then keeps the newest `GlobalHistoryRetention`
reports across all identities. The global limit supersedes the per-identity limit: a quieter identity
can lose all of its history when newer reports from other identities fill the global pool. Set
`GlobalHistoryRetention` to `0` when every identity must retain its own history, or use stable
pipeline identities and separate history directories for independently bounded histories. A
positive global limit must be at least as large as `HistoryRetention`.

When `RunReport.HistoryRetention` is `0` or `PipelineOptions.DisableModuleCache` is enabled
(including through `--no-cache`), `--rerun-failed` does not reuse successful results. Selected
modules execute normally, subject to module/category filters and skip conditions, even if older
reports and repository results still exist.

Report and history I/O failures are logged as warnings and do not replace a pipeline failure.
Report and history files are published atomically, so cancellation or a failed write cannot replace
a complete report with partial JSON. After each successful history save, the built-in store also
removes atomic-write temporary files older than 24 hours while leaving recent files for concurrent
writers.

Query retained reports newest-first through `IRunHistoryStore`:

```csharp
await foreach (var failedRun in historyStore.GetRunsAsync(new RunHistoryQuery
{
    PipelineIdentity = "release-pipeline",
    MaxRuns = 10,
    Since = DateTimeOffset.UtcNow.AddDays(-30),
    Status = ModuleStatus.Failed,
}, cancellationToken))
{
    // Inspect failedRun.
}
```

`Since` is an inclusive cutoff on each run's start time. A run that started before the cutoff is
excluded even if it completed after the cutoff.

`GetLatestAsync(pipelineIdentity, cancellationToken)` remains available as an extension method over
`GetRunsAsync`. The registered `IRunHistoryReader` provides measured, attributable module-duration
samples from the latest runs:

```csharp
var samples = await historyReader.GetModuleDurationTrendAsync(
    ModuleId.FromType(typeof(MyModule)),
    lastN: 10,
    cancellationToken);
```

Configure `RunReportOptions.PipelineIdentity` before using `IRunHistoryReader`; the reader uses that
identity to select the current pipeline's retained history. Schema-v1 reports remain queryable, but
they have no run ID and are therefore omitted from duration trends.

CI agents are often ephemeral, so restore the history directory from a cache before running the
pipeline. For example, a GitHub Actions workflow can restore the newest cache for its branch and
save the updated history under a run-specific key:

```yaml
- uses: actions/cache@v4
  with:
    path: .modularpipelines/run-history
    key: ${{ runner.os }}-modularpipelines-history-${{ github.ref_name }}-${{ github.run_id }}-${{ github.run_attempt }}
    restore-keys: |
      ${{ runner.os }}-modularpipelines-history-${{ github.ref_name }}-
```

## Custom history stores

Implement `IRunHistoryStore` to keep reports in a database, object store, or another backend, then
register it on the builder:

```csharp
builder.AddRunHistoryStore<MyRunHistoryStore>();
```

The store returns matching reports newest-first and saves the completed current report. Custom
stores own their retention behavior. Members added to `IRunHistoryStore` in future versions will
come with default implementations, so existing stores keep compiling. Module output excerpts are omitted from reports passed to a
custom store because user persistence code can register secrets while saving; the built-in file
store retains the already-masked excerpts.

In v4, custom stores implement `GetRunsAsync(RunHistoryQuery, CancellationToken)`. The former
`GetLatestAsync` interface member is now an extension method, so stores need only implement the
query operation and `SaveAsync`.

## Command resource usage

`CommandResult.TotalProcessorTime` records the direct command process's total CPU time,
and `PeakWorkingSetBytes` records its peak resident memory in bytes. These measurements
exclude child processes started by the command. On Linux and macOS, the measurements
are sampled while the direct process runs. CPU time can omit work after the last sample.
macOS peak working set is the largest observed resident set. Short commands that exit
before a sample can be collected report `null`. Simulated and dry-run results have no
measurements. Resource collection never fails a command.

On Windows, `ProcessTreeTotalProcessorTime` and `PeakProcessTreeCommittedMemoryBytes`
include processes in the command's job. Committed memory measures the job's commit
charge, while working set measures resident memory. If the job still reports active processes
after the command exits, ModularPipelines retries the accounting query for about 100 ms.
If the job reports no active processes during that wait, tree metrics can be recorded.
Both metrics remain `null` if the job still reports active processes when the wait ends
or if whole-tree accounting is otherwise unavailable, including on Linux and macOS.

The JSON run report's `commandResourceUsage` array contains one entry per locally completed
external command, including commands with nonzero exit codes. Each entry contains
`moduleId` (null outside a module), `totalProcessorTime`, `peakWorkingSetBytes`,
`processTreeTotalProcessorTime`, and `peakProcessTreeCommittedMemoryBytes`.
Each module also has its own `commandResourceUsage` array. Command text and environment
variables are excluded. In a distributed run, each worker's per-command measurements stay in
its in-memory report. The master's run-level and per-module `commandResourceUsage` arrays
contain only measurements collected by the master. Canceled executions that do not produce
a command result do not contribute an entry.
