using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModularPipelines.Distributed;
using ModularPipelines.Engine.Dependencies;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.Reporting;

namespace ModularPipelines.Validation;

/// <summary>
/// Validates pipeline options configuration.
/// </summary>
internal class OptionsValidator : IOptionsValidator
{
    /// <inheritdoc />
    public int Order => 100;

    /// <inheritdoc />
    public Task<ValidationResult> ValidateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var pipelineOptions = services.GetService<IOptions<PipelineOptions>>()?.Value;
        var result = ValidationResult.Success();
        if (pipelineOptions is not null)
        {
            var (categories, tags) = GetRegisteredMetadata(services);
            result = ValidateOptions(pipelineOptions, categories);
            ValidateTagFilter(pipelineOptions.RunOnlyTags, tags, nameof(PipelineOptions.RunOnlyTags), result);
            ValidateTagFilter(pipelineOptions.IgnoreTags, tags, nameof(PipelineOptions.IgnoreTags), result);
        }

        var distributedOptions = services.GetService<IOptions<DistributedOptions>>()?.Value;
        if (distributedOptions?.MaxParallelism is < 1)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Distributed.MaxParallelism must be at least 1. Current value: {distributedOptions.MaxParallelism}"));
        }

        if (distributedOptions is not null)
        {
            foreach (var failure in Distributed.Configuration.DistributedOptionsValidator.Validate(distributedOptions)
                         .Where(static failure => !failure.StartsWith("Distributed.MaxParallelism", StringComparison.Ordinal)))
            {
                result.AddError(new ValidationError(ValidationErrorCategory.Options, failure));
            }
        }

        return Task.FromResult(result);
    }

    /// <inheritdoc />
    public ValidationResult ValidateOptions(PipelineOptions options)
    {
        var result = new ValidationResult();

        // Validate DefaultRetryCount
        if (options.DefaultRetryCount < 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"DefaultRetryCount cannot be negative. Current value: {options.DefaultRetryCount}"));
        }

        if (!TimeoutValidation.IsValid(options.DefaultModuleTimeout))
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"{TimeoutValidation.GetErrorMessage(nameof(PipelineOptions.DefaultModuleTimeout))} Current value: {options.DefaultModuleTimeout}"));
        }

        if (options.ModuleCancellationGracePeriod < TimeSpan.Zero
            || options.ModuleCancellationGracePeriod > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"ModuleCancellationGracePeriod must be non-negative and no greater than {uint.MaxValue - 1} milliseconds. Current value: {options.ModuleCancellationGracePeriod}"));
        }

        if (!TimeoutValidation.IsValid(options.AlwaysRunProgressTimeout))
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"{TimeoutValidation.GetErrorMessage(nameof(PipelineOptions.AlwaysRunProgressTimeout))} Current value: {options.AlwaysRunProgressTimeout}"));
        }

        ValidateConsoleOptions(options.Console, result);
        ValidateRunReportOptions(options.RunReport, result);
        ValidateConcurrencyOptions(options.Concurrency, result);

        if (options.Http.Timeout is { } httpTimeout
            && (httpTimeout <= TimeSpan.Zero || httpTimeout > TimeoutValidation.MaximumTimeout))
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Http.Timeout must be positive and no greater than {TimeoutValidation.MaximumTimeout.TotalMilliseconds} milliseconds. Current value: {httpTimeout}"));
        }

        ValidateHttpResilienceOptions(options.Http.Resilience, result);

        ValidateCategoryFilters(options, result);

        return result;
    }

    private static void ValidateConsoleOptions(
        PipelineConsoleOptions options,
        ValidationResult result)
    {
        if (options.ModuleOutputFlushInterval < TimeSpan.Zero)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Console.ModuleOutputFlushInterval cannot be negative. Current value: {options.ModuleOutputFlushInterval}"));
        }
        else if (options.ModuleOutputFlushInterval != TimeSpan.Zero
            && options.ModuleOutputFlushInterval < PipelineConsoleOptions.MinimumModuleOutputFlushInterval)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Console.ModuleOutputFlushInterval must be at least {PipelineConsoleOptions.MinimumModuleOutputFlushInterval} when enabled. " +
                $"Current value: {options.ModuleOutputFlushInterval}"));
        }
        else if (options.ModuleOutputFlushInterval > PipelineConsoleOptions.MaximumModuleOutputFlushInterval)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Console.ModuleOutputFlushInterval cannot exceed {PipelineConsoleOptions.MaximumModuleOutputFlushInterval}. " +
                $"Current value: {options.ModuleOutputFlushInterval}"));
        }

        if (options.ModuleOutputFlushThreshold < 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Console.ModuleOutputFlushThreshold cannot be negative. Current value: {options.ModuleOutputFlushThreshold}"));
        }
    }

    private static void ValidateConcurrencyOptions(
        ConcurrencyOptions options,
        ValidationResult result)
    {
        foreach (var (key, limit) in options.Limits)
        {
            if (string.IsNullOrWhiteSpace(key) || limit <= 0)
            {
                result.AddError(new ValidationError(
                    ValidationErrorCategory.Options,
                    $"Concurrency.Limits requires non-blank keys and positive capacities. Key: '{key}', value: {limit}"));
            }
        }

        if (options.MaxParallelism < 1)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Concurrency.MaxParallelism must be at least 1. Current value: {options.MaxParallelism}"));
        }

        if (options.MaxCpuIntensiveModules is <= 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Concurrency.MaxCpuIntensiveModules must be positive or null. Current value: {options.MaxCpuIntensiveModules}"));
        }

        if (options.MaxIoIntensiveModules is <= 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Concurrency.MaxIoIntensiveModules must be positive or null. Current value: {options.MaxIoIntensiveModules}"));
        }

        if (options.NotificationTimeout < TimeSpan.Zero)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Concurrency.NotificationTimeout cannot be negative. Current value: {options.NotificationTimeout}"));
        }
        else if (options.NotificationTimeout.TotalMilliseconds > int.MaxValue)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Concurrency.NotificationTimeout cannot exceed {int.MaxValue} milliseconds. " +
                $"Current value: {options.NotificationTimeout}"));
        }
    }

    private static void ValidateCategoryFilters(
        PipelineOptions options,
        ValidationResult result)
    {
        if (options.RunOnlyCategories is null || options.IgnoreCategories is null)
        {
            return;
        }

        var conflicts = options.RunOnlyCategories
            .Intersect(options.IgnoreCategories, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (conflicts.Count > 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Categories cannot be in both RunOnlyCategories and IgnoreCategories: {string.Join(", ", conflicts)}"));
        }
    }

    private static void ValidateRunReportOptions(
        RunReportOptions options,
        ValidationResult result)
    {
        if (options.HistoryRetention < 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"RunReport.HistoryRetention cannot be negative. Current value: {options.HistoryRetention}"));
        }

        if (options.GlobalHistoryRetention < 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"RunReport.GlobalHistoryRetention cannot be negative. Current value: {options.GlobalHistoryRetention}"));
        }

        if (options.HistoryRetention > 0
            && options.GlobalHistoryRetention > 0
            && options.GlobalHistoryRetention < options.HistoryRetention)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"RunReport.GlobalHistoryRetention ({options.GlobalHistoryRetention}) cannot be lower than " +
                $"RunReport.HistoryRetention ({options.HistoryRetention})."));
        }

        if (options.IncludeModuleOutput && options.MaxOutputBytesPerModule <= 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"RunReport.MaxOutputBytesPerModule must be positive. Current value: {options.MaxOutputBytesPerModule}"));
        }

        if (options.HistoryRetention > 0
            && string.IsNullOrWhiteSpace(options.HistoryDirectory))
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                "RunReport.HistoryDirectory cannot be empty when run history is enabled."));
        }
    }

    private static void ValidateHttpResilienceOptions(
        HttpResilienceOptions? options,
        ValidationResult result)
    {
        if (options is null)
        {
            return;
        }

        if (options.MaxRetryAttempts < 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Http.Resilience.MaxRetryAttempts cannot be negative. Current value: {options.MaxRetryAttempts}"));
        }

        if (options.InitialDelay < TimeSpan.Zero || options.MaxDelay < TimeSpan.Zero)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                "Http resilience delays cannot be negative."));
        }
        else if (options.InitialDelay > options.MaxDelay)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                "Http.Resilience.InitialDelay cannot exceed MaxDelay."));
        }

        if (options.JitterFactor is < 0 or > 1)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                $"Http.Resilience.JitterFactor must be between 0 and 1. Current value: {options.JitterFactor}"));
        }
    }

    /// <inheritdoc />
    public ValidationResult ValidateOptions(
        PipelineOptions options,
        IReadOnlySet<string> registeredCategories)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(registeredCategories);

        var result = ValidateOptions(options);
        var normalizedRegisteredCategories =
            new HashSet<string>(registeredCategories, StringComparer.OrdinalIgnoreCase);
        ValidateRunOnlyCategories(options.RunOnlyCategories, normalizedRegisteredCategories, result);
        ValidateIgnoreCategories(options.IgnoreCategories, normalizedRegisteredCategories, result);
        return result;
    }

    private static (IReadOnlySet<string> Categories, IReadOnlySet<string> Tags) GetRegisteredMetadata(IServiceProvider services)
    {
        var metadataRegistry = services.GetRequiredService<IModuleMetadataRegistry>();
        var registeredCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var registeredTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var module in services.GetServices<IModule>())
        {
            var moduleType = module.GetType();
            metadataRegistry.FinalizeMetadata(moduleType, module);
            if (metadataRegistry.GetCategory(moduleType) is { } category)
            {
                registeredCategories.Add(category);
            }

            registeredTags.UnionWith(metadataRegistry.GetTags(moduleType));
        }

        return (registeredCategories, registeredTags);
    }

    private static void ValidateTagFilter(
        IReadOnlyList<string>? tags,
        IReadOnlySet<string> registeredTags,
        string optionName,
        ValidationResult result)
    {
        var configuredTags = tags?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        var unmatchedTags = configuredTags.Where(tag => !registeredTags.Contains(tag)).ToArray();
        if (unmatchedTags.Length == 0)
        {
            return;
        }

        var message = optionName == nameof(PipelineOptions.RunOnlyTags) && unmatchedTags.Length == configuredTags.Length
            ? "RunOnlyTags would select zero registered modules. No registered module matches: "
            : $"{optionName} contains tags with no registered modules: ";
        result.AddError(new ValidationError(
            ValidationErrorCategory.Options,
            message + string.Join(", ", unmatchedTags)));
    }

    private static void ValidateRunOnlyCategories(
        IReadOnlyList<string>? categories,
        IReadOnlySet<string> registeredCategories,
        ValidationResult result)
    {
        var configuredCategories = categories?
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];
        if (configuredCategories.Length == 0)
        {
            return;
        }

        var unmatchedCategories = configuredCategories
            .Where(category => !registeredCategories.Contains(category))
            .ToArray();

        if (unmatchedCategories.Length == configuredCategories.Length)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                "RunOnlyCategories would select zero registered modules. " +
                $"No registered module matches: {string.Join(", ", unmatchedCategories)}"));
        }
        else if (unmatchedCategories.Length > 0)
        {
            result.AddError(new ValidationError(
                ValidationErrorCategory.Options,
                "RunOnlyCategories contains categories with no registered modules: " +
                string.Join(", ", unmatchedCategories)));
        }
    }

    private static void ValidateIgnoreCategories(
        IReadOnlyList<string>? categories,
        IReadOnlySet<string> registeredCategories,
        ValidationResult result)
    {
        var unmatchedCategories = categories?
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(category => !registeredCategories.Contains(category))
            .ToArray() ?? [];
        if (unmatchedCategories.Length == 0)
        {
            return;
        }

        result.AddError(new ValidationError(
            ValidationErrorCategory.Options,
            "IgnoreCategories contains categories with no registered modules: " +
            string.Join(", ", unmatchedCategories)));
    }
}
