using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Mulse.Ui.Models;

public sealed record XsltTreeMappingProjection(IReadOnlyList<string> OutputPaths, IReadOnlyList<TreeMappingConnection> Connections,
    IReadOnlyList<XsltVisualFieldViewModel> Fields)
{
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";
    private static readonly Regex SimplePath = new(@"\A(?:\.|/?(?:[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z_][A-Za-z0-9_.-]*)?/)*@?[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z_][A-Za-z0-9_.-]*)?)\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static XsltTreeMappingProjection Build(XsltVisualProposalResponseViewModel analysis, IReadOnlyDictionary<string, string> values)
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
        return new(outputs.Distinct(StringComparer.Ordinal).ToArray(), connections, fields);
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
