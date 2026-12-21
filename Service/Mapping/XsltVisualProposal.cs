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
            void Field(XObject node, string label, string value, bool optionalEmpty = false, string? transform = null)
            {
                var id = fields.Count.ToString(CultureInfo.InvariantCulture);
                fields.Add(new(id, label, value, Line(node), nodeIndex,
                    node is XElement element && IsEmptyLiteralOutput(element)
                    || node is XAttribute attribute && attribute.Parent?.Name.Namespace != Xsl && attribute.Value.Length == 0 && QualifiedAttributeName(attribute) is not null, transform));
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
                        "attribute" when CanonicalAttributeName(element) is not null => ["name"],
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
                        if (element.Name == Xsl + "value-of" && select is not null && ParseValueSelect(select.Value) is { } valueSelect)
                        {
                            var attributeName = element.Parent?.Name == Xsl + "attribute" ? CanonicalAttributeName(element.Parent) : null;
                            var label = attributeName is null ? "Source value path" : "Source attribute path " + element.Parent!.Parent!.Name + "/@" + attributeName;
                            Field(select, label, valueSelect.Path, transform: valueSelect.Transform);
                        }
                        else if (element.Name == Xsl + "for-each" && select is not null && Matches(select.Value, "^" + Path + "$"))
                            Field(select, "Repeat source path", select.Value);
                        else Unsupported(element, "Visual selection requires a simple namespace-aware path or a supported string transform (no other functions, predicates, variables or //).");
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
                if (element.Name == Xsl + "text" && !element.Nodes().Any() || IsEmptyLiteralOutput(element))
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
                if (request.Edits is { Count: > 0 } || request.Connection is not null || request.Transform is not null || request.RemoveAttributeId is not null) throw new ArgumentException("Unsupported stylesheets are read-only; no partial rewrite is permitted.");
                return new(fields.Count == 0 ? "Unsupported" : "PartiallySupported", diagnostics, outline, [], null);
            }
            Compile(document);
            var notices = emptyFieldsOmitted
                ? new[] { "Empty and whitespace-only text controls are unavailable because this map exceeds the 512-field visual limit with them included; other values remain editable." }
                : Array.Empty<string>();
            if (request.Edits is { Count: > 512 }) throw new ArgumentException("At most 512 visual edits are supported.");
            if ((request.Connection is not null ? 1 : 0) + (request.Transform is not null ? 1 : 0) + (request.RemoveAttributeId is not null ? 1 : 0) + (request.Edits is { Count: > 0 } ? 1 : 0) > 1)
                throw new ArgumentException("A connection, transform or attribute-removal proposal cannot be combined with other visual edits.");
            var used = new HashSet<string>(StringComparer.Ordinal);
            var changed = false;
            if (request.Connection is { } connection)
            {
                if (connection.Id is null || connection.SourcePath is null || !targets.TryGetValue(connection.Id, out var connectionTarget))
                    throw new ArgumentException("Choose an analyzed empty literal output element or attribute for the connection.");
                var target = connectionTarget switch
                {
                    XElement element when IsEmptyLiteralOutput(element) => element,
                    XAttribute attribute when attribute.Parent is not null && attribute.Parent.Name.Namespace != Xsl && attribute.Value.Length == 0 && QualifiedAttributeName(attribute) is not null => attribute.Parent,
                    _ => throw new ArgumentException("Choose an analyzed empty literal output element or attribute for the connection.")
                };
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
                if (connectionTarget is XAttribute outputAttribute)
                {
                    var name = QualifiedAttributeName(outputAttribute) ?? throw new ArgumentException("The output attribute needs an in-scope, non-reserved namespace prefix.");
                    outputAttribute.Remove();
                    target.AddFirst(new XElement(Xsl + "attribute", new XAttribute("name", name), valueOf));
                }
                else target.Add(valueOf);
                changed = true;
            }
            if (request.Transform is { } transformRequest)
            {
                var field = fields.FirstOrDefault(item => item.Id == transformRequest.Id && item.Transform is not null);
                if (field is null || !targets.TryGetValue(field.Id, out var target) || target is not XAttribute attribute)
                    throw new ArgumentException("Choose a current source value field for the string transform.");
                var select = FormatValueSelect(field.Value, transformRequest.Operation);
                if (field.Transform != transformRequest.Operation) { attribute.Value = select; changed = true; }
            }
            if (request.RemoveAttributeId is { } removalId)
            {
                var field = fields.FirstOrDefault(item => item.Id == removalId);
                if (field is null || !targets.TryGetValue(removalId, out var removalTarget) || removalTarget is not XAttribute attribute)
                    throw new ArgumentException("Choose a current output attribute for removal.");
                if (field.Label.StartsWith("Output attribute ", StringComparison.Ordinal) && attribute.Parent?.Name.Namespace != Xsl)
                    attribute.Remove();
                else if (field.Label.StartsWith("Source attribute path ", StringComparison.Ordinal) && attribute.Parent?.Name == Xsl + "value-of"
                    && attribute.Parent.Parent is { } instruction && CanonicalAttributeName(instruction) is not null)
                {
                    var value = attribute.Parent;
                    if (value.Nodes().Any() || instruction.Attributes().Any(item => !item.IsNamespaceDeclaration && item.Name != "name")
                        || value.Attributes().Any(item => !item.IsNamespaceDeclaration && item.Name != "select"))
                        throw new ArgumentException("This attribute instruction contains annotations that cannot be removed visually.");
                    instruction.Remove();
                }
                else throw new ArgumentException("Choose a current output attribute for removal.");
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
                if (target is XAttribute attribute)
                {
                    var field = fields[int.Parse(edit.Id, CultureInfo.InvariantCulture)];
                    attribute.Value = field.Transform is null ? edit.Value : FormatValueSelect(edit.Value, field.Transform);
                }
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

    private static bool IsEmptyLiteralOutput(XElement element) => element.Name.Namespace != Xsl
        && element.Nodes().All(node => node is XElement child && CanonicalAttributeName(child) is not null);

    private static string? QualifiedAttributeName(XAttribute attribute)
    {
        if (!Matches(attribute.Name.LocalName, @"\A" + Name + @"\z")) return null;
        if (attribute.Name.Namespace == XNamespace.None) return attribute.Name.LocalName == "xmlns" ? null : attribute.Name.LocalName;
        var owner = attribute.Parent;
        if (owner is null) return null;
        var prefix = owner.AncestorsAndSelf().SelectMany(element => element.Attributes())
            .Where(item => item.IsNamespaceDeclaration && item.Name.LocalName != "xmlns" && !item.Name.LocalName.StartsWith("xml", StringComparison.OrdinalIgnoreCase)
                && Matches(item.Name.LocalName, @"\A" + Name + @"\z"))
            .Select(item => item.Name.LocalName)
            .FirstOrDefault(candidate => owner.GetNamespaceOfPrefix(candidate) == attribute.Name.Namespace);
        return prefix is null ? null : prefix + ":" + attribute.Name.LocalName;
    }

    internal static XName? CanonicalAttributeName(XElement element)
    {
        var owner = element.Parent;
        var lexicalName = element.Attribute("name")?.Value;
        if (element.Name != Xsl + "attribute" || owner is null || owner.Name.Namespace == Xsl
            || lexicalName is null || !Matches(lexicalName, @"\A" + Name + @"\z")
            || element.Nodes().Count() != 1 || element.FirstNode is not XElement value || value.Name != Xsl + "value-of"
            || element.NodesBeforeSelf().Any(node => node is not XElement prior || prior.Name != Xsl + "attribute")) return null;
        var colon = lexicalName.IndexOf(':');
        var prefix = colon < 0 ? null : lexicalName[..colon];
        if (prefix is null && lexicalName == "xmlns" || prefix is not null && prefix.StartsWith("xml", StringComparison.OrdinalIgnoreCase)) return null;
        var ns = prefix is null ? XNamespace.None : element.GetNamespaceOfPrefix(prefix);
        if (ns is null || ns == Xsl || ns == XNamespace.Xml || ns == XNamespace.Xmlns) return null;
        var name = ns + (colon < 0 ? lexicalName : lexicalName[(colon + 1)..]);
        if (owner.Attribute(name) is not null) return null;
        foreach (var sibling in owner.Elements(Xsl + "attribute").Where(sibling => sibling != element))
        {
            var other = sibling.Attribute("name")?.Value;
            if (other is null || !Matches(other, @"\A" + Name + @"\z")) continue;
            var otherColon = other.IndexOf(':');
            var otherNamespace = otherColon < 0 ? XNamespace.None : sibling.GetNamespaceOfPrefix(other[..otherColon]);
            if (otherNamespace is not null && otherNamespace + (otherColon < 0 ? other : other[(otherColon + 1)..]) == name) return null;
        }
        return name;
    }

    private static (string Path, string Transform)? ParseValueSelect(string select)
    {
        if (Matches(select, @"\A" + Path + @"\z")) return (select, "none");
        foreach (var operation in new[] { "normalize-space", "upper-ascii", "lower-ascii" })
        {
            var (prefix, suffix) = ValueSelectParts(operation);
            if (!select.StartsWith(prefix, StringComparison.Ordinal) || !select.EndsWith(suffix, StringComparison.Ordinal)
                || select.Length < prefix.Length + suffix.Length) continue;
            var path = select[prefix.Length..(select.Length - suffix.Length)];
            if (Matches(path, @"\A" + Path + @"\z")) return (path, operation);
        }
        return null;
    }

    private static (string Prefix, string Suffix) ValueSelectParts(string operation) => operation switch
    {
        "normalize-space" => ("normalize-space(", ")"),
        "upper-ascii" => ("translate(", ",'abcdefghijklmnopqrstuvwxyz','ABCDEFGHIJKLMNOPQRSTUVWXYZ')"),
        "lower-ascii" => ("translate(", ",'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz')"),
        _ => throw new ArgumentException("Choose a supported string transform.")
    };

    private static string FormatValueSelect(string path, string operation)
    {
        if (!Matches(path, @"\A" + Path + @"\z")) throw new ArgumentException("A string transform requires a simple namespace-aware source path.");
        if (operation == "none") return path;
        var (prefix, suffix) = ValueSelectParts(operation);
        return prefix + path + suffix;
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
