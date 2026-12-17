namespace Service.Execution;

/// <summary>One configuration value expected by an import update and its selected replacement, if any.</summary>
public sealed record ImportedConfigUpdate(string Name, string? Expected, string? Replacement, Guid? ExpectedRevision = null);

/// <summary>A flow and configuration snapshot to compare and replace as one workspace mutation.</summary>
public sealed record ImportedFlowUpdate(PipelineDefinition ExpectedFlow, PipelineDefinition ReplacementFlow, IReadOnlyList<ImportedConfigUpdate> ConfigValues,
    IReadOnlyDictionary<string, string>? ExpectedConfigSnapshot = null);
