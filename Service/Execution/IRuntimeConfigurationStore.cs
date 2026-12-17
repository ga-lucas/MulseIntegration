namespace Service.Execution;

public interface IRuntimeConfigurationStore
{
    RuntimeMulseState GetState();

    Task SetMaintenanceAsync(bool requested, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store does not support persistent maintenance mode.");

    RuntimeEncryptionStatus GetEncryptionStatus();

    Task<RuntimeEncryptionStatus> SetEncryptionAsync(bool enabled, CancellationToken cancellationToken);

    Task<RuntimeMulseState> RestoreWorkspaceAsync(RuntimeMulseState restored, bool replace, CancellationToken cancellationToken);

    Task<int> DeleteAllFlowsAsync(CancellationToken cancellationToken);

    Task<RuntimeMulseState> UpsertFlowAsync(PipelineDefinition pipeline, CancellationToken cancellationToken);

    /// <summary>Atomically creates an imported flow and missing configuration values if the validated snapshot is still current.</summary>
    Task<bool> TryCreateImportedFlowAsync(ImportedFlowCreation creation, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store does not support atomic imported flow creation.");

    /// <summary>Atomically replaces an imported flow and selected configuration values if the supplied snapshot is still current.</summary>
    Task<bool> TryApplyImportedFlowUpdateAsync(ImportedFlowUpdate update, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store does not support atomic imported flow updates.");

    Task<IReadOnlyList<string>> DisableFlowsWithMissingModulesAsync(IReadOnlyList<ModuleCatalogEntry> available, CancellationToken cancellationToken);

    Task<RuntimeMulseState> DeleteFlowAsync(string flowId, CancellationToken cancellationToken);

    Task<RuntimeMulseState> UpsertManagedPackageAsync(ManagedModulePackageDefinition package, CancellationToken cancellationToken);

    Task<RuntimeMulseState> DeleteManagedPackageAsync(string packageId, CancellationToken cancellationToken);

    Task<RuntimeMulseState> UpsertOrchestrationCheckpointAsync(FlowOrchestrationCheckpoint checkpoint, CancellationToken cancellationToken);

    Task<RuntimeMulseState> DeleteOrchestrationCheckpointAsync(string flowId, string correlationKey, CancellationToken cancellationToken);

    Task<RuntimeMulseState> UpsertRetryStateAsync(FlowRetryState retryState, CancellationToken cancellationToken);

    Task<RuntimeMulseState> DeleteRetryStateAsync(string flowId, string executionId, string stageId, CancellationToken cancellationToken);

    Task<RuntimeMulseState> DeleteAllRetryStateForExecutionAsync(string flowId, string executionId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets (creating or overwriting) the value that resolves a <c>{{config:reference}}</c> or
    /// <c>{{secret:reference}}</c> placeholder token with the given reference name.
    /// </summary>
    Task<RuntimeMulseState> SetConfigValueAsync(string reference, string value, CancellationToken cancellationToken);

    /// <summary>Replaces an existing value only if its current content exactly matches the expected content.</summary>
    Task<bool> TrySetConfigValueAsync(string reference, string expected, string value, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store does not support conditional configuration updates.");

    /// <summary>Updates an existing value only at the given revision, returning its committed revision; null indicates a conflict.</summary>
    Task<Guid?> TrySetConfigValueAtRevisionAsync(string reference, Guid expectedRevision, string value, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store does not support revision-checked configuration updates.");

    /// <summary>Creates a value only if the reference is absent; never overwrites an existing value.</summary>
    Task<bool> TryAddConfigValueAsync(string reference, string value, CancellationToken cancellationToken)
        => throw new NotSupportedException("This store does not support conditional configuration creation.");

    /// <summary>Reads one stored config/secret value without copying the whole workspace; null when it is not set.</summary>
    string? TryGetConfigValue(string reference) => GetState().ConfigValues.GetValueOrDefault(reference);

    /// <summary>Removes a previously-set config/secret value.</summary>
    Task<RuntimeMulseState> DeleteConfigValueAsync(string reference, CancellationToken cancellationToken);
}
