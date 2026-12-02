using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Mulse.Persistence;

namespace Service.Tests;

public sealed class StorageMigrationSafetyTests
{
    [Fact]
    public async Task SchemaPreparation_IsOptInAndOnlyCreatesAnEmptyTargetSchema()
    {
        using var source = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        using var target = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        await source.Store().SetMaintenanceAsync(true, TestContext.Current.CancellationToken);
        target.Store();
        using (var context = target.Factory.CreateDbContext()) await context.Database.EnsureDeletedAsync(TestContext.Current.CancellationToken);
        var database = Open(source);
        using var guard = new Guard();
        var id = Guid.NewGuid();
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.TransferAsync(target.Factory, guard, id, Fingerprint, false, false, null, TestContext.Current.CancellationToken));
        var preview = await database.TransferAsync(target.Factory, guard, id, Fingerprint, true, false, null, TestContext.Current.CancellationToken);
        using (var context = target.Factory.CreateDbContext())
        {
            Assert.Empty(context.Workspaces);
            Assert.Equal(6, context.Database.GetAppliedMigrations().Count());
        }
        Assert.False(database.IsMigrationSourceSealed);
        Assert.True((await database.TransferAsync(target.Factory, guard, id, Fingerprint, false, true, preview.SourceVersion, TestContext.Current.CancellationToken)).Completed);
    }

    [Fact]
    public async Task ExistingOldSchema_IsNotUpgradedEvenWhenPreparationWasRequested()
    {
        using var source = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        using var target = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        await source.Store().SetMaintenanceAsync(true, TestContext.Current.CancellationToken);
        target.Store();
        using var old = target.Factory.CreateDbContext();
        var previous = old.Database.GetAppliedMigrations().ToArray()[^2];
        await old.GetService<IMigrator>().MigrateAsync(previous, TestContext.Current.CancellationToken);
        var database = Open(source);
        using var guard = new Guard();
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.TransferAsync(target.Factory, guard, Guid.NewGuid(), Fingerprint, true, false, null, TestContext.Current.CancellationToken));
        Assert.Equal(5, old.Database.GetAppliedMigrations().Count());
        Assert.False(database.IsMigrationSourceSealed);
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task WorkerAssignmentMigrationPreservesExistingExecutions(string provider)
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var pair = fixture.Journal();
        var context = new FlowExecutionContext("orders", "existing", DateTimeOffset.UtcNow);
        await pair.Journal.BeginAsync(new() { Id = context.FlowId }, context, TestContext.Current.CancellationToken);
        using var db = fixture.Factory.CreateDbContext();
        var previous = db.Database.GetAppliedMigrations().ToArray()[^2];
        await db.GetService<IMigrator>().MigrateAsync(previous, TestContext.Current.CancellationToken);
        await db.Database.MigrateAsync(cancellationToken: TestContext.Current.CancellationToken);
        var execution = await db.Executions.AsNoTracking().SingleAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(context.ExecutionId, execution.ExecutionId);
        Assert.Equal(context.FlowId, execution.FlowId);
        Assert.Equal("Running", execution.State);
        Assert.Null(execution.WorkerIncarnation);
        Assert.Null(execution.WorkerAssignment);
        Assert.Equal(1, await db.ExecutionEvents.CountAsync(cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [MemberData(nameof(WorkspacePersistenceTests.Providers), MemberType = typeof(WorkspacePersistenceTests))]
    public async Task MidCopyFailure_RollsBackAllTargetRowsWithoutSealingSource(string provider)
    {
        using var source = new WorkspacePersistenceTests.DatabaseFixture(provider);
        using var target = new WorkspacePersistenceTests.DatabaseFixture(provider);
        var store = source.Store();
        await store.UpsertRetryStateAsync(new() { FlowId = "orders", ExecutionId = "run", StageId = "parse:source" }, TestContext.Current.CancellationToken);
        await store.SetMaintenanceAsync(true, TestContext.Current.CancellationToken);
        target.Store();
        using (var context = target.Factory.CreateDbContext()) await context.Workspaces.ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
        var database = Open(source);
        using var guard = new Guard();
        var id = Guid.NewGuid();
        var preview = await database.TransferAsync(target.Factory, guard, id, Fingerprint, false, false, null, TestContext.Current.CancellationToken);
        target.Failure.OnRetryWrite = () => throw new IOException("Simulated target insertion failure before commit.");
        await Assert.ThrowsAsync<IOException>(() => database.TransferAsync(target.Factory, guard, id, Fingerprint, false, true, preview.SourceVersion, TestContext.Current.CancellationToken));
        using var after = target.Factory.CreateDbContext();
        Assert.Empty(after.Workspaces);
        Assert.Empty(after.Retries);
        Assert.False(database.IsMigrationSourceSealed);
        Assert.True(source.Store().GetState().MaintenanceRequested);
        target.Failure.OnRetryWrite = null;
        Assert.True((await database.TransferAsync(target.Factory, guard, id, Fingerprint, false, true, preview.SourceVersion, TestContext.Current.CancellationToken)).Completed);
    }

    [Fact]
    public async Task MultipleBatches_AreCopiedAndVerifiedWithoutDroppingSnapshotHistory()
    {
        using var source = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        using var target = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        await source.Store().SetMaintenanceAsync(true, TestContext.Current.CancellationToken);
        target.Store();
        using (var context = target.Factory.CreateDbContext()) await context.Workspaces.ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
        var database = Open(source);
        await database.OperationsAsync(session =>
        {
            for (var index = 0; index < 405; index++)
                session.Db.Messages.Add(new() { Id = Guid.NewGuid(), State = "Snapshot", Payload = System.Text.Encoding.UTF8.GetBytes("{\"index\":" + index + "}") });
            return Task.FromResult(true);
        }, true, TestContext.Current.CancellationToken);
        using var guard = new Guard();
        var id = Guid.NewGuid();
        var preview = await database.TransferAsync(target.Factory, guard, id, Fingerprint, false, false, null, TestContext.Current.CancellationToken);
        Assert.Equal(405, Assert.Single(preview.Tables, row => row.Table == "Messages").Rows);
        var migrated = await database.TransferAsync(target.Factory, guard, id, Fingerprint, false, true, preview.SourceVersion, TestContext.Current.CancellationToken);
        Assert.Equal(preview.Tables, migrated.Tables);
        using var copied = target.Factory.CreateDbContext();
        Assert.Equal(405, copied.Messages.Count());
    }

    private const string Fingerprint = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
    private static WorkspaceDatabase Open(WorkspacePersistenceTests.DatabaseFixture fixture)
    {
        var database = new WorkspaceDatabase(fixture.Factory, new DatabasePayloadCodec("primary", fixture.KeyVariable), false);
        Assert.NotNull(database.Load());
        return database;
    }
    private sealed class Guard : IWorkspaceOwnershipGuard
    {
        public void EnsureAvailable() { }
        public void Dispose() { }
    }
}
