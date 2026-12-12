using System.Diagnostics;
using System.Diagnostics.Metrics;
using ModularPipelines.Enums;
using ModularPipelines.Exceptions;
using ModularPipelines.Models;

namespace ModularPipelines.Tracing;

/// <summary>
/// Provides tracing and metrics for pipeline, module, and command execution.
/// </summary>
/// <remarks>
/// This class provides distributed tracing support using System.Diagnostics.Activity,
/// enabling integration with OpenTelemetry and other APM tools.
///
/// Instrumentation uses only BCL <see cref="ActivitySource"/> and <see cref="Meter"/> APIs.
/// Consumers can subscribe directly or use the optional ModularPipelines.OpenTelemetry package.
/// </remarks>
internal static class ModuleActivityTracing
{
    public const string PipelineSourceName = PipelineTelemetry.PipelineSourceName;
    public const string ModuleSourceName = PipelineTelemetry.ModuleSourceName;
    public const string CommandSourceName = PipelineTelemetry.CommandSourceName;
    public const string MeterName = PipelineTelemetry.MeterName;

    public const string PipelineNameTag = PipelineTelemetry.PipelineNameTag;
    public const string PipelineStatusTag = PipelineTelemetry.PipelineStatusTag;

    /// <summary>
    /// Tag key for the module type name.
    /// </summary>
    public const string ModuleTypeTag = PipelineTelemetry.ModuleTypeTag;

    /// <summary>
    /// Tag key for the module type's full name (including namespace).
    /// </summary>
    public const string ModuleTypeFullNameTag = PipelineTelemetry.ModuleTypeFullNameTag;

    /// <summary>
    /// Tag key for the module execution status.
    /// </summary>
    public const string ModuleStatusTag = PipelineTelemetry.ModuleStatusTag;

    /// <summary>
    /// Tag key for the module fingerprint-cache outcome.
    /// </summary>
    public const string ModuleCacheTag = PipelineTelemetry.ModuleCacheTag;

    /// <summary>
    /// Tag key for exception type when a module fails.
    /// </summary>
    public const string ExceptionTypeTag = PipelineTelemetry.ExceptionTypeTag;

    /// <summary>
    /// Tag key for exception message when a module fails.
    /// </summary>
    public const string ExceptionMessageTag = PipelineTelemetry.ExceptionMessageTag;

    public const string CommandToolTag = PipelineTelemetry.CommandToolTag;
    public const string CommandInputTag = PipelineTelemetry.CommandInputTag;
    public const string CommandExitCodeTag = PipelineTelemetry.CommandExitCodeTag;

    public const string ModuleDurationMetric = PipelineTelemetry.ModuleDurationMetric;
    public const string ModulesFailedMetric = PipelineTelemetry.ModulesFailedMetric;
    public const string ModuleRetriesMetric = PipelineTelemetry.ModuleRetriesMetric;
    public const string ModuleCacheHitsMetric = PipelineTelemetry.ModuleCacheHitsMetric;
    public const string ModuleCacheMissesMetric = PipelineTelemetry.ModuleCacheMissesMetric;

    private static readonly string? InstrumentationVersion = typeof(ModuleActivityTracing).Assembly.GetName().Version?.ToString();

    public static readonly Meter TelemetryMeter = new(MeterName, InstrumentationVersion);

    private static readonly Histogram<double> ModuleDuration = TelemetryMeter.CreateHistogram<double>(
        ModuleDurationMetric,
        unit: "s",
        description: "Module execution duration in seconds.");

    private static readonly Counter<long> ModulesFailed = TelemetryMeter.CreateCounter<long>(
        ModulesFailedMetric,
        unit: "{module}",
        description: "Number of failed module executions.");

    private static readonly Counter<long> ModuleRetries = TelemetryMeter.CreateCounter<long>(
        ModuleRetriesMetric,
        unit: "{retry}",
        description: "Number of module retry attempts.");

    private static readonly Counter<long> ModuleCacheHits = TelemetryMeter.CreateCounter<long>(
        ModuleCacheHitsMetric,
        unit: "{hit}",
        description: "Number of module fingerprint-cache hits.");

    private static readonly Counter<long> ModuleCacheMisses = TelemetryMeter.CreateCounter<long>(
        ModuleCacheMissesMetric,
        unit: "{miss}",
        description: "Number of module fingerprint-cache misses.");

    private static readonly Lock ResourceSamplesLock = new();
    private static readonly Dictionary<object, (double Value, long Sequence)> CpuSamples = [];
    private static readonly Dictionary<object, (double Value, long Sequence)> MemorySamples = [];
    private static long _resourceSampleSequence;

    private static readonly ObservableGauge<double> MachineCpuUtilization = TelemetryMeter.CreateObservableGauge(
        PipelineTelemetry.MachineCpuUtilizationMetric,
        () => ObserveMachineUsage(CpuSamples),
        unit: "1",
        description: "Latest machine-wide CPU utilization as a fraction from 0 to 1.");

    private static readonly ObservableGauge<double> MachineMemoryUtilization = TelemetryMeter.CreateObservableGauge(
        PipelineTelemetry.MachineMemoryUtilizationMetric,
        () => ObserveMachineUsage(MemorySamples),
        unit: "1",
        description: "Latest memory utilization as a fraction from 0 to 1. On Linux with cgroup v2, this is the highest fraction of host memory or an eligible cgroup memory limit in use.");

    internal static void RecordMachineUsage(object monitor, double? cpu, double memory)
    {
        lock (ResourceSamplesLock)
        {
            var sequence = ++_resourceSampleSequence;
            MemorySamples[monitor] = (memory, sequence);
            if (cpu is { } cpuUsage)
            {
                CpuSamples[monitor] = (cpuUsage, sequence);
            }
        }
    }

    internal static void RemoveMachineUsage(object monitor)
    {
        lock (ResourceSamplesLock)
        {
            CpuSamples.Remove(monitor);
            MemorySamples.Remove(monitor);
        }
    }

    private static IEnumerable<Measurement<double>> ObserveMachineUsage(
        Dictionary<object, (double Value, long Sequence)> samples)
    {
        lock (ResourceSamplesLock)
        {
            if (samples.Count == 0)
            {
                return [];
            }

            // Concurrent pipelines sample the same machine: emit one untagged time series.
            var (value, _) = samples.Values.MaxBy(static sample => sample.Sequence);
            return [new Measurement<double>(value)];
        }
    }

    public static readonly ActivitySource PipelineSource = new(PipelineSourceName, InstrumentationVersion);

    /// <summary>
    /// The ActivitySource for ModularPipelines module execution.
    /// </summary>
    /// <remarks>
    /// Listeners can subscribe to this source to receive module execution spans.
    /// The source name follows the recommended namespace-based naming convention.
    /// </remarks>
    public static readonly ActivitySource Source = new(
        name: ModuleSourceName,
        version: InstrumentationVersion);

    public static readonly ActivitySource CommandSource = new(CommandSourceName, InstrumentationVersion);

    internal static Activity? StartPipelineActivity(string? pipelineName)
    {
        var activity = PipelineSource.StartActivity("Pipeline.Run", ActivityKind.Internal);
        activity?.SetTag(
            PipelineNameTag,
            string.IsNullOrWhiteSpace(pipelineName) ? "ModularPipelines" : pipelineName);
        return activity;
    }

    internal static void RecordPipelineCompletion(Activity? activity, ModuleStatus status, bool failed)
    {
        activity?.SetTag(PipelineStatusTag, ToTelemetryStatus(status));
        if (failed)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }
    }

    internal static void RecordPipelineFailure(
        Activity? activity,
        Exception exception,
        string obfuscatedMessage)
    {
        var status = exception switch
        {
            PipelineFailedException pipelineFailedException => pipelineFailedException.Summary.Status,
            OperationCanceledException => ModuleStatus.Canceled,
            _ => ModuleStatus.Failed,
        };
        activity?.SetTag(PipelineStatusTag, ToTelemetryStatus(status));
        RecordException(activity, exception, obfuscatedMessage);
    }

    internal static Activity? StartCommandActivity(string tool)
    {
        var activity = CommandSource.StartActivity($"Command.{tool}", ActivityKind.Internal);
        activity?.SetTag(CommandToolTag, tool);
        return activity;
    }

    internal static void RecordCommandInput(Activity? activity, string obfuscatedCommandInput)
    {
        activity?.SetTag(CommandInputTag, obfuscatedCommandInput);
    }

    internal static void RecordCommandResult(Activity? activity, CommandResult result, bool? isSuccess = null)
    {
        activity?.SetTag(CommandExitCodeTag, result.ExitCode);
        if (!(isSuccess ?? result.ExitCode == 0))
        {
            activity?.SetStatus(ActivityStatusCode.Error);
        }
    }

    internal static void RecordCommandFailure(
        Activity? activity,
        Exception exception,
        string obfuscatedMessage)
    {
        if (exception is CommandException commandException)
        {
            activity?.SetTag(CommandExitCodeTag, commandException.Result.ExitCode);
        }

        RecordException(activity, exception, obfuscatedMessage);
    }

    internal static void RecordModuleMetrics(
        Type moduleType,
        ModuleStatus status,
        TimeSpan duration)
    {
        var tags = new TagList
        {
            { ModuleTypeTag, moduleType.Name },
            { ModuleStatusTag, ToTelemetryStatus(status) },
        };

        ModuleDuration.Record(duration.TotalSeconds, tags);
        if (status is ModuleStatus.Failed or ModuleStatus.TimedOut)
        {
            ModulesFailed.Add(1, tags);
        }
    }

    internal static void RecordModuleRetries(Type moduleType, int retryCount)
    {
        if (retryCount <= 0)
        {
            return;
        }

        ModuleRetries.Add(
            retryCount,
            new TagList
            {
                { ModuleTypeTag, moduleType.Name },
            });
    }

    internal static void RecordCacheDisabled(Activity? activity)
    {
        activity?.SetTag(ModuleCacheTag, "disabled");
    }

    internal static void RecordCacheHit(Activity? activity, Type moduleType)
    {
        activity?.SetTag(ModuleCacheTag, "hit");
        ModuleCacheHits.Add(1, CreateModuleIdentityTags(moduleType));
    }

    internal static void RecordCacheMiss(Activity? activity, Type moduleType)
    {
        activity?.SetTag(ModuleCacheTag, "miss");
        ModuleCacheMisses.Add(1, CreateModuleIdentityTags(moduleType));
    }

    /// <summary>
    /// Starts a new Activity for module execution.
    /// </summary>
    /// <param name="moduleType">The type of the module being executed.</param>
    /// <returns>The started Activity, or null if no listeners are registered.</returns>
    public static Activity? StartModuleActivity(Type moduleType)
    {
        var activity = Source.StartActivity(
            name: $"Module.{moduleType.Name}",
            kind: ActivityKind.Internal);

        if (activity is not null)
        {
            activity.SetTag(ModuleTypeTag, moduleType.Name);
            activity.SetTag(ModuleTypeFullNameTag, moduleType.FullName);
        }

        return activity;
    }

    /// <summary>
    /// Records a successful module completion on the activity.
    /// </summary>
    /// <param name="activity">The activity to update.</param>
    public static void RecordSuccess(Activity? activity)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.Succeeded));
    }

    internal static void RecordFailureIgnored(Activity? activity, Exception? exception, string obfuscatedMessage)
    {
        if (exception is not null)
        {
            RecordException(activity, exception, obfuscatedMessage, failed: false);
        }

        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.FailureIgnored));
    }

    internal static void RecordRestoredFromHistory(Activity? activity)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.RestoredFromHistory));
    }

    internal static void RecordRestoredFromCache(Activity? activity)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.RestoredFromCache));
        activity?.SetTag(ModuleCacheTag, "hit");
    }

    internal static void RecordCanceled(Activity? activity)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.Canceled));
        activity?.SetStatus(ActivityStatusCode.Error, "Module execution was canceled");
    }

    internal static void RecordTimedOut(
        Activity? activity,
        Exception exception,
        string obfuscatedMessage)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.TimedOut));
        RecordException(activity, exception, obfuscatedMessage);
    }

    /// <summary>
    /// Records a skipped module on the activity.
    /// </summary>
    /// <param name="activity">The activity to update.</param>
    public static void RecordSkipped(Activity? activity)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.Skipped));
    }

    /// <summary>
    /// Records a failed module execution on the activity.
    /// </summary>
    /// <param name="activity">The activity to update.</param>
    /// <param name="exception">The exception that caused the failure.</param>
    public static void RecordFailure(Activity? activity, Exception exception)
    {
        RecordFailure(activity, exception, "Module execution failed");
    }

    internal static void RecordFailure(
        Activity? activity,
        Exception exception,
        string obfuscatedMessage)
    {
        activity?.SetTag(ModuleStatusTag, ToTelemetryStatus(ModuleStatus.Failed));
        RecordException(activity, exception, obfuscatedMessage);
    }

    /// <summary>
    /// Gets the current module name from the current Activity or AsyncLocal context.
    /// </summary>
    /// <returns>The module name, or null if no module context is available.</returns>
    /// <remarks>
    /// This method first checks the Activity (for OpenTelemetry integration), then falls back
    /// to the AsyncLocal context (AmbientModuleContext) which is always available during module execution.
    /// </remarks>
    public static string? GetCurrentModuleName()
    {
        // First try Activity (for OpenTelemetry integration)
        if (Activity.Current?.GetTagItem(ModuleTypeTag) is string activityModuleName)
        {
            return activityModuleName;
        }

        // Fall back to AsyncLocal context (always available during module execution)
        return AmbientModuleContext.CurrentModuleName;
    }

    /// <summary>
    /// Gets the current Activity ID, if available.
    /// </summary>
    /// <returns>The activity ID, or null if no activity is active.</returns>
    public static string? GetCurrentActivityId()
    {
        return Activity.Current?.Id;
    }

    private static void RecordException(
        Activity? activity,
        Exception exception,
        string obfuscatedMessage,
        bool failed = true)
    {
        if (activity is null)
        {
            return;
        }

        var exceptionType = exception.GetType().FullName;
        var tags = new TagList
        {
            { ExceptionTypeTag, exceptionType },
            { ExceptionMessageTag, obfuscatedMessage },
        };

        // ExceptionRecorder listeners must not receive the original exception or its unmasked diagnostics.
        activity.AddException(new Exception(obfuscatedMessage), tags);
        activity.SetTag(PipelineTelemetry.ErrorTypeTag, exceptionType);
        if (failed)
        {
            activity.SetStatus(ActivityStatusCode.Error, obfuscatedMessage);
        }
    }

    private static string ToTelemetryStatus(ModuleStatus status) => status switch
    {
        ModuleStatus.NotStarted => "not_started",
        ModuleStatus.Running => "running",
        ModuleStatus.Succeeded => "succeeded",
        ModuleStatus.Failed => "failed",
        ModuleStatus.FailureIgnored => "failure_ignored",
        ModuleStatus.Skipped => "skipped",
        ModuleStatus.TimedOut => "timed_out",
        ModuleStatus.Canceled => "canceled",
        ModuleStatus.DependencyFailed => "dependency_failed",
        ModuleStatus.RestoredFromHistory => "restored_from_history",
        ModuleStatus.RestoredFromCache => "restored_from_cache",
        _ => "unknown",
    };

    private static TagList CreateModuleIdentityTags(Type moduleType)
    {
        return new TagList
        {
            { ModuleTypeTag, moduleType.Name },
        };
    }
}
