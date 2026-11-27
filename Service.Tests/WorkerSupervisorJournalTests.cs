using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class WorkerSupervisorJournalTests
{
    private static WorkerSupervisorOptions Options(int capacity = 2) => new(capacity, 8,
        TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2),
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2));
    private static FlowExecutionContext Context() => new("orders", "run-1", DateTimeOffset.UtcNow);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task AssignmentRequiresPersistedRunningExecutionOwnedByWorkerFlow(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context();
        var invoices = new FlowExecutionContext("invoices", "run-2", DateTimeOffset.UtcNow);
        var finished = new FlowExecutionContext("orders", "finished", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = "orders" }, orders, default);
        await pair.Journal.BeginAsync(new() { Id = "invoices" }, invoices, default);
        await pair.Journal.BeginAsync(new() { Id = "orders" }, finished, default);
        await pair.Journal.FinishAsync(finished, "Completed", null, default);
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", default);

        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "missing", pair.Journal, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", pair.Journal, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "finished", pair.Journal, default));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", pair.Journal, cancellation.Token));
        var session = await supervisor.AssignJournalAsync("ORDERS", status.Generation!, "RUN-1", pair.Journal, default);
        await session.StageAsync(status.Generation!, orders, "fetch:source", "Started", null, null, default);
        await supervisor.ReleaseJournalAsync("orders", status.Generation!, session, default);
        var executions = await pair.Journal.ListAsync(null, 10, default);
        Assert.Equal("Running", executions.Single(row => row.ExecutionId == "run-1").State);
        Assert.Equal("Running", executions.Single(row => row.ExecutionId == "run-2").State);
        Assert.Equal("Completed", executions.Single(row => row.ExecutionId == "finished").State);
    }

    [Fact]
    public async Task FailedOwnershipCheckDoesNotAssignSession()
    {
        var failure = new FlowDurabilityException("Storage is unavailable.");
        var journal = new WorkerJournalSessionTests.BlockingJournal { Verify = _ => Task.FromException(failure) };
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", default);
        var thrown = await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, default));
        Assert.Same(failure, thrown);
        var next = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", new WorkerJournalSessionTests.BlockingJournal(), default);
        await supervisor.ReleaseJournalAsync("orders", status.Generation!, next, default);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssignmentDoesNotSurviveWorkerExitOrCancellationDuringOwnershipCheck(bool exitWorker)
    {
        var worker = new FakeWorker();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var journal = new WorkerJournalSessionTests.BlockingJournal
        {
            Verify = async _ => { started.TrySetResult(); await finish.Task; }
        };
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(flow == "orders" ? worker : new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", default);
        using var cancellation = new CancellationTokenSource();
        var assignment = supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Ready", (await supervisor.EnsureStartedAsync("invoices", default).WaitAsync(TimeSpan.FromSeconds(5))).State);
            if (exitWorker) worker.Exit();
            else cancellation.Cancel();
        }
        finally { finish.TrySetResult(); }
        if (exitWorker) await Assert.ThrowsAsync<InvalidOperationException>(() => assignment);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assignment);

        if (!exitWorker)
        {
            var next = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, default);
            await supervisor.ReleaseJournalAsync("orders", status.Generation!, next, default);
        }
    }

    [Fact]
    public async Task AssignmentIsBoundToCurrentGenerationAndReleaseRevokesTheOldSession()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync("orders", default);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("missing", status.Generation!, "run-1", journal, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("orders", "old-generation", "run-1", journal, default));
        var session = await supervisor.AssignJournalAsync("ORDERS", status.Generation!, "run-1", journal, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", journal, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReleaseJournalAsync("orders", "old-generation", session, default));
        await supervisor.ReleaseJournalAsync("orders", status.Generation!, session, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", default));
        var next = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", journal, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReleaseJournalAsync("orders", status.Generation!, session, default));
        Assert.False(await next.IsBlockedAsync(status.Generation!, "orders", "run-2", default));
    }

    [Fact]
    public async Task ReleasingSessionDrainsBeforeAnotherExecutionCanBeAssigned()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync("orders", default);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        var session = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, default);
        var call = session.BeginAsync(status.Generation!, new() { Id = "orders" }, Context(), default);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var release = supervisor.ReleaseJournalAsync("orders", status.Generation!, session, default);
        var next = supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", journal, default);
        try
        {
            Assert.Equal("Draining", Assert.Single(supervisor.GetStatuses()).State);
            Assert.False(release.IsCompleted);
            Assert.False(next.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", default));
        }
        finally { journal.Release.TrySetResult(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5));
        await release.WaitAsync(TimeSpan.FromSeconds(5));
        var assigned = await next.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(await assigned.IsBlockedAsync(status.Generation!, "orders", "run-2", default));
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task StoppingWorkerRevokesSessionAndHoldsCapacityUntilHostCallDrains()
    {
        var workers = new Dictionary<string, FakeWorker>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(workers[flow] = new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", default);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        var session = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, default);
        var call = session.BeginAsync(status.Generation!, new() { Id = "orders" }, Context(), default);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stop = supervisor.StopAsync("orders", default);
        try
        {
            await workers["orders"].Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (supervisor.GetStatuses().Single().State != "Draining") await Task.Delay(10, timeout.Token);
            Assert.False(stop.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", default));
            var other = await supervisor.EnsureStartedAsync("invoices", default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Ready", other.State);
            await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("third", default));
        }
        finally { journal.Release.TrySetResult(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5));
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        var replacement = await supervisor.EnsureStartedAsync("orders", default);
        Assert.NotEqual(status.Generation, replacement.Generation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", default));
    }

    [Fact]
    public async Task FailedWorkerRevokesSessionBeforeDrainingAndDoesNotInterruptAnotherWorker()
    {
        var workers = new Dictionary<string, FakeWorker>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(workers[flow] = new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", default);
        var other = await supervisor.EnsureStartedAsync("invoices", default);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        var session = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, default);
        var call = session.BeginAsync(status.Generation!, new() { Id = "orders" }, Context(), default);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        workers["orders"].Exit();
        try
        {
            await workers["orders"].Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("Draining", supervisor.GetStatuses().Single(s => s.FlowId == "orders").State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", default));
            Assert.Equal(other.Generation, (await supervisor.EnsureStartedAsync("invoices", default)).Generation);
        }
        finally { journal.Release.TrySetResult(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (supervisor.GetStatuses().Single(s => s.FlowId == "orders").State != "Backoff") await Task.Delay(10, timeout.Token);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("orders", default));
        Assert.Equal("Ready", supervisor.GetStatuses().Single(s => s.FlowId == "invoices").State);
    }

    private sealed class FakeWorker : IWorkerProcess
    {
        private int _exited;
        public int ProcessId => 1;
        public string Generation { get; } = Guid.NewGuid().ToString("N");
        public bool HasExited => Volatile.Read(ref _exited) != 0;
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Exit() => Interlocked.Exchange(ref _exited, 1);
        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken) { Exit(); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Exit(); Disposed.TrySetResult(); return ValueTask.CompletedTask; }
    }
}
