using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mulse.Persistence;
using Mulse.Ui.Services;
using Service.Endpoints;

namespace Service.Tests;

public sealed class OperationalControlTests
{
    [Fact]
    public void IsolatedDataStages_RemainsDisabledByDefault()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Build();
        var registrations = new ServiceCollection().AddLogging();
        registrations.AddMulsePlatform(configuration, Path.GetTempPath());

        using var services = registrations.BuildServiceProvider();

        Assert.Null(services.GetService<WorkerSupervisor>());
        Assert.Null(services.GetService<IIsolatedDataStageExecutor>());
    }

    [Fact]
    public async Task IsolatedDataStages_AcceptsDirectWorkerExecutableConfiguration()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FlowWorkers:IsolatedDataStages"] = "true",
            ["FlowWorkers:WorkerExecutablePath"] = Path.GetFullPath(Environment.ProcessPath!)
        }).Build();
        var registrations = new ServiceCollection().AddLogging();
        registrations.AddMulsePlatform(configuration, Path.GetTempPath());

        await using var services = registrations.BuildServiceProvider();

        Assert.NotNull(services.GetService<WorkerSupervisor>());
        Assert.NotNull(services.GetService<IIsolatedDataStageExecutor>());
    }

    [Fact]
    public async Task WorkerStartupValidationStartsAndStopsWorker()
    {
        var worker = new DiagnosticsWorker();
        await using var supervisor = new WorkerSupervisor(new WorkerSupervisorOptions(1, 4, TimeSpan.FromSeconds(5),
            TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2)), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        var validation = new WorkerStartupValidationService(supervisor,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerStartupValidationService>.Instance);

        await validation.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(worker.HasExited);
        Assert.Equal("Stopped", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Theory]
    [InlineData("execute")]
    [InlineData("deadline")]
    [InlineData("release")]
    [InlineData("retry")]
    [InlineData("source-outcome")]
    [InlineData("reconcile")]
    public async Task PersistentPause_BlocksEveryRuntimeEntryPointBeforeDelegation(string operation)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var store = fixture.Store();
        await store.SetMaintenanceAsync(true, TestContext.Current.CancellationToken);
        using var lifetime = new ProcessingCoordinatorTests.TestLifetime();
        using var coordinator = new ProcessingCoordinator(store, lifetime, Options.Create(new ProcessingOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<ProcessingCoordinator>.Instance);
        IFlowRuntime runtime = new CoordinatedFlowRuntime(new RejectRuntime(), coordinator);
        Func<Task> action = operation switch
        {
            "execute" => () => runtime.ExecuteAsync("orders", default),
            "deadline" => () => runtime.ReleaseDueBatchAsync("orders", default),
            "release" => () => runtime.ReleaseCollectedBatchAsync("orders", "instance", 1, default),
            "retry" => () => runtime.ResumeRetryAsync(new(), default),
            "source-outcome" => () => runtime.RetrySourceOutcomesAsync("orders", default),
            "reconcile" => () => runtime.ReconcileNativeEffectAsync("orders", "instance", "effect", "verified", null, default),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        await Assert.ThrowsAsync<AdmissionRejectedException>(action);
        Assert.Equal(0, coordinator.GetStatus().ActiveExecutions);
    }

    [Fact]
    public async Task HeldWorkerCanBeReconciledThroughOperationsEndpointAfterExitIsConfirmed()
    {
        var worker = new ReconciliationWorker();
        var supervisor = new WorkerSupervisor(new WorkerSupervisorOptions(1, 4, TimeSpan.FromSeconds(5),
            TimeSpan.FromHours(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2)), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(worker));
        await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<WorkerCleanupException>(() => supervisor.StopAsync("orders", TestContext.Current.CancellationToken));
        Assert.Equal("Held", Assert.Single(supervisor.GetStatuses()).State);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(supervisor);
        builder.Services.AddSingleton<ProcessingCoordinator>();
        await using var app = builder.Build();
        app.MapProcessingEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var response = await http.PostAsync("/api/workspace/processing/workers/orders/reconcile", null, TestContext.Current.CancellationToken);
            var responseBody = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.True(response.StatusCode == HttpStatusCode.OK, responseBody);
            var result = await response.Content.ReadFromJsonAsync<FlowWorkerStatusResponse>(TestContext.Current.CancellationToken);
            Assert.NotNull(result);
            Assert.Equal("Stopped", result.State);
            Assert.True(worker.HasExited);
            using var poolResponse = await http.GetAsync("/api/workspace/processing/workers", TestContext.Current.CancellationToken);
            var pool = await poolResponse.Content.ReadFromJsonAsync<FlowWorkerPoolResponse>(TestContext.Current.CancellationToken);
            Assert.NotNull(pool);
            Assert.Equal(0, pool.AllocatedWorkers);

            using var repeated = await http.PostAsync("/api/workspace/processing/workers/orders/reconcile", null, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, repeated.StatusCode);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
        await supervisor.DisposeAsync();
    }

    [Fact]
    public async Task WorkerDiagnostics_ReturnsDisabledWhenIsolationIsNotRegistered()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<ProcessingCoordinator>();
        await using var app = builder.Build();
        app.MapProcessingEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var response = await http.GetAsync("/api/workspace/processing/workers", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<FlowWorkerPoolResponse>(TestContext.Current.CancellationToken);

            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.NotNull(result);
            Assert.False(result.Enabled);
            Assert.Equal(0, result.AllocatedWorkers);
            Assert.Empty(result.Workers);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task WorkerDiagnostics_ReportsCapacityAndTrackedWorkerStateWithoutGeneration()
    {
        await using var supervisor = new WorkerSupervisor(new WorkerSupervisorOptions(2, 8, TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2)), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromResult<IWorkerProcess>(new DiagnosticsWorker()));
        await supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(supervisor);
        builder.Services.AddSingleton<ProcessingCoordinator>();
        await using var app = builder.Build();
        app.MapProcessingEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var response = await http.GetAsync("/api/workspace/processing/workers", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<FlowWorkerPoolResponse>(TestContext.Current.CancellationToken);

            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.NotNull(result);
            Assert.True(result.Enabled);
            Assert.Equal(2, result.MaxWorkers);
            Assert.Equal(8, result.MaxTrackedFlows);
            Assert.Equal(1, result.AllocatedWorkers);
            Assert.Equal(1, result.TrackedFlows);
            var worker = Assert.Single(result.Workers);
            Assert.Equal("orders", worker.FlowId);
            Assert.Equal("Ready", worker.State);
            Assert.Equal(1234, worker.ProcessId);
            Assert.DoesNotContain("Generation", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Fact]
    public async Task WorkerDiagnostics_ReportsStartupBackoffForOperatorRecovery()
    {
        await using var supervisor = new WorkerSupervisor(new WorkerSupervisorOptions(1, 4, TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(2)), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkerSupervisor>.Instance,
            (_, _) => Task.FromException<IWorkerProcess>(new IOException("worker could not start")));
        await Assert.ThrowsAsync<IOException>(() => supervisor.EnsureStartedAsync("orders", TestContext.Current.CancellationToken));
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(supervisor);
        builder.Services.AddSingleton<ProcessingCoordinator>();
        await using var app = builder.Build();
        app.MapProcessingEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            using var response = await http.GetAsync("/api/workspace/processing/workers", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<FlowWorkerPoolResponse>(TestContext.Current.CancellationToken);

            Assert.NotNull(result);
            var worker = Assert.Single(result.Workers);
            Assert.Equal("Backoff", worker.State);
            Assert.Equal(1, worker.ConsecutiveFailures);
            Assert.NotNull(worker.RetryAfter);
            Assert.Equal("Worker startup failed.", worker.Error);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task Backlog_ReturnsExactMetadataCountersWithoutPayloads(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        fixture.Store();
        var database = new WorkspaceDatabase(fixture.Factory, new DatabasePayloadCodec("primary", fixture.KeyVariable), true);
        var store = new RuntimeConfigurationStore(Options.Create(new MulseOptions { RuntimeStatePath = fixture.StatePath }), new FakeHostEnvironment(), database: database);
        await database.OperationsAsync(session =>
        {
            var key = WorkspaceDocument.Identity("execution");
            session.Db.Executions.Add(new() { Key = key, ExecutionId = "execution", State = "Held", Definition = System.Text.Encoding.UTF8.GetBytes("private-definition-sentinel") });
            foreach (var state in new[] { "Pending", "Pending", "Claimed", "Held", "Completed", "Abandoned" })
                session.Db.Messages.Add(new() { Id = Guid.NewGuid(), State = state, Payload = System.Text.Encoding.UTF8.GetBytes("private-message-sentinel") });
            foreach (var state in new[] { "Unknown", "Unknown", "InFlight", "Succeeded" })
                session.Db.Deliveries.Add(new() { Key = WorkspaceDocument.Identity(state, Guid.NewGuid().ToString()), Id = Guid.NewGuid(), ExecutionKey = key, State = state });
            return Task.FromResult(true);
        }, true, TestContext.Current.CancellationToken);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(database);
        builder.Services.AddSingleton<IRuntimeConfigurationStore>(store);
        builder.Services.Configure<FlowHistoryOptions>(options => options.MaxPendingMessages = 17);
        builder.Services.AddSingleton<ProcessingCoordinator>();
        await using var app = builder.Build();
        app.MapProcessingEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var client = new MulseApiClient(http);
            var response = await client.GetProcessingBacklogAsync(TestContext.Current.CancellationToken);
            Assert.True(response.DurableInboxSupported);
            Assert.Equal(4, response.UnfinishedMessages);
            Assert.Equal(2, response.PendingMessages);
            Assert.Equal(1, response.ClaimedMessages);
            Assert.Equal(1, response.HeldMessages);
            Assert.Equal(1, response.HeldExecutions);
            Assert.Equal(2, response.UnknownDeliveries);
            Assert.Equal(1, response.InFlightDeliveries);
            Assert.Equal(17, response.MaxPendingMessages);
            using var raw = await http.GetAsync("/api/workspace/processing/backlog", TestContext.Current.CancellationToken);
            Assert.True(raw.Headers.CacheControl!.NoStore);
            var json = await raw.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("private-definition-sentinel", json);
            Assert.DoesNotContain("private-message-sentinel", json);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Theory]
    [InlineData("Processing:ShutdownDrainSeconds", "0")]
    [InlineData("Processing:ShutdownDrainSeconds", "3601")]
    [InlineData("Processing:MaxConcurrentExecutions", "0")]
    [InlineData("Processing:MaxConcurrentExecutions", "10001")]
    [InlineData("Processing:MaxConcurrentExecutionsPerFlow", "0")]
    [InlineData("Processing:MaxConcurrentExecutionsPerFlow", "10001")]
    [InlineData("Persistence:History:MaxPendingMessages", "0")]
    [InlineData("Persistence:History:MaxPendingMessages", "1000001")]
    public void InvalidCapacityOrDrainOptions_AreRejected(string key, string value)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        var registrations = new ServiceCollection().AddLogging();
        registrations.AddMulsePlatform(config, AppContext.BaseDirectory);
        using var services = registrations.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() =>
        {
            if (key.StartsWith("Processing:", StringComparison.Ordinal)) _ = services.GetRequiredService<IOptions<ProcessingOptions>>().Value;
            else _ = services.GetRequiredService<IOptions<FlowHistoryOptions>>().Value;
        });
    }

    private sealed class ReconciliationWorker : IWorkerProcess
    {
        private int _stopCalls;
        private int _disposeCalls;

        public int ProcessId => 2345;
        public string Generation => "reconciliation-generation";
        public bool HasExited { get; private set; }
        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _stopCalls) == 1) throw new IOException("Simulated stop failure.");
            HasExited = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Increment(ref _disposeCalls) == 1) throw new IOException("Simulated cleanup failure.");
            HasExited = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class DiagnosticsWorker : IWorkerProcess
    {
        public int ProcessId => 1234;
        public string Generation => "internal-generation";
        public bool HasExited { get; private set; }
        public Task PingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            HasExited = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync()
        {
            HasExited = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RejectRuntime : IFlowRuntime
    {
        public IReadOnlyList<PipelineDefinition> GetConfiguredFlows() => [];
        public Task<FlowExecutionResult> ExecuteAsync(string flowId, CancellationToken token) => throw new InvalidOperationException("Paused runtime was invoked.");
        public Task<FlowExecutionResult?> ReleaseDueBatchAsync(string flowId, CancellationToken token) => throw new InvalidOperationException("Paused runtime was invoked.");
        public Task<FlowExecutionResult> ReleaseCollectedBatchAsync(string flowId, string instanceId, int count, CancellationToken token) => throw new InvalidOperationException("Paused runtime was invoked.");
        public Task<FlowExecutionResult?> ResumeRetryAsync(FlowRetryState retry, CancellationToken token) => throw new InvalidOperationException("Paused runtime was invoked.");
        public Task<FlowExecutionResult> RetrySourceOutcomesAsync(string flowId, CancellationToken token) => throw new InvalidOperationException("Paused runtime was invoked.");
        public Task<FlowExecutionResult> ReconcileNativeEffectAsync(string flowId, string instanceId, string effectId, string evidence, IntegrationBatch? output, CancellationToken token)
            => throw new InvalidOperationException("Paused runtime was invoked.");
    }
}
