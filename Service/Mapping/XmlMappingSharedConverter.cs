using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Mulse.CompatibilityPack.Mapping;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

public static class XmlMappingSharedConverter
{
    private sealed record PathSegment(XName Name, bool Attribute);
    private sealed record RepeatScope(IReadOnlyList<PathSegment> SourcePath, IReadOnlyList<PathSegment> TargetPath, ParsedDataFieldMap Map)
    {
        public RepeatScope? Parent { get; set; }
    }
    private sealed class OutputElement(XName name)
    {
        public XName Name { get; } = name;
        public bool HasValue { get; set; }
        public bool Repeat { get; set; }
        public bool EmitEmpty { get; set; }
        public string Missing { get; set; } = "Error";
        public string ValueMissing { get; set; } = "Error";
        public List<OutputElement> Elements { get; } = [];
        public List<OutputAttribute> Attributes { get; } = [];
    }
    private sealed record OutputAttribute(XName Name, string ValuePath, string Missing);

    public static SharedXmlMappingConversion Convert(string mappingJson, IReadOnlyList<string> sourceSchemas,
        IReadOnlyList<string> targetSchemas, CancellationToken cancellationToken = default, bool allowStubs = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(mappingJson) || mappingJson.Length > 1_048_576)
            throw new ArgumentException("Legacy XML mapping JSON is required and must not exceed 1 MiB characters.");
        XmlMappingDefinition legacy;
        try
        {
            legacy = JsonSerializer.Deserialize<XmlMappingDefinition>(mappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
            }) ?? throw new ArgumentException("Legacy XML mapping JSON must be an object.");
        }
        catch (JsonException exception) { throw new ArgumentException($"Invalid legacy XML mapping JSON: {exception.Message}", exception); }
        if (legacy.Version is not (1 or 2) || legacy.Fields is null || legacy.Namespaces is null
            || legacy.SourceSchemas is null || legacy.TargetSchemas is null || legacy.Repeats is null
            || legacy.RecordConditions is null || legacy.CustomFunctions is null)
            throw new ArgumentException("Legacy XML mapping has unsupported versions or null collections.");
        if (legacy.Fields.Any(field => field is null || field.Operations is null))
            throw new ArgumentException("Legacy XML mapping contains a null field or operations collection; no partial shared map was produced.");

        _ = new Mulse.CompatibilityPack.XmlMappingEngine(mappingJson, allowStubs: allowStubs);
        var sources = sourceSchemas.Count > 0 ? sourceSchemas : legacy.SourceSchemas;
        var targets = targetSchemas.Count > 0 ? targetSchemas : legacy.TargetSchemas;
        if (sources.Count == 0 || targets.Count == 0)
            throw new ArgumentException("Supply source and target XSD bundles to convert an XML mapping into the shared engine.");
        var sourceTree = XmlSchemaInspector.Analyze(sources, cancellationToken);
        var targetTree = XmlSchemaInspector.Analyze(targets, cancellationToken);
        var declaredSourceRoot = legacy.SourceRoot is null ? null : ResolveName(legacy.SourceRoot, legacy.Namespaces);
        var inferredSourceRoot = legacy.Fields.Where(field => !string.IsNullOrEmpty(field.SourcePath))
            .Select(field => ParsePath(field.SourcePath, legacy.Namespaces, absolute: true)[0].Name).FirstOrDefault();
        var sourceRoot = SelectRoot(sourceTree, declaredSourceRoot ?? inferredSourceRoot, "source");
        var targetRootName = ResolveName(legacy.TargetRoot, legacy.Namespaces);
        var targetRoot = SelectRoot(targetTree, targetRootName, "target");
        var sourceRootName = ExpandSchemaPath(sourceRoot.Fields[0].Path, sourceTree.Namespaces).Single().Name;
        var targetSchemaRootName = ExpandSchemaPath(targetRoot.Fields[0].Path, targetTree.Namespaces).Single().Name;
        if (targetRootName != targetSchemaRootName)
            throw new ArgumentException("The legacy target root does not match the selected target schema root.");

        var convertedFields = new List<ParsedDataFieldMap>();
        var output = new OutputElement(targetSchemaRootName);
        var repeatScopes = new List<RepeatScope>();
        foreach (var repeatDefinition in legacy.Repeats)
        {
            var repeatSourcePath = ParsePath(repeatDefinition.SourcePath, legacy.Namespaces, absolute: true);
            var repeatTargetPath = ParsePath(repeatDefinition.TargetPath, legacy.Namespaces, absolute: false);
            if (repeatSourcePath.Count < 2 || repeatSourcePath[0].Name != sourceRootName || repeatSourcePath.Any(segment => segment.Attribute)
                || repeatTargetPath.Count == 0 || repeatTargetPath.Any(segment => segment.Attribute))
                throw new ArgumentException("Shared conversion requires repeated source and target paths to identify nested record elements below their roots.");
            var sourceRecord = FindSchemaField(sourceRoot, sourceTree.Namespaces, repeatSourcePath, "repeat source");
            var targetRecord = FindSchemaField(targetRoot, targetTree.Namespaces, [new(targetSchemaRootName, false), .. repeatTargetPath], "repeat target");
            if (sourceRecord.Scalar || !sourceRecord.SelfRepeating || sourceRecord.UnsupportedReason is not null
                || targetRecord.Scalar || !targetRecord.SelfRepeating || targetRecord.UnsupportedReason is not null)
                throw new ArgumentException("Each repeated source and target must be supported locally repeating records; no partial shared map was produced.");
            var repeatJsonPath = Pointer(repeatTargetPath.Select(segment => JsonName(segment.Name)));
            var repeatMap = new ParsedDataFieldMap { Kind = "Array", SourcePath = StructuredPath(repeatSourcePath), TargetPath = repeatJsonPath };
            repeatScopes.Add(new(repeatSourcePath, repeatTargetPath, repeatMap));
        }
        foreach (var scope in repeatScopes)
        {
            scope.Parent = repeatScopes
                .Where(candidate => !ReferenceEquals(candidate, scope)
                    && IsPathPrefix(candidate.SourcePath, scope.SourcePath)
                    && IsPathPrefix(candidate.TargetPath, scope.TargetPath))
                .OrderByDescending(candidate => candidate.SourcePath.Count)
                .FirstOrDefault();
            if (scope.Parent is null)
            {
                if (scope.SourcePath.Count != 2 || scope.TargetPath.Count != 1)
                    throw new ArgumentException("Nested repeats must be directly inside a paired repeated source and target record; no partial shared map was produced.");
            }
            else
            {
                if (scope.SourcePath.Count != scope.Parent.SourcePath.Count + 1
                    || scope.TargetPath.Count != scope.Parent.TargetPath.Count + 1)
                    throw new ArgumentException("Nested repeats must be direct children of their paired parent records; no partial shared map was produced.");
                scope.Map.SourcePath = StructuredPath(scope.SourcePath.Skip(scope.Parent.SourcePath.Count));
                scope.Map.TargetPath = Pointer(scope.TargetPath.Skip(scope.Parent.TargetPath.Count).Select(segment => JsonName(segment.Name)));
                scope.Parent.Map.Fields.Add(scope.Map);
            }
        }
        foreach (var field in legacy.Fields)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (field.Constant is not null && !string.IsNullOrEmpty(field.SourcePath))
                throw new ArgumentException($"Legacy field '{field.TargetPath}' specifies both a source and a constant.");
            var targetPath = ParsePath(field.TargetPath, legacy.Namespaces, absolute: false);
            var repeatScope = repeatScopes
                .Where(scope => targetPath.Count > scope.TargetPath.Count && IsPathPrefix(scope.TargetPath, targetPath))
                .OrderByDescending(scope => scope.TargetPath.Count)
                .FirstOrDefault();
            var isRepeatedField = repeatScope is not null;
            var targetSchemaField = FindSchemaField(targetRoot, targetTree.Namespaces, [new(targetSchemaRootName, false), .. targetPath], "target");
            RequireSupportedScalar(targetSchemaField, "target");
            if (repeatScope is not null)
            {
                for (var length = repeatScope.TargetPath.Count + 1; length < targetPath.Count; length++)
                {
                    var nestedTargetRecord = FindSchemaField(targetRoot, targetTree.Namespaces,
                        [new(targetSchemaRootName, false), .. targetPath.Take(length)], "repeated target parent");
                    if (nestedTargetRecord.SelfRepeating || nestedTargetRecord.UnsupportedReason is not null)
                        throw new ArgumentException($"Target '{field.TargetPath}' passes through a repeating or unsupported nested target record.");
                }
            }
            if ((targetSchemaField.Repeating && !isRepeatedField) || (isRepeatedField && targetSchemaField.SelfRepeating))
                throw new ArgumentException($"Repeating target '{targetSchemaField.Path}' is outside the supported independent-record conversion scope.");
            var targetJsonSegments = targetPath.Select(segment => JsonName(segment.Name)).ToArray();
            var targetPointer = Pointer(targetJsonSegments);
            var mappedTargetPointer = repeatScope is not null ? Pointer(targetJsonSegments.Skip(repeatScope.TargetPath.Count)) : targetPointer;
            var fieldMappings = repeatScope?.Map.Fields ?? convertedFields;
            var omitWhenMissing = field.Condition is not null
                || (!string.IsNullOrWhiteSpace(field.SourcePath) && field.MissingValueBehavior == MissingXmlValueBehavior.Omit);
            var targetNode = AddOutputPath(output, targetPath, targetJsonSegments, targetPointer, omitWhenMissing);

            if (field.Expression is not null)
            {
                var sourceBasePath = repeatScope?.SourcePath;
                var formulaSourceScope = "Current";
                var activeRepeatScopes = repeatScope is null ? null : repeatScopes
                    .Where(scope => IsPathPrefix(scope.TargetPath, repeatScope.TargetPath)).OrderBy(scope => scope.TargetPath.Count).ToArray();
                var formulaExpression = field.Expression;
                var conditionExpression = field.Condition;
                var mixedScope = false;
                if (isRepeatedField)
                {
                    formulaExpression = ExpandCustomFunctionsForScopeAnalysis(formulaExpression, legacy.CustomFunctions);
                    if (conditionExpression is not null)
                        conditionExpression = ExpandCustomFunctionsForScopeAnalysis(conditionExpression, legacy.CustomFunctions);
                    if (ContainsUnsupportedRepeatFormula(formulaExpression, legacy.CustomFunctions, activeRepeatScopes!, legacy.Namespaces)
                        || (conditionExpression is not null && ContainsUnsupportedRepeatFormula(conditionExpression, legacy.CustomFunctions, activeRepeatScopes!, legacy.Namespaces)))
                        throw new ArgumentException($"Formula field '{field.TargetPath}' uses a source-reading custom function or unsupported record-scoped function inside a repeat; no partial shared map was produced.");
                    var scopedExpressions = conditionExpression is null ? new[] { formulaExpression } : [formulaExpression, conditionExpression];
                    mixedScope = IsSupportedMixedFormula(scopedExpressions, activeRepeatScopes!, sourceRoot, sourceTree.Namespaces, legacy.Namespaces);
                    if (mixedScope) sourceBasePath = activeRepeatScopes![^1].SourcePath;
                    else (sourceBasePath, formulaSourceScope) = ResolveFormulaSourceScope(scopedExpressions, activeRepeatScopes!, legacy.Namespaces);
                }
                ValidateFormulaSources(formulaExpression, sourceRoot, sourceTree.Namespaces, legacy.Namespaces, mixedScope ? null : sourceBasePath, activeRepeatScopes);
                if (conditionExpression is not null) ValidateFormulaSources(conditionExpression, sourceRoot, sourceTree.Namespaces, legacy.Namespaces, mixedScope ? null : sourceBasePath, activeRepeatScopes);
                ParsedDataFormulaExpression ConvertFieldFormula(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression)
                    => mixedScope ? ConvertMixedFormula(expression, legacy.Namespaces, activeRepeatScopes!)
                        : ConvertFormula(expression, legacy.Namespaces, sourceBasePath, isRepeatedField ? repeatScopes : null);
                fieldMappings.Add(new()
                {
                    Kind = "Formula", TargetPath = mappedTargetPointer, SourceScope = formulaSourceScope,
                    Formula = ConvertFieldFormula(formulaExpression),
                    FormulaCondition = conditionExpression is null ? null : ConvertFieldFormula(conditionExpression),
                    TransformChain = ConvertOperations(field.Operations)
                });
                if (!targetPath[^1].Attribute)
                {
                    targetNode.HasValue = true;
                    targetNode.Missing = field.Condition is null ? "Error" : "Omit";
                    targetNode.ValueMissing = field.Condition is null ? "Error" : "Omit";
                }
                continue;
            }

            if (field.Constant is not null)
            {
                fieldMappings.Add(new() { Kind = "Constant", TargetPath = mappedTargetPointer, ConstantJson = JsonSerializer.Serialize(field.Constant), TransformChain = ConvertOperations(field.Operations) });
                if (!targetPath[^1].Attribute) targetNode.HasValue = true;
                continue;
            }
            if (string.IsNullOrWhiteSpace(field.SourcePath))
                throw new ArgumentException($"Legacy field '{field.TargetPath}' has neither a source nor a constant.");
            var sourcePath = ParsePath(field.SourcePath, legacy.Namespaces, absolute: true);
            IReadOnlyList<PathSegment>? sourceBase = null;
            var sourceScope = "Current";
            if (repeatScope is not null)
            {
                var activeScopes = repeatScopes.Where(scope => IsPathPrefix(scope.TargetPath, repeatScope.TargetPath)).OrderBy(scope => scope.TargetPath.Count).ToArray();
                sourceScope = MixedFormulaScope(sourcePath, activeScopes)
                    ?? throw new ArgumentException($"Source '{field.SourcePath}' is not a direct scalar field of its mapped repeat, immediate parent or root record.");
                sourceBase = sourceScope switch { "Current" => repeatScope.SourcePath, "Parent" => activeScopes[^2].SourcePath, _ => null };
            }
            var sourceSchemaField = FindSchemaField(sourceRoot, sourceTree.Namespaces, sourcePath, "source");
            RequireSupportedScalar(sourceSchemaField, "source");
            var repeatsAtSource = repeatScope is not null ? sourceSchemaField.SelfRepeating : sourceSchemaField.Repeating;
            if ((repeatsAtSource && !field.FirstOccurrence) || sourceSchemaField.Nillable || sourceSchemaField.HasDefaultOrFixed)
                throw new ArgumentException($"Source '{field.SourcePath}' repeats without first-occurrence selection, is nillable, or has a schema default/fixed value; its legacy selection semantics cannot yet be preserved by shared conversion.");
            var sourceRequired = repeatScope is not null && sourceScope != "Root" ? sourceSchemaField.RequiredHere : sourceSchemaField.Required;
            if (field.MissingValueBehavior == MissingXmlValueBehavior.Error && (!legacy.ValidateSource || !sourceRequired))
                throw new ArgumentException($"Source '{field.SourcePath}' is not guaranteed present by enabled source-schema validation, so the legacy error-on-missing behavior cannot be guaranteed by the shared runtime.");
            if (field.MissingValueBehavior == MissingXmlValueBehavior.Default && field.DefaultValue is null)
                throw new ArgumentException($"Legacy field '{field.TargetPath}' has no missing-value default.");

            var scopedSourcePath = sourceBase is not null ? sourcePath.Skip(sourceBase.Count).ToArray() : sourcePath;
            var structuredPath = StructuredPath(scopedSourcePath);
            if (field.FirstOccurrence)
            {
                fieldMappings.Add(new()
                {
                    Kind = "Field", SourcePath = structuredPath, TargetPath = mappedTargetPointer, SourceScope = sourceScope, FirstOccurrence = true,
                    FirstElementStringValue = !scopedSourcePath[^1].Attribute,
                    Missing = field.MissingValueBehavior.ToString(),
                    DefaultJson = field.MissingValueBehavior == MissingXmlValueBehavior.Default ? JsonSerializer.Serialize(field.DefaultValue) : "null",
                    TransformChain = ConvertOperations(field.Operations)
                });
            }
            else
            {
                var formula = new ParsedDataFormulaExpression { Kind = "Source", SourcePath = structuredPath };
                var shared = new ParsedDataFieldMap { Kind = "Formula", TargetPath = mappedTargetPointer, SourceScope = sourceScope, Formula = formula, TransformChain = ConvertOperations(field.Operations) };
                if (field.MissingValueBehavior == MissingXmlValueBehavior.Omit)
                    shared.FormulaCondition = new() { Kind = "Function", Function = "LogicalExistence", Arguments = [new() { Kind = "Source", SourcePath = structuredPath }] };
                else if (field.MissingValueBehavior == MissingXmlValueBehavior.Default)
                    shared.Formula = new()
                    {
                        Kind = "Function", Function = "Conditional", Arguments =
                        [
                            new() { Kind = "Function", Function = "LogicalExistence", Arguments = [new() { Kind = "Source", SourcePath = structuredPath }] },
                            formula, new() { Kind = "Constant", Constant = field.DefaultValue }
                        ]
                    };
                fieldMappings.Add(shared);
            }
            if (!targetPath[^1].Attribute)
            {
                targetNode.HasValue = true;
                targetNode.Missing = omitWhenMissing ? "Omit" : "Error";
                targetNode.ValueMissing = omitWhenMissing ? "Omit" : "Error";
            }
        }

        foreach (var recordCondition in legacy.RecordConditions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var targetPath = ParsePath(recordCondition.TargetPath, legacy.Namespaces, absolute: false);
            var condition = ExpandCustomFunctionsForScopeAnalysis(recordCondition.Condition!, legacy.CustomFunctions);
            var repeatScope = repeatScopes.SingleOrDefault(scope => scope.TargetPath.SequenceEqual(targetPath));
            if (repeatScope is not null && recordCondition.AnySourcePath is { } anySourcePathText)
            {
                var anySourcePath = ParsePath(anySourcePathText, legacy.Namespaces, absolute: true);
                IReadOnlyList<PathSegment>? selectorBasePath;
                if (anySourcePath.Count == repeatScope.SourcePath.Count + 1 && IsPathPrefix(repeatScope.SourcePath, anySourcePath))
                    selectorBasePath = repeatScope.SourcePath;
                else if (repeatScope.Parent is null && repeatScope.SourcePath.Count == 2 && repeatScope.TargetPath.Count == 1
                    && anySourcePath.Count == 2 && anySourcePath[0].Name == sourceRootName)
                {
                    selectorBasePath = null;
                    repeatScope.Map.SourcePath = StructuredPath(repeatScope.SourcePath);
                    repeatScope.Map.SourceScope = "Root";
                }
                else
                    throw new ArgumentException($"AnySourcePath gate '{recordCondition.TargetPath}' must select a direct child repeat of the target's source record, or a root-level repeat paired with a top-level target; no partial shared map was produced.");
                repeatScope.Map.ItemCondition = ConvertAnySourceCondition(condition, anySourcePathText, sourceRoot, sourceRootName,
                    sourceTree.Namespaces, legacy.Namespaces, repeatScopes, selectorBasePath);
                continue;
            }
            if (repeatScope is not null && recordCondition.AnySourcePath is null)
            {
                var activeRepeatScopes = repeatScopes.Where(scope => IsPathPrefix(scope.TargetPath, repeatScope.TargetPath))
                    .OrderBy(scope => scope.TargetPath.Count).ToArray();
                if (ContainsUnsupportedRepeatFormula(condition, legacy.CustomFunctions, activeRepeatScopes, legacy.Namespaces))
                    throw new ArgumentException($"Record condition '{recordCondition.TargetPath}' uses a source-reading custom function or unsupported record-scoped function inside a repeat; no partial shared map was produced.");
                var mixedScope = IsSupportedMixedFormula([condition], activeRepeatScopes, sourceRoot, sourceTree.Namespaces, legacy.Namespaces, allowSingleAncestor: true);
                ValidateFormulaSources(condition, sourceRoot, sourceTree.Namespaces, legacy.Namespaces, mixedScope ? null : repeatScope.SourcePath, activeRepeatScopes);
                repeatScope.Map.ItemCondition = mixedScope ? ConvertMixedFormula(condition, legacy.Namespaces, activeRepeatScopes)
                    : ConvertFormula(condition, legacy.Namespaces, repeatScope.SourcePath, activeRepeatScopes);
                continue;
            }

            var enclosingRepeat = repeatScopes.Where(scope => scope.TargetPath.Count < targetPath.Count && IsPathPrefix(scope.TargetPath, targetPath))
                .OrderByDescending(scope => scope.TargetPath.Count).FirstOrDefault();
            if (enclosingRepeat is not null && recordCondition.AnySourcePath is null)
            {
                if (repeatScopes.Any(scope => IsPathPrefix(targetPath, scope.TargetPath)))
                    throw new ArgumentException($"Record condition '{recordCondition.TargetPath}' cannot gate a nested repeat; no partial shared map was produced.");
                var activeRepeatScopes = repeatScopes.Where(scope => IsPathPrefix(scope.TargetPath, enclosingRepeat.TargetPath))
                    .OrderBy(scope => scope.TargetPath.Count).ToArray();
                if (ContainsUnsupportedRepeatFormula(condition, legacy.CustomFunctions, activeRepeatScopes, legacy.Namespaces))
                    throw new ArgumentException($"Record condition '{recordCondition.TargetPath}' uses an unsupported record-scoped function inside a repeat; no partial shared map was produced.");
                var formulaSourcePaths = FormulaSourcePaths(condition).Select(path => ParsePath(path, legacy.Namespaces, absolute: true)).ToArray();
                if (formulaSourcePaths.Any(path => path.Count < enclosingRepeat.SourcePath.Count || !IsPathPrefix(enclosingRepeat.SourcePath, path)))
                    throw new ArgumentException($"Record condition '{recordCondition.TargetPath}' reads outside its active source record; no partial shared map was produced.");
                var nestedTargetRecord = FindSchemaField(targetRoot, targetTree.Namespaces,
                    [new(targetSchemaRootName, false), .. targetPath], "record-condition target");
                if (nestedTargetRecord.Scalar || nestedTargetRecord.SelfRepeating || nestedTargetRecord.UnsupportedReason is not null)
                    throw new ArgumentException($"Record condition target '{recordCondition.TargetPath}' must be a supported, nonrepeating record; no partial shared map was produced.");
                ValidateFormulaSources(condition, sourceRoot, sourceTree.Namespaces, legacy.Namespaces, enclosingRepeat.SourcePath, activeRepeatScopes);
                var nestedFormulaCondition = ConvertFormula(condition, legacy.Namespaces, enclosingRepeat.SourcePath, activeRepeatScopes);
                var nestedTargetPointer = Pointer(targetPath.Skip(enclosingRepeat.TargetPath.Count).Select(segment => JsonName(segment.Name)));
                EnsureOutputContainer(output, targetPath, recordCondition.TargetPath, repeatScopes);
                var fieldMappings = enclosingRepeat.Map.Fields;
                var nestedChildren = fieldMappings.Where(field => field.TargetPath.StartsWith(nestedTargetPointer + "/", StringComparison.Ordinal)).ToList();
                fieldMappings.RemoveAll(field => field.TargetPath.StartsWith(nestedTargetPointer + "/", StringComparison.Ordinal));
                foreach (var child in nestedChildren) child.TargetPath = child.TargetPath[nestedTargetPointer.Length..];
                fieldMappings.Add(new()
                {
                    Kind = "Object", SourcePath = string.Empty, TargetPath = nestedTargetPointer, Missing = "Omit",
                    FormulaCondition = nestedFormulaCondition, Fields = nestedChildren
                });
                continue;
            }

            if (targetPath[^1].Attribute || repeatScope is not null
                || repeatScopes.Any(scope => IsPathPrefix(targetPath, scope.TargetPath) || IsPathPrefix(scope.TargetPath, targetPath)))
                throw new ArgumentException($"Record condition '{recordCondition.TargetPath}' is converted only for a nonrepeating target record outside every repeat scope; no partial shared map was produced.");
            var targetRecord = FindSchemaField(targetRoot, targetTree.Namespaces, [new(targetSchemaRootName, false), .. targetPath], "record-condition target");
            if (targetRecord.Scalar || targetRecord.SelfRepeating || targetRecord.UnsupportedReason is not null)
                throw new ArgumentException($"Record condition target '{recordCondition.TargetPath}' must be a supported, nonrepeating record; no partial shared map was produced.");

            ParsedDataFormulaExpression formulaCondition;
            if (recordCondition.AnySourcePath is { } rootAnySourcePathText)
                formulaCondition = ConvertAnySourceCondition(condition, rootAnySourcePathText, sourceRoot, sourceRootName,
                    sourceTree.Namespaces, legacy.Namespaces, repeatScopes);
            else
            {
                ValidateFormulaSources(condition, sourceRoot, sourceTree.Namespaces, legacy.Namespaces);
                formulaCondition = ConvertFormula(condition, legacy.Namespaces);
            }

            var targetPointer = Pointer(targetPath.Select(segment => JsonName(segment.Name)));
            EnsureOutputContainer(output, targetPath, recordCondition.TargetPath, repeatScopes);
            var children = convertedFields.Where(field => field.TargetPath.StartsWith(targetPointer + "/", StringComparison.Ordinal)).ToList();
            convertedFields.RemoveAll(field => field.TargetPath.StartsWith(targetPointer + "/", StringComparison.Ordinal));
            foreach (var child in children) child.TargetPath = child.TargetPath[targetPointer.Length..];
            convertedFields.Add(new()
            {
                Kind = "Object", SourcePath = string.Empty, TargetPath = targetPointer, Missing = "Omit",
                FormulaCondition = formulaCondition, Fields = children
            });
        }

        foreach (var containerPathText in legacy.OutputContainers ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var containerPath = ParsePath(containerPathText, legacy.Namespaces, absolute: false);
            if (containerPath.Any(segment => segment.Attribute))
                throw new ArgumentException($"Output container '{containerPathText}' must identify elements, not attributes.");
            var containerSchemaField = FindSchemaField(targetRoot, targetTree.Namespaces,
                [new(targetSchemaRootName, false), .. containerPath], "output container");
            if (containerSchemaField.UnsupportedReason is not null || containerSchemaField.SelfRepeating
                && !repeatScopes.Any(scope => scope.TargetPath.SequenceEqual(containerPath)))
                throw new ArgumentException($"Output container '{containerPathText}' uses an unsupported or independently repeating schema path; no partial shared map was produced.");
            if (repeatScopes.Any(scope => scope.TargetPath.SequenceEqual(containerPath)))
                continue;
            EnsureOutputContainer(output, containerPath, containerPathText, repeatScopes);
        }
        foreach (var recordCondition in legacy.RecordConditions)
        {
            var targetPath = ParsePath(recordCondition.TargetPath, legacy.Namespaces, absolute: false);
            if (!repeatScopes.Any(scope => scope.TargetPath.SequenceEqual(targetPath)))
            {
                var targetNode = FindOutputPath(output, targetPath);
                targetNode.Missing = "Omit";
                targetNode.EmitEmpty = false;
            }
        }

        foreach (var scope in repeatScopes)
            FindOutputPath(output, scope.TargetPath).Repeat = true;
        convertedFields.AddRange(repeatScopes.Where(scope => scope.Parent is null).Select(scope => scope.Map));
        var customFunctions = legacy.CustomFunctions.Select(function => new ParsedDataFormulaFunction
        {
            Name = function.Name,
            Description = function.Description,
            Parameters = function.Parameters.Select(parameter => new ParsedDataFormulaParameter { Name = parameter.Name, Description = parameter.Description }).ToList(),
            Body = function.Body is null ? null : ConvertFormula(function.Body, legacy.Namespaces),
            OriginalSource = function.OriginalSource,
            OriginalSourceLanguage = function.OriginalSourceLanguage,
            Usages = function.Usages.ToList()
        }).ToList();
        foreach (var function in legacy.CustomFunctions.Where(function => function.Body is not null))
            ValidateFormulaSources(function.Body!, sourceRoot, sourceTree.Namespaces, legacy.Namespaces);
        var map = new ParsedDataMap { Fields = convertedFields, CustomFunctions = customFunctions };
        var mapJson = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        _ = ParsedDataMapping.ReadMap(mapJson);
        var shape = new StructuredXmlShape { Root = BuildShape(output, "", root: true) };
        var warnings = new[]
        {
            SharedMapImportDiagnostics.SharedReview
        };
        return new(mapJson, JsonSerializer.Serialize(shape, ParsedDataMapping.JsonOptions),
            JsonSerializer.Serialize(sources), JsonSerializer.Serialize(targets), legacy.SourceRoot is null ? null : ExpandedName(sourceRootName),
            legacy.ValidateSource, legacy.ValidateTarget, warnings);
    }

    private static XmlSchemaRoot SelectRoot(XmlSchemaTree tree, XName? expected, string side)
    {
        var candidates = tree.Roots.Where(root =>
        {
            var segments = ExpandSchemaPath(root.Fields[0].Path, tree.Namespaces);
            return segments.Count == 1 && (expected is null || segments[0].Name == expected);
        }).ToArray();
        return candidates.Length == 1 ? candidates[0]
            : throw new ArgumentException($"The {side} root must match exactly one supplied XSD global element; found {candidates.Length}.");
    }

    private static OutputElement AddOutputPath(OutputElement root, IReadOnlyList<PathSegment> path, IReadOnlyList<string> jsonSegments, string valuePath, bool omitWhenMissing)
    {
        var current = root;
        for (var index = 0; index < path.Count; index++)
        {
            var segment = path[index];
            if (segment.Attribute)
            {
                if (index != path.Count - 1) throw new ArgumentException("XML attributes can only be the final target path segment.");
                if (current.Attributes.Any(existing => existing.Name == segment.Name)) throw new ArgumentException($"Duplicate target attribute '{segment.Name}'.");
                current.Attributes.Add(new(segment.Name, valuePath, omitWhenMissing ? "Omit" : "Error"));
                return current;
            }
            var child = current.Elements.FirstOrDefault(existing => existing.Name == segment.Name);
            if (child is null) { child = new(segment.Name); current.Elements.Add(child); }
            current = child;
        }
        if (current.HasValue || current.Elements.Count > 0 || current.Attributes.Count > 0)
            throw new ArgumentException($"Target '{string.Join("/", jsonSegments)}' overlaps another target.");
        return current;
    }

    private static OutputElement FindOutputPath(OutputElement root, IReadOnlyList<PathSegment> path)
    {
        var current = root;
        foreach (var segment in path)
            current = current.Elements.FirstOrDefault(existing => existing.Name == segment.Name)
                ?? throw new ArgumentException($"Repeated target '{string.Join("/", path.Select(segment => ExpandedName(segment.Name)))}' has no mapped fields or explicit output container.");
        return current;
    }

    private static void EnsureOutputContainer(OutputElement root, IReadOnlyList<PathSegment> path, string sourcePath,
        IReadOnlyList<RepeatScope> repeatScopes)
    {
        var current = root;
        for (var index = 0; index < path.Count; index++)
        {
            if (current.HasValue) throw new ArgumentException($"Output container '{sourcePath}' overlaps a scalar target.");
            var segment = path[index];
            var child = current.Elements.FirstOrDefault(existing => existing.Name == segment.Name);
            if (child is null) { child = new(segment.Name); current.Elements.Add(child); }
            current = child;
            var currentPath = path.Take(index + 1).ToArray();
            if (!repeatScopes.Any(scope => scope.TargetPath.SequenceEqual(currentPath)))
                current.EmitEmpty = true;
        }
        if (current.HasValue) throw new ArgumentException($"Output container '{sourcePath}' overlaps a scalar target.");
    }

    private static StructuredXmlElementShape BuildShape(OutputElement element, string path, bool root = false, string parentPath = "")
    {
        var fullPath = parentPath + path;
        var result = new StructuredXmlElementShape { Name = ExpandedName(element.Name), Path = path, Repeat = element.Repeat, EmitEmpty = element.EmitEmpty, Missing = element.Missing };
        foreach (var attribute in element.Attributes)
            result.Attributes.Add(new() { Name = ExpandedName(attribute.Name), Path = RelativePointer(attribute.ValuePath, fullPath), Missing = attribute.Missing });
        if (element.HasValue && !root) result.Text = new() { Path = "", Missing = element.ValueMissing };
        foreach (var child in element.Elements)
            result.Children.Add(BuildShape(child, Pointer([JsonName(child.Name)]), parentPath: fullPath));
        return result;
    }

    private static string RelativePointer(string fullPath, string parentPath)
    {
        if (parentPath.Length == 0) return fullPath;
        return fullPath.StartsWith(parentPath + "/", StringComparison.Ordinal) ? fullPath[parentPath.Length..]
            : throw new ArgumentException("Target attribute path is outside its parent output scope.");
    }

    private static XmlSchemaField FindSchemaField(XmlSchemaRoot root, IReadOnlyDictionary<string, string> namespaces,
        IReadOnlyList<PathSegment> expected, string side)
    {
        var matches = root.Fields.Where(field => ExpandSchemaPath(field.Path, namespaces).SequenceEqual(expected)).ToArray();
        return matches.Length == 1 ? matches[0] : throw new ArgumentException($"The {side} path does not identify exactly one supplied schema field; found {matches.Length}.");
    }

    private static void RequireSupportedScalar(XmlSchemaField field, string side)
    {
        if (!field.Scalar || field.UnsupportedReason is not null)
            throw new ArgumentException($"The {side} field '{field.Path}' is not a supported scalar: {field.UnsupportedReason ?? "record paths require repeat conversion"}.");
    }

    private static void ValidateFormulaSources(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression, XmlSchemaRoot sourceRoot,
        IReadOnlyDictionary<string, string> schemaNamespaces, IReadOnlyDictionary<string, string> mappingNamespaces,
        IReadOnlyList<PathSegment>? sourceBasePath = null, IReadOnlyList<RepeatScope>? repeatScopes = null)
    {
        if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordPosition && repeatScopes is not null)
        {
            if (!HasEnclosingRepeatPosition(expression, repeatScopes, mappingNamespaces))
                throw new ArgumentException("RecordPosition must reference an enclosing repeat record.");
            return;
        }
        if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordCount)
        {
            ValidateFormulaSources(expression.Arguments[0], sourceRoot, schemaNamespaces, mappingNamespaces, null, repeatScopes);
            return;
        }
        if (expression.Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source)
        {
            var path = ParsePath(expression.SourcePath ?? string.Empty, mappingNamespaces, absolute: true);
            var rootName = ExpandSchemaPath(sourceRoot.Fields[0].Path, schemaNamespaces).Single().Name;
            if (path[0].Name != rootName)
                throw new ArgumentException($"Formula source '{expression.SourcePath}' is outside the selected source schema root.");
            if (sourceBasePath is not null && (path.Count < sourceBasePath.Count || !IsPathPrefix(sourceBasePath, path)))
                throw new ArgumentException($"Formula source '{expression.SourcePath}' is outside its selected repeat scope.");
            var field = FindSchemaField(sourceRoot, schemaNamespaces, path, "formula source");
            if (field.UnsupportedReason is not null)
                throw new ArgumentException($"Formula source '{expression.SourcePath}' uses an unsupported schema path: {field.UnsupportedReason}.");
        }
        foreach (var argument in expression.Arguments)
            ValidateFormulaSources(argument, sourceRoot, schemaNamespaces, mappingNamespaces, sourceBasePath, repeatScopes);
    }

    private static ParsedDataFormulaExpression ConvertAnySourceCondition(Mulse.CompatibilityPack.Mapping.XmlValueExpression condition,
        string anySourcePathText, XmlSchemaRoot sourceRoot, XName sourceRootName, IReadOnlyDictionary<string, string> schemaNamespaces,
        IReadOnlyDictionary<string, string> mappingNamespaces, IReadOnlyList<RepeatScope> repeatScopes,
        IReadOnlyList<PathSegment>? selectorBasePath = null)
    {
        var anySourcePath = ParsePath(anySourcePathText, mappingNamespaces, absolute: true);
        IReadOnlyList<PathSegment> expectedPrefix = selectorBasePath ?? new[] { new PathSegment(sourceRootName, false) };
        if (anySourcePath.Count != expectedPrefix.Count + 1 || !IsPathPrefix(expectedPrefix, anySourcePath)
            || anySourcePath[0].Name != sourceRootName || anySourcePath.Any(segment => segment.Attribute))
            throw new ArgumentException($"AnySourcePath '{anySourcePathText}' must identify a directly repeating record in its selected source scope; no partial shared map was produced.");
        var sourceRecord = FindSchemaField(sourceRoot, schemaNamespaces, anySourcePath, "AnySourcePath");
        if (sourceRecord.Scalar || !sourceRecord.SelfRepeating || sourceRecord.UnsupportedReason is not null)
            throw new ArgumentException($"AnySourcePath '{anySourcePathText}' must identify a supported repeating record; no partial shared map was produced.");
        if (ContainsRecordScopedFormulaFunction(condition) || !FormulaSourcesDescendFrom(condition, anySourcePath, mappingNamespaces)
            || !FormulaSourcesAreScalarWithin(condition, anySourcePath, sourceRoot, schemaNamespaces, mappingNamespaces))
            throw new ArgumentException($"AnySourcePath condition must read only scalar values below its selected record; no partial shared map was produced.");
        ValidateFormulaSources(condition, sourceRoot, schemaNamespaces, mappingNamespaces);
        return new()
        {
            Kind = "Function",
            Function = "AnyRecord",
            Arguments =
            [
                ConvertFormula(new() { Kind = Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source, SourcePath = anySourcePathText },
                    mappingNamespaces, selectorBasePath),
                ConvertFormula(condition, mappingNamespaces, anySourcePath)
            ]
        };
    }

    private static bool FormulaSourcesAreScalarWithin(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<PathSegment> ancestor, XmlSchemaRoot sourceRoot, IReadOnlyDictionary<string, string> schemaNamespaces,
        IReadOnlyDictionary<string, string> mappingNamespaces)
    {
        if (expression.Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source)
        {
            var path = ParsePath(expression.SourcePath ?? string.Empty, mappingNamespaces, absolute: true);
            if (path.Count <= ancestor.Count || !IsPathPrefix(ancestor, path)) return false;
            XmlSchemaField? field = null;
            for (var length = ancestor.Count + 1; length <= path.Count; length++)
            {
                field = FindSchemaField(sourceRoot, schemaNamespaces, path.Take(length).ToArray(), "AnySourcePath condition");
                if (field.SelfRepeating || field.UnsupportedReason is not null) return false;
            }
            return field is { Scalar: true, UnsupportedReason: null };
        }
        return expression.Arguments.All(argument => FormulaSourcesAreScalarWithin(argument, ancestor, sourceRoot, schemaNamespaces, mappingNamespaces));
    }

    private static bool ContainsRecordScopedFormulaFunction(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression)
        => expression.Function is Mulse.CompatibilityPack.Mapping.XmlMappingFunction.AnyRecord
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordPosition
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordCount
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.IndexValue
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeSum
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeAverage
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeMin
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeMax
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeConcat
            || expression.Arguments.Any(ContainsRecordScopedFormulaFunction);

    private static bool ContainsUnsupportedRepeatFormula(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<Mulse.CompatibilityPack.Mapping.XmlCustomFunctionDefinition> customFunctions,
        IReadOnlyList<RepeatScope> repeatScopes, IReadOnlyDictionary<string, string> namespaces)
    {
        if (expression.Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Custom)
        {
            var definition = customFunctions.FirstOrDefault(function => function.Name == expression.Name);
            if (definition?.Body is null)
                return expression.Arguments.Any(argument => ContainsUnsupportedRepeatFormula(argument, customFunctions, repeatScopes, namespaces));
            return ContainsUnsupportedRepeatFormula(ExpandCustomFunctionsForScopeAnalysis(expression, customFunctions), customFunctions, repeatScopes, namespaces);
        }
        if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordPosition
            && !HasEnclosingRepeatPosition(expression, repeatScopes, namespaces)) return true;
        if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordCount
            && !HasSupportedRepeatCountSelector(expression, repeatScopes, namespaces)) return true;
        if (expression.Function is Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeSum or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeAverage
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeMin or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeMax
            or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeConcat
            && !HasSupportedRepeatCumulativeSelector(expression, repeatScopes, namespaces)) return true;
        if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.IndexValue
            && !HasSupportedRepeatIndexValue(expression, repeatScopes, namespaces)) return true;
        return expression.Arguments.Any(argument => ContainsUnsupportedRepeatFormula(argument, customFunctions, repeatScopes, namespaces));
    }

    private static Mulse.CompatibilityPack.Mapping.XmlValueExpression ExpandCustomFunctionsForScopeAnalysis(
        Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<Mulse.CompatibilityPack.Mapping.XmlCustomFunctionDefinition> customFunctions)
    {
        var active = new HashSet<string>(StringComparer.Ordinal);
        var expandedNodes = 0;
        return Expand(expression, new Dictionary<string, Mulse.CompatibilityPack.Mapping.XmlValueExpression>(StringComparer.Ordinal), 1);

        Mulse.CompatibilityPack.Mapping.XmlValueExpression Expand(Mulse.CompatibilityPack.Mapping.XmlValueExpression current,
            IReadOnlyDictionary<string, Mulse.CompatibilityPack.Mapping.XmlValueExpression> parameters, int depth)
        {
            if (depth > 64 || ++expandedNodes > 512)
                throw new ArgumentException("Custom formula expansion exceeds supported analysis limits; no partial shared map was produced.");
            if (current.Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Parameter)
            {
                if (!parameters.TryGetValue(current.Name ?? string.Empty, out var bound))
                    throw new ArgumentException($"Custom formula references an unbound parameter '${current.Name}'; no partial shared map was produced.");
                expandedNodes += CountNodes(bound) - 1;
                if (expandedNodes > 512)
                    throw new ArgumentException("Custom formula expansion exceeds supported analysis limits; no partial shared map was produced.");
                return bound;
            }
            var arguments = current.Arguments.Select(argument => Expand(argument, parameters, depth + 1)).ToList();
            if (current.Kind != Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Custom)
                return current with { Arguments = arguments };
            var definition = customFunctions.FirstOrDefault(function => function.Name == current.Name)
                ?? throw new ArgumentException($"Custom formula '{current.Name}' has no definition; no partial shared map was produced.");
            if (arguments.Count != definition.Parameters.Count)
                throw new ArgumentException($"Custom formula '{definition.Name}' has an invalid argument count; no partial shared map was produced.");
            if (definition.Body is null) return current with { Arguments = arguments };
            if (!active.Add(definition.Name))
                throw new ArgumentException($"Custom formula '{current.Name}' cannot be expanded within the shared conversion limits; no partial shared map was produced.");
            try
            {
                var bindings = definition.Parameters.Zip(arguments).ToDictionary(pair => pair.First.Name, pair => pair.Second, StringComparer.Ordinal);
                return Expand(definition.Body, bindings, depth + 1);
            }
            finally { active.Remove(definition.Name); }
        }

        static int CountNodes(Mulse.CompatibilityPack.Mapping.XmlValueExpression current)
            => 1 + current.Arguments.Sum(CountNodes);
    }

    private static bool IsSupportedMixedFormula(IReadOnlyList<Mulse.CompatibilityPack.Mapping.XmlValueExpression> expressions,
        IReadOnlyList<RepeatScope> repeatScopes, XmlSchemaRoot sourceRoot, IReadOnlyDictionary<string, string> schemaNamespaces,
        IReadOnlyDictionary<string, string> mappingNamespaces, bool allowSingleAncestor = false)
    {
        if (expressions.Any(ContainsRecordScopedFormulaFunction)) return false;
        var paths = expressions.SelectMany(FormulaSourcePaths).Select(path => ParsePath(path, mappingNamespaces, absolute: true)).ToArray();
        var scopes = paths.Select(path => MixedFormulaScope(path, repeatScopes)).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Any(scope => scope is null) || !(scopes.Length > 1 || allowSingleAncestor && scopes is ["Root" or "Parent"])) return false;
        return paths.All(path =>
        {
            var field = FindSchemaField(sourceRoot, schemaNamespaces, path, "formula source");
            return field.Scalar && !field.SelfRepeating && field.UnsupportedReason is null;
        });
    }

    private static string? MixedFormulaScope(IReadOnlyList<PathSegment> path, IReadOnlyList<RepeatScope> repeatScopes)
    {
        var current = repeatScopes[^1].SourcePath;
        if (path.Count == current.Count + 1 && IsPathPrefix(current, path)) return "Current";
        if (repeatScopes.Count > 1)
        {
            var parent = repeatScopes[^2].SourcePath;
            if (path.Count == parent.Count + 1 && IsPathPrefix(parent, path)) return "Parent";
        }
        return path.Count == 2 ? "Root" : null;
    }

    private static ParsedDataFormulaExpression ConvertMixedFormula(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyDictionary<string, string> namespaces, IReadOnlyList<RepeatScope> repeatScopes)
    {
        var scopes = FormulaSourcePaths(expression).Select(path => MixedFormulaScope(ParsePath(path, namespaces, absolute: true), repeatScopes)).Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0 || scopes is ["Current"]) return ConvertFormula(expression, namespaces, repeatScopes[^1].SourcePath);
        if (scopes is ["Parent"])
            return new() { Kind = "Function", Function = "ParentScope", Arguments = [ConvertFormula(expression, namespaces, repeatScopes[^2].SourcePath)] };
        if (scopes is ["Root"])
            return new() { Kind = "Function", Function = "RootScope", Arguments = [ConvertFormula(expression, namespaces)] };
        var result = ConvertFormula(expression with { Arguments = [] }, namespaces, repeatScopes[^1].SourcePath);
        result.Arguments = expression.Arguments.Select(argument => ConvertMixedFormula(argument, namespaces, repeatScopes)).ToList();
        return result;
    }

    private static (IReadOnlyList<PathSegment>? SourceBasePath, string SourceScope) ResolveFormulaSourceScope(
        IReadOnlyList<Mulse.CompatibilityPack.Mapping.XmlValueExpression> expressions, IReadOnlyList<RepeatScope> repeatScopes,
        IReadOnlyDictionary<string, string> namespaces)
    {
        var paths = expressions.SelectMany(FormulaSourcePaths).Select(path => ParsePath(path, namespaces, absolute: true)).ToArray();
        if (paths.Length == 0) return (repeatScopes[^1].SourcePath, "Current");

        var current = repeatScopes[^1].SourcePath;
        if (paths.All(path => path.Count >= current.Count && IsPathPrefix(current, path)))
            return (current, "Current");

        if (repeatScopes.Count > 1)
        {
            var parent = repeatScopes[^2].SourcePath;
            if (paths.All(path => path.Count >= parent.Count && IsPathPrefix(parent, path))
                && paths.All(path => path.Count < current.Count || !IsPathPrefix(current, path)))
                return (parent, "Parent");
        }
        else if (paths.All(path => path.Count < current.Count || !IsPathPrefix(current, path)))
        {
            return (null, "Parent");
        }

        if (paths.All(path => !repeatScopes.Any(scope => IsPathPrefix(scope.SourcePath, path))))
            return (null, "Root");

        throw new ArgumentException("A repeated formula reads across multiple repeat scopes that the shared formula field cannot preserve with one source scope; no partial shared map was produced.");
    }

    private static IEnumerable<string> FormulaSourcePaths(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression)
    {
        if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordPosition) yield break;
        if (expression.Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source)
            yield return expression.SourcePath!;
        foreach (var argument in expression.Arguments)
            foreach (var path in FormulaSourcePaths(argument)) yield return path;
    }

    private static bool HasEnclosingRepeatPosition(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<RepeatScope> repeatScopes, IReadOnlyDictionary<string, string> namespaces)
    {
        if (expression.Arguments.Count != 1 || expression.Arguments[0].Kind != Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source)
            return false;
        var path = ParsePath(expression.Arguments[0].SourcePath ?? string.Empty, namespaces, absolute: true);
        return repeatScopes.Any(scope => scope.SourcePath.SequenceEqual(path));
    }

    private static bool HasSupportedRepeatCountSelector(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<RepeatScope> repeatScopes, IReadOnlyDictionary<string, string> namespaces)
    {
        if (expression.Arguments.Count != 1 || expression.Arguments[0].Kind != Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source
            || repeatScopes.Count == 0) return false;
        var path = ParsePath(expression.Arguments[0].SourcePath ?? string.Empty, namespaces, absolute: true);
        return !repeatScopes.Any(scope => scope.SourcePath.SequenceEqual(path));
    }

    private static bool HasSupportedRepeatCumulativeSelector(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<RepeatScope> repeatScopes, IReadOnlyDictionary<string, string> namespaces)
    {
        if (repeatScopes.Count == 0 || expression.Arguments.Count is < 1 or > 3
            || expression.Arguments[0].Kind != Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source) return false;
        var anchorPath = ParsePath(expression.Arguments[0].SourcePath ?? string.Empty, namespaces, absolute: true);
        var activeRecord = repeatScopes.Any(scope => scope.SourcePath.SequenceEqual(anchorPath));
        var currentDescendant = IsRepeatDescendantSelector(anchorPath, repeatScopes);
        var parentDescendant = repeatScopes.Count > 1
            && anchorPath.Count > repeatScopes[^2].SourcePath.Count
            && IsPathPrefix(repeatScopes[^2].SourcePath, anchorPath)
            && !IsPathPrefix(repeatScopes[^1].SourcePath, anchorPath);
        var outsideActiveRepeats = !repeatScopes.Any(scope => IsPathPrefix(scope.SourcePath, anchorPath));
        return !activeRecord && (currentDescendant || parentDescendant || outsideActiveRepeats)
            && expression.Arguments.Skip(1).All(argument => FormulaSourcesDescendFrom(argument, anchorPath, namespaces));
    }

    private static bool HasSupportedRepeatIndexValue(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<RepeatScope> repeatScopes, IReadOnlyDictionary<string, string> namespaces)
    {
        if (expression.Arguments.Count < 3 || expression.Arguments.Count % 2 == 0
            || expression.Arguments[0].Kind != Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source || repeatScopes.Count == 0) return false;
        var valuePath = ParsePath(expression.Arguments[0].SourcePath ?? string.Empty, namespaces, absolute: true);
        IReadOnlyList<PathSegment> previousLevel;
        if (IsRepeatDescendantSelector(valuePath, repeatScopes))
            previousLevel = repeatScopes[^1].SourcePath;
        else if (repeatScopes.Count > 1 && valuePath.Count > repeatScopes[^2].SourcePath.Count
            && IsPathPrefix(repeatScopes[^2].SourcePath, valuePath) && !IsPathPrefix(repeatScopes[^1].SourcePath, valuePath))
            previousLevel = repeatScopes[^2].SourcePath;
        else if (!repeatScopes.Any(scope => IsPathPrefix(scope.SourcePath, valuePath)))
            previousLevel = [];
        else return false;
        for (var position = 1; position < expression.Arguments.Count; position += 2)
        {
            if (expression.Arguments[position].Kind != Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source) return false;
            var levelPath = ParsePath(expression.Arguments[position].SourcePath ?? string.Empty, namespaces, absolute: true);
            if (levelPath.Count <= previousLevel.Count || !IsPathPrefix(previousLevel, levelPath) || !IsPathPrefix(levelPath, valuePath)) return false;
            previousLevel = levelPath;
        }
        return true;
    }

    private static bool IsRepeatDescendantSelector(IReadOnlyList<PathSegment> path, IReadOnlyList<RepeatScope> repeatScopes)
    {
        var currentRepeat = repeatScopes[^1];
        return path.Count > currentRepeat.SourcePath.Count && IsPathPrefix(currentRepeat.SourcePath, path)
            && !repeatScopes.Any(scope => scope.SourcePath.SequenceEqual(path));
    }

    private static bool FormulaSourcesDescendFrom(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyList<PathSegment> ancestor, IReadOnlyDictionary<string, string> namespaces)
    {
        if (expression.Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source)
        {
            var path = ParsePath(expression.SourcePath ?? string.Empty, namespaces, absolute: true);
            return path.Count > ancestor.Count && IsPathPrefix(ancestor, path);
        }
        return expression.Arguments.All(argument => FormulaSourcesDescendFrom(argument, ancestor, namespaces));
    }

    private static List<ParsedDataTransformStep> ConvertOperations(IReadOnlyList<Mulse.CompatibilityPack.Mapping.XmlStringOperation> operations)
        => operations.Select(operation =>
        {
            var transform = operation.Kind switch
            {
                Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.NormalizeWhitespace => "normalize-whitespace",
                Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.UppercaseAscii => "string-upper-ascii",
                Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.LowercaseAscii => "string-lower-ascii",
                Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Prefix or Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Suffix => "string-concat",
                _ => throw new ArgumentException($"Unsupported legacy string operation '{operation.Kind}'.")
            };
            var inputs = new List<ParsedDataTransformInput>();
            if (operation.Kind == Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Prefix)
                inputs.Add(new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize(operation.Argument) });
            inputs.Add(new() { Kind = "Previous" });
            if (operation.Kind == Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Suffix)
                inputs.Add(new() { Kind = "Constant", ConstantJson = JsonSerializer.Serialize(operation.Argument) });
            return new ParsedDataTransformStep
            {
                Module = Mulse.Modules.BuiltIn.Transform.ScalarStringMathTransformModule.ModuleId,
                Settings = new() { ["operation"] = transform },
                Inputs = inputs
            };
        }).ToList();

    private static ParsedDataFormulaExpression ConvertFormula(Mulse.CompatibilityPack.Mapping.XmlValueExpression expression,
        IReadOnlyDictionary<string, string> namespaces, IReadOnlyList<PathSegment>? sourceBasePath = null,
        IReadOnlyList<RepeatScope>? repeatScopes = null)
    {
        var result = new ParsedDataFormulaExpression { Name = expression.Name, Constant = expression.Constant };
        switch (expression.Kind)
        {
            case Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source:
                result.Kind = "Source";
                var sourcePath = ParsePath(expression.SourcePath ?? string.Empty, namespaces, absolute: true);
                if (sourceBasePath is not null)
                    sourcePath = sourcePath.Skip(sourceBasePath.Count).ToArray();
                result.SourcePath = StructuredPath(sourcePath);
                break;
            case Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Constant:
                result.Kind = "Constant";
                break;
            case Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Function:
                result.Kind = "Function";
                result.Function = expression.Function?.ToString();
                if (expression.Function == Mulse.CompatibilityPack.Mapping.XmlMappingFunction.RecordPosition && repeatScopes is not null)
                {
                    var repeatPath = ParsePath(expression.Arguments[0].SourcePath ?? string.Empty, namespaces, absolute: true);
                    var repeatScope = repeatScopes.Single(scope => scope.SourcePath.SequenceEqual(repeatPath));
                    result.Arguments = [new() { Kind = "Source", SourcePath = repeatScope.Map.SourcePath }];
                }
                else if (expression.Function is Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeSum
                    or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeAverage or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeMin
                    or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeMax or Mulse.CompatibilityPack.Mapping.XmlMappingFunction.CumulativeConcat
                    && expression.Arguments.Count is 2 or 3 && expression.Arguments[0].Kind == Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Source)
                {
                    var anchorPath = ParsePath(expression.Arguments[0].SourcePath ?? string.Empty, namespaces, absolute: true);
                    result.Arguments = [ConvertFormula(expression.Arguments[0], namespaces, sourceBasePath, repeatScopes),
                        .. expression.Arguments.Skip(1).Select(argument => ConvertFormula(argument, namespaces, anchorPath, repeatScopes))];
                }
                else result.Arguments = expression.Arguments.Select(argument => ConvertFormula(argument, namespaces, sourceBasePath, repeatScopes)).ToList();
                break;
            case Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Custom:
                result.Kind = "Custom";
                result.Arguments = expression.Arguments.Select(argument => ConvertFormula(argument, namespaces, sourceBasePath, repeatScopes)).ToList();
                break;
            case Mulse.CompatibilityPack.Mapping.XmlValueExpressionKind.Parameter:
                result.Kind = "Parameter";
                break;
            default:
                throw new ArgumentException($"Unsupported legacy formula expression kind '{expression.Kind}'.");
        }
        return result;
    }

    private static bool IsPathPrefix(IReadOnlyList<PathSegment> prefix, IReadOnlyList<PathSegment> path)
        => prefix.Count <= path.Count && prefix.SequenceEqual(path.Take(prefix.Count));

    private static IReadOnlyList<PathSegment> ExpandSchemaPath(string path, IReadOnlyDictionary<string, string> namespaces)
        => ParsePath(path, namespaces, absolute: true);

    private static IReadOnlyList<PathSegment> ParsePath(string path, IReadOnlyDictionary<string, string> namespaces, bool absolute)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096)
            throw new ArgumentException("XML mapping paths must be non-empty and at most 4,096 characters.");
        if (absolute != path.StartsWith("/", StringComparison.Ordinal))
            throw new ArgumentException(absolute ? "Source paths must be absolute." : "Target paths must be relative to the target root.");
        var rawSegments = (absolute ? path[1..] : path).Split('/');
        if (rawSegments.Length > 32 || rawSegments.Any(string.IsNullOrEmpty))
            throw new ArgumentException($"XML path '{path}' has an empty segment or exceeds 32 levels.");
        var result = new List<PathSegment>(rawSegments.Length);
        for (var index = 0; index < rawSegments.Length; index++)
        {
            var raw = rawSegments[index];
            var attribute = raw.StartsWith('@');
            var name = attribute ? raw[1..] : raw;
            if (name == "text()") throw new ArgumentException("Text-node selectors are not schema path names.");
            if (attribute && (index != rawSegments.Length - 1 || (absolute && index == 0)))
                throw new ArgumentException("An attribute may only be the final path segment below the source root.");
            result.Add(new(ResolveName(name, namespaces), attribute));
        }
        return result;
    }

    private static XName ResolveName(string name, IReadOnlyDictionary<string, string> namespaces)
    {
        var colon = name.IndexOf(':');
        var prefix = colon < 0 ? null : name[..colon];
        var local = colon < 0 ? name : name[(colon + 1)..];
        try
        {
            XmlConvert.VerifyNCName(local);
            if (prefix is null) return XName.Get(local);
            XmlConvert.VerifyNCName(prefix);
            if (prefix == "xml") return XName.Get(local, XNamespace.Xml.NamespaceName);
            if (!namespaces.TryGetValue(prefix, out var uri) || string.IsNullOrWhiteSpace(uri))
                throw new ArgumentException($"XML path prefix '{prefix}' has no namespace binding.");
            return XName.Get(local, uri);
        }
        catch (XmlException exception) { throw new ArgumentException($"Invalid XML path name '{name}'.", exception); }
    }

    private static string StructuredPath(IEnumerable<PathSegment> segments)
        => "xml:/" + string.Join("/", segments.Select(segment => (segment.Attribute ? "@" : "") + EscapeSegment(ExpandedName(segment.Name))));

    private static string ExpandedName(XName name) => name.NamespaceName.Length == 0 ? name.LocalName : "{" + name.NamespaceName + "}" + name.LocalName;
    private static string JsonName(XName name) => ExpandedName(name);
    private static string EscapeSegment(string value) => value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    private static string Pointer(IEnumerable<string> segments) => string.Concat(segments.Select(segment => "/" + ParsedDataMapping.Escape(segment)));
}
