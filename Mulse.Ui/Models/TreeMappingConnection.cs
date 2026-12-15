namespace Mulse.Ui.Models;

/// <summary>A presentation-only connection; the owning editor remains responsible for map semantics and edits.</summary>
public sealed record TreeMappingConnection(string Kind, string TargetPath, IReadOnlyList<string> SourcePaths, string Description, string? AccessibleLabel = null);
