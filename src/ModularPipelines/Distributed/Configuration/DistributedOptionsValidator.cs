using ModularPipelines.Validation;

namespace ModularPipelines.Distributed.Configuration;

/// <summary>
/// Validates artifact options in all modes and execution options when distributed mode is enabled.
/// Pipeline validation reports the failures, and the distributed execution backend refuses to start with them.
/// </summary>
internal static class DistributedOptionsValidator
{
    public static IReadOnlyList<string> Validate(DistributedOptions options)
    {
        var failures = new List<string>();
        if (!Enum.IsDefined(options.ArtifactCompressionLevel))
        {
            failures.Add("Distributed.ArtifactCompressionLevel must be a defined CompressionLevel value.");
        }

        if (!options.Enabled)
        {
            return failures;
        }

        ValidateExecutionOptions(options, failures);
        return failures;
    }

    private static void ValidateExecutionOptions(DistributedOptions options, List<string> failures)
    {
        if (options.TotalInstances < 1)
        {
            failures.Add("Distributed.TotalInstances must be at least 1.");
        }

        if (options.InstanceIndex < 0 || options.InstanceIndex >= options.TotalInstances)
        {
            failures.Add(
                $"Distributed.InstanceIndex ({options.InstanceIndex}) must be at least zero and less than "
                + $"Distributed.TotalInstances ({options.TotalInstances}).");
        }

        if (options.MaxParallelism is < 1)
        {
            failures.Add("Distributed.MaxParallelism must be at least 1 when set.");
        }

        var expectedWorkers = Math.Max(0, options.TotalInstances - 1);
        if (options.MinimumWorkerCount < 0 || options.MinimumWorkerCount > expectedWorkers)
        {
            failures.Add(
                $"Distributed.MinimumWorkerCount must be between zero and {expectedWorkers} "
                + "for the configured total instance count.");
        }

        ValidateTimeoutOptions(options, failures);

        if (options.MaxModuleLeaseExpirations < 1)
        {
            failures.Add("Distributed.MaxModuleLeaseExpirations must be at least 1.");
        }

        if (!Enum.IsDefined(options.RunCleanup))
        {
            failures.Add("Distributed.RunCleanup must be a defined DistributedRunCleanupPolicy value.");
        }

        if (options.RunCleanupTimeout <= TimeSpan.Zero || options.RunCleanupTimeout > TimeoutValidation.MaximumTimeout)
        {
            failures.Add(
                "Distributed.RunCleanupTimeout must be positive and no greater than "
                + $"{TimeoutValidation.MaximumTimeout.TotalMilliseconds} milliseconds.");
        }
    }

    private static void ValidateTimeoutOptions(DistributedOptions options, List<string> failures)
    {
        if (options.WorkerHeartbeatInterval <= TimeSpan.Zero)
        {
            failures.Add("Distributed.WorkerHeartbeatInterval must be positive.");
        }

        if (options.WorkerTimeout <= options.WorkerHeartbeatInterval)
        {
            failures.Add(
                $"Distributed.WorkerTimeout must exceed {nameof(DistributedOptions.WorkerHeartbeatInterval)}.");
        }

        if (options.MasterTimeout <= options.WorkerHeartbeatInterval)
        {
            failures.Add(
                $"Distributed.MasterTimeout must exceed {nameof(DistributedOptions.WorkerHeartbeatInterval)}.");
        }

        ValidateTimerUpperBound(options.WorkerHeartbeatInterval, nameof(DistributedOptions.WorkerHeartbeatInterval), failures);
        ValidateTimerUpperBound(options.WorkerTimeout, nameof(DistributedOptions.WorkerTimeout), failures);
        ValidateTimerUpperBound(options.MasterTimeout, nameof(DistributedOptions.MasterTimeout), failures);

        if (options.WorkerRegistrationTimeout < TimeSpan.Zero)
        {
            failures.Add("Distributed.WorkerRegistrationTimeout cannot be negative.");
        }

        if (!TimeoutValidation.IsValid(options.ModuleResultTimeout))
        {
            failures.Add(TimeoutValidation.GetErrorMessage("Distributed.ModuleResultTimeout"));
        }
    }

    private static void ValidateTimerUpperBound(TimeSpan duration, string optionName, List<string> failures)
    {
        if (duration > TimeoutValidation.MaximumTimeout)
        {
            failures.Add(
                $"Distributed.{optionName} must be no greater than {TimeoutValidation.MaximumTimeout.TotalMilliseconds} milliseconds.");
        }
    }
}
