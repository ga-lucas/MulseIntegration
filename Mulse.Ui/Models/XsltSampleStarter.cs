using System.Xml.Linq;

namespace Mulse.Ui.Models;

public static class XsltSampleStarter
{
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";
    private const int MaxNodes = 128;

    public static bool TryCreate(string sample, out string stylesheet, out string output, out IReadOnlyList<string> repeatedPaths, out string error)
    {
        stylesheet = output = string.Empty;
        repeatedPaths = [];
        var tree = XmlMappingGraph.InferTree(sample, new Dictionary<string, string>(), out var sampleError);
        if (tree is null) { error = sampleError ?? "Unable to inspect the expected XML."; return false; }
        var root = tree.Roots.Single();
        if (root.Fields.Count + 1 > MaxNodes)
        { error = $"A sample starter supports at most {MaxNodes} elements and attributes."; return false; }

        bool TryName(string segment, out XName name)
        {
            name = null!;
            var colon = segment.IndexOf(':');
            var local = colon < 0 ? segment : segment[(colon + 1)..];
            var ns = colon < 0 ? string.Empty : tree.Namespaces[segment[..colon]];
            if (local.Length > 256 || ns.Length > 2048 || ns.Length > 0 && (!Uri.IsWellFormedUriString(ns, UriKind.Absolute)
                || ns is "http://www.w3.org/1999/XSL/Transform" or "http://www.w3.org/XML/1998/namespace" or "http://www.w3.org/2000/xmlns/")) return false;
            name = XName.Get(local, ns);
            return true;
        }
        if (!TryName(root.Path[1..], out var rootName))
        { error = "The sample contains an unsupported element name or namespace."; return false; }
        var literalRoot = new XElement(rootName);
        var elements = new Dictionary<string, XElement>(StringComparer.Ordinal) { [root.Path] = literalRoot };
        foreach (var field in root.Fields)
        {
            var separator = field.Path.LastIndexOf('/');
            var segment = field.Path[(separator + 1)..];
            var attribute = segment.StartsWith('@');
            if (separator <= 0 || !elements.TryGetValue(field.Path[..separator], out var parent)
                || !TryName(attribute ? segment[1..] : segment, out var name))
            { error = "The sample contains an unsupported element or attribute name, namespace or structure."; return false; }
            if (attribute) parent.SetAttributeValue(name, string.Empty);
            else
            {
                var child = new XElement(name);
                parent.Add(child);
                elements.Add(field.Path, child);
            }
        }
        var result = new XElement(Xsl + "stylesheet",
            new XAttribute(XNamespace.Xmlns + "xsl", Xsl.NamespaceName),
            new XAttribute("version", "1.0"),
            new XElement(Xsl + "output", new XAttribute("method", "xml")),
            new XElement(Xsl + "template", new XAttribute("match", "/"), literalRoot));
        stylesheet = result.ToString(SaveOptions.DisableFormatting);
        output = literalRoot.ToString();
        repeatedPaths = root.Fields.Where(field => field.SelfRepeating).Select(field => field.Path).ToArray();
        error = string.Empty;
        return true;
    }
}
