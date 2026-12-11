using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mulse.WorkerProtocol;

namespace Service.Execution;

// A single authenticated stream and session; its caller owns process supervision and timeouts.
internal sealed class WorkerJournalRpcServer
{
    private readonly WorkerJournalSession _session;
    private readonly byte[] _token;
    private static readonly JsonSerializerOptions RetryJsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter() }
    };
    private int _started;

    public WorkerJournalRpcServer(WorkerJournalSession session, string token)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!session.IsPersistentlyFenced) throw new ArgumentException("A persistently fenced worker session is required.", nameof(session));
        if (token is null || token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new ArgumentException("A 256-bit hexadecimal bootstrap credential is required.", nameof(token));
        _session = session;
        _token = Encoding.ASCII.GetBytes(token);
    }

    public async Task ServeAsync(Stream stream, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("The worker journal server accepts only one connection.");
        await using var owned = stream;
        var hello = await ReadMessageAsync(stream, cancellationToken).ConfigureAwait(false);
        if (hello.Type != "hello" || hello.Version != WorkerJournalProtocol.Version || hello.Sequence != 0
            || hello.Token is null || hello.Token.Length != 64
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(hello.Token), _token)
            || !ValidIdentity(hello) || hello.Stage is not null || hello.State is not null || hello.Detail is not null || hello.ReplaySafe || hello.RetryJson is not null)
            throw new InvalidDataException("Invalid worker journal authentication message.");
        await _session.EnsureAvailableAsync(hello.Generation!, hello.FlowId!, hello.ExecutionId!, cancellationToken).ConfigureAwait(false);
        await WriteMessageAsync(stream, new("ready", WorkerJournalProtocol.Version, 0), cancellationToken).ConfigureAwait(false);
        long sequence = 0;
        var finished = false;
        while (true)
        {
            var request = await ReadMessageAsync(stream, cancellationToken).ConfigureAwait(false);
            if (sequence == long.MaxValue || request.Sequence != sequence + 1 || request.Version != WorkerJournalProtocol.Version
                || request.Type is not ("stage" or "finish" or "retry-upsert" or "retry-delete" or "retry-delete-all" or "retry-read") || request.Token is not null || !ValidIdentity(request)
                || request.ReplaySafe || request.Detail is { Length: > 4096 })
                throw new InvalidDataException("Invalid or out-of-sequence worker journal request.");
            if (finished) throw new InvalidDataException("The worker execution is already finished.");
            sequence = request.Sequence;
            var context = new FlowExecutionContext(request.FlowId!, request.ExecutionId!, DateTimeOffset.UtcNow);
            if (request.Type == "stage")
            {
                if (string.IsNullOrWhiteSpace(request.Stage) || request.Stage.Length > 1024 || request.RetryJson is not null
                    || request.State is not ("Started" or "Succeeded" or "Failed"))
                    throw new InvalidDataException("Invalid worker stage request.");
                await _session.StageAsync(request.Generation!, context, request.Stage, request.State, null, request.Detail,
                    cancellationToken).ConfigureAwait(false);
            }
            else if (request.Type == "finish")
            {
                if (request.Stage is not null || request.RetryJson is not null || request.State is not ("Completed" or "Retrying" or "Suspended" or "Held" or "Failed"))
                    throw new InvalidDataException("Invalid worker finish request.");
                await _session.FinishAsync(request.Generation!, context, request.State, request.Detail, cancellationToken).ConfigureAwait(false);
                finished = true;
            }
            else
            {
                if (request.State is not null || request.Detail is not null || request.RetryJson is not null
                    || (request.Type == "retry-delete-all" ? request.Stage is not null : string.IsNullOrWhiteSpace(request.Stage) || request.Stage.Length > 1024))
                    throw new InvalidDataException("Invalid worker retry request.");
                if (request.Type == "retry-read")
                {
                    var json = await _session.ReadRetryAsync(request.Generation!, request.FlowId!, request.ExecutionId!, request.Stage!, cancellationToken).ConfigureAwait(false);
                    if (Encoding.UTF8.GetByteCount(json) > WorkerPayloadTransfer.MaxPayloadBytes)
                        throw new InvalidDataException("The saved worker continuation exceeds the transfer limit.");
                    var payload = Encoding.UTF8.GetBytes(json);
                    await using var source = new MemoryStream(payload, writable: false);
                    await WriteMessageAsync(stream, new("retry-data", WorkerJournalProtocol.Version, sequence), cancellationToken).ConfigureAwait(false);
                    try { await WorkerPayloadTransfer.WriteAsync(stream, source, payload.Length, cancellationToken).ConfigureAwait(false); }
                    catch (IOException exception)
                    {
                        throw new WorkerJournalTransportException("Worker journal payload response could not be sent.", exception);
                    }
                    continue;
                }
                FlowRetryState? retry = null;
                if (request.Type == "retry-upsert")
                {
                    await using var payload = new MemoryStream();
                    try { await WorkerPayloadTransfer.ReadAsync(stream, payload, cancellationToken).ConfigureAwait(false); }
                    catch (IOException exception) when (exception is not EndOfStreamException)
                    {
                        throw new WorkerJournalTransportException("Worker journal payload request could not be read.", exception);
                    }
                    try
                    {
                        retry = JsonSerializer.Deserialize<FlowRetryState>(payload.GetBuffer().AsSpan(0, checked((int)payload.Length)), RetryJsonOptions)
                            ?? throw new InvalidDataException("Worker retry state is empty.");
                    }
                    catch (JsonException exception) { throw new InvalidDataException("Worker retry state is invalid.", exception); }
                }
                await _session.MutateRetryAsync(request.Generation!, request.FlowId!, request.ExecutionId!, request.Stage, retry, cancellationToken).ConfigureAwait(false);
            }
            await WriteMessageAsync(stream, new("ok", WorkerJournalProtocol.Version, sequence), cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<WorkerJournalMessage> ReadMessageAsync(Stream stream, CancellationToken cancellationToken)
    {
        try { return await WorkerJournalProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false); }
        catch (IOException exception) when (exception is not EndOfStreamException)
        {
            throw new WorkerJournalTransportException("Worker journal request could not be read.", exception);
        }
    }

    private static async Task WriteMessageAsync(Stream stream, WorkerJournalMessage message, CancellationToken cancellationToken)
    {
        try { await WorkerJournalProtocol.WriteAsync(stream, message, cancellationToken).ConfigureAwait(false); }
        catch (IOException exception)
        {
            throw new WorkerJournalTransportException("Worker journal response could not be sent.", exception);
        }
    }

    private static bool ValidIdentity(WorkerJournalMessage message)
        => !string.IsNullOrWhiteSpace(message.FlowId) && message.FlowId.Length <= 256
            && !string.IsNullOrWhiteSpace(message.ExecutionId) && message.ExecutionId.Length <= 256
            && !string.IsNullOrWhiteSpace(message.Generation) && message.Generation.Length <= 64;
}
