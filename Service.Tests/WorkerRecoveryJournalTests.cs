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
        await pair.Journal.BeginAsync(new() { Id = "orders" }, owner, TestContext.Current.CancellationToken);
        await pair.Journal.StageAsync(owner, stage, "Started", input, null, TestContext.Current.CancellationToken);
        var intent = await pair.Journal.PrepareDeliveryIntentAsync(owner, stage, action, input, TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateAsync(owner, stage, "InFlight", TestContext.Current.CancellationToken);
        using var before = fixture.Factory.CreateDbContext();
        var beforeExecution = await before.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var beforeEvents = await before.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken);
        var beforeDelivery = await before.Deliveries.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.FinishAsync(other, "Completed", null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.StageAsync(other, stage, "Succeeded", input, null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(other, stage, action, input, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.PrepareDeliveryIntentAsync(other, "another-stage", action, input, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.DeliveryStateAsync(other, stage, "Succeeded", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ValidateStageResumeAsync(new() { FlowId = other.FlowId, ExecutionId = other.ExecutionId, StageId = stage }, false, TestContext.Current.CancellationToken));
        Assert.Empty(other.CapturedResponses);

        using var after = fixture.Factory.CreateDbContext();
        var afterExecution = await after.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        var afterDelivery = await after.Deliveries.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(beforeExecution.State, afterExecution.State);
        Assert.Equal(beforeExecution.Definition, afterExecution.Definition);
        Assert.Equal(beforeEvents, await after.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(intent.Id, afterDelivery.Id);
        Assert.Equal(beforeDelivery.State, afterDelivery.State);
        Assert.Equal(beforeDelivery.Payload, afterDelivery.Payload);
        Assert.Single(await after.Deliveries.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken));

        var matchingOwner = Context("ORDERS", "SHARED-RUN");
        await pair.Journal.DeliveryStateAsync(matchingOwner, stage, "Succeeded", TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(matchingOwner, "Completed", null, TestContext.Current.CancellationToken);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.Equal("Completed", (await completed.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Succeeded", (await completed.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task InboxClaimAndCompletionRejectAnotherFlowsExecution(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var owner = Context("orders", "shared-run");
        var other = Context("invoices", "SHARED-RUN");
        await pair.Journal.BeginAsync(new() { Id = "orders" }, owner, TestContext.Current.CancellationToken);
        var claimedId = Guid.NewGuid();
        var pendingId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:claimed", claimedId, Batch("claimed"), TestContext.Current.CancellationToken);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:pending", pendingId, Batch("pending"), TestContext.Current.CancellationToken);
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:claimed", owner, TestContext.Current.CancellationToken)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:pending", other, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(other, "flow-link:claimed", true, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == claimedId, cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal("Pending", (await db.Messages.SingleAsync(row => row.Id == pendingId, cancellationToken: TestContext.Current.CancellationToken)).State);
        }
        var matchingOwner = Context("ORDERS", "SHARED-RUN");
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:pending", matchingOwner, TestContext.Current.CancellationToken)).Payloads);
        await pair.Journal.CompleteAsync(matchingOwner, "flow-link:claimed", true, TestContext.Current.CancellationToken);
        await pair.Journal.CompleteAsync(matchingOwner, "flow-link:pending", true, TestContext.Current.CancellationToken);

        var standaloneOwner = Context("orders", "standalone-run");
        var standaloneOther = Context("invoices", "STANDALONE-RUN");
        var standaloneId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:standalone", standaloneId, Batch("standalone"), TestContext.Current.CancellationToken);
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:standalone", standaloneOwner, TestContext.Current.CancellationToken)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(standaloneOther, "flow-link:standalone", true, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == standaloneId, cancellationToken: TestContext.Current.CancellationToken)).State);
        await pair.Journal.CompleteAsync(standaloneOwner, "flow-link:standalone", true, TestContext.Current.CancellationToken);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.All(await completed.Messages.ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), message => Assert.Equal("Completed", message.State));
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
        await pair.Journal.EnqueueConfirmedAsync("flow-link:first", claimedId, Batch("first"), TestContext.Current.CancellationToken);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:second", pendingId, Batch("second"), TestContext.Current.CancellationToken);
        Assert.Single((await pair.Journal.ClaimAsync("flow-link:first", owner, TestContext.Current.CancellationToken)).Payloads);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.ClaimAsync("flow-link:second", other, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(new() { Id = "invoices" }, other, TestContext.Current.CancellationToken));
        using (var db = fixture.Factory.CreateDbContext())
        {
            Assert.Empty(db.Executions);
            Assert.Equal("Claimed", (await db.Messages.SingleAsync(row => row.Id == claimedId, cancellationToken: TestContext.Current.CancellationToken)).State);
            Assert.Equal("Pending", (await db.Messages.SingleAsync(row => row.Id == pendingId, cancellationToken: TestContext.Current.CancellationToken)).State);
        }

        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.ClaimAsync("flow-link:second", other, TestContext.Current.CancellationToken));
        var matchingOwner = Context("ORDERS", "STANDALONE-RUN");
        Assert.Single((await restarted.Journal.ClaimAsync("flow-link:second", matchingOwner, TestContext.Current.CancellationToken)).Payloads);
        await restarted.Journal.CompleteAsync(matchingOwner, "flow-link:first", true, TestContext.Current.CancellationToken);
        await restarted.Journal.BeginAsync(new() { Id = "ORDERS" }, matchingOwner, TestContext.Current.CancellationToken);
        await restarted.Journal.CompleteAsync(matchingOwner, "flow-link:second", true, TestContext.Current.CancellationToken);
        using var completed = fixture.Factory.CreateDbContext();
        Assert.Equal("orders", (await completed.Messages.SingleAsync(row => row.Id == claimedId, cancellationToken: TestContext.Current.CancellationToken)).FlowId);
        Assert.Equal("Completed", (await completed.Messages.SingleAsync(row => row.Id == claimedId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Completed", (await completed.Messages.SingleAsync(row => row.Id == pendingId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Running", (await completed.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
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
        await pair.Journal.EnqueueConfirmedAsync("flow-link:orders", ordersId, Batch("orders"), TestContext.Current.CancellationToken);
        await pair.Journal.EnqueueConfirmedAsync("flow-link:invoices", invoicesId, Batch("invoices"), TestContext.Current.CancellationToken);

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
        var messages = await db.Messages.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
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
        await pair.Journal.BeginAsync(new() { Id = owner.FlowId }, owner, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        var messageId = Guid.NewGuid();
        await pair.Journal.EnqueueConfirmedAsync("flow-link:input", messageId, Batch("input"), TestContext.Current.CancellationToken);
        await pair.Journal.ClaimAsync("flow-link:input", owner, TestContext.Current.CancellationToken);
        await pair.Journal.PrepareDeliveryIntentAsync(owner, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateAsync(owner, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
        using (var db = fixture.Factory.CreateDbContext())
        {
            (await db.Messages.SingleAsync(row => row.Id == messageId, cancellationToken: TestContext.Current.CancellationToken)).FlowId = "invoices";
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RecoverInterruptedExecutionAsync(owner.FlowId, owner.ExecutionId, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.CompleteAsync(owner, "flow-link:input", true, TestContext.Current.CancellationToken));
        using var after = fixture.Factory.CreateDbContext();
        Assert.All(await after.Executions.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken), execution => Assert.Equal("Running", execution.State));
        Assert.Equal("Claimed", (await after.Messages.SingleAsync(row => row.Id == messageId, cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("InFlight", (await after.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(0, await after.ExecutionEvents.CountAsync(row => row.Stage == "recovery", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task BeginningAnExecutionRejectsAnotherFlowsIdentityWithoutChangingItsJournal(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var original = Context("orders", "shared-run");
        await pair.Journal.BeginAsync(new() { Id = "orders" }, original, TestContext.Current.CancellationToken);
        await pair.Journal.FinishAsync(original, "Completed", null, TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(new() { Id = "invoices" }, Context("invoices", "SHARED-RUN"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.BeginAsync(new() { Id = "invoices" }, Context("orders", "new-run"), TestContext.Current.CancellationToken));

        using var db = fixture.Factory.CreateDbContext();
        var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("orders", execution.FlowId);
        Assert.Equal("Completed", execution.State);
        Assert.Equal(2, await db.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));

        await pair.Journal.BeginAsync(new() { Id = "ORDERS" }, Context("ORDERS", "SHARED-RUN"), TestContext.Current.CancellationToken);
        using var resumedDb = fixture.Factory.CreateDbContext();
        Assert.Equal("Running", (await resumedDb.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task InterruptedExecutionRecoveryHoldsUncertainEffectWithoutTouchingOtherRunningFlow(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var interrupted = Context("orders", "orders-run");
        var independent = Context("invoices", "invoices-run");
        await pair.Journal.BeginAsync(new() { Id = interrupted.FlowId }, interrupted, TestContext.Current.CancellationToken);
        await pair.Journal.BeginAsync(new() { Id = independent.FlowId }, independent, TestContext.Current.CancellationToken);
        foreach (var context in new[] { interrupted, independent })
        {
            var channel = "http:" + context.FlowId;
            await pair.Journal.EnqueueAsync(channel, context.FlowId, Guid.NewGuid(), Batch(context.FlowId), TestContext.Current.CancellationToken);
            await pair.Journal.ClaimAsync(channel, context, TestContext.Current.CancellationToken);
            await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch(context.FlowId), TestContext.Current.CancellationToken);
            await pair.Journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
        }
        await pair.Store.UpsertRetryStateAsync(new() { FlowId = "orders", ExecutionId = "orders-run", StageId = "delivery:0:deliver:0" }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RecoverInterruptedExecutionAsync("invoices", "orders-run", TestContext.Current.CancellationToken));
        await pair.Journal.RecoverInterruptedExecutionAsync("ORDERS", "orders-run", TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        var executions = await db.Executions.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", executions.Single(row => row.ExecutionId == "orders-run").State);
        Assert.Equal("Running", executions.Single(row => row.ExecutionId == "invoices-run").State);
        var deliveries = await db.Deliveries.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Unknown", deliveries.Single(row => row.ExecutionKey == executions.Single(e => e.ExecutionId == "orders-run").Key).State);
        Assert.Equal("InFlight", deliveries.Single(row => row.ExecutionKey == executions.Single(e => e.ExecutionId == "invoices-run").Key).State);
        var messages = await db.Messages.AsNoTracking().ToArrayAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("Held", messages.Single(row => row.ExecutionId == "orders-run").State);
        Assert.Equal("Claimed", messages.Single(row => row.ExecutionId == "invoices-run").State);
        Assert.Equal(1, await db.ExecutionEvents.CountAsync(row => row.Stage == "recovery", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(pair.Store.GetState().PendingRetries);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RecoverInterruptedExecutionAsync("orders", "orders-run", TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => pair.Journal.RecoverInterruptedExecutionAsync("orders", "missing", TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task InterruptedExecutionWithSavedRetryAndNoUncertainDeliveryRemainsRetryable(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "saved-retry");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.EnqueueAsync("http:orders", "orders", Guid.NewGuid(), Batch("input"), TestContext.Current.CancellationToken);
        await pair.Journal.ClaimAsync("http:orders", context, TestContext.Current.CancellationToken);
        await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken);
        await pair.Store.UpsertRetryStateAsync(new() { FlowId = context.FlowId, ExecutionId = context.ExecutionId, StageId = "delivery:0:deliver:0" }, TestContext.Current.CancellationToken);
        await pair.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Retrying", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Prepared", (await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Held", (await db.Messages.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(context.ExecutionId, Assert.Single(pair.Store.GetState().PendingRetries).ExecutionId);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task InterruptedExecutionWithoutSavedRetryIsHeld(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "no-retry");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Empty(db.Retries);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task RecoveryWithLostCommitAcknowledgementRequiresInspectionAndDoesNotRecoverTwice(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = Context("orders", "lost-ack");
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        await pair.Journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", new() { Deliver = new() { Module = "deliver" } }, Batch("input"), TestContext.Current.CancellationToken);
        await pair.Journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
        fixture.CommitFailure.Fail = true;
        await Assert.ThrowsAsync<FlowDurabilityException>(() => pair.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken));
        fixture.CommitFailure.Fail = false;
        var restarted = fixture.Journal();
        await Assert.ThrowsAsync<FlowDurabilityException>(() => restarted.Journal.RecoverInterruptedExecutionAsync(context.FlowId, context.ExecutionId, TestContext.Current.CancellationToken));
        using var db = fixture.Factory.CreateDbContext();
        Assert.Equal("Held", (await db.Executions.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal("Unknown", (await db.Deliveries.SingleAsync(cancellationToken: TestContext.Current.CancellationToken)).State);
        Assert.Equal(1, await db.ExecutionEvents.CountAsync(row => row.Stage == "recovery", cancellationToken: TestContext.Current.CancellationToken));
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
        await journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        var prepared = await journal.PrepareDeliveryIntentAsync(context, "delivery:0:deliver:0", action, batch, TestContext.Current.CancellationToken);
        Assert.Equal("Prepared", prepared.State);
        await journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "InFlight", TestContext.Current.CancellationToken);
        context.CaptureResponse(Batch("response"));
        await journal.DeliveryStateAsync(context, "delivery:0:deliver:0", "Succeeded", TestContext.Current.CancellationToken);
        var resumed = Context(context.FlowId, context.ExecutionId);
        var completed = await journal.PrepareDeliveryIntentAsync(resumed, "delivery:0:deliver:0", action, batch, TestContext.Current.CancellationToken);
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
        var result = await services.GetRequiredService<FlowRuntime>().ExecuteAsync(flow.Id, TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Equal("input", Assert.Single(Assert.Single(delivered).Payloads).GetText());
        if (provider == "Sqlite")
        {
            var journal = services.GetRequiredService<FlowJournal>();
            Assert.Same(journal, services.GetRequiredService<IFlowExecutionJournal>());
            Assert.Same(journal, services.GetRequiredService<IDurableInbox>());
            Assert.Equal("Completed", Assert.Single(await journal.ListAsync(flow.Id, 10, TestContext.Current.CancellationToken)).State);
        }
        else
        {
            Assert.Null(services.GetService<IFlowExecutionJournal>());
            Assert.Null(services.GetService<IDurableInbox>());
        }
    }
}
