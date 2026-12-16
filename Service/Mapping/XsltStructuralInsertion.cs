using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Mulse.Modules.Mapping;
using Service.Models;

namespace Service.Mapping;

internal sealed record XsltInsertionParent(Guid Handle, XName Name, int NodeIndex, int Line, string Path, int ParentNodeIndex, int SiblingIndex);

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

    public IReadOnlyList<XsltInsertionParent> MatchingConnectionTargets(string sourceSchema, string sourcePath,
        string targetSchema, string targetPath, CancellationToken cancellationToken)
    {
        var sourceField = ResolveStringSchemaField(sourceSchema, sourcePath, cancellationToken);
        var targetField = ResolveStringSchemaField(targetSchema, targetPath, cancellationToken);
        if (!sourceField.Scalar || sourceField.Repeating || sourceField.UnsupportedReason is not null
            || !targetField.Scalar || targetField.Repeating || targetField.UnsupportedReason is not null)
            throw new ArgumentException("Connections require unique, non-repeating, supported simple string fields at both schema ends.");
        var names = ResolveSchemaPath(targetSchema, targetPath, cancellationToken);
        var document = XDocument.Parse(_source, LoadOptions.PreserveWhitespace);
        var elements = document.Root!.DescendantsAndSelf().ToArray();
        var matches = new List<XsltInsertionParent>();
        foreach (var parent in Parents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = elements[parent.NodeIndex];
            var root = FindStaticOutputRoot(target);
            if (root is not null && GetOutputElementPath(target, root).SequenceEqual(names)) matches.Add(parent);
        }
        return matches;
    }

    public static XsltStructuralInsertion Analyze(string source, CancellationToken cancellationToken, bool staticRootOnly = false, bool staticRootRemovalOnly = false, bool staticRootConnectOnly = false, bool staticRootReorderOnly = false)
    {
        var analysis = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(source), cancellationToken);
        if (analysis.Classification != "FullySupported")
            throw new ArgumentException("Structural insertion requires a fully supported stylesheet: " + string.Join(" ", analysis.Diagnostics));

        var document = XDocument.Parse(source, LoadOptions.PreserveWhitespace | LoadOptions.SetLineInfo);
        var elements = document.Root!.DescendantsAndSelf().ToArray();
        var nodeIndexes = elements.Select((element, index) => (Element: element, Index: index))
            .ToDictionary(item => item.Element, item => item.Index);
        var siblingIndexes = new Dictionary<XElement, int>();
        foreach (var container in elements)
        {
            var siblingIndex = 0;
            foreach (var child in container.Elements()) siblingIndexes.Add(child, siblingIndex++);
        }
        var parents = new List<XsltInsertionParent>();
        var indexes = new Dictionary<Guid, int>();
        for (var index = 0; index < elements.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var element = elements[index];
            if (element.Name.Namespace == Xsl || !element.Ancestors(Xsl + "template").Any()) continue;
            if (staticRootOnly)
            {
                try { ValidateStaticOutputContainer(element); }
                catch (ArgumentException) { continue; }
            }
            if (staticRootRemovalOnly)
            {
                try
                {
                    if (element.Parent is not XElement outputContainer) continue;
                    ValidateStaticOutputContainer(outputContainer);
                    if (element.DescendantNodes().Any(node => node is XComment or XProcessingInstruction)) continue;
                }
                catch (ArgumentException) { continue; }
            }
            if (staticRootConnectOnly)
            {
                try
                {
                    var outputRoot = element.Ancestors().FirstOrDefault(candidate => candidate.Parent?.Name == Xsl + "template"
                        && (string?)candidate.Parent.Attribute("match") == "/");
                    if (outputRoot is null || ReferenceEquals(outputRoot, element)) continue;
                    ValidateStaticRoot(outputRoot);
                    if (!IsStaticSchemaPath(outputRoot, element) || !IsConnectableTarget(element)) continue;
                }
                catch (ArgumentException) { continue; }
            }
            if (staticRootReorderOnly)
            {
                try
                {
                    if (element.Parent is not XElement outputContainer) continue;
                    ValidateStaticOutputContainer(outputContainer);
                }
                catch (ArgumentException) { continue; }
            }
            var handle = Guid.NewGuid();
            var path = GetDisplayPath(element);
            var parentIndex = element.Parent is XElement elementParent ? nodeIndexes[elementParent] : -1;
            var siblingIndex = siblingIndexes.GetValueOrDefault(element, -1);
            parents.Add(new(handle, element.Name, index, ((IXmlLineInfo)element).LineNumber, path, parentIndex, siblingIndex));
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

    public string AppendToStaticOutputPath(string currentSource, Guid parentHandle, string qualifiedName, CancellationToken cancellationToken)
        => AppendCore(currentSource, parentHandle, qualifiedName, null, cancellationToken, staticRootOnly: true);

    public string ConnectStaticRootField(string currentSource, Guid targetHandle, string sourceSchema, string sourcePath,
        string targetSchema, string targetPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(_source, currentSource, StringComparison.Ordinal))
            throw new ArgumentException("The stylesheet changed; analyze it again before connecting a field.");
        if (!_parents.TryGetValue(targetHandle, out var index))
            throw new ArgumentException("The target field is stale or does not belong to this analysis.");
        var document = XDocument.Parse(_source, LoadOptions.PreserveWhitespace);
        var target = document.Root!.DescendantsAndSelf().ElementAt(index);
        var outputRoot = target.Ancestors().FirstOrDefault(candidate => candidate.Parent?.Name == Xsl + "template"
            && (string?)candidate.Parent.Attribute("match") == "/");
        if (outputRoot is null || ReferenceEquals(outputRoot, target))
            throw new ArgumentException("A connection requires an exact target leaf beneath the static output root.");
        ValidateStaticRoot(outputRoot);
        if (!IsStaticSchemaPath(outputRoot, target) || !IsConnectableTarget(target))
            throw new ArgumentException("The selected target must be an empty or single-value-expression leaf on a static literal output path.");
        var sourceField = ResolveStringSchemaField(sourceSchema, sourcePath, cancellationToken);
        var targetField = ResolveStringSchemaField(targetSchema, targetPath, cancellationToken);
        var sourcePathNames = ResolveSchemaPath(sourceSchema, sourcePath, cancellationToken);
        var targetPathNames = ResolveSchemaPath(targetSchema, targetPath, cancellationToken);
        var outputPathNames = target.AncestorsAndSelf().TakeWhile(element => !ReferenceEquals(element, outputRoot))
            .Reverse().Select(element => element.Name).Prepend(outputRoot.Name).ToArray();
        if (!targetPathNames.SequenceEqual(outputPathNames))
            throw new ArgumentException("The selected target XSD path must identify this exact output leaf.");
        if (!sourceField.Scalar || sourceField.Repeating || sourceField.UnsupportedReason is not null
            || !targetField.Scalar || targetField.Repeating || targetField.UnsupportedReason is not null)
            throw new ArgumentException("Connections require unique, non-repeating, supported simple string fields at both schema ends.");
        var outputParent = target.Parent!;
        var targetParentPath = targetPathNames.Take(targetPathNames.Count - 1).ToArray();
        ValidateTargetSequence(outputParent, targetParentPath, outputParent.Elements().Select(element => element.Name).ToArray(), targetSchema, cancellationToken, allowIncompleteTail: true);
        var valueOf = target.Element(Xsl + "value-of");
        if (valueOf is null)
        {
            valueOf = new XElement(Xsl + "value-of");
            target.Add(valueOf);
        }
        valueOf.SetAttributeValue("select", BuildXPath(sourcePathNames, valueOf));
        var proposed = XsltVisualProposal.Serialize(document);
        var checkedProposal = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(proposed), cancellationToken);
        if (checkedProposal.Classification != "FullySupported")
            throw new ArgumentException("The connection leaves the supported subset: " + string.Join(" ", checkedProposal.Diagnostics));
        return proposed;
    }

    public string ReorderStaticRootSiblings(string currentSource, Guid elementHandle, Guid adjacentHandle, string? targetSchema,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(_source, currentSource, StringComparison.Ordinal))
            throw new ArgumentException("The stylesheet changed; analyze it again before reordering elements.");
        if (!_parents.TryGetValue(elementHandle, out var elementIndex) || !_parents.TryGetValue(adjacentHandle, out var adjacentIndex)
            || elementHandle == adjacentHandle)
            throw new ArgumentException("Both reorder targets must be distinct elements from this analysis.");
        var document = XDocument.Parse(_source, LoadOptions.PreserveWhitespace);
        var elements = document.Root!.DescendantsAndSelf().ToArray();
        var element = elements[elementIndex];
        var adjacent = elements[adjacentIndex];
        if (element.Parent is not XElement outputContainer || !ReferenceEquals(adjacent.Parent, outputContainer))
            throw new ArgumentException("Reordering requires siblings under the same static output container.");
        ValidateStaticOutputContainer(outputContainer);
        var siblingElements = outputContainer.Elements().ToArray();
        var elementPosition = Array.IndexOf(siblingElements, element);
        var adjacentPosition = Array.IndexOf(siblingElements, adjacent);
        if (Math.Abs(elementPosition - adjacentPosition) != 1)
            throw new ArgumentException("Only one-step moves between adjacent output elements are supported.");
        var earlier = elementPosition < adjacentPosition ? element : adjacent;
        var later = elementPosition < adjacentPosition ? adjacent : element;
        var between = earlier.NodesAfterSelf().TakeWhile(node => !ReferenceEquals(node, later)).ToArray();
        if (between.Any(node => node is not XText text || node is XCData || !string.IsNullOrWhiteSpace(text.Value)))
            throw new ArgumentException("Reordering cannot cross comments, processing instructions, instructions, CDATA or significant text.");
        var after = later.NextNode;
        earlier.Remove();
        later.Remove();
        var firstGap = between.FirstOrDefault();
        if (firstGap is not null) firstGap.AddBeforeSelf(later);
        else if (after is not null) after.AddBeforeSelf(later);
        else outputContainer.Add(later);
        if (after is not null) after.AddBeforeSelf(earlier);
        else outputContainer.Add(earlier);
        if (targetSchema is not null)
        {
            var outputRoot = FindStaticOutputRoot(outputContainer)!;
            var parentPath = GetOutputElementPath(outputContainer, outputRoot);
            ValidateTargetSequence(outputContainer, parentPath, outputContainer.Elements().Select(child => child.Name).ToArray(), targetSchema, cancellationToken);
        }
        var proposed = XsltVisualProposal.Serialize(document);
        var checkedProposal = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(proposed), cancellationToken);
        if (checkedProposal.Classification != "FullySupported")
            throw new ArgumentException("The reorder leaves the supported subset: " + string.Join(" ", checkedProposal.Diagnostics));
        return proposed;
    }

    public string RemoveStaticRootChild(string currentSource, Guid elementHandle, string? targetSchema, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.Equals(_source, currentSource, StringComparison.Ordinal))
            throw new ArgumentException("The stylesheet changed; analyze it again before removing an element.");
        if (!_parents.TryGetValue(elementHandle, out var index))
            throw new ArgumentException("The removal target is stale or does not belong to this analysis.");
        var document = XDocument.Parse(_source, LoadOptions.PreserveWhitespace);
        var element = document.Root!.DescendantsAndSelf().ElementAt(index);
        if (element.Parent is not XElement outputContainer) throw new ArgumentException("Removal requires an exact literal child of a static output container.");
        ValidateStaticOutputContainer(outputContainer);
        if (element.DescendantNodes().Any(node => node is XComment or XProcessingInstruction))
            throw new ArgumentException("Removal cannot discard comments or processing instructions inside the selected output subtree.");
        if (targetSchema is not null)
        {
            var outputRoot = FindStaticOutputRoot(outputContainer)!;
            var parentPath = GetOutputElementPath(outputContainer, outputRoot);
            ValidateTargetSequence(outputContainer, parentPath,
                outputContainer.Elements().Where(child => !ReferenceEquals(child, element)).Select(child => child.Name).ToArray(), targetSchema, cancellationToken);
        }
        element.Remove();
        var proposed = XsltVisualProposal.Serialize(document);
        var checkedProposal = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(proposed), cancellationToken);
        if (checkedProposal.Classification != "FullySupported")
            throw new ArgumentException("The removal leaves the supported subset: " + string.Join(" ", checkedProposal.Diagnostics));
        return proposed;
    }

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
        XElement? outputRoot = null;
        if (targetSchema is not null || staticRootOnly)
        {
            ValidateStaticOutputContainer(parent);
            outputRoot = FindStaticOutputRoot(parent);
        }
        if (targetSchema is not null)
        {
            var parentPath = GetOutputElementPath(parent, outputRoot!);
            var children = parent.Elements().Select(element => element.Name).Append(childName).ToArray();
            ValidateTargetSequence(parent, parentPath, children, targetSchema, cancellationToken, allowIncompleteTail: true);
        }
        parent.Add(new XElement(childName));
        var proposed = XsltVisualProposal.Serialize(document);
        var checkedProposal = XsltVisualProposal.Analyze(new XsltVisualProposalRequest(proposed), cancellationToken);
        if (checkedProposal.Classification != "FullySupported")
            throw new ArgumentException("The insertion leaves the supported subset: " + string.Join(" ", checkedProposal.Diagnostics));
        return proposed;
    }

    private static bool IsConnectableTarget(XElement element)
    {
        if (element.Name.Namespace == Xsl) return false;
        var nodes = element.Nodes().ToArray();
        return nodes.Length == 0 || nodes.Length == 1 && nodes[0] is XElement valueOf
            && valueOf.Name == Xsl + "value-of" && valueOf.Attributes().Count(attribute => !attribute.IsNamespaceDeclaration) == 1
            && valueOf.Attribute("select") is not null;
    }

    private static bool IsStaticSchemaPath(XElement outputRoot, XElement target)
    {
        if (!target.Ancestors().Any(element => ReferenceEquals(element, outputRoot))) return false;
        var containers = target.Ancestors().TakeWhile(element => !ReferenceEquals(element, outputRoot)).Reverse().Prepend(outputRoot);
        foreach (var container in containers)
        {
            if (container.Nodes().Any(node => node is XCData || node is XText text && !string.IsNullOrWhiteSpace(text.Value)
                || node is XElement child && child.Name.Namespace == Xsl)) return false;
        }
        return true;
    }

    private static IReadOnlyList<XName> ResolveSchemaPath(string schemaText, string path, CancellationToken cancellationToken)
    {
        if (path.Length > 2048 || !path.StartsWith('/', StringComparison.Ordinal))
            throw new ArgumentException("Select a bounded absolute element path from the inspected schema.");
        var schemaDocument = XmlMappingSchemas.ReadXml(schemaText);
        XNamespace xs = XmlSchema.Namespace;
        if (schemaDocument.Descendants().Any(element => element.Name == xs + "import" || element.Name == xs + "include"
            || element.Name == xs + "redefine" || element.Name == xs + "override"))
            throw new ArgumentException("Schema-assisted connections require self-contained schemas without imports or includes.");
        var tree = XmlSchemaInspector.Analyze([schemaText], cancellationToken);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is < 2 or > 32) throw new ArgumentException("Schema-assisted paths require a root and at most 31 child elements.");
        var names = new List<XName>(segments.Length);
        foreach (var segment in segments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (segment.Contains('@') || segment.Contains('[') || segment.Contains(']'))
                throw new ArgumentException("Schema-assisted connections support element paths only, without attributes or predicates.");
            var parts = segment.Split(':');
            if (parts.Length is < 1 or > 2) throw new ArgumentException("The selected schema path is not a simple element path.");
            var ns = parts.Length == 1 ? string.Empty : tree.Namespaces.GetValueOrDefault(parts[0])
                ?? throw new ArgumentException("The selected schema path contains an unknown namespace prefix.");
            try { XmlConvert.VerifyNCName(parts[^1]); }
            catch (XmlException exception) { throw new ArgumentException("The selected schema path contains an invalid XML name.", exception); }
            names.Add(XName.Get(parts[^1], ns));
        }
        if (!tree.Roots.Any(root => root.Path == "/" + segments[0]))
            throw new ArgumentException("The selected path does not begin at a unique global root in the supplied schema.");
        var matches = tree.Roots.SelectMany(root => root.Fields).Count(field => field.Path == path);
        if (matches != 1) throw new ArgumentException("The selected schema path is ambiguous or unavailable.");
        return names;
    }

    private static XmlSchemaField ResolveStringSchemaField(string schemaText, string path, CancellationToken cancellationToken)
    {
        var names = ResolveSchemaPath(schemaText, path, cancellationToken);
        var tree = XmlSchemaInspector.Analyze([schemaText], cancellationToken);
        var matches = tree.Roots.SelectMany(root => root.Fields).Where(field => field.Path == path).ToArray();
        var field = matches.Length == 1 ? matches[0] : throw new ArgumentException("The selected schema path is ambiguous or unavailable.");
        var schema = XmlMappingSchemas.Compile([schemaText], cancellationToken);
        var current = schema.GlobalElements[new XmlQualifiedName(names[0].LocalName, names[0].NamespaceName)] as XmlSchemaElement
            ?? throw new ArgumentException("The selected schema root is unavailable.");
        for (var index = 1; index < names.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (current.MaxOccurs != 1 || current.ElementSchemaType is not XmlSchemaComplexType complex
                || complex.ContentTypeParticle is not XmlSchemaSequence sequence || sequence.MaxOccurs != 1 || sequence.Items.Count > 512
                || sequence.Items.Cast<XmlSchemaObject>().Any(item => item is not XmlSchemaElement))
                throw new ArgumentException("Schema-assisted paths require bounded, non-repeating element sequences without choices or wildcards.");
            var declarations = sequence.Items.OfType<XmlSchemaElement>()
                .Where(item => item.QualifiedName == new XmlQualifiedName(names[index].LocalName, names[index].NamespaceName)).ToArray();
            if (declarations.Length != 1)
                throw new ArgumentException("Schema-assisted paths require one unambiguous direct element declaration at each step.");
            current = declarations[0];
        }
        ValidateStringElement(current);
        return field;
    }

    private static void ValidateStringElement(XmlSchemaElement element)
    {
        if (element.MaxOccurs != 1 || element.IsAbstract || element.IsNillable || !element.SubstitutionGroup.IsEmpty
            || element.ElementSchemaType?.Datatype?.TypeCode != XmlTypeCode.String)
            throw new ArgumentException("Schema-assisted connections support only non-repeating, non-nillable simple xs:string elements without substitutions.");
    }

    private static string BuildXPath(IReadOnlyList<XName> names, XElement context)
    {
        var segments = new List<string>(names.Count);
        foreach (var name in names)
        {
            if (name.NamespaceName.Length == 0) segments.Add(name.LocalName);
            else
            {
                var prefix = context.AncestorsAndSelf().SelectMany(element => element.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
                    .Select(attribute => (Prefix: attribute.Name.Namespace == XNamespace.Xmlns ? attribute.Name.LocalName : "", Namespace: attribute.Value))
                    .GroupBy(binding => binding.Prefix, StringComparer.Ordinal).Select(group => group.First())
                    .FirstOrDefault(binding => binding.Prefix.Length > 0 && binding.Namespace == name.NamespaceName).Prefix;
                if (string.IsNullOrEmpty(prefix) || context.GetNamespaceOfPrefix(prefix) != name.Namespace)
                {
                    var index = 1;
                    do { prefix = "src" + index++; } while (context.GetNamespaceOfPrefix(prefix) is not null);
                    context.SetAttributeValue(XNamespace.Xmlns + prefix, name.NamespaceName);
                }
                segments.Add(prefix + ":" + name.LocalName);
            }
        }
        return "/" + string.Join("/", segments);
    }

    private static XElement? FindStaticOutputRoot(XElement element)
        => element.AncestorsAndSelf().FirstOrDefault(candidate => candidate.Parent?.Name == Xsl + "template"
            && (string?)candidate.Parent.Attribute("match") == "/");

    private static void ValidateStaticOutputContainer(XElement parent)
    {
        var outputRoot = FindStaticOutputRoot(parent);
        if (outputRoot is null || !parent.AncestorsAndSelf().Any(candidate => ReferenceEquals(candidate, outputRoot)))
            throw new ArgumentException("Insertion requires a static literal output container beneath one document-root template.");
        ValidateStaticRoot(outputRoot);
        var containers = parent.AncestorsAndSelf().TakeWhile(candidate => !ReferenceEquals(candidate, outputRoot));
        foreach (var container in containers)
        {
            if (container.Nodes().Any(node => node is XCData || node is XText text
                && (PreservesWhitespace(container) || !string.IsNullOrWhiteSpace(text.Value))
                || node is XElement element && element.Name.Namespace == Xsl))
                throw new ArgumentException("Insertion requires a static output path without text or XSLT control instructions.");
        }
    }

    private static XName[] GetOutputElementPath(XElement element, XElement outputRoot)
        => element.AncestorsAndSelf().TakeWhile(candidate => !ReferenceEquals(candidate, outputRoot))
            .Reverse().Select(candidate => candidate.Name).Prepend(outputRoot.Name).ToArray();

    private static string GetDisplayPath(XElement element)
    {
        var segments = element.AncestorsAndSelf().TakeWhile(candidate => candidate.Name.Namespace != Xsl).Reverse().Select(candidate =>
        {
            var siblings = candidate.Parent?.Elements(candidate.Name).ToArray();
            return siblings is { Length: > 1 } ? $"{candidate.Name}[{Array.IndexOf(siblings, candidate) + 1}]" : candidate.Name.ToString();
        });
        return "/" + string.Join("/", segments);
    }

    private static bool PreservesWhitespace(XElement element) => element.AncestorsAndSelf()
        .Select(ancestor => (string?)ancestor.Attribute(XNamespace.Xml + "space")).FirstOrDefault(value => value is not null) == "preserve";

    private static void ValidateStaticRoot(XElement parent)
    {
        if (parent.Parent?.Name != Xsl + "template" || (string?)parent.Parent.Attribute("match") != "/" || parent.Parent.Elements().Count() != 1)
            throw new ArgumentException("Insertion requires one static literal root directly in the document-root template.");
        var outputs = parent.Document!.Root!.Elements(Xsl + "output").ToArray();
        var method = outputs.Length == 1 ? (string?)outputs[0].Attribute("method") : null;
        if (outputs.Length > 1 || method is not null && method != "xml"
            || method is null && parent.Name.Namespace == XNamespace.None && parent.Name.LocalName.Equals("html", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Insertion requires an unambiguous XML output method, not text or HTML.");
        if (parent.Parent.Nodes().Any(node => node is XCData || node is XText text && (PreservesWhitespace(parent.Parent) || !string.IsNullOrWhiteSpace(text.Value))))
            throw new ArgumentException("Insertion requires a static output root without surrounding text.");
        if (parent.Nodes().Any(node => node is XCData || node is XText text && (PreservesWhitespace(parent) || !string.IsNullOrWhiteSpace(text.Value))
            || node is XElement element && element.Name.Namespace == Xsl))
            throw new ArgumentException("Insertion requires static element children without text or XSLT control instructions.");
    }

    private static void ValidateTargetSequence(XElement parent, XName childName, string schemaText, CancellationToken cancellationToken)
        => ValidateTargetSequence(parent, parent.Elements().Select(element => element.Name).Append(childName).ToArray(), schemaText, cancellationToken);

    private static void ValidateTargetSequence(XElement parent, XName[] children, string schemaText, CancellationToken cancellationToken)
        => ValidateTargetSequence(parent, [parent.Name], children, schemaText, cancellationToken);

    private static void ValidateTargetSequence(XElement parent, IReadOnlyList<XName> parentPath, XName[] children,
        string schemaText, CancellationToken cancellationToken, bool allowIncompleteTail = false)
    {
        XNamespace xs = XmlSchema.Namespace;
        var schemaDocument = XmlMappingSchemas.ReadXml(schemaText);
        if (schemaDocument.Descendants().Any(element => element.Name == xs + "import" || element.Name == xs + "include" || element.Name == xs + "redefine" || element.Name == xs + "override"))
            throw new ArgumentException("Schema-assisted insertion requires a self-contained schema without imports or includes.");
        var schemas = XmlMappingSchemas.Compile([schemaText], cancellationToken);
        var substitutionHeads = schemas.GlobalElements.Values.Cast<XmlSchemaElement>()
            .Select(element => element.SubstitutionGroup).Where(name => !name.IsEmpty).ToHashSet();
        var current = schemas.GlobalElements[new XmlQualifiedName(parentPath[0].LocalName, parentPath[0].NamespaceName)] as XmlSchemaElement;
        for (var index = 1; index < parentPath.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sequence = GetSimpleSequence(current, substitutionHeads);
            var matches = sequence.Items.OfType<XmlSchemaElement>()
                .Where(element => element.QualifiedName == new XmlQualifiedName(parentPath[index].LocalName, parentPath[index].NamespaceName)).ToArray();
            if (matches.Length != 1) throw new ArgumentException("The selected target path is ambiguous or unavailable in the target schema.");
            current = matches[0];
        }
        var targetSequence = GetSimpleSequence(current, substitutionHeads);
        if (targetSequence.Items.Count > 512) throw new ArgumentException("Schema-assisted insertion supports at most 512 sequence declarations.");
        var declarations = new List<XmlSchemaElement>();
        var names = new HashSet<XmlQualifiedName>();
        foreach (XmlSchemaObject item in targetSequence.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (item is not XmlSchemaElement element || element.MinOccurs > 1 || element.MaxOccurs != 1 || element.IsAbstract
                || !element.RefName.IsEmpty || !element.SubstitutionGroup.IsEmpty || substitutionHeads.Contains(element.QualifiedName))
                throw new ArgumentException("The target sequence must contain only unique, non-repeating direct element declarations without substitutions.");
            if (!names.Add(element.QualifiedName))
                throw new ArgumentException("The target sequence contains ambiguous duplicate declarations.");
            declarations.Add(element);
        }
        var position = 0;
        foreach (var declaration in declarations)
        {
            var name = XName.Get(declaration.QualifiedName.Name, declaration.QualifiedName.Namespace);
            if (position < children.Length && children[position] == name) position++;
            else if (declaration.MinOccurs > 0 && (!allowIncompleteTail || position < children.Length))
                throw new ArgumentException("The resulting target sequence is missing a required element or is out of order.");
        }
        if (position != children.Length)
            throw new ArgumentException("The resulting child sequence is not allowed by the target schema.");
    }

    private static XmlSchemaSequence GetSimpleSequence(XmlSchemaElement? element, HashSet<XmlQualifiedName> substitutionHeads)
    {
        if (element is null || element.IsAbstract || !element.SubstitutionGroup.IsEmpty || substitutionHeads.Contains(element.QualifiedName)
            || element.MaxOccurs != 1 || element.ElementSchemaType is not XmlSchemaComplexType complex || complex.IsMixed
            || complex.ContentModel is not null || complex.ContentTypeParticle is not XmlSchemaSequence sequence
            || sequence.MinOccurs != 1 || sequence.MaxOccurs != 1)
            throw new ArgumentException("The target path must use unambiguous non-repeating elements with simple sequences and no substitutions.");
        return sequence;
    }
}
