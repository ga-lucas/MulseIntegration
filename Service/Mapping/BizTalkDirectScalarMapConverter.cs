using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

// This is an intentionally narrow fast path, not a permissive parser. Anything outside the proven
// subset returns to the existing native importer and its legacy validation, without emitting a map.
internal static class BizTalkDirectScalarMapConverter
{
    private static readonly Regex SimpleName = new(@"^[A-Za-z_][A-Za-z0-9_.-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SimpleNamespace = new(@"^(?:urn:[A-Za-z0-9_.-]{1,100}|https?://[A-Za-z0-9._~%:/-]{1,90})$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool TryConvert(string mapXml, IReadOnlyList<string> sourceSchemas, IReadOnlyList<string> targetSchemas,
        CancellationToken cancellationToken, out BizTalkSharedMapConversion? result)
    {
        result = null;
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var document = XmlMappingSchemas.ReadXml(mapXml);
            var root = document.Root!;
            if (!Element(root, "mapsource", "Name", "Version", "BizTalkServerMapperTool_Version", "XRange", "YRange")
                || root.Attribute("Version") is { Value: not ("1" or "2") } || root.Elements().Count() is < 3 or > 4) return false;
            var children = root.Elements().ToArray();
            if (children[0].Name != "SrcTree" || children[1].Name != "TrgTree" || children[2].Name != "Pages") return false;
            var constants = Array.Empty<XElement>();
            if (children.Length == 4)
            {
                var treeValues = children[3];
                if (!Element(treeValues, "TreeValues") || treeValues.Attributes().Any() || treeValues.Elements().Count() != 1) return false;
                var values = treeValues.Elements().Single();
                if (!Element(values, "ConstantValues") || values.Attributes().Any()) return false;
                constants = values.Elements().ToArray();
                if (constants.Length is < 1 or > 8 || constants.Any(value => !Element(value, "Value", "Query", "value")
                    || value.HasElements || value.Attributes().Count() != 2 || value.Attribute("Query") is null || value.Attribute("value") is null)) return false;
            }
            var source = children[0];
            var target = children[1];
            var pages = children[2];
            if (!Element(source, "SrcTree", "RootNode_Name") || !Element(target, "TrgTree", "RootNode_Name")
                || !SimpleReference(source) || !SimpleReference(target) || !Element(pages, "Pages") || pages.Attributes().Any()
                || pages.Elements().Count() != 1) return false;
            var sourceName = (string?)source.Attribute("RootNode_Name");
            var targetName = (string?)target.Attribute("RootNode_Name");
            if (sourceName is null || targetName is null || !SimpleName.IsMatch(sourceName) || !SimpleName.IsMatch(targetName)) return false;
            var page = pages.Elements().Single();
            if (!Element(page, "Page", "Name") || page.Elements().Count() != 1) return false;
            var links = page.Elements().Single();
            if (!Element(links, "Links") || links.Attributes().Any()) return false;
            var linkElements = links.Elements().ToArray();
            if (linkElements.Length + constants.Length is < 1 or > 8 || linkElements.Any(link => !Element(link, "Link", "LinkID", "LinkFrom", "LinkTo", "Label")
                || link.HasElements || link.Attribute("LinkID") is null || link.Attribute("LinkFrom") is null || link.Attribute("LinkTo") is null)) return false;
            var ids = linkElements.Select(link => (string?)link.Attribute("LinkID")).ToArray();
            if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) return false;

            var sourceTree = XmlSchemaInspector.Analyze(sourceSchemas, cancellationToken);
            var targetTree = XmlSchemaInspector.Analyze(targetSchemas, cancellationToken);
            var sourceRoots = sourceTree.Roots.Where(item => item.Fields[0].LocalPath == "/" + sourceName).ToArray();
            var targetRoots = targetTree.Roots.Where(item => item.Fields[0].LocalPath == "/" + targetName).ToArray();
            if (sourceRoots.Length != 1 || targetRoots.Length != 1) return false;
            var sourceRoot = sourceRoots[0];
            var targetRoot = targetRoots[0];
            if (sourceTree.Namespaces.Count + targetTree.Namespaces.Count > 32
                || sourceTree.Namespaces.Values.Concat(targetTree.Namespaces.Values).Any(ReservedNamespace)) return false;
            if (!SimpleTree(sourceRoot, sourceTree.Namespaces) || !SimpleTree(targetRoot, targetTree.Namespaces))
                return TryConvertRepeats(sourceRoot, targetRoot, sourceTree.Namespaces, targetTree.Namespaces,
                    sourceSchemas, targetSchemas, linkElements, constants, 1, cancellationToken, out result)
                    || TryConvertRepeats(sourceRoot, targetRoot, sourceTree.Namespaces, targetTree.Namespaces,
                        sourceSchemas, targetSchemas, linkElements, constants, 2, cancellationToken, out result)
                    || TryConvertRepeats(sourceRoot, targetRoot, sourceTree.Namespaces, targetTree.Namespaces,
                        sourceSchemas, targetSchemas, linkElements, constants, 3, cancellationToken, out result);
            if (targetRoot.Fields.Count - 1 != linkElements.Length + constants.Length) return false;
            // Legacy shared conversion uses one JSON name for an element and attribute with the same expanded name.
            if (targetRoot.Fields.Skip(1).Select(field => Expanded(field, targetTree.Namespaces)).Distinct(StringComparer.Ordinal).Count() != targetRoot.Fields.Count - 1) return false;

            var assignments = new Dictionary<string, (XmlSchemaField? Source, string? Constant)>(StringComparer.Ordinal);
            var optionalToRequired = new List<string>();
            foreach (var link in linkElements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var from = sourceRoot.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkFrom")).ToArray();
                var to = targetRoot.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkTo")).ToArray();
                if (from.Length != 1 || to.Length != 1 || !assignments.TryAdd(to[0].Path, (from[0], null))) return false;
                if (!from[0].Required && to[0].Required) optionalToRequired.Add($"{from[0].Path} -> {to[0].Path}");
            }
            foreach (var constant in constants)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var to = targetRoot.Fields.Skip(1).Where(field => LinkPath(field) == (string?)constant.Attribute("Query")).ToArray();
                if (to.Length != 1 || !assignments.TryAdd(to[0].Path, (null, constant.Attribute("value")!.Value))) return false;
            }

            var map = new ParsedDataMap();
            var shape = new StructuredXmlShape { Root = new() { Name = Expanded(sourceRoot: targetRoot.Fields[0], targetTree.Namespaces) } };
            foreach (var targetField in targetRoot.Fields.Skip(1))
            {
                var assignment = assignments[targetField.Path];
                var targetExpanded = Expanded(targetField, targetTree.Namespaces);
                var targetPath = "/" + ParsedDataMapping.Escape(targetExpanded);
                var optionalSource = false;
                if (assignment.Source is { } sourceField)
                {
                    var sourcePath = "xml:/" + Escape(Expanded(sourceRoot.Fields[0], sourceTree.Namespaces)) + "/"
                        + (IsAttribute(sourceField) ? "@" : "") + Escape(Expanded(sourceField, sourceTree.Namespaces));
                    ParsedDataFormulaExpression Source() => new() { Kind = "Source", SourcePath = sourcePath };
                    ParsedDataFormulaExpression Exists() => new() { Kind = "Function", Function = "LogicalExistence", Arguments = [Source()] };
                    optionalSource = !sourceField.Required;
                    map.Fields.Add(new()
                    {
                        Kind = "Formula", TargetPath = targetPath,
                        Formula = optionalSource ? Source() : new() { Kind = "Function", Function = "Conditional", Arguments =
                        [Exists(), Source(), new() { Kind = "Constant", Constant = string.Empty }] },
                        FormulaCondition = optionalSource ? Exists() : null
                    });
                }
                else
                    map.Fields.Add(new() { Kind = "Constant", TargetPath = targetPath, ConstantJson = JsonSerializer.Serialize(assignment.Constant!) });
                var missing = optionalSource ? "Omit" : "Error";
                if (IsAttribute(targetField))
                    shape.Root.Attributes.Add(new() { Name = targetExpanded, Path = targetPath, Missing = missing });
                else
                    shape.Root.Children.Add(new() { Name = targetExpanded, Path = targetPath, Missing = missing, Text = new() { Missing = missing } });
            }
            var mapJson = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
            var shapeJson = JsonSerializer.Serialize(shape, ParsedDataMapping.JsonOptions);
            _ = ParsedDataMapping.ReadMap(mapJson);
            _ = StructuredXmlShape.Read(shapeJson);
            var shared = new SharedXmlMappingConversion(mapJson, shapeJson, JsonSerializer.Serialize(sourceSchemas), JsonSerializer.Serialize(targetSchemas),
                Expanded(sourceRoot.Fields[0], sourceTree.Namespaces), false, false, [SharedMapImportDiagnostics.SharedReview]);
            result = new(shared, ImportWarnings(optionalToRequired), []);
            return true;
        }
        catch (ArgumentException)
        {
            // Legacy import remains authoritative for invalid and out-of-scope inputs and diagnostics.
            return false;
        }
    }

    private static bool TryConvertRepeats(XmlSchemaRoot source, XmlSchemaRoot target,
        IReadOnlyDictionary<string, string> sourceNamespaces, IReadOnlyDictionary<string, string> targetNamespaces,
        IReadOnlyList<string> sourceSchemas, IReadOnlyList<string> targetSchemas, IReadOnlyList<XElement> links,
        IReadOnlyList<XElement> constants, int depth, CancellationToken cancellationToken, out BizTalkSharedMapConversion? result)
    {
        result = null;
        if (!SimpleRepeatTree(source, sourceNamespaces, depth) || !SimpleRepeatTree(target, targetNamespaces, depth)
            || links.Count + constants.Count != target.Fields.Count - 1) return false;
        var assignments = new Dictionary<string, (XmlSchemaField? Source, string? Constant)>(StringComparer.Ordinal);
        var optionalToRequired = new List<string>();
        foreach (var link in links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = source.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkFrom")).ToArray();
            var to = target.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkTo")).ToArray();
            if (from.Length != 1 || to.Length != 1 || from[0].Scalar != to[0].Scalar
                || !assignments.TryAdd(to[0].Path, (from[0], null))) return false;
            if (from[0].Scalar && !from[0].RequiredHere && to[0].RequiredHere)
                optionalToRequired.Add($"{from[0].Path} -> {to[0].Path}");
        }
        foreach (var constant in constants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var to = target.Fields.Skip(1).Where(field => LinkPath(field) == (string?)constant.Attribute("Query")).ToArray();
            if (to.Length != 1 || !to[0].Scalar || !assignments.TryAdd(to[0].Path, (null, constant.Attribute("value")!.Value))) return false;
        }
        var sourceRecords = source.Fields.Skip(1).Where(field => !field.Scalar).ToArray();
        var targetRecords = target.Fields.Skip(1).Where(field => !field.Scalar).ToArray();
        for (var index = 0; index < depth; index++)
            if (assignments[targetRecords[index].Path].Source != sourceRecords[index]) return false;
        static string Parent(XmlSchemaField field) => field.LocalPath[..field.LocalPath.LastIndexOf('/')];
        if (depth > 1 && source.Fields.Where(field => field.Scalar && Parent(field) == sourceRecords[0].LocalPath)
            .Any(field => !assignments.Values.Any(assignment => assignment.Source == field))) return false;
        var maps = new ParsedDataFieldMap[depth];
        var outputs = new StructuredXmlElementShape[depth];
        var attached = new bool[depth];
        for (var index = 0; index < depth; index++)
        {
            var recordTarget = Expanded(targetRecords[index], targetNamespaces);
            var recordPath = "/" + ParsedDataMapping.Escape(recordTarget);
            var sourcePrefix = index == 0 ? Escape(Expanded(source.Fields[0], sourceNamespaces)) + "/" : "";
            maps[index] = new ParsedDataFieldMap { Kind = "Array", TargetPath = recordPath,
                SourcePath = "xml:/" + sourcePrefix + Escape(Expanded(sourceRecords[index], sourceNamespaces)) };
            outputs[index] = new StructuredXmlElementShape { Name = recordTarget, Path = recordPath, Repeat = true };
            if (index > 0) maps[index - 1].Fields.Add(maps[index]);
        }
        foreach (var targetField in target.Fields.Skip(1).Where(field => field.Scalar))
        {
            var assignment = assignments[targetField.Path];
            var sourceField = assignment.Source;
            var scope = Array.FindIndex(targetRecords, record => record.LocalPath == Parent(targetField));
            if (scope < 0 || (sourceField is not null && Parent(sourceField) != sourceRecords[scope].LocalPath)) return false;
            for (var index = 1; index <= scope; index++)
                if (!attached[index]) { outputs[index - 1].Children.Add(outputs[index]); attached[index] = true; }
            var outputName = Expanded(targetField, targetNamespaces);
            var outputPath = "/" + ParsedDataMapping.Escape(outputName);
            var optionalSource = sourceField is not null && !sourceField.RequiredHere;
            if (sourceField is null)
                maps[scope].Fields.Add(new() { Kind = "Constant", TargetPath = outputPath, ConstantJson = JsonSerializer.Serialize(assignment.Constant!) });
            else
            {
                var path = "xml:/" + Escape(Expanded(sourceField, sourceNamespaces));
                ParsedDataFormulaExpression Source() => new() { Kind = "Source", SourcePath = path };
                ParsedDataFormulaExpression Exists() => new() { Kind = "Function", Function = "LogicalExistence", Arguments = [Source()] };
                maps[scope].Fields.Add(new()
                {
                    Kind = "Formula", TargetPath = outputPath,
                    Formula = optionalSource ? Source() : new() { Kind = "Function", Function = "Conditional", Arguments =
                    [Exists(), Source(), new() { Kind = "Constant", Constant = string.Empty }] },
                    FormulaCondition = optionalSource ? Exists() : null
                });
            }
            var missing = optionalSource ? "Omit" : "Error";
            outputs[scope].Children.Add(new() { Name = outputName, Path = outputPath, Missing = missing, Text = new() { Missing = missing } });
        }
        var mapJson = JsonSerializer.Serialize(new ParsedDataMap { Fields = [maps[0]] }, ParsedDataMapping.JsonOptions);
        var shapeJson = JsonSerializer.Serialize(new StructuredXmlShape { Root = new() { Name = Expanded(target.Fields[0], targetNamespaces), Children = [outputs[0]] } }, ParsedDataMapping.JsonOptions);
        _ = ParsedDataMapping.ReadMap(mapJson);
        _ = StructuredXmlShape.Read(shapeJson);
        var shared = new SharedXmlMappingConversion(mapJson, shapeJson, JsonSerializer.Serialize(sourceSchemas), JsonSerializer.Serialize(targetSchemas),
            Expanded(source.Fields[0], sourceNamespaces), false, false, [SharedMapImportDiagnostics.SharedReview]);
        result = new(shared, ImportWarnings(optionalToRequired), []);
        return true;
    }

    private static IReadOnlyList<string> ImportWarnings(IReadOnlyCollection<string> optionalToRequired)
        => optionalToRequired.Count == 0 ? [SharedMapImportDiagnostics.ImportReview]
            : [SharedMapImportDiagnostics.ImportReview, SharedMapImportDiagnostics.OptionalToRequiredWarning(optionalToRequired)];

    private static bool SimpleRepeatTree(XmlSchemaRoot root, IReadOnlyDictionary<string, string> namespaces, int depth)
    {
        if (root.Fields.Count < depth + 2 || root.Fields.Count > 9 || root.Fields[0].Scalar || root.Fields[0].Repeating) return false;
        var records = root.Fields.Skip(1).Where(field => !field.Scalar).ToArray();
        if (records.Length != depth) return false;
        for (var index = 0; index < depth; index++)
        {
            var parent = index == 0 ? root.Fields[0] : records[index - 1];
            if (!records[index].SelfRepeating || records[index].LocalPath.Split('/').Length != index + 3
                || !records[index].LocalPath.StartsWith(parent.LocalPath + "/", StringComparison.Ordinal)) return false;
        }
        if (!root.Fields.Any(field => field.Scalar && field.LocalPath.StartsWith(records[^1].LocalPath + "/", StringComparison.Ordinal))) return false;
        foreach (var field in root.Fields)
        {
            var segments = field.LocalPath.Split('/');
            if (!SimpleName.IsMatch(segments[^1]) || field.UnsupportedReason is not null
                || field.HasDefaultOrFixed || field.Nillable || field.GroupRepeating) return false;
            if (field.Scalar && (field.SelfRepeating || !records.Any(record =>
                field.LocalPath[..field.LocalPath.LastIndexOf('/')] == record.LocalPath))) return false;
            var name = field.Path.Split('/')[^1];
            var colon = name.IndexOf(':');
            if (colon >= 0 && (!namespaces.TryGetValue(name[..colon], out var uri) || !SimpleNamespace.IsMatch(uri))) return false;
        }
        return root.Fields.Select(field => field.LocalPath).Distinct(StringComparer.Ordinal).Count() == root.Fields.Count;
    }

    private static string LinkPath(XmlSchemaField field) => "/*[local-name()='<Schema>']" + string.Concat(field.LocalPath.Split('/').Skip(1).Select(name =>
        name.StartsWith('@') ? $"/@*[local-name()='{name[1..]}']" : $"/*[local-name()='{name}']"));

    private static bool Element(XElement element, string name, params string[] allowedAttributes)
        => element.Name == name && element.Attributes().All(attribute => attribute.Name.NamespaceName.Length == 0 && allowedAttributes.Contains(attribute.Name.LocalName, StringComparer.Ordinal))
            && element.Nodes().All(node => node is XElement || node is XText text && string.IsNullOrWhiteSpace(text.Value));

    private static bool SimpleReference(XElement tree)
        => tree.Elements().Count() <= 1 && tree.Elements().All(reference => Element(reference, "Reference", "Location") && !reference.HasElements);

    private static bool SimpleTree(XmlSchemaRoot root, IReadOnlyDictionary<string, string> namespaces)
    {
        if (root.Fields.Count is < 2 or > 9 || root.Fields[0].Scalar || root.Fields[0].UnsupportedReason is not null
            || root.Fields[0].Nillable || root.Fields[0].HasDefaultOrFixed || root.Fields[0].Repeating) return false;
        foreach (var field in root.Fields)
        {
            var segments = field.LocalPath.Split('/');
            var localName = segments[^1];
            if (localName.StartsWith('@')) localName = localName[1..];
            if (segments.Length is < 2 or > 3 || !SimpleName.IsMatch(localName) || field.UnsupportedReason is not null
                || field.HasDefaultOrFixed || field.Nillable || field.Repeating || field.GroupRepeating) return false;
            if (field != root.Fields[0] && (!field.Scalar || segments.Length != 3)) return false;
            var pathName = field.Path.Split('/')[^1];
            if (pathName.StartsWith('@')) pathName = pathName[1..];
            var colon = pathName.IndexOf(':');
            if (colon >= 0 && (!namespaces.TryGetValue(pathName[..colon], out var uri) || !SimpleNamespace.IsMatch(uri))) return false;
        }
        return root.Fields.Select(field => field.LocalPath).Distinct(StringComparer.Ordinal).Count() == root.Fields.Count;
    }

    private static bool IsAttribute(XmlSchemaField field) => field.LocalPath.Split('/')[^1].StartsWith('@');

    private static bool ReservedNamespace(string uri) => uri is "urn:mulse:xml-mapping-functions" or "urn:schemas-microsoft-com:xslt"
        or "http://www.w3.org/1999/XSL/Transform" or "http://www.w3.org/XML/1998/namespace" or "http://www.w3.org/2000/xmlns/";

    private static string Expanded(XmlSchemaField sourceRoot, IReadOnlyDictionary<string, string> namespaces)
    {
        var name = sourceRoot.Path.Split('/')[^1];
        if (name.StartsWith('@')) name = name[1..];
        var colon = name.IndexOf(':');
        return colon < 0 ? name : "{" + namespaces[name[..colon]] + "}" + name[(colon + 1)..];
    }

    private static string Escape(string value) => value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
}
