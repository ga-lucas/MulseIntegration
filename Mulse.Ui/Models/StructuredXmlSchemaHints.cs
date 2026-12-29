using Mulse.Modules.Mapping;

namespace Mulse.Ui.Models;

public static class StructuredXmlSchemaHints
{
    public static IReadOnlyList<string> SourcePaths(XmlSchemaTreeViewModel tree)
    {
        var paths = new List<string> { "xml:/" };
        foreach (var root in tree.Roots)
        {
            foreach (var field in root.Fields)
            {
                if (field.UnsupportedReason is not null) continue;
                var segments = field.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length == 0) throw new ArgumentException("The schema tree contains an empty field path.");
                var path = "xml:" + string.Concat(segments.Select(segment => "/" + ExpandedSegment(segment, tree.Namespaces)));
                Add(path);
                if (field.Scalar && !segments[^1].StartsWith('@')) Add(path + "/text()");
            }
        }
        return paths;

        void Add(string path)
        {
            StructuredXml.ValidateStructuredPath(path);
            if (paths.Contains(path, StringComparer.Ordinal)) return;
            if (paths.Count >= ParsedDataMapping.MaxFields)
                throw new ArgumentException($"The XSD contains more than {ParsedDataMapping.MaxFields} discoverable paths. Supply a smaller schema.");
            paths.Add(path);
        }
    }

    public static IReadOnlyList<StructuredXmlTargetCandidate> TargetCandidates(XmlSchemaTreeViewModel tree, IReadOnlyList<string> elementNames)
    {
        var candidates = new List<StructuredXmlTargetCandidate>();
        foreach (var root in tree.Roots)
        {
            foreach (var field in root.Fields)
            {
                if (field.UnsupportedReason is not null) continue;
                var segments = field.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length != elementNames.Count + 1) continue;
                var expanded = segments.Select(segment => ExpandedSegment(segment, tree.Namespaces)
                    .Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal)).ToArray();
                if (!expanded.Take(elementNames.Count).SequenceEqual(elementNames, StringComparer.Ordinal)) continue;
                var attribute = expanded[^1].StartsWith('@');
                if (attribute && elementNames.Count == 0) continue;
                var name = attribute ? expanded[^1][1..] : expanded[^1];
                var kind = elementNames.Count == 0 ? "Root" : attribute ? "Attribute" : field.SelfRepeating ? "Repeat" : field.Scalar ? "Text" : "Object";
                candidates.Add(new(name, kind));
            }
        }
        return candidates.GroupBy(candidate => (candidate.Name, Attribute: candidate.Kind == "Attribute"))
            .Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    private static string ExpandedSegment(string segment, IReadOnlyDictionary<string, string> namespaces)
    {
        var attribute = segment.StartsWith('@');
        var name = attribute ? segment[1..] : segment;
        var colon = name.IndexOf(':');
        if (colon >= 0)
        {
            var prefix = name[..colon];
            var uri = prefix == "xml" ? "http://www.w3.org/XML/1998/namespace"
                : namespaces.TryGetValue(prefix, out var value) ? value
                : throw new ArgumentException($"The schema tree contains an unknown namespace prefix '{prefix}'.");
            name = "{" + uri + "}" + name[(colon + 1)..];
        }
        name = name.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
        return attribute ? "@" + name : name;
    }
}

public sealed record StructuredXmlTargetCandidate(string Name, string Kind);
