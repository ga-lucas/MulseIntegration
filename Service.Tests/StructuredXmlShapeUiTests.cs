using System.Reflection;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Mulse.Modules.Mapping;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class StructuredXmlShapeUiTests
{
    [Fact]
    public void MapShapeProposalIsReviewedUndoableAndProducesNestedOutput()
    {
        var map = new ParsedDataMap { Fields =
        [
            new() { Kind = "Array", TargetPath = "/Rows", Fields =
            [new() { Kind = "Array", TargetPath = "/Items", Fields = [new() { TargetPath = "/Value", SourcePath = "/source" }] }] },
            new() { Kind = "Constant", TargetPath = "/Note", ConstantJson = "\"private-value\"" }
        ] };
        using var editor = Editor("{\"root\":{\"name\":\"Out\"}}", "{}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), System.Text.Json.JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions));
        var before = Assert.IsType<string>(Get(editor, "_draftSnapshot"));
        Invoke(editor, "ProposeMapShape");
        Assert.Null(Get(editor, "_error"));
        Assert.NotNull(Get(editor, "_mapShapeProposal"));
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Assert.Empty(editor.SharedInputs!.Entries);
        Invoke(editor, "ConfirmMapShape");
        var after = Assert.IsType<string>(Get(editor, "_draftSnapshot"));
        Assert.DoesNotContain("private-value", after, StringComparison.Ordinal);
        var actual = XElement.Parse(Render(editor, "{\"Rows\":[{\"Items\":[{\"Value\":\"A\"},{\"Value\":\"B\"}]},{\"Items\":[{\"Value\":\"C\"}]}],\"Note\":\"hello\"}"));
        Assert.True(XNode.DeepEquals(XElement.Parse("<Out><Rows><Items><Value>A</Value></Items><Items><Value>B</Value></Items></Rows><Rows><Items><Value>C</Value></Items></Rows><Note>hello</Note></Out>"), actual));
        Assert.Throws<ArgumentException>(() => Render(editor, "{\"Rows\":[],\"Note\":null}"));
        Invoke(editor, "UndoDraft");
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Invoke(editor, "RedoDraft");
        Assert.Equal(after, Get(editor, "_draftSnapshot"));
    }

    [Theory]
    [InlineData("map")]
    [InlineData("pending")]
    [InlineData("shape")]
    public void MapShapeProposalRejectsChangesDuringReview(string changed)
    {
        using var editor = Editor("{\"root\":{\"name\":\"Out\"}}", "{}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), "{\"fields\":[{\"targetPath\":\"/Value\",\"sourcePath\":\"/Value\"}]}");
        var before = Get(editor, "_draftSnapshot");
        Invoke(editor, "ProposeMapShape");
        Assert.NotNull(Get(editor, "_mapShapeProposal"));
        if (changed == "map") SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), "{}");
        else if (changed == "pending") editor.SharedInputs!.Set(new object(), "Other mapping draft", "pending");
        else { Draft(editor).Root!.Name = "Changed"; Invoke(editor, "MarkDirty"); before = Get(editor, "_draftSnapshot"); }
        Invoke(editor, "ConfirmMapShape");
        Assert.Contains("changed during review", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Assert.Empty(Draft(editor).Root!.Children);
    }

    [Theory]
    [InlineData("{\"fields\":[{\"kind\":\"Constant\",\"targetPath\":\"/Bad~1Name\",\"constantJson\":\"1\"}]}")]
    [InlineData("{\"fields\":[{\"kind\":\"Constant\",\"targetPath\":\"/Value\",\"constantJson\":\"null\"}]}")]
    [InlineData("{\"fields\":[{\"kind\":\"Constant\",\"targetPath\":\"/Value\",\"constantJson\":\"[]\"}]}")]
    public void MapShapeProposalRejectsUnrepresentableNamesAndUnknownShapes(string map)
    {
        using var editor = Editor("{\"root\":{\"name\":\"Out\"}}", "{}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), map);
        var before = Get(editor, "_draftSnapshot");
        Invoke(editor, "ProposeMapShape");
        Assert.Contains("Cannot propose outputs", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Null(Get(editor, "_mapShapeProposal"));
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Assert.Empty(editor.SharedInputs!.Entries);
    }

    [Fact]
    public void MapShapeProposalDoesNotReplaceExistingOutput()
    {
        using var editor = Editor("{\"root\":{\"name\":\"Out\",\"children\":[{\"name\":\"Keep\"}]}}", "{}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), "{\"fields\":[{\"targetPath\":\"/Value\",\"sourcePath\":\"/Value\"}]}");
        var before = Get(editor, "_draftSnapshot");
        Invoke(editor, "ProposeMapShape");
        Assert.Contains("root must be empty", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Assert.Single(Draft(editor).Root!.Children);
    }

    [Fact]
    public void MapOutputHintsAreTransientScopedAndInvalidatedWhenTheMapChanges()
    {
        var map = new ParsedDataMap { Fields =
        [
            new() { Kind = "Array", TargetPath = "/rows", Fields =
            [new() { Kind = "Array", TargetPath = "/a~1b", Fields = [new() { TargetPath = "/value~0name" }] }] },
            new() { Kind = "Constant", TargetPath = "/literal", ConstantJson = "{\"sensitive\":\"not-a-hint\"}" }
        ] };
        var json = System.Text.Json.JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
        using var editor = new StructuredXmlShapeEditor();
        SetParameter(editor, nameof(StructuredXmlShapeEditor.Owner), new Dictionary<string, string>());
        SetParameter(editor, nameof(StructuredXmlShapeEditor.Value), "{\"root\":{\"name\":\"Out\"}}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), json);
        SetParameter(editor, nameof(StructuredXmlShapeEditor.SharedInputs), new PendingMappingInputs());
        Invoke(editor, "OnParametersSet");
        Set(editor, "_sample", "{\"saved\":\"example\"}");
        Invoke(editor, "DiscoverMappingOutputs");
        Assert.Null(Get(editor, "_error"));
        Assert.Equal("{\"saved\":\"example\"}", Get(editor, "_sample"));
        var hints = Assert.IsType<JsonObject>(Get(editor, "_sampleNode"));
        Assert.Equal("", hints["rows"]![0]!["a/b"]![0]!["value~name"]!.GetValue<string>());
        Assert.Equal("", hints["literal"]!["sensitive"]!.GetValue<string>());
        Assert.DoesNotContain("not-a-hint", hints.ToJsonString(), StringComparison.Ordinal);
        Assert.Empty(editor.SharedInputs!.Entries);
        Assert.False(Assert.IsType<bool>(Get(editor, "_dirty")));
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), "{}");
        Invoke(editor, "OnParametersSet");
        Assert.Null(Get(editor, "_sampleNode"));
        Assert.False(Assert.IsType<bool>(Get(editor, "_hintsAvailable")));
        Assert.Equal("{\"saved\":\"example\"}", Get(editor, "_sample"));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"version\":1,\"version\":1}")]
    [InlineData("{\"version\":2}")]
    public void InvalidMapOutputHintsReportErrorsWithoutReplacingExistingSampleHints(string map)
    {
        using var editor = Editor("{\"root\":{\"name\":\"Out\"}}", "{\"existing\":1}");
        var original = Get(editor, "_sampleNode");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), map);
        Invoke(editor, "DiscoverMappingOutputs");
        Assert.Contains("Cannot discover current map outputs", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Same(original, Get(editor, "_sampleNode"));
        Assert.Equal("{\"existing\":1}", Get(editor, "_sample"));
        Assert.Empty(editor.SharedInputs!.Entries);
    }

    [Theory]
    [InlineData(255, true)]
    [InlineData(256, false)]
    public void MapOutputHintsEnforceNodeLimitWithoutReplacingSample(int properties, bool accepted)
    {
        var constant = new JsonObject();
        for (var index = 0; index < properties; index++) constant[$"field{index}"] = "secret";
        var map = new ParsedDataMap { Fields = [new() { Kind = "Constant", TargetPath = "/output", ConstantJson = constant.ToJsonString() }] };
        using var editor = Editor("{\"root\":{\"name\":\"Out\"}}", "{\"existing\":1}");
        var original = Get(editor, "_sampleNode");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.MappingJson), System.Text.Json.JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions));
        Invoke(editor, "DiscoverMappingOutputs");
        Assert.Equal("{\"existing\":1}", Get(editor, "_sample"));
        Assert.Empty(editor.SharedInputs!.Entries);
        if (accepted)
        {
            Assert.Null(Get(editor, "_error"));
            var hints = Assert.IsType<JsonObject>(Get(editor, "_sampleNode"));
            Assert.Equal(properties, hints["output"]!.AsObject().Count);
            Assert.DoesNotContain("secret", hints.ToJsonString(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Same(original, Get(editor, "_sampleNode"));
            Assert.Contains("exceed 256 nodes", Assert.IsType<string>(Get(editor, "_error")));
        }
    }

    [Fact]
    public void TargetSchemaSuggestionsRequireExplicitCreationAndRejectStaleSelections()
    {
        var fields = new XmlSchemaFieldViewModel[]
        {
            new("/n1:Out", "/Out", false, true, false, false, null),
            new("/n1:Out/n1:Line", "/Out/Line", false, true, true, false, null, SelfRepeating: true),
            new("/n1:Out/n1:Line/n1:Id", "/Out/Line/Id", true, true, true, false, null)
        };
        var schema = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["n1"] = "urn:target" }, [new("Out", "/n1:Out", fields)]);
        using var editor = Editor("", "{}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.TargetSchema), schema);
        var root = Assert.Single(StructuredXmlSchemaHints.TargetCandidates(schema, []));
        Invoke(editor, "UseSuggestedRoot", schema, (int)Get(editor, "_revision")!, root);
        Assert.Null(Get(editor, "_draft"));
        Assert.Equal("{urn:target}Out", Get(editor, "_rootName"));
        Invoke(editor, "Start");
        var parent = Draft(editor).Root!;
        var line = Assert.Single(StructuredXmlSchemaHints.TargetCandidates(schema, [parent.Name]));
        Invoke(editor, "UseSuggestedOutput", schema, parent, (int)Get(editor, "_revision")!, line);
        Assert.Empty(parent.Children);
        Assert.Equal("Repeat", Get(editor, "_newKind"));
        Invoke(editor, "Add", parent);
        Assert.True(Assert.Single(parent.Children).Repeat);
        Invoke(editor, "SelectElement", new ChangeEventArgs { Value = "0/0" });
        var child = Assert.Single(parent.Children);
        var id = Assert.Single(StructuredXmlSchemaHints.TargetCandidates(schema, [parent.Name, child.Name]));
        var revision = (int)Get(editor, "_revision")!;
        SetParameter(editor, nameof(StructuredXmlShapeEditor.TargetSchema), new XmlSchemaTreeViewModel(schema.Namespaces, schema.Roots));
        Invoke(editor, "UseSuggestedOutput", schema, child, revision, id);
        Assert.Equal("", Get(editor, "_newName"));
        Assert.Empty(child.Children);
        Assert.Contains("suggestion changed", Assert.IsType<string>(Get(editor, "_error")));
    }

    [Fact]
    public void ImportedEmitEmptyShapeIsEditableAndPreservesMissingAndNullSemantics()
    {
        const string shape = """{"root":{"name":"r","children":[{"name":"group","path":"/group","emitEmpty":true,"missing":"Omit","null":"Omit","children":[{"name":"label","text":{"path":"/label","missing":"Empty"}}]}]}}""";
        using var editor = Editor(shape, "{}");
        var group = Draft(editor).Root!.Children[0];
        Assert.True(group.EmitEmpty);
        Assert.Equal("", Assert.Single(Assert.Single(XElement.Parse(Render(editor, "{}")).Elements("group")).Elements("label")).Value);
        Assert.Empty(XElement.Parse(Render(editor, "{\"group\":null}")).Elements());
        group.EmitEmpty = false;
        Invoke(editor, "MarkDirty");
        Assert.Empty(XElement.Parse(Render(editor, "{}")).Elements());
        Invoke(editor, "UndoDraft");
        Assert.True(Draft(editor).Root!.Children[0].EmitEmpty);
        Assert.Equal("", Assert.Single(Assert.Single(XElement.Parse(Render(editor, "{}")).Elements("group")).Elements("label")).Value);
    }

    [Fact]
    public void StructuredXmlSampleUsesSharedTreePathsForGraphicalMapping()
    {
        const string xml = "<Input id='42'><Name>Ada</Name></Input>";
        using var editor = Editor("""{"root":{"name":"Result","children":[{"name":"Name","text":{}}]}}""", "{}");
        Invoke(editor, "SampleFormatChanged", new ChangeEventArgs { Value = "Xml" });
        Set(editor, "_sample", xml);
        Invoke(editor, "DiscoverSample");
        Assert.Null(Get(editor, "_error"));
        Assert.True(StructuredXml.IsStructuredDocument(Assert.IsType<JsonObject>(Get(editor, "_sampleNode"))));
        var sourcePath = "xml:/Input/Name/text()";
        Invoke(editor, "ConnectCanvasPaths", (sourcePath, "/Name"));
        Assert.Null(Get(editor, "_error"));
        Assert.Equal(sourcePath, Draft(editor).Root!.Children[0].Text!.Path);
        Assert.Equal("<Result><Name>Ada</Name></Result>", Render(editor, xml));
        Assert.DoesNotContain("Ada", editor.SharedInputs!.Entries.Single().Text);
    }

    [Fact]
    public void XmlSampleOverTheSharedDiscoveryLimitIsRejectedBeforeRenderingHints()
    {
        using var editor = new StructuredXmlShapeEditor();
        SetParameter(editor, nameof(StructuredXmlShapeEditor.Value), "{\"root\":{\"name\":\"Result\"}}");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.SharedInputs), new PendingMappingInputs());
        Invoke(editor, "RefreshScope"); Invoke(editor, "Load");
        Invoke(editor, "SampleFormatChanged", new ChangeEventArgs { Value = "Xml" });
        Set(editor, "_sample", "<Input " + string.Join(" ", Enumerable.Range(0, 257).Select(index => $"a{index}='x'")) + "/>" );

        Invoke(editor, "DiscoverSample");

        Assert.False(Assert.IsType<bool>(Get(editor, "_hintsAvailable")));
        Assert.Contains("more than 256 discoverable paths", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Null(Get(editor, "_sampleNode"));
    }

    [Fact]
    public void NestedXmlRepeatsCanMapFieldsFromASingleObservedItem()
    {
        const string xml = "<Input><Group><Item><Value>A</Value></Item></Group></Input>";
        using var editor = Editor("""{"root":{"name":"Result","children":[{"name":"Group","path":"xml:/Input/Group","repeat":true,"children":[{"name":"Item","path":"xml:/Item","repeat":true,"children":[{"name":"Value","text":{}}]}]}]}}""", "{}");
        Invoke(editor, "SampleFormatChanged", new ChangeEventArgs { Value = "Xml" });
        Set(editor, "_sample", xml);
        Invoke(editor, "DiscoverSample");
        Invoke(editor, "SelectElement", new ChangeEventArgs { Value = "0/0/0/0" });
        Invoke(editor, "ConnectCanvasPaths", ("xml:/Value/text()", "/text()"));
        Assert.Null(Get(editor, "_error"));
        Assert.Equal("xml:/Value/text()", Draft(editor).Root!.Children[0].Children[0].Children[0].Text!.Path);
        Assert.Equal("<Result><Group><Item><Value>A</Value></Item></Group></Result>", Render(editor, xml));
    }

    [Fact]
    public void GraphicalObjectScopeAndChildValueUseRelativePointersAndPreserveGrouping()
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"customer","children":[{"name":"name"}]}]}}""",
            """{"customer":{"first":"Ada"}}""");
        Set(editor, "_connectionKind", "Object");
        Invoke(editor, "ConnectCanvasPaths", ("/customer", "/customer"));
        Assert.Null(Get(editor, "_error"));
        Set(editor, "_canvasOutput", "/customer");
        Invoke(editor, "OpenCanvasOutput");
        Assert.Equal("0/0", Get(editor, "_selectedKey"));
        Assert.Equal("Value", Get(editor, "_connectionKind"));
        Invoke(editor, "ConnectCanvasPaths", ("/first", "/name"));
        Assert.Null(Get(editor, "_error"));
        Assert.Equal("<r><customer><name>Ada</name></customer></r>", Render(editor, """{"customer":{"first":"Ada"}}"""));
        Assert.Single(editor.SharedInputs!.Entries);
        Assert.DoesNotContain("Ada", editor.SharedInputs.Entries.Single().Text);
        Invoke(editor, "OpenParent");
        Assert.Equal("0", Get(editor, "_selectedKey"));
    }

    [Fact]
    public void ExplicitNestedRepeatsRetainParentGroupingAndNullPolicies()
    {
        const string sample = """{"groups":[null,{"items":[null,{"id":"A"},{"id":"B"}]},{"items":[{"id":"C"}]}]}""";
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"group","null":"Omit","children":[{"name":"item","null":"Omit","children":[{"name":"id"}]}]}]}}""", sample);
        Set(editor, "_connectionKind", "Repeat");
        Invoke(editor, "ConnectCanvasPaths", ("/groups", "/group"));
        Set(editor, "_canvasOutput", "/group");
        Invoke(editor, "OpenCanvasOutput");
        Set(editor, "_connectionKind", "Repeat");
        Invoke(editor, "ConnectCanvasPaths", ("/items", "/item"));
        Set(editor, "_canvasOutput", "/item");
        Invoke(editor, "OpenCanvasOutput");
        Invoke(editor, "ConnectCanvasPaths", ("/id", "/id"));
        Assert.Null(Get(editor, "_error"));
        var output = XDocument.Parse(Render(editor, sample));
        var groups = output.Root!.Elements("group").ToArray();
        Assert.Equal(2, groups.Length);
        Assert.Equal(new[] { "A", "B" }, groups[0].Descendants("id").Select(element => element.Value));
        Assert.Equal(new[] { "C" }, groups[1].Descendants("id").Select(element => element.Value));
    }

    [Fact]
    public void NamespacedTargetIdentityEscapesSlashesWithoutChangingXmlNames()
    {
        using var editor = Editor("""{"root":{"name":"r","attributes":[{"name":"{https://example.test/a}id"}],"children":[{"name":"{https://example.test/a}name"}]}}""",
            """{"a/b":"value"}""");
        Invoke(editor, "ConnectCanvasPaths", ("/a~1b", "/@{https:~1~1example.test~1a}id"));
        Assert.Null(Get(editor, "_error"));
        Invoke(editor, "ConnectCanvasPaths", ("/a~1b", "/{https:~1~1example.test~1a}name"));
        Assert.Null(Get(editor, "_error"));
        var output = XDocument.Parse(Render(editor, """{"a/b":"value"}"""));
        XNamespace ns = "https://example.test/a";
        Assert.Equal("value", output.Root!.Attribute(ns + "id")!.Value);
        Assert.Equal("value", output.Root.Element(ns + "name")!.Value);
    }

    [Theory]
    [InlineData("/object", "not a scalar")]
    [InlineData("/array", "not a scalar")]
    [InlineData("/unavailable", "source choice")]
    public void InvalidGraphicalSourceDoesNotMutateShapeOrCreatePendingDraft(string source, string error)
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"value"}]}}""",
            """{"object":{"x":1},"array":[1],"x":1}""");
        var before = Get(editor, "_draftSnapshot");
        Invoke(editor, "ConnectCanvasPaths", (source, "/value"));
        Assert.Contains(error, Assert.IsType<string>(Get(editor, "_error")));
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Assert.Empty(editor.SharedInputs!.Entries);
        Assert.False(Assert.IsType<bool>(Get(editor, "_dirty")));
    }

    [Fact]
    public void DuplicateOutputNamesAreRejectedWithoutChoosingOneSibling()
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"value"},{"name":"value"}]}}""", """{"x":1}""");
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/value"));
        Assert.Contains("unambiguous", Assert.IsType<string>(Get(editor, "_error")));
        Assert.All(Draft(editor).Root!.Children, child => Assert.Null(child.Text));
        Assert.Empty(editor.SharedInputs!.Entries);
    }

    [Fact]
    public void ExistingNestedScopeAndDifferentValueBindingsAreNotOverwritten()
    {
        using var editor = Editor("""{"root":{"name":"r","attributes":[{"name":"id","path":"/x"}],"children":[{"name":"nested","path":"/object","children":[{"name":"value"}]}]}}""",
            """{"x":1,"y":2,"object":{"x":3}}""");
        var before = Get(editor, "_draftSnapshot");
        Invoke(editor, "ConnectCanvasPaths", ("/y", "/@id"));
        Assert.Contains("already has a connection", Assert.IsType<string>(Get(editor, "_error")));
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/nested"));
        Assert.Contains("source scope is preserved", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Equal(before, Get(editor, "_draftSnapshot"));
        Assert.Empty(editor.SharedInputs!.Entries);
    }

    [Fact]
    public void UndoToAppliedBaselineClearsPendingAndRedoRestoresOnlyTheDraft()
    {
        using var editor = Editor("""{"root":{"name":"r","attributes":[{"name":"id"}]}}""", """{"x":1}""");
        var original = editor.Value;
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/@id"));
        var edited = Get(editor, "_draftSnapshot");
        Assert.Single(editor.SharedInputs!.Entries);
        Invoke(editor, "UndoDraft");
        Assert.Empty(editor.SharedInputs.Entries);
        Assert.False(Assert.IsType<bool>(Get(editor, "_dirty")));
        Assert.Equal("", Draft(editor).Root!.Attributes[0].Path);
        Invoke(editor, "RedoDraft");
        Assert.Equal(edited, Get(editor, "_draftSnapshot"));
        Assert.Equal("/x", Draft(editor).Root!.Attributes[0].Path);
        Assert.Single(editor.SharedInputs.Entries);
        Assert.Equal(original, editor.Value);
        var revision = Get(editor, "_revision");
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/@id"));
        Assert.Equal(revision, Get(editor, "_revision"));
    }

    [Fact]
    public void ChangedSampleClearsSelectedFieldsAndScopeChangesResetConnectionKind()
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"nested"}]}}""", """{"x":1}""");
        Set(editor, "_canvasInput", "/x"); Set(editor, "_canvasOutput", "/nested"); Set(editor, "_connectionKind", "Repeat");
        Invoke(editor, "SampleChanged", new ChangeEventArgs { Value = "{\"y\":2}" });
        Assert.Null(Get(editor, "_canvasInput")); Assert.Null(Get(editor, "_canvasOutput"));
        Invoke(editor, "DiscoverSample");
        Invoke(editor, "SelectElement", new ChangeEventArgs { Value = "0/0" });
        Assert.Equal("Value", Get(editor, "_connectionKind"));
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/text()"));
        Assert.Contains("source choice", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Empty(editor.SharedInputs!.Entries);
    }

    [Theory]
    [InlineData("_busy")]
    [InlineData("_stale")]
    public void UnavailableEditorDoesNotAcceptGraphicalChanges(string flag)
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"value"}]}}""", """{"x":1}""");
        Set(editor, flag, true);
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/value"));
        Assert.Contains("reopen", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Empty(editor.SharedInputs!.Entries);
        Assert.Null(Draft(editor).Root!.Children[0].Text);
    }

    [Theory]
    [InlineData("Text", "Value")]
    [InlineData("Object", "Object")]
    [InlineData("Repeat", "Repeat")]
    [InlineData("Attribute", "Value")]
    public void AddingOutputStaysInParentAndPreselectsItsConnectionKind(string kind, string connectionKind)
    {
        using var editor = Editor("""{"root":{"name":"r"}}""", """{"x":1}""");
        Set(editor, "_canvasInput", "/x"); Set(editor, "_newKind", kind); Set(editor, "_newName", "{https://example.test/a}new");
        Invoke(editor, "Add", Draft(editor).Root);
        Assert.Equal("0", Get(editor, "_selectedKey"));
        Assert.Null(Get(editor, "_canvasInput"));
        Assert.Equal(kind == "Attribute" ? "/@{https:~1~1example.test~1a}new" : "/{https:~1~1example.test~1a}new", Get(editor, "_canvasOutput"));
        Assert.Equal(connectionKind, Get(editor, "_connectionKind"));
        Assert.Single(editor.SharedInputs!.Entries);
        Assert.Equal("", Get(editor, "_newName"));
        if (kind != "Attribute")
        {
            var child = Assert.Single(Draft(editor).Root!.Children);
            Assert.Equal(kind == "Repeat", child.Repeat);
            Assert.Equal(kind == "Text", child.Text is not null);
        }
    }

    [Fact]
    public void ViewNavigationIsNotAMutationAndHiddenDesignCannotAcceptConnections()
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"value"}]}}""", """{"x":1}""");
        var source = editor.Value; var snapshot = Get(editor, "_draftSnapshot");
        Set(editor, "_canvasInput", "/x"); Set(editor, "_canvasOutput", "/value");
        var view = Field("_view").FieldType;
        Invoke(editor, "SetView", Enum.Parse(view, "Test"));
        Assert.Null(Get(editor, "_canvasInput")); Assert.Null(Get(editor, "_canvasOutput"));
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/value"));
        Assert.Contains("reopen", Assert.IsType<string>(Get(editor, "_error")));
        Invoke(editor, "SetView", Enum.Parse(view, "Source"));
        Invoke(editor, "SetView", Enum.Parse(view, "Design"));
        Assert.Equal(source, editor.Value); Assert.Equal(snapshot, Get(editor, "_draftSnapshot"));
        Assert.Empty(editor.SharedInputs!.Entries);
        Assert.Empty(Assert.IsType<List<string>>(Get(editor, "_undo")));
    }

    [Fact]
    public void ChangedOwnerAndPendingOutputNameCannotReceiveGraphicalMutations()
    {
        using var editor = Editor("""{"root":{"name":"r","children":[{"name":"value"}]}}""", """{"x":1}""");
        var snapshot = Get(editor, "_draftSnapshot");
        Set(editor, "_newName", "pending");
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/value"));
        Assert.Contains("pending input", Assert.IsType<string>(Get(editor, "_error")));
        Set(editor, "_newName", "");
        SetParameter(editor, nameof(StructuredXmlShapeEditor.Owner), new Dictionary<string, string> { ["custom"] = "new owner" });
        Invoke(editor, "ConnectCanvasPaths", ("/x", "/value"));
        Assert.Contains("reopen", Assert.IsType<string>(Get(editor, "_error")));
        Assert.Equal(snapshot, Get(editor, "_draftSnapshot"));
        Assert.Empty(editor.SharedInputs!.Entries);
    }

    private static StructuredXmlShapeEditor Editor(string shape, string sample)
    {
        var editor = new StructuredXmlShapeEditor();
        SetParameter(editor, nameof(StructuredXmlShapeEditor.Value), shape);
        SetParameter(editor, nameof(StructuredXmlShapeEditor.SharedInputs), new PendingMappingInputs());
        Invoke(editor, "RefreshScope"); Invoke(editor, "Load");
        Set(editor, "_sample", sample); Invoke(editor, "DiscoverSample");
        Assert.Null(Get(editor, "_error"));
        return editor;
    }

    private static string Render(StructuredXmlShapeEditor editor, string sample)
    {
        var token = TestContext.Current.CancellationToken;
        var shape = StructuredXmlShape.Read(Assert.IsType<string>(Get(editor, "_draftSnapshot")));
        var format = Assert.IsType<string>(Get(editor, "_sampleFormat"));
        JsonNode? input = format == "Xml" ? StructuredXml.Parse(sample, token) : JsonNode.Parse(sample);
        return StructuredXml.Render(shape.Build(input, token), token);
    }

    private static StructuredXmlShapeViewModel Draft(StructuredXmlShapeEditor editor) => Assert.IsType<StructuredXmlShapeViewModel>(Get(editor, "_draft"));
    private static object? Get(object instance, string name) => Field(name).GetValue(instance);
    private static void Set(object instance, string name, object? value) => Field(name).SetValue(instance, value);
    private static void SetParameter(StructuredXmlShapeEditor editor, string name, object value) => typeof(StructuredXmlShapeEditor).GetProperty(name)!.SetValue(editor, value);
    private static FieldInfo Field(string name) => typeof(StructuredXmlShapeEditor).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static object? Invoke(object instance, string name, params object?[] args) => typeof(StructuredXmlShapeEditor).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(instance, args);
}
