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
        await pair.Journal.BeginAsync(new() { Id = "orders" }, orders, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = "invoices" }, invoices, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = "orders" }, finished, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(finished, "Completed", null, TestContext.Current.CancellationToken);
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "missing", pair.Journal, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", pair.Journal, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "finished", pair.Journal, TestContext.Current.CancellationToken));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", pair.Journal, cancellation.Token));
        var session = await supervisor.AssignJournalAsync("ORDERS", status.Generation!, "RUN-1", pair.Journal, TestContext.Current.CancellationToken);
        await session.StageAsync(status.Generation!, orders, "fetch:source", "Started", null, null, TestContext.Current.CancellationToken);
        await supervisor.ReleaseJournalAsync("orders", status.Generation!, session, TestContext.Current.CancellationToken);
        var executions = await pair.Journal.ListAsync(null, 10, TestContext.Current.CancellationToken);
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
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var thrown = await Assert.ThrowsAsync<FlowDurabilityException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken));
        Assert.Same(failure, thrown);
        var next = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", new WorkerJournalSessionTests.BlockingJournal(), TestContext.Current.CancellationToken);
        await supervisor.ReleaseJournalAsync("orders", status.Generation!, next, TestContext.Current.CancellationToken);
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
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var assignment = supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("Ready", (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).State);
            if (exitWorker) worker.Exit();
            else cancellation.Cancel();
        }
        finally { finish.TrySetResult(); }
        if (exitWorker) await Assert.ThrowsAsync<InvalidOperationException>(() => assignment);
        else await Assert.ThrowsAnyAsync<OperationCanceledException>(() => assignment);

        if (!exitWorker)
        {
            var next = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken);
            await supervisor.ReleaseJournalAsync("orders", status.Generation!, next, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task AssignmentIsBoundToCurrentGenerationAndReleaseRevokesTheOldSession()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("missing", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("orders", "old-generation", "run-1", journal, TestContext.Current.CancellationToken));
        var session = await supervisor.AssignJournalAsync("ORDERS", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", journal, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReleaseJournalAsync("orders", "old-generation", session, TestContext.Current.CancellationToken));
        await supervisor.ReleaseJournalAsync("orders", status.Generation!, session, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", TestContext.Current.CancellationToken));
        var next = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", journal, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.ReleaseJournalAsync("orders", status.Generation!, session, TestContext.Current.CancellationToken));
        Assert.False(await next.IsBlockedAsync(status.Generation!, "orders", "run-2", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReleasingSessionDrainsBeforeAnotherExecutionCanBeAssigned()
    {
        var worker = new FakeWorker();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        var session = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken);
        var call = session.BeginAsync(status.Generation!, new() { Id = "orders" }, Context(), TestContext.Current.CancellationToken);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var release = supervisor.ReleaseJournalAsync("orders", status.Generation!, session, TestContext.Current.CancellationToken);
        var next = supervisor.AssignJournalAsync("orders", status.Generation!, "run-2", journal, TestContext.Current.CancellationToken);
        try
        {
            Assert.Equal("Draining", Assert.Single(supervisor.GetStatuses()).State);
            Assert.False(release.IsCompleted);
            Assert.False(next.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", TestContext.Current.CancellationToken));
        }
        finally { journal.Release.TrySetResult(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await release.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var assigned = await next.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.False(await assigned.IsBlockedAsync(status.Generation!, "orders", "run-2", TestContext.Current.CancellationToken));
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task StoppingWorkerRevokesSessionAndHoldsCapacityUntilHostCallDrains()
    {
        var workers = new Dictionary<string, FakeWorker>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(workers[flow] = new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        var session = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken);
        var call = session.BeginAsync(status.Generation!, new() { Id = "orders" }, Context(), TestContext.Current.CancellationToken);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var stop = supervisor.StopAsync("orders", TestContext.Current.CancellationToken);
        try
        {
            await workers["orders"].Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (supervisor.GetStatuses().Single().State != "Draining") await Task.Delay(10, timeout.Token);
            Assert.False(stop.IsCompleted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", TestContext.Current.CancellationToken));
            var other = await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("Ready", other.State);
            await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("third", TestContext.Current.CancellationToken));
        }
        finally { journal.Release.TrySetResult(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await stop.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var replacement = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        Assert.NotEqual(status.Generation, replacement.Generation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FailedWorkerRevokesSessionBeforeDrainingAndDoesNotInterruptAnotherWorker()
    {
        var workers = new Dictionary<string, FakeWorker>();
        await using var supervisor = new WorkerSupervisor(Options(), TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            (flow, _) => Task.FromResult<IWorkerProcess>(workers[flow] = new FakeWorker()));
        var status = await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var other = await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken);
        var journal = new WorkerJournalSessionTests.BlockingJournal();
        var session = await supervisor.AssignJournalAsync("orders", status.Generation!, "run-1", journal, TestContext.Current.CancellationToken);
        var call = session.BeginAsync(status.Generation!, new() { Id = "orders" }, Context(), TestContext.Current.CancellationToken);
        await journal.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        workers["orders"].Exit();
        try
        {
            await workers["orders"].Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal("Draining", supervisor.GetStatuses().Single(s => s.FlowId == "orders").State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.IsBlockedAsync(status.Generation!, "orders", "run-1", TestContext.Current.CancellationToken));
            Assert.Equal(other.Generation, (await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken)).Generation);
        }
        finally { journal.Release.TrySetResult(); }
        await call.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (supervisor.GetStatuses().Single(s => s.FlowId == "orders").State != "Backoff") await Task.Delay(10, timeout.Token);
        await Assert.ThrowsAsync<AdmissionRejectedException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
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
