using Kevlar;
using ModularPipelines.Attributes;
using ModularPipelines.Caching;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Enums;
using ModularPipelines.Exceptions;
using ModularPipelines.Interfaces;
using ModularPipelines.Models;
using ModularPipelines.Modules;

namespace ModularPipelines;

/// <summary>
/// A fluent builder for creating <see cref="ModuleConfiguration"/> instances.
/// </summary>
/// <remarks>
/// <para>
/// This builder provides a fluent API for configuring module behavior including
/// skip conditions, timeouts, retry policies, failure handling, and scheduling metadata.
/// </para>
/// <para>All methods return the builder instance to support method chaining.</para>
/// </remarks>
/// <example>
/// <code>
/// protected override void Configure(ModuleConfigurationBuilder module) => module
///     .WithRunIf&lt;OnCI&gt;()
///     .WithSkipWhen(_ => someCondition, "Configured skip condition returned true")
///     .WithTimeout(TimeSpan.FromMinutes(5))
///     .WithRetry(3)
///     .WithIgnoreFailures()
///     .WithAlwaysRun();
/// </code>
/// </example>
public sealed class ModuleConfigurationBuilder
{
    private const string DefaultSkipReason = "Skip condition was met";

    private readonly HashSet<string> _tags = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly List<DeclaredDependency> _dependencies = [];
    private readonly List<Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>> _skipConditions = [];
    private readonly List<Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>>> _planningSkipConditions = [];
    private readonly List<Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>> _synchronousPlanningSkipConditions = [];
    private readonly List<string> _cacheInputPatterns = [];
    private readonly List<string> _cacheKeyParts = [];
    private readonly HashSet<string> _cacheEnvironmentVariables = [with(StringComparer.Ordinal)];
    private string? _cacheAssemblyVersionKey;
    private TimeSpan? _timeout;
    private ModuleRetryConfiguration? _retryConfiguration;
    private Func<IModuleContext, Shield>? _resilienceShieldFactory;
    private Func<IModuleContext, Exception, CancellationToken, ValueTask<bool>>? _ignoreFailuresCondition;
    private bool _alwaysRun;
    private bool _hasAsyncSkipCondition;
    private string[]? _parallelConstraintKeys;
    private ParallelLimiterAttribute? _parallelLimiter;
    private string? _parallelLimitKey;
    private ModulePriority? _priority;
    private ExecutionHint? _executionHint;
    private string? _category;

    internal ModuleConfigurationBuilder()
    {
    }

    #region WithSkipWhen Overloads

    /// <summary>
    /// Adds a synchronous skip condition.
    /// </summary>
    /// <param name="condition">A side-effect-free function that receives the module context and returns a <see cref="SkipDecision"/>. It may be evaluated while building a dry-run plan.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Repeated conditions use OR-to-skip semantics. Evaluation stops when a condition returns
    /// <see cref="SkipDecision.Skip(string?)"/>.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipWhen(Func<IModuleContext, SkipDecision> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        var adaptedCondition = AdaptSkipCondition(condition);
        _skipConditions.Add(adaptedCondition);
        _planningSkipConditions.Add(AdaptPlanningSkipCondition(adaptedCondition));
        AddSynchronousPlanningSkipCondition(adaptedCondition);
        return this;
    }

    /// <summary>
    /// Adds a synchronous boolean skip condition that reports a generic skip reason.
    /// </summary>
    /// <param name="condition">A side-effect-free function that receives the module context and returns <see langword="true"/> to skip. It may be evaluated while building a dry-run plan.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// A skipped module reports <c>Skip condition was met</c>. Use
    /// <see cref="WithSkipWhen(Func{IModuleContext, bool}, string)"/> to report a specific reason.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipWhen(Func<IModuleContext, bool> condition)
        => WithSkipWhen(condition, DefaultSkipReason);

    /// <summary>
    /// Adds a synchronous boolean skip condition with a reason.
    /// </summary>
    /// <param name="condition">A side-effect-free function that receives the module context and returns <see langword="true"/> to skip. It may be evaluated while building a dry-run plan.</param>
    /// <param name="reason">The reason reported when <paramref name="condition"/> returns <see langword="true"/>. It must not be blank.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithSkipWhen(Func<IModuleContext, bool> condition, string reason)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return WithSkipWhen(context => SkipDecision.When(condition(context), reason));
    }

    /// <summary>
    /// Adds an asynchronous skip condition.
    /// </summary>
    /// <param name="condition">A side-effect-free function that receives the module context and cancellation token and returns a <see cref="SkipDecision"/>. It may be evaluated while building a dry-run plan.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Repeated conditions use OR-to-skip semantics. Evaluation stops when a condition returns
    /// <see cref="SkipDecision.Skip(string?)"/>.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipWhen(
        Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        _skipConditions.Add(condition);
        _planningSkipConditions.Add(AdaptPlanningSkipCondition(condition));
        _hasAsyncSkipCondition = true;
        return this;
    }

    /// <summary>
    /// Adds an asynchronous boolean skip condition that reports a generic skip reason.
    /// </summary>
    /// <param name="condition">A side-effect-free function that receives the module context and cancellation token and returns <see langword="true"/> to skip. It may be evaluated while building a dry-run plan.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// A skipped module reports <c>Skip condition was met</c>. Use
    /// <see cref="WithSkipWhen(Func{IModuleContext, CancellationToken, ValueTask{bool}}, string)"/> to report a
    /// specific reason.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipWhen(
        Func<IModuleContext, CancellationToken, ValueTask<bool>> condition)
        => WithSkipWhen(condition, DefaultSkipReason);

    /// <summary>
    /// Adds an asynchronous boolean skip condition with a reason.
    /// </summary>
    /// <param name="condition">A side-effect-free function that receives the module context and cancellation token and returns <see langword="true"/> to skip. It may be evaluated while building a dry-run plan.</param>
    /// <param name="reason">The reason reported when <paramref name="condition"/> returns <see langword="true"/>. It must not be blank.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithSkipWhen(
        Func<IModuleContext, CancellationToken, ValueTask<bool>> condition,
        string reason)
    {
        ArgumentNullException.ThrowIfNull(condition);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return WithSkipWhen(async (context, cancellationToken) =>
            SkipDecision.When(await condition(context, cancellationToken).ConfigureAwait(false), reason));
    }

    /// <summary>
    /// Adds a synchronous group of conditions that must all return skip decisions to skip the module.
    /// </summary>
    /// <param name="conditions">Side-effect-free conditions evaluated in registration order with AND-to-skip semantics. They may be evaluated while building a dry-run plan.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Each call adds one AND group. The group composes with other skip conditions using OR-to-skip semantics.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipWhenAll(
        params Func<IModuleContext, SkipDecision>[] conditions)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        ValidateSkipConditionGroup(conditions);

        var adaptedConditions = Array.ConvertAll(conditions, AdaptSkipCondition);
        var composedCondition = ComposeAllSkipConditions(adaptedConditions);
        _skipConditions.Add(composedCondition);
        _planningSkipConditions.Add(ComposeAllPlanningSkipConditions(adaptedConditions));
        AddSynchronousPlanningSkipCondition(composedCondition);
        return this;
    }

    /// <summary>
    /// Adds an asynchronous group of conditions that must all return skip decisions to skip the module.
    /// </summary>
    /// <param name="conditions">Side-effect-free conditions evaluated in registration order with AND-to-skip semantics. They may be evaluated while building a dry-run plan.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Each call adds one AND group. The group composes with other skip conditions using OR-to-skip semantics.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipWhenAll(
        params Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>[] conditions)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        ValidateSkipConditionGroup(conditions);

        _skipConditions.Add(ComposeAllSkipConditions([.. conditions]));
        _planningSkipConditions.Add(ComposeAllPlanningSkipConditions(conditions));
        _hasAsyncSkipCondition = true;
        return this;
    }

    #endregion

    #region Run Conditions

    /// <summary>
    /// Runs the module only when a condition of type <typeparamref name="TCondition"/> is satisfied.
    /// </summary>
    /// <typeparam name="TCondition">The condition type. A new instance is created for each evaluation.</typeparam>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Equivalent to <see cref="RunIfAttribute{T}"/>. Run conditions compose with skip conditions using
    /// OR-to-skip semantics: the module is skipped when any configured condition says so. Conditions that do
    /// not implement <see cref="IPlanningSafe"/> are left unresolved while building a dry-run plan.
    /// </remarks>
    public ModuleConfigurationBuilder WithRunIf<TCondition>()
        where TCondition : IRunCondition, new()
        => AddRunCondition(static () => new TCondition(), typeof(TCondition), ConditionIntent.Run);

    /// <summary>
    /// Runs the module only when <paramref name="condition"/> is satisfied.
    /// </summary>
    /// <param name="condition">The condition to evaluate.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Run conditions compose with skip conditions using OR-to-skip semantics. A condition that does not
    /// implement <see cref="IPlanningSafe"/> is left unresolved while building a dry-run plan.
    /// </remarks>
    public ModuleConfigurationBuilder WithRunIf(IRunCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return AddRunCondition(() => condition, condition.GetType(), ConditionIntent.Run);
    }

    /// <summary>
    /// Skips the module when a condition of type <typeparamref name="TCondition"/> is satisfied.
    /// </summary>
    /// <typeparam name="TCondition">The condition type. A new instance is created for each evaluation.</typeparam>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Equivalent to <see cref="SkipIfAttribute{T}"/>. Conditions that do not implement
    /// <see cref="IPlanningSafe"/> are left unresolved while building a dry-run plan.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipIf<TCondition>()
        where TCondition : IRunCondition, new()
        => AddRunCondition(static () => new TCondition(), typeof(TCondition), ConditionIntent.Skip);

    /// <summary>
    /// Skips the module when <paramref name="condition"/> is satisfied.
    /// </summary>
    /// <param name="condition">The condition to evaluate.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// A condition that does not implement <see cref="IPlanningSafe"/> is left unresolved while building a
    /// dry-run plan.
    /// </remarks>
    public ModuleConfigurationBuilder WithSkipIf(IRunCondition condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        return AddRunCondition(() => condition, condition.GetType(), ConditionIntent.Skip);
    }

    #endregion

    #region Caching

    /// <summary>
    /// Adds files whose contents determine whether this module's cached result is reusable.
    /// </summary>
    /// <param name="patterns">
    /// One or more input file paths or glob patterns. Prefix a pattern with <c>!</c> to exclude it.
    /// </param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Patterns follow the rules of <see cref="CacheInputsAttribute"/> and combine with those the attribute
    /// declares. Exclusions from either source apply to all of the module's inputs.
    /// </remarks>
    public ModuleConfigurationBuilder WithCacheInputs(params string[] patterns)
    {
        CacheInputPattern.ThrowIfInvalid(patterns);
        _cacheInputPatterns.AddRange(patterns);
        return this;
    }

    /// <summary>
    /// Adds an explicit value to this module's cache fingerprint.
    /// </summary>
    /// <param name="value">A stable value representing configuration or another logical input.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithCacheKeyPart(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _cacheKeyParts.Add(value);
        return this;
    }

    /// <summary>
    /// Includes the current value of an environment variable in this module's cache fingerprint.
    /// </summary>
    /// <param name="variableName">The environment variable name.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithCacheEnvironmentVariable(string variableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(variableName);
        _cacheEnvironmentVariables.Add(variableName);
        return this;
    }

    /// <summary>
    /// Replaces the module assembly MVID in this module's cache fingerprint with an explicit stable key.
    /// </summary>
    /// <param name="value">A stable version key that changes whenever the module implementation changes.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Use this when build tooling changes the assembly MVID without changing module behavior.
    /// Reusing a key after changing the module implementation can restore stale cached results.
    /// </remarks>
    public ModuleConfigurationBuilder WithCacheAssemblyVersionKey(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        _cacheAssemblyVersionKey = value;
        return this;
    }

    #endregion

    #region Scheduling and Metadata

    /// <summary>
    /// Prevents this module from running in parallel with any other module.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithNotInParallel()
    {
        _parallelConstraintKeys = [];
        return this;
    }

    /// <summary>
    /// Prevents this module from running in parallel with modules using any matching constraint key.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithNotInParallel(params string[] constraintKeys)
    {
        ArgumentNullException.ThrowIfNull(constraintKeys);

        if (constraintKeys.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Constraint keys cannot be empty or whitespace.", nameof(constraintKeys));
        }

        if (constraintKeys.Length != constraintKeys.Distinct(StringComparer.Ordinal).Count())
        {
            throw new ArgumentException("Duplicate constraint keys are not allowed.", nameof(constraintKeys));
        }

        _parallelConstraintKeys = [.. constraintKeys];
        return this;
    }

    /// <summary>
    /// Sets a shared parallel execution limit for this module.
    /// </summary>
    /// <typeparam name="TParallelLimit">The limit type shared by modules in this pipeline.</typeparam>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Fluent configuration overrides an inherited or directly applied parallel limiter attribute.
    /// The last call to this method or <see cref="WithParallelLimit"/> wins. The limit must be a positive integer.
    /// </remarks>
    public ModuleConfigurationBuilder WithParallelLimiter<TParallelLimit>()
        where TParallelLimit : IParallelLimit
    {
        _parallelLimiter = new ParallelLimiterAttribute<TParallelLimit>();
        _parallelLimitKey = null;
        return this;
    }

    /// <summary>
    /// Selects a named parallel limit from <see cref="Options.ConcurrencyOptions.Limits"/>.
    /// </summary>
    /// <param name="key">The case-sensitive key shared by modules in this pipeline.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Overrides a parallel limiter attribute. The last call to this method or
    /// <see cref="WithParallelLimiter{TParallelLimit}"/> wins. The key must have a configured positive capacity.
    /// </remarks>
    public ModuleConfigurationBuilder WithParallelLimit(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _parallelLimitKey = key;
        _parallelLimiter = null;
        return this;
    }

    /// <summary>
    /// Sets the module scheduling priority.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithPriority(ModulePriority priority)
    {
        _priority = priority;
        return this;
    }

    /// <summary>
    /// Sets the module resource-usage hint.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithExecutionHint(ExecutionHint executionHint)
    {
        _executionHint = executionHint;
        return this;
    }

    /// <summary>
    /// Adds metadata tags to the module.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithTags(params string[] tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        if (tags.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("Tags cannot be empty or whitespace.", nameof(tags));
        }

        _tags.UnionWith(tags);
        return this;
    }

    /// <summary>
    /// Sets the module category.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithCategory(string category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        _category = category;
        return this;
    }

    #endregion

    #region Dependencies

    /// <summary>
    /// Adds a required dependency. The dependency must be registered with the pipeline.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder DependsOn<TModule>()
        where TModule : IModule
        => DependsOn(typeof(TModule));

    /// <summary>
    /// Adds a required dependency. The dependency must be registered with the pipeline.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder DependsOn(Type moduleType)
    {
        ValidateModuleType(moduleType);
        _dependencies.Add(DeclaredDependency.Required(moduleType));
        return this;
    }

    /// <summary>
    /// Adds an optional dependency.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder DependsOnOptional<TModule>()
        where TModule : IModule
        => DependsOnOptional(typeof(TModule));

    /// <summary>
    /// Adds an optional dependency.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder DependsOnOptional(Type moduleType)
    {
        ValidateModuleType(moduleType);
        _dependencies.Add(DeclaredDependency.Optional(moduleType));
        return this;
    }

    /// <summary>
    /// Adds a required dependency when the supplied condition is true.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder DependsOnIf<TModule>(bool condition)
        where TModule : IModule
        => condition ? DependsOn<TModule>() : this;

    /// <summary>
    /// Adds a required dependency when the supplied condition is true.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder DependsOnIf(Type moduleType, bool condition)
        => condition ? DependsOn(moduleType) : this;

    #endregion

    #region WithTimeout

    /// <summary>
    /// Sets the timeout duration for each module execution attempt.
    /// </summary>
    /// <param name="timeout">The maximum duration allowed for each execution attempt.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// When retries are configured, the timeout restarts for every attempt and does not include retry delays.
    /// Pass <see cref="Timeout.InfiniteTimeSpan"/> to disable the pipeline default timeout for this module.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="timeout"/> exceeds 4,294,967,294 milliseconds,
    /// or is zero or negative other than <see cref="Timeout.InfiniteTimeSpan"/>.
    /// </exception>
    public ModuleConfigurationBuilder WithTimeout(TimeSpan timeout)
    {
        if (!Validation.TimeoutValidation.IsValid(timeout))
        {
            throw new ArgumentOutOfRangeException(
                nameof(timeout),
                timeout,
                Validation.TimeoutValidation.GetErrorMessage(nameof(WithTimeout)));
        }

        _timeout = timeout;
        return this;
    }

    #endregion

    #region WithRetry

#pragma warning disable RS0026 // Predicate-first overload preserves existing positional and named null calls.

    /// <summary>
    /// Configures retries with exponential backoff and jitter. Cannot be combined with a custom shield.
    /// </summary>
    /// <param name="count">The number of retry attempts after the initial execution.</param>
    /// <param name="baseDelay">The first exponential-backoff ceiling. Defaults to 100 milliseconds.</param>
    /// <param name="shouldRetry">An optional predicate that selects retryable exceptions.</param>
    /// <param name="maxDelay">The maximum exponential-backoff ceiling. Defaults to 30 seconds. Zero disables backoff.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// Each delay uses equal jitter between half and all of its exponential-backoff ceiling,
    /// capped by <paramref name="maxDelay"/> before jitter.
    /// A null <paramref name="shouldRetry"/> retries every exception handled by the retry engine.
    /// A configured module timeout applies separately to each attempt and does not include these delays.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The retry count, base delay, or maximum delay is negative.</exception>
    /// <exception cref="InvalidOperationException">A custom shield is already configured with WithShield.</exception>
    public ModuleConfigurationBuilder WithRetry(
        int count,
        TimeSpan? baseDelay = null,
        Func<Exception, bool>? shouldRetry = null,
        TimeSpan? maxDelay = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        var retryBaseDelay = baseDelay ?? ModuleRetryConfiguration.DefaultBaseDelay;
        if (retryBaseDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(baseDelay), baseDelay, "The retry base delay cannot be negative.");
        }

        var retryMaxDelay = maxDelay ?? ModuleRetryConfiguration.DefaultMaxDelay;
        if (retryMaxDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDelay), maxDelay, "The retry maximum delay cannot be negative.");
        }

        if (_resilienceShieldFactory is not null)
        {
            throw new InvalidOperationException("WithRetry cannot be combined with WithShield. Configure retries in the custom shield instead.");
        }

        _retryConfiguration = new ModuleRetryConfiguration(count, retryBaseDelay, retryMaxDelay, shouldRetry);
        return this;
    }

    /// <summary>
    /// Configures retries with an asynchronous, context-aware predicate and exponential backoff with jitter.
    /// Cannot be combined with a custom shield.
    /// </summary>
    /// <param name="shouldRetryAsync">
    /// A predicate receiving the module context, exception, one-based failed attempt, and execution cancellation token.
    /// Return true to retry, or false to propagate the original exception.
    /// </param>
    /// <param name="count">The number of retry attempts after the initial execution.</param>
    /// <param name="baseDelay">The first exponential-backoff ceiling. Defaults to 100 milliseconds.</param>
    /// <param name="maxDelay">The maximum exponential-backoff ceiling. Defaults to 30 seconds. Zero disables backoff.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <remarks>
    /// The predicate runs only when retry budget remains, before the retry delay. It can perform asynchronous cleanup.
    /// Its attempt argument equals <see cref="IModuleContext.Attempt"/>. Predicate failures propagate without retrying.
    /// Each delay uses equal jitter between half and all of its exponential-backoff ceiling, capped by maxDelay.
    /// A configured module timeout applies separately to each attempt and excludes the predicate and retry delays.
    /// </remarks>
    /// <exception cref="ArgumentNullException">The predicate is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The retry count, base delay, or maximum delay is negative.</exception>
    /// <exception cref="InvalidOperationException">A custom shield is already configured with WithShield.</exception>
    public ModuleConfigurationBuilder WithRetry(
        Func<IModuleContext, Exception, int, CancellationToken, ValueTask<bool>> shouldRetryAsync,
        int count,
        TimeSpan? baseDelay = null,
        TimeSpan? maxDelay = null)
    {
        ArgumentNullException.ThrowIfNull(shouldRetryAsync);
        WithRetry(count, baseDelay, maxDelay: maxDelay);
        _retryConfiguration = _retryConfiguration! with { ShouldRetryAsync = shouldRetryAsync };
        return this;
    }
#pragma warning restore RS0026

    #endregion

    #region WithShield

    /// <summary>
    /// Sets a custom Kevlar shield for module execution. Cannot be combined with WithRetry.
    /// </summary>
    /// <param name="shield">The Kevlar shield to execute around the module.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">Retries are already configured with WithRetry.</exception>
    public ModuleConfigurationBuilder WithShield(Shield shield)
    {
        ArgumentNullException.ThrowIfNull(shield);
        return SetResilienceShield(_ => shield);
    }

    /// <summary>
    /// Sets a factory that creates a custom Kevlar shield from the module context. Cannot be combined with WithRetry.
    /// </summary>
    /// <param name="factory">The shield factory.</param>
    /// <returns>This builder instance for method chaining.</returns>
    /// <exception cref="InvalidOperationException">Retries are already configured with WithRetry.</exception>
    public ModuleConfigurationBuilder WithShield(Func<IModuleContext, Shield> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        return SetResilienceShield(factory);
    }

    #endregion

    #region WithIgnoreFailures Overloads

    /// <summary>
    /// Configures the module to always ignore failures.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithIgnoreFailures()
    {
        _ignoreFailuresCondition = static (_, _, _) => ValueTask.FromResult(true);
        return this;
    }

    /// <summary>
    /// Configures the module to ignore failures based on a synchronous condition.
    /// </summary>
    /// <param name="condition">A function that takes the module context and exception, returning true if the failure should be ignored.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithIgnoreFailuresWhen(Func<IModuleContext, Exception, bool> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        _ignoreFailuresCondition = (ctx, ex, _) => ValueTask.FromResult(condition(ctx, ex));
        return this;
    }

    /// <summary>
    /// Configures the module to ignore failures based on an asynchronous condition.
    /// </summary>
    /// <param name="condition">An async function that takes the module context, the exception, and the module's cancellation token, returning true if the failure should be ignored.</param>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithIgnoreFailuresWhen(
        Func<IModuleContext, Exception, CancellationToken, ValueTask<bool>> condition)
    {
        ArgumentNullException.ThrowIfNull(condition);
        _ignoreFailuresCondition = condition;
        return this;
    }

    #endregion

    #region WithAlwaysRun

    /// <summary>
    /// Configures the module to always run, even if other modules have failed.
    /// </summary>
    /// <returns>This builder instance for method chaining.</returns>
    public ModuleConfigurationBuilder WithAlwaysRun()
    {
        _alwaysRun = true;
        return this;
    }

    #endregion

    /// <summary>
    /// Builds the <see cref="ModuleConfiguration"/> instance with the configured settings.
    /// </summary>
    /// <returns>A new <see cref="ModuleConfiguration"/> instance.</returns>
    internal ModuleConfiguration Build()
    {
        return new ModuleConfiguration
        {
            SkipCondition = ComposeSkipConditions(),
            PlanningSkipCondition = ComposePlanningSkipConditions(),
            SynchronousPlanningSkipCondition = ComposeSynchronousPlanningSkipConditions(),
            Timeout = _timeout,
            RetryConfiguration = _retryConfiguration,
            ResilienceShieldFactory = _resilienceShieldFactory,
            IgnoreFailuresCondition = _ignoreFailuresCondition,
            AlwaysRun = _alwaysRun,
            ParallelConstraintKeys = _parallelConstraintKeys,
            ParallelLimiter = _parallelLimiter,
            ParallelLimitKey = _parallelLimitKey,
            Priority = _priority,
            ExecutionHint = _executionHint,
            Tags = new HashSet<string>(_tags, StringComparer.OrdinalIgnoreCase),
            Category = _category,
            CacheInputPatterns = [.. _cacheInputPatterns],
            CacheKeyParts = [.. _cacheKeyParts],
            CacheEnvironmentVariables = [.. _cacheEnvironmentVariables],
            CacheAssemblyVersionKey = _cacheAssemblyVersionKey,
            Dependencies = [.. _dependencies],
        };
    }

    private ModuleConfigurationBuilder AddRunCondition(
        Func<IRunCondition> conditionFactory,
        Type conditionType,
        ConditionIntent intent)
    {
        var reason = intent == ConditionIntent.Run
            ? $"RunIf<{conditionType.Name}> not satisfied"
            : $"SkipIf<{conditionType.Name}> returned true";
        async ValueTask<SkipDecision> Condition(IModuleContext context, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var satisfied = await conditionFactory().EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
            return SkipDecision.When(satisfied == (intent == ConditionIntent.Skip), reason);
        }

        _skipConditions.Add(Condition);
        _planningSkipConditions.Add(typeof(IPlanningSafe).IsAssignableFrom(conditionType)
            ? AdaptPlanningSkipCondition(Condition)
            : static (_, _) => ValueTask.FromResult<SkipDecision?>(null));
        _hasAsyncSkipCondition = true;
        return this;
    }

    private ModuleConfigurationBuilder SetResilienceShield(Func<IModuleContext, Shield> factory)
    {
        if (_retryConfiguration is not null)
        {
            throw new InvalidOperationException("WithRetry cannot be combined with WithShield. Configure retries in the custom shield instead.");
        }

        _resilienceShieldFactory = factory;
        return this;
    }

    private Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>? ComposeSkipConditions() =>
        ComposeSkipConditions(_skipConditions);

    private static Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>? ComposeSkipConditions(
        IReadOnlyCollection<Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>> skipConditions)
    {
        if (skipConditions.Count == 0)
        {
            return null;
        }

        var conditions = skipConditions.ToArray();
        return async (context, cancellationToken) =>
        {
            foreach (var condition in conditions)
            {
                var decision = await condition(context, cancellationToken).ConfigureAwait(false);
                if (decision.ShouldSkip)
                {
                    return decision;
                }
            }

            return SkipDecision.DoNotSkip;
        };
    }

    private Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>>? ComposePlanningSkipConditions()
    {
        if (_planningSkipConditions.Count == 0)
        {
            return null;
        }

        var conditions = _planningSkipConditions.ToArray();
        return async (context, cancellationToken) =>
        {
            var hasUnknownDecision = false;
            foreach (var condition in conditions)
            {
                var decision = await condition(context, cancellationToken).ConfigureAwait(false);
                if (decision?.ShouldSkip is true)
                {
                    return decision;
                }

                hasUnknownDecision |= decision is null;
            }

            return hasUnknownDecision ? null : SkipDecision.DoNotSkip;
        };
    }

    private Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>>? ComposeSynchronousPlanningSkipConditions()
    {
        var condition = ComposeSkipConditions(_synchronousPlanningSkipConditions);
        if (condition is null)
        {
            return null;
        }

        var hasAsyncSkipCondition = _hasAsyncSkipCondition;
        return async (context, cancellationToken) =>
        {
            var decision = await condition(context, cancellationToken).ConfigureAwait(false);
            return decision.ShouldSkip || !hasAsyncSkipCondition ? decision : null;
        };
    }

    private void AddSynchronousPlanningSkipCondition(
        Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>> condition)
    {
        _synchronousPlanningSkipConditions.Add(condition);
    }

    private static Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>> ComposeAllSkipConditions(
        IReadOnlyList<Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>> conditions)
    {
        return async (context, cancellationToken) =>
        {
            List<string>? reasons = null;

            foreach (var condition in conditions)
            {
                var decision = await condition(context, cancellationToken).ConfigureAwait(false);
                if (!decision.ShouldSkip)
                {
                    return SkipDecision.DoNotSkip;
                }

                if (!string.IsNullOrWhiteSpace(decision.Reason))
                {
                    (reasons ??= []).Add(decision.Reason);
                }
            }

            return SkipDecision.Skip(reasons is null ? null : string.Join("; ", reasons));
        };
    }

    private static Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>> ComposeAllPlanningSkipConditions(
        IReadOnlyList<Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>>> conditions)
    {
        var planningConditions = conditions.Select(AdaptPlanningSkipCondition).ToArray();
        return async (context, cancellationToken) =>
        {
            List<string>? reasons = null;
            var hasUnknownDecision = false;

            foreach (var condition in planningConditions)
            {
                var decision = await condition(context, cancellationToken).ConfigureAwait(false);
                if (decision is null)
                {
                    hasUnknownDecision = true;
                    continue;
                }

                if (!decision.ShouldSkip)
                {
                    return SkipDecision.DoNotSkip;
                }

                if (!string.IsNullOrWhiteSpace(decision.Reason))
                {
                    (reasons ??= []).Add(decision.Reason);
                }
            }

            return hasUnknownDecision
                ? null
                : SkipDecision.Skip(reasons is null ? null : string.Join("; ", reasons));
        };
    }

    private static Func<IModuleContext, CancellationToken, ValueTask<SkipDecision?>> AdaptPlanningSkipCondition(
        Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>> condition)
    {
        return async (context, cancellationToken) =>
        {
            try
            {
                return await condition(context, cancellationToken).ConfigureAwait(false);
            }
            catch (PlanningModuleResultUnavailableException)
            {
                return null;
            }
        };
    }

    private static Func<IModuleContext, CancellationToken, ValueTask<SkipDecision>> AdaptSkipCondition(
        Func<IModuleContext, SkipDecision> condition)
    {
        return (context, _) => ValueTask.FromResult(condition(context));
    }

    private static void ValidateSkipConditionGroup<TCondition>(TCondition[] conditions)
        where TCondition : Delegate
    {
        if (conditions.Length == 0)
        {
            throw new ArgumentException("At least one skip condition is required.", nameof(conditions));
        }

        if (conditions.Any(static condition => condition is null))
        {
            throw new ArgumentException("Skip conditions cannot contain null values.", nameof(conditions));
        }
    }

    private static void ValidateModuleType(Type moduleType)
    {
        ArgumentNullException.ThrowIfNull(moduleType);

        if (!moduleType.IsAssignableTo(typeof(IModule)))
        {
            throw new InvalidModuleTypeException(moduleType);
        }
    }
}
