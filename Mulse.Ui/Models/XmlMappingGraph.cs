namespace Mulse.Ui.Models;

public sealed record XmlMappingGraphNode(string Path, string Key, int Depth, XmlSchemaSelectionViewModel? Selection, bool Mapped = false, bool Inferred = false, bool ConfiguredScope = false)
{
    public string? OriginalPath { get; init; }
    public bool CanConnect => Selection is { Field: { Scalar: true, Repeating: false, UnsupportedReason: null } };
    public bool Required => !Inferred && Selection?.Field.Required == true;
    public bool Unsupported => Selection is { Field: { UnsupportedReason: not null } } or { Field: { Scalar: false } };
    /// <summary>Inferred hints observe one sample only; configured repeat scopes are identified separately.</summary>
    public string Cardinality => Inferred ? ConfiguredScope ? Selection?.Field.SelfRepeating == true ? "repeat configured in map" : "inside configured repeat" : Selection?.Field.SelfRepeating == true ? "repeats in sample" : Selection?.Field.Repeating == true ? "inside repeat in sample" : "unknown"
        : Selection is not { } selection ? "unknown" : selection.Field.Repeating
        ? selection.Field.Required ? "1..*" : "0..*" : selection.Field.Required ? "1..1" : "0..1";
}

public static class XmlMappingGraph
{
    /// <summary>Every source path a field reads: its formula's sources, nothing for a constant, otherwise its own path.</summary>
    public static IReadOnlyList<string> SourcePaths(XmlFieldMappingViewModel field)
        => field.Expression is not null ? XmlFormula.SourcePaths(field.Expression).Concat(field.Condition is null ? [] : XmlFormula.SourcePaths(field.Condition)).Distinct(StringComparer.Ordinal).ToArray()
            : field.Constant is null ? [field.SourcePath] : [];

    // Fold and index functions have positional semantics beyond their catalog arity.
    private static bool IsOrdinaryVariadic(XmlValueExpressionViewModel? expression)
        => expression is { Kind: "Function", Function: not null, Arguments: not null }
            && expression.Function is "StringConcat" or "MathAdd" or "MathSubtract" or "MathMultiply" or "LogicalAnd" or "LogicalOr";

    public static bool CanEditFormulaArguments(XmlMappingViewModel map, XmlFieldMappingViewModel field)
        => map.Version == 2 && string.IsNullOrEmpty(field.SourcePath) && field.Constant is null && !field.FirstOccurrence
            && field.MissingValueBehavior == "Error" && field.DefaultValue is null && IsOrdinaryVariadic(field.Expression)
            && XmlFormula.Validate(field.Expression!, XmlCustomFunctions.ContextFor(map.CustomFunctions)) is null;

    public static bool CanAppendSource(XmlValueExpressionViewModel? expression)
        => IsOrdinaryVariadic(expression) && XmlFormula.Functions.TryGetValue(expression!.Function!, out var arity)
            && expression.Arguments.Count >= arity.Min && expression.Arguments.Count < arity.Max;

    public static bool CanAppendToField(XmlMappingViewModel map, XmlFieldMappingViewModel field)
    {
        if (map.Version != 2 || !string.IsNullOrEmpty(field.SourcePath) || field.Constant is not null || field.FirstOccurrence
            || field.MissingValueBehavior != "Error" || field.DefaultValue is not null || !CanAppendSource(field.Expression)) return false;
        var expression = field.Expression!;
        var candidate = new XmlValueExpressionViewModel { Kind = expression.Kind, Function = expression.Function,
            Arguments = [.. expression.Arguments, new() { Kind = "Source", SourcePath = "/placeholder/value" }] };
        return XmlFormula.Validate(candidate, XmlCustomFunctions.ContextFor(map.CustomFunctions)) is null;
    }

    public static bool TargetWithinScope(XmlMappingViewModel map, string target, string scope)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(scope)) return false;
        var targetKey = Key(target, map.Namespaces);
        var scopeKey = Key(scope, map.Namespaces);
        return targetKey == scopeKey || targetKey.StartsWith(scopeKey + "/", StringComparison.Ordinal);
    }

    public static bool CanCreateRepeat(XmlMappingViewModel map, XmlSchemaSelectionViewModel source, XmlSchemaSelectionViewModel target)
    {
        static bool Eligible(XmlSchemaSelectionViewModel selection) => selection.Field is
            { Scalar: false, SelfRepeating: true, GroupRepeating: false, UnsupportedReason: null }
            && selection.Field.Path != selection.Root.Path;
        static bool Within(string path, string scope) => path == scope || path.StartsWith(scope + "/", StringComparison.Ordinal);
        if (!Eligible(source) || !Eligible(target) || map.Repeats.Count >= 256 || map.RecordConditions.Count != 0
            || map.Fields.Any(field => field.Expression is not null || field.Condition is not null)
            || ((map.Fields.Count != 0 || map.Repeats.Count != 0 || map.OutputContainers is { Count: > 0 }) && Key("/" + map.TargetRoot, map.Namespaces) != Key(target.Root.Path, target.Namespaces))
            || (map.SourceRoot is not null && Key("/" + map.SourceRoot, map.Namespaces) != Key(source.Root.Path, source.Namespaces))) return false;

        var sourceKey = Key(source.Field.Path, source.Namespaces);
        var targetKey = Key(target.Field.Path, target.Namespaces);
        var sourceParents = source.Root.Fields.Where(field => field.SelfRepeating && source.Field.Path.StartsWith(field.Path + "/", StringComparison.Ordinal)).ToArray();
        var targetParents = target.Root.Fields.Where(field => field.SelfRepeating && target.Field.Path.StartsWith(field.Path + "/", StringComparison.Ordinal)).ToArray();
        if (sourceParents.Length != targetParents.Length) return false;
        foreach (var parent in sourceParents)
        {
            var parentKey = Key(parent.Path, source.Namespaces);
            if (!targetParents.Any(other => map.Repeats.Any(repeat => Key(repeat.SourcePath, map.Namespaces) == parentKey
                && Key("/" + map.TargetRoot + "/" + repeat.TargetPath, map.Namespaces) == Key(other.Path, target.Namespaces)))) return false;
        }
        foreach (var repeat in map.Repeats)
        {
            var repeatSource = Key(repeat.SourcePath, map.Namespaces);
            var repeatTarget = Key("/" + map.TargetRoot + "/" + repeat.TargetPath, map.Namespaces);
            if (Within(repeatSource, sourceKey) || Within(repeatTarget, targetKey)
                || Within(sourceKey, repeatSource) != Within(targetKey, repeatTarget)) return false;
        }
        return !(map.OutputContainers ?? []).Any(path =>
        {
            var containerTarget = Key("/" + map.TargetRoot + "/" + path, map.Namespaces);
            return Within(containerTarget, targetKey);
        }) && !map.Fields.Any(field =>
        {
            var fieldTarget = Key("/" + map.TargetRoot + "/" + field.TargetPath, map.Namespaces);
            return Within(fieldTarget, targetKey) || Within(targetKey, fieldTarget)
                || SourcePaths(field).Any(path => Within(Key(path, map.Namespaces), sourceKey));
        });
    }

    public static bool CanAddConstant(XmlMappingViewModel map, XmlSchemaSelectionViewModel target)
    {
        if (!target.Field.Scalar || target.Field.SelfRepeating || target.Field.GroupRepeating
            || target.Field.UnsupportedReason is not null || target.Field.Path == target.Root.Path) return false;
        var ancestors = target.Root.Fields.Where(field => field.SelfRepeating && target.Field.Path.StartsWith(field.Path + "/", StringComparison.Ordinal)).ToArray();
        return (!target.Field.Repeating || ancestors.Length > 0) && ancestors.All(ancestor => map.Repeats.Any(repeat =>
            Key("/" + map.TargetRoot + "/" + repeat.TargetPath, map.Namespaces) == Key(ancestor.Path, target.Namespaces)));
    }

    public static bool CanConnectWithinRepeats(XmlMappingViewModel map, XmlSchemaSelectionViewModel source, XmlSchemaSelectionViewModel target)
    {
        static bool Below(string path, string parent) => path.StartsWith(parent + "/", StringComparison.Ordinal);
        if (!source.Field.Scalar || !target.Field.Scalar || !source.Field.Repeating || !target.Field.Repeating
            || source.Field.SelfRepeating || target.Field.SelfRepeating || source.Field.UnsupportedReason is not null || target.Field.UnsupportedReason is not null)
            return false;
        var sourceAncestors = source.Root.Fields.Where(field => field.SelfRepeating && Below(source.Field.Path, field.Path)).ToArray();
        var targetAncestors = target.Root.Fields.Where(field => field.SelfRepeating && Below(target.Field.Path, field.Path)).ToArray();
        if (sourceAncestors.Length == 0 || sourceAncestors.Length != targetAncestors.Length) return false;
        return sourceAncestors.All(sourceRepeat => targetAncestors.Any(targetRepeat => map.Repeats.Any(repeat =>
            Key(repeat.SourcePath, map.Namespaces) == Key(sourceRepeat.Path, source.Namespaces)
            && Key("/" + map.TargetRoot + "/" + repeat.TargetPath, map.Namespaces) == Key(targetRepeat.Path, target.Namespaces))));
    }

    public static bool SourceFitsTargetRepeatScope(XmlMappingViewModel map, string sourcePath, string targetPath, IReadOnlyDictionary<string, string> namespaces)
    {
        static bool Within(string path, string scope) => path == scope || path.StartsWith(scope + "/", StringComparison.Ordinal);
        var source = Key(sourcePath, namespaces);
        var target = Key(targetPath, namespaces);
        // Runtime source scope matching is lexical, so equivalent prefixes must not bypass it.
        return map.Repeats.All(repeat => !Within(source, Key(repeat.SourcePath, namespaces))
            || (Within(sourcePath, repeat.SourcePath) && Within(target, Key(repeat.TargetPath, namespaces))));
    }

    public static string Key(string? path, IReadOnlyDictionary<string, string> namespaces)
        => string.Join("/", (path ?? string.Empty).Split('/').Select(segment =>
        {
            var attribute = segment.StartsWith('@');
            var name = attribute ? segment[1..] : segment;
            var colon = name.IndexOf(':');
            var expanded = colon > 0 && namespaces.TryGetValue(name[..colon], out var uri)
                ? "{" + Uri.EscapeDataString(uri) + "}" + name[(colon + 1)..] : "{}" + name;
            return (attribute ? "@" : "") + expanded;
        }));

    public const int MaxSampleCharacters = 200_000;
    // Conservative for the default 32 KB SignalR receive limit: JSON escaping can expand one UTF-16 code unit to 6 ASCII bytes (4,000 x 6 = 24 KB). The server limit is not raised.
    public const int MaxInteractiveSampleCharacters = 4_000;
    public const int MaxSampleDepth = 32;
    public const int MaxSampleNodes = 2_000;

    /// <summary>
    /// Infers an element/attribute outline from one XML sample. It never resolves DTDs, external entities or schemas, ignores text values,
    /// and reports optionality as unknown (Required is set only so a later connection keeps the fail-on-missing default). It is not an XSD.
    /// </summary>
    public static XmlSchemaTreeViewModel? InferTree(string? xml, IReadOnlyDictionary<string, string> mapNamespaces, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(xml)) { error = "Paste a sample XML document first."; return null; }
        if (xml.Length > MaxSampleCharacters) { error = $"Sample XML is limited to {MaxSampleCharacters:N0} characters."; return null; }
        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        string Prefix(string uri, string? preferred)
        {
            var existing = mapNamespaces.FirstOrDefault(entry => entry.Value == uri).Key ?? prefixes.FirstOrDefault(entry => entry.Value == uri).Key;
            if (existing is not null) { prefixes[existing] = uri; return existing; }
            var candidate = string.IsNullOrEmpty(preferred) || mapNamespaces.ContainsKey(preferred) || prefixes.ContainsKey(preferred) ? "h" + (prefixes.Count + 1) : preferred;
            while (mapNamespaces.ContainsKey(candidate) || prefixes.ContainsKey(candidate)) candidate += "x";
            prefixes[candidate] = uri;
            return candidate;
        }
        string Name(string uri, string local, string? preferred) => uri.Length == 0 ? local : Prefix(uri, preferred) + ":" + local;
        var fields = new List<XmlSchemaFieldViewModel>();
        var info = new Dictionary<string, (bool Children, bool Repeating)>(StringComparer.Ordinal);
        var order = new List<string>();
        var stack = new Stack<(string Path, Dictionary<string, int> Counts)>();
        string? rootPath = null;
        var count = 0;
        try
        {
            var settings = new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0,
                MaxCharactersInDocument = MaxSampleCharacters, IgnoreComments = true, IgnoreProcessingInstructions = true, IgnoreWhitespace = true
            };
            using var reader = System.Xml.XmlReader.Create(new StringReader(xml), settings);
            while (reader.Read())
            {
                if (reader.NodeType == System.Xml.XmlNodeType.EndElement) { stack.Pop(); continue; }
                if (reader.NodeType != System.Xml.XmlNodeType.Element) continue;
                if (stack.Count >= MaxSampleDepth) { error = $"Sample XML nesting is limited to {MaxSampleDepth} levels."; return null; }
                var name = Name(reader.NamespaceURI, reader.LocalName, reader.Prefix);
                string path;
                if (stack.Count == 0) { path = "/" + name; rootPath = path; }
                else
                {
                    var parent = stack.Peek();
                    path = parent.Path + "/" + name;
                    parent.Counts[path] = parent.Counts.GetValueOrDefault(path) + 1;
                    var parentInfo = info[parent.Path];
                    info[parent.Path] = (true, parentInfo.Repeating);
                    if (parent.Counts[path] > 1) info[path] = (info[path].Children, true);
                }
                if (!info.ContainsKey(path)) { if (++count > MaxSampleNodes) { error = $"Sample XML is limited to {MaxSampleNodes:N0} elements and attributes."; return null; } info[path] = (false, false); order.Add(path); }
                if (reader.HasAttributes)
                    while (reader.MoveToNextAttribute())
                    {
                        if (reader.NamespaceURI == "http://www.w3.org/2000/xmlns/") continue;
                        var attributePath = path + "/@" + Name(reader.NamespaceURI, reader.LocalName, reader.Prefix);
                        if (!info.ContainsKey(attributePath)) { if (++count > MaxSampleNodes) { error = $"Sample XML is limited to {MaxSampleNodes:N0} elements and attributes."; return null; } info[attributePath] = (false, false); order.Add(attributePath); }
                    }
                reader.MoveToElement();
                if (reader.IsEmptyElement) continue;
                stack.Push((path, new Dictionary<string, int>(StringComparer.Ordinal)));
            }
        }
        catch (System.Xml.XmlException exception) { error = "Sample XML is not well formed or uses prohibited constructs: " + exception.Message; return null; }
        if (rootPath is null) { error = "Sample XML has no root element."; return null; }
        foreach (var path in order.Where(path => path != rootPath))
        {
            var (children, selfRepeating) = info[path];
            var repeating = selfRepeating;
            var parent = path;
            while (parent.LastIndexOf('/') is var separator && separator > 0)
            {
                parent = parent[..separator];
                if (info.TryGetValue(parent, out var ancestor) && ancestor.Repeating) { repeating = true; break; }
            }
            var local = "/" + string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(segment =>
            {
                var attribute = segment.StartsWith('@');
                var name = attribute ? segment[1..] : segment;
                return (attribute ? "@" : "") + name[(name.IndexOf(':') + 1)..];
            }));
            fields.Add(new(path, local, !children, true, repeating, false, null, SelfRepeating: selfRepeating));
        }
        var rootName = rootPath[1..];
        return new(prefixes, [new(rootName, rootPath, fields)]);
    }

    public static IReadOnlyList<XmlMappingGraphNode> Nodes(XmlMappingViewModel map, XmlSchemaTreeViewModel? tree, bool source, bool inferred = false)
    {
        var mappedKeys = source
            ? map.Fields.SelectMany(SourcePaths).Concat(map.RecordConditions.Where(record => record.Condition is not null).SelectMany(record => XmlFormula.SourcePaths(record.Condition!)))
                .Select(path => Key(path, map.Namespaces)).ToHashSet(StringComparer.Ordinal)
            : map.Fields.Select(field => Key("/" + map.TargetRoot + "/" + field.TargetPath, map.Namespaces)).ToHashSet(StringComparer.Ordinal);
        var nodes = new Dictionary<string, XmlMappingGraphNode>(StringComparer.Ordinal);
        void Add(string path, IReadOnlyDictionary<string, string> namespaces, XmlSchemaSelectionViewModel? selection, bool configuredScope = false)
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            for (var index = 0; index < segments.Length; index++)
            {
                var prefix = "/" + string.Join("/", segments.Take(index + 1));
                var key = Key(prefix, namespaces);
                var last = index == segments.Length - 1;
                var candidate = new XmlMappingGraphNode(prefix, key, index, last ? selection : null, mappedKeys.Contains(key), inferred && selection is not null, last && configuredScope);
                if (!nodes.TryGetValue(key, out var existing)) nodes[key] = candidate;
                else nodes[key] = existing with
                {
                    Selection = candidate.Selection ?? existing.Selection,
                    Mapped = existing.Mapped || candidate.Mapped,
                    Inferred = existing.Inferred || candidate.Inferred,
                    ConfiguredScope = candidate.Selection is null ? existing.ConfiguredScope : candidate.ConfiguredScope
                };
            }
        }
        if (tree is not null)
            foreach (var root in tree.Roots)
            {
                Add(root.Path, tree.Namespaces, null);
                if (!inferred || map.Repeats.Count == 0)
                {
                    foreach (var field in root.Fields) Add(field.Path, tree.Namespaces, new(root, field, tree.Namespaces));
                    continue;
                }
                var repeatKeys = map.Repeats.Select(repeat => Key(source ? repeat.SourcePath : "/" + map.TargetRoot + "/" + repeat.TargetPath, map.Namespaces)).ToHashSet(StringComparer.Ordinal);
                var fields = root.Fields.Select(field =>
                {
                    var key = Key(field.Path, tree.Namespaces);
                    var self = !field.Scalar && repeatKeys.Contains(key);
                    var parent = key;
                    var inside = false;
                    while (parent.LastIndexOf('/') is var separator && separator > 0)
                    {
                        parent = parent[..separator];
                        if (repeatKeys.Contains(parent)) { inside = true; break; }
                    }
                    return field with { SelfRepeating = field.SelfRepeating || self, Repeating = field.Repeating || self || inside };
                }).ToArray();
                var projectedRoot = root with { Fields = fields };
                for (var index = 0; index < fields.Length; index++)
                {
                    var field = fields[index];
                    var original = root.Fields[index];
                    Add(field.Path, tree.Namespaces, new(projectedRoot, field, tree.Namespaces),
                        field.Repeating != original.Repeating || field.SelfRepeating != original.SelfRepeating);
                }
            }
        foreach (var field in map.Fields)
            foreach (var path in source ? SourcePaths(field) : ["/" + map.TargetRoot + "/" + field.TargetPath])
                if (!string.IsNullOrWhiteSpace(path)) Add(path, map.Namespaces, null);
        if (!source)
            foreach (var path in map.OutputContainers ?? []) Add("/" + map.TargetRoot + "/" + path, map.Namespaces, null);
        if (source)
            foreach (var record in map.RecordConditions.Where(record => record.Condition is not null))
                foreach (var path in XmlFormula.SourcePaths(record.Condition!))
                    if (!string.IsNullOrWhiteSpace(path)) Add(path, map.Namespaces, null);
        var children = nodes.Values.ToLookup(node =>
        {
            var separator = node.Key.LastIndexOf('/');
            var parent = separator < 0 ? string.Empty : node.Key[..separator];
            return nodes.ContainsKey(parent) ? parent : string.Empty;
        }, StringComparer.Ordinal);
        var ordered = new List<XmlMappingGraphNode>(nodes.Count);
        var pending = new Stack<XmlMappingGraphNode>(children[string.Empty].Reverse());
        while (pending.TryPop(out var node))
        {
            ordered.Add(node);
            foreach (var child in children[node.Key].Reverse()) pending.Push(child);
        }
        return ordered;
    }

    public static bool HasChildren(IReadOnlyList<XmlMappingGraphNode> nodes, XmlMappingGraphNode node)
        => nodes.Any(candidate => candidate.Depth == node.Depth + 1 && candidate.Key.StartsWith(node.Key + "/", StringComparison.Ordinal));

    public static string NamespaceCue(XmlMappingGraphNode node, IReadOnlyDictionary<string, string>? fallbackNamespaces = null)
    {
        var segment = node.Path.Split('/').LastOrDefault() ?? string.Empty;
        if (segment.StartsWith('@')) segment = segment[1..];
        var colon = segment.IndexOf(':');
        if (colon <= 0) return string.Empty;
        var prefix = segment[..colon];
        var namespaces = node.Selection?.Namespaces ?? fallbackNamespaces;
        return namespaces is not null && namespaces.TryGetValue(prefix, out var uri) ? $"xmlns:{prefix} = {uri}" : $"namespace prefix {prefix} is unresolved";
    }

    public static IReadOnlyList<XmlMappingGraphNode> VisibleNodes(IReadOnlyList<XmlMappingGraphNode> nodes, string? search, IReadOnlySet<string> collapsed)
    {
        var query = search?.Trim();
        var matching = string.IsNullOrEmpty(query) ? null : nodes.Where(node => node.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        HashSet<string>? included = null;
        if (matching is not null)
        {
            included = new(StringComparer.Ordinal);
            foreach (var match in matching)
            {
                var key = match.Key;
                while (key.Length > 0 && included.Add(key))
                {
                    var separator = key.LastIndexOf('/');
                    if (separator < 0) break;
                    key = key[..separator];
                }
            }
        }
        return nodes.Where(node =>
        {
            if (included is not null) return included.Contains(node.Key);
            var parent = node.Key;
            while (true)
            {
                var separator = parent.LastIndexOf('/');
                if (separator < 0) break;
                parent = parent[..separator];
                if (collapsed.Contains(parent)) return false;
            }
            return true;
        }).ToArray();
    }
}
