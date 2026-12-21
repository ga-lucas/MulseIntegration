using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingPrimingUiTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task XsltSchemaPrimerInspectsBothEndsWithoutAttachingOrChangingSource()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var primer = new MappingSchemaPrimer();
        Property(primer, "ApiClient").SetValue(primer, new MulseApiClient(http));
        Property(primer, "Owner").SetValue(primer, new Dictionary<string, string>());
        Invoke(primer, "OnParametersSet");
        const string source = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Input\" type=\"xs:string\"/></xs:schema>";
        const string target = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Output\" type=\"xs:string\"/></xs:schema>";
        Field(primer, "_sourceSchema").SetValue(primer, source);
        Field(primer, "_targetSchema").SetValue(primer, target);

        await (Task)Invoke(primer, "AnalyzeAsync", true)!;
        await (Task)Invoke(primer, "AnalyzeAsync", false)!;

        var sourceTree = Assert.IsType<XmlSchemaTreeViewModel>(Field(primer, "_sourceTree").GetValue(primer));
        var targetTree = Assert.IsType<XmlSchemaTreeViewModel>(Field(primer, "_targetTree").GetValue(primer));
        Assert.Equal("Input", Assert.Single(sourceTree.Roots).Name);
        Assert.Equal("Output", Assert.Single(targetTree.Roots).Name);
        Assert.Same(sourceTree, primer.GetSourceTree(primer.Owner));
        Assert.Null(primer.GetSourceTree(new Dictionary<string, string>()));
        Assert.Equal(new[] { source, target }, handler.Schemas);
        Assert.Equal(source, Field(primer, "_sourceSchema").GetValue(primer));
        Assert.Equal(target, Field(primer, "_targetSchema").GetValue(primer));
        Assert.Null(Field(primer, "_error").GetValue(primer));
        Invoke(primer, "OnParametersSet");
        Assert.Same(sourceTree, Field(primer, "_sourceTree").GetValue(primer));
        Assert.Same(targetTree, Field(primer, "_targetTree").GetValue(primer));
        Assert.Equal(source, Field(primer, "_sourceSchema").GetValue(primer));
        Assert.Equal(target, Field(primer, "_targetSchema").GetValue(primer));
        Invoke(primer, "SetSchema", source + " ", true);
        Assert.Null(primer.GetSourceTree(primer.Owner));
    }

    [Fact]
    public void XsltSampleHints_AreBoundedAndScopedToTheirOwner()
    {
        var session = new MappingWorkspaceSession(); session.BeginDraft("sample hints");
        using var primer = new MappingSchemaPrimer();
        Property(primer, "MappingWorkspace").SetValue(primer, session);
        Property(primer, "ParentOwnerScope").SetValue(primer, session.Root);
        var first = new Dictionary<string, string> { ["xsltText"] = "first" };
        var second = new Dictionary<string, string> { ["xsltText"] = "second" };
        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        Invoke(primer, "SetSourceSample", "<Input xmlns='urn:input'><Value>one</Value></Input>");
        Invoke(primer, "InspectSourceSample");
        var tree = Assert.IsType<XmlSchemaTreeViewModel>(primer.GetSourceSampleTree(first));
        Assert.Single(Assert.Single(tree.Roots).Fields);
        Assert.Null(primer.GetSourceSampleTree(second));
        Property(primer, "Owner").SetValue(primer, second);
        Invoke(primer, "OnParametersSet");
        Assert.Null(primer.GetSourceSampleTree(second));
        Assert.Equal("", Field(primer, "_sourceSample").GetValue(primer));
        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        Assert.NotNull(primer.GetSourceSampleTree(first));
        Invoke(primer, "SetSourceSample", "<!DOCTYPE Input [<!ENTITY x 'bad'>]><Input>&x;</Input>");
        Assert.Null(primer.GetSourceSampleTree(first));
        Invoke(primer, "InspectSourceSample");
        Assert.Null(primer.GetSourceSampleTree(first));
        Assert.Contains("prohibited", (string)Field(primer, "_error").GetValue(primer)!);
        Invoke(primer, "SetSourceSample", new string('x', XmlMappingGraph.MaxInteractiveSampleCharacters + 1));
        Assert.Contains("limited", (string)Field(primer, "_error").GetValue(primer)!);
        Assert.Equal("first", first["xsltText"]);
    }

    [Fact]
    public void XsltTestSampleDiscovery_RejectsInvalidOrStaleInputWithoutReplacingHints()
    {
        using var primer = new MappingSchemaPrimer();
        var owner = new object();
        Property(primer, "Owner").SetValue(primer, owner);
        Invoke(primer, "OnParametersSet");
        const string sample = "<Input><Value/></Input>";
        Invoke(primer, "SetSourceSample", sample);
        Invoke(primer, "InspectSourceSample");
        var tree = Assert.IsType<XmlSchemaTreeViewModel>(primer.GetSourceSampleTree(owner));

        Assert.Contains("owner changed", primer.InspectTestSample(new object(), sample));
        Assert.Contains("not well formed", primer.InspectTestSample(owner, "<Input>"));
        Assert.Contains("limited", primer.InspectTestSample(owner, new string('x', XmlMappingGraph.MaxInteractiveSampleCharacters + 1)));
        Assert.Same(tree, primer.GetSourceSampleTree(owner));
        Assert.Equal(sample, Field(primer, "_sourceSample").GetValue(primer));
    }

    [Theory]
    [InlineData("", "Paste a sample")]
    [InlineData("<Input>", "not well formed")]
    public void XsltSampleHints_InvalidInputNeverProducesHints(string sample, string message)
    {
        using var primer = new MappingSchemaPrimer();
        var owner = new object();
        Property(primer, "Owner").SetValue(primer, owner);
        Invoke(primer, "OnParametersSet");
        Invoke(primer, "SetSourceSample", "<Input><Value/></Input>");
        Invoke(primer, "InspectSourceSample");
        Assert.NotNull(primer.GetSourceSampleTree(owner));
        Invoke(primer, "SetSourceSample", sample);
        Invoke(primer, "InspectSourceSample");
        Assert.Null(primer.GetSourceSampleTree(owner));
        Assert.Contains(message, (string)Field(primer, "_error").GetValue(primer)!);
    }

    [Fact]
    public void XsltSampleHints_StandaloneOwnerSwitchClearsInspection()
    {
        using var primer = new MappingSchemaPrimer();
        var first = new object(); var second = new object();
        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        Invoke(primer, "SetSourceSample", "<Input><Value/></Input>");
        Invoke(primer, "InspectSourceSample");
        Assert.NotNull(primer.GetSourceSampleTree(first));
        Property(primer, "Owner").SetValue(primer, second);
        Invoke(primer, "OnParametersSet");
        Assert.Null(primer.GetSourceSampleTree(second));
        Assert.Equal("", Field(primer, "_sourceSample").GetValue(primer));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task XsltSchemaPrimerOwnerSwitch_DiscardsOldHintsAndLateResults(bool source, bool failRequest)
    {
        var handler = new DelayedSchemaHandler(failRequest);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var primer = new MappingSchemaPrimer();
        Property(primer, "ApiClient").SetValue(primer, new MulseApiClient(http));
        var first = new Dictionary<string, string> { ["xsltText"] = "same" };
        var second = new Dictionary<string, string>(first);
        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        const string schema = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Input\" type=\"xs:string\"/></xs:schema>";
        Invoke(primer, "SetSchema", schema, true);
        Invoke(primer, "SetSchema", schema, false);
        var pending = (Task)Invoke(primer, "AnalyzeAsync", source)!;
        await handler.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
        Invoke(primer, "OnParametersSet");
        Assert.Equal(schema, Field(primer, "_sourceSchema").GetValue(primer));
        Property(primer, "Owner").SetValue(primer, second);
        Invoke(primer, "OnParametersSet");
        Assert.Equal("", Field(primer, "_sourceSchema").GetValue(primer));
        Assert.Equal("", Field(primer, "_targetSchema").GetValue(primer));
        Assert.False((bool)Field(primer, "_busy").GetValue(primer)!);
        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        handler.Release.TrySetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(primer, "_sourceTree").GetValue(primer));
        Assert.Null(Field(primer, "_targetTree").GetValue(primer));
        Assert.Null(Field(primer, "_sourceSelection").GetValue(primer));
        Assert.Null(Field(primer, "_targetSelection").GetValue(primer));
        Assert.Null(Field(primer, "_error").GetValue(primer));
        Assert.Equal(new Dictionary<string, string> { ["xsltText"] = "same" }, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void SchemaPrimerWorkspace_RestoresInspectionArtifactsOnlyForTheirMapOwner()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        using var primer = new MappingSchemaPrimer();
        Property(primer, "MappingWorkspace").SetValue(primer, session);
        Property(primer, "ParentOwnerScope").SetValue(primer, session.Root);
        var first = new Dictionary<string, string> { ["xsltText"] = "first" };
        var second = new Dictionary<string, string> { ["xsltText"] = "second" };
        const string schema = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Input\" type=\"xs:string\"/></xs:schema>";
        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        Invoke(primer, "SetSchema", schema, true);

        var firstScope = Assert.IsType<MappingOwnerScope>(Field(primer, "_workspaceScope").GetValue(primer));
        var sourceArtifact = Assert.Single(session.GetArtifacts(firstScope.Identity));
        Assert.Equal(MappingArtifactEnd.Source, sourceArtifact.End);
        Assert.Equal(MappingArtifactProvenance.InspectionSchema, sourceArtifact.Provenance);
        Assert.True(sourceArtifact.IsTransient);

        Property(primer, "Owner").SetValue(primer, second);
        Invoke(primer, "OnParametersSet");
        Assert.Equal(string.Empty, Field(primer, "_sourceSchema").GetValue(primer));
        var secondScope = Assert.IsType<MappingOwnerScope>(Field(primer, "_workspaceScope").GetValue(primer));
        Assert.NotEqual(firstScope.Identity, secondScope.Identity);
        Assert.Empty(session.GetArtifacts(secondScope.Identity));

        Property(primer, "Owner").SetValue(primer, first);
        Invoke(primer, "OnParametersSet");
        Assert.Equal(schema, Field(primer, "_sourceSchema").GetValue(primer));
        Assert.Equal(firstScope.Identity, Assert.IsType<MappingOwnerScope>(Field(primer, "_workspaceScope").GetValue(primer)).Identity);
        session.BeginDraft("replacement");
        Assert.Null(primer.GetSourceTree(first));
    }

    [Fact]
    public void XmlPreviewWorkspace_RestoresTransientFixturesOnlyForTheirMapOwner()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("orders");
        using var preview = new XmlMapPreview();
        Property(preview, "MappingWorkspace").SetValue(preview, session);
        Property(preview, "ParentOwnerScope").SetValue(preview, session.Root);
        Property(preview, "Module").SetValue(preview, "xml-mapping-render");
        var first = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        var second = new Dictionary<string, string> { ["mappingJson"] = "{}" };
        Property(preview, "Settings").SetValue(preview, first);
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "<Input />" });
        Invoke(preview, "SetExpectedInput", new ChangeEventArgs { Value = "<Output />" });
        var firstScope = Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview));
        Assert.Equal(2, session.GetArtifacts(firstScope.Identity).Count);

        Property(preview, "Settings").SetValue(preview, second);
        Invoke(preview, "OnParametersSet");
        Assert.Equal(string.Empty, Field(preview, "_sample").GetValue(preview));
        var secondScope = Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview));
        Assert.NotEqual(firstScope.Identity, secondScope.Identity);
        Assert.Empty(session.GetArtifacts(secondScope.Identity));

        Property(preview, "Settings").SetValue(preview, first);
        Invoke(preview, "OnParametersSet");
        Assert.Equal("<Input />", Field(preview, "_sample").GetValue(preview));
        Assert.Equal("<Output />", Field(preview, "_expected").GetValue(preview));
        Assert.Equal(firstScope.Identity, Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview)).Identity);
    }

    [Fact]
    public void PipelineSampleAccess_RejectsMultiInputAndStaleStages()
    {
        const string json = "[{\"module\":\"xml-mapping-render\",\"settings\":{\"mappingJson\":\"\"}}]";
        var owner = new Dictionary<string, string> { ["stagesJson"] = json };
        var pipeline = new RenderPipelineEditor { Owner = owner, Value = json };
        Invoke(pipeline, "OnParametersSet");
        var stages = (System.Collections.IList)Field(pipeline, "_stages").GetValue(pipeline)!;
        var stage = stages[0]!;
        var settings = Assert.IsType<Dictionary<string, string>>(Property(stage, "Settings").GetValue(stage));
        using var preview = new XmlMapPreview { Module = "render-pipeline", Owner = owner, Settings = owner };
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "<Input/>" });
        Field(pipeline, "_testPreview").SetValue(pipeline, preview);
        Assert.Equal("<Input/>", Invoke(pipeline, "PipelineSampleFor", stage, settings, "xml-mapping-render"));
        Assert.Null(Invoke(pipeline, "PipelineSampleFor", stage, new Dictionary<string, string>(), "xml-mapping-render"));
        Assert.Null(Invoke(pipeline, "PipelineSampleFor", stage, settings, "other"));
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = true });
        Assert.Null(Invoke(pipeline, "PipelineSampleFor", stage, settings, "xml-mapping-render"));
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = false });
        owner["stagesJson"] = "[]";
        Assert.Null(Invoke(pipeline, "PipelineSampleFor", stage, settings, "xml-mapping-render"));
        owner["stagesJson"] = json;
        stages.Clear();
        Assert.Null(Invoke(pipeline, "PipelineSampleFor", stage, settings, "xml-mapping-render"));
    }

    [Fact]
    public void ChoiceSampleAccess_RequiresCurrentSelectedChoiceAndOrdinaryDispatch()
    {
        const string json = "[{\"value\":\"A\",\"module\":\"xml-mapping-render\",\"settings\":{\"mappingJson\":\"\"}},{\"value\":\"B\",\"module\":\"xml-mapping-render\",\"settings\":{\"mappingJson\":\"\"}}]";
        var settings = new Dictionary<string, string> { ["casesJson"] = json };
        var dispatch = new RenderDispatchEditor { Settings = settings };
        Invoke(dispatch, "OnParametersSet");
        var choices = (System.Collections.IList)Field(dispatch, "_choices").GetValue(dispatch)!;
        var choice = choices[0]!;
        var choiceSettings = Assert.IsType<Dictionary<string, string>>(Property(choice, "Settings").GetValue(choice));
        using var preview = new XmlMapPreview { Module = "render-dispatch", Settings = settings };
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "<Parent/>" });
        Field(dispatch, "_testPreview").SetValue(dispatch, preview);
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
        Invoke(dispatch, "SelectChoice", choice);
        Assert.Equal("<Parent/>", Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, new Dictionary<string, string>(), "xml-mapping-render"));
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "other"));
        dispatch.OdxMode = true;
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
        dispatch.OdxMode = false;
        dispatch.NativeSelectionMode = true;
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
        dispatch.NativeSelectionMode = false;
        Invoke(dispatch, "SelectChoice", choices[1]!);
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
        Invoke(dispatch, "SelectChoice", choice);
        settings["casesJson"] = "[]";
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
        settings["casesJson"] = json;
        choices.Remove(choice);
        Assert.Null(Invoke(dispatch, "ChoiceSampleFor", choice, choiceSettings, "xml-mapping-render"));
    }

    [Fact]
    public async Task PipelineSampleCopy_RejectsExistingFixtureAndStaleOwner()
    {
        var settings = new Dictionary<string, string> { ["mappingJson"] = "" };
        using var editor = new XmlMapEditor { Module = "xml-mapping-render", Settings = settings, PipelineSample = () => "<Parent/>" };
        Invoke(editor, "OnParametersSet");
        using var preview = new XmlMapPreview { Module = "xml-mapping-render", Settings = settings };
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "<Local/>" });
        Field(editor, "_testPreview").SetValue(editor, preview);
        await (Task)Invoke(editor, "CopyPipelineSampleAsync")!;
        Assert.Equal("<Local/>", preview.SampleFixture);
        Assert.Contains("Clear the stage input", (string)Field(editor, "_copyNotice").GetValue(editor)!);
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "" });
        editor.MappingEditorActive = false;
        await (Task)Invoke(editor, "CopyPipelineSampleAsync")!;
        Assert.Equal("", preview.SampleFixture);
        Assert.Contains("owner or source changed", (string)Field(editor, "_copyNotice").GetValue(editor)!);
        editor.MappingEditorActive = true;
        editor.PipelineSample = () => null;
        await (Task)Invoke(editor, "CopyPipelineSampleAsync")!;
        Assert.Equal("", preview.SampleFixture);
        Assert.Contains("single-input pipeline sample", (string)Field(editor, "_copyNotice").GetValue(editor)!);
        settings["mappingJson"] = "{}";
        await (Task)Invoke(editor, "CopyPipelineSampleAsync")!;
        Assert.Equal("", preview.SampleFixture);
        Assert.Contains("owner or source changed", (string)Field(editor, "_copyNotice").GetValue(editor)!);
    }

    [Fact]
    public void PipelineMultiInputWorkspace_RestoresOrderedFixturesForTheirOwner()
    {
        var session = new MappingWorkspaceSession();
        session.BeginDraft("pipeline fixtures");
        using var preview = new XmlMapPreview();
        Property(preview, "MappingWorkspace").SetValue(preview, session);
        Property(preview, "ParentOwnerScope").SetValue(preview, session.Root);
        Property(preview, "Module").SetValue(preview, "render-pipeline");
        var first = new Dictionary<string, string> { ["stagesJson"] = "[]" };
        var second = new Dictionary<string, string> { ["stagesJson"] = "[]" };
        Property(preview, "Settings").SetValue(preview, first);
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = true });
        var parts = (System.Collections.IList)Field(preview, "_parts").GetValue(preview)!;
        Invoke(preview, "SetPartContent", parts[0]!, new ChangeEventArgs { Value = "<First/>" });
        Invoke(preview, "SetPartContent", parts[1]!, new ChangeEventArgs { Value = "<Second/>" });
        var firstScope = Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview));
        Assert.Equal(new[] { "<First/>", "<Second/>" }, session.GetArtifacts(firstScope.Identity).Select(item => item.Text));
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = false });
        Property(preview, "Settings").SetValue(preview, second);
        Invoke(preview, "OnParametersSet");
        Assert.False((bool)Field(preview, "_useMultiInput").GetValue(preview)!);
        var secondScope = Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview));
        Assert.Empty(session.GetArtifacts(secondScope.Identity));
        Property(preview, "Settings").SetValue(preview, first);
        Invoke(preview, "OnParametersSet");
        Assert.False((bool)Field(preview, "_useMultiInput").GetValue(preview)!);
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = true });
        Assert.Equal("<First/>", Property(parts[0]!, "Content").GetValue(parts[0]));
        Assert.Equal("<Second/>", Property(parts[1]!, "Content").GetValue(parts[1]));
    }

    [Fact]
    public async Task JoinPreviewUsesConfiguredRuntimeAndTransientLeftRightFixtures()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new JoinMappingPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string>
        {
            ["leftSourceId"] = "left", ["rightSourceId"] = "right", ["joinKeysJson"] = "[]", ["mappingJson"] = "[]"
        });
        Property(preview, "LeftSourceId").SetValue(preview, "left");
        Property(preview, "RightSourceId").SetValue(preview, "right");
        Field(preview, "_leftSample").SetValue(preview, "{\"id\":1}");
        Field(preview, "_rightSample").SetValue(preview, "{\"id\":1}");

        await (Task)Invoke(preview, "PreviewAsync")!;

        var request = Assert.IsType<MappingRuntimePreviewRequestViewModel>(handler.RuntimeRequest);
        Assert.Equal("multi-source-join-map-augment", request.Backend);
        Assert.Equal("Synthetic", request.ExecutionMode);
        Assert.Equal("left", request.Inputs[0].Metadata["sourceId"]);
        Assert.Equal("right", request.Inputs[1].Metadata["sourceId"]);
        Assert.Equal("{\"id\":1}", request.Inputs[0].Content);
        Assert.NotNull(Field(preview, "_preview").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    [Fact]
    public async Task JoinPreviewSharedWorkspaceRestoresOwnerFixturesAndRejectsLateCompletion()
    {
        var handler = new PrimingHandler { PauseRuntime = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new JoinMappingPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        var session = new MappingWorkspaceSession();
        session.BeginDraft("join-preview-test");
        var firstSettings = new Dictionary<string, string> { ["mappingJson"] = "[]" };
        var secondSettings = new Dictionary<string, string> { ["mappingJson"] = "[]" };
        var firstNode = session.GetOwner(session.Root, new object(), "join-node");
        var firstOwner = session.GetOwner(firstNode, firstSettings, "join-map", JsonSerializer.Serialize(firstSettings));
        var secondNode = session.GetOwner(session.Root, new object(), "join-node");
        var secondOwner = session.GetOwner(secondNode, secondSettings, "join-map", JsonSerializer.Serialize(secondSettings));
        Property(preview, "MappingWorkspace").SetValue(preview, session);
        Property(preview, "ParentOwnerScope").SetValue(preview, firstOwner);
        Property(preview, "Settings").SetValue(preview, firstSettings);
        Property(preview, "LeftSourceId").SetValue(preview, "left");
        Property(preview, "RightSourceId").SetValue(preview, "right");
        Invoke(preview, "OnParametersSet");

        Field(preview, "_leftSample").SetValue(preview, "{\"first\":1}");
        Field(preview, "_rightSample").SetValue(preview, "{\"first\":2}");
        Field(preview, "_expected").SetValue(preview, "[\"{}\"]");
        Field(preview, "_leftFixtureSourceId").SetValue(preview, "left-fixture");
        Invoke(preview, "Invalidate");
        var firstPreviewOwner = Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview));
        var firstArtifacts = session.GetArtifacts(firstPreviewOwner.Identity);
        Assert.Equal(MappingArtifactProvenance.SyntheticFixture, Assert.Single(firstArtifacts.Where(item => item.Id == "join-left-input")).Provenance);
        Assert.Equal(MappingArtifactEnd.Source, Assert.Single(firstArtifacts.Where(item => item.Id == "join-left-input")).End);
        Assert.Equal(MappingArtifactKind.ExpectedOutput, Assert.Single(firstArtifacts.Where(item => item.Id == "join-expected-output")).Kind);

        Property(preview, "ParentOwnerScope").SetValue(preview, secondOwner);
        Property(preview, "Settings").SetValue(preview, secondSettings);
        Invoke(preview, "OnParametersSet");
        Assert.Equal(string.Empty, Field(preview, "_leftSample").GetValue(preview));
        Field(preview, "_leftSample").SetValue(preview, "{\"second\":1}");
        Invoke(preview, "Invalidate");
        Property(preview, "ParentOwnerScope").SetValue(preview, session.Get(firstOwner.Identity));
        Property(preview, "Settings").SetValue(preview, firstSettings);
        Invoke(preview, "OnParametersSet");
        Assert.Equal("{\"first\":1}", Field(preview, "_leftSample").GetValue(preview));
        Assert.Equal("{\"first\":2}", Field(preview, "_rightSample").GetValue(preview));
        Assert.Equal("[\"{}\"]", Field(preview, "_expected").GetValue(preview));
        Assert.Equal("left-fixture", Field(preview, "_leftFixtureSourceId").GetValue(preview));

        var pending = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.RuntimeEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var previewOwner = Assert.IsType<MappingOwnerScope>(Field(preview, "_workspaceScope").GetValue(preview));
        var revision = session.Get(previewOwner.Identity).Revision;
        session.RecordMutation(firstOwner.Identity, JsonSerializer.Serialize(firstSettings));
        Assert.True(session.Get(previewOwner.Identity).Revision > revision);
        handler.PauseRuntime.SetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(preview, "_preview").GetValue(preview));
    }

    [Fact]
    public async Task JoinPreviewOwnerSwitch_IsolatesFixturesApprovalAndLateResults()
    {
        var handler = new PrimingHandler { PauseRuntime = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new JoinMappingPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        var first = new Dictionary<string, string> { ["mappingJson"] = "[{\"sourceKind\":\"Transform\"}]" };
        var second = new Dictionary<string, string>(first);
        Property(preview, "Settings").SetValue(preview, first);
        Property(preview, "LeftSourceId").SetValue(preview, "left");
        Property(preview, "RightSourceId").SetValue(preview, "right");
        Invoke(preview, "OnParametersSet");
        Field(preview, "_leftSample").SetValue(preview, "{\"first\":1}");
        Field(preview, "_rightSample").SetValue(preview, "{\"first\":2}");
        Field(preview, "_expected").SetValue(preview, "[\"{}\"]");
        Field(preview, "_allowTrustedPlugins").SetValue(preview, true);
        var pending = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.RuntimeEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Invoke(preview, "OnParametersSet");
        Assert.True((bool)Field(preview, "_allowTrustedPlugins").GetValue(preview)!);
        Property(preview, "Settings").SetValue(preview, second);
        Invoke(preview, "OnParametersSet");
        Assert.False((bool)Field(preview, "_allowTrustedPlugins").GetValue(preview)!);
        Assert.Equal("", Field(preview, "_leftSample").GetValue(preview));
        Assert.Equal("", Field(preview, "_rightSample").GetValue(preview));
        Assert.Equal("", Field(preview, "_expected").GetValue(preview));
        Field(preview, "_leftSample").SetValue(preview, "{\"second\":1}");
        Property(preview, "Settings").SetValue(preview, first);
        Invoke(preview, "OnParametersSet");
        Assert.Equal("{\"first\":1}", Field(preview, "_leftSample").GetValue(preview));
        Assert.Equal("{\"first\":2}", Field(preview, "_rightSample").GetValue(preview));
        Assert.Equal("[\"{}\"]", Field(preview, "_expected").GetValue(preview));
        Assert.False((bool)Field(preview, "_allowTrustedPlugins").GetValue(preview)!);
        handler.PauseRuntime.SetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(preview, "_preview").GetValue(preview));
        await ((Task)Invoke(preview, "PreviewAsync")!).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Explicitly allow trusted transform plugins", Assert.IsType<string>(Field(preview, "_error").GetValue(preview)));
        Property(preview, "Settings").SetValue(preview, second);
        Invoke(preview, "OnParametersSet");
        Assert.Equal("{\"second\":1}", Field(preview, "_leftSample").GetValue(preview));
        Assert.False((bool)Field(preview, "_allowTrustedPlugins").GetValue(preview)!);
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task XmlPreviewSubmitsConfiguredPartsThroughOrderedRuntimePipeline()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "xml-mapping-render");
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string> { ["mappingJson"] = "{\"version\":1}" });
        Field(preview, "_useMultiInput").SetValue(preview, true);
        Field(preview, "_partsRootName").SetValue(preview, "Aggregate");
        Field(preview, "_partsRootNamespace").SetValue(preview, "urn:aggregate");
        Field(preview, "_partsOutputName").SetValue(preview, "ordered.xml");
        var parts = (System.Collections.IList)Field(preview, "_parts").GetValue(preview)!;
        Property(parts[0]!, "PartName").SetValue(parts[0], "FirstPart");
        Property(parts[0]!, "Content").SetValue(parts[0], "<First />");
        Property(parts[1]!, "PartName").SetValue(parts[1], "SecondPart");
        Property(parts[1]!, "Content").SetValue(parts[1], "<Second />");

        await (Task)Invoke(preview, "PreviewAsync")!;

        var request = Assert.IsType<MappingRuntimePreviewRequestViewModel>(handler.RuntimeRequest);
        Assert.Equal("render-pipeline", request.Backend);
        Assert.Equal("Synthetic", request.ExecutionMode);
        Assert.Equal(new[] { "<First />", "<Second />" }, request.Inputs.Select(input => input.Content));
        Assert.All(request.Inputs, input => Assert.Empty(input.Metadata));
        using var json = JsonDocument.Parse(request.Settings["stagesJson"]);
        var stages = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(new[] { "xml-parts-render", "xml-mapping-render" }, stages.Select(stage => stage.GetProperty("module").GetString()));
        var partsSettings = stages[0].GetProperty("settings");
        Assert.Equal("Aggregate", partsSettings.GetProperty("rootName").GetString());
        Assert.Equal("urn:aggregate", partsSettings.GetProperty("rootNamespace").GetString());
        Assert.Equal("FirstPart,SecondPart", partsSettings.GetProperty("partNames").GetString());
        Assert.Equal("ordered.xml", partsSettings.GetProperty("outputName").GetString());
        Assert.Equal("{\"version\":1}", stages[1].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.NotNull(Field(preview, "_runtimePreview").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    [Fact]
    public async Task PipelineRuntimePreview_UsesExactSettingsAndTransientFixture()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        var settings = new Dictionary<string, string> { ["stagesJson"] = "[{\"module\":\"xslt-render\",\"settings\":{\"xsltText\":\"original\"}}]", ["sibling"] = "keep" };
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "render-pipeline");
        Property(preview, "Settings").SetValue(preview, settings);
        Field(preview, "_sample").SetValue(preview, "<Input/>");
        Field(preview, "_expected").SetValue(preview, "<Output/>");

        await ((Task)Invoke(preview, "PreviewRuntimePipelineAsync")!).WaitAsync(TestContext.Current.CancellationToken);

        var request = Assert.IsType<MappingRuntimePreviewRequestViewModel>(handler.RuntimeRequest);
        Assert.Equal("render-pipeline", request.Backend);
        Assert.Equal(settings, request.Settings);
        var input = Assert.Single(request.Inputs);
        Assert.Equal("sample.xml", input.Name);
        Assert.Equal("application/xml", input.ContentType);
        Assert.Equal("<Input/>", input.Content);
        Assert.Empty(input.Metadata);
        Assert.Equal("<Output/>", Assert.Single(request.ExpectedOutputs!));
        Assert.NotNull(Field(preview, "_runtimePreview").GetValue(preview));
        Assert.Equal("keep", settings["sibling"]);
    }

    [Fact]
    public async Task PipelineRuntimePreview_SubmitsOrderedInputsWithoutRewritingStageSettings()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        var settings = new Dictionary<string, string> { ["stagesJson"] = "[{\"module\":\"xml-parts-render\",\"settings\":{\"partNames\":\"First,Second\"}}]", ["sibling"] = "keep" };
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "render-pipeline");
        Property(preview, "Settings").SetValue(preview, settings);
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = true });
        var parts = (System.Collections.IList)Field(preview, "_parts").GetValue(preview)!;
        Invoke(preview, "SetPartContent", parts[0]!, new ChangeEventArgs { Value = "<First/>" });
        Invoke(preview, "SetPartContent", parts[1]!, new ChangeEventArgs { Value = "<Second/>" });
        await ((Task)Invoke(preview, "PreviewRuntimePipelineAsync")!).WaitAsync(TestContext.Current.CancellationToken);
        var request = Assert.IsType<MappingRuntimePreviewRequestViewModel>(handler.RuntimeRequest);
        Assert.Equal(settings, request.Settings);
        Assert.Equal(new[] { "input-1.xml", "input-2.xml" }, request.Inputs.Select(input => input.Name));
        Assert.Equal(new[] { "<First/>", "<Second/>" }, request.Inputs.Select(input => input.Content));
        Assert.All(request.Inputs, input => { Assert.Empty(input.Metadata); Assert.Equal("application/xml", input.ContentType); });
        Assert.NotNull(Field(preview, "_runtimePreview").GetValue(preview));
        Invoke(preview, "SetPartContent", parts[0]!, new ChangeEventArgs { Value = "<Changed/>" });
        Assert.Null(Field(preview, "_runtimePreview").GetValue(preview));
        Assert.Equal("keep", settings["sibling"]);
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string>(settings));
        Invoke(preview, "OnParametersSet");
        Assert.False((bool)Field(preview, "_useMultiInput").GetValue(preview)!);
        Property(preview, "Settings").SetValue(preview, settings);
        Invoke(preview, "OnParametersSet");
        Assert.True((bool)Field(preview, "_useMultiInput").GetValue(preview)!);
        Assert.Equal("<Changed/>", Property(parts[0]!, "Content").GetValue(parts[0]));
        Assert.Equal("<Second/>", Property(parts[1]!, "Content").GetValue(parts[1]));
    }

    [Fact]
    public async Task PipelineRuntimePreview_DiscardsResponseAfterInputEdit()
    {
        var handler = new PrimingHandler { PauseRuntime = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "render-pipeline");
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string> { ["stagesJson"] = "[]" });
        Invoke(preview, "OnParametersSet");
        Invoke(preview, "SetMultiInput", new ChangeEventArgs { Value = true });
        var parts = (System.Collections.IList)Field(preview, "_parts").GetValue(preview)!;
        var pending = (Task)Invoke(preview, "PreviewRuntimePipelineAsync")!;
        await handler.RuntimeEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Invoke(preview, "SetPartContent", parts[0]!, new ChangeEventArgs { Value = "<Edited/>" });
        handler.PauseRuntime.SetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(preview, "_runtimePreview").GetValue(preview));
    }

    [Fact]
    public async Task PipelineRuntimePreview_DiscardsResponseAfterOwnerChange()
    {
        var handler = new PrimingHandler { PauseRuntime = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "render-pipeline");
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string> { ["stagesJson"] = "[]" });
        Invoke(preview, "OnParametersSet");
        Field(preview, "_sample").SetValue(preview, "<First/>");
        var pending = (Task)Invoke(preview, "PreviewRuntimePipelineAsync")!;
        await handler.RuntimeEntered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string> { ["stagesJson"] = "[]" });
        Invoke(preview, "OnParametersSet");
        handler.PauseRuntime.SetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(preview, "_runtimePreview").GetValue(preview));
        Assert.Equal("", Field(preview, "_sample").GetValue(preview));
    }

    [Fact]
    public async Task XmlPreviewOwnerSwitch_DiscardsLateFixtureFile()
    {
        using var preview = new XmlMapPreview();
        var first = new Dictionary<string, string>();
        var second = new Dictionary<string, string>();
        Property(preview, "Settings").SetValue(preview, first);
        Property(preview, "Module").SetValue(preview, "xml-mapping-render");
        Invoke(preview, "OnParametersSet");
        var file = new DelayedBrowserFile();
        var pending = (Task)Invoke(preview, "ReadTextFileAsync", new InputFileChangeEventArgs([file]), false)!;
        await file.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Property(preview, "Settings").SetValue(preview, second);
        Invoke(preview, "OnParametersSet");
        await ((Task)Invoke(preview, "ReadTextFileAsync", FileArgs("<Second />", "second.xml"), false)!).WaitAsync(TestContext.Current.CancellationToken);
        file.Release.TrySetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("<Second />", Field(preview, "_sample").GetValue(preview));
        Assert.Equal("second.xml", Field(preview, "_sampleFileName").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    [Fact]
    public async Task XmlPreviewRejectsOversizedSyntheticFixtureFiles()
    {
        using var preview = new XmlMapPreview();
        Field(preview, "_preview").SetValue(preview, new XmlMapWorkspaceResponseViewModel("old", null, null, "xslt-render", null));
        await (Task)Invoke(preview, "ReadTextFileAsync", FileArgs(new string('x', 1_000_001), "too-large.xml"), false)!;

        Assert.Contains("1,000,000 characters", Assert.IsType<string>(Field(preview, "_error").GetValue(preview)));
        Assert.Equal(string.Empty, Field(preview, "_sample").GetValue(preview));
        Assert.Null(Field(preview, "_sampleFileName").GetValue(preview));
        Assert.Null(Field(preview, "_preview").GetValue(preview));
    }

    [Fact]
    public async Task XmlPreviewLoadsBoundedSyntheticInputAndExpectedOutputFiles()
    {
        using var preview = new XmlMapPreview();
        await (Task)Invoke(preview, "ReadTextFileAsync", FileArgs("<Input />", "input.xml"), false)!;
        await (Task)Invoke(preview, "ReadTextFileAsync", FileArgs("<Output />", "expected.xml"), true)!;

        Assert.Equal("<Input />", Field(preview, "_sample").GetValue(preview));
        Assert.Equal("<Output />", Field(preview, "_expected").GetValue(preview));
        Assert.Equal("input.xml", Field(preview, "_sampleFileName").GetValue(preview));
        Assert.Equal("expected.xml", Field(preview, "_expectedFileName").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    private static InputFileChangeEventArgs FileArgs(string content, string name)
        => new([new MemoryBrowserFile(content, name)]);

    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private sealed class MemoryBrowserFile(string content, string name) : IBrowserFile
    {
        private readonly byte[] _content = System.Text.Encoding.UTF8.GetBytes(content);
        public string Name { get; } = name;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => _content.Length;
        public string ContentType => "application/xml";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
            => Size <= maxAllowedSize ? new MemoryStream(_content, writable: false) : throw new IOException("File exceeds the allowed size.");
    }

    private sealed class DelayedBrowserFile : IBrowserFile
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => "first.xml";
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => 9;
        public string ContentType => "application/xml";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
            => new DelayedStream(Entered, Release);
    }

    private sealed class DelayedStream(TaskCompletionSource entered, TaskCompletionSource release)
        : MemoryStream(System.Text.Encoding.UTF8.GetBytes("<First />"), writable: false)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class DelayedSchemaHandler(bool failRequest) : HttpMessageHandler
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadFromJsonAsync<XmlSchemaAnalysisRequestViewModel>(cancellationToken);
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            if (failRequest) return new(HttpStatusCode.BadRequest) { Content = new StringContent("inspection failed") };
            var result = XmlSchemaInspector.Analyze(body!.Schemas, cancellationToken);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, options: Options) };
        }
    }

    private sealed class PrimingHandler : HttpMessageHandler
    {
        public List<string> Schemas { get; } = [];
        public MappingRuntimePreviewRequestViewModel? RuntimeRequest { get; private set; }
        public TaskCompletionSource? PauseRuntime { get; set; }
        public TaskCompletionSource RuntimeEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object result;
            if (request.RequestUri!.AbsolutePath == "/api/flow-designer/xml-mapping/schemas")
            {
                var body = await request.Content!.ReadFromJsonAsync<XmlSchemaAnalysisRequestViewModel>(cancellationToken);
                Schemas.AddRange(body!.Schemas);
                result = XmlSchemaInspector.Analyze(body.Schemas, cancellationToken);
            }
            else if (request.RequestUri.AbsolutePath == "/api/flow-designer/maps/runtime-preview")
            {
                RuntimeRequest = await request.Content!.ReadFromJsonAsync<MappingRuntimePreviewRequestViewModel>(cancellationToken);
                RuntimeEntered.TrySetResult();
                if (PauseRuntime is not null) await PauseRuntime.Task.WaitAsync(cancellationToken);
                result = new MappingRuntimePreviewResponseViewModel(1, RuntimeRequest!.Backend, "Synthetic", [],
                    new(2, 0, 1, 1, 0, 1, 0, "Left", "FanOut"), null);
            }
            else throw new InvalidOperationException("Unexpected API request: " + request.RequestUri);

            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType(), options: Options) };
        }
    }
}
