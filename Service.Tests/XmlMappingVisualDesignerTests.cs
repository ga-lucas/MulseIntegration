using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Mapping;

namespace Service.Tests;

public sealed class XmlMappingVisualDesignerTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    internal static XmlSchemaTreeViewModel Tree(string schema)
        => JsonSerializer.Deserialize<XmlSchemaTreeViewModel>(JsonSerializer.Serialize(XmlSchemaInspector.Analyze([schema]), Options), Options)!;
    internal static XmlSchemaSelectionViewModel Select(XmlSchemaTreeViewModel tree, string localPath)
    {
        var root = tree.Roots.Single();
        return new(root, root.Fields.Single(field => field.LocalPath == localPath), tree.Namespaces);
    }

    [Fact]
    public void Graph_ResolvesNamespaceAliasesAndRetainsHierarchyAttributesAndUnsupportedFields()
    {
        var map = new XmlMappingViewModel
        {
            Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" }, TargetRoot = "t:Result",
            Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "Number" }, new() { SourcePath = "/s:Order/@code", TargetPath = "@code" }]
        };
        var sources = XmlMappingGraph.Nodes(map, Tree(NativeMapImportTests.SourceXsd), true);
        var id = Assert.Single(sources, node => node.Key == XmlMappingGraph.Key("/s:Order/s:Id", map.Namespaces));
        Assert.Equal(1, id.Depth);
        Assert.True(id.CanConnect);
        Assert.True(id.Mapped);
        Assert.NotNull(id.Selection);
        Assert.False(sources.Single(node => node.Path.EndsWith(":Item", StringComparison.Ordinal)).CanConnect);
        Assert.False(sources[0].CanConnect);
        Assert.Contains(sources, node => node.Path.EndsWith("/@code", StringComparison.Ordinal) && node.CanConnect);
        var targets = XmlMappingGraph.Nodes(map, Tree(NativeMapImportTests.TargetXsd), false);
        Assert.Single(targets, node => node.Key == XmlMappingGraph.Key("/t:Result/Number", map.Namespaces));
        Assert.NotEqual(XmlMappingGraph.Key("/t:Result/Number", map.Namespaces), XmlMappingGraph.Key("/t:Result/t:Number", map.Namespaces));
        Assert.NotEqual(XmlMappingGraph.Key("/s:Order/@code", map.Namespaces), XmlMappingGraph.Key("/s:Order/code", map.Namespaces));
        Assert.Equal(XmlMappingGraph.Key("", map.Namespaces), XmlMappingGraph.Key(null, map.Namespaces));
        var reordered = new XmlMappingViewModel
        {
            Fields = [new() { SourcePath = "/Input/A/First" }, new() { SourcePath = "/Input/B/Value" }, new() { SourcePath = "/Input/A/Last" }]
        };
        Assert.Equal(new[] { "/Input", "/Input/A", "/Input/A/First", "/Input/A/Last", "/Input/B", "/Input/B/Value" },
            XmlMappingGraph.Nodes(reordered, null, true).Select(node => node.Path));
    }

    [Fact]
    public void FixtureHints_RejectStaleOwnerInvalidEvidenceAndSchemaPrecedenceWithoutReplacingHints()
    {
        var map = new XmlMappingViewModel();
        var visual = new XmlMappingVisualDesigner { Map = map };
        var existing = XmlMappingGraph.InferTree("<In><Id/></In>", map.Namespaces, out _)!;
        SetField(visual, "_inferredSource", existing);
        Assert.Contains("changed", visual.InferFixtureHints(new XmlMappingViewModel(), "<In/>", true));
        Assert.NotNull(visual.InferFixtureHints(map, "<broken", true));
        Assert.Contains("limited", visual.InferFixtureHints(map, new string('x', XmlMappingGraph.MaxSampleCharacters + 1), true));
        Assert.Same(existing, GetField(visual, "_inferredSource"));
        visual.SourceTree = Tree(NativeMapImportTests.SourceXsd);
        Assert.Contains("XSD takes precedence", visual.InferFixtureHints(map, "<In/>", true));
        Assert.Same(existing, GetField(visual, "_inferredSource"));
        Assert.Empty(map.Fields);
    }

    [Fact]
    public void SharedTree_RejectsAmbiguousDisplayedNamespacePaths()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:schema" xmlns="urn:schema" elementFormDefault="qualified"><xs:element name="Order"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var tree = Tree(schema);
        var field = Assert.Single(tree.Roots.Single().Fields, candidate => candidate.Scalar);
        var prefix = Assert.Single(tree.Namespaces, entry => entry.Value == "urn:schema").Key;
        var map = new XmlMappingViewModel { Namespaces = new() { [prefix] = "urn:different" }, Fields = [new() { SourcePath = field.Path, TargetPath = "Id" }] };
        var nodes = XmlMappingGraph.Nodes(map, tree, true);
        Assert.Equal(2, nodes.Count(node => node.Path == field.Path));
        var visual = new XmlMappingVisualDesigner { Map = map, SourceTree = tree };
        var details = (IReadOnlyDictionary<string, TreeMappingNodeDetails>)Invoke(visual, "NodeDetails", nodes)!;
        Assert.Equal("namespace conflict", details[field.Path].Summary);
        Assert.Contains("cannot be selected", details[field.Path].Description);
        Invoke(visual, "SelectTreeSource", field.Path);
        Assert.Null(GetField(visual, "_source"));
        Assert.Contains("conflicting namespace", (string)GetField(visual, "_error")!);
        Assert.Single(map.Fields);
    }

    [Fact]
    public void Graph_ReportsRequiredUnmappedCardinalityNamespaceAndSearchCollapseStates()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:tree" xmlns="urn:tree" elementFormDefault="qualified"><xs:element name="Order"><xs:complexType><xs:sequence><xs:element name="RequiredId" type="xs:string"/><xs:element name="Optional" type="xs:string" minOccurs="0"/><xs:element name="Tags" type="xs:string" minOccurs="0" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var tree = Tree(schema);
        var required = tree.Roots.Single().Fields.Single(field => field.LocalPath.EndsWith("/RequiredId", StringComparison.Ordinal));
        var repeated = tree.Roots.Single().Fields.Single(field => field.LocalPath.EndsWith("/Tags", StringComparison.Ordinal));
        var prefix = tree.Namespaces.Single(entry => entry.Value == "urn:tree").Key;
        var map = new XmlMappingViewModel
        {
            Namespaces = new() { [prefix] = "urn:tree" },
            Fields = [new() { SourcePath = required.Path, TargetPath = "Id" }]
        };
        var nodes = XmlMappingGraph.Nodes(map, tree, true);
        var requiredNode = Assert.Single(nodes, node => node.Key == XmlMappingGraph.Key(required.Path, map.Namespaces));
        var repeatedNode = Assert.Single(nodes, node => node.Key == XmlMappingGraph.Key(repeated.Path, map.Namespaces));
        Assert.True(requiredNode.Required);
        Assert.True(requiredNode.Mapped);
        Assert.Equal("1..1", requiredNode.Cardinality);
        Assert.Contains("urn:tree", XmlMappingGraph.NamespaceCue(requiredNode, map.Namespaces));
        Assert.False(repeatedNode.Mapped);
        Assert.Equal("0..*", repeatedNode.Cardinality);
        Assert.False(repeatedNode.CanConnect);

        var root = Assert.Single(nodes, node => node.Depth == 0);
        Assert.Equal(new[] { root.Path }, XmlMappingGraph.VisibleNodes(nodes, null, new HashSet<string> { root.Key }).Select(node => node.Path));
        var search = XmlMappingGraph.VisibleNodes(nodes, "RequiredId", new HashSet<string> { root.Key });
        Assert.Contains(search, node => node.Path == root.Path);
        Assert.Contains(search, node => node.Path == required.Path);
        Assert.DoesNotContain(search, node => node.Path == repeated.Path);
    }

    [Fact]
    public async Task SchemaRepeatCreation_ReviewsCreatesConnectsAndUndoesFirstRecordScope()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Row" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var source = Tree(sourceSchema);
        var target = Tree(targetSchema);
        var records = new XmlSchemaFieldPairViewModel(Select(source, "/In/Item"), Select(target, "/Out/Row"));
        var before = JsonSerializer.Serialize(new XmlMappingViewModel(), Options);
        var editor = new XmlMappingEditor { Value = before };
        Invoke(editor, "OnParametersSet");
        var map = (XmlMappingViewModel)GetField(editor, "_map")!;
        Assert.True(XmlMappingGraph.CanCreateRepeat(map, records.Source, records.Target));
        var group = records.Source with { Field = records.Source.Field with { GroupRepeating = true } };
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, group, records.Target));
        var visual = new XmlMappingVisualDesigner { Map = map };
        SetField(visual, "_source", records.Source);
        SetField(visual, "_target", records.Target);
        Set(visual, "CreateRepeat", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), selected => Invoke(editor, "RequestSchemaRepeat", selected)));
        await (Task)Invoke(visual, "CreateRepeatAsync")!;
        Assert.Empty(map.Repeats);
        Assert.Equal("Output", map.TargetRoot);
        Assert.Contains("target root changes from Output to Out", (string)GetField(editor, "_pendingDescription")!);
        Assert.Contains("Add at least one field", (string)GetField(editor, "_pendingDescription")!);
        Invoke(editor, "CancelChange");
        Assert.Equal(before, editor.Value);
        await (Task)Invoke(visual, "CreateRepeatAsync")!;
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal("Out", map.TargetRoot);
        Assert.Equal("/In/Item", Assert.Single(map.Repeats).SourcePath);
        var fields = new XmlSchemaFieldPairViewModel(Select(source, "/In/Item/Value"), Select(target, "/Out/Row/Value"));
        await (Task)Invoke(editor, "AddSchemaFieldAsync", fields)!;
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<In><Item><Value>A</Value></Item><Item><Value>B</Value></Item></In>", TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "A", "B" }, System.Xml.Linq.XDocument.Parse(output).Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
        await (Task)Invoke(editor, "UndoAsync")!;
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(before, editor.Value);
    }

    [Fact]
    public async Task SchemaConnection_DoesNotChangeTargetRootOfExistingRepeatOrCondition()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Other"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var field = Select(Tree(schema), "/Other/Value");
        var pair = new XmlSchemaFieldPairViewModel(field, field);
        foreach (var map in new[]
        {
            new XmlMappingViewModel { Version = 2, TargetRoot = "Out", Repeats = [new() { SourcePath = "/In/Row", TargetPath = "Row" }] },
            new XmlMappingViewModel { Version = 2, TargetRoot = "Out", RecordConditions = [new() { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } }] }
        })
        {
            var original = JsonSerializer.Serialize(map, Options);
            var editor = new XmlMappingEditor { Value = original };
            Invoke(editor, "OnParametersSet");
            await (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!;
            Assert.Equal(original, editor.Value);
            Assert.Contains("root or namespace prefixes conflict", (string)GetField(editor, "_error")!);
        }
    }

    [Fact]
    public void SchemaRepeatCreation_RejectsConflictingMappingsConditionsAndWrongParentScopes()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Root"><xs:complexType><xs:sequence><xs:element name="Rows" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Items" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var tree = Tree(schema);
        var outer = Select(tree, "/Root/Rows");
        var inner = Select(tree, "/Root/Rows/Items");
        var map = new XmlMappingViewModel { Version = 2, TargetRoot = "Root" };
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        Assert.True(XmlMappingGraph.CanCreateRepeat(map, outer, outer));
        map.Repeats.Add(new() { SourcePath = "/Root/Rows", TargetPath = "Rows" });
        Assert.True(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        map.Fields.Add(new() { SourcePath = "/Root/Rows/Items/Value", TargetPath = "Other" });
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        map.Fields.Clear();
        map.Fields.Add(new() { SourcePath = "/Root/Other", TargetPath = "Rows/Items/Value" });
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        map.Fields.Clear();
        map.Fields.Add(new() { TargetPath = "Other", Expression = XmlFormula.Starter() });
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        map.Fields.Clear();
        map.RecordConditions.Add(new() { TargetPath = "Other" });
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        map.RecordConditions.Clear();
        map.Repeats[0].SourcePath = "/Root/Other";
        Assert.False(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
    }

    [Fact]
    public async Task SchemaRepeatCreation_RequiresLexicallyCompatibleSourcePrefixForNestedRepeat()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:repeat" elementFormDefault="qualified"><xs:element name="Root"><xs:complexType><xs:sequence><xs:element name="Rows" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Items" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var tree = Tree(schema);
        var inner = Select(tree, "/Root/Rows/Items");
        var pair = new XmlSchemaFieldPairViewModel(inner, inner);
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "a:Root", Namespaces = new() { ["a"] = "urn:repeat", ["b"] = "urn:repeat" },
            Repeats = [new() { SourcePath = "/b:Root/b:Rows", TargetPath = "a:Rows" }]
        }, Options);
        var editor = new XmlMappingEditor { Value = original };
        Invoke(editor, "OnParametersSet");
        var map = (XmlMappingViewModel)GetField(editor, "_map")!;
        Assert.True(XmlMappingGraph.CanCreateRepeat(map, inner, inner));
        Invoke(editor, "RequestSchemaRepeat", pair);
        Assert.Contains("different prefix", (string)GetField(editor, "_error")!);
        Assert.Null(GetField(editor, "_pendingDescription"));
        Assert.Equal(original, editor.Value);
        Assert.Single(map.Repeats);

        map.Repeats[0].SourcePath = "/a:Root/a:Rows";
        Invoke(editor, "RequestSchemaRepeat", pair);
        Assert.Contains("Add at least one field", (string)GetField(editor, "_pendingDescription")!);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal("/a:Root/a:Rows/a:Items", map.Repeats[1].SourcePath);
        var field = Select(tree, "/Root/Rows/Items/Value");
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(field, field))!;
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<Root xmlns=\"urn:repeat\"><Rows><Items><Value>A</Value></Items><Items><Value>B</Value></Items></Rows></Root>", TestContext.Current.CancellationToken);
        var ns = (System.Xml.Linq.XNamespace)"urn:repeat";
        var row = Assert.Single(System.Xml.Linq.XDocument.Parse(output).Root!.Elements(ns + "Rows"));
        Assert.Equal(new[] { "A", "B" }, row.Elements(ns + "Items").Select(item => item.Element(ns + "Value")!.Value));
    }

    [Fact]
    public async Task SchemaConnections_AllowScalarChildrenOnlyWithinMatchingRepeatScopes()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Tags" type="xs:string" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Row" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var source = Tree(sourceSchema);
        var target = Tree(targetSchema);
        var pair = new XmlSchemaFieldPairViewModel(Select(source, "/In/Item/Value"), Select(target, "/Out/Row/Value"));
        var map = new XmlMappingViewModel { Version = 2, TargetRoot = "Out", Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Row" }] };
        Assert.True(XmlMappingGraph.CanConnectWithinRepeats(map, pair.Source, pair.Target));
        Assert.True(XmlMappingGraph.TargetWithinScope(map, "Row/Value", "Row"));
        Assert.False(XmlMappingGraph.TargetWithinScope(map, "RowOther/Value", "Row"));
        Assert.False(XmlMappingGraph.TargetWithinScope(map, "Row/Value", ""));
        Assert.False(XmlMappingGraph.CanConnectWithinRepeats(map, Select(source, "/In/Item/Tags"), pair.Target));
        Assert.False(XmlMappingGraph.CanConnectWithinRepeats(new XmlMappingViewModel { TargetRoot = "Out" }, pair.Source, pair.Target));
        var editor = new XmlMappingEditor { Value = JsonSerializer.Serialize(map, Options) };
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner { Map = (XmlMappingViewModel)GetField(editor, "_map")! };
        SetField(visual, "_source", pair.Source);
        SetField(visual, "_target", pair.Target);
        Set(visual, "Connected", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), selected => (Task)Invoke(editor, "AddSchemaFieldAsync", selected)!));
        Assert.True((bool)GetProperty(visual, "CanConnectSelected")!);
        await (Task)Invoke(visual, "ConnectAsync")!;
        var saved = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Equal("/In/Item/Value", Assert.Single(saved.Fields).SourcePath);
        Assert.Equal("Row/Value", saved.Fields[0].TargetPath);
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<In><Item><Value>A</Value></Item><Item><Value>B</Value></Item></In>", TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "A", "B" }, System.Xml.Linq.XDocument.Parse(output).Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Empty(((XmlMappingViewModel)GetField(editor, "_map")!).Fields);
    }

    [Fact]
    public async Task FormulaAppend_SchemaSelectionsWithinRepeatReviewAndUseEachRecord()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Tags" type="xs:string" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Row" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var source = Tree(sourceSchema);
        var target = Tree(targetSchema);
        var pair = new XmlSchemaFieldPairViewModel(Select(source, "/In/Item/Value"), Select(target, "/Out/Row/Value"));
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Row" }],
            Fields = [new() { TargetPath = "Row/Value", Expression = XmlFormula.Starter() }]
        };
        var original = JsonSerializer.Serialize(map, Options);
        var editor = new XmlMappingEditor { Value = original };
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner { Map = (XmlMappingViewModel)GetField(editor, "_map")! };
        SetField(visual, "_source", pair.Source);
        SetField(visual, "_target", pair.Target);
        Set(visual, "AppendSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), selected => (Task)Invoke(editor, "AppendFormulaSourceAsync", selected)!));
        Assert.True((bool)GetProperty(visual, "CanConnectSelected")!);
        Assert.True((bool)GetProperty(visual, "SelectedTargetCanAppend")!);
        await (Task)Invoke(visual, "AppendAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("Append source", (string)GetField(editor, "_pendingDescription")!);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        var output = new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<In><Item><Value>A</Value></Item><Item><Value>B</Value></Item></In>", TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "A", "B" }, System.Xml.Linq.XDocument.Parse(output).Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(original, editor.Value);
        var unsupported = new XmlSchemaFieldPairViewModel(Select(source, "/In/Item/Tags"), pair.Target);
        await (Task)Invoke(editor, "AppendFormulaSourceAsync", unsupported)!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("independently repeating", (string)GetField(editor, "_error")!);
        var mismatch = (XmlMappingViewModel)GetField(editor, "_map")!;
        mismatch.Repeats[0].TargetPath = "Other";
        await (Task)Invoke(editor, "AppendFormulaSourceAsync", pair)!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("matching repeat scopes", (string)GetField(editor, "_error")!);
    }

    [Fact]
    public async Task ControlFlowSummary_ExposesIndividualKeyboardActionsAndDelegatesSelection()
    {
        var repeat = new XmlRepeatMappingViewModel { SourcePath = "/In/Item", TargetPath = "Row" };
        var record = new XmlRecordConditionViewModel { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } };
        var map = new XmlMappingViewModel { TargetRoot = "Out", Repeats = [repeat], RecordConditions = [record] };
        var html = await Render(map, new SchemaHandler());
        Assert.Contains("Edit repeat from /In/Item into Row", html);
        Assert.Contains("Edit condition for Row", html);
        Assert.Contains("show its settings below the canvas", html);
        var visual = new XmlMappingVisualDesigner { Map = map, SelectedRepeat = repeat, SelectedRecordCondition = record };
        XmlRepeatMappingViewModel? requestedRepeat = null;
        XmlRecordConditionViewModel? requestedRecord = null;
        Set(visual, "EditRepeat", EventCallback.Factory.Create<XmlRepeatMappingViewModel>(new object(), selected => requestedRepeat = selected));
        Set(visual, "EditRecordCondition", EventCallback.Factory.Create<XmlRecordConditionViewModel>(new object(), selected => requestedRecord = selected));
        await (Task)Invoke(visual, "SelectRepeatAsync", repeat)!;
        await (Task)Invoke(visual, "SelectRecordConditionAsync", record)!;
        Assert.Same(repeat, requestedRepeat);
        Assert.Same(record, requestedRecord);
        Assert.Contains("repeat Row; condition for Row", (string)GetProperty(visual, "SelectionStatus")!);
    }

    [Fact]
    public async Task SchemaLessManualConnect_UsesValidatedNamedPathsAndFailOnMissingDefaults()
    {
        var map = new XmlMappingViewModel { TargetRoot = "t:Result", Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" } };
        var editor = new XmlMappingEditor();
        Set(editor, "Value", JsonSerializer.Serialize(map, Options));
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", map);
        Set(visual, "Connected", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!));
        SetField(visual, "_manualSourcePath", "/s:Order/s:Id");
        SetField(visual, "_manualTargetPath", "t:Number");
        await (Task)Invoke(visual, "ConnectManuallyAsync")!;

        var saved = (XmlMappingViewModel)GetField(editor, "_map")!;
        var field = Assert.Single(saved.Fields);
        Assert.Equal("/s:Order/s:Id", field.SourcePath);
        Assert.Equal("t:Number", field.TargetPath);
        Assert.Equal("Error", field.MissingValueBehavior);
        Assert.Equal("t:Result", saved.TargetRoot);
        Assert.Empty(map.Fields);

        var original = JsonSerializer.Serialize(map, Options);
        SetField(visual, "_manualSourcePath", "/s:Order/*");
        await (Task)Invoke(visual, "ConnectManuallyAsync")!;
        Assert.Equal(original, JsonSerializer.Serialize(map, Options));
        Assert.Contains("absolute path", (string)GetField(visual, "_error")!);
    }

    [Fact]
    public async Task ManualConnectionDrafts_SurviveInvalidInputAndOwnerChangesAndClearOnlyAfterSuccess()
    {
        var inputs = new PendingMappingInputs();
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { TargetRoot = "Out" }, Options);
        var editor = new XmlMappingEditor { Value = original, SharedInputs = inputs };
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner { Map = (XmlMappingViewModel)GetField(editor, "_map")!, Inputs = inputs };
        SetField(editor, "_visual", visual);
        Set(visual, "Connected", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!));
        var sourceKey = GetField(visual, "_manualSourceKey")!;
        var targetKey = GetField(visual, "_manualTargetKey")!;
        var otherKey = new object();
        Invoke(visual, "UpdateManualInput", sourceKey, "source", "/In/*");
        Invoke(visual, "UpdateManualInput", targetKey, "target", "Value");
        inputs.Set(otherKey, "other", "keep");
        await (Task)Invoke(visual, "ConnectManuallyAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Equal("/In/*", inputs.Get(sourceKey));
        Assert.Contains("absolute path", (string)GetField(visual, "_error")!);

        var otherVisual = new XmlMappingVisualDesigner { Map = visual.Map, Inputs = inputs };
        Assert.NotSame(sourceKey, GetField(otherVisual, "_manualSourceKey"));
        Assert.Null(GetProperty(otherVisual, "ManualSource"));
        Invoke(visual, "UpdateManualInput", sourceKey, "source", "/In/Value");
        await (Task)Invoke(visual, "ConnectManuallyAsync")!;
        Assert.Null(inputs.Get(sourceKey));
        Assert.Null(inputs.Get(targetKey));
        Assert.Equal("keep", inputs.Get(otherKey));
        Assert.Equal("/In/Value", Assert.Single(((XmlMappingViewModel)GetField(editor, "_map")!).Fields).SourcePath);

        SetField(visual, "_manualSourcePath", "/In/Suggested");
        Invoke(visual, "UpdateManualInput", sourceKey, "source", "/In/Unapplied");
        inputs.Remove(sourceKey);
        Assert.Equal("/In/Suggested", GetProperty(visual, "ManualSource"));
        Assert.Equal("keep", inputs.Get(otherKey));
    }

    [Fact]
    public async Task ManualDraftAcceptance_DoesNotClearAnotherOwnerOrNewerInput()
    {
        var inputs = new PendingMappingInputs();
        var first = new XmlMappingVisualDesigner { Map = new XmlMappingViewModel { TargetRoot = "Out" }, Inputs = inputs };
        var second = new XmlMappingVisualDesigner { Map = first.Map, Inputs = inputs };
        var firstSource = GetField(first, "_manualSourceKey")!;
        var firstTarget = GetField(first, "_manualTargetKey")!;
        var secondSource = GetField(second, "_manualSourceKey")!;
        var secondTarget = GetField(second, "_manualTargetKey")!;
        Invoke(first, "UpdateManualInput", firstSource, "source", "/In/Value");
        Invoke(first, "UpdateManualInput", firstTarget, "target", "Value");
        Invoke(second, "UpdateManualInput", secondSource, "source", "/In/Value");
        Invoke(second, "UpdateManualInput", secondTarget, "target", "Value");
        XmlSchemaFieldPairViewModel? requested = null;
        Set(first, "Connected", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => requested = pair));
        await (Task)Invoke(first, "ConnectManuallyAsync")!;
        Assert.NotNull(requested);
        second.AcceptManualPair(requested);
        Assert.Equal("/In/Value", inputs.Get(secondSource));
        Assert.Equal("Value", inputs.Get(secondTarget));

        Invoke(first, "UpdateManualInput", firstSource, "source", "/In/Newer");
        first.AcceptManualPair(requested);
        Assert.Equal("/In/Newer", inputs.Get(firstSource));
        Assert.Equal("Value", inputs.Get(firstTarget));
    }

    [Fact]
    public async Task ManualReplacementDrafts_RemainOnCancelAndStaleReviewAndClearOnConfirmation()
    {
        var inputs = new PendingMappingInputs();
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            TargetRoot = "Out", SourceRoot = "In", Fields = [new() { SourcePath = "/In/Old", TargetPath = "Value" }]
        }, Options);
        var editor = new XmlMappingEditor { Value = original, SharedInputs = inputs };
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner { Map = (XmlMappingViewModel)GetField(editor, "_map")!, Inputs = inputs };
        SetField(editor, "_visual", visual);
        Set(visual, "ReplaceSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "ReplaceSchemaSourceAsync", pair)!));
        var sourceKey = GetField(visual, "_replacementSourceKey")!;
        var targetKey = GetField(visual, "_replacementTargetKey")!;
        Invoke(visual, "UpdateManualInput", sourceKey, "source", "/In/New");
        Invoke(visual, "UpdateManualInput", targetKey, "target", "Value");
        await (Task)Invoke(visual, "ReplaceManuallyAsync")!;
        Invoke(editor, "CancelChange");
        Assert.Equal("/In/New", inputs.Get(sourceKey));
        Assert.Equal(original, editor.Value);

        await (Task)Invoke(visual, "ReplaceManuallyAsync")!;
        Invoke(visual, "UpdateManualInput", sourceKey, "source", "/In/Newer");
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Equal("/In/Newer", inputs.Get(sourceKey));
        Assert.Contains("Review the change again", (string)GetField(editor, "_error")!);

        await (Task)Invoke(visual, "ReplaceManuallyAsync")!;
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Null(inputs.Get(sourceKey));
        Assert.Null(inputs.Get(targetKey));
        Assert.Equal("/In/Newer", Assert.Single(((XmlMappingViewModel)GetField(editor, "_map")!).Fields).SourcePath);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(original, editor.Value);
    }

    [Fact]
    public async Task SampleHints_AreInferredBoundedSessionOnlyAndConnectWithFailClosedDefaults()
    {
        var map = new XmlMappingViewModel { TargetRoot = "Out", Namespaces = new() { ["s"] = "urn:source" } };
        const string sample = "<o:Order xmlns:o='urn:source' xmlns:x='urn:extra' code='7'><o:Id>secret</o:Id><o:Line>a</o:Line><o:Line>b</o:Line><x:Note/></o:Order>";
        var tree = XmlMappingGraph.InferTree(sample, map.Namespaces, out var error)!;
        Assert.Null(error);
        Assert.Equal("urn:source", tree.Namespaces["s"]);
        Assert.Equal("urn:extra", tree.Namespaces["x"]);
        var fields = tree.Roots.Single().Fields.ToDictionary(field => field.Path);
        Assert.Equal("/s:Order", tree.Roots.Single().Path);
        Assert.True(fields["/s:Order/s:Id"].Scalar);
        Assert.True(fields["/s:Order/s:Id"].Required);
        Assert.True(fields["/s:Order/s:Line"].Repeating);
        Assert.True(fields["/s:Order/@code"].Scalar);
        Assert.Equal("/Order/Id", fields["/s:Order/s:Id"].LocalPath);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(tree, Options));

        var nodes = XmlMappingGraph.Nodes(map, tree, true, inferred: true);
        var id = nodes.Single(node => node.Path == "/s:Order/s:Id");
        Assert.True(id.Inferred);
        Assert.False(id.Required);
        Assert.Equal("unknown", id.Cardinality);
        Assert.Equal("repeats in sample", nodes.Single(node => node.Path == "/s:Order/s:Line").Cardinality);
        Assert.False(nodes.Single(node => node.Path == "/s:Order/s:Line").CanConnect);

        Assert.Null(XmlMappingGraph.InferTree("<!DOCTYPE a [<!ENTITY e SYSTEM 'file:///c:/windows/win.ini'>]><a>&e;</a>", map.Namespaces, out error));
        Assert.Contains("prohibited", error);
        Assert.Null(XmlMappingGraph.InferTree("<a>", map.Namespaces, out error));
        Assert.Null(XmlMappingGraph.InferTree(new string('x', XmlMappingGraph.MaxSampleCharacters + 1), map.Namespaces, out error));
        Assert.Contains("limited", error);
        Assert.Null(XmlMappingGraph.InferTree(string.Concat(Enumerable.Range(0, 33).Select(i => "<a>")) + string.Concat(Enumerable.Range(0, 33).Select(i => "</a>")), map.Namespaces, out error));
        Assert.Contains("nesting", error);
        Assert.Null(XmlMappingGraph.InferTree("<r>" + string.Concat(Enumerable.Range(0, 2001).Select(i => "<e" + i + "/>")) + "</r>", map.Namespaces, out error));
        Assert.Contains("limited", error);

        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", map);
        SetField(visual, "_sourceSample", sample);
        Invoke(visual, "Infer", true);
        Assert.NotNull(GetField(visual, "_inferredSource"));
        Assert.Equal(string.Empty, GetField(visual, "_sourceSample"));
        Assert.Empty(map.Fields);
        Invoke(visual, "ClearHints", true);
        Assert.Null(GetField(visual, "_inferredSource"));

        Assert.Equal(4_000, XmlMappingGraph.MaxInteractiveSampleCharacters);
        SetField(visual, "_sourceSample", "<r>" + new string('x', XmlMappingGraph.MaxInteractiveSampleCharacters) + "</r>");
        Invoke(visual, "Infer", true);
        Assert.Null(GetField(visual, "_inferredSource"));
        Assert.Contains("4,000", (string)GetField(visual, "_hintError")!);
        var editor = new XmlMappingEditor();
        Set(editor, "Value", "{\"fields\":[]}");
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(
            new(tree.Roots.Single(), fields["/s:Order/s:Id"], tree.Namespaces),
            new(XmlMappingGraph.InferTree("<Out><Value/></Out>", new Dictionary<string, string>(), out _)!.Roots.Single(),
                new("/Out/Value", "/Out/Value", true, true, false, false, null), new Dictionary<string, string>())))!;
        var saved = (XmlMappingViewModel)GetField(editor, "_map")!;
        Assert.Equal("Error", Assert.Single(saved.Fields).MissingValueBehavior);
    }

    [Fact]
    public async Task SourceReplacement_ReviewsConfirmsAndUndoesOnlyTheOccupiedFieldsSourceBinding()
    {
        var settings = new Dictionary<string, string>();
        var editor = new XmlMappingEditor();
        Set(editor, "Owner", settings);
        Set(editor, "Value", "{\"fields\":[]}");
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => { settings["mappingJson"] = value; Set(editor, "Value", value); }));
        Invoke(editor, "OnParametersSet");
        var source = Tree(NativeMapImportTests.SourceXsd);
        var target = Tree(NativeMapImportTests.TargetXsd);
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(Select(source, "/Order/Id"), Select(target, "/Result/Number")))!;
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(Select(source, "/Order/Id"), Select(target, "/Result/Text")))!;
        var map = (XmlMappingViewModel)GetField(editor, "_map")!;
        var number = map.Fields[0];
        map.Version = 2;
        number.Operations.Add(new() { Kind = "UppercaseAscii" });
        number.MissingValueBehavior = "Default";
        number.DefaultValue = "none";
        await (Task)Invoke(editor, "WriteAsync")!;
        var before = editor.Value;
        var unrelated = JsonSerializer.Serialize(map.Fields[1], Options);

        var pair = new XmlSchemaFieldPairViewModel(Select(source, "/Order/Optional"), Select(target, "/Result/Number"));
        await (Task)Invoke(editor, "ReplaceSchemaSourceAsync", pair)!;
        Assert.Equal(before, editor.Value);
        Assert.Contains("Replace source", (string)GetField(editor, "_pendingDescription")!);
        Assert.Contains("1 string operation", (string)GetField(editor, "_pendingDescription")!);
        Invoke(editor, "CancelChange");
        Assert.Equal(before, editor.Value);

        await (Task)Invoke(editor, "ReplaceSchemaSourceAsync", pair)!;
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        map = (XmlMappingViewModel)GetField(editor, "_map")!;
        Assert.EndsWith("Optional", map.Fields[0].SourcePath);
        Assert.Equal("Number", map.Fields[0].TargetPath);
        Assert.Equal("UppercaseAscii", Assert.Single(map.Fields[0].Operations).Kind);
        Assert.Equal("Default", map.Fields[0].MissingValueBehavior);
        Assert.Equal("none", map.Fields[0].DefaultValue);
        Assert.Equal(unrelated, JsonSerializer.Serialize(map.Fields[1], Options));
        Assert.Equal(2, map.Fields.Count);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(before, editor.Value);
        Set(editor, "Value", before);
        SetField(editor, "_loadedValue", null);
        Invoke(editor, "OnParametersSet");

        var same = new XmlSchemaFieldPairViewModel(Select(source, "/Order/Id"), Select(target, "/Result/Number"));
        await (Task)Invoke(editor, "ReplaceSchemaSourceAsync", same)!;
        Assert.Contains("nothing to replace", (string)GetField(editor, "_error")!);
        Assert.Null(GetField(editor, "_pendingChange"));
        await (Task)Invoke(editor, "ReplaceSchemaSourceAsync", new XmlSchemaFieldPairViewModel(Select(source, "/Order/Item"), Select(target, "/Result/Number")))!;
        Assert.Contains("supported scalar", (string)GetField(editor, "_error")!);
        Assert.Null(GetField(editor, "_pendingChange"));
    }

    [Fact]
    public async Task SourceReplacement_RejectsFormulaOverlapAndChangedRepeatScope()
    {
        var source = Tree(NativeMapImportTests.SourceXsd);
        var target = Tree(NativeMapImportTests.TargetXsd);
        var pair = new XmlSchemaFieldPairViewModel(Select(source, "/Order/Optional"), Select(target, "/Result/Number"));
        async Task<(XmlMappingEditor Editor, string Error)> Try(string json)
        {
            var editor = new XmlMappingEditor();
            Set(editor, "Value", json);
            Invoke(editor, "OnParametersSet");
            await (Task)Invoke(editor, "ReplaceSchemaSourceAsync", pair)!;
            Assert.Null(GetField(editor, "_pendingChange"));
            Assert.Equal(json, editor.Value);
            return (editor, (string)GetField(editor, "_error")!);
        }
        const string header = "\"version\":2,\"targetRoot\":\"tn1:Result\",\"namespaces\":{\"sn1\":\"urn:source\",\"tn1\":\"urn:target\"}";
        Assert.Contains("Only plain", (await Try("{" + header + ",\"fields\":[{\"targetPath\":\"Number\",\"constant\":\"x\"}]}")).Error);
        Assert.Contains("overlapping", (await Try("{" + header + ",\"fields\":[{\"sourcePath\":\"/sn1:Order/sn1:Id\",\"targetPath\":\"Number\"},{\"sourcePath\":\"/sn1:Order/sn1:Id\",\"targetPath\":\"Number/Child\"}]}")).Error);
        Assert.Contains("repeating-record scope", (await Try("{" + header + ",\"repeats\":[{\"sourcePath\":\"/sn1:Order/sn1:Item\",\"targetPath\":\"Row\"}],\"fields\":[{\"sourcePath\":\"/sn1:Order/sn1:Item/sn1:Id\",\"targetPath\":\"Number\"}]}")).Error);
        Assert.Contains("conflict", (await Try("{\"version\":2,\"targetRoot\":\"Other\",\"fields\":[{\"sourcePath\":\"/sn1:Order/sn1:Id\",\"targetPath\":\"Number\"}]}")).Error);
        Assert.Contains("no existing connection", (await Try("{" + header + ",\"fields\":[{\"sourcePath\":\"/sn1:Order/sn1:Id\",\"targetPath\":\"Other\"}]}")).Error);
    }

    [Fact]
    public async Task ManualSourceReplacement_UsesReviewAndUndoAndAcceptsEquivalentNamespacePrefixes()
    {
        var initialMap = new XmlMappingViewModel
        {
            Version = 2,
            SourceRoot = "s:Order",
            TargetRoot = "t:Result",
            Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target", ["alt"] = "urn:source" },
            Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "Number", MissingValueBehavior = "Default", DefaultValue = "none", Operations = [new() { Kind = "UppercaseAscii" }] }]
        };
        var html = await Render(initialMap, new SchemaHandler());
        Assert.Contains("manual-replacement-paths", html);
        Assert.Contains("type=\"submit\"", html);
        Assert.Contains("Manual replacement XML source path", html);
        Assert.Contains("Existing XML target path for manual replacement", html);

        var settings = new Dictionary<string, string>();
        var editor = new XmlMappingEditor();
        var original = JsonSerializer.Serialize(initialMap, Options);
        Set(editor, "Owner", settings);
        Set(editor, "Value", original);
        Set(editor, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => { settings["mappingJson"] = value; Set(editor, "Value", value); }));
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", (XmlMappingViewModel)GetField(editor, "_map")!);
        Set(visual, "ReplaceSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "ReplaceSchemaSourceAsync", pair)!));
        SetField(visual, "_replacementSourcePath", "/alt:Order/s:Optional");
        SetField(visual, "_replacementTargetPath", "Number");

        await (Task)Invoke(visual, "ReplaceManuallyAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("Replace source", (string)GetField(editor, "_pendingDescription")!);
        Assert.Contains("missing-source behavior Default", (string)GetField(editor, "_pendingDescription")!);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        var changed = (XmlMappingViewModel)GetField(editor, "_map")!;
        Assert.Equal("/s:Order/s:Optional", changed.Fields[0].SourcePath);
        Assert.Equal("Number", changed.Fields[0].TargetPath);
        Assert.Equal("UppercaseAscii", Assert.Single(changed.Fields[0].Operations).Kind);
        Assert.Equal("Default", changed.Fields[0].MissingValueBehavior);
        Assert.Equal("none", changed.Fields[0].DefaultValue);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(original, editor.Value);
    }

    [Fact]
    public async Task ManualSourceReplacement_RejectsInvalidPathsChangedRepeatScopesAndOverlappingTargets()
    {
        var namespaces = new Dictionary<string, string> { ["s"] = "urn:source", ["t"] = "urn:target" };
        async Task<(XmlMappingEditor Editor, XmlMappingVisualDesigner Visual, string Original)> Attempt(
            XmlMappingViewModel map, string sourcePath, string targetPath)
        {
            var original = JsonSerializer.Serialize(map, Options);
            var editor = new XmlMappingEditor();
            Set(editor, "Value", original);
            Invoke(editor, "OnParametersSet");
            var visual = new XmlMappingVisualDesigner();
            Set(visual, "Map", (XmlMappingViewModel)GetField(editor, "_map")!);
            Set(visual, "ReplaceSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "ReplaceSchemaSourceAsync", pair)!));
            SetField(visual, "_replacementSourcePath", sourcePath);
            SetField(visual, "_replacementTargetPath", targetPath);
            await (Task)Invoke(visual, "ReplaceManuallyAsync")!;
            return (editor, visual, original);
        }

        var validMap = new XmlMappingViewModel
        {
            Version = 2, SourceRoot = "s:Order", TargetRoot = "t:Result", Namespaces = namespaces,
            Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "Number" }]
        };
        var invalidSource = await Attempt(validMap, "/s:Order/../Optional", "Number");
        Assert.Contains("Source path must", (string)GetField(invalidSource.Visual, "_error")!);
        Assert.Equal(invalidSource.Original, invalidSource.Editor.Value);
        Assert.Null(GetField(invalidSource.Editor, "_pendingChange"));
        var unresolvedPrefix = await Attempt(validMap, "/missing:Order/Optional", "Number");
        Assert.Contains("Source path must", (string)GetField(unresolvedPrefix.Visual, "_error")!);
        Assert.Equal(unresolvedPrefix.Original, unresolvedPrefix.Editor.Value);
        Assert.Null(GetField(unresolvedPrefix.Editor, "_pendingChange"));
        var invalidTarget = await Attempt(validMap, "/s:Order/Optional", "Number/../Child");
        Assert.Contains("Target path must", (string)GetField(invalidTarget.Visual, "_error")!);
        Assert.Equal(invalidTarget.Original, invalidTarget.Editor.Value);

        var repeatMap = new XmlMappingViewModel
        {
            Version = 2, SourceRoot = "s:Order", TargetRoot = "t:Result", Namespaces = namespaces,
            Repeats = [new() { SourcePath = "/s:Order/s:Item", TargetPath = "Row" }],
            Fields = [new() { SourcePath = "/s:Order/s:Item/s:Id", TargetPath = "Number" }]
        };
        var changedRepeatScope = await Attempt(repeatMap, "/s:Order/s:Optional", "Number");
        Assert.Contains("repeating-record scope", (string)GetField(changedRepeatScope.Editor, "_error")!);
        Assert.Equal(changedRepeatScope.Original, changedRepeatScope.Editor.Value);
        Assert.Null(GetField(changedRepeatScope.Editor, "_pendingChange"));

        var overlapMap = new XmlMappingViewModel
        {
            Version = 2, SourceRoot = "s:Order", TargetRoot = "t:Result", Namespaces = namespaces,
            Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "Number" }, new() { SourcePath = "/s:Order/s:Id", TargetPath = "Number/Child" }]
        };
        var overlappingTarget = await Attempt(overlapMap, "/s:Order/s:Optional", "Number");
        Assert.Contains("overlapping connections", (string)GetField(overlappingTarget.Editor, "_error")!);
        Assert.Equal(overlappingTarget.Original, overlappingTarget.Editor.Value);
        Assert.Null(GetField(overlappingTarget.Editor, "_pendingChange"));
    }

    [Fact]
    public async Task VisualReplace_IsOfferedForOccupiedTargetAndDelegatesToOwner()
    {
        var source = Tree(NativeMapImportTests.SourceXsd);
        var target = Tree(NativeMapImportTests.TargetXsd);
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "tn1:Result", Namespaces = new() { ["sn1"] = "urn:source", ["tn1"] = "urn:target" },
            Fields = [new() { SourcePath = "/sn1:Order/sn1:Id", TargetPath = "Number" }]
        };
        XmlSchemaFieldPairViewModel? requested = null;
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", map);
        Set(visual, "ReplaceSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => requested = pair));
        SetField(visual, "_source", Select(source, "/Order/Optional"));
        SetField(visual, "_target", Select(target, "/Result/Text"));
        Assert.False((bool)GetProperty(visual, "TargetOccupied")!);
        SetField(visual, "_target", Select(target, "/Result/Number"));
        Assert.True((bool)GetProperty(visual, "TargetOccupied")!);
        await (Task)Invoke(visual, "ReplaceAsync")!;
        Assert.EndsWith("Optional", requested!.Source.Field.Path);
        Assert.Single(map.Fields);
        Assert.Equal("/sn1:Order/sn1:Id", map.Fields[0].SourcePath);
    }

    [Fact]
    public async Task FormulaAppend_ReviewsConfirmsExecutesAndUndoesWithoutDroppingState()
    {
        var owner = new object();
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Namespaces = new() { ["a"] = "urn:source", ["b"] = "urn:source" },
            Fields = [new() { TargetPath = "Value", Expression = new() { Kind = "Function", Function = "StringConcat", Arguments = [new() { Kind = "Source", SourcePath = "/a:In/a:First" }, new() { Kind = "Constant", Constant = "-" }] }, Condition = new() { Kind = "Constant", Constant = "true" }, Operations = [new() { Kind = "Prefix", Argument = "!" }] },
                new() { TargetPath = "Other", Constant = "keep" }]
        };
        var before = JsonSerializer.Serialize(map, Options);
        var editor = new XmlMappingEditor();
        Set(editor, "Owner", owner);
        Set(editor, "Value", before);
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", (XmlMappingViewModel)GetField(editor, "_map")!);
        Set(visual, "AppendSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AppendFormulaSourceAsync", pair)!));
        SetField(visual, "_replacementSourcePath", "/b:In/b:Last");
        SetField(visual, "_replacementTargetPath", "Value");
        Assert.True((bool)GetProperty(visual, "ManualTargetCanAppend")!);
        await (Task)Invoke(visual, "AppendManuallyAsync")!;
        var review = (string)GetField(editor, "_pendingDescription")!;
        Assert.Contains("Before:", review);
        Assert.Contains("After:", review);
        Assert.Contains("missing formula source", review);
        Assert.Equal(before, editor.Value);
        Invoke(editor, "CancelChange");
        Assert.Equal(before, editor.Value);
        await (Task)Invoke(visual, "AppendManuallyAsync")!;
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        var saved = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Equal("StringConcat(/a:In/a:First, '-', /a:In/a:Last)", XmlFormula.Format(saved.Fields[0].Expression!));
        Assert.Equal("true", saved.Fields[0].Condition!.Constant);
        Assert.Equal("Prefix", Assert.Single(saved.Fields[0].Operations).Kind);
        Assert.Equal("keep", saved.Fields[1].Constant);
        Assert.Equal("!Joe-Smith", System.Xml.Linq.XDocument.Parse(new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<In xmlns='urn:source'><First>Joe</First><Last>Smith</Last></In>", TestContext.Current.CancellationToken)).Root!.Element("Value")!.Value);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(before, editor.Value);
        await (Task)Invoke(editor, "RedoAsync")!;
        Assert.Equal(3, JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!.Fields[0].Expression!.Arguments.Count);
    }

    [Fact]
    public async Task FormulaAppend_ReviewsDuplicateAliasesAndRejectsUnsafeScopeAndOwnerChange()
    {
        var map = new XmlMappingViewModel
        {
            Version = 2, SourceRoot = "s:In", TargetRoot = "Out", Namespaces = new() { ["s"] = "urn:s", ["alias"] = "urn:s" },
            Fields = [new() { TargetPath = "Value", Expression = new() { Kind = "Function", Function = "StringConcat", Arguments = [new() { Kind = "Source", SourcePath = "/s:In/s:A" }, new() { Kind = "Constant", Constant = "x" }] } }]
        };
        var editor = new XmlMappingEditor();
        Set(editor, "Owner", new object());
        Set(editor, "Value", JsonSerializer.Serialize(map, Options));
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", (XmlMappingViewModel)GetField(editor, "_map")!);
        Set(visual, "AppendSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AppendFormulaSourceAsync", pair)!));
        SetField(visual, "_replacementTargetPath", "Value");
        SetField(visual, "_replacementSourcePath", "/alias:In/alias:A");
        var before = editor.Value;
        var field = ((XmlMappingViewModel)GetField(editor, "_map")!).Fields[0];
        Invoke(editor, "UpdateInput", field, "formula", "Formula", "StringConcat(");
        await (Task)Invoke(visual, "AppendManuallyAsync")!;
        Assert.Null(GetField(editor, "_pendingChange"));
        Assert.Contains("unapplied formula", (string)GetField(editor, "_error")!);
        Assert.Equal(before, editor.Value);
        Invoke(editor, "ClearInput", field, "formula");
        await (Task)Invoke(visual, "AppendManuallyAsync")!;
        Assert.Contains("already used", (string)GetField(editor, "_pendingDescription")!);
        Assert.Equal(before, editor.Value);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        var changed = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Equal("StringConcat(/s:In/s:A, 'x', /s:In/s:A)", XmlFormula.Format(changed.Fields[0].Expression!));
        Assert.Equal("AxA", System.Xml.Linq.XDocument.Parse(new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<In xmlns='urn:s'><A>A</A></In>", TestContext.Current.CancellationToken)).Root!.Element("Value")!.Value);
        await (Task)Invoke(editor, "UndoAsync")!;
        Assert.Equal(before, editor.Value);
        var loaded = (XmlMappingViewModel)GetField(editor, "_map")!;
        Set(visual, "Map", loaded);
        loaded.Repeats.Add(new() { SourcePath = "/s:In/s:Items", TargetPath = "Rows" });
        SetField(visual, "_replacementSourcePath", "/alias:In/alias:Items/alias:B");
        await (Task)Invoke(visual, "AppendManuallyAsync")!;
        Assert.Contains("repeating-record scope", (string)GetField(editor, "_error")!);
        Assert.Equal(before, editor.Value);
        loaded.Repeats.Clear();
        await (Task)Invoke(visual, "AppendManuallyAsync")!;
        Assert.NotNull(GetField(editor, "_pendingChange"));
        Set(editor, "Owner", new object());
        Invoke(editor, "OnParametersSet");
        Assert.Null(GetField(editor, "_pendingChange"));
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal(before, editor.Value);
        Assert.False(XmlMappingGraph.CanAppendSource(new() { Kind = "Function", Function = "CumulativeSum", Arguments = [new()] }));
        Assert.False(XmlMappingGraph.CanAppendSource(new() { Kind = "Function", Function = "IndexValue", Arguments = [new(), new(), new()] }));
        Assert.False(XmlMappingGraph.CanAppendSource(new() { Kind = "Function", Function = "StringLeft", Arguments = [new(), new()] }));
        Assert.False(XmlMappingGraph.CanAppendSource(new() { Kind = "Function", Function = "StringConcat", Arguments = Enumerable.Range(0, 32).Select(_ => new XmlValueExpressionViewModel()).ToList() }));
    }

    [Fact]
    public async Task FormulaAppend_SchemaSelectionReviewsNamespaceTranslationAndRejectsConflicts()
    {
        var source = Tree(NativeMapImportTests.SourceXsd);
        var target = Tree(NativeMapImportTests.TargetXsd);
        var editor = new XmlMappingEditor();
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "t:Result", Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
            Fields = [new() { TargetPath = "Number", Expression = new() { Kind = "Function", Function = "MathSubtract", Arguments = [new() { Kind = "Constant", Constant = "10" }, new() { Kind = "Constant", Constant = "1" }] } }]
        };
        var before = JsonSerializer.Serialize(map, Options);
        Set(editor, "Value", before);
        Invoke(editor, "OnParametersSet");
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Map", (XmlMappingViewModel)GetField(editor, "_map")!);
        Set(visual, "AppendSource", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AppendFormulaSourceAsync", pair)!));
        SetField(visual, "_source", Select(source, "/Order/Optional"));
        SetField(visual, "_target", Select(target, "/Result/Number"));
        Assert.True((bool)GetProperty(visual, "SelectedTargetCanAppend")!);
        await (Task)Invoke(visual, "AppendAsync")!;
        Assert.Contains("MathSubtract('10', '1', /s:Order/s:Optional)", (string)GetField(editor, "_pendingDescription")!);
        await (Task)Invoke(editor, "ConfirmChangeAsync")!;
        Assert.Equal("6", System.Xml.Linq.XDocument.Parse(new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<Order xmlns='urn:source'><Optional>3</Optional></Order>", TestContext.Current.CancellationToken)).Root!.Element("Number")!.Value);

        var conflict = new XmlMappingEditor();
        map.TargetRoot = "Other";
        var conflictBefore = JsonSerializer.Serialize(map, Options);
        Set(conflict, "Value", conflictBefore);
        Invoke(conflict, "OnParametersSet");
        await (Task)Invoke(conflict, "AppendFormulaSourceAsync", new XmlSchemaFieldPairViewModel(Select(source, "/Order/Optional"), Select(target, "/Result/Number")))!;
        Assert.Contains("conflict", (string)GetField(conflict, "_error")!);
        Assert.Null(GetField(conflict, "_pendingChange"));
        Assert.Equal(conflictBefore, conflict.Value);
    }

    [Fact]
    public void FormulaAppend_RespectsExpandedRepeatScopesAndExpressionLimits()
    {
        var map = new XmlMappingViewModel
        {
            Namespaces = new() { ["s"] = "urn:s", ["a"] = "urn:s", ["t"] = "urn:t" },
            Repeats = [new() { SourcePath = "/s:In/s:Item", TargetPath = "t:Row" }]
        };
        Assert.True(XmlMappingGraph.SourceFitsTargetRepeatScope(map, "/s:In/s:Item/s:Value", "t:Row/t:Value", map.Namespaces));
        Assert.False(XmlMappingGraph.SourceFitsTargetRepeatScope(map, "/a:In/a:Item/a:Value", "t:Row/t:Value", map.Namespaces));
        Assert.False(XmlMappingGraph.SourceFitsTargetRepeatScope(map, "/s:In/s:Item/s:Value", "t:Rows/t:Value", map.Namespaces));
        Assert.True(XmlMappingGraph.SourceFitsTargetRepeatScope(map, "/a:In/a:Other", "t:Value", map.Namespaces));
        var many = new XmlValueExpressionViewModel { Kind = "Function", Function = "StringConcat", Arguments = Enumerable.Range(0, 31).Select(_ => new XmlValueExpressionViewModel { Kind = "Function", Function = "StringUpperCase", Arguments = [new() { Kind = "Function", Function = "StringUpperCase", Arguments = [new() { Kind = "Function", Function = "StringUpperCase", Arguments = [new() { Kind = "Constant", Constant = "x" }] }] }] }).ToList() };
        for (var index = 0; index < 3; index++) many.Arguments[index] = new() { Kind = "Function", Function = "StringUpperCase", Arguments = [many.Arguments[index]] };
        Assert.True(XmlMappingGraph.CanAppendSource(many));
        Assert.Null(XmlFormula.Validate(many));
        many.Arguments.Add(new() { Kind = "Source", SourcePath = "/In/Value" });
        Assert.NotNull(XmlFormula.Validate(many));
    }

    [Fact]
    public async Task ReopenedMap_RendersSavedTreesLinesConstantsAndOperationNodesWithoutMutatingDefinition()
    {
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "t:Result", Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
            SourceSchemas = [NativeMapImportTests.SourceXsd], TargetSchemas = [NativeMapImportTests.TargetXsd],
            Fields = [new() { SourcePath = "/s:Order/s:Id", TargetPath = "Number", Operations = [new() { Kind = "UppercaseAscii" }, new() { Kind = "Prefix", Argument = "id:" }] },
                new() { Constant = "<&constant>", TargetPath = "Text" }]
        };
        var original = JsonSerializer.Serialize(map, Options);
        var handler = new SchemaHandler();
        var html = await Render(map, handler);
        Assert.Equal(2, handler.Requests);
        Assert.Contains("Visual mapping designer", html);
        Assert.Contains("Connect fields", html);
        Assert.Contains("source-node", html);
        Assert.Contains("target-node", html);
        Assert.Contains("Search source paths", html);
        Assert.Contains("Search target paths", html);
        Assert.Contains("Mapped", html);
        Assert.Contains("Required", html);
        Assert.Contains("urn:source", html);
        Assert.Contains("<path", html);
        Assert.Contains("UppercaseAscii", html);
        Assert.Contains("Prefix", html);
        Assert.Contains("id:", html);
        Assert.Contains("&lt;&amp;constant&gt;", html);
        Assert.DoesNotContain("Constant: <&constant>", html);
        Assert.Contains("Add operation", html);
        Assert.Contains("Remove connection", html);
        Assert.Contains("Repeating record", html);
        Assert.Equal(original, JsonSerializer.Serialize(map, Options));
    }

    [Fact]
    public async Task SavedSchemaFailure_IsVisibleAndLeavesExistingConnectionsIntact()
    {
        var map = new XmlMappingViewModel { SourceSchemas = ["<bad>"], Fields = [new() { SourcePath = "/Input/Value", TargetPath = "Value" }] };
        var original = JsonSerializer.Serialize(map, Options);
        var html = await Render(map, new SchemaHandler { Fail = true });
        Assert.Contains("Unable to load saved schema trees", html);
        Assert.Contains("Saved mappings are preserved", html);
        Assert.Contains("Mapping connection to Value", html);
        Assert.Equal(original, JsonSerializer.Serialize(map, Options));
    }

    [Fact]
    public async Task VisualConnect_CallsExistingEditorAndRejectsDuplicateOverlappingRepeatedAndWrongRootAssignments()
    {
        var editor = new XmlMappingEditor();
        Set(editor, "Value", "{\"fields\":[]}");
        Invoke(editor, "OnParametersSet");
        var source = Tree(NativeMapImportTests.SourceXsd);
        var target = Tree(NativeMapImportTests.TargetXsd);
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "Connected", EventCallback.Factory.Create<XmlSchemaFieldPairViewModel>(new object(), pair => (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!));
        SetField(visual, "_source", Select(source, "/Order/Id"));
        SetField(visual, "_target", Select(target, "/Result/Number"));
        await (Task)Invoke(visual, "ConnectAsync")!;
        var map = (XmlMappingViewModel)GetField(editor, "_map")!;
        Assert.Equal("/sn1:Order/sn1:Id", Assert.Single(map.Fields).SourcePath);
        Assert.Equal("Number", map.Fields[0].TargetPath);
        var original = editor.Value;
        await (Task)Invoke(visual, "ConnectAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("already has a connection", (string)GetField(editor, "_error")!);
        SetField(visual, "_source", Select(source, "/Order/Item"));
        SetField(visual, "_target", Select(target, "/Result/Text"));
        await (Task)Invoke(visual, "ConnectAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("scalar", (string)GetField(editor, "_error")!);
        SetField(visual, "_source", Select(source, "/Order/Optional"));
        await (Task)Invoke(visual, "ConnectAsync")!;
        Assert.Equal(2, map.Fields.Count);
        Assert.Equal("Omit", map.Fields[1].MissingValueBehavior);
        Assert.Equal(2, map.Version);
        var output = System.Xml.Linq.XDocument.Parse(new Mulse.CompatibilityPack.XmlMappingEngine(editor.Value).Transform("<Order xmlns='urn:source'><Id>value</Id></Order>", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("value", output.Root!.Element("Number")!.Value);
        Assert.Null(output.Root.Element("Text"));
        var overlap = Select(target, "/Result/Number") with { Field = new("/n1:Result/Number/Child", "/Result/Number/Child", true, true, false, false, null) };
        var before = editor.Value;
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(Select(source, "/Order/Id"), overlap))!;
        Assert.Equal(before, editor.Value);
        Assert.Contains("overlaps", (string)GetField(editor, "_error")!);
        var wrongRoot = target.Roots.Single() with { Path = "/n1:Different" };
        await (Task)Invoke(editor, "AddSchemaFieldAsync", new XmlSchemaFieldPairViewModel(Select(source, "/Order/Id"),
            new(wrongRoot, new("/n1:Different/Text", "/Different/Text", true, true, false, false, null), target.Namespaces)))!;
        Assert.Equal(before, editor.Value);
        Assert.Contains("conflict", (string)GetField(editor, "_error")!);
        await (Task)Invoke(editor, "RemoveFieldAsync", map.Fields[1])!;
        Assert.Single(map.Fields);
    }

    [Fact]
    public async Task ReplacingInspectedTrees_ClearsSelectionsAndSchemaToolsPublishInvalidation()
    {
        using var http = new HttpClient(new SchemaHandler()) { BaseAddress = new("http://localhost/") };
        var tools = new XmlMappingSourceTools();
        Set(tools, "ApiClient", new MulseApiClient(http));
        XmlMappingTreesViewModel? published = null;
        Set(tools, "TreesChanged", EventCallback.Factory.Create<XmlMappingTreesViewModel>(new object(), trees => published = trees));
        await (Task)Invoke(tools, "SetText", NativeMapImportTests.SourceXsd, true)!;
        await (Task)Invoke(tools, "AnalyzeAsync", true)!;
        Assert.NotNull(published!.Source);
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "ApiClient", new MulseApiClient(http));
        Set(visual, "SourceTree", published.Source);
        await (Task)Invoke(visual, "OnParametersSetAsync")!;
        SetField(visual, "_source", Select(published.Source!, "/Order/Id"));
        await (Task)Invoke(tools, "SetText", "changed", true)!;
        Assert.Null(published.Source);
        Set(visual, "SourceTree", published.Source);
        await (Task)Invoke(visual, "OnParametersSetAsync")!;
        Assert.Null(GetField(visual, "_source"));
    }

    [Fact]
    public async Task SavedSchemaReload_DiscardsStaleResponsesAndAllowsExplicitRetry()
    {
        var handler = new SchemaHandler { DelayFirst = true };
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        var visual = new XmlMappingVisualDesigner();
        Set(visual, "ApiClient", new MulseApiClient(http));
        Set(visual, "Map", new XmlMappingViewModel { SourceSchemas = [NativeMapImportTests.SourceXsd] });
        var oldRequest = (Task)Invoke(visual, "OnParametersSetAsync")!;
        await handler.FirstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Set(visual, "Map", new XmlMappingViewModel { SourceSchemas = [NativeMapImportTests.TargetXsd] });
        await (Task)Invoke(visual, "OnParametersSetAsync")!;
        handler.ReleaseFirst.SetResult(true);
        await oldRequest;
        var tree = Assert.IsType<XmlSchemaTreeViewModel>(GetField(visual, "_savedSource"));
        Assert.Contains("Result", tree.Roots.Single().Name);
        handler.Fail = true;
        await (Task)Invoke(visual, "ReloadAsync")!;
        Assert.Contains("Unable to load saved schema trees", (string)GetField(visual, "_error")!);
        handler.Fail = false;
        await (Task)Invoke(visual, "ReloadAsync")!;
        Assert.Null(GetField(visual, "_error"));
        Assert.NotNull(GetField(visual, "_savedSource"));
    }

    [Fact]
    public async Task FieldLimitAndSourceRootAssertion_RejectVisualChangesWithoutMutatingSavedJson()
    {
        var editor = new XmlMappingEditor();
        Set(editor, "Value", "{\"version\":2,\"sourceRoot\":\"Different\",\"fields\":[]}");
        Invoke(editor, "OnParametersSet");
        var source = Tree(NativeMapImportTests.SourceXsd);
        var target = Tree(NativeMapImportTests.TargetXsd);
        var pair = new XmlSchemaFieldPairViewModel(Select(source, "/Order/Id"), Select(target, "/Result/Number"));
        var original = editor.Value;
        await (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("conflict", (string)GetField(editor, "_error")!);
        var model = (XmlMappingViewModel)GetField(editor, "_map")!;
        model.SourceRoot = null;
        model.Fields.AddRange(Enumerable.Range(0, 512).Select(index => new XmlFieldMappingViewModel { TargetPath = "Value" + index, Constant = "value" }));
        await (Task)Invoke(editor, "WriteAsync")!;
        original = editor.Value;
        await (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("512", (string)GetField(editor, "_error")!);
        await (Task)Invoke(editor, "AddFieldAsync")!;
        Assert.Equal(original, editor.Value);
        Assert.Equal(512, model.Fields.Count);
        Set(editor, "Value", JsonSerializer.Serialize(new XmlMappingViewModel { Namespaces = Enumerable.Range(0, 32).ToDictionary(index => "p" + index, index => "urn:test:" + index) }, Options));
        Invoke(editor, "OnParametersSet");
        original = editor.Value;
        await (Task)Invoke(editor, "AddSchemaFieldAsync", pair)!;
        Assert.Equal(original, editor.Value);
        Assert.Contains("32 prefixes", (string)GetField(editor, "_error")!);
        Assert.Equal(3, XmlMappingGraph.Key("/s:Root/s:Id", new Dictionary<string, string> { ["s"] = "urn:x}/{}Name" }).Split('/').Length);
    }

    [Fact]
    public async Task SchemaConstant_UsesExistingNamespaceAndRejectsOverlapRootAndFieldLimit()
    {
        var target = Tree(NativeMapImportTests.TargetXsd);
        var selection = Select(target, "/Result/Number");
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "t:Result", Namespaces = new() { ["t"] = "urn:target" }
        }, Options);
        var editor = new XmlMappingEditor { Value = original };
        Invoke(editor, "OnParametersSet");
        await (Task)Invoke(editor, "AddSchemaConstantAsync", selection)!;
        var saved = JsonSerializer.Deserialize<XmlMappingViewModel>(editor.Value, Options)!;
        Assert.Equal("Number", Assert.Single(saved.Fields).TargetPath);
        Assert.Equal("", saved.Fields[0].Constant);
        Assert.Equal("urn:target", saved.Namespaces["t"]);
        var after = editor.Value;
        await (Task)Invoke(editor, "AddSchemaConstantAsync", selection)!;
        Assert.Equal(after, editor.Value);
        Assert.Contains("overlaps", (string)GetField(editor, "_error")!);
        var wrongRoot = selection with { Root = selection.Root with { Path = "/n1:Other" }, Field = selection.Field with { Path = "/n1:Other/Number" } };
        await (Task)Invoke(editor, "AddSchemaConstantAsync", wrongRoot)!;
        Assert.Equal(after, editor.Value);
        Assert.Contains("conflict", (string)GetField(editor, "_error")!);
        var map = (XmlMappingViewModel)GetField(editor, "_map")!;
        map.Fields.AddRange(Enumerable.Range(0, 511).Select(index => new XmlFieldMappingViewModel { TargetPath = "Other" + index, Constant = "value" }));
        await (Task)Invoke(editor, "WriteAsync")!;
        var full = editor.Value;
        await (Task)Invoke(editor, "AddSchemaConstantAsync", selection)!;
        Assert.Equal(full, editor.Value);
        Assert.Contains("512", (string)GetField(editor, "_error")!);
    }

    [Fact]
    public async Task CanvasCards_ShowOnlyEnclosingScopesAndReserveSpaceForTheirNodes()
    {
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Row" }],
            RecordConditions = [new() { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } }],
            Fields =
            [
                new() { TargetPath = "Row/Value", Expression = XmlFormula.Starter(), Condition = new() { Kind = "Constant", Constant = "true" }, Operations = [new() { Kind = "Trim" }] },
                new() { TargetPath = "RowOther/Value", Constant = "unchanged" }
            ]
        };
        var html = await Render(map, new SchemaHandler());
        var canvas = html[html.IndexOf("class=\"visual-canvas\"", StringComparison.Ordinal)..];
        Assert.Contains("Edit canvas repeat Row for Row/Value", canvas);
        Assert.Contains("Edit canvas record condition Row for Row/Value", canvas);
        Assert.Contains("Edit canvas field condition for Row/Value", canvas);
        Assert.DoesNotContain("Edit canvas repeat Row for RowOther/Value", canvas);
        Assert.DoesNotContain("Edit canvas record condition Row for RowOther/Value", canvas);
        Assert.DoesNotContain("Edit canvas field condition for RowOther/Value", canvas);
        Assert.Contains("style=\"top: 276px\"", canvas);
        Assert.Contains("class=\"operation-node\"", canvas);
    }

    private static async Task<string> Render(XmlMappingViewModel map, SchemaHandler handler)
    {
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<XmlMappingVisualDesigner>(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(XmlMappingVisualDesigner.Map)] = map }))).ToHtmlString());
    }

    private sealed class SchemaHandler : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public bool DelayFirst { get; init; }
        public TaskCompletionSource<bool> FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/flow-designer/xml-mapping/schemas", request.RequestUri!.AbsolutePath);
            var count = ++Requests;
            if (Fail) return new(HttpStatusCode.BadRequest) { Content = System.Net.Http.Json.JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = "Invalid schema" }) };
            var body = JsonSerializer.Deserialize<XmlSchemaAnalysisRequestViewModel>(await request.Content!.ReadAsStringAsync(cancellationToken), Options)!;
            if (DelayFirst && count == 1)
            {
                FirstStarted.SetResult(true);
                await ReleaseFirst.Task.WaitAsync(cancellationToken);
            }
            return new(HttpStatusCode.OK) { Content = System.Net.Http.Json.JsonContent.Create(XmlSchemaInspector.Analyze(body.Schemas)) };
        }
    }

    private static void Set(object target, string name, object? value) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);
    private static void SetField(object target, string name, object? value) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);
    private static object? GetProperty(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(target);
    private static object? GetField(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target);
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
}
