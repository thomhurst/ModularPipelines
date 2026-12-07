using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using ModularPipelines.Distributed.SignalR.Coordination;

namespace ModularPipelines.Distributed.SignalR.UnitTests;

/// <summary>
/// Covers how the worker classifies failures that the connection callbacks have not explained yet.
/// </summary>
public class SignalRWorkerCoordinatorTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Transport_Failure_Before_The_Close_Callback_Stops_The_Worker()
    {
        await using var test = await SignalRTestMaster.StartAsync();
        var worker = await test.ConnectWorkerAsync();
        await worker.RegisterWorkerAsync(SignalRTestMaster.Registration("worker-a"), CancellationToken.None);
        worker.ConnectionChangeGracePeriod = TimeSpan.FromMinutes(1);

        // The invocation fails while the connection still reports Connected, as when the transport
        // errors before HubConnection raises Closed.
        var invocation = worker.InvokeAsync<bool>(
            _ => Task.FromException<bool>(new IOException("Connection reset by peer")),
            CancellationToken.None);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        await Assert.That(invocation.IsCompleted).IsFalse();

        await ((IAsyncDisposable) test.Master).DisposeAsync();

        await Assert.That(async () => await invocation.WaitAsync(Timeout))
            .Throws<SignalRWorkerCoordinator.MasterConnectionClosedException>();
    }

    [Test]
    public async Task Transport_Failure_On_A_Healthy_Connection_Surfaces_After_The_Grace_Period()
    {
        await using var test = await SignalRTestMaster.StartAsync();
        var worker = await test.ConnectWorkerAsync();
        await worker.RegisterWorkerAsync(SignalRTestMaster.Registration("worker-a"), CancellationToken.None);
        worker.ConnectionChangeGracePeriod = TimeSpan.FromMilliseconds(200);

        var invocation = worker.InvokeAsync<bool>(
            _ => Task.FromException<bool>(new IOException("transient")),
            CancellationToken.None);

        await Assert.That(async () => await invocation.WaitAsync(Timeout))
            .Throws<IOException>()
            .WithMessage("transient");
    }

    [Test]
    public async Task Unrelated_Failure_On_A_Healthy_Connection_Surfaces_Without_Waiting()
    {
        await using var test = await SignalRTestMaster.StartAsync();
        var worker = await test.ConnectWorkerAsync();
        await worker.RegisterWorkerAsync(SignalRTestMaster.Registration("worker-a"), CancellationToken.None);

        // A grace period longer than the timeout proves the failure did not wait for a connection change.
        worker.ConnectionChangeGracePeriod = TimeSpan.FromMinutes(1);

        var invocation = worker.InvokeAsync<bool>(
            _ => Task.FromException<bool>(new JsonException("bad payload")),
            CancellationToken.None);

        await Assert.That(async () => await invocation.WaitAsync(Timeout))
            .Throws<JsonException>()
            .WithMessage("bad payload");
    }

    [Test]
    public async Task Drop_During_Reregistration_Waits_For_The_Next_Reconnect()
    {
        await using var test = await SignalRTestMaster.StartAsync();
        var worker = await test.ConnectWorkerAsync();
        var registration = SignalRTestMaster.Registration("worker-a");
        await worker.RegisterWorkerAsync(registration, CancellationToken.None);
        worker.ConnectionChangeGracePeriod = TimeSpan.FromMinutes(1);
        var registerAgain = worker.RegisterAgainAsync;
        worker.RegisterAgainAsync = _ => Task.FromException(new IOException("Connection reset by peer"));

        // First reconnect: registering again fails because the connection drops a second time.
        await worker.OnReconnectingAsync(null);
        var firstReconnect = worker.OnReconnectedAsync("first");
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        await Assert.That(firstReconnect.IsCompleted).IsFalse();
        await worker.OnReconnectingAsync(null);
        await firstReconnect.WaitAsync(Timeout);

        // Second reconnect succeeds, so the worker keeps claiming work.
        worker.RegisterAgainAsync = registerAgain;
        await worker.OnReconnectedAsync("second").WaitAsync(Timeout);
        await test.Master.EnqueueModuleAsync(Assignment("Signal.AfterReconnect"), CancellationToken.None);
        var lease = await worker.DequeueModuleAsync(registration.WorkerId, new HashSet<Capability>(), CancellationToken.None)
            .WaitAsync(Timeout);

        await Assert.That(lease?.Assignment.ModuleId).IsEqualTo(new ModuleId("Signal.AfterReconnect"));
    }

    [Test]
    public async Task Rejected_Reregistration_Stops_The_Worker()
    {
        await using var test = await SignalRTestMaster.StartAsync();
        var worker = await test.ConnectWorkerAsync();
        var registration = SignalRTestMaster.Registration("worker-a");
        await worker.RegisterWorkerAsync(registration, CancellationToken.None);
        worker.ConnectionChangeGracePeriod = TimeSpan.FromMinutes(1);
        worker.RegisterAgainAsync = _ => Task.FromException(new HubException("rejected"));

        await worker.OnReconnectingAsync(null);
        await worker.OnReconnectedAsync("rejected").WaitAsync(Timeout);
        await Assert.That(await worker.GetMasterStateAsync(CancellationToken.None)).IsEqualTo(DistributedMasterState.Lost);
        var lease = await worker.DequeueModuleAsync(registration.WorkerId, new HashSet<Capability>(), CancellationToken.None)
            .WaitAsync(Timeout);

        await Assert.That(lease).IsNull();
    }

    [Test]
    [Timeout(10_000)]
    public async Task Early_Failure_Holds_The_Remote_Lease_Until_Final_Publication(CancellationToken cancellationToken)
    {
        await using var test = await SignalRTestMaster.StartAsync();
        var worker = await test.ConnectWorkerAsync();
        var registration = SignalRTestMaster.Registration("worker-a");
        await worker.RegisterWorkerAsync(registration, cancellationToken);
        var assignment = Assignment("Signal.Failure") with { NotifyFailureBeforeCleanup = true };
        await test.Master.EnqueueModuleAsync(assignment, cancellationToken);
        var lease = await worker.DequeueModuleAsync(registration.WorkerId, new HashSet<Capability>(), cancellationToken);
        await Assert.That(lease?.Assignment.NotifyFailureBeforeCleanup).IsTrue();
        var result = new SerializedModuleResult
        {
            ModuleId = assignment.ModuleId,
            WorkerId = registration.WorkerId,
            Payload = "failure",
            CompletedAt = DateTimeOffset.UtcNow,
        };

        await worker.PublishFailureBeforeCleanupAsync(result, lease!, cancellationToken);
        await Assert.That((await test.Master.WaitForResultAsync(assignment.ModuleId, cancellationToken)).Payload)
            .IsEqualTo(result.Payload);
        await Assert.That((await test.Master.GetActiveLeasesAsync(cancellationToken)).Single().FailureCleanupPending)
            .IsTrue();

        await worker.PublishResultAsync(result with { CommandCount = 1 }, lease, cancellationToken);
        await Assert.That(await test.Master.GetActiveLeasesAsync(cancellationToken)).IsEmpty();
        var finalResult = await test.Master.WaitForResultAsync(assignment.ModuleId, cancellationToken);
        await Assert.That(finalResult.FailureCleanupPending).IsFalse();
        await Assert.That(finalResult.CommandCount).IsEqualTo(1);
    }

    private static ModuleAssignment Assignment(string moduleId) => new()
    {
        ModuleId = new ModuleId(moduleId),
        RequiredCapabilities = CapabilityRequirement.None,
        PipelineSchemaVersion = "schema",
    };
}
