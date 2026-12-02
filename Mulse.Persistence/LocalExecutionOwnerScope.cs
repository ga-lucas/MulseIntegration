namespace Mulse.Persistence;

public sealed class LocalExecutionOwnerScope : IDisposable
{
    private static readonly AsyncLocal<LocalExecutionOwnerScope?> Ambient = new();
    private readonly LocalExecutionOwnerScope? _previous;
    private bool _disposed;

    private LocalExecutionOwnerScope(string flowKey, string executionKey, Guid token)
    {
        FlowKey = flowKey;
        ExecutionKey = executionKey;
        Token = token;
        _previous = Ambient.Value;
        Ambient.Value = this;
    }

    internal static LocalExecutionOwnerScope? Current => Ambient.Value;
    internal string FlowKey { get; }
    internal string ExecutionKey { get; }
    internal Guid Token { get; }

    public static LocalExecutionOwnerScope Enter(string flowId, string executionId, Guid token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(flowId);
        ArgumentException.ThrowIfNullOrWhiteSpace(executionId);
        if (token == Guid.Empty) throw new ArgumentException("A local owner token is required.", nameof(token));
        return new(WorkspaceDocument.Identity(flowId), WorkspaceDocument.Identity(executionId), token);
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (!ReferenceEquals(Ambient.Value, this))
            throw new InvalidOperationException("Local execution owner scopes must be disposed in order.");
        _disposed = true;
        Ambient.Value = _previous;
    }
}
