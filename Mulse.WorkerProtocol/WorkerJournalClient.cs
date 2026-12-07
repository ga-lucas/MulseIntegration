namespace Mulse.WorkerProtocol;

// A failed request has an unknown outcome and permanently faults this connection; it is never retried.
public sealed class WorkerJournalClient : IAsyncDisposable
{
    private readonly Stream _stream;
    private readonly string _flowId;
    private readonly string _executionId;
    private readonly string _generation;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _sequence;
    private bool _failed;
    private bool _finished;
    private bool _disposed;

    private WorkerJournalClient(Stream stream, string flowId, string executionId, string generation)
    {
        _stream = stream;
        _flowId = flowId;
        _executionId = executionId;
        _generation = generation;
    }

    public static async Task<WorkerJournalClient> ConnectAsync(Stream stream, string token, string flowId, string executionId,
        string generation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit)) throw new ArgumentException("A 256-bit hexadecimal credential is required.", nameof(token));
        if (string.IsNullOrWhiteSpace(flowId) || flowId.Length > 256) throw new ArgumentException("A flow ID of at most 256 characters is required.", nameof(flowId));
        if (string.IsNullOrWhiteSpace(executionId) || executionId.Length > 256) throw new ArgumentException("An execution ID of at most 256 characters is required.", nameof(executionId));
        if (string.IsNullOrWhiteSpace(generation) || generation.Length > 64) throw new ArgumentException("A generation of at most 64 characters is required.", nameof(generation));
        var connected = false;
        try
        {
            await WorkerJournalProtocol.WriteAsync(stream, new("hello", WorkerJournalProtocol.Version, 0, token, flowId, executionId, generation), cancellationToken).ConfigureAwait(false);
            var response = await WorkerJournalProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
            if (response != new WorkerJournalMessage("ready", WorkerJournalProtocol.Version, 0))
                throw new InvalidDataException("Invalid worker journal authentication response.");
            connected = true;
            return new WorkerJournalClient(stream, flowId, executionId, generation);
        }
        finally
        {
            if (!connected) await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async Task StageAsync(string stage, string state, string? detail, bool replaySafe, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(stage) || stage.Length > 1024) throw new ArgumentException("A stage of at most 1024 characters is required.", nameof(stage));
        if (state is not ("Started" or "Succeeded" or "Failed")) throw new ArgumentException("Invalid stage state.", nameof(state));
        if (detail is { Length: > 4096 }) throw new ArgumentException("Stage detail exceeds 4096 characters.", nameof(detail));
        if (replaySafe) throw new NotSupportedException("Replay-safe stages require host-side capability validation, which this prototype does not provide.");
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("A worker journal request is already in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker journal connection has failed; inspect persisted state before recovery.");
            if (_finished) throw new InvalidOperationException("The worker execution has already been finished.");
            if (_sequence == long.MaxValue) throw new InvalidOperationException("The worker journal request sequence is exhausted.");
            var completed = false;
            try
            {
                var sequence = ++_sequence;
                await WorkerJournalProtocol.WriteAsync(_stream, new("stage", WorkerJournalProtocol.Version, sequence,
                    FlowId: _flowId, ExecutionId: _executionId, Generation: _generation, Stage: stage, State: state,
                    Detail: detail, ReplaySafe: replaySafe), cancellationToken).ConfigureAwait(false);
                var response = await WorkerJournalProtocol.ReadAsync(_stream, cancellationToken).ConfigureAwait(false);
                if (response != new WorkerJournalMessage("ok", WorkerJournalProtocol.Version, sequence))
                    throw new InvalidDataException("Invalid worker journal response.");
                completed = true;
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
                throw new IOException("Worker journal request outcome is unknown; inspect persisted state before recovery. The request was not retried.", exception);
            }
            finally
            {
                if (!completed)
                {
                    _failed = true;
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally { _gate.Release(); }
    }

    public async Task FinishAsync(string state, string? detail, CancellationToken cancellationToken)
    {
        if (state is not ("Completed" or "Retrying" or "Suspended" or "Held" or "Failed"))
            throw new ArgumentException("Invalid terminal execution state.", nameof(state));
        if (detail is { Length: > 4096 }) throw new ArgumentException("Execution detail exceeds 4096 characters.", nameof(detail));
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("A worker journal request is already in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker journal connection has failed; inspect persisted state before recovery.");
            if (_finished) throw new InvalidOperationException("The worker execution has already been finished.");
            if (_sequence == long.MaxValue) throw new InvalidOperationException("The worker journal request sequence is exhausted.");
            var completed = false;
            try
            {
                var sequence = ++_sequence;
                await WorkerJournalProtocol.WriteAsync(_stream, new("finish", WorkerJournalProtocol.Version, sequence,
                    FlowId: _flowId, ExecutionId: _executionId, Generation: _generation, State: state, Detail: detail), cancellationToken).ConfigureAwait(false);
                var response = await WorkerJournalProtocol.ReadAsync(_stream, cancellationToken).ConfigureAwait(false);
                if (response != new WorkerJournalMessage("ok", WorkerJournalProtocol.Version, sequence))
                    throw new InvalidDataException("Invalid worker journal response.");
                completed = true;
                _finished = true;
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
                throw new IOException("Worker journal finish outcome is unknown; inspect persisted state before recovery. The request was not retried.", exception);
            }
            finally
            {
                if (!completed)
                {
                    _failed = true;
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally { _gate.Release(); }
    }

    public Task UpsertRetryAsync(string stage, string retryJson, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(retryJson);
        return MutateRetryAsync("retry-upsert", stage, retryJson, cancellationToken);
    }

    public Task DeleteRetryAsync(string stage, CancellationToken cancellationToken)
        => MutateRetryAsync("retry-delete", stage, null, cancellationToken);

    public Task DeleteAllRetriesAsync(CancellationToken cancellationToken)
        => MutateRetryAsync("retry-delete-all", null, null, cancellationToken);

    public async Task<string> ReadRetryAsync(string stage, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(stage) || stage.Length > 1024) throw new ArgumentException("A stage of at most 1024 characters is required.", nameof(stage));
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("A worker journal request is already in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker journal connection has failed; inspect persisted state before recovery.");
            if (_finished) throw new InvalidOperationException("The worker execution has already been finished.");
            if (_sequence == long.MaxValue) throw new InvalidOperationException("The worker journal request sequence is exhausted.");
            var completed = false;
            try
            {
                var sequence = ++_sequence;
                await WorkerJournalProtocol.WriteAsync(_stream, new("retry-read", WorkerJournalProtocol.Version, sequence,
                    FlowId: _flowId, ExecutionId: _executionId, Generation: _generation, Stage: stage), cancellationToken).ConfigureAwait(false);
                var response = await WorkerJournalProtocol.ReadAsync(_stream, cancellationToken).ConfigureAwait(false);
                if (response != new WorkerJournalMessage("retry-data", WorkerJournalProtocol.Version, sequence))
                    throw new InvalidDataException("Invalid worker retry response.");
                await using var payload = new MemoryStream();
                await WorkerPayloadTransfer.ReadAsync(_stream, payload, cancellationToken).ConfigureAwait(false);
                var json = new System.Text.UTF8Encoding(false, true).GetString(payload.GetBuffer(), 0, checked((int)payload.Length));
                completed = true;
                return json;
            }
            finally
            {
                if (!completed)
                {
                    _failed = true;
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally { _gate.Release(); }
    }

    private async Task MutateRetryAsync(string type, string? stage, string? retryJson, CancellationToken cancellationToken)
    {
        if (type != "retry-delete-all" && (string.IsNullOrWhiteSpace(stage) || stage.Length > 1024))
            throw new ArgumentException("A stage of at most 1024 characters is required.", nameof(stage));
        var encoding = new System.Text.UTF8Encoding(false, true);
        if (retryJson is not null && encoding.GetByteCount(retryJson) > WorkerPayloadTransfer.MaxPayloadBytes)
            throw new InvalidDataException("Worker continuation exceeds its transfer limit; no request was sent.");
        var retryBytes = retryJson is null ? null : encoding.GetBytes(retryJson);
        if (!await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("A worker journal request is already in progress.");
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_failed) throw new InvalidOperationException("The worker journal connection has failed; inspect persisted state before recovery.");
            if (_finished) throw new InvalidOperationException("The worker execution has already been finished.");
            if (_sequence == long.MaxValue) throw new InvalidOperationException("The worker journal request sequence is exhausted.");
            var sequence = _sequence + 1;
            var payload = WorkerJournalProtocol.PreparePayload(new(type, WorkerJournalProtocol.Version, sequence,
                FlowId: _flowId, ExecutionId: _executionId, Generation: _generation, Stage: stage));
            var completed = false;
            try
            {
                _sequence = sequence;
                await WorkerJournalProtocol.WritePayloadAsync(_stream, payload, cancellationToken).ConfigureAwait(false);
                if (retryBytes is not null)
                {
                    await using var source = new MemoryStream(retryBytes, writable: false);
                    await WorkerPayloadTransfer.WriteAsync(_stream, source, retryBytes.Length, cancellationToken).ConfigureAwait(false);
                }
                var response = await WorkerJournalProtocol.ReadAsync(_stream, cancellationToken).ConfigureAwait(false);
                if (response != new WorkerJournalMessage("ok", WorkerJournalProtocol.Version, sequence))
                    throw new InvalidDataException("Invalid worker journal response.");
                completed = true;
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
            {
                throw new IOException("Worker retry request outcome is unknown; inspect persisted state before recovery. The request was not retried.", exception);
            }
            finally
            {
                if (!completed)
                {
                    _failed = true;
                    await _stream.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }
}
