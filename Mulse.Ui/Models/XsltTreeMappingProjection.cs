using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mulse.Ui.Models;

public sealed record XsltTreeMappingProjection(IReadOnlyList<string> OutputPaths, IReadOnlyList<TreeMappingConnection> Connections,
    IReadOnlyList<XsltVisualFieldViewModel> Fields, IReadOnlyList<string>? SourceHints = null,
    IReadOnlyDictionary<string, string>? RepeatSourceScopes = null)
{
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";
    private static readonly Regex SimplePath = new(@"\A(?:\.|/?(?:[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z_][A-Za-z0-9_.-]*)?/)*@?[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z_][A-Za-z0-9_.-]*)?)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static XsltTreeMappingProjection Build(XsltVisualProposalResponseViewModel analysis, IReadOnlyDictionary<string, string> values, XmlSchemaTreeViewModel? sourceTree = null, XmlSchemaTreeViewModel? sampleTree = null)
    {
        if (analysis.Classification != "FullySupported") return new([], [], []);
        using var reader = XmlReader.Create(new StringReader(analysis.ProposedXslt ?? throw new InvalidOperationException("Supported XSLT analysis is missing its source.")),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000 });
        var document = XDocument.Load(reader);
        var elements = document.Root!.DescendantsAndSelf().ToArray();
        var indices = elements.Select((element, index) => (element, index)).ToDictionary(item => item.element, item => item.index);
        var fieldsByNode = analysis.Fields.ToLookup(field => field.NodeIndex);
        var contexts = new Dictionary<XElement, string?>();
        var outputs = new List<string>();
        var connections = new List<TreeMappingConnection>();
        var fields = new List<XsltVisualFieldViewModel>();
        string Value(XsltVisualFieldViewModel field) => values.GetValueOrDefault(field.Id, field.Value);
        for (var index = 0; index < elements.Length; index++)
        {
            var element = elements[index];
            var context = element.Parent is not null ? contexts[element.Parent] : null;
            if (element.Name == Xsl + "template") context = Resolve(element.Attribute("match")!.Value, "/", element);
            var target = Target(element);
            if (element.Name.Namespace != Xsl) outputs.Add(target);
            foreach (var field in fieldsByNode[index])
            {
                var value = Value(field);
                var source = field.Label == "Source value path" ? Resolve(value, context, element) : null;
                var kind = field.Label switch
                {
                    "Source value path" => "Field",
                    "Repeat source path" => "Repeat context",
                    "Condition XPath" => "Condition",
                    _ => "Constant"
                };
                var fieldTarget = field.Label.StartsWith("Output attribute ", StringComparison.Ordinal)
                    ? target.TrimEnd('/') + "/@" + Escape(field.Label[($"Output attribute {element.Name}/@").Length..])
                    : target;
                outputs.Add(fieldTarget);
                var scopes = element.Ancestors().Reverse().Where(node => node.Name == Xsl + "for-each" || node.Name == Xsl + "if" || node.Name == Xsl + "when" || node.Name == Xsl + "otherwise")
                    .Select(node => node.Name.LocalName + " " + string.Join("; ", fieldsByNode[indices[node]].Select(Value)));
                var description = $"{field.Label}: {value}; line {field.Line}; " + string.Join(" / ", scopes);
                if (field.Label == "Source value path" && source is null) description += "; unresolved draft path/context: no source line drawn";
                if (kind is "Condition" or "Repeat context") description += "; control only, not a value assignment";
                connections.Add(new(kind, fieldTarget, source is null ? [] : [source], description, $"Select XSLT connection {field.Id}: {field.Label}"));
                fields.Add(field);
            }
            if (element.Name == Xsl + "for-each")
            {
                var repeat = fieldsByNode[index].Single(field => field.Label == "Repeat source path");
                context = Resolve(Value(repeat), context, element);
            }
            contexts.Add(element, context);
        }
        var schema = SchemaSourcePaths(sourceTree);
        var sample = SchemaSourcePaths(sampleTree, includeScalarRoot: true);
        var repeatScopes = schema.RepeatScopes.Concat(sample.RepeatScopes)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.MaxBy(item => item.Value.Length).Value, StringComparer.Ordinal);
        var unrestricted = schema.Unrestricted.Concat(sample.Unrestricted).Where(path => !repeatScopes.ContainsKey(path)).ToHashSet(StringComparer.Ordinal);
        var sourceHints = unrestricted.Concat(repeatScopes.Keys).ToArray();
        return new(outputs.Distinct(StringComparer.Ordinal).ToArray(), connections, fields, sourceHints, repeatScopes);
    }

    private static (IReadOnlyList<string> Unrestricted, IReadOnlyDictionary<string, string> RepeatScopes) SchemaSourcePaths(XmlSchemaTreeViewModel? tree, bool includeScalarRoot = false)
    {
        if (tree is null) return ([], new Dictionary<string, string>());
        var paths = new List<(string Path, XmlSchemaFieldViewModel Field)>();
        var fields = tree.Roots.SelectMany(root => includeScalarRoot && root.Fields.All(field => field.Path.StartsWith(root.Path + "/@", StringComparison.Ordinal))
            ? root.Fields.Append(new XmlSchemaFieldViewModel(root.Path, root.Path, true, true, false, false, null)) : root.Fields);
        foreach (var field in fields)
        {
            if (!field.Path.StartsWith('/') || field.Path.Length > 2048 || !SimplePath.IsMatch(field.Path)) continue;
            var segments = new List<string>();
            var valid = true;
            foreach (var part in field.Path[1..].Split('/'))
            {
                var attribute = part.StartsWith('@');
                var name = attribute ? part[1..] : part;
                var colon = name.IndexOf(':');
                if (colon >= 0)
                {
                    var prefix = name[..colon];
                    var uri = prefix == "xml" ? XNamespace.Xml.NamespaceName : tree.Namespaces.GetValueOrDefault(prefix);
                    if (string.IsNullOrEmpty(uri)) { valid = false; break; }
                    name = "{" + uri + "}" + name[(colon + 1)..];
                }
                segments.Add((attribute ? "@" : "") + Escape(name));
            }
            if (valid) paths.Add(("/" + string.Join("/", segments), field));
        }
        var groups = paths.GroupBy(item => item.Path, StringComparer.Ordinal).ToArray();
        var unique = groups.Where(group => group.Count() == 1).Select(group => group.First()).ToArray();
        var byPath = unique.ToDictionary(item => item.Path, item => item.Field, StringComparer.Ordinal);
        var ambiguous = groups.Where(group => group.Count() != 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var unrestricted = new List<string>();
        var repeatScopes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in unique.Where(item => item.Field.Scalar && !item.Field.GroupRepeating && item.Field.UnsupportedReason is null))
        {
            string? requiredScope = item.Field.Repeating && (includeScalarRoot || item.Field.SelfRepeating) ? item.Path : null;
            var parent = item.Path;
            var hasAmbiguousAncestor = false;
            while (parent.LastIndexOf('/') is var separator && separator > 0)
            {
                parent = parent[..separator];
                if (ambiguous.Contains(parent)) { hasAmbiguousAncestor = true; break; }
                if (requiredScope is null && byPath.TryGetValue(parent, out var ancestor)
                    && (includeScalarRoot ? ancestor.Repeating : ancestor.SelfRepeating)
                    && ancestor.UnsupportedReason is null) requiredScope = parent;
            }
            if (hasAmbiguousAncestor) continue;
            if (requiredScope is not null) repeatScopes.Add(item.Path, requiredScope);
            else if (!item.Field.Repeating) unrestricted.Add(item.Path);
        }
        return (unrestricted, repeatScopes);
    }

    public XsltVisualConnectionViewModel? StaticConnection(XsltVisualProposalResponseViewModel analysis, string source, string target)
    {
        if (analysis.Classification != "FullySupported" || source.Length > 2048 || !source.StartsWith('/')
            || !(SourceHints?.Contains(source, StringComparer.Ordinal) == true
                || Connections.Any(connection => connection.Kind == "Field" && connection.SourcePaths.Contains(source, StringComparer.Ordinal)))) return null;
        var matches = Connections.Select((connection, index) => (connection, index))
            .Where(item => item.connection.TargetPath == target).ToArray();
        if (matches.Length != 1 || !Fields[matches[0].index].CanConnect) return null;
        using var reader = XmlReader.Create(new StringReader(analysis.ProposedXslt ?? throw new InvalidOperationException("Supported XSLT analysis is missing its source.")),
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000 });
        var elements = XDocument.Load(reader).Root!.DescendantsAndSelf().ToArray();
        var field = Fields[matches[0].index];
        if (field.NodeIndex < 0 || field.NodeIndex >= elements.Length) return null;
        var element = elements[field.NodeIndex];
        var template = element.Ancestors().FirstOrDefault(node => node.Name == Xsl + "template");
        if (template?.Attribute("match") is not { } match || element.Name.Namespace == Xsl
            || elements.Count(node => node.Name.Namespace != Xsl && Target(node) == target) != 1) return null;
        var context = Resolve(match.Value, "/", template);
        if (context is null) return null;
        var hasRepeat = false;
        var controls = element.Ancestors().TakeWhile(node => node != template).Reverse().Where(node => node.Name.Namespace == Xsl);
        foreach (var control in controls)
        {
            if (control.Name == Xsl + "if" || control.Name == Xsl + "choose" || control.Name == Xsl + "when" || control.Name == Xsl + "otherwise") continue;
            if (control.Name != Xsl + "for-each" || control.Attribute("select") is not { } select) return null;
            var resolved = Resolve(select.Value, context, control);
            if (resolved is null) return null;
            context = resolved;
            hasRepeat = true;
        }
        var referenced = Connections.Any(connection => connection.Kind == "Field" && connection.SourcePaths.Contains(source, StringComparer.Ordinal));
        if (!referenced && RepeatSourceScopes?.TryGetValue(source, out var requiredScope) == true
            && (!hasRepeat || context != requiredScope && !context.StartsWith(requiredScope + "/", StringComparison.Ordinal))) return null;
        if (!hasRepeat)
        {
            var absolute = AbsoluteXPath(source, element);
            return absolute is null ? null : new(field.Id, absolute.Value.Path, absolute.Value.Namespaces);
        }
        if (source == context) return new(field.Id, ".", new Dictionary<string, string>());
        var prefix = context.TrimEnd('/') + "/";
        if (!source.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var relative = AbsoluteXPath("/" + source[prefix.Length..], element);
        return relative is null ? null : new(field.Id, relative.Value.Path[1..], relative.Value.Namespaces);
    }

    private static (string Path, IReadOnlyDictionary<string, string> Namespaces)? AbsoluteXPath(string source, XElement target)
    {
        var prefixes = target.AncestorsAndSelf().SelectMany(element => element.Attributes())
            .Where(attribute => attribute.IsNamespaceDeclaration && attribute.Name.LocalName != "xmlns")
            .Select(attribute => attribute.Name.LocalName).Append("xml").Distinct(StringComparer.Ordinal).ToArray();
        var declarations = new Dictionary<string, string>(StringComparer.Ordinal);
        var segments = new List<string>();
        foreach (var escaped in source[1..].Split('/'))
        {
            var segment = escaped.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);
            var attribute = segment.StartsWith('@');
            var name = attribute ? segment[1..] : segment;
            if (name.StartsWith('{'))
            {
                var end = name.LastIndexOf('}');
                if (end <= 1 || end == name.Length - 1) return null;
                var uri = name[1..end];
                var prefix = prefixes.FirstOrDefault(candidate => target.GetNamespaceOfPrefix(candidate)?.NamespaceName == uri)
                    ?? declarations.FirstOrDefault(entry => entry.Value == uri).Key;
                if (prefix is null)
                {
                    if (uri.Length > 2048 || declarations.Count >= 32) return null;
                    var number = 1;
                    do { prefix = "src" + number++; }
                    while (target.GetNamespaceOfPrefix(prefix) is not null || declarations.ContainsKey(prefix));
                    declarations.Add(prefix, uri);
                }
                name = prefix + ":" + name[(end + 1)..];
            }
            segments.Add((attribute ? "@" : "") + name);
        }
        var path = "/" + string.Join("/", segments);
        return path.Length <= 2048 && SimplePath.IsMatch(path) ? (path, declarations) : null;
    }

    private static string Target(XElement element)
    {
        var segments = element.AncestorsAndSelf().Reverse().Where(node => node.Name.Namespace != Xsl).Select(node => Escape(node.Name.ToString()));
        return "/" + string.Join("/", segments);
    }

    private static string Escape(string segment) => segment.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private static string? Resolve(string path, string? context, XElement element)
    {
        if (path == "/") return "/";
        if (path.Length > 2048 || !SimplePath.IsMatch(path)) return null;
        if (path == ".") return context;
        if (!path.StartsWith('/') && context is null) return null;
        var segments = new List<string>();
        foreach (var part in path.TrimStart('/').Split('/'))
        {
            var attribute = part.StartsWith('@');
            var name = attribute ? part[1..] : part;
            var colon = name.IndexOf(':');
            if (colon >= 0)
            {
                var ns = element.GetNamespaceOfPrefix(name[..colon]);
                if (ns is null) return null;
                name = (ns + name[(colon + 1)..]).ToString();
            }
            segments.Add((attribute ? "@" : "") + Escape(name));
        }
        return (path.StartsWith('/') ? "" : context!.TrimEnd('/')) + "/" + string.Join("/", segments);
    }
}
