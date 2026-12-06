using ModularPipelines.Reporting;
using ModularPipelines.Events;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModularPipelines.Attributes;
using ModularPipelines;
using ModularPipelines.Configuration;
using ModularPipelines.Context;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Attributes;
using ModularPipelines.Engine.Dependencies;
using ModularPipelines.Enums;
using ModularPipelines.Exceptions;
using ModularPipelines.Extensions;
using ModularPipelines.Interfaces;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.Options;
using ModularPipelines.TestHelpers;

namespace ModularPipelines.UnitTests.Engine;

[TUnit.Core.NotInParallel]
public class DependencyGraphExporterTests
{
    private static int _executions;
    private static int _asyncSkipConditionEvaluations;
    private static bool _startupConditionEnabled;
    private static bool _startupDependencyEnabled;
    private static bool _startupConfigurationEnabled;
    private static int _planningActivations;
    private static int _planningDisposals;
    private static int _planningRegistrationEvents;
    private static int _unsafeRegistrationConstructions;
    private static int _directModuleActivations;
    private static CancellationTokenSource? _planningCancellation;
    private static readonly object DependencySentinel = new();
    private static bool _externalConfigurationIncludesDependency;
    private static int _customPlanningAttributeEvaluations;
    private static int _globalConfigurationMutations;
    private static int _constructorConfigurationMutations;
    private static int _deferredConditionAttributeConstructions;
    private static int _deferredGroupedConditionAttributeConstructions;
    private static int _deferredConditionLogicReads;
    private static int _planningCompanionAttributeConstructions;
    private static int _planningPresenceAttributeConstructions;
    private static int _staticPlanningSkipEvaluations;
    private static int _planningCallbackConstructorMutations;
    private static int _customDependencyAttributeConstructions;
    private static int _customDependencyPredicateEvaluations;
    private static int _planningTargetAttributeConstructions;
    private static int _singleUseConfigurationCalls;

    private sealed class ConstructorMutationState
    {
        public int Activations { get; set; }
    }

    private sealed class ConstructorMutatingModule : Module<int>
    {
        private readonly ConstructorMutationState _state;

        public ConstructorMutatingModule(ConstructorMutationState state)
        {
            _state = state;
            _state.Activations++;
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_state.Activations);
    }

    public class SummaryIdentityModuleBase : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(GetType().Assembly.GetName().Name ?? string.Empty);
    }

    private sealed class DependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("dependency");
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class AddRegistrationDependencyAttribute(Type dependencyType)
        : Attribute, IModuleRegistrationHandler, IPlanningSafe
    {
        public Task OnRegistrationAsync(IModuleRegistrationContext context, CancellationToken cancellationToken)
        {
            context.AddDependency(dependencyType);
            return Task.CompletedTask;
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class PlanningCompanionAttribute : Attribute
    {
        public PlanningCompanionAttribute()
        {
            Interlocked.Increment(ref _planningCompanionAttributeConstructions);
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class AddDependencyWhenCompanionPresentAttribute(Type dependencyType)
        : Attribute, IModuleRegistrationHandler, IPlanningSafe
    {
        public Task OnRegistrationAsync(IModuleRegistrationContext context, CancellationToken cancellationToken)
        {
            if (context.ModuleAttributes.Any(static attribute => attribute is PlanningCompanionAttribute))
            {
                context.AddDependency(dependencyType);
            }

            return Task.CompletedTask;
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class PlanningPresenceAttribute : Attribute
    {
        public PlanningPresenceAttribute()
        {
            Interlocked.Increment(ref _planningPresenceAttributeConstructions);
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class AddStartupDependencyAttribute(Type dependencyType)
        : Attribute, IModuleRegistrationHandler
    {
        public Task OnRegistrationAsync(IModuleRegistrationContext context, CancellationToken cancellationToken)
        {
            if (_startupDependencyEnabled)
            {
                context.AddDependency(dependencyType);
            }

            return Task.CompletedTask;
        }
    }

    private sealed class UnregisteredModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("unregistered");
    }

    [AddRegistrationDependency(typeof(UnregisteredModule))]
    private sealed class InvalidDynamicDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("invalid");
    }

    [AddRegistrationDependency(typeof(DependencyModule))]
    private sealed class DynamicDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("dynamic");
    }

    [PlanningCompanion]
    [AddDependencyWhenCompanionPresent(typeof(DependencyModule))]
    private sealed class CompanionAwareDynamicDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("companion-aware");
    }

    [PlanningPresence]
    private sealed class PresenceDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("presence-dependency");
    }

    [DependsOnModulesWithAttribute<PlanningPresenceAttribute>]
    private sealed class AttributePresenceConsumerModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("attribute-presence-consumer");
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class StatefulPlanningTargetAttribute : Attribute
    {
        public StatefulPlanningTargetAttribute() =>
            Interlocked.Increment(ref _planningTargetAttributeConstructions);
    }

    [StatefulPlanningTarget]
    private sealed class StatefulPlanningTargetModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("stateful-target");
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class PlanningAttributeValueSelectorAttribute : DependsOnBaseAttribute, IPlanningSafe
    {
        public override bool ShouldDependOn(Type candidateModule, IDependencyContext context) =>
            context.GetAttribute<StatefulPlanningTargetAttribute>(candidateModule) is not null;
    }

    [PlanningAttributeValueSelector]
    private sealed class PlanningAttributeValueConsumerModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("attribute-value-consumer");
    }

    private sealed class OptionalPlanningDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("optional-dependency");
    }

    private sealed class OptionalLookupPlanningSkipModule : Module<string>
    {
        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new OptionalLookupPlanningSkipModule();

        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(context =>
                context.GetModuleIfRegistered<OptionalPlanningDependencyModule>() is null
                    ? SkipDecision.DoNotSkip
                    : SkipDecision.Skip("Runtime dependency was exposed during planning"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("optional-lookup");
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class RuntimeDependencyPredicateAttribute : DependsOnBaseAttribute
    {
        public RuntimeDependencyPredicateAttribute() =>
            Interlocked.Increment(ref _customDependencyAttributeConstructions);

        public override bool ShouldDependOn(Type candidateModule, IDependencyContext context)
        {
            Interlocked.Increment(ref _customDependencyPredicateEvaluations);
            return candidateModule == typeof(DependencyModule);
        }
    }

    [RuntimeDependencyPredicate]
    private sealed class RuntimePredicateConsumerModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("runtime-predicate-consumer");
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class PlanningSafeDependencySelectorAttribute : DependsOnBaseAttribute, IPlanningSafe
    {
        public override bool ShouldDependOn(Type candidateModule, IDependencyContext context) =>
            candidateModule == typeof(DependencyModule);
    }

    [PlanningSafeDependencySelector]
    private sealed class PlanningSafeSelectorConsumerModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("planning-safe-selector-consumer");
    }

    private sealed class HistoricalDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("History should satisfy this module.");
    }

    [ProducesArtifact("graph-output", "graph-output.txt")]
    private sealed class HistoricalArtifactProducerModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Graph export must not execute modules.");
    }

    [ModularPipelines.DependsOn<HistoricalArtifactProducerModule>]
    [ConsumesArtifact(typeof(HistoricalArtifactProducerModule), "graph-output")]
    private sealed class HistoricalArtifactConsumerModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Graph export must not execute modules.");
    }

    [ModularPipelines.DependsOn<HistoricalArtifactProducerModule>]
    [ConsumesArtifact(typeof(HistoricalArtifactProducerModule), "graph-output")]
    private sealed class AsyncHistoricalArtifactConsumerModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(async (_, _) =>
            {
                Interlocked.Increment(ref _asyncSkipConditionEvaluations);
                await Task.Yield();
                return SkipDecision.DoNotSkip;
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Graph export must not execute modules.");
    }

    [AsyncPlanningCondition]
    [ModularPipelines.DependsOn<HistoricalArtifactProducerModule>]
    [ConsumesArtifact(typeof(HistoricalArtifactProducerModule), "graph-output")]
    private sealed class SynchronouslySkippedArtifactConsumerModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => SkipDecision.Skip("consumer is synchronously skipped"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Graph export must not execute modules.");
    }

    [ModularPipelines.DependsOn<HistoricalDependencyModule>]
    private sealed class HistoricalDependentModule : Module<string>
    {
        protected internal override async Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            var dependency = await context.GetModule<HistoricalDependencyModule>();
            return dependency.ValueOrDefault ?? string.Empty;
        }
    }

    [AddRegistrationDependency(typeof(UnregisteredModule))]
    private sealed class InvalidSkippedDynamicDependencyModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => SkipDecision.Skip("configured skip"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("invalid-skipped");
    }

    [ModuleCategory("build\r\nrelease")]
    private sealed class LineBreakCategoryModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("line-break");
    }

    [ModuleCategory("build\r\n```\r\nrelease")]
    private sealed class MarkdownFenceCategoryModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("markdown-fence");
    }

    [ModularPipelines.DependsOnAttribute<DependencyModule>]
    [ModuleCategory(@"build C:\new")]
    private sealed class TargetModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("target");
        }
    }

    private sealed class SkippedModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("skipped");
        }
    }

    private sealed class NeverRunCondition : IRunCondition, IPlanningSafe
    {
        public Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    private sealed class ExecutionMutatingModule : Module<string>
    {
        public int Executions { get; private set; }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Executions++;
            return Task.FromResult<string>("executed");
        }
    }

    private sealed class AlwaysSkipCondition : IRunCondition, IPlanningSafe
    {
        public Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    private sealed class StartupStateCondition : IRunCondition, IPlanningSafe
    {
        public Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) =>
            Task.FromResult(_startupConditionEnabled);
    }

    private sealed class EnableStartupConditionHook : IPipelineEventHandler
    {
        public Task OnPipelineStartAsync(IPipelineContext context, CancellationToken cancellationToken)
        {
            _startupConditionEnabled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class EnableStartupDependencyHook : IPipelineEventHandler
    {
        public Task OnPipelineStartAsync(IPipelineContext context, CancellationToken cancellationToken)
        {
            _startupDependencyEnabled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class EnableStartupConfigurationHook : IPipelineEventHandler
    {
        public Task OnPipelineStartAsync(IPipelineContext context, CancellationToken cancellationToken)
        {
            _startupConfigurationEnabled = true;
            return Task.CompletedTask;
        }
    }

    private sealed class PlanningCategoryModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithCategory("planning");

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("planning-category");
    }

    private sealed class MutableConfigurationStateModule : Module<string>
    {
        private readonly List<string> _configurationCalls = [];

        public int ConfigurationCallCount => _configurationCalls.Count;

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new MutableConfigurationStateModule();

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            _configurationCalls.Add("configured");
            if (_configurationCalls.Count > 1)
            {
                throw new InvalidOperationException("Mutable configuration state was shared.");
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("mutable-state");
    }

    private sealed class ConfigurationMutationCounter
    {
        public int Activations { get; set; }

        public int Count { get; set; }
    }

    private sealed class GlobalConfigurationMutationModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => CreateConfiguration();

        private static void CreateConfiguration()
        {
            Interlocked.Increment(ref _globalConfigurationMutations);
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_globalConfigurationMutations);
    }

    private sealed class ConstructorConfigurationMutationModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            _ = new ConfigurationMutationProbe();
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_constructorConfigurationMutations);
    }

    private sealed class ExternalConstructorConfigurationMutationModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            _ = new ExternalConfigurationMutationProbe();
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(ExternalConfigurationMutationProbe.ConstructorCalls);
    }

    private abstract class VirtualConfigurationMutationBaseModule : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => CreateConfiguration();

        protected virtual void CreateConfiguration()
        {
        }
    }

    private sealed class VirtualConfigurationMutationModule
        : VirtualConfigurationMutationBaseModule
    {
        protected override void CreateConfiguration()
        {
            Interlocked.Increment(ref _globalConfigurationMutations);
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_globalConfigurationMutations);
    }

    private class VirtualConfigurationHelper
    {
        public virtual void CreateConfiguration()
        {
        }
    }

    private sealed class StatefulVirtualConfigurationHelper : VirtualConfigurationHelper
    {
        public override void CreateConfiguration()
        {
            Interlocked.Increment(ref _globalConfigurationMutations);
        }
    }

    private sealed class HelperVirtualConfigurationMutationModule : Module<int>
    {
        private readonly VirtualConfigurationHelper _helper =
            new StatefulVirtualConfigurationHelper();

        protected override void Configure(ModuleConfigurationBuilder module) =>
            _helper.CreateConfiguration();

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_globalConfigurationMutations);
    }

    private sealed class ConfigurationMutationProbe
    {
        public ConfigurationMutationProbe() =>
            Interlocked.Increment(ref _constructorConfigurationMutations);
    }

    private sealed class FrameworkConfigurationMutationModule : Module<string>
    {
        public const string EnvironmentVariableName = "MODULAR_PIPELINES_GRAPH_PLANNING_TEST";

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var currentValue = Environment.GetEnvironmentVariable(EnvironmentVariableName);
            Environment.SetEnvironmentVariable(
                EnvironmentVariableName,
                currentValue is null ? "configured" : currentValue + "-configured");
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(Environment.GetEnvironmentVariable(EnvironmentVariableName) ?? string.Empty);
    }

    private sealed class CoreApiConfigurationMutationModule : Module<int>
    {
        private static int _configurations;

        public static int Configurations => Volatile.Read(ref _configurations);

        public static void ResetConfigurations() => Volatile.Write(ref _configurations, 0);

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            Interlocked.Increment(ref _configurations);
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(Configurations);
    }

    private abstract class BodylessPlanningProbe
    {
        public abstract void Invoke();
    }

    private sealed class StaticRuntimeBoundPlanningConditionModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(EvaluatePlanningSkip);

        private static SkipDecision EvaluatePlanningSkip(IModuleContext context) =>
            Interlocked.Increment(ref _staticPlanningSkipEvaluations) == 1
                ? SkipDecision.Skip("first evaluation")
                : SkipDecision.DoNotSkip;

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("static-planning-condition");
    }

    private sealed class ConstructorBoundPlanningConditionModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(EvaluatePlanningSkip);

        private static SkipDecision EvaluatePlanningSkip(IModuleContext context)
        {
            _ = new PlanningCallbackConstructorMutationProbe();
            return SkipDecision.DoNotSkip;
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("constructor-bound-planning-condition");
    }

    private sealed class PlanningCallbackConstructorMutationProbe
    {
        public PlanningCallbackConstructorMutationProbe() =>
            Interlocked.Increment(ref _planningCallbackConstructorMutations);
    }

    private sealed class InjectedConfigurationMutationModule(ConfigurationMutationCounter counter)
        : Module<int>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            counter.Count++;
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(counter.Count);
    }

    private sealed record ConfigurationMutationHolder(ConfigurationMutationCounter Counter);

    private sealed class NestedInjectedConfigurationMutationModule : Module<int>
    {
        private readonly ConfigurationMutationHolder _holder;

        public NestedInjectedConfigurationMutationModule(ConfigurationMutationCounter counter)
        {
            _holder = new ConfigurationMutationHolder(counter);
            counter.Activations++;
        }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            _holder.Counter.Count++;
        }

        protected internal override Task<int> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(_holder.Counter.Count);
    }

    private sealed class InjectedRuntimeBoundPlanningConditionModule(
        ConfigurationMutationCounter counter) : Module<string>
    {
        private int _planningEvaluations;

        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => ++_planningEvaluations == 1
                ? SkipDecision.DoNotSkip
                : SkipDecision.Skip("runtime state changed"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>(counter.Count.ToString());
    }

    private sealed class ConfiguredFallbackFactoryModule(string factoryValue) : Module<string>
    {
        private int _configurationCallCount;

        public int ConfigurationCallCount => _configurationCallCount;

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            _configurationCallCount++;
            if (_configurationCallCount == 1)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>(factoryValue);
    }

    private sealed class FactoryInitializedModule : Module<string>
    {
        public bool IncludeDependency { get; init; }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("factory-initialized");
    }

    private sealed class FactoryInitializedPlanningCopyModule : Module<string>
    {
        public bool IncludeDependency { get; init; }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new FactoryInitializedPlanningCopyModule { IncludeDependency = IncludeDependency };

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("factory-initialized-planning-copy");
    }

    private sealed class SharedMutableFactoryStateModule(List<string> state) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            state.Add("configured");
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("shared-mutable-state");
    }

    private readonly record struct StructWrappedState(List<string> Values);

    private sealed class StructWrappedFactoryStateModule(StructWrappedState state) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            state.Values.Add("configured");
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("struct-wrapped-state");
    }

    private sealed class OverloadedPlanningCopyModule : Module<string>
    {
        private Module<string> CreatePlanningCopy() =>
            throw new InvalidOperationException("The parameterless helper must not be selected.");

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new OverloadedPlanningCopyModule();

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("overloaded-planning-copy");
    }

    private sealed class FieldlessStateFactoryModule : Module<string>
    {
        private readonly object _gate = new();

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            lock (_gate)
            {
                return Task.FromResult<string>("fieldless-state");
            }
        }
    }

    private sealed class DirectInterfaceModule : IModule
    {
        IInternalModule IModule.AsInternalModule() => throw new NotSupportedException();

        public DirectInterfaceModule()
        {
            Interlocked.Increment(ref _directModuleActivations);
        }

        public Type ResultType => typeof(string);

        public ModuleConfiguration Configuration => ModuleConfiguration.Default;

        public Task<IModuleResult> ResultTask =>
            Task.FromException<IModuleResult>(new InvalidOperationException("Not executed by this test."));

        public bool TrySetDistributedResult(IModuleResult result) => false;
    }

    private sealed class ReferenceIdentityFactoryModule(object state) : Module<string>
    {
        public ReferenceIdentityFactoryModule()
            : this(new object())
        {
        }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (ReferenceEquals(state, DependencySentinel))
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("reference-identity");
    }

    private sealed class ExternalConfigurationFactoryModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (_externalConfigurationIncludesDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("external-configuration");
    }

    private sealed class StatefulDirectInterfaceModule : IModule
    {
        IInternalModule IModule.AsInternalModule() => throw new NotSupportedException();

        public StatefulDirectInterfaceModule()
        {
            ConfigurationCallCount = InitialConfigurationCallCount;
        }

        public static int InitialConfigurationCallCount { get; set; }

        public int ConfigurationCallCount { get; private set; }

        public Type ResultType => typeof(string);

        public ModuleConfiguration Configuration
        {
            get
            {
                ConfigurationCallCount++;
                return ModuleConfiguration.Default;
            }
        }

        public Task<IModuleResult> ResultTask =>
            Task.FromException<IModuleResult>(new InvalidOperationException("Not executed by this test."));

        public bool TrySetDistributedResult(IModuleResult result) => false;
    }

    private sealed class ServiceBackedDirectInterfaceModule(DirectModulePlanningState state)
        : IModule
    {
        IInternalModule IModule.AsInternalModule() => throw new NotSupportedException();

        public Type ResultType => typeof(string);

        public ModuleConfiguration Configuration
        {
            get
            {
                state.ConfigurationReads++;
                return ModuleConfiguration.Default;
            }
        }

        public Task<IModuleResult> ResultTask =>
            Task.FromException<IModuleResult>(new InvalidOperationException("Not executed by this test."));

        public bool TrySetDistributedResult(IModuleResult result) => false;
    }

    private sealed class DirectModulePlanningState
    {
        public int ConfigurationReads { get; set; }
    }

    private sealed class PlanningSingletonDependency
    {
        public bool IncludeDependency { get; init; }
    }

    private sealed class ServiceBackedFactoryModule(PlanningSingletonDependency dependency)
        : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (dependency.IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("service-backed");
    }

    private class FactorySettingsBase
    {
        public bool IncludeDependency { get; init; }
    }

    private sealed class DerivedFactorySettings : FactorySettingsBase
    {
        public string Marker { get; init; } = "same";
    }

    private sealed class InheritedSettingsFactoryModule(DerivedFactorySettings settings)
        : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (settings.IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("inherited-settings");
    }

    private sealed class AliasState
    {
        public bool IncludeDependency { get; init; }
    }

    private sealed class AliasTopologyFactoryModule(AliasState first, AliasState second)
        : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (ReferenceEquals(first, second) && first.IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("alias-topology");
    }

    private sealed class ArrayShapeFactoryModule(Array state) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (state.Rank == 2
                && state.GetLength(0) == 1
                && state.GetLowerBound(0) == 0)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("array-shape");
    }

    private sealed class ComparerBackedFactoryModule(HashSet<string> values) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (values.Comparer.Equals("dependency", "DEPENDENCY"))
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("comparer-backed");
    }

    private sealed class PrecreatedModuleSettings
    {
        public bool IncludeDependency { get; init; }
    }

    private sealed class PrecreatedConfiguredModule(PrecreatedModuleSettings settings) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (settings.IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new PrecreatedConfiguredModule(new PrecreatedModuleSettings
            {
                IncludeDependency = settings.IncludeDependency,
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("precreated");
    }

    private sealed class PrecreatedDisposableState : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class PrecreatedDisposableModule(PrecreatedDisposableState state)
        : Module<string>, IDisposable
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(state.IsDisposed, state);
            return Task.FromResult<string>("precreated-disposable");
        }

        public void Dispose() => state.Dispose();
    }

    private sealed class CapturingComparerFactoryModule(IComparer<string> comparer) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (comparer.Compare("dependency", "other") < 0)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("capturing-comparer");
    }

    private class FactoryInitializedBaseModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("factory-initialized-base");
    }

    private sealed class FactoryInitializedDerivedModule : FactoryInitializedBaseModule
    {
        public bool IncludeDependency { get; init; }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult("factory-initialized-derived");
    }

    private sealed class ContainerOwnedPlanningModule : Module<string>, IAsyncDisposable
    {
        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            serviceProvider.GetRequiredService<ContainerOwnedPlanningModule>();

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _planningDisposals);
            return ValueTask.CompletedTask;
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("container-owned-planning");
    }

    private sealed class ContainerOwnedPlanningModuleFactory(IServiceProvider serviceProvider)
    {
        public ContainerOwnedPlanningModule Create() =>
            serviceProvider.GetRequiredService<ContainerOwnedPlanningModule>();
    }

    private readonly struct SelectiveEqualityState(bool includeDependency)
    {
        public bool IncludeDependency { get; } = includeDependency;

        public override bool Equals(object? obj) => obj is SelectiveEqualityState;

        public override int GetHashCode() => 0;
    }

    private sealed class StructEqualityFactoryModule(bool includeDependency = false) : Module<string>
    {
        private readonly SelectiveEqualityState _state = new(includeDependency);

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (_state.IncludeDependency)
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("struct-equality");
    }

    private sealed class ContainerOwnedPlanningState;

    private sealed class ContainerOwnedPlanningStateFactory(IServiceProvider serviceProvider)
    {
        public ContainerOwnedPlanningState Create() =>
            serviceProvider.GetRequiredService<ContainerOwnedPlanningState>();
    }

    private sealed class ModuleWithContainerOwnedPlanningState(
        ContainerOwnedPlanningState planningState) : Module<string>
    {
        private readonly ContainerOwnedPlanningState _planningState = planningState;

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>(_planningState.GetType().Name);
    }

    private sealed class PlanningFactoryDependency;

    private sealed class ContainerOwnedPlanningCopyModule : Module<string>, IAsyncDisposable
    {
        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            serviceProvider.GetRequiredKeyedService<ContainerOwnedPlanningCopyModule>("planning");

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _planningDisposals);
            return ValueTask.CompletedTask;
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("container-owned-planning-copy");
    }

    [CountPlanningRegistration]
    private sealed class DisposablePlanningModule : Module<string>, IAsyncDisposable
    {
        public DisposablePlanningModule()
        {
            Interlocked.Increment(ref _planningActivations);
        }

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _planningDisposals);
            return ValueTask.CompletedTask;
        }

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new DisposablePlanningModule();

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("disposable-planning");
    }

    private sealed class ThrowingDisposablePlanningModule : Module<string>, IDisposable
    {
        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new ThrowingDisposablePlanningModule();

        public void Dispose() => throw new InvalidOperationException("Planning disposal failed.");

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("throwing-disposable-planning");
    }

    private sealed class ThrowingPlanningScopeService : IDisposable
    {
        public void Dispose() =>
            throw new InvalidOperationException("Planning scope disposal failed.");
    }

    private sealed class DualCleanupFailureModule : Module<string>, IDisposable
    {
        private static readonly HashSet<DualCleanupFailureModule> PlanningCopies = [];

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider)
        {
            _ = serviceProvider.GetRequiredService<ThrowingPlanningScopeService>();
            var copy = new DualCleanupFailureModule();
            PlanningCopies.Add(copy);
            return copy;
        }

        public void Dispose()
        {
            if (PlanningCopies.Remove(this))
            {
                throw new InvalidOperationException("Planner-owned disposal failed.");
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("dual-cleanup-failure");
    }

    private sealed class CountPlanningRegistrationAttribute
        : Attribute, IModuleRegistrationHandler, IPlanningSafe
    {
        public Task OnRegistrationAsync(IModuleRegistrationContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _planningRegistrationEvents);
            return Task.CompletedTask;
        }
    }

    private sealed class SingletonFactoryModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("singleton-factory");
    }

    private sealed class StartupConfiguredModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => _startupConfigurationEnabled
                ? SkipDecision.DoNotSkip
                : SkipDecision.Skip("startup configuration is not ready"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("startup-configured");
        }
    }

    private sealed class FactorySkipModule(bool shouldSkip) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var capturedDecision = shouldSkip
                ? SkipDecision.Skip("factory requested a skip")
                : SkipDecision.DoNotSkip;
            module.WithSkipWhen(_ => capturedDecision);
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("factory-skip");
    }

    private sealed class MutableClosureFactorySkipModule(string factoryValue) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var evaluations = 0;
            module.WithSkipWhen(_ => ++evaluations == 1
                    ? SkipDecision.Skip("first evaluation")
                    : SkipDecision.DoNotSkip);
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>(factoryValue);
        }
    }

    [CountUnsafeRegistration]
    private sealed class UnsafeRegistrationModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("unsafe-registration");
    }

    private sealed class CountUnsafeRegistrationAttribute
        : Attribute, IModuleRegistrationHandler
    {
        public CountUnsafeRegistrationAttribute()
        {
            Interlocked.Increment(ref _unsafeRegistrationConstructions);
        }

        public Task OnRegistrationAsync(IModuleRegistrationContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _planningRegistrationEvents);
            return Task.CompletedTask;
        }
    }

    [CancelPlanningRegistration]
    private sealed class CancelPlanningModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("cancel-planning");
    }

    private sealed class CancelPlanningRegistrationAttribute
        : Attribute, IModuleRegistrationHandler, IPlanningSafe
    {
        public Task OnRegistrationAsync(IModuleRegistrationContext context, CancellationToken cancellationToken)
        {
            _planningCancellation!.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class MutableReferenceClosureFactorySkipModule(string factoryValue) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var decisions = new Queue<SkipDecision>(
                [SkipDecision.Skip("first evaluation"), SkipDecision.DoNotSkip]);
            module.WithSkipWhen(_ => decisions.Dequeue());
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>(factoryValue);
        }
    }

    private struct MutablePlanningCounter
    {
        private int _evaluations;

        public SkipDecision NextDecision() => ++_evaluations == 1
            ? SkipDecision.Skip("first evaluation")
            : SkipDecision.DoNotSkip;
    }

    private sealed class MutableStructClosureFactorySkipModule(string factoryValue) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var counter = new MutablePlanningCounter();
            module.WithSkipWhen(_ => counter.NextDecision());
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>(factoryValue);
        }
    }

    private sealed class RuntimeBoundFactorySkipModule(bool shouldSkip) : Module<string>
    {
        public int PlanningEvaluations { get; private set; }

        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ =>
            {
                PlanningEvaluations++;
                return shouldSkip
                    ? SkipDecision.Skip("factory requested a skip")
                    : SkipDecision.DoNotSkip;
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("runtime-bound-factory-skip");
    }

    private sealed class RuntimeBoundMethodGroupFactorySkipModule(bool shouldSkip) : Module<string>
    {
        public int PlanningEvaluations { get; private set; }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var target = new RuntimeBoundSkipTarget(this, shouldSkip);
            module.WithSkipWhen(target.ShouldSkip);
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("runtime-bound-method-group-factory-skip");

        private sealed class RuntimeBoundSkipTarget(
            RuntimeBoundMethodGroupFactorySkipModule module,
            bool shouldSkip)
        {
            public SkipDecision ShouldSkip(IModuleContext _)
            {
                module.PlanningEvaluations++;
                return shouldSkip
                    ? SkipDecision.Skip("factory requested a skip")
                    : SkipDecision.DoNotSkip;
            }
        }
    }

    private sealed class RuntimeBoundCollectionFactorySkipModule(bool shouldSkip) : Module<string>
    {
        public int PlanningEvaluations { get; private set; }

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var target = new RuntimeBoundCollectionSkipTarget([this], shouldSkip);
            module.WithSkipWhen(target.ShouldSkip);
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("runtime-bound-collection-factory-skip");

        private sealed class RuntimeBoundCollectionSkipTarget(
            IReadOnlyList<IModule> modules,
            bool shouldSkip)
        {
            public SkipDecision ShouldSkip(IModuleContext _)
            {
                ((RuntimeBoundCollectionFactorySkipModule) modules[0]).PlanningEvaluations++;
                return shouldSkip
                    ? SkipDecision.Skip("factory requested a skip")
                    : SkipDecision.DoNotSkip;
            }
        }
    }

    private sealed class RuntimeBoundAsyncFactorySkipModule(bool shouldSkip) : Module<string>
    {
        public int PlanningEvaluations { get; private set; }

        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(async (_, _) =>
            {
                PlanningEvaluations++;
                await Task.Yield();
                return shouldSkip
                    ? SkipDecision.Skip("factory requested a skip")
                    : SkipDecision.DoNotSkip;
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("runtime-bound-async-factory-skip");
    }

    private sealed class ConfigurationThrowingDisposableFactoryModule : Module<string>, IDisposable
    {
        public static int Disposals;

        public bool HasFactoryState { get; init; }

        protected override Module<string> CreatePlanningCopy(IServiceProvider serviceProvider) =>
            new ConfigurationThrowingDisposableFactoryModule();

        public void Dispose() => Interlocked.Increment(ref Disposals);

        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (!HasFactoryState)
            {
                throw new InvalidOperationException("Factory state is unavailable.");
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("configuration-throwing-disposable");
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class SingleUseConditionAttribute() : RunConditionAttribute(ConditionIntent.Run)
    {
        private bool _evaluated;

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken)
        {
            if (_evaluated)
            {
                throw new InvalidOperationException("Condition attribute was reused.");
            }

            _evaluated = true;
            return Task.FromResult(true);
        }
    }

    private sealed class ByRefMutableClosureFactorySkipModule(string factoryValue) : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            var evaluations = 0;
            module.WithSkipWhen(_ => NextDecision(ref evaluations));
        }

        private static SkipDecision NextDecision(ref int evaluations) =>
            ++evaluations == 1
                ? SkipDecision.Skip("first evaluation")
                : SkipDecision.Skip("later evaluation");

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>(factoryValue);
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class DeferredStatefulConditionAttribute : RunConditionAttribute
    {
        public DeferredStatefulConditionAttribute()
            : base(ConditionIntent.Run)
        {
            Interlocked.Increment(ref _deferredConditionAttributeConstructions);
        }

        public override Type? GroupKey
        {
            get
            {
                Interlocked.Increment(ref _deferredConditionLogicReads);
                throw new InvalidOperationException("Deferred condition grouping must not be read during planning.");
            }
        }

        public override string ConditionNames => nameof(DeferredStatefulConditionAttribute);

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Deferred condition must not run during planning.");
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class DeferredAnyConditionAttribute() : RunConditionAttribute(ConditionIntent.Run)
    {
        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Deferred condition must not run during planning.");
    }

    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    private sealed class PlanningAlternativeConditionAttribute(bool result) : RunConditionAttribute(ConditionIntent.Run), IPlanningSafe
    {
        public override Type? GroupKey => typeof(PlanningAlternativeConditionAttribute);

        public override string ConditionNames => nameof(PlanningAlternativeConditionAttribute);

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) => Task.FromResult(result);
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class DeferredPlanningAlternativeConditionAttribute : RunConditionAttribute
    {
        public DeferredPlanningAlternativeConditionAttribute()
            : base(ConditionIntent.Run) =>
            Interlocked.Increment(ref _deferredGroupedConditionAttributeConstructions);

        public override Type? GroupKey => typeof(PlanningAlternativeConditionAttribute);

        public override string ConditionNames => nameof(DeferredPlanningAlternativeConditionAttribute);

        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken) => Task.FromResult(true);
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class AsyncPlanningConditionAttribute() : RunConditionAttribute(ConditionIntent.Run)
    {
        public override async Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asyncSkipConditionEvaluations);
            await Task.Yield();
            return false;
        }
    }

    [AttributeUsage(AttributeTargets.Class)]
    private sealed class CustomGenericConditionAttribute<T>() : RunConditionAttribute(ConditionIntent.Run)
        where T : IRunCondition, IPlanningSafe
    {
        public override Task<bool> EvaluateAsync(IPipelineContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _customPlanningAttributeEvaluations);
            return Task.FromResult(false);
        }

        public override string ConditionNames => typeof(T).Name;
    }

    [AsyncPlanningCondition]
    private sealed class AsyncAttributeConditionModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("async-attribute-condition");
    }

    [CustomGenericCondition<AlwaysSkipCondition>]
    private sealed class CustomGenericAttributeConditionModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("custom-generic-attribute-condition");
    }

    [AsyncPlanningCondition]
    [SkipIf<AlwaysSkipCondition>]
    private sealed class SafeSkipWithAsyncAttributeModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("safe-skip-with-async-attribute");
    }

    [SingleUseCondition]
    private sealed class SingleUseConditionModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("single-use");
    }

    [DeferredStatefulCondition]
    private sealed class DeferredStatefulConditionModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("deferred-stateful-condition");
    }

    [RunIf<NeverRunCondition>]
    [DeferredAnyCondition]
    private sealed class SafeFalseAnyWithDeferredAnyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("safe-false-any-with-deferred-any");
    }

    [PlanningAlternativeCondition(false)]
    [PlanningAlternativeCondition(false)]
    [DeferredAnyCondition]
    private sealed class SafeFalseAnyGroupWithDeferredAnyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("safe-false-any-group-with-deferred-any");
    }

    [PlanningAlternativeCondition(false)]
    [DeferredPlanningAlternativeCondition]
    private sealed class SafeFalseAnyGroupWithDeferredAlternativeModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("safe-false-any-group-with-deferred-alternative");
    }

    private sealed class SingleUseConfigurationFactoryModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (Interlocked.Increment(ref _singleUseConfigurationCalls) != 1)
            {
                throw new InvalidOperationException("Configuration was replayed.");
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("single-use-configuration");
    }

    [AddStartupDependency(typeof(DependencyModule))]
    private sealed class StartupDynamicDependencyModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("startup-dynamic");
    }

    [RunIf<StartupStateCondition>]
    private sealed class StartupConditionModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("startup-condition");
        }
    }

    [RunIf<NeverRunCondition>]
    private sealed class ConditionSkippedModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("condition-skipped");
        }
    }

    [ModularPipelines.DependsOn<ConditionSkippedModule>]
    private sealed class DependentOnConditionSkippedModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _executions);
            return Task.FromResult<string>("dependent");
        }
    }

    [ModularPipelines.DependsOn<DependentOnConditionSkippedModule>]
    private sealed class DownstreamOfConditionSkippedModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("downstream");
    }

    private sealed class ConfiguredSkippedModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => SkipDecision.Skip("configured skip"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("configured-skipped");
    }

    [ModularPipelines.DependsOn<ConfiguredSkippedModule>]
    private sealed class DependentOnConfiguredSkippedModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("dependent");
    }

    [ModularPipelines.DependsOn<DependencyModule>]
    private sealed class ResultDependentConfiguredSkipModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(async (context, _) =>
            {
                await context.GetModule<DependencyModule>();
                return SkipDecision.DoNotSkip;
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("result-dependent");
    }

    private sealed class AsyncConfiguredSkipModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(async (_, cancellationToken) =>
            {
                Interlocked.Increment(ref _asyncSkipConditionEvaluations);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return SkipDecision.DoNotSkip;
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("async-configured");
    }

    private sealed class SynchronouslySkippedBeforeAsyncModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(_ => SkipDecision.Skip("synchronous short circuit"))
            .WithSkipWhen(async (_, _) =>
            {
                Interlocked.Increment(ref _asyncSkipConditionEvaluations);
                await Task.Yield();
                return SkipDecision.DoNotSkip;
            });

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("mixed-configured");
    }

    private sealed class SynchronouslySkippedAfterAsyncModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module) => module
            .WithSkipWhen(async (_, _) =>
            {
                Interlocked.Increment(ref _asyncSkipConditionEvaluations);
                await Task.Yield();
                return SkipDecision.DoNotSkip;
            })
            .WithSkipWhen(_ => SkipDecision.Skip("synchronous short circuit"));

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("mixed-configured");
    }

    [ModularPipelines.DependsOn<SynchronouslySkippedBeforeAsyncModule>]
    private sealed class DependentOnSynchronouslySkippedBeforeAsyncModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("dependent");
    }

    [ModularPipelines.DependsOn<ResultDependentConfiguredSkipModule>]
    private sealed class DependentOnUnresolvedSkipModule : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("dependent");
    }

    private sealed class FixedEstimatedTimeProvider : IModuleEstimatedTimeProvider
    {
        public Task<TimeSpan> GetModuleEstimatedTimeAsync(ModuleId moduleId, CancellationToken cancellationToken) =>
            Task.FromResult(TimeSpan.FromSeconds(5));

        public Task SaveModuleTimeAsync(ModuleId moduleId, TimeSpan duration, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IEnumerable<SubModuleEstimation>> GetSubModuleEstimatedTimesAsync(ModuleId moduleId, CancellationToken cancellationToken) =>
            Task.FromResult<IEnumerable<SubModuleEstimation>>([]);

        public Task SaveSubModuleTimeAsync(
            ModuleId moduleId,
            SubModuleEstimation subModuleEstimation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class CancelingEstimatedTimeProvider(CancellationTokenSource cancellationTokenSource)
        : IModuleEstimatedTimeProvider
    {
        public Task<TimeSpan> GetModuleEstimatedTimeAsync(ModuleId moduleId, CancellationToken cancellationToken)
        {
            cancellationTokenSource.Cancel();
            return Task.FromResult(TimeSpan.FromSeconds(5));
        }

        public Task SaveModuleTimeAsync(ModuleId moduleId, TimeSpan duration, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IEnumerable<SubModuleEstimation>> GetSubModuleEstimatedTimesAsync(ModuleId moduleId, CancellationToken cancellationToken) =>
            Task.FromResult<IEnumerable<SubModuleEstimation>>([]);

        public Task SaveSubModuleTimeAsync(
            ModuleId moduleId,
            SubModuleEstimation subModuleEstimation,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class DependencyHistoryRepository : IModuleResultRepository
    {
        public bool IsEnabled => true;

        public Task SaveResultAsync<T>(
            Module<T> module,
            ModuleResult<T> moduleResult,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ModuleResult<T>?> GetResultAsync<T>(
            Module<T> module,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            var executionContext = new ModuleExecutionContext(module, module.GetType());
            return Task.FromResult<ModuleResult<T>?>(
                ModuleResult<T>.CreateSuccess(default!, executionContext));
        }
    }

    private sealed class ModuleTypeHistoryRepository(Type moduleType) : IModuleResultRepository
    {
        public bool IsEnabled => true;

        public Task SaveResultAsync<T>(
            Module<T> module,
            ModuleResult<T> moduleResult,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ModuleResult<T>?> GetResultAsync<T>(
            Module<T> module,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            if (module.GetType() != moduleType)
            {
                return Task.FromResult<ModuleResult<T>?>(null);
            }

            var executionContext = new ModuleExecutionContext(module, module.GetType());
            return Task.FromResult<ModuleResult<T>?>(
                ModuleResult<T>.CreateSuccess(default!, executionContext));
        }
    }

    private sealed class CancelingModuleTypeHistoryRepository(
        Type moduleType,
        CancellationTokenSource cancellationTokenSource) : IModuleResultRepository
    {
        private int _readCount;

        public bool IsEnabled => true;

        public int ReadCount => Volatile.Read(ref _readCount);

        public Task SaveResultAsync<T>(
            Module<T> module,
            ModuleResult<T> moduleResult,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ModuleResult<T>?> GetResultAsync<T>(
            Module<T> module,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _readCount);
            if (module.GetType() != moduleType)
            {
                return Task.FromResult<ModuleResult<T>?>(null);
            }

            cancellationTokenSource.Cancel();
            var executionContext = new ModuleExecutionContext(module, module.GetType());
            return Task.FromResult<ModuleResult<T>?>(
                ModuleResult<T>.CreateSuccess(default!, executionContext));
        }
    }

    private sealed class ChangingHistoryRepository : IModuleResultRepository
    {
        private int _readCount;

        public bool IsEnabled => true;

        public int ReadCount => Volatile.Read(ref _readCount);

        public Task SaveResultAsync<T>(
            Module<T> module,
            ModuleResult<T> moduleResult,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ModuleResult<T>?> GetResultAsync<T>(
            Module<T> module,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            var value = $"history-{Interlocked.Increment(ref _readCount)}";
            var executionContext = new ModuleExecutionContext(module, module.GetType());
            return Task.FromResult<ModuleResult<T>?>(
                ModuleResult<T>.CreateSuccess((T) (object) value, executionContext));
        }
    }

    private sealed class InstanceBoundHistoryRepository(IModule expectedModule)
        : IModuleResultRepository
    {
        public bool IsEnabled => true;

        public bool ReceivedExpectedModule { get; private set; }

        public Task SaveResultAsync<T>(
            Module<T> module,
            ModuleResult<T> moduleResult,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<ModuleResult<T>?> GetResultAsync<T>(
            Module<T> module,
            IPipelineContext pipelineContext,
            CancellationToken cancellationToken)
        {
            ReceivedExpectedModule = ReferenceEquals(module, expectedModule);
            if (!ReceivedExpectedModule)
            {
                return Task.FromResult<ModuleResult<T>?>(null);
            }

            var executionContext = new ModuleExecutionContext(module, module.GetType());
            return Task.FromResult<ModuleResult<T>?>(
                ModuleResult<T>.CreateSuccess(default!, executionContext));
        }
    }

    [Before(Test)]
    public void ResetExecutions()
    {
        _executions = 0;
        _asyncSkipConditionEvaluations = 0;
        _startupConditionEnabled = false;
        _startupDependencyEnabled = false;
        _startupConfigurationEnabled = false;
        _planningActivations = 0;
        _planningDisposals = 0;
        _planningRegistrationEvents = 0;
    }

    [Test]
    public async Task Renderers_Describe_The_Same_Annotated_Graph()
    {
        var builder = CreateBuilder();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var mermaid = await exporter.RenderAsync(DependencyGraphFormat.Mermaid);
        var dot = await exporter.RenderAsync(DependencyGraphFormat.Dot);
        var json = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using var document = JsonDocument.Parse(json);
        var nodes = document.RootElement.GetProperty("nodes");
        var edges = document.RootElement.GetProperty("edges");
        var targetNode = nodes.EnumerateArray()
            .Single(node => node.GetProperty("name").GetString() == nameof(TargetModule));
        using (Assert.Multiple())
        {
            await Assert.That(mermaid).Contains("flowchart TD");
            await Assert.That(mermaid).Contains("Category: build");
            await Assert.That(mermaid).Contains("Estimated: 00:00:05");
            await Assert.That(mermaid).Contains("Skipped:");
            await Assert.That(dot).Contains("digraph ModularPipelines");
            await Assert.That(dot).Contains(@"Category: build C:\\new");
            await Assert.That(dot).Contains("n0 -> n2");
            await Assert.That(nodes.GetArrayLength()).IsEqualTo(3);
            await Assert.That(edges.GetArrayLength()).IsEqualTo(1);
            await Assert.That(targetNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(targetNode.GetProperty("skipReason").GetString())
                .Contains(nameof(DependencyModule));
            await Assert.That(_executions).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Graph_Labels_Show_Two_Minutes_Only_When_Provided(bool hasStoredDuration)
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-estimates-");
        try
        {
            var provider = new FileSystemModuleEstimatedTimeProvider(directory.FullName, TimeProvider.System);
            if (hasStoredDuration)
            {
                await provider.SaveModuleTimeAsync(ModuleId.FromType(typeof(DependencyModule)), TimeSpan.FromMinutes(2));
            }

            var builder = Pipeline.CreateBuilder();
            builder.Services.AddSingleton<IModuleEstimatedTimeProvider>(provider);
            builder.AddModule<DependencyModule>();
            await using var pipeline = await builder.BuildAsync();
            var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
            var preview = await exporter.RenderAsync(DependencyGraphFormat.Dot);
            var summary = await pipeline.RunAsync();
            var mermaid = await exporter.RenderSummaryAsync(DependencyGraphFormat.Mermaid, summary);
            var json = await exporter.RenderSummaryAsync(DependencyGraphFormat.Json, summary);
            using var document = JsonDocument.Parse(json);

            using (Assert.Multiple())
            {
                await Assert.That(preview.Contains("Estimated:", StringComparison.Ordinal)).IsEqualTo(hasStoredDuration);
                await Assert.That(mermaid.Contains("Estimated:", StringComparison.Ordinal)).IsEqualTo(hasStoredDuration);
                await Assert.That(document.RootElement.GetProperty("nodes")[0].GetProperty("estimatedDuration").GetString())
                    .IsEqualTo("00:02:00");
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Builder_Exports_Graph_Without_Executing_Modules()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-graph-");
        try
        {
            var path = Path.Combine(directory.FullName, "graph.json");
            var builder = CreateBuilder();

            await builder.ExportDependencyGraphAsync(
                DependencyGraphFormat.Json,
                path);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            await Assert.That(document.RootElement.GetProperty("nodes").GetArrayLength())
                .IsEqualTo(3);
            await Assert.That(_executions).IsEqualTo(0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Builder_Export_Does_Not_Run_Runtime_Dependency_Validation()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-graph-");
        try
        {
            var path = Path.Combine(directory.FullName, "graph.json");
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<DependencyModule>();
            builder.AddModule<RuntimePredicateConsumerModule>();
            _customDependencyAttributeConstructions = 0;
            _customDependencyPredicateEvaluations = 0;

            await builder.ExportDependencyGraphAsync(DependencyGraphFormat.Json, path);

            using (Assert.Multiple())
            {
                await Assert.That(_customDependencyAttributeConstructions).IsEqualTo(0);
                await Assert.That(_customDependencyPredicateEvaluations).IsEqualTo(0);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Builder_Export_Configures_Uninitialized_Factory_Once()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-graph-");
        try
        {
            _singleUseConfigurationCalls = 0;
            var path = Path.Combine(directory.FullName, "graph.json");
            var builder = Pipeline.CreateBuilder();
            builder.AddModule(_ => new SingleUseConfigurationFactoryModule());

            await builder.ExportDependencyGraphAsync(DependencyGraphFormat.Json, path);

            await Assert.That(_singleUseConfigurationCalls).IsEqualTo(1);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Builder_Export_Configures_Uninitialized_Registered_Instance_Once()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-graph-");
        try
        {
            _singleUseConfigurationCalls = 0;
            var path = Path.Combine(directory.FullName, "graph.json");
            var builder = Pipeline.CreateBuilder();
            builder.AddModule(new SingleUseConfigurationFactoryModule());

            await builder.ExportDependencyGraphAsync(DependencyGraphFormat.Json, path);

            await Assert.That(_singleUseConfigurationCalls).IsEqualTo(1);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Render_Does_Not_Expose_Runtime_Modules_To_Planning_Skip_Conditions()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<OptionalPlanningDependencyModule>();
        builder.AddModule<OptionalLookupPlanningSkipModule>();
        await using var pipeline = await builder.BuildAsync();

        using var document = JsonDocument.Parse(
            await pipeline.Services.GetRequiredService<IDependencyGraphExporter>()
                .RenderAsync(DependencyGraphFormat.Json));
        var lookupNode = document.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("name").GetString()
                == nameof(OptionalLookupPlanningSkipModule));

        await Assert.That(lookupNode.GetProperty("skipped").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Render_Rejects_Planning_Predicates_That_Require_Target_Attribute_Values()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<StatefulPlanningTargetModule>();
        builder.AddModule<PlanningAttributeValueConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        _planningTargetAttributeConstructions = 0;

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await pipeline.Services.GetRequiredService<IDependencyGraphExporter>()
                .RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message)
                .Contains(nameof(StatefulPlanningTargetAttribute));
            await Assert.That(_planningTargetAttributeConstructions).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Historical_Ignored_Dependency_Does_Not_Skip_Dependent()
    {
        var builder = CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(new DependencyHistoryRepository());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var dependencyNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependencyModule));
        var targetNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(TargetModule));

        using (Assert.Multiple())
        {
            await Assert.That(dependencyNode.GetProperty("skipped").GetBoolean()).IsFalse();
            await Assert.That(dependencyNode.GetProperty("skipReason").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(targetNode.GetProperty("skipped").GetBoolean()).IsFalse();
            await Assert.That(_executions).IsEqualTo(0);
        }
    }

    private sealed class ExternalHelperConfigurationModule : Module<string>
    {
        protected override void Configure(ModuleConfigurationBuilder module)
        {
            if (ExternalConfigurationState.ShouldIncludeDependency())
            {
                module.DependsOn<DependencyModule>();
            }
        }

        protected internal override Task<string> ExecuteAsync(
            IModuleContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult<string>("external-helper-configuration");
    }

    [Test]
    public async Task Historical_Artifact_Producer_Remains_Skipped_When_Artifact_Is_Demanded()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(
            new ModuleTypeHistoryRepository(typeof(HistoricalArtifactProducerModule)));
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(HistoricalArtifactProducerModule)],
        });
        builder.AddModule<HistoricalArtifactProducerModule>();
        builder.AddModule<HistoricalArtifactConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var producerNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(HistoricalArtifactProducerModule));
        var consumerNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(HistoricalArtifactConsumerModule));

        using (Assert.Multiple())
        {
            await Assert.That(producerNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(consumerNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(consumerNode.GetProperty("skipReason").GetString())
                .Contains(nameof(HistoricalArtifactProducerModule));
        }
    }

    [Test]
    public async Task Artifact_Demand_Does_Not_Run_Async_Configured_Conditions()
    {
        _asyncSkipConditionEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(
            new ModuleTypeHistoryRepository(typeof(HistoricalArtifactProducerModule)));
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(HistoricalArtifactProducerModule)],
        });
        builder.AddModule<HistoricalArtifactProducerModule>();
        builder.AddModule<AsyncHistoricalArtifactConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var producerNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(HistoricalArtifactProducerModule));
        var consumerNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(AsyncHistoricalArtifactConsumerModule));

        using (Assert.Multiple())
        {
            await Assert.That(producerNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(consumerNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Definitive_Fluent_Skip_Avoids_Artifact_Demand()
    {
        _asyncSkipConditionEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(
            new ModuleTypeHistoryRepository(typeof(HistoricalArtifactProducerModule)));
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(HistoricalArtifactProducerModule)],
        });
        builder.AddModule<HistoricalArtifactProducerModule>();
        builder.AddModule<SynchronouslySkippedArtifactConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var producerNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(HistoricalArtifactProducerModule));
        var consumerNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(SynchronouslySkippedArtifactConsumerModule));

        using (Assert.Multiple())
        {
            await Assert.That(producerNode.GetProperty("skipped").GetBoolean()).IsFalse();
            await Assert.That(consumerNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Does_Not_Complete_Runtime_Module_Results()
    {
        var repository = new ChangingHistoryRepository();
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(repository);
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(HistoricalDependencyModule)],
        });
        builder.AddModule<HistoricalDependencyModule>();
        builder.AddModule<HistoricalDependentModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        var summary = await pipeline.RunAsync();
        var dependentResult = summary.Results.Single(result =>
            result.Name == nameof(HistoricalDependentModule));

        using (Assert.Multiple())
        {
            await Assert.That(repository.ReadCount).IsEqualTo(2);
            await Assert.That(dependentResult.ValueOrDefault).IsEqualTo("history-2");
        }
    }

    [Test]
    public async Task Render_Uses_Registered_Module_Instance_For_History()
    {
        var dependency = new HistoricalDependencyModule();
        var repository = new InstanceBoundHistoryRepository(dependency);
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(repository);
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(HistoricalDependencyModule)],
        });
        builder.AddModule(dependency);
        builder.AddModule<HistoricalDependentModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();

        using (Assert.Multiple())
        {
            await Assert.That(repository.ReceivedExpectedModule).IsTrue();
            await Assert.That(nodes.All(node => !node.GetProperty("skipped").GetBoolean()))
                .IsTrue();
        }
    }

    [Test]
    public async Task Configured_Skip_With_History_Does_Not_Skip_Dependent()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(new DependencyHistoryRepository());
        builder.AddModule<ConfiguredSkippedModule>();
        builder.AddModule<DependentOnConfiguredSkippedModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var configuredNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(ConfiguredSkippedModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnConfiguredSkippedModule));

        using (Assert.Multiple())
        {
            await Assert.That(configuredNode.GetProperty("skipped").GetBoolean()).IsFalse();
            await Assert.That(configuredNode.GetProperty("skipReason").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsFalse();
        }
    }

    [Test]
    public async Task Run_Condition_With_History_Does_Not_Skip_Dependent()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(new DependencyHistoryRepository());
        builder.AddModule<ConditionSkippedModule>();
        builder.AddModule<DependentOnConditionSkippedModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var conditionNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(ConditionSkippedModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnConditionSkippedModule));

        using (Assert.Multiple())
        {
            await Assert.That(conditionNode.GetProperty("skipped").GetBoolean()).IsFalse();
            await Assert.That(conditionNode.GetProperty("skipReason").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsFalse();
        }
    }

    [Test]
    public async Task Cascaded_Dependency_With_History_Does_Not_Skip_Downstream_Module()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(
            new ModuleTypeHistoryRepository(typeof(DependentOnConditionSkippedModule)));
        builder.AddModule<ConditionSkippedModule>();
        builder.AddModule<DependentOnConditionSkippedModule>();
        builder.AddModule<DownstreamOfConditionSkippedModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var conditionNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(ConditionSkippedModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnConditionSkippedModule));
        var downstreamNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DownstreamOfConditionSkippedModule));

        using (Assert.Multiple())
        {
            await Assert.That(conditionNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsFalse();
            await Assert.That(downstreamNode.GetProperty("skipped").GetBoolean()).IsFalse();
        }
    }

    [Test]
    public async Task Cascaded_History_Lookup_Observes_Cancellation()
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(
            new CancelingModuleTypeHistoryRepository(
                typeof(DependentOnConditionSkippedModule),
                cancellationTokenSource));
        builder.AddModule<ConditionSkippedModule>();
        builder.AddModule<DependentOnConditionSkippedModule>();
        builder.AddModule<DownstreamOfConditionSkippedModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => exporter.RenderAsync(
                DependencyGraphFormat.Json,
                cancellationTokenSource.Token));
    }

    [Test]
    public async Task Initial_History_Lookup_Stops_After_Cancellation()
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        var repository = new CancelingModuleTypeHistoryRepository(
            typeof(HistoricalDependencyModule),
            cancellationTokenSource);
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleResultRepository>(repository);
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules =
            [
                nameof(HistoricalDependencyModule),
                nameof(DependencyModule),
            ],
        });
        builder.AddModule<HistoricalDependencyModule>();
        builder.AddModule<DependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => exporter.RenderAsync(
                DependencyGraphFormat.Json,
                cancellationTokenSource.Token));

        await Assert.That(repository.ReadCount).IsEqualTo(1);
    }

    [Test]
    public async Task Run_Conditions_And_Their_Cascade_Are_Annotated_As_Skipped()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ConditionSkippedModule>();
        builder.AddModule<DependentOnConditionSkippedModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var conditionNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(ConditionSkippedModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnConditionSkippedModule));

        using (Assert.Multiple())
        {
            await Assert.That(conditionNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(conditionNode.GetProperty("skipReason").GetString())
                .Contains(nameof(NeverRunCondition));
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(dependentNode.GetProperty("skipReason").GetString())
                .Contains(nameof(ConditionSkippedModule));
            await Assert.That(_executions).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Configured_Skip_Conditions_And_Their_Cascade_Are_Annotated()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ConfiguredSkippedModule>();
        builder.AddModule<DependentOnConfiguredSkippedModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var configuredNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(ConfiguredSkippedModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnConfiguredSkippedModule));

        using (Assert.Multiple())
        {
            await Assert.That(configuredNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(configuredNode.GetProperty("skipReason").GetString())
                .IsEqualTo("configured skip");
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(dependentNode.GetProperty("skipReason").GetString())
                .Contains(nameof(ConfiguredSkippedModule));
        }
    }

    [Test]
    public async Task Result_Dependent_Configured_Skips_Are_Annotated_As_Unresolved()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<ResultDependentConfiguredSkipModule>();
        builder.AddModule<DependentOnUnresolvedSkipModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var configuredNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(ResultDependentConfiguredSkipModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnUnresolvedSkipModule));

        using (Assert.Multiple())
        {
            await Assert.That(configuredNode.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(dependentNode.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
        }
    }

    [Test]
    public async Task Async_Configured_Skip_Is_Unresolved_Without_Starting_Work()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<AsyncConfiguredSkipModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Pipeline_Rejects_Graph_Export_After_Execution()
    {
        var directory = Directory.CreateTempSubdirectory("modular-pipelines-graph-");
        try
        {
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<ExecutionMutatingModule>();
            await using var pipeline = await builder.BuildAsync();
            _ = await pipeline.RunAsync();

            var exception = await Assert.ThrowsAsync<PipelineException>(() =>
                pipeline.ExportDependencyGraphAsync(
                    DependencyGraphFormat.Json,
                    Path.Combine(directory.FullName, "graph.json")));

            await Assert.That(exception!.Message).Contains("before RunAsync starts");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public async Task Exporter_Rejects_Graph_Render_After_Execution()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ExecutionMutatingModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _ = await pipeline.RunAsync();

        var exception = await Assert.ThrowsAsync<PipelineException>(() =>
            exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("before RunAsync starts");
    }

    [Test]
    public async Task Async_Attribute_Condition_Is_Unresolved_Without_Starting_Work()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<AsyncAttributeConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Deferred_Condition_Attribute_Is_Not_Constructed_During_Planning()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DeferredStatefulConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _deferredConditionAttributeConstructions = 0;
        _deferredConditionLogicReads = 0;

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(_deferredConditionAttributeConstructions).IsEqualTo(0);
            await Assert.That(_deferredConditionLogicReads).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Custom_Generic_Attribute_Requires_Planning_Opt_In()
    {
        _customPlanningAttributeEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<CustomGenericAttributeConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(_customPlanningAttributeEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Safe_Attribute_Skip_Remains_Definitive_With_Async_Attribute()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SafeSkipWithAsyncAttributeModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Safe_False_Any_Remains_Definitive_With_Deferred_Any()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SafeFalseAnyWithDeferredAnyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        await Assert.That(node.GetProperty("skipped").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task Safe_False_Any_Group_Defers_When_Deferred_Attribute_Could_Join_The_Group()
    {
        // A deferred custom attribute is not constructed during planning, so its group key is unknown and it
        // may be another alternative of the false planning-safe group.
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SafeFalseAnyGroupWithDeferredAnyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        await Assert.That(node.GetProperty("skipped").ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Safe_False_Any_Group_Defers_When_Alternative_Is_Deferred()
    {
        _deferredGroupedConditionAttributeConstructions = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SafeFalseAnyGroupWithDeferredAlternativeModule>();
        await using var pipeline = await builder.BuildAsync();
        var constructionsBeforeRender = _deferredGroupedConditionAttributeConstructions;
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").ValueKind).IsEqualTo(JsonValueKind.Null);
            await Assert.That(_deferredGroupedConditionAttributeConstructions)
                .IsEqualTo(constructionsBeforeRender);
        }
    }

    [Test]
    public async Task Synchronous_Skip_Short_Circuits_Before_Async_Condition()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SynchronouslySkippedBeforeAsyncModule>();
        builder.AddModule<DependentOnSynchronouslySkippedBeforeAsyncModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var configuredNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(SynchronouslySkippedBeforeAsyncModule));
        var dependentNode = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependentOnSynchronouslySkippedBeforeAsyncModule));

        using (Assert.Multiple())
        {
            await Assert.That(configuredNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(configuredNode.GetProperty("skipReason").GetString())
                .IsEqualTo("synchronous short circuit");
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Synchronous_Skip_Short_Circuits_After_Async_Condition()
    {
        _asyncSkipConditionEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SynchronouslySkippedAfterAsyncModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(node.GetProperty("skipReason").GetString())
                .IsEqualTo("synchronous short circuit");
            await Assert.That(_asyncSkipConditionEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Invalid_Registration_Dependency()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<InvalidDynamicDependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        await Assert.ThrowsAsync<ModuleNotRegisteredException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
    }

    [Test]
    public async Task Render_Validates_Dependency_Before_Configured_Skip()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<InvalidSkippedDynamicDependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        await Assert.ThrowsAsync<ModuleNotRegisteredException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
    }

    [Test]
    public async Task Render_Includes_Registered_Dynamic_Dependency()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<DynamicDependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        var dependencyId = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DependencyModule)).GetProperty("id").GetString();
        var dependentId = nodes.Single(node =>
            node.GetProperty("name").GetString() == nameof(DynamicDependencyModule)).GetProperty("id").GetString();
        var edge = document.RootElement.GetProperty("edges").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(edge.GetProperty("from").GetString()).IsEqualTo(dependencyId);
            await Assert.That(edge.GetProperty("to").GetString()).IsEqualTo(dependentId);
        }
    }

    [Test]
    public async Task Render_Preserves_Companion_Attributes_Without_Constructing_Them()
    {
        _planningCompanionAttributeConstructions = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<CompanionAwareDynamicDependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var constructionsBeforeRender = _planningCompanionAttributeConstructions;
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
            await Assert.That(_planningCompanionAttributeConstructions).IsEqualTo(constructionsBeforeRender);
        }
    }

    [Test]
    public async Task Render_Checks_Attribute_Presence_Without_Constructing_It()
    {
        _planningPresenceAttributeConstructions = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<PresenceDependencyModule>();
        builder.AddModule<AttributePresenceConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var constructionsBeforeRender = _planningPresenceAttributeConstructions;
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
            await Assert.That(_planningPresenceAttributeConstructions).IsEqualTo(constructionsBeforeRender);
        }
    }

    [Test]
    public async Task Render_Defers_Custom_Dependency_Predicates()
    {
        _customDependencyAttributeConstructions = 0;
        _customDependencyPredicateEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<RuntimePredicateConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var constructionsBeforeRender = _customDependencyAttributeConstructions;
        var evaluationsBeforeRender = _customDependencyPredicateEvaluations;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(_customDependencyAttributeConstructions).IsEqualTo(constructionsBeforeRender);
            await Assert.That(_customDependencyPredicateEvaluations).IsEqualTo(evaluationsBeforeRender);
        }

        _ = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(_customDependencyAttributeConstructions).IsGreaterThan(constructionsBeforeRender);
            await Assert.That(_customDependencyPredicateEvaluations).IsGreaterThan(evaluationsBeforeRender);
        }
    }

    [Test]
    public async Task Render_Uses_Third_Party_Planning_Safe_Dependency_Selectors()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<PlanningSafeSelectorConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Cascades_Skipped_Dynamic_Dependency()
    {
        var builder = Pipeline.CreateBuilder();
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(DependencyModule)],
        });
        builder.AddModule<DependencyModule>();
        builder.AddModule<DynamicDependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var dependentNode = document.RootElement.GetProperty("nodes").EnumerateArray()
            .Single(node => node.GetProperty("name").GetString() == nameof(DynamicDependencyModule));

        using (Assert.Multiple())
        {
            await Assert.That(dependentNode.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(dependentNode.GetProperty("skipReason").GetString())
                .Contains(nameof(DependencyModule));
        }
    }

    [Test]
    public async Task Render_Does_Not_Cache_Conditions_Before_Startup_Hooks()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<StartupConditionModule>();
        builder.AddPipelineEventHandler<EnableStartupConditionHook>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("nodes")[0]
                    .GetProperty("skipped").GetBoolean())
                .IsTrue();
            await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That(_executions).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Rejected_Render_Does_Not_Cache_Registration_Before_Startup_Hooks()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<StartupDynamicDependencyModule>();
        builder.AddPipelineEventHandler<EnableStartupDependencyHook>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var dependencyRegistry = pipeline.Services.GetRequiredService<IModuleDependencyRegistry>();

        await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var dependenciesBeforeRun = dependencyRegistry
            .GetDynamicDependencies(typeof(StartupDynamicDependencyModule))
            .ToArray();
        var summary = await pipeline.RunAsync();
        var dependenciesAfterRun = dependencyRegistry
            .GetDynamicDependencies(typeof(StartupDynamicDependencyModule))
            .ToArray();

        using (Assert.Multiple())
        {
            await Assert.That(dependenciesBeforeRun).IsEmpty();
            await Assert.That(summary.Results).Count().IsEqualTo(2);
            await Assert.That(dependenciesAfterRun).Contains(typeof(DependencyModule));
        }
    }

    [Test]
    public async Task Rejected_Render_Does_Not_Freeze_Direct_Module_Configuration()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(new StartupConfiguredModule());
        builder.AddPipelineEventHandler<EnableStartupConfigurationHook>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That(_executions).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Rejected_Render_Does_Not_Freeze_Factory_Module_Configuration()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new StartupConfiguredModule());
        builder.AddPipelineEventHandler<EnableStartupConfigurationHook>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That(_executions).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Planning_Conditions_Use_The_Supplied_Metadata_Registry()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var conditionHandler = pipeline.Services.GetRequiredService<IModuleConditionHandler>();
        var runtimeRegistry = pipeline.Services.GetRequiredService<IModuleMetadataRegistry>();
        var planningRegistry = new ModuleMetadataRegistry(new ModuleAttributeEventService());
        var module = new PlanningCategoryModule();

        _ = await conditionHandler.ShouldIgnoreForPlanning(module, planningRegistry);

        using (Assert.Multiple())
        {
            await Assert.That(planningRegistry.GetCategory(typeof(PlanningCategoryModule)))
                .IsEqualTo("planning");
            await Assert.That(runtimeRegistry.GetCategory(typeof(PlanningCategoryModule))).IsNull();
        }
    }

    [Test]
    public async Task Render_Does_Not_Share_Mutable_Module_State_With_Runtime()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<MutableConfigurationStateModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        var summary = await pipeline.RunAsync();

        await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    public async Task Render_Preserves_User_Factory_Initialization()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ =>
        {
            Interlocked.Increment(ref factoryCalls);
            return new FactoryInitializedModule { IncludeDependency = true };
        });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
            await Assert.That(factoryCalls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Rejected_Render_Does_Not_Construct_Unsafe_Handler_During_Planning()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<UnsafeRegistrationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _planningRegistrationEvents = 0;
        _unsafeRegistrationConstructions = 0;

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var eventsAfterRender = _planningRegistrationEvents;
        var constructionsAfterRender = _unsafeRegistrationConstructions;
        _ = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message)
                .Contains(nameof(IPlanningSafe));
            await Assert.That(eventsAfterRender).IsEqualTo(0);
            await Assert.That(constructionsAfterRender).IsEqualTo(0);
            await Assert.That(_planningRegistrationEvents).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Configures_Factory_Copy_After_Validation()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new MutableConfigurationStateModule());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var runtimeModule = pipeline.Services.GetServices<IModule>()
            .OfType<MutableConfigurationStateModule>()
            .Single();
        var planningModule = (MutableConfigurationStateModule) pipeline.Services
            .GetRequiredService<IModuleActivator>()
            .CreatePlanningModule(typeof(MutableConfigurationStateModule), pipeline.Services);

        using (Assert.Multiple())
        {
            await Assert.That(runtimeModule.ConfigurationCallCount).IsEqualTo(1);
            await Assert.That(planningModule.ConfigurationCallCount).IsEqualTo(0);
        }

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        var summary = await pipeline.RunAsync();

        await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Against_Injected_State()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<ConfigurationMutationCounter>();
        builder.AddModule<InjectedConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var counter = pipeline.Services.GetRequiredService<ConfigurationMutationCounter>();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        _ = await pipeline.RunAsync();
        var module = pipeline.Services.GetServices<IModule>()
            .OfType<InjectedConfigurationMutationModule>()
            .Single();
        var result = await module;

        using (Assert.Multiple())
        {
            await Assert.That(counter.Count).IsEqualTo(1);
            await Assert.That(result.ValueOrDefault).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Against_Global_State()
    {
        _globalConfigurationMutations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<GlobalConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var mutationsAfterActivation = _globalConfigurationMutations;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        _ = await pipeline.RunAsync();
        var module = pipeline.Services.GetServices<IModule>()
            .OfType<GlobalConfigurationMutationModule>()
            .Single();
        var result = await module;

        using (Assert.Multiple())
        {
            await Assert.That(mutationsAfterActivation).IsEqualTo(1);
            await Assert.That(_globalConfigurationMutations).IsEqualTo(1);
            await Assert.That(result.ValueOrDefault).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Through_Constructor_State()
    {
        _constructorConfigurationMutations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ConstructorConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var mutationsAfterActivation = _constructorConfigurationMutations;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(mutationsAfterActivation).IsEqualTo(1);
            await Assert.That(_constructorConfigurationMutations).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Through_Virtual_Override()
    {
        _globalConfigurationMutations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<VirtualConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var mutationsAfterActivation = _globalConfigurationMutations;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(mutationsAfterActivation).IsEqualTo(1);
            await Assert.That(_globalConfigurationMutations).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Through_Helper_Virtual_Override()
    {
        _globalConfigurationMutations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<HelperVirtualConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var mutationsAfterActivation = _globalConfigurationMutations;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(mutationsAfterActivation).IsEqualTo(1);
            await Assert.That(_globalConfigurationMutations).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Through_External_Constructor_State()
    {
        ExternalConfigurationMutationProbe.Reset();
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ExternalConstructorConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var mutationsAfterActivation = ExternalConfigurationMutationProbe.ConstructorCalls;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(mutationsAfterActivation).IsEqualTo(1);
            await Assert.That(ExternalConfigurationMutationProbe.ConstructorCalls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Through_Framework_State()
    {
        var originalValue = Environment.GetEnvironmentVariable(
            FrameworkConfigurationMutationModule.EnvironmentVariableName);
        try
        {
            Environment.SetEnvironmentVariable(
                FrameworkConfigurationMutationModule.EnvironmentVariableName,
                null);
            var builder = Pipeline.CreateBuilder();
            builder.AddModule<FrameworkConfigurationMutationModule>();
            await using var pipeline = await builder.BuildAsync();
            var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
            var valueAfterActivation = Environment.GetEnvironmentVariable(
                FrameworkConfigurationMutationModule.EnvironmentVariableName);

            _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

            await Assert.That(Environment.GetEnvironmentVariable(
                    FrameworkConfigurationMutationModule.EnvironmentVariableName))
                .IsEqualTo(valueAfterActivation);
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                FrameworkConfigurationMutationModule.EnvironmentVariableName,
                originalValue);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Configuration_Through_Stateful_Core_Api()
    {
        var scanner = typeof(ModuleDiscoveryPlanner).GetMethod(
            "ConfigurationTouchesStaticState",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var touchesStaticState = (bool) scanner.Invoke(
            null,
            [new CoreApiConfigurationMutationModule()])!;
        await Assert.That(touchesStaticState).IsTrue();

        CoreApiConfigurationMutationModule.ResetConfigurations();
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<CoreApiConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var configurationsAfterActivation = CoreApiConfigurationMutationModule.Configurations;
        CoreApiConfigurationMutationModule.ResetConfigurations();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(configurationsAfterActivation).IsEqualTo(1);
            await Assert.That(CoreApiConfigurationMutationModule.Configurations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Planning_State_Scanners_Fail_Closed_Without_Metadata()
    {
        var bodylessMethod = typeof(BodylessPlanningProbe).GetMethod(
            nameof(BodylessPlanningProbe.Invoke))!;
        var mutatesDelegateTarget = typeof(ModuleDiscoveryPlanner).GetMethod(
            "MutatesDelegateTargetField",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var touchesStaticState = typeof(ModuleDiscoveryPlanner).GetMethod(
            "MethodTouchesStaticState",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var instructionTouchesStaticState = typeof(ModuleDiscoveryPlanner).GetMethod(
            "InstructionTouchesStaticState",
            BindingFlags.NonPublic | BindingFlags.Static)!;

        using (Assert.Multiple())
        {
            await Assert.That((bool) mutatesDelegateTarget.Invoke(
                null,
                [bodylessMethod, typeof(BodylessPlanningProbe)])!).IsTrue();
            await Assert.That((bool) touchesStaticState.Invoke(
                null,
                [bodylessMethod, new HashSet<MethodBase>()])!).IsTrue();
            await Assert.That((bool) instructionTouchesStaticState.Invoke(
                null,
                [
                    bodylessMethod,
                    OpCodes.Call,
                    BitConverter.GetBytes(int.MaxValue),
                    0,
                    new HashSet<MethodBase>(),
                ])!).IsTrue();
        }
    }

    [Test]
    public async Task Render_Rejects_Static_Runtime_Bound_Planning_Condition()
    {
        _staticPlanningSkipEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<StaticRuntimeBoundPlanningConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(_staticPlanningSkipEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Planning_Callback_Constructor_Mutation()
    {
        _planningCallbackConstructorMutations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ConstructorBoundPlanningConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(_planningCallbackConstructorMutations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Shared_Module_Owned_Holder_Without_Replaying_Constructor()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<ConfigurationMutationCounter>();
        builder.AddModule<NestedInjectedConfigurationMutationModule>();
        await using var pipeline = await builder.BuildAsync();
        var counter = pipeline.Services.GetRequiredService<ConfigurationMutationCounter>();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
            await Assert.That(counter.Activations).IsEqualTo(1);
            await Assert.That(counter.Count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Rejects_Shared_Runtime_Bound_Planning_Condition()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<ConfigurationMutationCounter>();
        builder.AddModule<InjectedRuntimeBoundPlanningConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("mutable runtime state");
    }

    [Test]
    public async Task Render_Preserves_Configured_Fallback_Copy()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new ConfiguredFallbackFactoryModule("factory-only"));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var runtimeModule = pipeline.Services.GetServices<IModule>()
            .OfType<ConfiguredFallbackFactoryModule>()
            .Single();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
            await Assert.That(runtimeModule.ConfigurationCallCount).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Compares_User_Struct_Fields()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new StructEqualityFactoryModule(includeDependency: true));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Matches_User_Factory_To_Derived_Runtime_Type()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<FactoryInitializedBaseModule>(
            _ => new FactoryInitializedDerivedModule { IncludeDependency = true });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Does_Not_Replay_Factory_With_Different_Initialization()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new FactoryInitializedModule
        {
            IncludeDependency = Interlocked.Increment(ref factoryCalls) == 1,
        });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
            await Assert.That(factoryCalls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Rejects_Factory_Replay_With_Shared_Mutable_State()
    {
        var sharedState = new List<string>();
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new SharedMutableFactoryStateModule(sharedState));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var configurationCountBeforeExport = sharedState.Count;

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
        await Assert.That(sharedState).Count().IsEqualTo(configurationCountBeforeExport);
    }

    [Test]
    public async Task Render_Rejects_Factory_Replay_With_Struct_Wrapped_Shared_State()
    {
        var sharedState = new List<string>();
        var state = new StructWrappedState(sharedState);
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new StructWrappedFactoryStateModule(state));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var configurationCountBeforeExport = sharedState.Count;

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
        await Assert.That(sharedState).Count().IsEqualTo(configurationCountBeforeExport);
    }

    [Test]
    public async Task Render_Selects_Planning_Copy_Override_By_Signature()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new OverloadedPlanningCopyModule());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var graph = await exporter.RenderAsync(DependencyGraphFormat.Json);

        await Assert.That(graph).Contains(nameof(OverloadedPlanningCopyModule));
    }

    [Test]
    public async Task Render_Accepts_Independent_Fieldless_State()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new FieldlessStateFactoryModule());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var graph = await exporter.RenderAsync(DependencyGraphFormat.Json);

        await Assert.That(graph).Contains(nameof(FieldlessStateFactoryModule));
    }

    [Test]
    public async Task Render_Preserves_Reference_Identity_Dependent_Configuration()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new ReferenceIdentityFactoryModule(DependencySentinel));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Preserves_Initialized_External_Configuration()
    {
        _externalConfigurationIncludesDependency = true;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new ExternalConfigurationFactoryModule());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _externalConfigurationIncludesDependency = false;

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Preserves_Configuration_That_Calls_External_Helper()
    {
        ExternalConfigurationState.IncludeDependency = true;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<ExternalHelperConfigurationModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        ExternalConfigurationState.IncludeDependency = false;

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Registration_Rejects_Direct_Interface_Module_Without_Activation()
    {
        _directModuleActivations = 0;
        var builder = Pipeline.CreateBuilder();

        var exception = Assert.Throws<InvalidOperationException>(
            () => builder.AddModule<DirectInterfaceModule>());

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("must derive from Module<T> or SyncModule<T>");
            await Assert.That(_directModuleActivations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Registration_Validates_Direct_Module_Before_Configuration()
    {
        var runtimeModule = new StatefulDirectInterfaceModule();
        var builder = Pipeline.CreateBuilder();
        StatefulDirectInterfaceModule.InitialConfigurationCallCount = runtimeModule.ConfigurationCallCount;

        try
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => builder.AddModule(runtimeModule));

            using (Assert.Multiple())
            {
                await Assert.That(exception!.Message).Contains("must derive from Module<T> or SyncModule<T>");
                await Assert.That(runtimeModule.ConfigurationCallCount)
                    .IsEqualTo(StatefulDirectInterfaceModule.InitialConfigurationCallCount);
            }
        }
        finally
        {
            StatefulDirectInterfaceModule.InitialConfigurationCallCount = 0;
        }
    }

    [Test]
    public async Task Registration_Rejects_Service_Backed_Direct_Module_Before_Configuration()
    {
        var state = new DirectModulePlanningState();
        var runtimeModule = new ServiceBackedDirectInterfaceModule(state);
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton(state);
        var configurationReadsBeforeExport = state.ConfigurationReads;

        var exception = Assert.Throws<InvalidOperationException>(
            () => builder.AddModule(runtimeModule));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("must derive from Module<T> or SyncModule<T>");
            await Assert.That(state.ConfigurationReads).IsEqualTo(configurationReadsBeforeExport);
        }
    }

    [Test]
    public async Task Registration_Rejects_Direct_Interface_Singleton_Factory_Without_Activation()
    {
        _directModuleActivations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<DirectInterfaceModule>();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            builder.AddModule(serviceProvider =>
                serviceProvider.GetRequiredService<DirectInterfaceModule>()));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("must derive from Module<T> or SyncModule<T>");
            await Assert.That(_directModuleActivations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Accepts_Service_Provider_Owned_Factory_State()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton(new PlanningSingletonDependency
        {
            IncludeDependency = true,
        });
        builder.AddModule<DependencyModule>();
        builder.AddModule(serviceProvider => new ServiceBackedFactoryModule(
            serviceProvider.GetRequiredService<PlanningSingletonDependency>()));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Rejects_Different_Inherited_Factory_State()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new InheritedSettingsFactoryModule(new DerivedFactorySettings
        {
            IncludeDependency = Interlocked.Increment(ref factoryCalls) == 1,
        }));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
    }

    [Test]
    public async Task Render_Rejects_Different_Factory_Alias_Topology()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ =>
        {
            var first = new AliasState { IncludeDependency = true };
            var second = Interlocked.Increment(ref factoryCalls) == 1
                ? first
                : new AliasState { IncludeDependency = true };
            return new AliasTopologyFactoryModule(first, second);
        });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
    }

    [Test]
    public async Task Render_Rejects_Different_Factory_Array_Shape()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new ArrayShapeFactoryModule(
            Interlocked.Increment(ref factoryCalls) == 1
                ? Array.CreateInstance(typeof(int), [1, 2], [0, 0])
                : Array.CreateInstance(typeof(int), [2, 1], [1, 0])));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
    }

    [Test]
    public async Task Render_Requires_Copy_For_Mutable_Factory_Collection()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new ComparerBackedFactoryModule(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
    }

    [Test]
    public async Task Render_Clones_Precreated_Module_With_NonResolvable_Constructor_State()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(new PrecreatedConfiguredModule(new PrecreatedModuleSettings
        {
            IncludeDependency = true,
        }));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Rejects_Shared_Precreated_State_Without_Disposing_It()
    {
        var state = new PrecreatedDisposableState();
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(new PrecreatedDisposableModule(state));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        await Assert.That(state.IsDisposed).IsFalse();

        var summary = await pipeline.RunAsync();
        var moduleResult = await summary.Modules
            .OfType<PrecreatedDisposableModule>()
            .Single();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
            await Assert.That(moduleResult.Status).IsEqualTo(ModuleStatus.Succeeded);
        }
    }

    [Test]
    public async Task Render_Rejects_Shared_Comparer_With_Captured_State()
    {
        var comparisons = 0;
        var comparer = Comparer<string>.Create((left, right) =>
        {
            comparisons++;
            return StringComparer.Ordinal.Compare(left, right);
        });
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new CapturingComparerFactoryModule(comparer));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        var comparisonsBeforeRender = comparisons;

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
            await Assert.That(comparisons).IsEqualTo(comparisonsBeforeRender);
        }
    }

    [Test]
    public async Task Render_Uses_Planning_Copy_After_Factory_Replay_Mismatch()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule(_ => new FactoryInitializedPlanningCopyModule
        {
            IncludeDependency = Interlocked.Increment(ref factoryCalls) == 1,
        });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Uses_Runtime_Factory_Type_Without_Replay()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<FactoryInitializedBaseModule>(_ =>
            Interlocked.Increment(ref factoryCalls) == 1
                ? new FactoryInitializedDerivedModule()
                : new FactoryInitializedBaseModule());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var graph = await exporter.RenderAsync(DependencyGraphFormat.Json);

        using (Assert.Multiple())
        {
            await Assert.That(graph).Contains(nameof(FactoryInitializedDerivedModule));
            await Assert.That(factoryCalls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Preserves_Factory_Skip_Decision_Without_Replay()
    {
        var factoryCalls = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new FactorySkipModule(
            Interlocked.Increment(ref factoryCalls) == 1));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(document.RootElement.GetProperty("nodes")[0]
                    .GetProperty("skipped").GetBoolean())
                .IsTrue();
            await Assert.That(factoryCalls).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Rejects_Mutable_Factory_Closure_Without_Evaluating_It()
    {
        _executions = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new MutableClosureFactorySkipModule("factory-only"));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Skipped);
            await Assert.That(_executions).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_ByRef_Mutable_Factory_Closure_Without_Evaluating_It()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new ByRefMutableClosureFactorySkipModule("factory-only"));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(exception!.Message).Contains("mutable runtime state");
    }

    [Test]
    public async Task Render_Rejects_Mutable_Reference_Closure_Without_Evaluating_It()
    {
        _executions = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new MutableReferenceClosureFactorySkipModule("factory-only"));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Skipped);
            await Assert.That(_executions).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Mutable_Struct_Closure_Without_Evaluating_It()
    {
        _executions = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new MutableStructClosureFactorySkipModule("factory-only"));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("mutable runtime state");
            await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Skipped);
            await Assert.That(_executions).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Runtime_Bound_Factory_Skip_Condition()
    {
        RuntimeBoundFactorySkipModule? runtimeModule = null;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => runtimeModule = new RuntimeBoundFactorySkipModule(shouldSkip: true));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
            await Assert.That(runtimeModule!.PlanningEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Runtime_Bound_Method_Group_Skip_Condition()
    {
        RuntimeBoundMethodGroupFactorySkipModule? runtimeModule = null;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ =>
            runtimeModule = new RuntimeBoundMethodGroupFactorySkipModule(shouldSkip: true));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
            await Assert.That(runtimeModule!.PlanningEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Rejects_Runtime_Bound_Collection_Skip_Condition()
    {
        RuntimeBoundCollectionFactorySkipModule? runtimeModule = null;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ =>
            runtimeModule = new RuntimeBoundCollectionFactorySkipModule(shouldSkip: true));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<PipelineException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).Contains("Override CreatePlanningCopy");
            await Assert.That(runtimeModule!.PlanningEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Does_Not_Validate_Unused_Async_Factory_Skip_Condition()
    {
        RuntimeBoundAsyncFactorySkipModule? runtimeModule = null;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ =>
            runtimeModule = new RuntimeBoundAsyncFactorySkipModule(shouldSkip: true));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(node.GetProperty("skipped").ValueKind)
                .IsEqualTo(JsonValueKind.Null);
            await Assert.That(runtimeModule!.PlanningEvaluations).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Disposes_Copy_When_Configuration_Initialization_Fails()
    {
        ConfigurationThrowingDisposableFactoryModule.Disposals = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule(_ => new ConfigurationThrowingDisposableFactoryModule
        {
            HasFactoryState = true,
        });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));

        using (Assert.Multiple())
        {
            await Assert.That(exception!.Message).IsEqualTo("Factory state is unavailable.");
            await Assert.That(ConfigurationThrowingDisposableFactoryModule.Disposals).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Render_Disposes_Scoped_Planning_Module_After_Each_Render()
    {
        _planningDisposals = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddTransient<ContainerOwnedPlanningModule>();
        builder.AddModule(serviceProvider =>
            serviceProvider.GetRequiredService<ContainerOwnedPlanningModule>());

        await using (var pipeline = await builder.BuildAsync())
        {
            var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
            _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
            await Assert.That(_planningDisposals).IsEqualTo(1);

            _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
            await Assert.That(_planningDisposals).IsEqualTo(2);
        }

        await Assert.That(_planningDisposals).IsGreaterThan(2);
    }

    [Test]
    public async Task Render_Disposes_Indirectly_Resolved_Scoped_Planning_Module()
    {
        _planningDisposals = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddTransient<ContainerOwnedPlanningModule>();
        builder.Services.AddTransient<ContainerOwnedPlanningModuleFactory>();
        builder.AddModule(serviceProvider => serviceProvider
            .GetRequiredService<ContainerOwnedPlanningModuleFactory>()
            .Create());

        await using (var pipeline = await builder.BuildAsync())
        {
            var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
            _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

            await Assert.That(_planningDisposals).IsEqualTo(1);
        }

        await Assert.That(_planningDisposals).IsGreaterThan(1);
    }

    [Test]
    public async Task Render_Disposes_Isolated_Copy_When_Factory_Uses_Root_Service()
    {
        _planningDisposals = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddTransient<ContainerOwnedPlanningModule>();
        builder.Services.AddSingleton<ContainerOwnedPlanningModuleFactory>();
        builder.AddModule(serviceProvider => serviceProvider
            .GetRequiredService<ContainerOwnedPlanningModuleFactory>()
            .Create());

        await using (var pipeline = await builder.BuildAsync())
        {
            var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
            _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

            await Assert.That(_planningDisposals).IsEqualTo(1);
        }

        await Assert.That(_planningDisposals).IsGreaterThan(1);
    }

    [Test]
    public async Task Render_Accepts_Indirectly_Resolved_Container_State()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<ContainerOwnedPlanningState>();
        builder.Services.AddTransient<ContainerOwnedPlanningStateFactory>();
        builder.AddModule(serviceProvider => new ModuleWithContainerOwnedPlanningState(
            serviceProvider.GetRequiredService<ContainerOwnedPlanningStateFactory>().Create()));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("nodes").GetArrayLength())
            .IsEqualTo(1);
    }

    [Test]
    public async Task Render_Disposes_Scoped_Planning_Copy()
    {
        _planningDisposals = 0;
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddKeyedTransient<ContainerOwnedPlanningCopyModule>("planning");
        builder.AddModule(new ContainerOwnedPlanningCopyModule());

        await using (var pipeline = await builder.BuildAsync())
        {
            var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
            _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

            await Assert.That(_planningDisposals).IsEqualTo(1);
        }

        // The planning scope owns the copy; the pipeline owns the runtime instance.
        await Assert.That(_planningDisposals).IsEqualTo(2);
    }

    [Test]
    public async Task Render_Disposes_Manually_Constructed_Registered_Planning_Module()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddTransient<ContainerOwnedPlanningModule>();
        builder.Services.AddSingleton<PlanningFactoryDependency>();
        builder.AddModule(serviceProvider =>
        {
            _ = serviceProvider.GetRequiredService<PlanningFactoryDependency>();
            return new ContainerOwnedPlanningModule();
        });
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _planningDisposals = 0;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        await Assert.That(_planningDisposals).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Uses_Isolated_Copy_When_Factory_Returns_Runtime_Singleton()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<SingletonFactoryModule>();
        builder.AddModule(serviceProvider =>
            serviceProvider.GetRequiredService<SingletonFactoryModule>());
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));

        await Assert.That(document.RootElement.GetProperty("nodes").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Render_Disposes_Isolated_Planning_Modules()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DisposablePlanningModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _planningDisposals = 0;

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);

        await Assert.That(_planningDisposals).IsEqualTo(1);
    }

    [Test]
    public async Task Dispose_Planning_Modules_Continues_After_Failure()
    {
        _planningDisposals = 0;
        var disposable = new DisposablePlanningModule();
        var throwing = new ThrowingDisposablePlanningModule();

        var exception = await Assert.ThrowsAsync<AggregateException>(() =>
            ModuleDiscoveryPlanner.DisposePlanningModulesAsync([disposable, throwing]));

        using (Assert.Multiple())
        {
            await Assert.That(_planningDisposals).IsEqualTo(1);
            await Assert.That(exception!.InnerExceptions).HasSingleItem();
            await Assert.That(exception.InnerExceptions[0].Message).IsEqualTo("Planning disposal failed.");
        }
    }

    [Test]
    public async Task Render_Aggregates_Planner_And_Scope_Cleanup_Failures()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddScoped<ThrowingPlanningScopeService>();
        builder.AddModule<DualCleanupFailureModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var failures = exception!.Flatten().InnerExceptions;

        using (Assert.Multiple())
        {
            await Assert.That(failures.Any(failure =>
                    failure.Message == "Planner-owned disposal failed."))
                .IsTrue();
            await Assert.That(failures.Any(failure =>
                    failure.Message == "Planning scope disposal failed."))
                .IsTrue();
        }
    }

    [Test]
    public async Task Render_Preserves_Discovery_And_Cleanup_Failures()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ThrowingDisposablePlanningModule>();
        builder.AddModule<CancelPlanningModule>();
        var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        using var cancellationTokenSource = new CancellationTokenSource();
        _planningCancellation = cancellationTokenSource;

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => exporter.RenderAsync(
                DependencyGraphFormat.Json,
                cancellationTokenSource.Token));
        var failures = exception!.Flatten().InnerExceptions;

        using (Assert.Multiple())
        {
            await Assert.That(failures.OfType<OperationCanceledException>()).HasSingleItem();
            await Assert.That(failures.Any(failure =>
                    failure.Message == "Planning disposal failed."))
                .IsTrue();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => pipeline.DisposeAsync().AsTask());
    }

    [Test]
    public async Task Render_Preserves_Post_Discovery_And_Cleanup_Failures()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<ThrowingDisposablePlanningModule>();
        builder.AddModule<InvalidDynamicDependencyModule>();
        var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var exception = await Assert.ThrowsAsync<AggregateException>(
            () => exporter.RenderAsync(DependencyGraphFormat.Json));
        var failures = exception!.Flatten().InnerExceptions;

        using (Assert.Multiple())
        {
            await Assert.That(failures.OfType<ModuleNotRegisteredException>()).HasSingleItem();
            await Assert.That(failures.Any(failure =>
                    failure.Message == "Planning disposal failed."))
                .IsTrue();
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => pipeline.DisposeAsync().AsTask());
    }

    [Test]
    public async Task Canceled_Render_Does_Not_Activate_Or_Register_Planning_Modules()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DisposablePlanningModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        _planningActivations = 0;
        _planningDisposals = 0;
        _planningRegistrationEvents = 0;
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => exporter.RenderAsync(
                DependencyGraphFormat.Json,
                cancellationTokenSource.Token));

        using (Assert.Multiple())
        {
            await Assert.That(_planningActivations).IsEqualTo(0);
            await Assert.That(_planningDisposals).IsEqualTo(0);
            await Assert.That(_planningRegistrationEvents).IsEqualTo(0);
        }
    }

    [Test]
    public async Task Render_Observes_Cancellation_After_Loading_Estimates()
    {
        using var cancellationTokenSource = new CancellationTokenSource();
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleEstimatedTimeProvider>(
            new CancelingEstimatedTimeProvider(cancellationTokenSource));
        builder.AddModule<DependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => exporter.RenderAsync(
                DependencyGraphFormat.Json,
                cancellationTokenSource.Token));
    }

    [Test]
    public async Task Completed_Summary_Render_Observes_An_Already_Canceled_Token()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var summary = await pipeline.RunAsync();
        var renderer = pipeline.Services
            .GetRequiredService<IDependencyGraphExporter>();
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => renderer.RenderSummaryAsync(
                DependencyGraphFormat.Json,
                summary,
                cancellationTokenSource.Token));
    }

    [Test]
    public async Task Render_Does_Not_Replay_Default_Module_Constructor()
    {
        var state = new ConstructorMutationState();
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton(state);
        builder.AddModule<ConstructorMutatingModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(state.Activations).IsEqualTo(1);
            await Assert.That(summary.Results.Single().Status)
                .IsEqualTo(ModuleStatus.Succeeded);
        }
    }

    [Test]
    public async Task Render_Does_Not_Replay_Factory_Module_Constructor()
    {
        var state = new ConstructorMutationState();
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton(state);
        builder.AddModule(serviceProvider => new ConstructorMutatingModule(
            serviceProvider.GetRequiredService<ConstructorMutationState>()));
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        var summary = await pipeline.RunAsync();

        using (Assert.Multiple())
        {
            await Assert.That(state.Activations).IsEqualTo(1);
            await Assert.That(summary.Results.Single().Status)
                .IsEqualTo(ModuleStatus.Succeeded);
        }
    }

    [Test]
    public async Task RenderSummary_Matches_Runtime_Results_By_Assembly_Identity()
    {
        const string typeName = "Duplicate.SummaryModule";
        var firstType = CreateDynamicSummaryModuleType("SummaryAssemblyOne", typeName);
        var secondType = CreateDynamicSummaryModuleType("SummaryAssemblyTwo", typeName);
        var builder = Pipeline.CreateBuilder();
        builder.AddModules(firstType, secondType);
        await using var pipeline = await builder.BuildAsync();
        var summary = await pipeline.RunAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderSummaryAsync(DependencyGraphFormat.Json, summary));

        await Assert.That(document.RootElement.GetProperty("nodes").GetArrayLength())
            .IsEqualTo(2);
    }

    [Test]
    public async Task RenderSummary_Does_Not_Match_Ambiguous_Destination_Type_Names()
    {
        const string typeName = "Duplicate.DeserializedSummaryModule";
        var firstType = CreateDynamicSummaryModuleType("DeserializedSummaryAssemblyOne", typeName);
        var secondType = CreateDynamicSummaryModuleType("DeserializedSummaryAssemblyTwo", typeName);
        var builder = Pipeline.CreateBuilder();
        builder.AddModules(firstType, secondType);
        await using var pipeline = await builder.BuildAsync();
        _ = await pipeline.RunAsync();
        var modules = pipeline.Services.GetServices<IModule>().ToArray();
        var now = DateTimeOffset.UtcNow;
        var result = new ModuleResult.Skipped(SkipDecision.Skip("ambiguous skip"))
        {
            Name = "DeserializedSummaryModule",
            TypeName = typeName,
            Duration = TimeSpan.Zero,
            StartTime = now,
            EndTime = now,
            Status = ModuleStatus.Skipped,
        };
        var summary = new PipelineSummary(
            modules,
            [result],
            TimeSpan.Zero,
            now,
            now);
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderSummaryAsync(DependencyGraphFormat.Json, summary));
        var nodes = document.RootElement.GetProperty("nodes").EnumerateArray().ToArray();

        using (Assert.Multiple())
        {
            await Assert.That(nodes).Count().IsEqualTo(2);
            await Assert.That(nodes.All(node => !node.GetProperty("skipped").GetBoolean())).IsTrue();
        }
    }

    [Test]
    public async Task RenderSummary_Reuses_Initialized_Dependency_Models()
    {
        _customDependencyPredicateEvaluations = 0;
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        builder.AddModule<RuntimePredicateConsumerModule>();
        await using var pipeline = await builder.BuildAsync();
        var summary = await pipeline.RunAsync();
        var evaluationsAfterRun = _customDependencyPredicateEvaluations;
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderSummaryAsync(DependencyGraphFormat.Json, summary));

        using (Assert.Multiple())
        {
            await Assert.That(_customDependencyPredicateEvaluations).IsEqualTo(evaluationsAfterRun);
            await Assert.That(document.RootElement.GetProperty("edges").GetArrayLength()).IsEqualTo(1);
        }
    }

    [Test]
    public async Task RenderSummary_Matches_Deserialized_Result_By_Type_Name()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var module = pipeline.Services.GetServices<IModule>()
            .OfType<DependencyModule>()
            .Single();
        var now = DateTimeOffset.UtcNow;
        var result = new ModuleResult.Skipped(SkipDecision.Skip("distributed skip"))
        {
            Name = nameof(DependencyModule),
            TypeName = typeof(DependencyModule).FullName,
            Duration = TimeSpan.Zero,
            StartTime = now,
            EndTime = now,
            Status = ModuleStatus.Skipped,
        };
        var summary = new PipelineSummary(
            [module],
            [result],
            TimeSpan.Zero,
            now,
            now);
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        using var document = JsonDocument.Parse(
            await exporter.RenderSummaryAsync(DependencyGraphFormat.Json, summary));
        var node = document.RootElement.GetProperty("nodes").EnumerateArray().Single();

        using (Assert.Multiple())
        {
            await Assert.That(result.ModuleType).IsNull();
            await Assert.That(node.GetProperty("skipped").GetBoolean()).IsTrue();
            await Assert.That(node.GetProperty("skipReason").GetString()).IsEqualTo("distributed skip");
        }
    }

    [Test]
    public async Task Render_Uses_Fresh_Stateful_Condition_Attributes()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<SingleUseConditionModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        _ = await exporter.RenderAsync(DependencyGraphFormat.Json);
        var summary = await pipeline.RunAsync();

        await Assert.That(summary.Results.Single().Status).IsEqualTo(ModuleStatus.Succeeded);
    }

    [Test]
    public async Task Render_Can_Retry_After_Canceled_Module_Discovery()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<DependencyModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();
        using var cancellationTokenSource = new CancellationTokenSource();
        cancellationTokenSource.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => exporter.RenderAsync(
                DependencyGraphFormat.Json,
                cancellationTokenSource.Token));

        using var document = JsonDocument.Parse(
            await exporter.RenderAsync(DependencyGraphFormat.Json));
        await Assert.That(document.RootElement.GetProperty("nodes").GetArrayLength()).IsEqualTo(1);
    }

    [Test]
    public async Task Dot_Escapes_Line_Breaks_Inside_Label_Values()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<LineBreakCategoryModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var dot = await exporter.RenderAsync(DependencyGraphFormat.Dot);

        await Assert.That(dot).Contains(@"Category: build\nrelease");
    }

    [Test]
    public async Task Mermaid_Escapes_Markdown_Fence_Content()
    {
        var builder = Pipeline.CreateBuilder();
        builder.AddModule<MarkdownFenceCategoryModule>();
        await using var pipeline = await builder.BuildAsync();
        var exporter = pipeline.Services.GetRequiredService<IDependencyGraphExporter>();

        var mermaid = await exporter.RenderAsync(DependencyGraphFormat.Mermaid);

        using (Assert.Multiple())
        {
            await Assert.That(mermaid).DoesNotContain("\n```");
            await Assert.That(mermaid).Contains("&#96;&#96;&#96;");
            await Assert.That(mermaid).Contains("build<br/>&#96;&#96;&#96;<br/>release");
        }
    }

    private static Type CreateDynamicSummaryModuleType(
        string assemblyName,
        string typeName)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName(assemblyName),
            AssemblyBuilderAccess.Run);
        var type = assembly
            .DefineDynamicModule(assemblyName)
            .DefineType(typeName, TypeAttributes.Public, typeof(SummaryIdentityModuleBase));
        // Preserve ambiguous CLR names while giving each registered module its own ID.
        type.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(ModuleIdAttribute).GetConstructor([typeof(string)])!, [$"{assemblyName}:{typeName}"]));
        return type.CreateType()!;
    }

    private static PipelineBuilder CreateBuilder()
    {
        var builder = Pipeline.CreateBuilder();
        builder.Services.AddSingleton<IModuleEstimatedTimeProvider, FixedEstimatedTimeProvider>();
        builder.AddModule<DependencyModule>();
        builder.AddModule<TargetModule>();
        builder.AddModule<SkippedModule>();
        builder.ConfigureOptions(options => options with
        {
            IgnoreModules = [nameof(DependencyModule)],
        });
        return builder;
    }
}
