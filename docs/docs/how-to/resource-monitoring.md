---
title: Machine resource monitoring
---

# Machine resource monitoring

A pipeline that runs many modules in parallel can use all of the machine's CPU or memory. Every
module then slows down, and a slow module looks the same as an overloaded machine.

ModularPipelines reads machine-wide CPU and memory at startup, then periodically at
`SampleInterval` (one second by default). If monitoring is still active at normal shutdown,
it attempts one final read.

The values cover the whole machine, including the child processes that modules start and anything
else running on it. On Linux with cgroup v2, memory can instead describe the container limit, and
available pressure counters detect stalls. Other platforms use system calls.

Monitoring is on by default on Linux, Windows, and macOS. On other platforms it does nothing.

## Warnings during the run

The pipeline logs a warning that names the running modules when CPU or memory is saturated for
`SustainedSamples` consecutive samples. A sample counts as saturated if utilization is at or above
the resource's threshold or a platform pressure signal indicates saturation. Different samples
in the same streak can qualify in different ways.

The warning names a pressure signal only if the sample that reaches `SustainedSamples` detects
that signal. For example, suppose the CPU threshold is 90% and the warning requires three
consecutive saturated samples. The streak starts at 12% usage with significant CPU throttling.
The next two samples show 95% usage with no stalls or throttling. The third sample logs this warning:

```text
Machine CPU saturation since 14:02:11 (usage now 95%). Running modules: Build.BuildModule, MyPipeline
```

If every sample in the streak meets the utilization threshold and the warning sample detects
no pressure signal, the warning gives the threshold:

```text
Machine CPU usage has been at or above 90% since 14:02:11 (now 98%). Running modules: Build.BuildModule, MyPipeline, Build.TestModule, MyPipeline
```

Warnings and run reports use qualified type names and assembly names to distinguish modules
that share a short name.

On Linux, CPU task stalls or CPU throttling can count toward `SustainedSamples` even below
`CpuThreshold`. A pressure-triggered CPU warning names the signal:

```text
Machine CPU saturation since 14:02:11: Linux task stalls or CPU throttling detected (usage 12%). Running modules: Build.BuildModule, MyPipeline
```

Linux memory task stalls can also count toward `SustainedSamples` when memory utilization is
below `MemoryThreshold`:

```text
Machine memory saturation since 14:02:11: Linux task stalls detected (usage 72%). Running modules: Build.BuildModule, MyPipeline
```

On macOS, [kernel memory pressure](#macos-memory-pressure) can trigger a memory saturation warning
even when memory utilization stays below `MemoryThreshold`.

The monitor logs an information message when it closes a saturation period. A period can end
because monitoring lost measurements. An invalid interval between CPU counter readings closes
any open CPU saturation period and resets the count of consecutive saturated CPU samples.
Memory monitoring can continue with the same reading.

If a periodic read is unavailable or sampling fails with an error, the monitor closes any open
CPU and memory saturation periods and stops sampling for the rest of the run. The pipeline can
continue. The report keeps the measurements collected so far and excludes time after monitoring
stops from the saturation duration.

Each run has one shared cap of 50 warning periods across CPU and memory. Once 50 periods
have triggered warnings, later episodes produce no saturation warning or recorded period.
Periods that already triggered a warning still log a message when they end.

A warning lists modules observed on saturated samples through the sample that triggered it,
including modules observed earlier in the streak. The completed period in the run report can
also list modules first observed on later saturated samples in the same period.
The lists show which modules were running when sampled. They do not identify the cause of the load.

## Results output

The final results output includes one line for the run:

```text
Machine: CPU peak 98%, avg 71%; memory peak 83%; saturated for 2m 10s
```

The results show `saturated for` when the recorded saturation duration is greater than zero.
The duration counts time covered by any recorded period, counting overlapping CPU and memory
periods once. It excludes later episodes that the cap prevented from being recorded.

The saturation total and the duration in each saturation end message use elapsed time.
System clock adjustments do not affect either duration.

## Run report

`PipelineSummary.ResourceUsage` and `PipelineRunReport.ResourceUsage` contain the same figures as
fractions from 0 to 1, plus each saturation period with its start, end, peak, and module names.
See [Run reports and history](./run-reports.md). CPU percentages remain host utilization, even
when container throttling triggers a period; they are not percentages of a container CPU quota.
A period's peak is measured utilization, so pressure-triggered periods can have peaks below the
configured threshold.

The start and end of each period record the system clock in UTC when the monitor observes those
boundaries. If the clock changes during a period, subtracting its start from its end can give a
different duration. A backward adjustment can even make the end appear earlier than the start.

A short run can report CPU utilization before any periodic tick if the startup and shutdown
reads yield a valid CPU counter delta. The total CPU counter must advance, and the idle CPU
counter must stay the same or increase. A run with memory readings but no valid CPU
counter interval reports zero for both `PeakCpu` and `AverageCpu`,
including in the results output. These zeros can indicate missing CPU measurements.
`SampleCount` includes readings without a CPU utilization value, such as the first reading.
The CPU average gives each valid counter interval equal weight, regardless of its length.
For example, a short interval before the final shutdown read contributes as much as a full
periodic interval.

`ResourceUsage` is `null` when monitoring is disabled or unsupported, or when no sample
could be taken.

In a distributed run, the top-level `PipelineRunReport.ResourceUsage` in the master's report
describes the machine on which the master process runs. The report stores machine measurements
separately for each worker in `PipelineRunReport.Distributed.Workers[].ResourceUsage`, with no
fleet-wide aggregate. A worker's value is `null` if its final status provides no measurements,
for example when monitoring is disabled or unsupported, no samples are collected, or an older
worker omits the field.

## Acting on it

If the same modules appear in saturation warnings, restrict how many of them run at once with
`[NotInParallel]`, a parallel limiter, or a lower `Concurrency.MaxParallelism`.
See [Parallelization](./parallelization.md).

## Configuration

```csharp
builder.ConfigureResourceMonitoring(monitoring => monitoring with
{
    SampleInterval = TimeSpan.FromSeconds(2),
    CpuThreshold = 0.95,
    MemoryThreshold = 0.85,
    SustainedSamples = 5,
});
```

| Option | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Whether the machine is sampled. |
| `SampleInterval` | 1 second | Time between periodic reads. Positive intervals must be at least 1 ms and below 4,294,967,295 ms. An out-of-range positive interval logs a warning and skips monitoring for the run. A zero or negative interval disables monitoring. |
| `CpuThreshold` | `0.9` | At or above this fraction of CPU in use, the CPU sample counts as saturated. |
| `MemoryThreshold` | `0.9` | At or above this fraction of memory in use, the memory sample counts as saturated. |
| `SustainedSamples` | `3` | Consecutive saturated samples of the same resource before a warning is logged. Values below 1 act as 1, so the first saturated sample can trigger a warning. A sample can qualify through its utilization threshold, [Linux task stalls or CPU throttling](#linux-containers-and-pressure), or [macOS kernel memory pressure](#macos-memory-pressure). |

To turn monitoring off:

```csharp
builder.ConfigureResourceMonitoring(monitoring => monitoring with { Enabled = false });
```

## Linux containers and pressure

On Linux with cgroup v2, the host or visible cgroup with the highest fraction of memory in use
supplies the reading. Host memory comes from `/proc/meminfo`. The monitor compares the process
cgroup and each visible ancestor using its own `memory.current` and finite `memory.max` at or
below host memory. Cgroup usage includes other processes in that cgroup and excludes reclaimable
file cache (`inactive_file` from `memory.stat`) when available. The monitor skips unlimited,
invalid, or unreadable cgroup limits.

The monitor reads CPU throttling time (`throttled_usec` in `cpu.stat`) from the process cgroup and
every visible ancestor. It reads the `some` stall-time total from `cpu.pressure` and
`memory.pressure` in the process cgroup. If the monitor cannot read a cgroup pressure file, it
uses the corresponding host file (`/proc/pressure/cpu` or `/proc/pressure/memory`). Each pressure
file falls back independently.

An increase in PSI stall time or CPU throttling time must cover at least 10% of the actual
elapsed sample interval to count toward `SustainedSamples`. Each counter source has its own
baseline. Historical totals alone do not trigger warnings. Missing counters are ignored without
disabling ordinary monitoring.

See the kernel documentation for [cgroup v2](https://docs.kernel.org/admin-guide/cgroup-v2.html)
and [pressure stall information](https://docs.kernel.org/accounting/psi.html).

## macOS memory pressure

A kernel memory pressure warning or critical state counts as a saturated memory sample, even below
`MemoryThreshold`. The monitor still requires `SustainedSamples` consecutive saturated samples.
If the kernel pressure reading is unavailable, the monitor uses memory utilization alone.

## Limits

- cgroup v1 limits are not read. CPU percentages always describe the host. Ancestor limits or throttling outside the visible cgroup mount cannot be observed. Ambiguous namespace-root bind mounts are used only when `cgroup.procs` confirms process membership; otherwise monitoring tries another mount or host data.
- In distributed runs, each process samples its own machine. Worker warnings and saturation periods name the modules executing on that worker.
