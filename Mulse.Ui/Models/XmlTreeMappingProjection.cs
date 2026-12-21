namespace Mulse.Ui.Models;

/// <summary>Projects XML mappings for inspection without converting or modifying their authoritative definition.</summary>
public static class XmlTreeMappingProjection
{
    public static IReadOnlyList<object> Items(XmlMappingViewModel map) => map.Fields.Cast<object>().Concat(map.Repeats).Concat(map.RecordConditions).ToArray();

    public static IReadOnlyList<TreeMappingConnection> Connections(XmlMappingViewModel map) => Items(map).Select(item => item switch
    {
        XmlFieldMappingViewModel field => new TreeMappingConnection(
            field.Expression is not null ? "Formula" : field.Constant is not null ? "Constant" : "Field",
            Target(map, field.TargetPath),
            field.Expression is not null ? XmlFormula.SourcePaths(field.Expression).Distinct(StringComparer.Ordinal).ToArray()
                : field.Constant is null && !string.IsNullOrEmpty(field.SourcePath) ? [field.SourcePath] : [],
            $"{(field.Condition is null ? "No field condition" : "Conditional field")}; {field.Operations.Count} operation(s); missing: {field.MissingValueBehavior}{(field.FirstOccurrence ? "; first occurrence" : "")}", $"Select XML field {Target(map, field.TargetPath)}"),
        XmlRepeatMappingViewModel repeat => new TreeMappingConnection("Repeat", Target(map, repeat.TargetPath),
            string.IsNullOrEmpty(repeat.SourcePath) ? [] : [repeat.SourcePath], "Repeating XML record", $"Select XML repeat {Target(map, repeat.TargetPath)}"),
        XmlRecordConditionViewModel record => new TreeMappingConnection("Record condition", Target(map, record.TargetPath), [],
            record.Condition is null ? "Missing condition" : "Conditional XML record; condition inputs not shown as value links", $"Select XML record condition {Target(map, record.TargetPath)}"),
        _ => throw new InvalidOperationException("Unknown XML mapping item.")
    }).ToArray();

    private static string Target(XmlMappingViewModel map, string target) => "/" + map.TargetRoot + (string.IsNullOrEmpty(target) ? "" : "/" + target.TrimStart('/'));

    public sealed class DisplayTree
    {
        private readonly IReadOnlyDictionary<string, string> _paths;
        private readonly IReadOnlyDictionary<string, string> _displayKeys;
        private readonly IReadOnlyDictionary<string, string> _namespaces;
        private readonly bool _ambiguous;
        public IReadOnlyList<XmlMappingGraphNode> Nodes { get; }

        public DisplayTree(IReadOnlyList<XmlMappingGraphNode> nodes, IReadOnlyDictionary<string, string> namespaces)
        {
            _namespaces = namespaces;
            var paths = new Dictionary<string, string>(StringComparer.Ordinal);
            var display = new List<XmlMappingGraphNode>(nodes.Count);
            _ambiguous = nodes.GroupBy(node => node.Path, StringComparer.Ordinal).Any(group => group.Count() > 1);
            if (!_ambiguous)
            {
                foreach (var node in nodes)
                {
                    var separator = node.Key.LastIndexOf('/');
                    var parent = separator > 0 ? node.Key[..separator] : string.Empty;
                    var segment = node.Path[(node.Path.LastIndexOf('/') + 1)..];
                    var path = parent.Length > 0 && paths.TryGetValue(parent, out var prefix) ? prefix + "/" + segment : node.Path;
                    paths[node.Key] = path;
                    display.Add(node with { Path = path, OriginalPath = node.OriginalPath ?? node.Path });
                }
                _ambiguous = display.GroupBy(node => node.Path, StringComparer.Ordinal).Any(group => group.Count() > 1);
            }
            Nodes = _ambiguous ? nodes : display;
            _paths = _ambiguous ? new Dictionary<string, string>(StringComparer.Ordinal) : paths;
            _displayKeys = _ambiguous ? new Dictionary<string, string>(StringComparer.Ordinal) : display.ToDictionary(node => node.Path, node => node.Key, StringComparer.Ordinal);
        }

        public string Path(string path, IReadOnlyDictionary<string, string>? namespaces = null)
        {
            if (_ambiguous || string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.EndsWith('/') || path.Contains("//", StringComparison.Ordinal)) return path;
            var bindings = namespaces ?? _namespaces;
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var length = segments.Length; length > 0; length--)
            {
                var prefix = "/" + string.Join("/", segments.Take(length));
                if (!_paths.TryGetValue(XmlMappingGraph.Key(prefix, bindings), out var display)) continue;
                for (var index = length; index < segments.Length; index++)
                {
                    display += "/" + segments[index];
                    var originalPrefix = "/" + string.Join("/", segments.Take(index + 1));
                    if (_displayKeys.TryGetValue(display, out var existingKey) && existingKey != XmlMappingGraph.Key(originalPrefix, bindings)) return path;
                }
                return display;
            }
            return path;
        }
    }

    public static IReadOnlyList<TreeMappingConnection> DisplayConnections(XmlMappingViewModel map, DisplayTree source, DisplayTree target)
        => Connections(map).Select(connection => connection with
        {
            TargetPath = target.Path(connection.TargetPath),
            SourcePaths = connection.SourcePaths.Select(path => source.Path(path)).ToArray(),
            AccessibleLabel = connection.AccessibleLabel is null ? null : connection.AccessibleLabel[..^connection.TargetPath.Length] + target.Path(connection.TargetPath)
        }).ToArray();
}
