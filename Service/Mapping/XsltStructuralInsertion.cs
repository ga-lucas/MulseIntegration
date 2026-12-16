using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Mulse.Modules.Mapping;
using Service.Models;

namespace Service.Mapping;

internal sealed record XsltInsertionParent(Guid Handle, XName Name, int NodeIndex, int Line);

internal sealed class XsltStructuralInsertion
{
    private static readonly XNamespace Xsl = "http://www.w3.org/1999/XSL/Transform";
    private readonly string _source;
    private readonly Dictionary<Guid, int> _parents;

    private XsltStructuralInsertion(string source, IReadOnlyList<XsltInsertionParent> parents, Dictionary<Guid, int> indexes)
    {
        _source = source;
        Parents = parents;
        _parents = indexes;
    }

    public IReadOnlyList<XsltInsertionParent> Parents { get; }

    public static XsltStructuralInsertion Analyze(string source, CancellationToken cancellationToken)
    {
        var analysis = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(source), cancellationToken);
        if (analysis.Classification != "FullySupported")
            throw new ArgumentException("Structural insertion requires a fully supported stylesheet: " + string.Join(" ", analysis.Diagnostics));

        var document = XDocument.Parse(source, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        var elements = document.Root!.DescendantsAndSelf().ToArray();
        var parents = new List<XsltInsertionParent>();
        var indexes = new Dictionary<Guid, int>();
        for (var index = 0; index < elements.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var element = elements[index];
            if (element.Name.Namespace == Xsl || !element.Ancestors(Xsl + "template").Any()) continue;
            var handle = Guid.NewGuid();
            parents.Add(new(handle, element.Name, index, ((IXmlLineInfo)element).LineNumber));
            indexes.Add(handle, index);
        }
        return new(source, parents.AsReadOnly(), indexes);
    }

    public string Append(string currentSource, Guid parentHandle, string qualifiedName, bool targetSchemaSupplied, CancellationToken cancellationToken)
    {
        if (targetSchemaSupplied)
            throw new ArgumentException("Supply the selected target schema explicitly for schema-assisted insertion.");
        return AppendCore(currentSource, parentHandle, qualifiedName, null, cancellationToken);
    }

    public string AppendToStaticRoot(string currentSource, Guid parentHandle, string qualifiedName, CancellationToken cancellationToken)
        => AppendCore(currentSource, parentHandle, qualifiedName, null, cancellationToken, staticRootOnly: true);

    public string AppendWithTargetSchema(string currentSource, Guid parentHandle, string qualifiedName, string targetSchema, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(targetSchema)) throw new ArgumentException("Supply the selected target schema explicitly.");
        return AppendCore(currentSource, parentHandle, qualifiedName, targetSchema, cancellationToken);
    }

    private string AppendCore(string currentSource, Guid parentHandle, string qualifiedName, string? targetSchema, CancellationToken cancellationToken, bool staticRootOnly = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(_source, currentSource, StringComparison.Ordinal))
            throw new ArgumentException("The stylesheet changed; analyze it again before inserting an element.");
        if (!_parents.TryGetValue(parentHandle, out var index))
            throw new ArgumentException("The insertion parent is stale or does not belong to this analysis.");
        if (string.IsNullOrEmpty(qualifiedName) || qualifiedName.Length > 256)
            throw new ArgumentException("Supply a qualified XML name of at most 256 characters.");

        var document = XDocument.Parse(_source, LoadOptions.PreserveWhitespace);
        var parent = document.Root!.DescendantsAndSelf().ElementAt(index);
        var parts = qualifiedName.Split(':');
        try
        {
            if (parts.Length is < 1 or > 2) throw new XmlException("Expected a single XML qualified name.");
            foreach (var part in parts) XmlConvert.VerifyNCName(part);
        }
        catch (XmlException ex)
        {
            throw new ArgumentException("Supply a valid XML qualified name.", nameof(qualifiedName), ex);
        }

        XNamespace nameSpace;
        if (parts.Length == 1)
        {
            nameSpace = parent.GetDefaultNamespace();
        }
        else
        {
            nameSpace = parent.GetNamespaceOfPrefix(parts[0]) ?? throw new ArgumentException("The element prefix is not bound in the insertion context.");
        }
        if (nameSpace == Xsl || nameSpace == XNamespace.Xml || nameSpace == XNamespace.Xmlns)
            throw new ArgumentException("The selected namespace cannot be used for a literal output element.");

        var childName = nameSpace + parts[^1];
        if (targetSchema is not null || staticRootOnly) ValidateStaticRoot(parent);
        if (targetSchema is not null) ValidateTargetSequence(parent, childName, targetSchema, cancellationToken);
        parent.Add(new XElement(childName));
        var proposed = XsltVisualProposal.Serialize(document);
        var checkedProposal = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(proposed), cancellationToken);
        if (checkedProposal.Classification != "FullySupported")
            throw new ArgumentException("The insertion leaves the supported subset: " + string.Join(" ", checkedProposal.Diagnostics));
        return proposed;
    }

    private static void ValidateStaticRoot(XElement parent)
    {
        if (parent.Parent?.Name != Xsl + "template" || (string?)parent.Parent.Attribute("match") != "/" || parent.Parent.Elements().Count() != 1)
            throw new ArgumentException("Insertion requires one static literal root directly in the document-root template.");
        var outputs = parent.Document!.Root!.Elements(Xsl + "output").ToArray();
        var method = outputs.Length == 1 ? (string?)outputs[0].Attribute("method") : null;
        if (outputs.Length > 1 || method is not null && method != "xml"
            || method is null && parent.Name.Namespace == XNamespace.None && parent.Name.LocalName.Equals("html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Insertion requires an unambiguous XML output method, not text or HTML.");
        static bool PreservesWhitespace(XElement element) => element.AncestorsAndSelf()
            .Select(ancestor => (string?)ancestor.Attribute(XNamespace.Xml + "space")).FirstOrDefault(value => value is not null) == "preserve";
        if (parent.Parent.Nodes().Any(node => node is XCData || node is XText text && (PreservesWhitespace(parent.Parent) || !string.IsNullOrWhiteSpace(text.Value))))
            throw new ArgumentException("Insertion requires a static output root without surrounding text.");
        if (parent.Nodes().Any(node => node is XCData || node is XText text && (PreservesWhitespace(parent) || !string.IsNullOrWhiteSpace(text.Value))
            || node is XElement element && element.Name.Namespace == Xsl))
            throw new ArgumentException("Insertion requires static element children without text or XSLT control instructions.");
    }

    private static void ValidateTargetSequence(XElement parent, XName childName, string schemaText, CancellationToken cancellationToken)
    {
        XNamespace xs = XmlSchema.Namespace;
        var schemaDocument = XmlMappingSchemas.ReadXml(schemaText);
        if (schemaDocument.Descendants().Any(element => element.Name == xs + "import" || element.Name == xs + "include" || element.Name == xs + "redefine" || element.Name == xs + "override"))
            throw new ArgumentException("Schema-assisted insertion requires a self-contained schema without imports or includes.");
        var schemas = XmlMappingSchemas.Compile([schemaText], cancellationToken);
        var substitutionHeads = schemas.GlobalElements.Values.Cast<XmlSchemaElement>()
            .Select(element => element.SubstitutionGroup).Where(name => !name.IsEmpty).ToHashSet();
        var root = schemas.GlobalElements[new XmlQualifiedName(parent.Name.LocalName, parent.Name.NamespaceName)] as XmlSchemaElement;
        if (root is null || root.IsAbstract || !root.SubstitutionGroup.IsEmpty || substitutionHeads.Contains(root.QualifiedName)
            || root.ElementSchemaType is not XmlSchemaComplexType complex || complex.IsMixed || complex.ContentModel is not null
            || complex.ContentTypeParticle is not XmlSchemaSequence sequence || sequence.MinOccurs != 1 || sequence.MaxOccurs != 1)
            throw new ArgumentException("The target root must have an unambiguous non-repeating simple sequence without substitutions.");
        if (sequence.Items.Count > 512) throw new ArgumentException("Schema-assisted insertion supports at most 512 sequence declarations.");
        var declarations = new List<XmlSchemaElement>();
        var names = new HashSet<XmlQualifiedName>();
        foreach (XmlSchemaObject item in sequence.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not XmlSchemaElement element || element.MinOccurs > 1 || element.MaxOccurs != 1 || element.IsAbstract
                || !element.RefName.IsEmpty || !element.SubstitutionGroup.IsEmpty || substitutionHeads.Contains(element.QualifiedName))
                throw new ArgumentException("The target sequence must contain only unique, non-repeating direct element declarations without substitutions.");
            if (!names.Add(element.QualifiedName))
                throw new ArgumentException("The target sequence contains ambiguous duplicate declarations.");
            declarations.Add(element);
        }
        var children = parent.Elements().Select(element => element.Name).Append(childName).ToArray();
        var position = 0;
        foreach (var declaration in declarations)
        {
            var name = XName.Get(declaration.QualifiedName.Name, declaration.QualifiedName.Namespace);
            if (position < children.Length && children[position] == name) position++;
            else if (declaration.MinOccurs > 0) throw new ArgumentException("The resulting target sequence is missing a required element or is out of order.");
        }
        if (position != children.Length)
            throw new ArgumentException("The selected element is not allowed at the end of the target sequence or exceeds its cardinality.");
    }
}
