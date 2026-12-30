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
                || root.Attribute("Version") is { Value: not ("1" or "2") } || root.Elements().Count() is < 3 or > 5) return false;
            var children = root.Elements().ToArray();
            if (children[0].Name != "SrcTree" || children[1].Name != "TrgTree" || children[2].Name != "Pages") return false;
            var extra = children.Skip(3).ToArray();
            if (extra.Any(element => element.Name != "TreeValues" && element.Name != "ScriptTypePrecedence")
                || extra.Count(element => element.Name == "TreeValues") > 1 || extra.Count(element => element.Name == "ScriptTypePrecedence") > 1) return false;
            if (extra.SingleOrDefault(element => element.Name == "ScriptTypePrecedence") is { } precedence
                && (!Element(precedence, "ScriptTypePrecedence") || precedence.Elements().Any(entry => entry.Name.NamespaceName.Length != 0
                    || entry.Name.LocalName is not ("CSharp" or "ExternalAssembly" or "VbNet" or "JScript" or "XsltCallTemplate" or "Xslt")
                    || !Element(entry, entry.Name.LocalName, "Enabled") || entry.HasElements))) return false;
            var constants = Array.Empty<XElement>();
            if (extra.SingleOrDefault(element => element.Name == "TreeValues") is { } treeValues)
            {
                if (!Element(treeValues, "TreeValues") || treeValues.Attributes().Any() || treeValues.Elements().Count() != 1) return false;
                var values = treeValues.Elements().Single();
                if (!Element(values, "ConstantValues") || values.Attributes().Any()) return false;
                constants = values.Elements().ToArray();
                if (constants.Length is < 1 or > 64 || constants.Any(value => !Element(value, "Value", "Query", "value")
                    || value.HasElements || value.Attributes().Count() != 2 || value.Attribute("Query") is null || value.Attribute("value") is null)) return false;
            }
            var source = children[0];
            var target = children[1];
            var pages = children[2];
            if (!Element(source, "SrcTree", "RootNode_Name") || !Element(target, "TrgTree", "RootNode_Name")
                || !SimpleReference(source) || !SimpleReference(target) || !Element(pages, "Pages") || pages.Attributes().Any()
                || pages.Elements().Count() is < 1 or > 8) return false;
            var sourceName = (string?)source.Attribute("RootNode_Name");
            var targetName = (string?)target.Attribute("RootNode_Name");
            if (sourceName is null || targetName is null || !SimpleName.IsMatch(sourceName) || !SimpleName.IsMatch(targetName)) return false;
            var linkList = new List<XElement>();
            var functoidList = new List<XElement>();
            foreach (var page in pages.Elements())
            {
                if (!Element(page, "Page", "Name") || page.Elements().Count() is < 1 or > 2) return false;
                var collections = page.Elements().ToArray();
                if (collections.Count(item => item.Name == "Links") != 1 || collections.Count(item => item.Name == "Functoids") != collections.Length - 1) return false;
                var links = collections.Single(item => item.Name == "Links");
                if (!Element(links, "Links") || links.Attributes().Any()) return false;
                var functoids = collections.SingleOrDefault(item => item.Name == "Functoids");
                if (functoids is not null)
                {
                    if (!Element(functoids, "Functoids") || functoids.Attributes().Any()) return false;
                    functoidList.AddRange(functoids.Elements());
                }
                linkList.AddRange(links.Elements());
            }
            var linkElements = linkList.ToArray();
            if (linkElements.Length + constants.Length is < 1 or > 64 || linkElements.Any(link => !Element(link, "Link", "LinkID", "LinkFrom", "LinkTo", "Label")
                || link.HasElements || link.Attribute("LinkID") is null || link.Attribute("LinkFrom") is null || link.Attribute("LinkTo") is null)) return false;
            var ids = linkElements.Select(link => (string?)link.Attribute("LinkID")).ToArray();
            if (ids.Any(string.IsNullOrWhiteSpace) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) return false;
            var functoidIds = functoidList.Select(functoid => (string?)functoid.Attribute("FunctoidID")).ToArray();
            if (functoidIds.Any(string.IsNullOrWhiteSpace) || functoidIds.Distinct(StringComparer.Ordinal).Count() != functoidIds.Length) return false;
            var loopings = functoidList.Where(functoid => (string?)functoid.Attribute("Functoid-FID") == "424").ToArray();
            if (!TryNormalizeLoopingFunctoid(linkElements, loopings, out linkElements, out var loopingCount)) return false;
            functoidList.RemoveAll(functoid => loopings.Contains(functoid));

            var sourceTree = XmlSchemaInspector.Analyze(sourceSchemas, cancellationToken);
            var targetTree = XmlSchemaInspector.Analyze(targetSchemas, cancellationToken);
            var sourceRoots = sourceTree.Roots.Where(item => item.Fields[0].LocalPath == "/" + sourceName).ToArray();
            var targetRoots = targetTree.Roots.Where(item => item.Fields[0].LocalPath == "/" + targetName).ToArray();
            if (sourceRoots.Length != 1 || targetRoots.Length != 1) return false;
            var sourceRoot = sourceRoots[0];
            var targetRoot = targetRoots[0];
            if (sourceTree.Namespaces.Count + targetTree.Namespaces.Count > 32
                || sourceTree.Namespaces.Values.Concat(targetTree.Namespaces.Values).Any(ReservedNamespace)) return false;
            var copies = functoidList.Where(functoid => (string?)functoid.Attribute("Functoid-FID") == "802").ToArray();
            if (!TryExpandMassCopies(linkElements, copies, sourceRoot, sourceTree.Namespaces, targetRoot, targetTree.Namespaces,
                cancellationToken, out linkElements, out var copyLinkCount)) return false;
            functoidList.RemoveAll(functoid => copies.Contains(functoid));
            var flatSource = SimpleTree(sourceRoot, sourceTree.Namespaces, allowRepeatingScalars: true);
            var aggregateSource = !flatSource && SimpleStructuredTree(sourceRoot, sourceTree.Namespaces, allowRepeatingScalars: true);
            var flatTarget = SimpleTree(targetRoot, targetTree.Namespaces, allowRequiredFixed: true);
            var singletonTarget = !flatTarget && SimpleStructuredTree(targetRoot, targetTree.Namespaces, allowRequiredFixed: true)
                && targetRoot.Fields.All(field => !field.Repeating);
            foreach (var repeatedScalar in sourceRoot.Fields.Where(field => field.Scalar && field.SelfRepeating).Select(LinkPath))
            {
                var uses = linkElements.Where(link => (string?)link.Attribute("LinkFrom") == repeatedScalar).ToArray();
                if (uses.Length == 0 || uses.Any(link => !functoidList.Any(functoid => (string?)functoid.Attribute("FunctoidID") == (string?)link.Attribute("LinkTo")
                    && (string?)functoid.Attribute("Functoid-FID") is "322" or "324" or "325" or "326" or "327" or "328"))) return false;
            }
            if ((!flatSource && !aggregateSource) || (!flatTarget && !singletonTarget))
            {
                var depth = targetRoot.Fields.Skip(1).Count(field => !field.Scalar);
                return depth is >= 1 and <= 7 && TryConvertRepeats(root, sourceRoot, targetRoot, sourceTree.Namespaces, targetTree.Namespaces,
                    sourceSchemas, targetSchemas, linkElements, constants, functoidList, depth, loopingCount, copies.Length, copyLinkCount, cancellationToken, out result);
            }
            if (loopingCount != 0 || copies.Length != 0) return false;
            IReadOnlyDictionary<string, BizTalkDirectFormulaGraph.FormulaTarget> formulaTargets = new Dictionary<string, BizTalkDirectFormulaGraph.FormulaTarget>();
            IReadOnlyList<ParsedDataFormulaFunction> customFunctions = [];
            IReadOnlyList<string> pendingFunctions = [];
            int[] usedFids = [], valueMappingFids = [];
            var scriptFunctoids = functoidList.Where(functoid => (string?)functoid.Attribute("Functoid-FID") == "260").ToArray();
            var otherFunctoids = functoidList.Except(scriptFunctoids).ToArray();
            if (functoidList.Count > 64) return false;
            var allowRangedSources = false;
            (string Path, string Note)? FlatSource(string linkPath, int fid)
            {
                if (fid == 474) return null;
                var matches = sourceRoot.Fields.Skip(1).Where(field => LinkPath(field) == linkPath).ToArray();
                if (matches.Length != 1) return null;
                var field = matches[0];
                var prefix = "xml:/" + Escape(Expanded(sourceRoot.Fields[0], sourceTree.Namespaces)) + "/";
                if (aggregateSource && !field.LocalPath.StartsWith(sourceRoot.Fields[0].LocalPath + "/", StringComparison.Ordinal)) return null;
                if (aggregateSource && !field.Scalar && fid != 322) return null;
                if (aggregateSource && field.LocalPath.Count(character => character == '/') > 2)
                {
                    if (field.Repeating && fid is < 322 or > 328 && !allowRangedSources) return null;
                    var ancestors = sourceRoot.Fields.Skip(1).Where(item => !item.Scalar && field.LocalPath.StartsWith(item.LocalPath + "/", StringComparison.Ordinal))
                        .OrderBy(item => item.LocalPath.Length).ToArray();
                    prefix += string.Concat(ancestors.Select(record => Escape(Expanded(record, sourceTree.Namespaces)) + "/"));
                }
                return (prefix + (IsAttribute(field) ? "@" : "") + Escape(Expanded(field, sourceTree.Namespaces)), field.Path);
            }
            IReadOnlyList<string>? IndexLevels(string valuePath)
            {
                var matches = sourceRoot.Fields.Skip(1).Where(field => field.Scalar && FlatSource(LinkPath(field), 322)?.Path == valuePath).ToArray();
                if (matches.Length != 1) return null;
                var field = matches[0];
                var levels = new List<string>();
                foreach (var record in sourceRoot.Fields.Skip(1).Where(record => record.SelfRepeating && (record.LocalPath == field.LocalPath
                    || field.LocalPath.StartsWith(record.LocalPath + "/", StringComparison.Ordinal))).OrderBy(record => record.LocalPath.Length))
                {
                    if (FlatSource(LinkPath(record), 322) is not { } resolved) return null;
                    levels.Add(resolved.Path);
                }
                return levels;
            }
            var rangedGraph = false;
            if (scriptFunctoids.Length > 0)
            {
                var originalLinks = linkElements;
                (string Note, bool Record)? ScriptTarget(string linkPath)
                {
                    var matches = targetRoot.Fields.Skip(1).Where(field => LinkPath(field) == linkPath).ToArray();
                    if (matches.Length != 1) return null;
                    var relative = matches[0].Path[(targetRoot.Path.Length + 1)..];
                    return (BizTalkSchemaPath.Prefix(relative, "t"), !matches[0].Scalar);
                }
                if (BizTalkDirectScriptGraph.TryResolve(root, linkElements, functoidList, FlatSource, ScriptTarget, cancellationToken,
                    out var mixedLinks, out var mixedTargets, out var mixedFunctions, out var mixedPending, out var mixedFids, out var mixedValueMappings, IndexLevels))
                {
                    linkElements = mixedLinks;
                    formulaTargets = mixedTargets;
                    customFunctions = mixedFunctions;
                    pendingFunctions = mixedPending;
                    usedFids = mixedFids;
                    valueMappingFids = mixedValueMappings;
                    otherFunctoids = [];
                }
                else if (!BizTalkDirectScriptGraph.TryResolve(root, originalLinks, scriptFunctoids, FlatSource, ScriptTarget, cancellationToken,
                    out linkElements, out formulaTargets, out customFunctions, out pendingFunctions, out _, out _, IndexLevels))
                {
                    allowRangedSources = true;
                    rangedGraph = true;
                    if (!BizTalkDirectScriptGraph.TryResolve(root, originalLinks, functoidList, FlatSource, ScriptTarget, cancellationToken,
                        out linkElements, out formulaTargets, out customFunctions, out pendingFunctions, out usedFids, out valueMappingFids, IndexLevels)) return false;
                    otherFunctoids = [];
                }
            }
            if (otherFunctoids.Length > 0)
            {
                var originalLinks = linkElements;
                if (!BizTalkDirectFormulaGraph.TryResolve(originalLinks, otherFunctoids, (path, fid) => FlatSource(path, fid)?.Path, cancellationToken,
                    out linkElements, out var otherTargets, out usedFids, out valueMappingFids, IndexLevels))
                {
                    if (scriptFunctoids.Length > 0) return false;
                    allowRangedSources = true;
                    rangedGraph = true;
                    if (!BizTalkDirectFormulaGraph.TryResolve(originalLinks, otherFunctoids, (path, fid) => FlatSource(path, fid)?.Path, cancellationToken,
                        out linkElements, out otherTargets, out usedFids, out valueMappingFids, IndexLevels)) return false;
                }
                if (!TryCombineFormulaTargets(formulaTargets, otherTargets, out formulaTargets)) return false;
            }
            static bool UnsupportedConditionIndex(ParsedDataFormulaExpression expression)
                => (expression.Function == "IndexValue" && expression.Arguments.Where((_, index) => index >= 2 && index % 2 == 0).Any(index => index.Kind != "Constant"))
                    || expression.Arguments.Any(UnsupportedConditionIndex);
            if (formulaTargets.Values.Any(formula => formula.Condition is not null && UnsupportedConditionIndex(formula.Condition))) return false;
            // Legacy shared conversion uses one JSON name for an element and attribute with the same expanded name.
            if (targetRoot.Fields.Skip(1).GroupBy(field => (field.LocalPath[..field.LocalPath.LastIndexOf('/')], Expanded(field, targetTree.Namespaces)))
                .Any(group => group.Count() > 1)) return false;

            var assignments = new Dictionary<string, (XmlSchemaField? Source, string? Constant)>(StringComparer.Ordinal);
            var optionalToRequired = new List<string>();
            var firstOccurrences = new List<string>();
            foreach (var link in linkElements)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsRootCreationLink(link, sourceRoot, targetRoot)) continue;
                var from = sourceRoot.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkFrom")).ToArray();
                var to = targetRoot.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkTo")).ToArray();
                if (from.Length != 1 || to.Length != 1 || !from[0].Scalar || !to[0].Scalar
                    || !assignments.TryAdd(to[0].Path, (from[0], null))) return false;
                if (aggregateSource && from[0].Repeating)
                    firstOccurrences.Add($"{from[0].Path} -> {to[0].Path}");
                if (!from[0].Required && to[0].Required) optionalToRequired.Add($"{from[0].Path} -> {to[0].Path}");
            }
            foreach (var constant in constants)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var to = targetRoot.Fields.Skip(1).Where(field => LinkPath(field) == (string?)constant.Attribute("Query")).ToArray();
                if (to.Length != 1 || !to[0].Scalar || !assignments.TryAdd(to[0].Path, (null, constant.Attribute("value")!.Value))) return false;
            }
            var formulas = new Dictionary<string, BizTalkDirectFormulaGraph.FormulaTarget>(StringComparer.Ordinal);
            var gates = new Dictionary<string, ParsedDataFormulaExpression>(StringComparer.Ordinal);
            var rangedGates = new List<string>();
            static bool GateRootSelector(ParsedDataFormulaExpression expression)
                => expression.Function is "RecordCount" or "IndexValue" or "CumulativeSum" or "CumulativeAverage" or "CumulativeMin" or "CumulativeMax" or "CumulativeConcat";
            bool ScopedGateExpression(ParsedDataFormulaExpression expression, string? rangedRecord)
            {
                if (expression.Function == "IndexValue") return UnsupportedConditionIndex(expression);
                if (GateRootSelector(expression))
                {
                    var path = expression.Arguments.SingleOrDefault()?.SourcePath;
                    var field = sourceRoot.Fields.Skip(1).SingleOrDefault(candidate => FlatSource(LinkPath(candidate), 322)?.Path == path);
                    if (field is null) return true;
                    var nestedRepeat = sourceRoot.Fields.Any(record => record.SelfRepeating && record.Path != field.Path
                        && field.Path.StartsWith(record.Path + "/", StringComparison.Ordinal) && record.Path != rangedRecord);
                    return expression.Function == "RecordCount"
                        ? field.Path == rangedRecord || nestedRepeat
                        : !field.Scalar || rangedRecord is not null && field.Path.StartsWith(rangedRecord + "/", StringComparison.Ordinal) && nestedRepeat;
                }
                return expression.Function is "RecordPosition" or "AnyRecord"
                    || expression.Arguments.Any(argument => ScopedGateExpression(argument, rangedRecord));
            }
            IEnumerable<string> GateSources(ParsedDataFormulaExpression expression)
                => GateRootSelector(expression) ? [] : expression.Kind == "Source" ? [expression.SourcePath ?? string.Empty] : expression.Arguments.SelectMany(GateSources);
            static bool SourceOverlaps(ParsedDataFormulaExpression expression, string sourcePath)
                => expression.Kind == "Source" && (expression.SourcePath == sourcePath || expression.SourcePath?.StartsWith(sourcePath + "/", StringComparison.Ordinal) == true)
                    || expression.Arguments.Any(argument => SourceOverlaps(argument, sourcePath));
            static bool SelectorOverlaps(ParsedDataFormulaExpression expression, string sourcePath)
                => GateRootSelector(expression) ? expression.Function == "IndexValue" && SourceOverlaps(expression, sourcePath) : expression.Arguments.Any(argument => SelectorOverlaps(argument, sourcePath));
            bool UnsafeScalarExpression(ParsedDataFormulaExpression expression, bool scopedInput = false)
            {
                if (expression.Kind == "Source")
                    return !scopedInput && sourceRoot.Fields.Skip(1).Any(field => field.Repeating && FlatSource(LinkPath(field), 322)?.Path == expression.SourcePath);
                var scoped = expression.Function is "RecordCount" or "IndexValue" or "CumulativeSum" or "CumulativeAverage" or "CumulativeMin" or "CumulativeMax" or "CumulativeConcat";
                return expression.Arguments.Any(argument => UnsafeScalarExpression(argument, scoped));
            }
            ParsedDataFormulaExpression RelativeGate(ParsedDataFormulaExpression expression, string prefix)
            {
                if (GateRootSelector(expression) && !SourceOverlaps(expression, prefix[..^1]))
                    return new() { Kind = "Function", Function = "RootScope", Arguments = [expression] };
                if (expression.Kind == "Source" && !expression.SourcePath!.StartsWith(prefix, StringComparison.Ordinal))
                    return new() { Kind = "Function", Function = "RootScope", Arguments = [expression] };
                if (expression.Function == "LogicalExistence" && expression.Arguments[0].Kind == "Source"
                    && !expression.Arguments[0].SourcePath!.StartsWith(prefix, StringComparison.Ordinal))
                    return new() { Kind = "Function", Function = "RootScope", Arguments = [expression] };
                return new() { Kind = expression.Kind, SourcePath = expression.Kind == "Source" ? "xml:/" + expression.SourcePath![prefix.Length..] : expression.SourcePath,
                    Constant = expression.Constant, Function = expression.Function, Name = expression.Name,
                    Arguments = expression.Arguments.Select(argument => RelativeGate(argument, prefix)).ToList() };
            }
            foreach (var (targetLink, formula) in formulaTargets)
            {
                var to = targetRoot.Fields.Skip(1).Where(field => LinkPath(field) == targetLink).ToArray();
                if (to.Length != 1) return false;
                if (!to[0].Scalar)
                {
                    if (formula.Condition is not null
                        || formula.Expression.Function is not ("LogicalGt" or "LogicalGte" or "LogicalLt" or "LogicalLte" or "LogicalEq" or "LogicalNe" or "LogicalAnd" or "LogicalOr" or "LogicalNot" or "LogicalExistence")) return false;
                    var condition = formula.Expression;
                    var sources = GateSources(condition).ToArray();
                    var fields = sources.Select(path => sourceRoot.Fields.Skip(1).SingleOrDefault(field => FlatSource(LinkPath(field), 322)?.Path == path)).ToArray();
                    if (fields.Any(field => field is null || !field.Scalar)) return false;
                    if (fields.Any(field => field!.Repeating))
                    {
                        var repeats = sourceRoot.Fields.Skip(1).Where(record => !record.Scalar && record.SelfRepeating
                            && fields.Any(field => field!.Path.StartsWith(record.Path + "/", StringComparison.Ordinal))).ToArray();
                        if (repeats.Length != 1 || fields.Any(field => field!.SelfRepeating)
                            || sourceRoot.Fields.Any(field => field.SelfRepeating && field.Path != repeats[0].Path
                                && fields.Any(sourceField => sourceField!.Path.StartsWith(field.Path + "/", StringComparison.Ordinal)))) return false;
                        var sourcePath = FlatSource(LinkPath(repeats[0]), 322)!.Value.Path;
                        var prefix = sourcePath + "/";
                        if (ScopedGateExpression(condition, repeats[0].Path) || SelectorOverlaps(condition, sourcePath)
                            || fields.Any(field => field!.Repeating && !field.Path.StartsWith(repeats[0].Path + "/", StringComparison.Ordinal))) return false;
                        condition = new() { Kind = "Function", Function = "AnyRecord", Arguments =
                            [new() { Kind = "Source", SourcePath = sourcePath }, RelativeGate(condition, prefix)] };
                        rangedGates.Add($"{to[0].Path} (any {repeats[0].Path})");
                    }
                    else if (ScopedGateExpression(condition, null)) return false;
                    if (!gates.TryAdd(to[0].Path, condition)) return false;
                    continue;
                }
                if (rangedGraph && (UnsafeScalarExpression(formula.Expression) || formula.Condition is not null && UnsafeScalarExpression(formula.Condition))
                    || !assignments.TryAdd(to[0].Path, (null, null)) || !formulas.TryAdd(to[0].Path, formula)) return false;
            }
            if (gates.Keys.Any(path => !assignments.Keys.Any(field => field.StartsWith(path + "/", StringComparison.Ordinal)))) return false;
            var produced = new HashSet<string>(assignments.Keys, StringComparer.Ordinal);
            foreach (var field in targetRoot.Fields.Skip(1).Where(field => !field.Scalar))
                if (assignments.Keys.Any(path => path.StartsWith(field.Path + "/", StringComparison.Ordinal))) produced.Add(field.Path);
            var fixedFields = new List<XmlSchemaField>();
            foreach (var field in targetRoot.Fields.Skip(1).Where(field => field.HasDefaultOrFixed))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parentPath = field.Path[..field.Path.LastIndexOf('/')];
                if (parentPath != targetRoot.Path && !produced.Contains(parentPath)) continue;
                if (!assignments.TryAdd(field.Path, (null, field.FixedValue))) return false;
                produced.Add(field.Path);
                fixedFields.Add(field);
            }
            if (assignments.Count == 0) return false;

            var omittedRequired = targetRoot.Fields.Skip(1).Where(field => field.RequiredInParent && !produced.Contains(field.Path)
                && (field.Path[..field.Path.LastIndexOf('/')] == targetRoot.Path || produced.Contains(field.Path[..field.Path.LastIndexOf('/')]))).Select(field => field.Path).ToArray();
            var alwaysCreated = targetRoot.Fields.Skip(1).Where(field => !field.Scalar && !field.RequiredInParent && produced.Contains(field.Path) && !gates.ContainsKey(field.Path)).Select(field => field.Path).ToArray();
            var requiredGates = targetRoot.Fields.Skip(1).Where(field => field.RequiredInParent && gates.ContainsKey(field.Path)).Select(field => field.Path).ToArray();
            var map = new ParsedDataMap { CustomFunctions = customFunctions.ToList() };
            var shape = new StructuredXmlShape { Root = new() { Name = Expanded(sourceRoot: targetRoot.Fields[0], targetTree.Namespaces) } };
            var shapes = new Dictionary<string, StructuredXmlElementShape>(StringComparer.Ordinal) { [targetRoot.Path] = shape.Root };
            foreach (var targetField in targetRoot.Fields.Skip(1))
            {
                if (!produced.Contains(targetField.Path)) continue;
                var parentPath = targetField.Path[..targetField.Path.LastIndexOf('/')];
                if (!shapes.TryGetValue(parentPath, out var parentShape)) return false;
                var targetExpanded = Expanded(targetField, targetTree.Namespaces);
                var relativePath = "/" + ParsedDataMapping.Escape(targetExpanded);
                if (!targetField.Scalar)
                {
                    var gated = gates.ContainsKey(targetField.Path);
                    var recordShape = new StructuredXmlElementShape { Name = targetExpanded, Path = relativePath, EmitEmpty = !gated, Missing = gated ? "Omit" : "Error" };
                    parentShape.Children.Add(recordShape);
                    shapes.Add(targetField.Path, recordShape);
                    continue;
                }
                if (!assignments.TryGetValue(targetField.Path, out var assignment)) return false;
                var targetPath = string.Concat(targetRoot.Fields.Skip(1).Where(field => targetField.Path.StartsWith(field.Path + "/", StringComparison.Ordinal))
                    .Select(field => "/" + ParsedDataMapping.Escape(Expanded(field, targetTree.Namespaces)))) + relativePath;
                var optionalSource = false;
                if (formulas.TryGetValue(targetField.Path, out var formula))
                {
                    optionalSource = formula.Condition is not null;
                    map.Fields.Add(new() { Kind = "Formula", TargetPath = targetPath, Formula = formula.Expression, FormulaCondition = formula.Condition });
                }
                else if (assignment.Source is { } sourceField)
                {
                    if (FlatSource(LinkPath(sourceField), 322) is not { } resolvedSource) return false;
                    var sourcePath = resolvedSource.Path;
                    optionalSource = !sourceField.Required;
                    if (aggregateSource && sourceField.Repeating)
                    {
                        map.Fields.Add(new()
                        {
                            Kind = "Field", SourcePath = sourcePath, TargetPath = targetPath,
                            FirstOccurrence = true, FirstElementStringValue = !IsAttribute(sourceField), Missing = optionalSource ? "Omit" : "Default",
                            DefaultJson = optionalSource ? "null" : JsonSerializer.Serialize(string.Empty)
                        });
                    }
                    else
                    {
                        ParsedDataFormulaExpression Source() => new() { Kind = "Source", SourcePath = sourcePath };
                        ParsedDataFormulaExpression Exists() => new() { Kind = "Function", Function = "LogicalExistence", Arguments = [Source()] };
                        map.Fields.Add(new()
                        {
                            Kind = "Formula", TargetPath = targetPath,
                            Formula = optionalSource ? Source() : new() { Kind = "Function", Function = "Conditional", Arguments =
                            [Exists(), Source(), new() { Kind = "Constant", Constant = string.Empty }] },
                            FormulaCondition = optionalSource ? Exists() : null
                        });
                    }
                }
                else
                    map.Fields.Add(new() { Kind = "Constant", TargetPath = targetPath, ConstantJson = JsonSerializer.Serialize(assignment.Constant!) });
                var missing = optionalSource ? "Omit" : "Error";
                if (IsAttribute(targetField))
                    parentShape.Attributes.Add(new() { Name = targetExpanded, Path = relativePath, Missing = missing });
                else
                    parentShape.Children.Add(new() { Name = targetExpanded, Path = relativePath, Missing = missing, Text = new() { Missing = missing } });
            }
            foreach (var (recordPath, condition) in gates.OrderByDescending(gate => gate.Key.Length))
            {
                var record = targetRoot.Fields.Single(field => field.Path == recordPath);
                var pointer = string.Concat(targetRoot.Fields.Skip(1).Where(field => record.Path == field.Path || record.Path.StartsWith(field.Path + "/", StringComparison.Ordinal))
                    .Select(field => "/" + ParsedDataMapping.Escape(Expanded(field, targetTree.Namespaces))));
                var gatedFields = map.Fields.Where(field => field.TargetPath.StartsWith(pointer + "/", StringComparison.Ordinal)).ToList();
                map.Fields.RemoveAll(field => field.TargetPath.StartsWith(pointer + "/", StringComparison.Ordinal));
                foreach (var child in gatedFields) child.TargetPath = child.TargetPath[pointer.Length..];
                map.Fields.Add(new() { Kind = "Object", SourcePath = string.Empty, TargetPath = pointer, Missing = "Omit", FormulaCondition = condition, Fields = gatedFields });
            }
            var mapJson = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
            var shapeJson = JsonSerializer.Serialize(shape, ParsedDataMapping.JsonOptions);
            _ = ParsedDataMapping.ReadMap(mapJson);
            _ = StructuredXmlShape.Read(shapeJson);
            var shared = new SharedXmlMappingConversion(mapJson, shapeJson, JsonSerializer.Serialize(sourceSchemas), JsonSerializer.Serialize(targetSchemas),
                Expanded(sourceRoot.Fields[0], sourceTree.Namespaces), false, false, [SharedMapImportDiagnostics.SharedReview]);
            var warnings = ImportWarnings(optionalToRequired, omittedRequired).ToList();
            if (alwaysCreated.Length > 0) warnings.Insert(1, SharedMapImportDiagnostics.AlwaysCreatedRecordWarning(alwaysCreated));
            if (firstOccurrences.Count > 0) warnings.Insert(1, SharedMapImportDiagnostics.FirstOccurrenceWarning(firstOccurrences));
            if (fixedFields.Count > 0) warnings.Insert(1, SharedMapImportDiagnostics.FixedValueWarning(fixedFields.Select(field => field.Path).ToArray()));
            if (rangedGates.Count > 0) warnings.Insert(1, SharedMapImportDiagnostics.RangedRecordGateWarning(rangedGates));
            if (requiredGates.Length > 0) warnings.Insert(1, SharedMapImportDiagnostics.RequiredRecordGateWarning(requiredGates));
            if (gates.Count > 0) warnings.Insert(1, SharedMapImportDiagnostics.RecordGateWarning(gates.Keys.ToArray()));
            AddFormulaWarnings(warnings, formulaTargets.Count - gates.Count, usedFids);
            if (usedFids.Contains(322)) warnings.Add(SharedMapImportDiagnostics.RecordCountWarning);
            if (usedFids.Contains(323)) warnings.Add(SharedMapImportDiagnostics.IndexWarning);
            var cumulativeFids = usedFids.Where(fid => fid is >= 324 and <= 328).ToArray();
            if (cumulativeFids.Length > 0) warnings.Add(SharedMapImportDiagnostics.CumulativeWarning(cumulativeFids));
            if (valueMappingFids.Length > 0) warnings.Add(SharedMapImportDiagnostics.ValueMappingWarning(valueMappingFids));
            if (pendingFunctions.Count > 0) warnings.Add(SharedMapImportDiagnostics.ScriptStubWarning(pendingFunctions));
            result = new(shared, warnings, pendingFunctions);
            return true;
        }
        catch (ArgumentException)
        {
            // Legacy import remains authoritative for invalid and out-of-scope inputs and diagnostics.
            return false;
        }
    }

    private static bool TryCombineFormulaTargets(IReadOnlyDictionary<string, BizTalkDirectFormulaGraph.FormulaTarget> first,
        IReadOnlyDictionary<string, BizTalkDirectFormulaGraph.FormulaTarget> second,
        out IReadOnlyDictionary<string, BizTalkDirectFormulaGraph.FormulaTarget> combined)
    {
        var result = new Dictionary<string, BizTalkDirectFormulaGraph.FormulaTarget>(first, StringComparer.Ordinal);
        foreach (var (path, formula) in second)
            if (!result.TryAdd(path, formula))
            {
                combined = first;
                return false;
            }
        combined = result;
        return true;
    }

    private static bool TryConvertRepeats(XElement root, XmlSchemaRoot source, XmlSchemaRoot target,
        IReadOnlyDictionary<string, string> sourceNamespaces, IReadOnlyDictionary<string, string> targetNamespaces,
        IReadOnlyList<string> sourceSchemas, IReadOnlyList<string> targetSchemas, IReadOnlyList<XElement> links,
        IReadOnlyList<XElement> constants, IReadOnlyList<XElement> functoids, int depth, int loopingCount, int copyCount, int copyLinkCount, CancellationToken cancellationToken, out BizTalkSharedMapConversion? result)
    {
        result = null;
        if (!SimpleRepeatTree(source, sourceNamespaces, depth, allowRepeatingScalars: true) || !SimpleRepeatTree(target, targetNamespaces, depth, allowRequiredFixed: true)) return false;
        IReadOnlyDictionary<string, BizTalkDirectFormulaGraph.FormulaTarget> formulaTargets = new Dictionary<string, BizTalkDirectFormulaGraph.FormulaTarget>();
        IReadOnlyList<ParsedDataFormulaFunction> customFunctions = [];
        IReadOnlyList<string> pendingFunctions = [];
        int[] usedFids = [], valueMappingFids = [];
        var scriptFunctoids = functoids.Where(functoid => (string?)functoid.Attribute("Functoid-FID") == "260").ToArray();
        var otherFunctoids = functoids.Except(scriptFunctoids).ToArray();
        if (functoids.Count > 64) return false;
        if (scriptFunctoids.Length > 0)
        {
            (string Path, string Note)? ScriptSource(string linkPath, int fid)
            {
                var matches = source.Fields.Skip(1).Where(field => (fid == 474 ? !field.Scalar && field.SelfRepeating : fid == 322 || field.Scalar)
                    && LinkPath(field) == linkPath).ToArray();
                return matches.Length == 1 ? (matches[0].Path, matches[0].Path) : null;
            }
            (string Note, bool Record)? ScriptTarget(string linkPath)
            {
                var matches = target.Fields.Skip(1).Where(field => LinkPath(field) == linkPath).ToArray();
                return matches.Length == 1 ? (BizTalkSchemaPath.Prefix(matches[0].Path[(target.Path.Length + 1)..], "t"), !matches[0].Scalar) : null;
            }
            if (BizTalkDirectScriptGraph.TryResolve(root, links.ToArray(), functoids, ScriptSource, ScriptTarget, cancellationToken,
                out var mixedLinks, out var mixedTargets, out var mixedFunctions, out var mixedPending, out var mixedFids, out var mixedValueMappings))
            {
                links = mixedLinks;
                formulaTargets = mixedTargets;
                customFunctions = mixedFunctions;
                pendingFunctions = mixedPending;
                usedFids = mixedFids;
                valueMappingFids = mixedValueMappings;
                otherFunctoids = [];
            }
            else
            {
                if (!BizTalkDirectScriptGraph.TryResolve(root, links.ToArray(), scriptFunctoids, ScriptSource, ScriptTarget, cancellationToken,
                    out var remaining, out formulaTargets, out customFunctions, out pendingFunctions, out _, out _)) return false;
                links = remaining;
            }
        }
        if (otherFunctoids.Length > 0)
        {
            string? SourceField(string linkPath, int fid)
            {
                var matches = source.Fields.Skip(1).Where(field => (fid == 474 ? !field.Scalar && field.SelfRepeating : fid == 322 || field.Scalar)
                    && LinkPath(field) == linkPath).ToArray();
                return matches.Length == 1 ? matches[0].Path : null;
            }
            if (!BizTalkDirectFormulaGraph.TryResolve(links.ToArray(), otherFunctoids, SourceField, cancellationToken,
                out var remaining, out var otherTargets, out usedFids, out valueMappingFids)
                || !TryCombineFormulaTargets(formulaTargets, otherTargets, out formulaTargets)) return false;
            links = remaining;
        }
        var assignments = new Dictionary<string, (XmlSchemaField? Source, string? Constant)>(StringComparer.Ordinal);
        var optionalToRequired = new List<string>();
        foreach (var link in links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsRootCreationLink(link, source, target)) continue;
            var from = source.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkFrom")).ToArray();
            var to = target.Fields.Skip(1).Where(field => LinkPath(field) == (string?)link.Attribute("LinkTo")).ToArray();
            if (from.Length != 1 || to.Length != 1 || from[0].Scalar != to[0].Scalar
                || !assignments.TryAdd(to[0].Path, (from[0], null))) return false;
        }
        foreach (var constant in constants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var to = target.Fields.Skip(1).Where(field => LinkPath(field) == (string?)constant.Attribute("Query")).ToArray();
            if (to.Length != 1 || !to[0].Scalar || !assignments.TryAdd(to[0].Path, (null, constant.Attribute("value")!.Value))) return false;
        }
        var sourceRecords = source.Fields.Skip(1).Where(field => !field.Scalar).ToArray();
        var targetRecords = target.Fields.Skip(1).Where(field => !field.Scalar).ToArray();
        static string Parent(XmlSchemaField field) => field.LocalPath[..field.LocalPath.LastIndexOf('/')];
        foreach (var (targetPath, assignment) in assignments)
        {
            if (assignment.Source is not { Scalar: true } from) continue;
            var to = target.Fields.Single(field => field.Path == targetPath);
            var scope = Array.FindIndex(targetRecords, record => record.LocalPath == Parent(to));
            var sameScope = scope >= 0 && scope < sourceRecords.Length && Parent(from) == sourceRecords[scope].LocalPath;
            if (!(sameScope ? from.RequiredHere : from.Required) && to.RequiredHere)
                optionalToRequired.Add($"{from.Path} -> {to.Path}");
        }
        var formulas = new Dictionary<string, (BizTalkDirectFormulaGraph.FormulaTarget Formula, string Scope)>(StringComparer.Ordinal);
        var formulaDrivenRecords = new HashSet<string>(StringComparer.Ordinal);
        var gates = new Dictionary<string, ParsedDataFormulaExpression>(StringComparer.Ordinal);
        foreach (var (targetLink, formula) in formulaTargets)
        {
            var to = target.Fields.Skip(1).Where(field => LinkPath(field) == targetLink).ToArray();
            if (to.Length != 1) return false;
            if (!to[0].Scalar)
            {
                var gateScope = Array.IndexOf(targetRecords, to[0]);
                if (gateScope < 0 || formula.Condition is not null || formula.Expression.Function is not
                    ("LogicalGt" or "LogicalGte" or "LogicalLt" or "LogicalLte" or "LogicalEq" or "LogicalNe" or "LogicalAnd" or "LogicalOr" or "LogicalNot" or "LogicalExistence")
                    || !ValidRecordSelectors(formula.Expression, gateScope)) return false;
                ParsedDataFormulaExpression gate;
                if (FormulaUsesRecord(formula.Expression, sourceRecords[gateScope]))
                {
                    gate = formula.Expression;
                    SetFormulaScope(gate, sourceRecords[gateScope]);
                }
                else
                {
                    if (!IsMixedFormula(formula, gateScope, allowSingleAncestor: true)) return false;
                    gate = ConvertMixedFormula(formula.Expression, gateScope);
                }
                if (!gates.TryAdd(to[0].Path, gate)) return false;
                continue;
            }
            if (!assignments.TryAdd(to[0].Path, (null, null))) return false;
            var scope = Array.FindIndex(targetRecords, record => record.LocalPath == Parent(to[0]));
            if (scope < 0)
            {
                if (Parent(to[0]) != target.Fields[0].LocalPath || UsesScopedFunction(formula.Expression)
                    || !FormulaUsesRecord(formula.Expression, source.Fields[0])
                    || (formula.Condition is not null && (UsesScopedFunction(formula.Condition) || !FormulaUsesRecord(formula.Condition, source.Fields[0])))) return false;
                SetFormulaScope(formula.Expression, source.Fields[0]);
                if (formula.Condition is not null) SetFormulaScope(formula.Condition, source.Fields[0]);
                formulas.Add(to[0].Path, (formula, "Current"));
                continue;
            }
            if (!ValidRecordSelectors(formula.Expression, scope)
                || (formula.Condition is not null && !ValidRecordSelectors(formula.Condition, scope))) return false;
            bool UsesRecord(XmlSchemaField record) => FormulaUsesRecord(formula.Expression, record)
                && (formula.Condition is null || FormulaUsesRecord(formula.Condition, record));
            if (!UsesRecord(sourceRecords[scope]) && IsMixedFormula(formula, scope)
                && assignments.TryGetValue(targetRecords[scope].Path, out var repeatAssignment) && repeatAssignment.Source == sourceRecords[scope])
            {
                formulas.Add(to[0].Path, (new(ConvertMixedFormula(formula.Expression, scope),
                    formula.Condition is null ? null : ConvertMixedFormula(formula.Condition, scope)), "Current"));
                continue;
            }
            var formulaScope = "Current";
            if (!UsesRecord(sourceRecords[scope]))
            {
                if (scope == 0 || !UsesRecord(sourceRecords[scope - 1])) return false;
                formulaScope = "Parent";
            }
            var sourceScope = sourceRecords[formulaScope == "Current" ? scope : scope - 1];
            if (formulaScope == "Current"
                && !UsesScopedFunction(formula.Expression) && (formula.Condition is null || !UsesScopedFunction(formula.Condition))
                && (HasSource(formula.Expression) || (formula.Condition is not null && HasSource(formula.Condition))))
                formulaDrivenRecords.Add(targetRecords[scope].Path);
            SetFormulaScope(formula.Expression, sourceScope);
            if (formula.Condition is not null) SetFormulaScope(formula.Condition, sourceScope);
            formulas.Add(to[0].Path, (formula, formulaScope));
        }
        static bool HasSource(ParsedDataFormulaExpression expression)
            => expression.Kind == "Source" || expression.Arguments.Any(HasSource);
        bool IsMixedFormula(BizTalkDirectFormulaGraph.FormulaTarget formula, int scope, bool allowSingleAncestor = false)
        {
            var expressions = formula.Condition is null ? new[] { formula.Expression } : [formula.Expression, formula.Condition];
            if (expressions.Any(UsesScopedFunction)) return false;
            var fields = expressions.SelectMany(SourcePaths).Select(path => source.Fields.SingleOrDefault(field => field.Path == path)).ToArray();
            if (fields.Any(field => field is not { Scalar: true } || MixedScope(field, scope) is null)) return false;
            var scopes = fields.Select(field => MixedScope(field!, scope)).Distinct(StringComparer.Ordinal).ToArray();
            return scopes.Length > 1 || allowSingleAncestor && scopes is ["Root" or "Parent"];
        }
        string? MixedScope(XmlSchemaField field, int scope)
        {
            if (Parent(field) == sourceRecords[scope].LocalPath) return "Current";
            if (scope > 0 && Parent(field) == sourceRecords[scope - 1].LocalPath) return "Parent";
            return Parent(field) == source.Fields[0].LocalPath ? "Root" : null;
        }
        static IEnumerable<string> SourcePaths(ParsedDataFormulaExpression expression)
        {
            if (expression.Kind == "Source") yield return expression.SourcePath!;
            foreach (var argument in expression.Arguments)
                foreach (var path in SourcePaths(argument)) yield return path;
        }
        ParsedDataFormulaExpression ConvertMixedFormula(ParsedDataFormulaExpression expression, int scope)
        {
            var scopes = SourcePaths(expression).Select(path => MixedScope(source.Fields.Single(field => field.Path == path), scope)).Distinct(StringComparer.Ordinal).ToArray();
            if (scopes.Length == 0 || scopes is ["Current"])
            {
                SetFormulaScope(expression, sourceRecords[scope]);
                return expression;
            }
            if (scopes is ["Parent"] or ["Root"])
            {
                var isRoot = scopes[0] == "Root";
                SetFormulaScope(expression, isRoot ? source.Fields[0] : sourceRecords[scope - 1]);
                return new() { Kind = "Function", Function = isRoot ? "RootScope" : "ParentScope", Arguments = [expression] };
            }
            expression.Arguments = expression.Arguments.Select(argument => ConvertMixedFormula(argument, scope)).ToList();
            return expression;
        }
        static bool UsesScopedFunction(ParsedDataFormulaExpression expression)
            => expression.Function is "RecordPosition" or "RecordCount" || expression.Function?.StartsWith("Cumulative", StringComparison.Ordinal) == true
                || expression.Arguments.Any(UsesScopedFunction);
        bool ValidRecordSelectors(ParsedDataFormulaExpression expression, int scope)
        {
            if (expression.Function == "RecordPosition")
                return expression.Arguments.Count == 1 && sourceRecords.Take(scope + 1).Any(record => record.Path == expression.Arguments[0].SourcePath);
            if (expression.Function == "RecordCount")
                return expression.Arguments.Count == 1 && sourceRecords.Take(scope + 1).All(record => record.Path != expression.Arguments[0].SourcePath);
            return expression.Arguments.All(argument => ValidRecordSelectors(argument, scope));
        }
        bool FormulaUsesRecord(ParsedDataFormulaExpression expression, XmlSchemaField record)
        {
            if (expression.Function == "RecordPosition") return true;
            if (expression.Function?.StartsWith("Cumulative", StringComparison.Ordinal) == true)
            {
                var field = source.Fields.SingleOrDefault(item => item.Path == expression.Arguments[0].SourcePath);
                return field is not null && (Parent(field) == record.LocalPath || sourceRecords.Any(child =>
                    Parent(child) == record.LocalPath && Parent(field) == child.LocalPath));
            }
            if (expression.Kind == "Source")
            {
                var field = source.Fields.SingleOrDefault(item => item.Path == expression.SourcePath);
                if (field is null || Parent(field) != record.LocalPath) return false;
            }
            return expression.Arguments.All(argument => FormulaUsesRecord(argument, record));
        }
        void SetFormulaScope(ParsedDataFormulaExpression expression, XmlSchemaField record)
        {
            if (expression.Function?.StartsWith("Cumulative", StringComparison.Ordinal) == true)
            {
                var field = source.Fields.Single(item => item.Path == expression.Arguments[0].SourcePath);
                var child = sourceRecords.SingleOrDefault(item => item.LocalPath == Parent(field) && Parent(item) == record.LocalPath);
                var prefix = child is null ? "" : Escape(Expanded(child, sourceNamespaces)) + "/";
                expression.Arguments[0].SourcePath = "xml:/" + prefix + (IsAttribute(field) ? "@" : "") + Escape(Expanded(field, sourceNamespaces));
                return;
            }
            if (expression.Function == "RecordPosition")
            {
                var index = Array.FindIndex(sourceRecords, record => record.Path == expression.Arguments[0].SourcePath);
                var sourcePrefix = index == 0 ? Escape(Expanded(source.Fields[0], sourceNamespaces)) + "/" : "";
                expression.Arguments[0].SourcePath = "xml:/" + sourcePrefix + Escape(Expanded(sourceRecords[index], sourceNamespaces));
                return;
            }
            if (expression.Kind == "Source")
            {
                var field = source.Fields.Single(item => item.Path == expression.SourcePath);
                expression.SourcePath = "xml:/" + (record == source.Fields[0] ? Escape(Expanded(record, sourceNamespaces)) + "/" : "")
                    + (IsAttribute(field) ? "@" : "") + Escape(Expanded(field, sourceNamespaces));
            }
            foreach (var argument in expression.Arguments) SetFormulaScope(argument, record);
        }
        var inferred = new List<string>();
        for (var index = 0; index < depth; index++)
        {
            if (assignments.TryGetValue(targetRecords[index].Path, out var assignment))
            {
                if (assignment.Source != sourceRecords[index] || inferred.Count > 0) return false;
            }
            else if (formulaDrivenRecords.Contains(targetRecords[index].Path) || target.Fields.Any(field => field.Scalar && Parent(field) == targetRecords[index].LocalPath
                && assignments.TryGetValue(field.Path, out var value) && value.Source is { Scalar: true } sourceField
                && Parent(sourceField) == sourceRecords[index].LocalPath))
                inferred.Add($"{sourceRecords[index].Path} -> {targetRecords[index].Path}");
            else return false;
        }
        if (target.Fields.Skip(1).GroupBy(field => (Parent(field), Expanded(field, targetNamespaces))).Any(group => group.Count() > 1)) return false;
        if (!target.Fields.Any(field => field.Scalar && Parent(field) == targetRecords[^1].LocalPath && assignments.ContainsKey(field.Path))) return false;
        if (depth > 1 && source.Fields.Where(field => field.Scalar && Parent(field) == sourceRecords[0].LocalPath)
            .Any(field => !assignments.Values.Any(assignment => assignment.Source == field))) return false;
        var fixedFields = target.Fields.Skip(1).Where(field => field.HasDefaultOrFixed).ToArray();
        foreach (var field in fixedFields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!assignments.TryAdd(field.Path, (null, field.FixedValue))) return false;
        }
        var omittedRequired = target.Fields.Skip(1).Where(field => field.Scalar && field.RequiredInParent && !assignments.ContainsKey(field.Path)).Select(field => field.Path).ToArray();
        var maps = new ParsedDataFieldMap[depth];
        var outputs = new StructuredXmlElementShape[depth];
        var attached = new bool[depth];
        var rootMap = new ParsedDataMap { CustomFunctions = customFunctions.ToList() };
        var rootShape = new StructuredXmlElementShape { Name = Expanded(target.Fields[0], targetNamespaces) };
        for (var index = 0; index < depth; index++)
        {
            var recordTarget = Expanded(targetRecords[index], targetNamespaces);
            var recordPath = "/" + ParsedDataMapping.Escape(recordTarget);
            var sourcePrefix = index == 0 ? Escape(Expanded(source.Fields[0], sourceNamespaces)) + "/" : "";
            maps[index] = new ParsedDataFieldMap { Kind = "Array", TargetPath = recordPath,
                SourcePath = "xml:/" + sourcePrefix + Escape(Expanded(sourceRecords[index], sourceNamespaces)),
                ItemCondition = gates.GetValueOrDefault(targetRecords[index].Path) };
            outputs[index] = new StructuredXmlElementShape { Name = recordTarget, Path = recordPath, Repeat = true };
            if (index > 0) maps[index - 1].Fields.Add(maps[index]);
        }
        foreach (var targetField in target.Fields.Skip(1).Where(field => field.Scalar))
        {
            if (!assignments.TryGetValue(targetField.Path, out var assignment)) continue;
            var sourceField = assignment.Source;
            var scope = Array.FindIndex(targetRecords, record => record.LocalPath == Parent(targetField));
            if (scope < 0 && Parent(targetField) != target.Fields[0].LocalPath) return false;
            var sourceScope = sourceField is null ? "Current" : scope < 0
                ? Parent(sourceField) == source.Fields[0].LocalPath ? "Current" : null
                : MixedScope(sourceField, scope);
            if (sourceScope is null) return false;
            if (scope >= 0 && !attached[0]) { rootShape.Children.Add(outputs[0]); attached[0] = true; }
            for (var index = 1; index <= scope; index++)
                if (!attached[index]) { outputs[index - 1].Children.Add(outputs[index]); attached[index] = true; }
            var fieldMaps = scope < 0 ? rootMap.Fields : maps[scope].Fields;
            var shape = scope < 0 ? rootShape : outputs[scope];
            var outputName = Expanded(targetField, targetNamespaces);
            var outputPath = "/" + ParsedDataMapping.Escape(outputName);
            var optionalSource = sourceField is not null && !(sourceScope == "Parent" ? sourceField.Required : sourceField.RequiredHere);
            if (formulas.TryGetValue(targetField.Path, out var formula))
            {
                optionalSource = formula.Formula.Condition is not null;
                fieldMaps.Add(new() { Kind = "Formula", TargetPath = outputPath, SourceScope = formula.Scope,
                    Formula = formula.Formula.Expression, FormulaCondition = formula.Formula.Condition });
            }
            else if (sourceField is null)
                fieldMaps.Add(new() { Kind = "Constant", TargetPath = outputPath, ConstantJson = JsonSerializer.Serialize(assignment.Constant!) });
            else
            {
                var path = "xml:/" + (scope < 0 || sourceScope == "Root" ? Escape(Expanded(source.Fields[0], sourceNamespaces)) + "/" : "")
                    + (IsAttribute(sourceField) ? "@" : "") + Escape(Expanded(sourceField, sourceNamespaces));
                ParsedDataFormulaExpression Source() => new() { Kind = "Source", SourcePath = path };
                ParsedDataFormulaExpression Exists() => new() { Kind = "Function", Function = "LogicalExistence", Arguments = [Source()] };
                fieldMaps.Add(new()
                {
                    Kind = "Formula", TargetPath = outputPath, SourceScope = sourceScope,
                    Formula = optionalSource ? Source() : new() { Kind = "Function", Function = "Conditional", Arguments =
                    [Exists(), Source(), new() { Kind = "Constant", Constant = string.Empty }] },
                    FormulaCondition = optionalSource ? Exists() : null
                });
            }
            var missing = optionalSource ? "Omit" : "Error";
            if (IsAttribute(targetField))
                shape.Attributes.Add(new() { Name = outputName, Path = outputPath, Missing = missing });
            else
                shape.Children.Add(new() { Name = outputName, Path = outputPath, Missing = missing, Text = new() { Missing = missing } });
        }
        rootMap.Fields.Add(maps[0]);
        var mapJson = JsonSerializer.Serialize(rootMap, ParsedDataMapping.JsonOptions);
        var shapeJson = JsonSerializer.Serialize(new StructuredXmlShape { Root = rootShape }, ParsedDataMapping.JsonOptions);
        _ = ParsedDataMapping.ReadMap(mapJson);
        _ = StructuredXmlShape.Read(shapeJson);
        var shared = new SharedXmlMappingConversion(mapJson, shapeJson, JsonSerializer.Serialize(sourceSchemas), JsonSerializer.Serialize(targetSchemas),
            Expanded(source.Fields[0], sourceNamespaces), false, false, [SharedMapImportDiagnostics.SharedReview]);
        var warnings = new List<string> { SharedMapImportDiagnostics.ImportReview };
        if (gates.Count > 0) warnings.Add(SharedMapImportDiagnostics.RecordGateWarning(gates.Keys.ToArray()));
        var requiredGates = targetRecords.Where(record => gates.ContainsKey(record.Path) && record.RequiredInParent).Select(record => record.Path).ToArray();
        if (requiredGates.Length > 0) warnings.Add(SharedMapImportDiagnostics.RequiredRecordGateWarning(requiredGates));
        if (fixedFields.Length > 0) warnings.Add(SharedMapImportDiagnostics.FixedValueWarning(fixedFields.Select(field => field.Path).ToArray()));
        warnings.AddRange(ImportWarnings(optionalToRequired, omittedRequired, inferred).Skip(1));
        AddFormulaWarnings(warnings, formulaTargets.Count - gates.Count, usedFids);
        if (loopingCount > 0) warnings.Add(SharedMapImportDiagnostics.LoopingFunctoidWarning(loopingCount));
        if (copyCount > 0) warnings.Add(SharedMapImportDiagnostics.MassCopyWarning(copyCount, copyLinkCount));
        if (usedFids.Contains(474)) warnings.Add(SharedMapImportDiagnostics.IterationWarning);
        if (usedFids.Contains(322)) warnings.Add(SharedMapImportDiagnostics.RecordCountWarning);
        var cumulativeFids = usedFids.Where(fid => fid is >= 324 and <= 328).ToArray();
        if (cumulativeFids.Length > 0) warnings.Add(SharedMapImportDiagnostics.CumulativeWarning(cumulativeFids));
        if (valueMappingFids.Length > 0) warnings.Add(SharedMapImportDiagnostics.ValueMappingWarning(valueMappingFids));
        if (pendingFunctions.Count > 0) warnings.Add(SharedMapImportDiagnostics.ScriptStubWarning(pendingFunctions));
        result = new(shared, warnings, pendingFunctions);
        return true;
    }

    private static void AddFormulaWarnings(List<string> warnings, int targets, int[] fids)
    {
        if (fids.Length == 0) return;
        warnings.Add(SharedMapImportDiagnostics.FunctoidFormulaWarning(targets, fids));
        var unverified = BizTalkDirectFormulaGraph.Unverified(fids);
        if (unverified.Length > 0) warnings.Add(SharedMapImportDiagnostics.UnverifiedFunctoidWarning(unverified));
    }

    private static IReadOnlyList<string> ImportWarnings(IReadOnlyCollection<string> optionalToRequired, IReadOnlyCollection<string>? omittedRequired = null, IReadOnlyCollection<string>? inferred = null, int loopingCount = 0)
    {
        var warnings = new List<string> { SharedMapImportDiagnostics.ImportReview };
        if (inferred is { Count: > 0 }) warnings.Add(SharedMapImportDiagnostics.InferredRepeatWarning(inferred));
        if (omittedRequired is { Count: > 0 }) warnings.Add(SharedMapImportDiagnostics.OmittedRequiredWarning(omittedRequired));
        if (optionalToRequired.Count > 0) warnings.Add(SharedMapImportDiagnostics.OptionalToRequiredWarning(optionalToRequired));
        if (loopingCount > 0) warnings.Add(SharedMapImportDiagnostics.LoopingFunctoidWarning(loopingCount));
        return warnings;
    }

    private static bool TryNormalizeLoopingFunctoid(XElement[] links, IReadOnlyList<XElement> functoids, out XElement[] normalized, out int loopingCount)
    {
        normalized = links;
        loopingCount = 0;
        if (functoids.Count > 7) return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var consumed = new HashSet<XElement>();
        var replacements = new List<XElement>();
        foreach (var functoid in functoids)
        {
            if (!Element(functoid, "Functoid", "FunctoidID", "Functoid-FID", "X-Cell", "Y-Cell", "Label", "Comments", "Functoid-Name")
                || (string?)functoid.Attribute("Functoid-FID") != "424" || functoid.Elements().Count() != 1) return false;
            var id = (string?)functoid.Attribute("FunctoidID");
            if (!int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
                || number.ToString(System.Globalization.CultureInfo.InvariantCulture) != id || !ids.Add(id)) return false;
            var inputs = links.Where(link => (string?)link.Attribute("LinkTo") == id).ToArray();
            var outputs = links.Where(link => (string?)link.Attribute("LinkFrom") == id).ToArray();
            if (inputs.Length != 1 || outputs.Length != 1 || !consumed.Add(inputs[0]) || !consumed.Add(outputs[0])) return false;
            var parameters = functoid.Elements().Single();
            if (!Element(parameters, "Input-Parameters") || parameters.Attributes().Any() || parameters.Elements().Count() != 1) return false;
            var parameter = parameters.Elements().Single();
            if (!Element(parameter, "Parameter", "Type", "Value", "Guid", "linkIndex") || parameter.HasElements
                || (string?)parameter.Attribute("Type") != "link" || (string?)parameter.Attribute("Value") != (string?)inputs[0].Attribute("LinkID")
                || (string?)parameter.Attribute("linkIndex") != "0") return false;
            var direct = new XElement(outputs[0]);
            direct.SetAttributeValue("LinkFrom", (string?)inputs[0].Attribute("LinkFrom"));
            replacements.Add(direct);
        }
        normalized = links.Where(link => !consumed.Contains(link)).Concat(replacements).ToArray();
        loopingCount = functoids.Count;
        return true;
    }

    private static bool TryExpandMassCopies(XElement[] links, IReadOnlyList<XElement> functoids,
        XmlSchemaRoot source, IReadOnlyDictionary<string, string> sourceNamespaces, XmlSchemaRoot target,
        IReadOnlyDictionary<string, string> targetNamespaces, CancellationToken cancellationToken,
        out XElement[] expanded, out int expandedCount)
    {
        expanded = links;
        expandedCount = 0;
        var consumed = new HashSet<XElement>();
        var replacements = new List<XElement>();
        var ids = links.Select(link => (string)link.Attribute("LinkID")!).ToHashSet(StringComparer.Ordinal);
        foreach (var functoid in functoids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Element(functoid, "Functoid", "FunctoidID", "Functoid-FID", "X-Cell", "Y-Cell", "Label", "Comments", "Functoid-Name")
                || functoid.Elements().Count() != 1) return false;
            var id = (string?)functoid.Attribute("FunctoidID");
            if (!int.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
                || number.ToString(System.Globalization.CultureInfo.InvariantCulture) != id) return false;
            var inputs = links.Where(link => (string?)link.Attribute("LinkTo") == id).ToArray();
            var outputs = links.Where(link => (string?)link.Attribute("LinkFrom") == id).ToArray();
            if (inputs.Length != 1 || outputs.Length != 1 || !consumed.Add(inputs[0]) || !consumed.Add(outputs[0])) return false;
            var parameters = functoid.Elements().Single();
            if (!Element(parameters, "Input-Parameters") || parameters.Attributes().Any() || parameters.Elements().Count() != 1) return false;
            var parameter = parameters.Elements().Single();
            if (!Element(parameter, "Parameter", "Type", "Value", "Guid", "linkIndex") || parameter.HasElements
                || (string?)parameter.Attribute("Type") != "link" || (string?)parameter.Attribute("Value") != (string?)inputs[0].Attribute("LinkID")
                || (string?)parameter.Attribute("linkIndex") != "0") return false;
            var from = source.Fields.Skip(1).Where(field => LinkPath(field) == (string?)inputs[0].Attribute("LinkFrom")).ToArray();
            var to = target.Fields.Skip(1).Where(field => LinkPath(field) == (string?)outputs[0].Attribute("LinkTo")).ToArray();
            if (from.Length != 1 || to.Length != 1) return false;
            var pairs = BizTalkMassCopy.Expand(number, source, from[0], sourceNamespaces, target, to[0], targetNamespaces);
            foreach (var (sourceField, targetField) in pairs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var syntheticId = $"__masscopy_{number}_{expandedCount++}";
                if (!ids.Add(syntheticId)) return false;
                replacements.Add(new XElement("Link", new XAttribute("LinkID", syntheticId),
                    new XAttribute("LinkFrom", LinkPath(sourceField)), new XAttribute("LinkTo", LinkPath(targetField))));
            }
        }
        expanded = links.Where(link => !consumed.Contains(link)).Concat(replacements).ToArray();
        return true;
    }

    private static bool SimpleStructuredTree(XmlSchemaRoot root, IReadOnlyDictionary<string, string> namespaces, bool allowRequiredFixed = false, bool allowRepeatingScalars = false)
    {
        if (root.Fields.Count is < 3 or > 65 || root.Fields[0].Scalar || root.Fields[0].Repeating) return false;
        var records = root.Fields.Skip(1).Where(field => !field.Scalar).ToArray();
        if (records.Length == 0 || records.Any(record => record.LocalPath.Count(character => character == '/') is < 2 or > 8
            || (record.LocalPath[..record.LocalPath.LastIndexOf('/')] is var parent && parent != root.Fields[0].LocalPath && !records.Any(item => item.LocalPath == parent)))) return false;
        foreach (var field in root.Fields)
        {
            var segments = field.LocalPath.Split('/');
            var localName = segments[^1];
            if (localName.StartsWith('@')) localName = localName[1..];
            if (!SimpleName.IsMatch(localName) || field.UnsupportedReason is not null
                || (field.HasDefaultOrFixed && !(allowRequiredFixed && field.Scalar && field.RequiredHere && field.FixedValue is not null))
                || field.Nillable || field.GroupRepeating) return false;
            if (field.Scalar && (field.SelfRepeating && !allowRepeatingScalars || segments.Length is < 3 or > 10
                || (segments.Length > 3 && !records.Any(record => field.LocalPath[..field.LocalPath.LastIndexOf('/')] == record.LocalPath)))) return false;
            var name = field.Path.Split('/')[^1];
            if (name.StartsWith('@')) name = name[1..];
            var colon = name.IndexOf(':');
            if (colon >= 0 && (!namespaces.TryGetValue(name[..colon], out var uri) || !SimpleNamespace.IsMatch(uri))) return false;
        }
        return root.Fields.Select(field => field.LocalPath).Distinct(StringComparer.Ordinal).Count() == root.Fields.Count;
    }

    private static bool SimpleRepeatTree(XmlSchemaRoot root, IReadOnlyDictionary<string, string> namespaces, int depth, bool allowRequiredFixed = false, bool allowRepeatingScalars = false)
    {
        if (root.Fields.Count < depth + 2 || root.Fields.Count > 65 || root.Fields[0].Scalar || root.Fields[0].Repeating) return false;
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
            var localName = segments[^1];
            if (localName.StartsWith('@')) localName = localName[1..];
            if (!SimpleName.IsMatch(localName) || field.UnsupportedReason is not null
                || (field.HasDefaultOrFixed && !(allowRequiredFixed && field.Scalar && field.RequiredHere && field.FixedValue is not null))
                || field.Nillable || field.GroupRepeating) return false;
            if (field.Scalar && (field.SelfRepeating && !allowRepeatingScalars || (field.LocalPath[..field.LocalPath.LastIndexOf('/')] != root.Fields[0].LocalPath
                && !records.Any(record => field.LocalPath[..field.LocalPath.LastIndexOf('/')] == record.LocalPath)))) return false;
            var name = field.Path.Split('/')[^1];
            if (name.StartsWith('@')) name = name[1..];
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

    private static bool SimpleTree(XmlSchemaRoot root, IReadOnlyDictionary<string, string> namespaces, bool allowRequiredFixed = false, bool allowRepeatingScalars = false)
    {
        if (root.Fields.Count is < 2 or > 65 || root.Fields[0].Scalar || root.Fields[0].UnsupportedReason is not null
            || root.Fields[0].Nillable || root.Fields[0].HasDefaultOrFixed || root.Fields[0].Repeating) return false;
        foreach (var field in root.Fields)
        {
            var segments = field.LocalPath.Split('/');
            var localName = segments[^1];
            if (localName.StartsWith('@')) localName = localName[1..];
            if (segments.Length is < 2 or > 3 || !SimpleName.IsMatch(localName) || field.UnsupportedReason is not null
                || (field.HasDefaultOrFixed && !(allowRequiredFixed && field.Scalar && field.RequiredHere && field.FixedValue is not null))
                || field.Nillable || (field.Repeating && !(allowRepeatingScalars && field.Scalar && field.SelfRepeating)) || field.GroupRepeating) return false;
            if (field != root.Fields[0] && (!field.Scalar || segments.Length != 3)) return false;
            var pathName = field.Path.Split('/')[^1];
            if (pathName.StartsWith('@')) pathName = pathName[1..];
            var colon = pathName.IndexOf(':');
            if (colon >= 0 && (!namespaces.TryGetValue(pathName[..colon], out var uri) || !SimpleNamespace.IsMatch(uri))) return false;
        }
        return root.Fields.Select(field => field.LocalPath).Distinct(StringComparer.Ordinal).Count() == root.Fields.Count;
    }

    private static bool IsRootCreationLink(XElement link, XmlSchemaRoot source, XmlSchemaRoot target)
    {
        if ((string?)link.Attribute("LinkTo") != LinkPath(target.Fields[0])) return false;
        var matches = source.Fields.Where(field => LinkPath(field) == (string?)link.Attribute("LinkFrom")).ToArray();
        if (matches.Length != 1 || matches[0].Scalar || matches[0].UnsupportedReason is not null || matches[0].HasDefaultOrFixed) return false;
        var record = matches[0];
        return record == source.Fields[0] || record.Required && !record.Repeating && !record.SelfRepeating
            && !record.Path.Contains("/(", StringComparison.Ordinal);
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
