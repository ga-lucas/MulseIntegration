using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Mulse.Persistence;

namespace Service.Tests;

// Constructs historical assignment states for fencing tests. It is not a safe handoff or a production API.
internal static class LegacyWorkerAssignmentFixture
{
    private static readonly ConditionalWeakTable<FlowJournal, WorkspaceDatabase> Databases = new();

    public static void Register(FlowJournal journal, WorkspaceDatabase database) => Databases.Add(journal, database);

    public static async Task<Guid> SeedLegacyWorkerAssignmentAsync(this FlowJournal journal, string flowId, string executionId,
        Guid incarnation, CancellationToken cancellationToken)
    {
        Validate(flowId, executionId, incarnation);
        var assignment = Guid.NewGuid();
        try
        {
            return await Databases.GetValue(journal, _ => throw new InvalidOperationException("Journal is not registered with the test fixture."))
                .OperationsAsync(async session =>
                {
                    var execution = await FindAsync(session, flowId, executionId, cancellationToken);
                    if (execution.State != "Running" || execution.WorkerIncarnation is not null || execution.WorkerAssignment is not null)
                        throw new FlowDurabilityException("The execution is not running or already has a worker assignment; inspect its persisted state.");
                    if (await session.Db.Executions.AnyAsync(row => row.FlowKey == execution.FlowKey && row.Key != execution.Key
                        && (row.State == "Running" || row.WorkerIncarnation != null || row.WorkerAssignment != null), cancellationToken))
                        throw new FlowDurabilityException("This flow has another running or worker-assigned execution; no worker was assigned.");
                    execution.WorkerIncarnation = incarnation;
                    execution.WorkerAssignment = assignment;
                    return assignment;
                }, true, cancellationToken);
        }
        catch (Exception exception) when (exception is not (FlowDurabilityException or ArgumentException)
            && !(cancellationToken.IsCancellationRequested && exception is OperationCanceledException))
        {
            throw new FlowDurabilityException("Test fixture assignment storage failed.", exception);
        }
    }

    public static async Task ClearLegacyWorkerAssignmentAsync(this FlowJournal journal, string flowId, string executionId,
        Guid incarnation, Guid assignment, CancellationToken cancellationToken)
    {
        Validate(flowId, executionId, incarnation);
        if (assignment == Guid.Empty) throw new ArgumentException("A nonempty worker assignment is required.", nameof(assignment));
        try
        {
            await Databases.GetValue(journal, _ => throw new InvalidOperationException("Journal is not registered with the test fixture."))
                .OperationsAsync(async session =>
                {
                    var execution = await FindAsync(session, flowId, executionId, cancellationToken);
                    if (execution.WorkerIncarnation != incarnation || execution.WorkerAssignment != assignment)
                        throw new FlowDurabilityException("The worker assignment no longer matches; no ownership was released.");
                    execution.WorkerIncarnation = null;
                    execution.WorkerAssignment = null;
                    return true;
                }, true, cancellationToken);
        }
        catch (Exception exception) when (exception is not (FlowDurabilityException or ArgumentException)
            && !(cancellationToken.IsCancellationRequested && exception is OperationCanceledException))
        {
            throw new FlowDurabilityException("Test fixture revocation storage failed.", exception);
        }
    }

    private static async Task<ExecutionRecord> FindAsync(OperationalSession session, string flowId, string executionId,
        CancellationToken cancellationToken)
    {
        var key = WorkspaceDocument.Identity(executionId);
        var execution = await session.Db.Executions.SingleOrDefaultAsync(row => row.Key == key, cancellationToken)
            ?? throw new FlowDurabilityException("The execution was not found; no changes were made.");
        if (execution.FlowKey != WorkspaceDocument.Identity(flowId))
            throw new FlowDurabilityException("The execution identity belongs to another flow; no changes were made.");
        return execution;
    }

    private static void Validate(string flowId, string executionId, Guid incarnation)
    {
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256) throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256) throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        if (incarnation == Guid.Empty) throw new ArgumentException("A nonempty host incarnation is required.", nameof(incarnation));
    }
}
