using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Xsl;
using Service.Models;

namespace Service.Mapping;

public static class XsltVisualProposal
{
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";
    private const string Name = @"[A-Za-z_][A-Za-z0-9_.-]*(?::[A-Za-z_][A-Za-z0-9_.-]*)?";
    private const string Path = @"(?:\.|/?(?:" + Name + @"/)*(?:@?" + Name + @"))";

    public static XsltVisualProposalResponse Analyze(XsltVisualProposalRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(request.Xslt) || request.Xslt.Length > 1_000_000)
            throw new ArgumentException("Supply inline XSLT of at most 1,000,000 characters; file paths and references are not resolved.");
        if (ConfigValues.ConfigValueResolver.TokenPattern().IsMatch(request.Xslt))
            throw new ArgumentException("Visual proposals never resolve configuration or secret references. Analyze a separate inline copy instead.");
        try
        {
            using var reader = XmlReader.Create(new StringReader(request.Xslt), new XmlReaderSettings
                { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1_000_000 });
            var document = XDocument.Load(reader, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
            var root = document.Root ?? throw new ArgumentException("A stylesheet root is required.");
            var elements = root.DescendantsAndSelf().Take(2049).ToArray();
            if (elements.Length > 2048 || elements.Any(element => element.Ancestors().Take(64).Count() == 64))
                throw new ArgumentException("Visual analysis supports at most 2,048 elements and 64 XML nesting levels.");
            var diagnostics = new List<string>();
            var outline = new List<XsltVisualOutline>();
            var fields = new List<XsltVisualField>();
            var targets = new Dictionary<string, XObject>(StringComparer.Ordinal);
            var optionalEmptyFields = new HashSet<string>(StringComparer.Ordinal);
            var nodeIndex = -1;
            void Unsupported(XObject node, string reason) => diagnostics.Add($"Line {Line(node)}: {reason}");
            void Field(XObject node, string label, string value, bool optionalEmpty = false)
            {
                var id = fields.Count.ToString(CultureInfo.InvariantCulture);
                fields.Add(new(id, label, value, Line(node), nodeIndex,
                    node is XElement element && element.Name.Namespace != Xsl && !element.Nodes().Any()));
                targets.Add(id, node);
                if (optionalEmpty) optionalEmptyFields.Add(id);
            }
            if (root.Name != Xsl + "stylesheet" && root.Name != Xsl + "transform") Unsupported(root, "Use an XSLT stylesheet/transform root.");
            if (root.Attribute("version")?.Value != "1.0") Unsupported(root, "Only XSLT 1.0 has a visual proposal.");
            var templates = root.Elements(Xsl + "template").ToArray();
            if (templates.Length != 1 || !Matches(templates.FirstOrDefault()?.Attribute("match")?.Value ?? "", "^/(?:" + Name + ")?$"))
                Unsupported(root, "The first subset requires one template matching / or /QName; multiple/named templates remain source-only.");
            foreach (var element in elements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var instruction = element.Name.Namespace == Xsl;
                nodeIndex = outline.Count;
                outline.Add(new(element.Ancestors().Count(), instruction ? "xsl:" + element.Name.LocalName : "Output " + element.Name, Line(element)));
                if (!instruction)
                {
                    if (!element.Ancestors(Xsl + "template").Any()) Unsupported(element, "Literal output must be inside the template.");
                    foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                    {
                        if (attribute.Name.Namespace == Xsl || attribute.Value.Contains('{') || attribute.Value.Contains('}'))
                            Unsupported(attribute, "XSLT attributes and attribute-value templates remain source-only.");
                        else if (attribute.Name.Namespace != XNamespace.Xml)
                            Field(attribute, "Output attribute " + element.Name + "/@" + attribute.Name, attribute.Value);
                    }
                }
                else
                {
                    string[] allowed = element.Name.LocalName switch
                    {
                        "stylesheet" or "transform" when element == root => ["version", "exclude-result-prefixes"],
                        "output" when element.Parent == root => ["method", "version", "encoding", "omit-xml-declaration", "standalone", "doctype-public", "doctype-system", "cdata-section-elements", "indent", "media-type"],
                        "template" when element.Parent == root => ["match"],
                        "value-of" => ["select"],
                        "for-each" => ["select"],
                        "if" or "when" => ["test"],
                        "choose" or "otherwise" or "text" => [],
                        _ => ["__unsupported__"]
                    };
                    if (allowed.Contains("__unsupported__")) Unsupported(element, "Instruction xsl:" + element.Name.LocalName + " is not visually editable in this subset.");
                    foreach (var attribute in element.Attributes().Where(attribute => !attribute.IsNamespaceDeclaration))
                    {
                        if (attribute.Name.Namespace == XNamespace.Xml) continue;
                        if (attribute.Name.Namespace != XNamespace.None || !allowed.Contains(attribute.Name.LocalName, StringComparer.Ordinal))
                            Unsupported(attribute, "Unsupported attribute " + attribute.Name + ".");
                    }
                    if (element.Name == Xsl + "value-of" || element.Name == Xsl + "for-each")
                    {
                        var select = element.Attribute("select");
                        if (select is null || !Matches(select.Value, "^" + Path + "$")) Unsupported(element, "Visual selection requires a simple namespace-aware path (no functions, predicates, variables or //).");
                        else Field(select, element.Name == Xsl + "for-each" ? "Repeat source path" : "Source value path", select.Value);
                    }
                    if (element.Name == Xsl + "if" || element.Name == Xsl + "when")
                    {
                        var test = element.Attribute("test");
                        if (test is null || !Matches(test.Value, "^" + Path + "(?:\\s*(?:=|!=|<=|>=|<|>)\\s*(?:'[^']*'|\"[^\"]*\"|-?[0-9]+(?:\\.[0-9]+)?))?$"))
                            Unsupported(element, "Visual conditions support a simple path, optionally compared with a string/number literal.");
                        else Field(test, "Condition XPath", test.Value);
                    }
                }
                foreach (var text in element.Nodes().OfType<XText>())
                {
                    var optionalLiteralText = element.Name.Namespace != Xsl && string.IsNullOrWhiteSpace(text.Value)
                        && element.Nodes().All(node => node is XText);
                    if (element.Name == Xsl + "text" || !string.IsNullOrWhiteSpace(text.Value) || optionalLiteralText)
                        Field(text, "Text in " + element.Name.LocalName, text.Value,
                            optionalEmpty: optionalLiteralText || text.Value.Length == 0);
                }
                if (!element.Nodes().Any() && (element.Name == Xsl + "text" || element.Name.Namespace != Xsl))
                    Field(element, "Text in " + element.Name.LocalName, "", optionalEmpty: true);
            }
            var emptyFieldsOmitted = fields.Count > 512 && optionalEmptyFields.Count > 0;
            if (emptyFieldsOmitted)
            {
                var retained = fields.Where(field => !optionalEmptyFields.Contains(field.Id))
                    .Select(field => (Field: field, Target: targets[field.Id])).ToArray();
                fields.Clear();
                targets.Clear();
                foreach (var (field, target) in retained)
                {
                    var id = fields.Count.ToString(CultureInfo.InvariantCulture);
                    fields.Add(field with { Id = id });
                    targets.Add(id, target);
                }
            }
            if (fields.Count > 512) throw new ArgumentException("Visual proposals support at most 512 editable fields.");
            if (diagnostics.Count > 0)
            {
                if (request.Edits is { Count: > 0 } || request.Connection is not null) throw new ArgumentException("Unsupported stylesheets are read-only; no partial rewrite is permitted.");
                return new(fields.Count == 0 ? "Unsupported" : "PartiallySupported", diagnostics, outline, [], null);
            }
            Compile(document);
            var notices = emptyFieldsOmitted
                ? new[] { "Empty and whitespace-only text controls are unavailable because this map exceeds the 512-field visual limit with them included; other values remain editable." }
                : Array.Empty<string>();
            if (request.Edits is { Count: > 512 }) throw new ArgumentException("At most 512 visual edits are supported.");
            if (request.Connection is not null && request.Edits is { Count: > 0 })
                throw new ArgumentException("A connection proposal cannot be combined with visual field edits.");
            var used = new HashSet<string>(StringComparer.Ordinal);
            var changed = false;
            if (request.Connection is { } connection)
            {
                if (connection.Id is null || connection.SourcePath is null || !targets.TryGetValue(connection.Id, out var connectionTarget)
                    || connectionTarget is not XElement target || target.Name.Namespace == Xsl || target.Nodes().Any())
                    throw new ArgumentException("Choose an analyzed empty literal output element for the connection.");
                if (!Matches(connection.SourcePath, "^" + Path + "$"))
                    throw new ArgumentException("A connection requires a simple XPath without functions, predicates, variables or //.");
                var valueOf = new XElement(Xsl + "value-of", new XAttribute("select", connection.SourcePath));
                if (connection.Namespaces is { } namespaces)
                {
                    if (namespaces.Count > 32) throw new ArgumentException("A connection supports at most 32 namespace declarations.");
                    var usedPrefixes = connection.SourcePath.Split('/').Select(segment => segment.TrimStart('@'))
                        .Where(segment => segment.Contains(':')).Select(segment => segment[..segment.IndexOf(':')]).ToHashSet(StringComparer.Ordinal);
                    foreach (var (prefix, uri) in namespaces)
                    {
                        if (string.IsNullOrEmpty(prefix) || prefix.Length > 128 || prefix.StartsWith("xml", StringComparison.OrdinalIgnoreCase)
                            || string.IsNullOrEmpty(uri) || uri.Length > 2048 || !usedPrefixes.Contains(prefix))
                            throw new ArgumentException("Each connection namespace must bind a used, non-reserved prefix to a nonempty URI.");
                        XmlConvert.VerifyNCName(prefix);
                        XmlConvert.VerifyXmlChars(uri);
                        var existing = target.GetNamespaceOfPrefix(prefix);
                        if (existing is not null && existing.NamespaceName != uri)
                            throw new ArgumentException("Connection namespace declarations cannot shadow an existing prefix.");
                        valueOf.Add(new XAttribute(XNamespace.Xmlns + prefix, uri));
                    }
                }
                target.Add(valueOf);
                changed = true;
            }
            foreach (var edit in request.Edits ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (edit is null || edit.Id is null || edit.Value is null || edit.Value.Length > 65536 || !used.Add(edit.Id) || !targets.TryGetValue(edit.Id, out var target))
                    throw new ArgumentException("Each visual edit needs a unique analyzed field ID and a value of at most 65,536 characters.");
                XmlConvert.VerifyXmlChars(edit.Value);
                var original = fields[int.Parse(edit.Id, CultureInfo.InvariantCulture)].Value;
                if (edit.Value == original) continue;
                changed = true;
                if (target is XAttribute attribute) attribute.Value = edit.Value;
                else if (target is XCData cdata && (edit.Value.Contains('\r') || edit.Value.Contains("]]>", StringComparison.Ordinal)))
                    cdata.ReplaceWith(new XText(edit.Value));
                else if (target is XText text) text.Value = edit.Value;
                else if (target is XElement element) element.Add(new XText(edit.Value));
            }
            if (!changed) return new("FullySupported", notices, outline, fields, request.Xslt);
            var proposed = Serialize(document);
            var checkedProposal = Analyze(new(proposed), cancellationToken);
            if (checkedProposal.Classification != "FullySupported")
                throw new ArgumentException("The proposed changes leave the supported subset: " + string.Join(" ", checkedProposal.Diagnostics));
            return new("FullySupported", notices, outline, fields, proposed);
        }
        catch (Exception exception) when (exception is XmlException or XsltException)
        {
            throw new ArgumentException("Unable to analyze/propose XSLT; original source is unchanged: " + exception.Message, exception);
        }
    }

    internal static string Serialize(XDocument document)
    {
        // Entitize significant carriage returns so re-parsing preserves unrelated literal text.
        var serialized = new System.Text.StringBuilder();
        using (var writer = XmlWriter.Create(serialized, new XmlWriterSettings { OmitXmlDeclaration = true, Indent = false, NewLineHandling = NewLineHandling.Entitize }))
            document.WriteTo(writer);
        return (document.Declaration?.ToString() ?? "") + serialized;
    }

    private static void Compile(XDocument document)
    {
        using var reader = document.CreateReader();
        new XslCompiledTransform().Load(reader, XsltSettings.Default, stylesheetResolver: null);
    }
    private static int Line(XObject node) => ((IXmlLineInfo)node).LineNumber;
    private static bool Matches(string value, string pattern) => value.Length <= 2048 && Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
}
