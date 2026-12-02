using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Mulse.Modules.Execution;

namespace Service.Tests;

public sealed class WorkerRecoveryJournalTests
{
    private static IntegrationBatch Batch(string text) => new([new("message", BinaryData.FromString(text), "text/plain", new Dictionary<string, string>())]);
    private static FlowExecutionContext Context(string flow, string execution) => new(flow, execution, DateTimeOffset.UtcNow);

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task JournalMutationsRejectAnotherFlowsExecutionWithoutChangingPersistedState(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var owner = Context("orders", "shared-run");
        var other = Context("invoices", "SHARED-RUN");
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        var input = Batch("input");
        const string stage = "delivery:0:deliver:0";
        await pair.Journal.BeginAsync(new() { Id = "orders" }, owner, default);
        await pair.Journal.StageAsync(owner, stage, "Started", input, null, default);
        var intent = await pair.Journal.PrepareDeliveryIntentAsync(owner, stage, action, input, default);
        await pair.Journal.DeliveryStateAsync(owner, stage, "InFlight", default);
        using var before = fixture.Factory.CreateDbContext();
        var beforeExecution = await before.Executions.AsNoTracking().SingleAsync();
        var beforeEvents = await before.ExecutionEvents.CountAsync();
        var beforeDelivery = await before.Deliveries.AsNoTracking().SingleAsync();

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishAsync(other, "Completed", null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageAsync(other, stage, "Succeeded", input, null, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(other, stage, action, input, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(other, "another-stage", action, input, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(other, stage, "Succeeded", default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeAsync(
            new() { FlowId = other.FlowId, ExecutionId = other.ExecutionId, StageId = stage }, false, default));
        Assert.Empty(other.CapturedResponses);

        using var after = fixture.Factory.CreateDbContext();
        var afterExecution = await after.Executions.AsNoTracking().SingleAsync();
        var afterDelivery = await after.Deliveries.AsNoTracking().SingleAsync();
        Assert.Equal(beforeExecution.State, afterExecution.State);
        Assert.Equal(beforeExecution.Definition, afterExecution.Definition);
        Assert.Equal(beforeEvents, await after.ExecutionEvents.CountAsync());
        Assert.Equal(intent.Id, afterDelivery.Id);
        Assert.Equal(beforeDelivery.State, afterDelivery.State);
        Assert.Equal(beforeDelivery.Payload, afterDelivery.Payload);
        Assert.Single(await after.Deliveries.ToArrayAsync());

        var matchingOwner = Context("ORDERS", "SHARED-RUN");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(matchingOwner, stage, "Succeeded", default));
        await pair.Journal.DeliveryStateAsync(owner, stage, "Succeeded", default);
        await pair.Journal.FinishAsync(owner, "Completed", null, default);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await completed.Executions.SingleAsync()).State);
        Assert.Equal("Succeeded", (await completed.Deliveries.SingleAsync()).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task InboxClaimAndCompletionRejectAnotherFlowsExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var owner = Context("orders", "shared-run");
        var other = Context("invoices", "SHARED-RUN");
        await pair.Journal.BeginAsync(new() { Id = "orders" }, owner, default);
        var claimedId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:claimed", claimedId, Batch("claimed"), default);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:pending", pendingId, Batch("pending"), default);
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:claimed", owner, default)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:pending", other, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(other, "flow-link:claimed", true, default));
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == claimedId)).State);
            Assert.Equal("Pending", (await db.Messages.SingleAsync(row => row.Id == pendingId)).State);
        }
        var matchingOwner = Context("ORDERS", "SHARED-RUN");
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:pending", matchingOwner, default));
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:pending", owner, default)).Payloads);
        await pair.Journal.CompleteAsync(owner, "flow-link:claimed", true, default);
        await pair.Journal.CompleteAsync(owner, "flow-link:pending", true, default);

        var standaloneOwner = Context("orders", "standalone-run");
        var standaloneOther = Context("invoices", "STANDALONE-RUN");
        var standaloneId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:standalone", standaloneId, Batch("standalone"), default);
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:standalone", standaloneOwner, default)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(standaloneOther, "flow-link:standalone", true, default));
        using (var db = fixture.Factory.CreateDbContext())
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == standaloneId)).State);
        await pair.Journal.CompleteAsync(standaloneOwner, "flow-link:standalone", true, default);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.All(await completed.Messages.ToArrayAsync(), message => Assert.Equal("Completed", message.State));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task StandaloneClaimReservesExecutionIdentityAcrossChannelsAndRestart(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var owner = Context("orders", "standalone-run");
        var other = Context("invoices", "STANDALONE-RUN");
        var claimedId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:first", claimedId, Batch("first"), default);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:second", pendingId, Batch("second"), default);
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:first", owner, default)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:second", other, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(new() { Id = "invoices" }, other, default));
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Empty(db.Executions);
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == claimedId)).State);
            Assert.Equal("Pending", (await db.Messages.SingleAsync(row => row.Id == pendingId)).State);
        }

        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.ClaimAsync("flow-link:second", other, default));
        var matchingOwner = Context("ORDERS", "STANDALONE-RUN");
        Assert.Single((await restarted.Journal.ClaimAsync("flow-link:second", matchingOwner, default)).Payloads);
        await restarted.Journal.CompleteAsync(matchingOwner, "flow-link:first", true, default);
        await restarted.Journal.BeginAsync(new() { Id = "ORDERS" }, matchingOwner, default);
        await restarted.Journal.CompleteAsync(matchingOwner, "flow-link:second", true, default);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.Equal("orders", (await completed.Messages.SingleAsync(row => row.Id == claimedId)).FlowId);
        Assert.Equal("Completed", (await completed.Messages.SingleAsync(row => row.Id == claimedId)).State);
        Assert.Equal("Completed", (await completed.Messages.SingleAsync(row => row.Id == pendingId)).State);
        Assert.Equal("Running", (await completed.Executions.SingleAsync()).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task ConcurrentStandaloneClaimsCannotAssignOneExecutionToTwoFlows(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var orders = Context("orders", "shared-run");
        var invoices = Context("invoices", "SHARED-RUN");
        var ordersId = Guid.NewGuid();
        var invoicesId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", ordersId, Batch("orders"), default);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:invoices", invoicesId, Batch("invoices"), default);

        async Task<bool> Claim(string channel, FlowExecutionContext context)
        {
            try { return (await pair.Journal.ClaimAsync(channel, context, default)).Count == 1; }
            catch (FlowDurabilityException exception)
            {
                Assert.Contains("conflicting flow ownership", exception.Message);
                return false;
            }
        }
        var results = await Task.WhenAll(Claim("flow-link:orders", orders), Claim("flow-link:invoices", invoices));
        Assert.Single(results, result => result);
        using var db = fixture.Factory.CreateDbContext();
        var messages = await db.Messages.AsNoTracking().ToArrayAsync();
        var winner = results[0] ? orders : invoices;
        var winningId = results[0] ? ordersId : invoicesId;
        Assert.Equal("Claimed", messages.Single(row => row.Id == winningId).State);
        Assert.Equal(winner.FlowId, messages.Single(row => row.Id == winningId).FlowId);
        Assert.Equal("Pending", messages.Single(row => row.Id != winningId).State);
        Assert.Empty(db.Executions);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task TargetedRecoveryRejectsConflictingRetainedMessageOwnershipAtomically(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var owner = Context("orders", "orders-run");
        var independent = Context("invoices", "invoices-run");
        await pair.Journal.BeginAsync(new() { Id = owner.FlowId }, owner, default);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        var messageId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:input", messageId, Batch("input"), default);
        await pair.Journal.ClaimAsync("flow-link:input", owner, default);
        await pair.Journal.PrepareDeliveryIntentAsync(owner, "delivery:0:deliver:0",
            new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default);
        await pair.Journal.DeliveryStateAsync(owner, "delivery:0:deliver:0", "InFlight", default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(owner.FlowId, owner.ExecutionId, incarnation, default);
        using (var db = fixture.Factory.CreateDbContext())
        {
            (await db.Messages.SingleAsync(row => row.Id == messageId)).FlowId = "invoices";
            await db.SaveChangesAsync();
        }
        var error = await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ReconcileStoppedWorkerAsync(owner.FlowId, owner.ExecutionId, incarnation, assignment, default));
        Assert.Contains("conflicting flow ownership", error.Message);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(owner, "flow-link:input", true, default));
        using var after = fixture.Factory.CreateDbContext();
        Assert.All(await after.Executions.AsNoTracking().ToArrayAsync(), execution => Assert.Equal("Running", execution.State));
        Assert.Equal("Claimed", (await after.Messages.SingleAsync(row => row.Id == messageId)).State);
        Assert.Equal("InFlight", (await after.Deliveries.SingleAsync()).State);
        Assert.Equal(0, await after.ExecutionEvents.CountAsync(row => row.Stage == "recovery"));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task BeginningAnExecutionRejectsAnotherFlowsIdentityWithoutChangingItsJournal(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var original = Context("orders", "shared-run");
        await pair.Journal.BeginAsync(new() { Id = "orders" }, original, default);
        await pair.Journal.FinishAsync(original, "Completed", null, default);

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(
            new() { Id = "invoices" }, Context("invoices", "SHARED-RUN"), default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(
            new() { Id = "invoices" }, Context("orders", "new-run"), default));

        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.AsNoTracking().SingleAsync();
        Assert.Equal("orders", execution.FlowId);
        Assert.Equal("Completed", execution.State);
        Assert.Equal(2, await db.ExecutionEvents.CountAsync());

        await pair.Journal.BeginAsync(new() { Id = "ORDERS" }, Context("ORDERS", "SHARED-RUN"), default);
        using var resumedDb = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await resumedDb.Executions.AsNoTracking().SingleAsync()).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SyntheticStoppedWorkerRecoveryHoldsUncertainEffectWithoutTouchingOtherRunningFlow(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var interrupted = Context("orders", "orders-run");
        var independent = Context("invoices", "invoices-run");
        await pair.Journal.BeginAsync(new() { Id = interrupted.FlowId }, interrupted, default);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, default);
        foreach (var context in new[] { interrupted, independent })
        {
            var channel = "http:" + context.FlowId;
            await pair.Journal.EnqueueAsync(channel, context.FlowId, Guid.NewGuid(), Batch(context.FlowId), default);
            await pair.Journal.ClaimAsync(channel, context, default);
            await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0",
                new() { Deliver = new() { Module = "deliver" } }, Batch(context.FlowId), default);
            await pair.Journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", default);
        }
        using (FlowJournal.EnterLocalOwnerScope(interrupted))
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = "orders", ExecutionId = "orders-run", StageId = "delivery:0:deliver:0" }, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(interrupted.FlowId, interrupted.ExecutionId, incarnation, default);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ReconcileStoppedWorkerAsync("invoices", "orders-run", incarnation, assignment, default));
        await pair.Journal.ReconcileStoppedWorkerAsync("ORDERS", "orders-run", incarnation, assignment, default);
        using var db = fixture.Factory.CreateDbContext();
        var executions = await db.Executions.AsNoTracking().ToArrayAsync();
        Assert.Equal("Held", executions.Single(row => row.ExecutionId == "orders-run").State);
        Assert.Equal("Running", executions.Single(row => row.ExecutionId == "invoices-run").State);
        var deliveries = await db.Deliveries.AsNoTracking().ToArrayAsync();
        Assert.Equal("Unknown", deliveries.Single(row => row.ExecutionKey == executions.Single(e => e.ExecutionId == "orders-run").Key).State);
        Assert.Equal("InFlight", deliveries.Single(row => row.ExecutionKey == executions.Single(e => e.ExecutionId == "invoices-run").Key).State);
        var messages = await db.Messages.AsNoTracking().ToArrayAsync();
        Assert.Equal("Held", messages.Single(row => row.ExecutionId == "orders-run").State);
        Assert.Equal("Claimed", messages.Single(row => row.ExecutionId == "invoices-run").State);
        Assert.Equal(1, await db.ExecutionEvents.CountAsync(row => row.Stage == "recovery"));
        Assert.Single(pair.Store.GetState().PendingRetries);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ReconcileStoppedWorkerAsync("orders", "orders-run", incarnation, assignment, default));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ReconcileStoppedWorkerAsync("orders", "missing", incarnation, assignment, default));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SyntheticStoppedWorkerWithSavedRetryAndNoUncertainDeliveryRemainsRetryable(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "saved-retry");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        await pair.Journal.EnqueueAsync("http:orders", "orders", Guid.NewGuid(), Batch("input"), default);
        await pair.Journal.ClaimAsync("http:orders", context, default);
        await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default);
        using (FlowJournal.EnterLocalOwnerScope(context))
            await pair.Store.UpsertRetryStateAsync(new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "delivery:0:deliver:0" }, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Prepared", (await db.Deliveries.SingleAsync()).State);
        Assert.Equal("Held", (await db.Messages.SingleAsync()).State);
        Assert.Equal(context.ExecutionId, Assert.Single(pair.Store.GetState().PendingRetries).ExecutionId);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task SyntheticStoppedWorkerWithoutSavedRetryIsHeld(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "no-retry");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        await pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync()).State);
        Assert.Empty(db.Retries);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RecoveryWithLostCommitAcknowledgementRequiresInspectionAndDoesNotRecoverTwice(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "lost-ack");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), default);
        await pair.Journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", default);
        var incarnation = Guid.NewGuid();
        var assignment = await pair.Journal.SeedLegacyWorkerAssignmentAsync(context.FlowId, context.ExecutionId, incarnation, default);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.ReconcileStoppedWorkerAsync(context.FlowId, context.ExecutionId, incarnation, assignment, default));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync()).State);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync()).State);
        Assert.Equal(1, await db.ExecutionEvents.CountAsync(row => row.Stage == "recovery"));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RuntimeJournalInterfaceRestoresCompletedDeliveryResponses(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        IFlowExecutionJournal journal = pair.Journal;
        var context = Context("orders", "completed-delivery");
        var action = new DeliveryActionDefinition { Deliver = new() { Module = "deliver" } };
        var batch = Batch("input");
        await journal.BeginAsync(new() { Id = context.FlowId }, context, default);
        var prepared = await journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", action, batch, default);
        Assert.Equal("Prepared", prepared.State);
        await journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", default);
        context.CaptureResponse(Batch("response"));
        await journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "Succeeded", default);
        var resumed = Context(context.FlowId, context.ExecutionId);
        var completed = await journal.PrepareDeliveryIntentAsync(resumed, "delivery:0:deliver:0", action, batch, default);
        Assert.Equal(prepared.Id, completed.Id);
        Assert.Equal("Succeeded", completed.State);
        Assert.Equal("response", Assert.Single(resumed.CapturedResponses).GetText());
    }

    [Theory]
    [InlineData("Json")]
    [InlineData("Sqlite")]
    public async Task RuntimeJournalRegistrationMatchesPersistenceProvider(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Persistence:Provider"] = provider,
            ["ConnectionStrings:Mulse"] = "Data Source=" + Path.Combine(fixture.DirectoryPath, "registration.db") + ";Pooling=False",
            ["Mulse:RuntimeStatePath"] = fixture.StatePath
        }).Build();
        var delivered = new List<IntegrationBatch>();
        var flow = new PipelineDefinition
        {
            Id = "orders", Enabled = true,
            Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parse", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }],
            Deliveries = [new() { Render = new() { Module = "render" }, Delivers = [new() { Deliver = new() { Module = "deliver" } }] }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fetch", Batch("input")))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("render"))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));
        var registrations = new ServiceCollection().AddLogging().AddSingleton<IHostEnvironment>(new FakeHostEnvironment());
        registrations.AddMulsePlatform(configuration, fixture.DirectoryPath);
        registrations.AddSingleton<IFlowDefinitionService>(new FakeFlowDefinitionService(flow));
        registrations.AddSingleton<IModuleCatalog>(catalog);
        using var services = registrations.BuildServiceProvider();
        var result = await services.GetRequiredService<FlowRuntime>().ExecuteAsync(flow.Id, default);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Equal("input", Assert.Single(Assert.Single(delivered).Payloads).GetText());
        if (provider == "Sqlite")
        {
            var journal = services.GetRequiredService<FlowJournal>();
            Assert.Same(journal, services.GetRequiredService<IFlowExecutionJournal>());
            Assert.Same(journal, services.GetRequiredService<IDurableInbox>());
            Assert.Equal("Completed", Assert.Single(await journal.ListAsync(flow.Id, 10, default)).State);
        }
        else
        {
            Assert.Null(services.GetService<IFlowExecutionJournal>());
            Assert.Null(services.GetService<IDurableInbox>());
        }
    }
}
