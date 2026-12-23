namespace Mulse.Ui.Models;

public sealed record ModuleDataShapeViewModel(string Kind, bool? Nullable, IReadOnlyList<ModuleDataPropertyViewModel> Properties,
    ModuleDataShapeViewModel? Item = null, string? Reason = null);
public sealed record ModuleDataPropertyViewModel(string Name, bool Required, ModuleDataShapeViewModel Shape);
public sealed record ModuleDataContractViewModel(int Version, ModuleDataShapeViewModel? Input, ModuleDataShapeViewModel? Output);
public sealed record ModuleDataContractResponseViewModel(string ModuleId, string PackageId, string Fingerprint, ModuleDataContractViewModel Contract);
public sealed record MappingPluginScaffoldRequestViewModel(string SampleJson, string Namespace, string ClassName, string ModuleId);
public sealed record MappingPluginScaffoldResponseViewModel(string Source, string Project, string ArchiveBase64, string FileName, IReadOnlyList<string> Warnings);

public static class ModuleDataContractProjection
{
    public const string FingerprintSetting = "__dataContract";
    public sealed record Entry(string Path, string Label, ModuleDataShapeViewModel Shape, bool Required);
    public static IReadOnlyList<Entry> Entries(ModuleDataShapeViewModel root)
    {
        var entries = new List<Entry>();
        Add(root, "", "(whole value)", false, 0, entries);
        return entries;
    }
    private static void Add(ModuleDataShapeViewModel shape, string path, string label, bool required, int depth, List<Entry> entries)
    {
        if (depth > 9 || entries.Count >= 256) return;
        entries.Add(new(path, label, shape, required));
        foreach (var property in shape.Properties)
        {
            var childPath = path + "/" + property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
            Add(property.Shape, childPath, childPath, property.Required, depth + 1, entries);
        }
        if (shape.Item is not null) Add(shape.Item, path + "/*", label + " (each item; not a JSON Pointer)", false, depth + 1, entries);
    }
    public static IReadOnlyList<string> RelativePaths(ModuleDataShapeViewModel root)
    {
        var paths = new List<string>();
        Paths(root, "", 0, paths);
        return paths;
    }
    private static void Paths(ModuleDataShapeViewModel shape, string path, int depth, List<string> paths)
    {
        if (depth > 8 || paths.Count >= 256) return;
        paths.Add(path);
        foreach (var property in shape.Properties)
            Paths(property.Shape, path + "/" + property.Name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal), depth + 1, paths);
    }
}
