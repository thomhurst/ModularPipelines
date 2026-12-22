using System.Collections.Frozen;
using Kevlar;
using ModularPipelines.Attributes;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Enums;
using ModularPipelines.Models;

namespace ModularPipelines;

/// <summary>
/// Represents the configuration for a module's execution behavior.
/// </summary>
/// <remarks>
/// <para>
/// This class provides a unified, immutable configuration object that controls various aspects
/// of module execution including skip conditions, timeouts, retry policies, failure handling,
/// and scheduling metadata. The public view exposes values and metadata for inspection.
/// Execution delegates, retry machinery, and dependency descriptors remain internal; configure
/// behavior through <see cref="ModuleConfigurationBuilder"/>.
/// </para>
/// </remarks>
public sealed class ModuleConfiguration
{
    internal ModuleConfiguration()
    {
    }

    /// <summary>
    /// Gets the default module configuration with all properties set to their default values.
    /// </summary>
    /// <value>
    /// A <see cref="ModuleConfiguration"/> instance where all nullable properties are null
    /// and <see cref="AlwaysRun"/> is false.
    /// </value>
    internal static ModuleConfiguration Default { get; } = new();

    /// <summary>
    /// Gets the condition that determines whether the module should be skipped.
    /// </summary>
    /// <value>
    /// A function that takes an <see cref="IModuleContext"/> and <see cref="CancellationToken"/>
    /// and returns a <see cref="ValueTask{SkipDecision}"/>,
    /// or null if no skip condition is configured.
    /// </value>
    internal Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>? SkipCondition { get; init; }

    internal Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>>? PlanningSkipCondition { get; init; }

    internal Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>>? SynchronousPlanningSkipCondition { get; init; }

    /// <summary>
    /// Gets the timeout duration for each module execution attempt.
    /// </summary>
    /// <value>
    /// A <see cref="TimeSpan"/> representing the maximum time for each attempt,
    /// or <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> to disable the timeout.
    /// A null value inherits <see cref="Options.PipelineOptions.DefaultModuleTimeout"/>,
    /// which defaults to 30 minutes.
    /// </value>
    public TimeSpan? Timeout { get; internal init; }

    /// <summary>
    /// Gets the condition that determines whether a failure should be ignored.
    /// </summary>
    /// <value>
    /// A function that takes an <see cref="IModuleContext"/>, an <see cref="Exception"/>, and the module's
    /// <see cref="CancellationToken"/>, returning a <see cref="ValueTask{Boolean}"/> indicating whether to
    /// ignore the failure, or null if failures should not be ignored.
    /// </value>
    internal Func<IModuleContext, Exception, CancellationToken, ValueTask<bool>>? IgnoreFailuresCondition { get; init; }

    /// <summary>
    /// Gets a value indicating whether this module should always run,
    /// even if other modules have failed.
    /// </summary>
    /// <value>
    /// true if the module should always run; otherwise, false.
    /// </value>
    public bool AlwaysRun { get; internal init; }

    /// <summary>
    /// Gets the keys that prevent this module from running in parallel with modules using the same keys.
    /// An empty collection prevents all parallel execution; <see langword="null"/> allows parallel execution.
    /// </summary>
    public IReadOnlyList<string>? ParallelConstraintKeys { get; internal init; }

    /// <summary>
    /// Gets the scheduling priority, or <see langword="null"/> to use normal priority.
    /// </summary>
    public ModulePriority? Priority { get; internal init; }

    /// <summary>
    /// Gets the shared parallel limit type, or <see langword="null"/> when no typed limiter is configured.
    /// </summary>
    public Type? ParallelLimiterType => ParallelLimiter?.Type;

    /// <summary>
    /// Gets the named parallel limit key, or <see langword="null"/> when no named limiter is configured.
    /// </summary>
    public string? ParallelLimitKey { get; internal init; }

    // Retain the typed attribute bridge so both configuration paths use static interface dispatch.
    internal ParallelLimiterAttribute? ParallelLimiter { get; init; }

    /// <summary>
    /// Gets the resource-usage hint, or <see langword="null"/> to use the default execution hint.
    /// </summary>
    public ExecutionHint? ExecutionHint { get; internal init; }

    /// <summary>
    /// Gets module tags used by metadata-based dependency selection.
    /// </summary>
    public IReadOnlySet<string> Tags { get; internal init; } = FrozenSet<string>.Empty;

    /// <summary>
    /// Gets the module category used by filtering and metadata-based dependency selection.
    /// </summary>
    public string? Category { get; internal init; }

    /// <summary>
    /// Gets file paths and glob patterns included in the module cache fingerprint.
    /// Patterns prefixed with <c>!</c> are exclusions.
    /// </summary>
    public IReadOnlyList<string> CacheInputPatterns { get; internal init; } = [];

    /// <summary>
    /// Gets explicit values included in the module cache fingerprint.
    /// </summary>
    public IReadOnlyList<string> CacheKeyParts { get; internal init; } = [];

    /// <summary>
    /// Gets environment variable names whose current values are included in the module cache fingerprint.
    /// </summary>
    public IReadOnlyList<string> CacheEnvironmentVariables { get; internal init; } = [];

    /// <summary>
    /// Gets an explicit stable replacement for the module assembly MVID in the cache fingerprint.
    /// </summary>
    /// <remarks>
    /// This value must change whenever the module implementation changes. A null value uses the assembly MVID.
    /// </remarks>
    public string? CacheAssemblyVersionKey { get; internal init; }

    /// <summary>
    /// Gets a value indicating whether fingerprint-based caching is enabled for this module.
    /// </summary>
    /// <remarks>
    /// The fingerprint includes direct dependency results. A dependency's result must change whenever
    /// upstream state relevant to a cached dependent changes; transitive dependencies are not fingerprinted directly.
    /// </remarks>
    public bool CacheEnabled =>
        CacheInputPatterns.Count > 0
        || CacheKeyParts.Count > 0
        || CacheEnvironmentVariables.Count > 0
        || CacheAssemblyVersionKey is not null;

    /// <summary>
    /// Gets dependencies declared through fluent configuration or attributes.
    /// </summary>
    internal IReadOnlyList<DeclaredDependency> Dependencies { get; init; } = [];

    /// <summary>
    /// Gets the standard retry configuration for module execution.
    /// </summary>
    internal ModuleRetryConfiguration? RetryConfiguration { get; init; }

    /// <summary>
    /// Gets the resilience shield factory for module execution.
    /// </summary>
    internal Func<IModuleContext, Shield>? ResilienceShieldFactory { get; init; }
}
