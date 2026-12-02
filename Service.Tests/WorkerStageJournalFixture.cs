using System.Security.Cryptography;

namespace Service.Tests;

internal sealed class WorkerStageJournalFixture : IDisposable
{
    private readonly WorkspacePersistenceTests.DatabaseFixture _fixture = new("Sqlite");
    private readonly (RuntimeConfigurationStore Store, FlowJournal Journal) _pair;

    public WorkerStageJournalFixture() => _pair = _fixture.Journal();

    public async Task ConnectAsync(WorkerProcess worker, string flowId, string executionId, CancellationToken cancellationToken)
    {
        var context = new FlowExecutionContext(flowId, executionId, DateTimeOffset.UtcNow);
        var incarnation = Guid.NewGuid();
        var assignment = await _pair.Journal.BeginWorkerExecutionAsync(new() { Id = flowId }, context, incarnation, cancellationToken);
        var session = new WorkerJournalSession(new FencedWorkerExecutionJournal(_pair.Journal, incarnation, assignment),
            flowId, executionId, worker.Generation);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var server = new WorkerJournalRpcServer(session, token);
        await worker.ConnectJournalAsync(executionId, token, server.ServeAsync, cancellationToken);
    }

    public void Dispose() => _fixture.Dispose();
}
