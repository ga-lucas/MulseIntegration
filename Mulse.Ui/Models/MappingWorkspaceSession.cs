using System.Text.Json;

namespace Mulse.Ui.Models;

public enum MappingCapabilityStatus
{
    Editable,
    SourceOnly,
    Unavailable
}

public enum MappingArtifactKind
{
    Schema,
    Structure,
    Example,
    NativeSource,
    InputFixture,
    ExpectedOutput
}

public enum MappingArtifactEnd
{
    None,
    Source,
    Target
}

public enum MappingArtifactProvenance
{
    AttachedContract,
    ExistingSource,
    RuntimeStructure,
    InspectionSchema,
    SampleHint,
    SyntheticFixture
}

public sealed record MappingOperationCapability(string Operation, MappingCapabilityStatus Status, string Reason);

public sealed record MappingArtifact(
    string Id,
    MappingArtifactKind Kind,
    MappingArtifactEnd End,
    MappingArtifactProvenance Provenance,
    string MediaType,
    string Text,
    bool IsTransient = true);

public readonly record struct MappingOwnerIdentity(Guid DraftId, string Path);

public sealed record MappingOwnerScope(MappingOwnerIdentity Identity, string Kind, long Revision);

public sealed record MappingOperationTicket(MappingOwnerIdentity Owner, long Revision, string Operation, string SourceSnapshot);

public sealed class MappingWorkspaceSession
{
    public const int MaxArtifactsPerOwner = 64;
    public const int MaxArtifactCharacters = 1_000_000;
    public const long MaxArtifactCharactersPerOwner = 4_000_000;
    public const int MaxDraftStateEntriesPerOwner = 64;
    public const int MaxDraftStateCharactersPerOwner = 4_000_000;

    private sealed class OwnerState(MappingOwnerIdentity identity, MappingOwnerIdentity? parent, string kind, object reference, string? sourceSnapshot)
    {
        public MappingOwnerIdentity Identity { get; } = identity;
        public MappingOwnerIdentity? Parent { get; } = parent;
        public string Kind { get; } = kind;
        public object Reference { get; } = reference;
        public string? SourceSnapshot { get; set; } = sourceSnapshot;
        public long Revision { get; set; }
        public Dictionary<string, MappingOperationCapability> Capabilities { get; } = new(StringComparer.Ordinal);
        public List<MappingArtifact> Artifacts { get; set; } = [];
        public Dictionary<string, JsonElement> DraftState { get; } = new(StringComparer.Ordinal);
    }

    private sealed class PropagatedOperation(MappingOperationTicket ticket)
    {
        public MappingOperationTicket Ticket { get; } = ticket;
        public bool Active { get; set; } = true;
    }

    private readonly List<OwnerState> _owners = [];
    private readonly AsyncLocal<PropagatedOperation?> _propagatedOperation = new();
    private long _ownerSequence;

    public string FlowId { get; private set; } = string.Empty;
    public Guid DraftId { get; private set; }
    public MappingOwnerScope Root { get; private set; } = new(new(Guid.Empty, string.Empty), "flow", 0);

    public void BeginDraft(string flowId)
    {
        if (string.IsNullOrWhiteSpace(flowId)) throw new ArgumentException("A flow draft identity is required.", nameof(flowId));
        FlowId = flowId;
        DraftId = Guid.NewGuid();
        _owners.Clear();
        _ownerSequence = 0;
        var rootState = new OwnerState(new(DraftId, "draft"), null, "flow", new object(), null);
        _owners.Add(rootState);
        Root = Scope(rootState);
    }

    public MappingOwnerScope GetOwner(MappingOwnerScope parent, object reference, string kind, string? sourceSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(reference);
        if (string.IsNullOrWhiteSpace(kind)) throw new ArgumentException("A mapping owner kind is required.", nameof(kind));
        _ = Find(parent.Identity);
        var state = _owners.FirstOrDefault(candidate => candidate.Identity.Path.StartsWith(parent.Identity.Path + "/", StringComparison.Ordinal)
            && candidate.Identity.Path[..candidate.Identity.Path.LastIndexOf('/')].Equals(parent.Identity.Path, StringComparison.Ordinal)
            && ReferenceEquals(candidate.Reference, reference) && candidate.Kind.Equals(kind, StringComparison.Ordinal));
        if (state is null)
        {
            var segment = (++_ownerSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
            state = new(new(DraftId, parent.Identity.Path + "/" + segment), parent.Identity, kind, reference, sourceSnapshot);
            _owners.Add(state);
        }
        else if (sourceSnapshot is not null && state.SourceSnapshot is not null && !state.SourceSnapshot.Equals(sourceSnapshot, StringComparison.Ordinal))
        {
            state.SourceSnapshot = sourceSnapshot;
            state.Revision++;
            AdvanceDescendants(state.Identity);
        }
        else if (state.SourceSnapshot is null && sourceSnapshot is not null)
        {
            state.SourceSnapshot = sourceSnapshot;
        }
        return Scope(state);
    }

    public MappingOwnerScope Get(MappingOwnerIdentity identity) => Scope(Find(identity));

    public MappingOwnerScope ObserveSource(MappingOwnerIdentity identity, string sourceSnapshot)
    {
        ArgumentNullException.ThrowIfNull(sourceSnapshot);
        var state = Find(identity);
        if (state.SourceSnapshot is not null && !state.SourceSnapshot.Equals(sourceSnapshot, StringComparison.Ordinal))
        {
            state.Revision++;
            AdvanceDescendants(state.Identity);
        }
        state.SourceSnapshot = sourceSnapshot;
        return Scope(state);
    }

    public MappingOwnerScope RecordMutation(MappingOwnerIdentity identity, string? sourceSnapshot = null)
    {
        var state = Find(identity);
        state.Revision++;
        AdvanceDescendants(state.Identity);
        if (sourceSnapshot is not null) state.SourceSnapshot = sourceSnapshot;
        return Scope(state);
    }

    public async Task PropagateMutationAsync(MappingOperationTicket ticket, Func<Task> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (!IsCurrent(ticket, ticket.SourceSnapshot)) throw new InvalidOperationException("The mapping operation is no longer current.");
        var previous = _propagatedOperation.Value;
        if (previous is { Active: true } && IsCurrent(previous.Ticket, previous.Ticket.SourceSnapshot)
            && previous.Ticket.Owner.DraftId == ticket.Owner.DraftId
            && previous.Ticket.Owner.Path.StartsWith(ticket.Owner.Path + "/", StringComparison.Ordinal))
        {
            await callback();
            return;
        }
        var operation = new PropagatedOperation(ticket);
        _propagatedOperation.Value = operation;
        try { await callback(); }
        finally { operation.Active = false; _propagatedOperation.Value = previous; }
    }

    public MappingOwnerScope RecordChildMutation(MappingOwnerIdentity identity, object childReference, string sourceSnapshot)
    {
        ArgumentNullException.ThrowIfNull(childReference);
        ArgumentNullException.ThrowIfNull(sourceSnapshot);
        var parent = Find(identity);
        var operation = _propagatedOperation.Value;
        if (operation is null || !operation.Active || !IsCurrent(operation.Ticket, operation.Ticket.SourceSnapshot)) return RecordMutation(identity, sourceSnapshot);
        var origin = Find(operation.Ticket.Owner);
        var path = new HashSet<MappingOwnerIdentity>();
        var referenceFound = false;
        var current = origin;
        while (current.Parent is { } ancestor && current.Identity != identity)
        {
            path.Add(current.Identity);
            referenceFound |= ReferenceEquals(current.Reference, childReference);
            current = Find(ancestor);
        }
        if (current.Identity != identity || !referenceFound) return RecordMutation(identity, sourceSnapshot);
        parent.Revision++;
        parent.SourceSnapshot = sourceSnapshot;
        AdvanceDescendantsExcept(identity, path);
        return Scope(parent);
    }

    public MappingOperationTicket BeginOperation(MappingOwnerIdentity identity, string operation, string sourceSnapshot)
    {
        if (string.IsNullOrWhiteSpace(operation)) throw new ArgumentException("An operation name is required.", nameof(operation));
        var state = Find(identity);
        if (!state.Capabilities.TryGetValue(operation, out var capability) || capability.Status != MappingCapabilityStatus.Editable)
            throw new InvalidOperationException(capability?.Reason is { Length: > 0 } reason
                ? reason : $"Operation '{operation}' is not editable for this owner.");
        if (state.SourceSnapshot is not null && !state.SourceSnapshot.Equals(sourceSnapshot, StringComparison.Ordinal))
            throw new InvalidOperationException("The mapping source changed. Reload the owner and review the operation again.");
        state.SourceSnapshot ??= sourceSnapshot;
        return new(identity, state.Revision, operation, sourceSnapshot);
    }

    public bool IsCurrent(MappingOperationTicket ticket, string currentSourceSnapshot)
    {
        var state = _owners.FirstOrDefault(candidate => candidate.Identity == ticket.Owner);
        return ticket.Owner.DraftId == DraftId && state is not null && state.Revision == ticket.Revision
            && state.SourceSnapshot == ticket.SourceSnapshot && currentSourceSnapshot == ticket.SourceSnapshot;
    }

    public void SetCapabilities(MappingOwnerIdentity identity, IEnumerable<MappingOperationCapability> capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var state = Find(identity);
        var next = new Dictionary<string, MappingOperationCapability>(StringComparer.Ordinal);
        foreach (var capability in capabilities)
        {
            if (capability is null || string.IsNullOrWhiteSpace(capability.Operation) || !Enum.IsDefined(capability.Status))
                throw new ArgumentException("Capabilities require a named operation and a valid status.", nameof(capabilities));
            if (capability.Status != MappingCapabilityStatus.Editable && string.IsNullOrWhiteSpace(capability.Reason))
                throw new ArgumentException($"Non-editable operation '{capability.Operation}' requires a reason.", nameof(capabilities));
            if (!next.TryAdd(capability.Operation, capability)) throw new ArgumentException($"Duplicate capability '{capability.Operation}'.", nameof(capabilities));
        }
        state.Capabilities.Clear();
        foreach (var capability in next) state.Capabilities.Add(capability.Key, capability.Value);
    }

    public IReadOnlyList<MappingOperationCapability> GetCapabilities(MappingOwnerIdentity identity)
        => Find(identity).Capabilities.Values.ToArray();

    public MappingOperationCapability GetCapability(MappingOwnerIdentity identity, string operation)
        => Find(identity).Capabilities.GetValueOrDefault(operation)
            ?? new(operation, MappingCapabilityStatus.Unavailable, "This operation is not supported by the selected mapping owner.");

    public void ReplaceArtifacts(MappingOwnerIdentity identity, IEnumerable<MappingArtifact> artifacts)
    {
        ArgumentNullException.ThrowIfNull(artifacts);
        var next = artifacts.ToArray();
        if (next.Length > MaxArtifactsPerOwner) throw new ArgumentException($"At most {MaxArtifactsPerOwner} artifacts are allowed for one mapping owner.", nameof(artifacts));
        long totalCharacters = 0;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var artifact in next)
        {
            if (artifact is null || string.IsNullOrWhiteSpace(artifact.Id) || !ids.Add(artifact.Id)
                || string.IsNullOrWhiteSpace(artifact.MediaType) || artifact.Text is null || artifact.Text.Length > MaxArtifactCharacters
                || !Enum.IsDefined(artifact.Kind) || !Enum.IsDefined(artifact.End) || !Enum.IsDefined(artifact.Provenance))
                throw new ArgumentException("Artifacts need unique IDs, a media type, valid classifications and bounded text.", nameof(artifacts));
            totalCharacters += artifact.Text.Length;
            if (totalCharacters > MaxArtifactCharactersPerOwner) throw new ArgumentException("Combined mapping artifacts exceed 4,000,000 characters.", nameof(artifacts));
            ValidateArtifact(artifact);
        }
        Find(identity).Artifacts = next.ToList();
    }

    public IReadOnlyList<MappingArtifact> GetArtifacts(MappingOwnerIdentity identity) => Find(identity).Artifacts.ToArray();

    public void SetDraftState<T>(MappingOwnerIdentity identity, string key, T value)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128) throw new ArgumentException("Draft state needs a key of at most 128 characters.", nameof(key));
        var state = Find(identity);
        var json = JsonSerializer.Serialize(value);
        using var document = JsonDocument.Parse(json);
        var element = document.RootElement.Clone();
        if (element.GetRawText().Length > MaxArtifactCharacters)
            throw new ArgumentException($"A draft-state value cannot exceed {MaxArtifactCharacters:N0} characters.", nameof(value));
        if (state.DraftState.TryGetValue(key, out var current) && current.GetRawText().Equals(element.GetRawText(), StringComparison.Ordinal)) return;
        if (!state.DraftState.ContainsKey(key) && state.DraftState.Count >= MaxDraftStateEntriesPerOwner)
            throw new ArgumentException($"At most {MaxDraftStateEntriesPerOwner} draft-state values are allowed per owner.", nameof(key));
        var totalCharacters = state.DraftState.Where(pair => pair.Key != key).Sum(pair => (long)pair.Value.GetRawText().Length) + element.GetRawText().Length;
        if (totalCharacters > MaxDraftStateCharactersPerOwner)
            throw new ArgumentException($"Combined draft state exceeds {MaxDraftStateCharactersPerOwner:N0} characters.", nameof(value));
        state.DraftState[key] = element;
    }

    public bool TryGetDraftState<T>(MappingOwnerIdentity identity, string key, out T? value)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("A draft-state key is required.", nameof(key));
        var state = Find(identity);
        if (!state.DraftState.TryGetValue(key, out var stored)) { value = default; return false; }
        value = stored.Deserialize<T>();
        return true;
    }

    public void RemoveDraftState(MappingOwnerIdentity identity, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("A draft-state key is required.", nameof(key));
        Find(identity).DraftState.Remove(key);
    }

    public void ClearArtifacts(MappingOwnerIdentity identity) => Find(identity).Artifacts.Clear();

    private OwnerState Find(MappingOwnerIdentity identity)
    {
        if (identity.DraftId != DraftId) throw new InvalidOperationException("The mapping owner belongs to a different or expired flow draft.");
        return _owners.FirstOrDefault(owner => owner.Identity == identity)
            ?? throw new InvalidOperationException("The mapping owner is no longer available in this flow draft.");
    }

    private void AdvanceDescendants(MappingOwnerIdentity identity)
    {
        var pending = new Queue<MappingOwnerIdentity>();
        pending.Enqueue(identity);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in _owners.Where(owner => owner.Parent == parent))
            {
                child.Revision++;
                pending.Enqueue(child.Identity);
            }
        }
    }

    private void AdvanceDescendantsExcept(MappingOwnerIdentity identity, HashSet<MappingOwnerIdentity> protectedPath)
    {
        var pending = new Queue<MappingOwnerIdentity>();
        pending.Enqueue(identity);
        while (pending.TryDequeue(out var parent))
        {
            foreach (var child in _owners.Where(owner => owner.Parent == parent))
            {
                if (!protectedPath.Contains(child.Identity)) child.Revision++;
                pending.Enqueue(child.Identity);
            }
        }
    }

    private MappingOwnerScope Scope(OwnerState state) => new(state.Identity, state.Kind, state.Revision);

    private static void ValidateArtifact(MappingArtifact artifact)
    {
        var valid = artifact.Kind switch
        {
            MappingArtifactKind.Schema => artifact.End is MappingArtifactEnd.Source or MappingArtifactEnd.Target
                && artifact.Provenance is MappingArtifactProvenance.AttachedContract or MappingArtifactProvenance.InspectionSchema,
            MappingArtifactKind.Structure => artifact.End is MappingArtifactEnd.Source or MappingArtifactEnd.Target
                && artifact.Provenance == MappingArtifactProvenance.RuntimeStructure,
            MappingArtifactKind.Example => artifact.End is MappingArtifactEnd.Source or MappingArtifactEnd.Target
                && artifact.Provenance == MappingArtifactProvenance.SampleHint,
            MappingArtifactKind.NativeSource => artifact.End == MappingArtifactEnd.None
                && artifact.Provenance == MappingArtifactProvenance.ExistingSource,
            MappingArtifactKind.InputFixture => artifact.End == MappingArtifactEnd.Source
                && artifact.Provenance == MappingArtifactProvenance.SyntheticFixture,
            MappingArtifactKind.ExpectedOutput => artifact.End == MappingArtifactEnd.Target
                && artifact.Provenance == MappingArtifactProvenance.SyntheticFixture,
            _ => false
        };
        if (!valid) throw new ArgumentException($"Artifact '{artifact.Id}' has incompatible kind, XML end or provenance.", nameof(artifact));
        if (artifact.Provenance == MappingArtifactProvenance.AttachedContract && artifact.Kind != MappingArtifactKind.Schema)
            throw new ArgumentException("Only an explicitly attached schema can be an authoritative contract.", nameof(artifact));
        if (!artifact.IsTransient && artifact.Provenance is MappingArtifactProvenance.InspectionSchema or MappingArtifactProvenance.SampleHint or MappingArtifactProvenance.SyntheticFixture)
            throw new ArgumentException("Inspection schemas, examples and synthetic fixtures must remain transient.", nameof(artifact));
    }
}
