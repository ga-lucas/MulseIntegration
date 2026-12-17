using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using Mulse.Modules;
using Mulse.Persistence;

namespace Service.Execution;

public sealed class RuntimeConfigurationStore : IRuntimeConfigurationStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _statePath;
    private readonly string _keyEnvironmentVariable;
    private IRuntimeStatePayloadProtector _protector;
    private bool _usesEnvelope;
    private RuntimeMulseState _state;
    private readonly WorkspaceDatabase? _database;
    private readonly IWorkspaceOwnershipGuard? _ownership;
    private readonly ILogger<RuntimeConfigurationStore>? _logger;

    private const string EnvelopeFormat = "mulse-runtime-state-v1";
    private sealed record StateEnvelope(string Format, bool Encrypted, byte[] Payload);

    static RuntimeConfigurationStore()
    {
        SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    }

    public RuntimeConfigurationStore(IOptions<MulseOptions> options, IHostEnvironment environment, IRuntimeStatePayloadProtector? protector = null,
        WorkspaceDatabase? database = null, ILogger<RuntimeConfigurationStore>? logger = null, IWorkspaceOwnershipGuard? ownership = null)
    {
        _ownership = ownership;
        ownership?.EnsureAvailable();
        _database = database;
        _logger = logger;
        var configuredPath = options.Value.RuntimeStatePath;
        _statePath = Path.GetFullPath(Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(environment.ContentRootPath, configuredPath));
        _protector = protector ?? NoOpRuntimeStatePayloadProtector.Instance;
        _keyEnvironmentVariable = options.Value.Encryption.KeyEnvironmentVariable;
        _state = database is null ? LoadState(options.Value, protector) : LoadDatabase(options.Value, protector);
        foreach (var name in _state.ConfigValues.Keys)
            if (!_state.ConfigRevisions.TryGetValue(name, out var revision) || revision == Guid.Empty)
                _state.ConfigRevisions[name] = Guid.NewGuid();
    }

    private RuntimeMulseState LoadDatabase(MulseOptions options, IRuntimeStatePayloadProtector? initialProtector)
    {
        var persisted = _database!.Load();
        if (persisted is not null)
        {
            _protector = persisted.Encrypted ? RuntimeEncryptionKey.FromEnvironment(_keyEnvironmentVariable) : NoOpRuntimeStatePayloadProtector.Instance;
            return RuntimeDatabaseMapping.FromDatabase(persisted.State);
        }
        var hasLegacyState = File.Exists(_statePath);
        var initial = hasLegacyState ? LoadState(options, initialProtector) : CreateSeedState(options);
        var encrypted = hasLegacyState ? _protector is AesGcmRuntimeStatePayloadProtector : options.Encryption.Enabled;
        if (encrypted) _protector = RuntimeEncryptionKey.FromEnvironment(_keyEnvironmentVariable);
        _database.SaveAsync(RuntimeDatabaseMapping.ToDatabase(initial), encrypted, hasLegacyState ? _statePath : null, CancellationToken.None)
            .GetAwaiter().GetResult();
        _logger?.LogInformation("Initialized database workspace from {Source}. Legacy files are retained unchanged; the database is now authoritative.",
            hasLegacyState ? _statePath : "configured seed definitions");
        return initial;
    }

    public RuntimeMulseState GetState()
    {
        _ownership?.EnsureAvailable();
        _database?.EnsureAvailable();
        return Clone(_state);
    }

    public string? TryGetConfigValue(string reference)
    {
        _ownership?.EnsureAvailable();
        _database?.EnsureAvailable();
        // Committed states are replaced, never mutated, so the captured snapshot is safe to read without the write gate.
        return Volatile.Read(ref _state).ConfigValues.GetValueOrDefault(reference);
    }

    public async Task SetMaintenanceAsync(bool requested, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            updated.MaintenanceRequested = requested;
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public RuntimeEncryptionStatus GetEncryptionStatus()
    {
        try
        {
            RuntimeEncryptionKey.FromEnvironment(_keyEnvironmentVariable);
            return new(_protector is AesGcmRuntimeStatePayloadProtector, true, _keyEnvironmentVariable, null);
        }
        catch (InvalidOperationException exception)
        {
            return new(_protector is AesGcmRuntimeStatePayloadProtector, false, _keyEnvironmentVariable, exception.Message);
        }
    }

    public async Task<RuntimeEncryptionStatus> SetEncryptionAsync(bool enabled, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var environmentProtector = RuntimeEncryptionKey.FromEnvironment(_keyEnvironmentVariable);
            IRuntimeStatePayloadProtector next = enabled ? environmentProtector : NoOpRuntimeStatePayloadProtector.Instance;
            await WriteStateAsync(_state, next, true, cancellationToken).ConfigureAwait(false);
            _protector = next;
            _usesEnvelope = true;
            return GetEncryptionStatus();
        }
        finally { _gate.Release(); }
    }

    public async Task<RuntimeMulseState> RestoreWorkspaceAsync(RuntimeMulseState restored, bool replace, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            if (replace)
            {
                EnsureNoPendingBatches(updated.OrchestrationCheckpoints);
                updated.Pipelines.Clear();
                updated.ManagedPackages.Clear();
                updated.ConfigValues.Clear();
                updated.OrchestrationCheckpoints.Clear();
                updated.PendingRetries.Clear();
            }
            else if (restored.Pipelines.Any(flow => updated.Pipelines.Any(existing => string.Equals(existing.Id, flow.Id, StringComparison.OrdinalIgnoreCase)))
                || restored.ManagedPackages.Any(package => updated.ManagedPackages.Any(existing => string.Equals(existing.Id, package.Id, StringComparison.OrdinalIgnoreCase)))
                || restored.ConfigValues.Keys.Any(updated.ConfigValues.ContainsKey))
            {
                throw new InvalidOperationException("Merge conflicts with existing flow IDs, package IDs, or configuration keys. Nothing was restored.");
            }
            updated.Pipelines.AddRange(Clone(restored.Pipelines));
            updated.ManagedPackages.AddRange(Clone(restored.ManagedPackages));
            foreach (var pair in restored.ConfigValues)
            {
                updated.ConfigValues.Add(pair.Key, pair.Value);
                updated.ConfigRevisions[pair.Key] = Guid.NewGuid();
            }
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally { _gate.Release(); }
    }

    public async Task<int> DeleteAllFlowsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            EnsureNoPendingBatches(updated.OrchestrationCheckpoints);
            var count = updated.Pipelines.Count;
            updated.Pipelines.Clear();
            updated.OrchestrationCheckpoints.Clear();
            updated.PendingRetries.Clear();
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return count;
        }
        finally { _gate.Release(); }
    }

    private static void EnsureNoPendingBatches(IEnumerable<FlowOrchestrationCheckpoint> checkpoints)
    {
        if (checkpoints.Any(checkpoint => checkpoint.Batch is not null || checkpoint.Odx is not null || checkpoint.Native is not null
                    || checkpoint.RoutingQuarantine is not null))
                    throw new InvalidOperationException("Pending durable batches, orchestration continuations or retained routing quarantine prevent deleting flows or replacing the workspace. Complete/recover pending delivery and source acknowledgements, then explicitly purge eligible terminal quarantine audits; retained messages were not deleted.");
    }

    private void EnsureBatchConfigEditable(string reference)
    {
        var heldFlows = _state.Pipelines.Where(flow => _state.OrchestrationCheckpoints.Any(checkpoint => (checkpoint.Batch is not null || checkpoint.Odx is not null || checkpoint.Native is not null
                    || checkpoint.RoutingQuarantine is { State: "Releasing" or "Discarding" })
            && checkpoint.FlowId.Equals(flow.Id, StringComparison.OrdinalIgnoreCase)));
        if (new ConfigValueResolver(this).FindReferenceUsages(heldFlows).Any(usage => usage.Reference.Equals(reference, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Configuration '{reference}' is used by a flow with pending durable batches or orchestration continuations. Complete/recover the pending work before changing its configuration.");
    }

    private async Task CommitWorkspaceAsync(RuntimeMulseState updated, CancellationToken cancellationToken)
    {
        foreach (var name in updated.ConfigRevisions.Keys.Where(name => !updated.ConfigValues.ContainsKey(name)).ToArray())
            updated.ConfigRevisions.Remove(name);
        foreach (var pair in updated.ConfigValues)
        {
            if (!_state.ConfigValues.TryGetValue(pair.Key, out var previous) || !string.Equals(previous, pair.Value, StringComparison.Ordinal))
                updated.ConfigRevisions[pair.Key] = Guid.NewGuid();
            else if (!updated.ConfigRevisions.TryGetValue(pair.Key, out var revision) || revision == Guid.Empty)
                updated.ConfigRevisions[pair.Key] = _state.ConfigRevisions[pair.Key];
        }
        await WriteStateAsync(updated, _protector, _usesEnvelope, cancellationToken).ConfigureAwait(false);
        _state = updated;
    }

    private async Task WriteStateAsync(RuntimeMulseState state, IRuntimeStatePayloadProtector protector, bool envelope, CancellationToken cancellationToken)
    {
        _ownership?.EnsureAvailable();
        if (_database is not null)
        {
            await _database.SaveAsync(RuntimeDatabaseMapping.ToDatabase(state), protector is AesGcmRuntimeStatePayloadProtector,
                importSource: null, cancellationToken).ConfigureAwait(false);
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        var temporaryPath = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var payload = protector.Protect(JsonSerializer.SerializeToUtf8Bytes(state, SerializerOptions));
            var bytes = envelope
                ? JsonSerializer.SerializeToUtf8Bytes(new StateEnvelope(EnvelopeFormat, protector is AesGcmRuntimeStatePayloadProtector, payload), SerializerOptions)
                : payload;
            if (envelope) bytes = [.. "MULSE-STATE\n"u8, .. bytes];
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Replace(temporaryPath, _statePath, destinationBackupFileName: null);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    public async Task<RuntimeMulseState> UpsertFlowAsync(PipelineDefinition pipeline, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            var existingIndex = updated.Pipelines.FindIndex(candidate => string.Equals(candidate.Id, pipeline.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                DurableBatchSafety.EnsureUnchanged(updated.Pipelines[existingIndex], pipeline, updated.OrchestrationCheckpoints);
                updated.Pipelines[existingIndex] = Clone(pipeline);
            }
            else
            {
                updated.Pipelines.Add(Clone(pipeline));
            }

            updated.Pipelines = updated.Pipelines
                .OrderBy(static candidate => candidate.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TryCreateImportedFlowAsync(ImportedFlowCreation creation, CancellationToken cancellationToken)
    {
        if (creation.ConfigValues.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != creation.ConfigValues.Count
            || creation.ExpectedConfigValues.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != creation.ExpectedConfigValues.Count)
            throw new ArgumentException("Imported flow creation contains duplicate configuration references.", nameof(creation));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.Pipelines.Any(flow => string.Equals(flow.Id, creation.Flow.Id, StringComparison.OrdinalIgnoreCase))) return false;
            if (_state.ConfigValues.Count != creation.ExpectedConfigValues.Count
                || creation.ExpectedConfigValues.Any(pair => !_state.ConfigValues.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.Ordinal))) return false;
            var updated = Clone(_state);
            foreach (var pair in creation.ConfigValues)
            {
                if (updated.ConfigValues.ContainsKey(pair.Key)) continue;
                EnsureBatchConfigEditable(pair.Key);
                updated.ConfigValues.Add(pair.Key, pair.Value);
            }
            updated.Pipelines.Add(Clone(creation.Flow));
            updated.Pipelines = updated.Pipelines.OrderBy(static flow => flow.Id, StringComparer.OrdinalIgnoreCase).ToList();
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> TryApplyImportedFlowUpdateAsync(ImportedFlowUpdate update, CancellationToken cancellationToken)
    {
        if (!string.Equals(update.ExpectedFlow.Id, update.ReplacementFlow.Id, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Imported flow update identifiers must match.", nameof(update));
        if (update.ConfigValues.Select(static item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != update.ConfigValues.Count)
            throw new ArgumentException("Imported flow update contains duplicate configuration references.", nameof(update));
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = _state.Pipelines.FindIndex(flow => string.Equals(flow.Id, update.ExpectedFlow.Id, StringComparison.OrdinalIgnoreCase));
            if (index < 0 || JsonSerializer.Serialize(_state.Pipelines[index], SerializerOptions) != JsonSerializer.Serialize(update.ExpectedFlow, SerializerOptions)) return false;
            if (update.ExpectedConfigSnapshot is { } snapshot && (_state.ConfigValues.Count != snapshot.Count
                || snapshot.Any(pair => !_state.ConfigValues.TryGetValue(pair.Key, out var value) || !string.Equals(value, pair.Value, StringComparison.Ordinal)))) return false;
            foreach (var item in update.ConfigValues)
                if (!string.Equals(_state.ConfigValues.GetValueOrDefault(item.Name), item.Expected, StringComparison.Ordinal)
                    || (item.ExpectedRevision is { } revision && _state.ConfigRevisions.GetValueOrDefault(item.Name) != revision)) return false;
            DurableBatchSafety.EnsureUnchanged(_state.Pipelines[index], update.ReplacementFlow, _state.OrchestrationCheckpoints);
            foreach (var item in update.ConfigValues)
                if (item.Replacement is not null && !string.Equals(item.Expected, item.Replacement, StringComparison.Ordinal)) EnsureBatchConfigEditable(item.Name);
            var updated = Clone(_state);
            updated.Pipelines[index] = Clone(update.ReplacementFlow);
            foreach (var item in update.ConfigValues)
                if (item.Replacement is not null) updated.ConfigValues[item.Name] = item.Replacement;
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<string>> DisableFlowsWithMissingModulesAsync(IReadOnlyList<ModuleCatalogEntry> available, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_database?.IsMigrationSourceSealed == true) return [];

            var disabled = _state.Pipelines.Where(flow => flow.Enabled
                && FlowModuleDependencies.FindMissing(flow, available, _state.ConfigValues, includeDependencyErrors: false).Count > 0)
                .Select(flow => flow.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (disabled.Count == 0) return [];

            var updated = Clone(_state);
            updated.Pipelines = updated.Pipelines.Select(flow => disabled.Contains(flow.Id)
                ? FlowMappings.WithEnabled(flow, false) : flow).ToList();
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return disabled.ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<RuntimeMulseState> DeleteFlowAsync(string flowId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            EnsureNoPendingBatches(updated.OrchestrationCheckpoints.Where(checkpoint => checkpoint.FlowId.Equals(flowId, StringComparison.OrdinalIgnoreCase)));
            updated.Pipelines.RemoveAll(candidate => string.Equals(candidate.Id, flowId, StringComparison.OrdinalIgnoreCase));
            updated.OrchestrationCheckpoints.RemoveAll(candidate => string.Equals(candidate.FlowId, flowId, StringComparison.OrdinalIgnoreCase));
            updated.PendingRetries.RemoveAll(candidate => string.Equals(candidate.FlowId, flowId, StringComparison.OrdinalIgnoreCase));
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> UpsertManagedPackageAsync(ManagedModulePackageDefinition package, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            var existingIndex = updated.ManagedPackages.FindIndex(candidate => string.Equals(candidate.Id, package.Id, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                updated.ManagedPackages[existingIndex] = Clone(package);
            }
            else
            {
                updated.ManagedPackages.Add(Clone(package));
            }

            updated.ManagedPackages = updated.ManagedPackages
                .OrderBy(static candidate => candidate.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();

            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> DeleteManagedPackageAsync(string packageId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            updated.ManagedPackages.RemoveAll(candidate => string.Equals(candidate.Id, packageId, StringComparison.OrdinalIgnoreCase));
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> UpsertOrchestrationCheckpointAsync(FlowOrchestrationCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            var existingIndex = updated.OrchestrationCheckpoints.FindIndex(candidate =>
                string.Equals(candidate.FlowId, checkpoint.FlowId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.CorrelationKey, checkpoint.CorrelationKey, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                updated.OrchestrationCheckpoints[existingIndex] = Clone(checkpoint);
            }
            else
            {
                updated.OrchestrationCheckpoints.Add(Clone(checkpoint));
            }

            updated.OrchestrationCheckpoints = updated.OrchestrationCheckpoints
                .OrderBy(static candidate => candidate.FlowId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(static candidate => candidate.CorrelationKey, StringComparer.OrdinalIgnoreCase)
                .ToList();

            await WriteStateAsync(updated, _protector, _usesEnvelope, cancellationToken).ConfigureAwait(false);
            _state = updated;
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> DeleteOrchestrationCheckpointAsync(string flowId, string correlationKey, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            updated.OrchestrationCheckpoints.RemoveAll(candidate =>
                string.Equals(candidate.FlowId, flowId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.CorrelationKey, correlationKey, StringComparison.OrdinalIgnoreCase));
            await WriteStateAsync(updated, _protector, _usesEnvelope, cancellationToken).ConfigureAwait(false);
            _state = updated;
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> UpsertRetryStateAsync(FlowRetryState retryState, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            var existingIndex = updated.PendingRetries.FindIndex(candidate =>
                string.Equals(candidate.FlowId, retryState.FlowId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ExecutionId, retryState.ExecutionId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.StageId, retryState.StageId, StringComparison.OrdinalIgnoreCase));
            if (existingIndex >= 0)
            {
                updated.PendingRetries[existingIndex] = Clone(retryState);
            }
            else
            {
                updated.PendingRetries.Add(Clone(retryState));
            }

            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> DeleteRetryStateAsync(string flowId, string executionId, string stageId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            updated.PendingRetries.RemoveAll(candidate =>
                string.Equals(candidate.FlowId, flowId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ExecutionId, executionId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.StageId, stageId, StringComparison.OrdinalIgnoreCase));
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> DeleteAllRetryStateForExecutionAsync(string flowId, string executionId, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            updated.PendingRetries.RemoveAll(candidate =>
                string.Equals(candidate.FlowId, flowId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.ExecutionId, executionId, StringComparison.OrdinalIgnoreCase));
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> SetConfigValueAsync(string reference, string value, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            if (!updated.ConfigValues.TryGetValue(reference, out var existing) || existing != value)
                EnsureBatchConfigEditable(reference);
            updated.ConfigValues[reference] = value;
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> TrySetConfigValueAsync(string reference, string expected, string value, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_state.ConfigValues.TryGetValue(reference, out var current) || !string.Equals(current, expected, StringComparison.Ordinal)) return false;
            if (!string.Equals(current, value, StringComparison.Ordinal)) EnsureBatchConfigEditable(reference);
            var updated = Clone(_state);
            updated.ConfigValues[reference] = value;
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<Guid?> TrySetConfigValueAtRevisionAsync(string reference, Guid expectedRevision, string value, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (expectedRevision == Guid.Empty || !_state.ConfigValues.TryGetValue(reference, out var current)
                || !_state.ConfigRevisions.TryGetValue(reference, out var revision) || revision != expectedRevision) return null;
            if (!string.Equals(current, value, StringComparison.Ordinal)) EnsureBatchConfigEditable(reference);
            var updated = Clone(_state);
            updated.ConfigValues[reference] = value;
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return _state.ConfigRevisions[reference];
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> TryAddConfigValueAsync(string reference, string value, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state.ConfigValues.ContainsKey(reference)) return false;
            EnsureBatchConfigEditable(reference);
            var updated = Clone(_state);
            updated.ConfigValues.Add(reference, value);
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RuntimeMulseState> DeleteConfigValueAsync(string reference, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var updated = Clone(_state);
            if (updated.ConfigValues.ContainsKey(reference)) EnsureBatchConfigEditable(reference);
            updated.ConfigValues.Remove(reference);
            await CommitWorkspaceAsync(updated, cancellationToken).ConfigureAwait(false);
            return Clone(_state);
        }
        finally
        {
            _gate.Release();
        }
    }

    private RuntimeMulseState LoadState(MulseOptions options, IRuntimeStatePayloadProtector? initialProtector)
    {
        if (File.Exists(_statePath))
        {
            var protectedBytes = File.ReadAllBytes(_statePath);
            if (protectedBytes.AsSpan().StartsWith("MULSE-STATE\n"u8))
            {
                var envelope = JsonSerializer.Deserialize<StateEnvelope>(protectedBytes.AsSpan("MULSE-STATE\n"u8.Length), SerializerOptions)
                    ?? throw new InvalidOperationException("The runtime state envelope is empty.");
                if (envelope.Format != EnvelopeFormat)
                    throw new InvalidOperationException("Unsupported runtime state format.");
                _protector = envelope.Encrypted
                    ? RuntimeEncryptionKey.FromEnvironment(_keyEnvironmentVariable)
                    : NoOpRuntimeStatePayloadProtector.Instance;
                _usesEnvelope = true;
                return JsonSerializer.Deserialize<RuntimeMulseState>(_protector.Unprotect(envelope.Payload), SerializerOptions)
                    ?? throw new InvalidOperationException("The runtime state is empty.");
            }
            _protector = initialProtector ?? RuntimeEncryptionKey.FromConfiguration(options.Encryption);
            var jsonBytes = _protector.Unprotect(protectedBytes);
            return JsonSerializer.Deserialize<RuntimeMulseState>(jsonBytes, SerializerOptions)
                ?? throw new InvalidOperationException("The runtime state is empty. Existing state was not reseeded.");
        }

        _protector = initialProtector ?? RuntimeEncryptionKey.FromConfiguration(options.Encryption);
        var seededState = CreateSeedState(options);
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        File.WriteAllBytes(_statePath, _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(seededState, SerializerOptions)));
        return seededState;
    }

    private static RuntimeMulseState CreateSeedState(MulseOptions options)
    {
        return new RuntimeMulseState
        {
            PluginDirectories = options.PluginDirectories.ToList(),
            ManagedPackages = [],
            Pipelines = options.Pipelines.Select(Clone).ToList(),
            OrchestrationCheckpoints = [],
            PendingRetries = []
        };
    }

    private static T Clone<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, SerializerOptions);
        return JsonSerializer.Deserialize<T>(json, SerializerOptions)
            ?? throw new InvalidOperationException($"Unable to clone '{typeof(T).Name}'.");
    }
}
