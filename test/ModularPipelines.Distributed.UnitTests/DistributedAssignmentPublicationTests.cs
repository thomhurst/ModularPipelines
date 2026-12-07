using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModularPipelines.Attributes;
using ModularPipelines.Distributed.Artifacts;
using ModularPipelines.Distributed.Coordination;
using ModularPipelines.Distributed.Serialization;
using ModularPipelines.Engine;
using ModularPipelines.Engine.Dependencies;
using ModularPipelines.Engine.Execution;
using ModularPipelines.Enums;
using ModularPipelines.Events;
using ModularPipelines.Models;
using ModularPipelines.Modules;
using ModularPipelines.TestHelpers;
using Moq;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace ModularPipelines.Distributed.UnitTests;

public class DistributedAssignmentPublicationTests
{
    [Test]
    public async Task Nested_Failure_Does_Not_Consume_Assigned_Module_Notification()
    {
        var assigned = new FailingModule();
        var nested = new FailingModule();
        var published = new List<IModuleResult>();
        var scope = new DistributedAssignmentExecutionScope(assigned, result =>
        {
            published.Add(result);
            return Task.CompletedTask;
        });
        using var activation = scope.Activate();
        var exception = new InvalidOperationException();
        var nestedResult = ModuleResultFactory.CreateException(
            typeof(bool), exception, new ModuleExecutionContext(nested, typeof(FailingModule)) { Status = ModuleStatus.Failed });
        var assignedResult = ModuleResultFactory.CreateException(
            typeof(bool), exception, new ModuleExecutionContext(assigned, typeof(FailingModule)) { Status = ModuleStatus.Failed });

        await DistributedAssignmentExecutionScope.PublishFailureAsync(nested, nestedResult);
        await Assert.That(scope.FailureObserved).IsFalse();
        await DistributedAssignmentExecutionScope.PublishFailureAsync(assigned, assignedResult);

        await Assert.That(published.Single()).IsSameReferenceAs(assignedResult);
    }

    [Test]
    [Arguments(true, false)]
    [Arguments(true, true)]
    [Arguments(false, false)]
    [Timeout(10_000)]
    public async Task Coordinator_Without_Early_Publication_Honors_Assigned_Failure_Mode(
        bool failFast, bool deferCoordinator, CancellationToken cancellationToken)
    {
        using var ordinaryWork = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var observer = new CancellationObservingFailureHandler(ordinaryWork.Token);
        var builder = TestPipelineBuilder.Create().AddModule<FailingModule>().AddModule<Producer>();
        builder.Services.AddSingleton<IModuleEventHandler>(observer);
        await using var pipeline = await builder.BuildAsync(cancellationToken);
        var module = pipeline.Services.GetServices<IModule>().OfType<FailingModule>().Single();
        var sibling = pipeline.Services.GetServices<IModule>().OfType<Producer>().Single();
        var types = new ModuleTypeRegistry();
        types.Register(typeof(FailingModule));
        types.Register(typeof(Producer));
        var serializer = new ModuleResultSerializer(types);
        var assignment = DistributedTestData.Assignment(module, types) with
        {
            FailFast = failFast,
            NotifyFailureBeforeCleanup = failFast,
        };
        var lease = DistributedTestData.Lease(assignment);
        var siblingLease = DistributedTestData.Lease(DistributedTestData.Assignment(sibling, types));
        var coordinator = new Mock<IDistributedWorkerCoordinator>();
        var publicationStarted = new TaskCompletionSource<SerializedModuleResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePublication = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        coordinator.Setup(value => value.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(), lease, It.IsAny<CancellationToken>()))
            .Callback<SerializedModuleResult, ModuleLease?, CancellationToken>((result, _, token) =>
            {
                token.ThrowIfCancellationRequested();
                publicationStarted.TrySetResult(result);
            })
            .Returns(() => releasePublication.Task.WaitAsync(cancellationToken));
        coordinator.Setup(value => value.PublishResultAsync(
                It.IsAny<SerializedModuleResult>(), siblingLease, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var factory = new Mock<IDistributedCoordinatorFactory>();
        factory.Setup(value => value.CreateWorkerAsync(It.IsAny<CancellationToken>())).ReturnsAsync(coordinator.Object);
        await using var deferred = new DeferredWorkerCoordinator(factory.Object);
        var workerCoordinator = deferCoordinator ? (IDistributedWorkerCoordinator) deferred : coordinator.Object;
        var executor = new DistributedAssignmentExecutor(
            workerCoordinator, types, serializer,
            pipeline.Services.GetRequiredService<IModuleRunner>(),
            pipeline.Services.GetRequiredService<IModuleResultRegistry>(),
            pipeline.Services.GetRequiredService<IModuleDependencyRegistry>(),
            pipeline.Services.GetRequiredService<IModuleMetadataRegistry>(),
            pipeline.Services.GetRequiredService<IServiceScopeFactory>(),
            null, null, null, NullLogger.Instance);

        var failureCancellation = new LocalFailureCancellation(ordinaryWork, cancellationToken);
        var lookup = DependencyResultApplicator.BuildModuleLookup([module, sibling]);
        var results = new DependencyResultCache(workerCoordinator, cancellationToken);
        var execution = executor.ExecuteAsync(lease, DateTimeOffset.UtcNow, lookup, results, ordinaryWork.Token,
            localFailureCancellation: failureCancellation);

        Task siblingExecution = Task.CompletedTask;
        try
        {
            var failure = await publicationStarted.Task.WaitAsync(cancellationToken);
            await Assert.That(observer.OrdinaryWorkWasCanceled).IsEqualTo((bool?) failFast);
            await Assert.That(serializer.Deserialize(failure)?.Status).IsEqualTo(ModuleStatus.Failed);

            if (failFast)
            {
                siblingExecution = executor.ExecuteAsync(siblingLease, DateTimeOffset.UtcNow, lookup, results, ordinaryWork.Token,
                    localFailureCancellation: failureCancellation);
                await Assert.That(siblingExecution.IsCompleted).IsFalse();
            }
        }
        finally
        {
            releasePublication.TrySetResult();
            await Task.WhenAll(execution, siblingExecution);
        }

        if (failFast)
        {
            coordinator.Verify(value => value.PublishResultAsync(
                It.Is<SerializedModuleResult>(result => serializer.Deserialize(result)!.Status == ModuleStatus.Canceled),
                siblingLease, It.IsAny<CancellationToken>()), Times.Once());
        }
    }

    private sealed class FailingModule : Module<bool>
    {
        protected internal override Task<bool> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Assignment failed.");
    }

    private sealed class CancellationObservingFailureHandler(CancellationToken ordinaryWork) : IModuleEventHandler
    {
        public bool? OrdinaryWorkWasCanceled { get; private set; }

        public Task OnModuleFailureAsync(IModuleHookContext context, Exception exception, CancellationToken cancellationToken)
        {
            OrdinaryWorkWasCanceled = ordinaryWork.IsCancellationRequested;
            return Task.CompletedTask;
        }
    }

    [ProducesArtifact("output", "output.txt")]
    private sealed class Producer : Module<string>
    {
        protected internal override Task<string> ExecuteAsync(IModuleContext context, CancellationToken cancellationToken) =>
            Task.FromResult("produced");
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Timeout(10_000)]
    public async Task Failed_Publication_Preserves_Prepared_Result_Unless_Lease_Is_Lost(
        bool cancelExecution, bool loseLease, CancellationToken cancellationToken)
    {
        var directory = Directory.CreateTempSubdirectory("publication-retry-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "output.txt"), "artifact", cancellationToken);
            var builder = TestPipelineBuilder.Create().AddModule<Producer>();
            await using var pipeline = await builder.BuildAsync(cancellationToken);
            var module = pipeline.Services.GetServices<IModule>().OfType<Producer>().Single();
            var types = new ModuleTypeRegistry();
            types.Register(typeof(Producer));
            var serializer = new ModuleResultSerializer(types);
            var assignment = DistributedTestData.Assignment(module, types);
            var lease = DistributedTestData.Lease(assignment);
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var leaseLost = new CancellationTokenSource();
            var publications = new List<SerializedModuleResult>();
            SerializedModuleResult? acceptedResult = null;
            var coordinator = new Mock<IDistributedWorkerCoordinator>();
            coordinator.Setup(value => value.PublishResultAsync(
                    It.IsAny<SerializedModuleResult>(), It.IsAny<ModuleLease?>(), It.IsAny<CancellationToken>()))
                .Returns<SerializedModuleResult, ModuleLease?, CancellationToken>((result, _, token) =>
                {
                    publications.Add(result);
                    if (publications.Count == 1)
                    {
                        if (loseLease)
                        {
                            leaseLost.Cancel();
                        }

                        if (cancelExecution)
                        {
                            execution.Cancel();
                            return Task.FromCanceled(execution.Token);
                        }

                        return Task.FromException(new TimeoutException("Transient publication failure."));
                    }

                    token.ThrowIfCancellationRequested();
                    acceptedResult = result;
                    return Task.CompletedTask;
                });
            var store = new InMemoryDistributedArtifactStore();
            var lifecycle = new ArtifactLifecycleManager(store, MsOptions.Create(new DistributedOptions()),
                NullLogger<ArtifactLifecycleManager>.Instance, directory.FullName);
            var executor = new DistributedAssignmentExecutor(
                coordinator.Object, types, serializer,
                pipeline.Services.GetRequiredService<IModuleRunner>(),
                pipeline.Services.GetRequiredService<IModuleResultRegistry>(),
                pipeline.Services.GetRequiredService<IModuleDependencyRegistry>(),
                pipeline.Services.GetRequiredService<IModuleMetadataRegistry>(),
                pipeline.Services.GetRequiredService<IServiceScopeFactory>(),
                lifecycle, null, null, NullLogger.Instance);

            await executor.ExecuteAsync(lease, DateTimeOffset.UtcNow,
                DependencyResultApplicator.BuildModuleLookup([module]),
                new DependencyResultCache(coordinator.Object, cancellationToken), execution.Token, leaseLost.Token);

            await Assert.That(publications.Count).IsEqualTo(loseLease ? 1 : 2);
            var first = publications[0];
            await Assert.That(first.Artifacts.Count).IsEqualTo(1);
            await Assert.That(first.ExecutionTelemetry).IsNotNull();
            await Assert.That(serializer.Deserialize(first)!.Status).IsEqualTo(ModuleStatus.Succeeded);
            await Assert.That((await store.ListArtifactsAsync(assignment.ModuleId, cancellationToken)).Count).IsEqualTo(1);
            if (!loseLease)
            {
                var retry = publications[1];
                await Assert.That(retry.Artifacts.Count).IsEqualTo(1);
                await Assert.That(acceptedResult).IsSameReferenceAs(first);
                var acceptedArtifacts = new AcceptedArtifactRegistry();
                acceptedArtifacts.Record(retry);
                var artifact = await ArtifactLifecycleManager.ResolveArtifactAsync(
                    store, acceptedArtifacts, assignment.ModuleId, "output", cancellationToken);
                await Assert.That(artifact).IsEqualTo(first.Artifacts[0]);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
