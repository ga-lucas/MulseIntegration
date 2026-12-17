namespace Service.Execution;

/// <summary>A validated imported flow and the configuration snapshot and new values used to validate it.</summary>
public sealed record ImportedFlowCreation(PipelineDefinition Flow, IReadOnlyDictionary<string, string> ExpectedConfigValues, IReadOnlyDictionary<string, string> ConfigValues);
