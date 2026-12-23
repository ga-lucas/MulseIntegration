using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.CompatibilityPack;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Models;

namespace Service.Tests;

public sealed class XsltVisualProposalUiTests
{
    private const string StructuralSource = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><!--keep--><First><xsl:value-of select='/Input/Value'/></First></Result></xsl:template></xsl:stylesheet>";
    private const string StructuralSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='First' type='xs:string'/><xs:element name='Last' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyMap_CreateAndUndoPreservesOriginalSettings(bool hasBlankSource)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("empty map");
            var settings = new Dictionary<string, string> { ["parametersJson"] = "{}", ["unknown"] = "keep" };
            if (hasBlankSource) settings["xsltText"] = "  ";
            var original = JsonSerializer.Serialize(settings);
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Create empty XSLT map");
            Assert.Contains("<Result", settings["xsltText"]);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "empty-map", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = new(settings) }, TestContext.Current.CancellationToken);
            Assert.Equal("Result", XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!.Name.LocalName);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(original, JsonSerializer.Serialize(settings));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyMap_StarterInputFollowsOwnerWithoutMutatingSource(bool useWorkspace)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new Dictionary<string, string>();
            var second = new Dictionary<string, string>();
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("starter inputs");
            var root = useWorkspace ? await renderer.MountWorkspaceAsync(first, workspace) : await renderer.MountAsync(first);
            var nameId = (string)Field(renderer.Editor, "_newRootNameId").GetValue(renderer.Editor)!;
            var nsId = (string)Field(renderer.Editor, "_newRootNamespaceId").GetValue(renderer.Editor)!;
            await renderer.EventAsync(root, "id", nameId, "oninput", new ChangeEventArgs { Value = "Invoice" });
            await renderer.EventAsync(root, "id", nsId, "oninput", new ChangeEventArgs { Value = "urn:invoice" });
            await renderer.ReplaceAsync(root, second);
            Assert.Equal("Result", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.Equal("", Field(renderer.Editor, "_newRootNamespace").GetValue(renderer.Editor));
            await renderer.ReplaceAsync(root, first);
            Assert.Equal("Invoice", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.Equal("urn:invoice", Field(renderer.Editor, "_newRootNamespace").GetValue(renderer.Editor));
            Assert.Empty(first);
            Assert.Empty(second);
            if (useWorkspace)
            {
                root = await renderer.MountWorkspaceAsync(first, workspace);
                Assert.Equal("Invoice", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
                Assert.Equal("urn:invoice", Field(renderer.Editor, "_newRootNamespace").GetValue(renderer.Editor));
                workspace.BeginDraft("new draft");
                await renderer.ReplaceAsync(root, first);
                Assert.Equal("Result", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
                Assert.Equal("", Field(renderer.Editor, "_newRootNamespace").GetValue(renderer.Editor));
            }
        });
    }

    [Theory]
    [InlineData("/missing:Invoice")]
    [InlineData("/Invoice/Child")]
    [InlineData("Invoice")]
    public async Task EmptyMap_InvalidSchemaRootDoesNotChangeDraft(string path)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            await renderer.MountAsync(settings);
            var selection = new XmlSchemaRootSelectionViewModel(new("Invoice", path, []), new Dictionary<string, string>());
            Invoke(renderer.Editor, "SelectStarterRoot", selection);
            Assert.Empty(settings);
            Assert.Equal("Result", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task EmptyMap_ExpectedXmlRootIsAnExplicitTransientStarterChoice()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["unknown"] = "keep" };
            var root = await renderer.MountAsync(settings, tabbed: true);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<x:Invoice xmlns:x='urn:invoice'><x:Value>example</x:Value></x:Invoice>" });
            await renderer.ButtonAsync(root, "Use expected XML root for a new map");
            Assert.Equal("Invoice", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.Equal("urn:invoice", Field(renderer.Editor, "_newRootNamespace").GetValue(renderer.Editor));
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<invalid" });
            await renderer.ButtonAsync(root, "Use expected XML root for a new map");
            Assert.Equal("Invoice", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
            await renderer.ButtonAsync(root, "Create empty XSLT map");
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "empty-map", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = new(settings) }, TestContext.Current.CancellationToken);
            var document = XDocument.Parse(Assert.Single(output.Payloads).GetText());
            Assert.Equal(XName.Get("Invoice", "urn:invoice"), document.Root!.Name);
            Assert.Empty(document.Root.Elements());
            Assert.DoesNotContain("example", settings["xsltText"], StringComparison.Ordinal);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
        });
    }

    [Theory]
    [InlineData("<Root xmlns='relative'><Child/></Root>")]
    [InlineData("<x:Root xmlns:x='http://www.w3.org/1999/XSL/Transform'/>")]
    public async Task EmptyMap_ExpectedXmlRejectsUnsupportedRootAndStaleOwner(string sample)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            var root = await renderer.MountAsync(settings, tabbed: true);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(root, "Use expected XML root for a new map");
            Assert.Equal("Result", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
            Assert.Empty(settings);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<New/>" });
            settings["other"] = "newer";
            Invoke(renderer.Editor, "UseExpectedOutputForStarterRoot");
            Assert.Equal("Result", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.Equal("newer", settings["other"]);
            Assert.Single(settings);
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task EmptyMap_SampleStructureRequiresReviewAndRejectsChangedFixture()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["unknown"] = "keep" };
            var root = await renderer.MountAsync(settings, tabbed: true);
            const string sample = "<Invoice><Customer><Name>example</Name></Customer><Total>123</Total></Invoice>";
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
            var proposed = Assert.IsType<string>(Field(renderer.Editor, "_sampleStarter").GetValue(renderer.Editor));
            Assert.DoesNotContain("example", proposed, StringComparison.Ordinal);
            Assert.Contains("<Customer>", proposed);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<Other/>" });
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = sample });
            await Call(renderer.Editor, "ApplySampleStarterAsync");
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Discard reviewed structure");
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            await renderer.ButtonAsync(root, "Create XSLT map from reviewed structure");
            Assert.Equal(proposed, settings["xsltText"]);
            var result = XDocument.Parse(XsltVisualProposalTests.Preview(settings["xsltText"], "<Input/>"));
            Assert.Equal("", result.Root!.Element("Customer")!.Element("Name")!.Value);
            Assert.Equal("", result.Root.Element("Total")!.Value);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
        });
    }

    [Fact]
    public async Task EmptyMap_RepeatedSampleRequiresExplicitSingleOutputReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            var root = await renderer.MountAsync(settings, tabbed: true);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<Out><Row><A>first</A></Row><Row><B>second</B></Row></Out>" });
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            Assert.Empty(settings);
            var paths = Assert.IsAssignableFrom<IReadOnlyList<string>>(Field(renderer.Editor, "_sampleStarterRepeatedPaths").GetValue(renderer.Editor));
            Assert.Equal(new[] { "/Out/Row" }, paths);
            await renderer.ButtonAsync(root, "Create single-output structure (no repeats)");
            var output = XDocument.Parse(XsltVisualProposalTests.Preview(settings["xsltText"], "<Input/>"));
            var row = Assert.Single(output.Root!.Elements("Row"));
            Assert.Equal(new[] { "A", "B" }, row.Elements().Select(item => item.Name.LocalName));
            Assert.All(row.Elements(), element => Assert.Equal("", element.Value));
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Empty(settings);
        });
    }

    [Theory]
    [InlineData("<Out xml:lang='en'/>")]
    [InlineData("<Out>")]
    public async Task EmptyMap_SampleStructureRejectsUnsupportedSamples(string sample)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            var root = await renderer.MountAsync(settings, tabbed: true);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            Assert.Empty(settings);
            Assert.Null(Field(renderer.Editor, "_sampleStarter").GetValue(renderer.Editor));
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task EmptyMap_SampleStructureRejectsTestEditsAndOversizedFixture()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            var root = await renderer.MountAsync(settings, tabbed: true);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<Out/>" });
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            await renderer.EventAsync(root, "aria-label", "XML map expected output", "oninput", new ChangeEventArgs { Value = "<Other/>" });
            await renderer.EventAsync(root, "aria-label", "XML map expected output", "oninput", new ChangeEventArgs { Value = "<Out/>" });
            await Call(renderer.Editor, "ApplySampleStarterAsync");
            Assert.Empty(settings);
            await renderer.ButtonAsync(root, "Discard reviewed structure");
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            await renderer.EventAsync(root, "aria-label", "XML map expected output", "oninput", new ChangeEventArgs { Value = new string('x', MappingWorkspaceSession.MaxArtifactCharacters + 1) });
            await Call(renderer.Editor, "ApplySampleStarterAsync");
            Assert.Empty(settings);
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task EmptyMap_SampleStructureCannotCrossOwnerOrPendingInput()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new Dictionary<string, string>();
            var second = new Dictionary<string, string>();
            var root = await renderer.MountAsync(first, tabbed: true);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<First><Value/></First>" });
            await renderer.ButtonAsync(root, "Review empty output structure from expected XML");
            await renderer.ReplaceAsync(root, second);
            Assert.Null(Field(renderer.Editor, "_sampleStarter").GetValue(renderer.Editor));
            await Call(renderer.Editor, "ApplySampleStarterAsync");
            Assert.Empty(first);
            Assert.Empty(second);
            await renderer.EventAsync(root, "aria-label", "Protocol XML expected output", "oninput", new ChangeEventArgs { Value = "<Second/>" });
            var pending = new PendingMappingInputs();
            renderer.Editor.SharedInputs = pending;
            var key = new object();
            pending.Set(key, "pending", "text");
            Invoke(renderer.Editor, "ReviewSampleStarter");
            Assert.Null(Field(renderer.Editor, "_sampleStarter").GetValue(renderer.Editor));
            pending.Remove(key);
            Invoke(renderer.Editor, "ReviewSampleStarter");
            Assert.NotNull(Field(renderer.Editor, "_sampleStarter").GetValue(renderer.Editor));
            pending.Set(key, "pending", "text");
            pending.Remove(key);
            await Call(renderer.Editor, "ApplySampleStarterAsync");
            Assert.Empty(second);
            Assert.NotNull(Field(renderer.Editor, "_protocolError").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task EmptyMap_NamespacedRootUsesProductionRenderer()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            var root = await renderer.MountAsync(settings);
            Field(renderer.Editor, "_newRootName").SetValue(renderer.Editor, "Invoice");
            Field(renderer.Editor, "_newRootNamespace").SetValue(renderer.Editor, "urn:invoice");
            await renderer.ButtonAsync(root, "Create empty XSLT map");
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "empty-map", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = new(settings) }, TestContext.Current.CancellationToken);
            Assert.Equal(XName.Get("Invoice", "urn:invoice"), XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!.Name);
        });
    }

    [Theory]
    [InlineData("prefix:Root", "")]
    [InlineData("1Root", "")]
    [InlineData("Root", "relative")]
    [InlineData("Root", "http://www.w3.org/1999/XSL/Transform")]
    public async Task EmptyMap_InvalidRootNeverMutatesSettings(string name, string ns)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["unknown"] = "keep" };
            var root = await renderer.MountAsync(settings);
            Field(renderer.Editor, "_newRootName").SetValue(renderer.Editor, name);
            Field(renderer.Editor, "_newRootNamespace").SetValue(renderer.Editor, ns);
            await renderer.ButtonAsync(root, "Create empty XSLT map");
            Assert.Equal(new Dictionary<string, string> { ["unknown"] = "keep" }, settings);
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
        });
    }

    [Theory]
    [InlineData("xsltText", "<existing/>")]
    [InlineData("xsltPath", "existing.xslt")]
    [InlineData("unknown", "changed")]
    public async Task EmptyMap_StaleCreationNeverOverwritesNewerSettings(string key, string value)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string>();
            await renderer.MountAsync(settings);
            settings[key] = value;
            var newer = JsonSerializer.Serialize(settings);
            await Call(renderer.Editor, "CreateEmptyStylesheetAsync");
            Assert.Equal(newer, JsonSerializer.Serialize(settings));
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyMap_StaleAncestorOrDraftCannotCreateStylesheet(bool replaceDraft)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("empty map");
            var settings = new Dictionary<string, string>();
            await renderer.MountWorkspaceAsync(settings, workspace);
            if (replaceDraft) workspace.BeginDraft("replacement");
            else workspace.RecordMutation(workspace.Root.Identity);
            var selection = new XmlSchemaRootSelectionViewModel(new("Invoice", "/p:Invoice", []), new Dictionary<string, string> { ["p"] = "urn:invoice" });
            Invoke(renderer.Editor, "SelectStarterRoot", selection);
            Assert.Equal("Result", Field(renderer.Editor, "_newRootName").GetValue(renderer.Editor));
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
            await Call(renderer.Editor, "CreateEmptyStylesheetAsync");
            Assert.Empty(settings);
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task StringTransform_RenderedReviewApplyReopenAndUndo()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("transform flow");
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["unknown"] = "keep" };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "/Input/Value");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"String transform for XSLT field {field.Id}", "onchange", new ChangeEventArgs { Value = "upper-ascii" });
            await renderer.ButtonAsync(root, "Review string transform");
            Assert.Equal(StructuralSource, settings["xsltText"]);
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("translate(", proposed);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input><Value>abc é</Value></Input>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("ABC é", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(proposed, settings["xsltText"]);
            Assert.Equal("keep", settings["unknown"]);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.Equal("upper-ascii", Analysis(renderer.Editor).Fields.Single(item => item.Label == "Source value path").Transform);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task AttributeRemoval_RenderedReviewCompareApplyAndUndo()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("attribute flow");
            const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result code='fixed' keep='yes'><Child/></Result></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = source, ["unknown"] = "keep" };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Label == "Output attribute Result/@code");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Review removing this attribute");
            Assert.Equal(source, settings["xsltText"]);
            await renderer.ButtonAsync(root, "Cancel attribute removal");
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(source, settings["xsltText"]);
            await renderer.ButtonAsync(root, "Review removing this attribute");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            var before = System.Xml.Linq.XDocument.Parse((string)Field(renderer.Editor, "_before").GetValue(renderer.Editor)!);
            var after = System.Xml.Linq.XDocument.Parse((string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            Assert.Equal("fixed", (string?)before.Root!.Attribute("code"));
            Assert.Null(after.Root!.Attribute("code"));
            Assert.Equal("yes", (string?)after.Root.Attribute("keep"));
            Assert.NotNull(after.Root.Element("Child"));
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal("keep", settings["unknown"]);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.DoesNotContain(Analysis(renderer.Editor).Fields, item => item.Label == "Output attribute Result/@code");
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("input")]
    public async Task AttributeRemoval_DelayedProposalRejectsChangedOwnerOrPendingInput(string change)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("attribute flow");
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result code='fixed'/></xsl:template></xsl:stylesheet>";
        var settings = new Dictionary<string, string> { ["xsltText"] = source };
        var root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var id = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(id, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Label == "Output attribute Result/@code");
            await renderer.EventAsync(id, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            return id;
        });
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = renderer.Dispatcher.InvokeAsync(() => renderer.ButtonAsync(root, "Review removing this attribute"));
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            if (change == "owner") workspace.RecordMutation(workspace.Root.Identity);
            else
            {
                var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
                var key = new object();
                inputs.Set(key, "Other pending input", "draft");
                inputs.Remove(key);
            }
        });
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task AttributeRemoval_ChangedAndClearedInputInvalidatesReviewedApply()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("attribute flow");
            const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result code='fixed'/></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Label == "Output attribute Result/@code");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Review removing this attribute");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            var key = new object();
            inputs.Set(key, "Other pending input", "draft");
            inputs.Remove(key);
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(source, settings["xsltText"]);
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Cancel attribute removal");
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task StringTransform_DoesNotOverwriteUnappliedVisualField()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "/Input/Value");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "/Input/Other" });
            await renderer.EventAsync(root, "aria-label", $"String transform for XSLT field {field.Id}", "onchange", new ChangeEventArgs { Value = "normalize-space" });
            await renderer.ButtonAsync(root, "Review string transform");
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
            Assert.Equal("/Input/Other", ((Dictionary<string, string>)Field(renderer.Editor, "_values").GetValue(renderer.Editor)!)[field.Id]);
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("input")]
    public async Task StringTransform_DelayedProposalRejectsChangedOwnerOrPendingInput(string change)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("transform flow");
        var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
        var root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var id = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(id, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "/Input/Value");
            await renderer.EventAsync(id, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(id, "aria-label", $"String transform for XSLT field {field.Id}", "onchange", new ChangeEventArgs { Value = "upper-ascii" });
            return id;
        });
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = renderer.Dispatcher.InvokeAsync(() => renderer.ButtonAsync(root, "Review string transform"));
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            if (change == "owner") workspace.RecordMutation(workspace.Root.Identity);
            else
            {
                var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
                var key = new object();
                inputs.Set(key, "Other pending input", "draft");
                inputs.Remove(key);
            }
        });
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_RenderedReviewApplyReopenAndUndoPreserveSettings()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession();
            workspace.BeginDraft("structural flow");
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["parametersJson"] = "{}", ["unknown"] = "keep" };
            var original = JsonSerializer.Serialize(settings);
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await PrepareStructural(renderer, root);
            Assert.Equal(original, JsonSerializer.Serialize(settings));
            await renderer.ButtonAsync(root, "Propose empty element");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("<!--keep-->", proposed);
            Assert.Equal(original, JsonSerializer.Serialize(settings));
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input><Value>A</Value></Input>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("<Last", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(proposed, settings["xsltText"]);
            Assert.Equal("keep", settings["unknown"]);
            var reopened = JsonSerializer.Deserialize<Dictionary<string, string>>(JsonSerializer.Serialize(settings))!;
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Value>A</Value></Input>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new Mulse.CompatibilityPack.XsltRenderModule().RenderAsync(new("test", "ui-append", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = reopened }, TestContext.Current.CancellationToken);
            var xml = System.Xml.Linq.XDocument.Parse(Assert.Single(output.Payloads).GetText());
            Assert.Equal("A", xml.Root!.Element("First")!.Value);
            Assert.NotNull(xml.Root.Element("Last"));
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(original, JsonSerializer.Serialize(settings));
        });
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("ancestor")]
    public async Task StructuralAppend_ReviewedProposalRejectsChangedContext(string change)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("structural flow");
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await PrepareStructural(renderer, root);
            await renderer.ButtonAsync(root, "Propose empty element");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            if (change == "schema")
            {
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema + " " });
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
                Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            }
            else { workspace.RecordMutation(workspace.Root.Identity); workspace.RecordMutation(workspace.Root.Identity); }
            await Call(renderer.Editor, "ApplyAsync");
            Assert.Equal(StructuralSource, settings["xsltText"]);
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task StructuralAppend_NoEligibleParentOffersNoParentPickerOrProposal()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Root><xsl:if test='/Input'><Child/></xsl:if></Root></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.ButtonAsync(root, "Find insertion parents");
            var structure = (XsltStructuralAnalysisResponseViewModel?)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor);
            Assert.True(structure is not null, Field(renderer.Editor, "_error").GetValue(renderer.Editor)?.ToString());
            Assert.Empty(structure!.Parents);
            Assert.DoesNotContain("XSLT insertion parent", renderer.AriaLabels(root));
            Assert.DoesNotContain("XSLT new element name", renderer.AriaLabels(root));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_ProtectsUnappliedFieldDraft()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "/Input/Value");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "/Input/Other" });
            await renderer.ButtonAsync(root, "Find insertion parents");
            Assert.Contains("discard visual field edits", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            Assert.Null(Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor));
            Assert.Equal("/Input/Other", ((Dictionary<string, string>)Field(renderer.Editor, "_values").GetValue(renderer.Editor)!)[field.Id]);
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralRemove_ReviewsAppliesAndUndoesOnlySelectedOutputSubtree()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><!--keep--><First><xsl:value-of select='/Input/Value'/></First><Last>fixed</Last></Result></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = source, ["custom"] = "keep" };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.ButtonAsync(root, "Find removable elements");
            var analysis = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            var target = Assert.Single(analysis.Parents, item => item.Name == "First");
            await renderer.EventAsync(root, "aria-label", "XSLT removal target", "onchange", new ChangeEventArgs { Value = target.Handle });
            await renderer.ButtonAsync(root, "Propose element removal");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.DoesNotContain("<First", proposed);
            Assert.Contains("<!--keep-->", proposed);
            Assert.Contains("complete output subtree", renderer.Text(root));
            Assert.Equal(source, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input><Value>A</Value></Input>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.DoesNotContain("<First", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            Assert.Contains("<Last>fixed</Last>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(proposed, settings["xsltText"]);
            Assert.Equal("keep", settings["custom"]);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GraphicalRepeat_ReviewsAppliesAndUndoesOrRejectsTargetSchema(bool withTargetSchema)
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Row/></Result></xsl:template></xsl:stylesheet>";
        const string sample = "<Input><Item>A</Item><Item>B</Item></Input>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source, ["other"] = "keep" };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(root, "Inspect source XML sample");
            if (withTargetSchema)
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
            await renderer.EventAsync(root, "aria-label", "XSLT connection to create", "onchange", new ChangeEventArgs { Value = "repeat" });
            await renderer.EventAsync(root, "aria-label", "Select source /Input/Item", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Row", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Review selected repeat");
            if (withTargetSchema)
            {
                Assert.Contains("cannot validate a target XSD", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
                Assert.Equal(source, settings["xsltText"]);
                return;
            }
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("for-each", proposed);
            Assert.Equal(source, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Equal(2, XDocument.Parse((string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!).Root!.Elements("Row").Count());
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(proposed, settings["xsltText"]);
            Assert.Equal("keep", settings["other"]);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task GraphicalRepeat_ChangingInspectedSampleInvalidatesReview()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Row/></Result></xsl:template></xsl:stylesheet>";
        const string sample = "<Input><Item>A</Item><Item>B</Item></Input>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(root, "Inspect source XML sample");
            await renderer.EventAsync(root, "aria-label", "XSLT connection to create", "onchange", new ChangeEventArgs { Value = "repeat" });
            await renderer.EventAsync(root, "aria-label", "Select source /Input/Item", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Row", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Review selected repeat");
            Assert.NotNull(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            await renderer.EventAsync(root, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = sample + " " });
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData("sample")]
    [InlineData("schema")]
    [InlineData("owner")]
    public async Task GraphicalRepeat_DelayedAnalysisCannotRestoreChangedDraft(string change)
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Row/></Result></xsl:template></xsl:stylesheet>";
        const string sample = "<Input><Item>A</Item><Item>B</Item></Input>";
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("repeat flow");
        var settings = new Dictionary<string, string> { ["xsltText"] = source };
        var root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var id = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(id, "Analyze inline XSLT");
            await renderer.EventAsync(id, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = sample });
            await renderer.ButtonAsync(id, "Inspect source XML sample");
            await renderer.EventAsync(id, "aria-label", "XSLT connection to create", "onchange", new ChangeEventArgs { Value = "repeat" });
            await renderer.EventAsync(id, "aria-label", "Select source /Input/Item", "onclick", new MouseEventArgs());
            await renderer.EventAsync(id, "aria-label", "Select target /Result/Row", "onclick", new MouseEventArgs());
            return id;
        });
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = renderer.Dispatcher.InvokeAsync(() => renderer.ButtonAsync(root, "Review selected repeat"));
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (change == "sample")
            {
                await renderer.EventAsync(root, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = sample + " " });
                await renderer.EventAsync(root, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = sample });
            }
            else if (change == "schema")
            {
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = "" });
            }
            else workspace.RecordMutation(workspace.Root.Identity);
        });
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralReorder_ReviewsComparesAppliesAndUndoesSelectedAdjacentElements()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><First/><Second/></Result></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = source, ["other"] = "keep" };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.ButtonAsync(root, "Find reorderable elements");
            var analysis = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            var first = Assert.Single(analysis.Parents, item => item.Name == "First");
            var second = Assert.Single(analysis.Parents, item => item.Name == "Second");
            await renderer.EventAsync(root, "aria-label", "XSLT reorder target", "onchange", new ChangeEventArgs { Value = second.Handle });
            await renderer.ButtonAsync(root, "Move selected output element earlier");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Equal(new[] { "Second", "First" }, XDocument.Parse(proposed).Descendants("Result").Single().Elements().Select(item => item.Name.LocalName));
            Assert.Equal(source, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Equal(new[] { "First", "Second" }, XDocument.Parse((string)Field(renderer.Editor, "_before").GetValue(renderer.Editor)!).Descendants("Result").Single().Elements().Select(item => item.Name.LocalName));
            Assert.Equal(new[] { "Second", "First" }, XDocument.Parse((string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!).Descendants("Result").Single().Elements().Select(item => item.Name.LocalName));
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(proposed, settings["xsltText"]);
            Assert.Equal("keep", settings["other"]);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(source, settings["xsltText"]);
            Assert.NotEqual(first.Handle, second.Handle);
        });
    }

    [Fact]
    public async Task SchemaConnection_UsesSelectedSchemasThroughReviewApplyAndUndo()
    {
        const string sourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:input' xmlns:i='urn:input' elementFormDefault='qualified'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:i='urn:input'><xsl:template match='/'><Result><Group><Value/></Group></Result></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source, ["custom"] = "keep" };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT source XSD", "oninput", new ChangeEventArgs { Value = sourceSchema });
            await renderer.ButtonAsync(root, "Inspect source XSD");
            await renderer.EventAsync(root, "aria-label", "Select source field /n1:Input/n1:Value", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = targetSchema });
            await renderer.ButtonAsync(root, "Inspect target XSD");
            await renderer.EventAsync(root, "aria-label", "Select target field /Result/Group/Value", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Find connectable output fields");
            var analysis = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            var target = Assert.Single(analysis.Parents, item => item.Name == "Value");
            await renderer.EventAsync(root, "aria-label", "XSLT connection target", "onchange", new ChangeEventArgs { Value = target.Handle });
            await renderer.ButtonAsync(root, "Propose field connection");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("/i:Input/i:Value", proposed);
            Assert.Equal(source, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<i:Input xmlns:i='urn:input'><i:Value>mapped</i:Value></i:Input>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Equal("", XDocument.Parse((string)Field(renderer.Editor, "_before").GetValue(renderer.Editor)!).Root!.Element("Group")!.Element("Value")!.Value);
            Assert.Equal("mapped", XDocument.Parse((string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!).Root!.Element("Group")!.Element("Value")!.Value);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal(proposed, settings["xsltText"]);
            Assert.Equal("keep", settings["custom"]);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_SelectedTargetPreselectsExactParentAndProtectsPendingWork()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Group/><Duplicate/><Duplicate/><Mapped><xsl:value-of select='/Input'/></Mapped></Result></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Duplicate", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.Contains("unique literal output", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Mapped", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.Contains("not an eligible insertion parent", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Group", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            var analysis = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            var parent = Assert.Single(analysis.Parents, item => item.Name == "Group");
            Assert.Equal(parent.Handle, (string)Field(renderer.Editor, "_structuralParent").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Child" });
            await renderer.EventAsync(root, "aria-label", "Select target /Result", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.Contains("Review or discard pending work", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            Assert.Equal("Child", (string)Field(renderer.Editor, "_structuralName").GetValue(renderer.Editor)!);
            Assert.Equal(parent.Handle, (string)Field(renderer.Editor, "_structuralParent").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Propose empty element");
            var proposal = XDocument.Parse((string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!);
            Assert.NotNull(proposal.Descendants("Group").Single().Element("Child"));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_SelectedParentCreatesEmptyOutputAndCanSetLiteral()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Group/></Result></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Group", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.Contains("Add child output", renderer.AriaLabels(root));
            Assert.DoesNotContain("XSLT insertion parent", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Empty" });
            await renderer.ButtonAsync(root, "Propose empty element");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            var emptySource = settings["xsltText"];
            Assert.Equal("", XDocument.Parse(XsltVisualProposalTests.Preview(emptySource, "<Input/>")).Root!.Element("Group")!.Element("Empty")!.Value);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Label == "Text in Empty");
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Group/Empty", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "literal & text" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Equal("literal & text", XDocument.Parse(XsltVisualProposalTests.Preview(settings["xsltText"], "<Input/>")).Root!.Element("Group")!.Element("Empty")!.Value);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(emptySource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_LiteralTextIsReviewedAndPendingDraftsAreProtected()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Select target /Result", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Message" });
            await renderer.EventAsync(root, "aria-label", "XSLT new element literal text", "oninput", new ChangeEventArgs { Value = "  & text  " });
            var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal(2, inputs.Entries.Count);
            await renderer.ButtonAsync(root, "Propose element with literal text");
            Assert.Equal(StructuralSource, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.False(inputs.HasEntries);
            Assert.Equal("  & text  ", XDocument.Parse(XsltVisualProposalTests.Preview(settings["xsltText"], "<Input/>")).Root!.Element("Message")!.Value);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_SchemaChangeRetainsDraftsUntilExplicitDiscard()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Select target /Result", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Message" });
            await renderer.EventAsync(root, "aria-label", "XSLT new element literal text", "oninput", new ChangeEventArgs { Value = "fixed text" });
            var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
            Assert.Contains(inputs.Entries, entry => entry.Text == "Message");
            Assert.Contains(inputs.Entries, entry => entry.Text == "fixed text");
            Assert.Null(Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.Null(Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
            foreach (var entry in inputs.Entries.ToArray()) inputs.Remove(entry.Key);
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.NotNull(Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor));
            await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Last" });
            await renderer.EventAsync(root, "aria-label", "XSLT new element literal text", "oninput", new ChangeEventArgs { Value = "discard me" });
            await renderer.ButtonAsync(root, "Cancel adding output");
            Assert.False(inputs.HasEntries);
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_ChooseInspectedSchemaChildAndReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
            await renderer.ButtonAsync(root, "Inspect target XSD");
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Select target /Result", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Add child output to selected target");
            Assert.Contains("XSLT target XSD child name", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD child name", "onchange", new ChangeEventArgs { Value = "Last" });
            Assert.Equal("Last", (string)Field(renderer.Editor, "_structuralName").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Propose empty element");
            var proposal = XDocument.Parse((string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!);
            Assert.NotNull(proposal.Descendants("Result").Single().Element("Last"));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_WithoutSchema_ReviewsAppliesAndUndoes()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("schema-free");
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["other"] = "keep" };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.ButtonAsync(root, "Find insertion parents");
            var structure = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            var parent = Assert.Single(structure.Parents, item => item.Name == "Result");
            await renderer.EventAsync(root, "aria-label", "XSLT insertion parent", "onchange", new ChangeEventArgs { Value = parent.Handle });
            await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Last" });
            await renderer.ButtonAsync(root, "Propose empty element");
            Assert.Contains("No target XSD was supplied; element name, order and cardinality were not schema-checked.", renderer.Text(root));
            Assert.Equal(StructuralSource, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("<Last", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("<Last", settings["xsltText"]);
            Assert.Equal("keep", settings["other"]);
            var reopened = JsonSerializer.Deserialize<Dictionary<string, string>>(JsonSerializer.Serialize(settings))!;
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Value>A</Value></Input>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new Mulse.CompatibilityPack.XsltRenderModule().RenderAsync(new("test", "schema-free-append", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = reopened }, TestContext.Current.CancellationToken);
            var xml = System.Xml.Linq.XDocument.Parse(Assert.Single(output.Payloads).GetText());
            Assert.Equal("A", xml.Root!.Element("First")!.Value);
            Assert.NotNull(xml.Root.Element("Last"));
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_DesignerSaveAndReopenPreservesAppliedMap()
    {
        var original = XmlMappingTests.Pipeline();
        var baseline = new PipelineDefinition
        {
            Id = original.Id, Enabled = false, Fetches = original.Fetches, Parses = original.Parses,
            Deliveries = [new() { Render = new() { Module = "xslt-render", Settings = new() { ["xsltText"] = StructuralSource, ["custom"] = "keep" } }, Delivers = original.Deliveries[0].Delivers }]
        };
        var handler = new ProposalHandler();
        using var http = Client(handler);
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", FlowView(baseline));
        var node = ((System.Collections.IEnumerable)Property(designer, "MappingNodes").GetValue(designer)!).Cast<object>()
            .Single(item => (string)Property(item, "ModuleId").GetValue(item)! == "xslt-render");
        var settings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("designer save");
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await PrepareStructural(renderer, root, withSchema: false);
            await renderer.ButtonAsync(root, "Propose empty element");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
        });
        await Call(designer, "SaveAsync");
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var saved = Assert.IsType<PipelineDefinition>(handler.Saved);
        Invoke(designer, "BuildFromFlow", FlowView(saved));
        var reopened = ((System.Collections.IEnumerable)Property(designer, "MappingNodes").GetValue(designer)!).Cast<object>()
            .Single(item => (string)Property(item, "ModuleId").GetValue(item)! == "xslt-render");
        var reopenedSettings = (Dictionary<string, string>)Property(reopened, "Settings").GetValue(reopened)!;
        Assert.Equal("keep", reopenedSettings["custom"]);
        Assert.Contains("<Last", reopenedSettings["xsltText"]);
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Value>A</Value></Input>"), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "designer-append", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = reopenedSettings }, TestContext.Current.CancellationToken);
        var xml = System.Xml.Linq.XDocument.Parse(Assert.Single(output.Payloads).GetText());
        Assert.Equal("A", xml.Root!.Element("First")!.Value);
        Assert.NotNull(xml.Root.Element("Last"));
    }

    [Fact]
    public async Task StructuralReorder_DesignerSaveAndReopenPreservesAppliedOrder()
    {
        var original = XmlMappingTests.Pipeline();
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><First>first</First><Second>second</Second></Result></xsl:template></xsl:stylesheet>";
        var baseline = new PipelineDefinition
        {
            Id = original.Id, Enabled = false, Fetches = original.Fetches, Parses = original.Parses,
            Deliveries = [new() { Render = new() { Module = "xslt-render", Settings = new() { ["xsltText"] = source, ["custom"] = "keep" } }, Delivers = original.Deliveries[0].Delivers }]
        };
        var handler = new ProposalHandler();
        using var http = Client(handler);
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", FlowView(baseline));
        var node = ((System.Collections.IEnumerable)Property(designer, "MappingNodes").GetValue(designer)!).Cast<object>()
            .Single(item => (string)Property(item, "ModuleId").GetValue(item)! == "xslt-render");
        var settings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("designer reorder save");
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.ButtonAsync(root, "Find reorderable elements");
            var structure = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            var second = Assert.Single(structure.Parents, item => item.Name == "Second");
            await renderer.EventAsync(root, "aria-label", "XSLT reorder target", "onchange", new ChangeEventArgs { Value = second.Handle });
            await renderer.ButtonAsync(root, "Move selected output element earlier");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<Input/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
        });
        await Call(designer, "SaveAsync");
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var saved = Assert.IsType<PipelineDefinition>(handler.Saved);
        Invoke(designer, "BuildFromFlow", FlowView(saved));
        var reopened = ((System.Collections.IEnumerable)Property(designer, "MappingNodes").GetValue(designer)!).Cast<object>()
            .Single(item => (string)Property(item, "ModuleId").GetValue(item)! == "xslt-render");
        var reopenedSettings = (Dictionary<string, string>)Property(reopened, "Settings").GetValue(reopened)!;
        Assert.Equal("keep", reopenedSettings["custom"]);
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "designer-reorder", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = reopenedSettings }, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "Second", "First" }, XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!.Elements().Select(item => item.Name.LocalName));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("not an XSD")]
    public async Task StructuralAppend_SuppliedInvalidSchemaIsNeverIgnored(string schema)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = schema });
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.ButtonAsync(root, "Find insertion parents");
            if (schema != " ")
            {
                var analysis = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
                var parent = Assert.Single(analysis.Parents, item => item.Name == "Result");
                await renderer.EventAsync(root, "aria-label", "XSLT insertion parent", "onchange", new ChangeEventArgs { Value = parent.Handle });
                await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Last" });
                await renderer.ButtonAsync(root, "Propose empty element");
            }
            Assert.NotNull(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData("analysis", "schema")]
    [InlineData("append", "schema")]
    [InlineData("analysis", "add-schema")]
    [InlineData("append", "add-schema")]
    [InlineData("append", "name")]
    [InlineData("append", "literal")]
    [InlineData("append", "ancestor")]
    [InlineData("shortcut", "schema")]
    [InlineData("shortcut", "add-schema")]
    [InlineData("shortcut", "ancestor")]
    public async Task StructuralAppend_DelayedResponsesCannotRestoreChangedDraft(string operation, string change)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("structural flow");
        var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
        var root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var id = await renderer.MountWorkspaceAsync(settings, workspace);
            if (operation == "append") await PrepareStructural(renderer, id, change != "add-schema");
            else
            {
                if (change != "add-schema")
                    await renderer.EventAsync(id, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
                await renderer.ButtonAsync(id, "Analyze inline XSLT");
                if (operation == "shortcut") await renderer.EventAsync(id, "aria-label", "Select target /Result", "onclick", new MouseEventArgs());
            }
            return id;
        });
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = renderer.Dispatcher.InvokeAsync(() => renderer.ButtonAsync(root, operation == "analysis" ? "Find insertion parents" : operation == "shortcut" ? "Add child output to selected target" : "Propose empty element"));
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (change == "schema")
            {
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema + " " });
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
            }
            else if (change == "add-schema")
            {
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
                await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = "" });
            }
            else if (change == "name") await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Other" });
            else if (change == "literal")
            {
                await renderer.EventAsync(root, "aria-label", "XSLT new element literal text", "oninput", new ChangeEventArgs { Value = "changed" });
                await renderer.EventAsync(root, "aria-label", "XSLT new element literal text", "oninput", new ChangeEventArgs { Value = "" });
            }
            else workspace.RecordMutation(workspace.Root.Identity);
        });
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            if (operation is "analysis" or "shortcut" || change is "schema" or "add-schema") Assert.Null(Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_WorkspaceReplacementClearsSchemaAndReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new MappingWorkspaceSession(); first.BeginDraft("first");
            var second = new MappingWorkspaceSession(); second.BeginDraft("second");
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountWorkspaceAsync(settings, first);
            await PrepareStructural(renderer, root);
            await renderer.EventAsync(root, "aria-label", "XSLT new element literal text", "oninput", new ChangeEventArgs { Value = "retain this" });
            await renderer.ButtonAsync(root, "Propose element with literal text");
            Assert.NotNull(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            await renderer.ReplaceWorkspaceAsync(root, second);
            Assert.Contains(inputs.Entries, entry => entry.Text == "retain this");
            Assert.Equal("", renderer.Value(root, "XSLT target XSD"));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            await renderer.ReplaceWorkspaceAsync(root, first);
            Assert.Equal(StructuralSchema, renderer.Value(root, "XSLT target XSD"));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_IdenticalOwnerSwitchCannotReuseSchemaOrReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var second = new Dictionary<string, string>(first);
            var root = await renderer.MountAsync(first);
            await PrepareStructural(renderer, root);
            await renderer.ButtonAsync(root, "Propose empty element");
            await renderer.ReplaceAsync(root, second);
            Assert.Equal("", renderer.Value(root, "XSLT target XSD"));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            await Call(renderer.Editor, "ApplyAsync");
            Assert.Equal(StructuralSource, first["xsltText"]);
            Assert.Equal(StructuralSource, second["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_NewDraftInSameSessionCannotReuseSchemaOrReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("first");
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await PrepareStructural(renderer, root);
            await renderer.ButtonAsync(root, "Propose empty element");
            workspace.BeginDraft("second");
            await renderer.ReplaceWorkspaceAsync(root, workspace);
            Assert.Equal("", renderer.Value(root, "XSLT target XSD"));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task StructuralAppend_OnlyOffersEligibleRootAndCancelPreservesExactSource()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = StructuralSource };
            var root = await renderer.MountAsync(settings);
            await PrepareStructural(renderer, root);
            var structure = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
            Assert.Single(structure.Parents, item => item.Name == "Result");
            Assert.DoesNotContain(structure.Parents, item => item.Name == "First");
            await renderer.ButtonAsync(root, "Cancel structural proposal");
            Assert.Null(Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor));
            Assert.Equal(StructuralSource, settings["xsltText"]);
        });
    }

    private static async Task PrepareStructural(CanvasRenderer renderer, int root, bool withSchema = true)
    {
        if (withSchema)
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = StructuralSchema });
        await renderer.ButtonAsync(root, "Analyze inline XSLT");
        await renderer.ButtonAsync(root, "Find insertion parents");
        var structure = (XsltStructuralAnalysisResponseViewModel)Field(renderer.Editor, "_structuralAnalysis").GetValue(renderer.Editor)!;
        var parent = Assert.Single(structure.Parents, item => item.Name == "Result");
        await renderer.EventAsync(root, "aria-label", "XSLT insertion parent", "onchange", new ChangeEventArgs { Value = parent.Handle });
        await renderer.EventAsync(root, "aria-label", "XSLT new element name", "oninput", new ChangeEventArgs { Value = "Last" });
    }

    [Fact]
    public async Task Proposal_IsExplicitComparedConfirmedAndUndoRestoresOnlyXslt()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var settings = Settings(editor);
        var original = JsonSerializer.Serialize(settings);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        var notifications = 0;
        Property(editor, "Changed").SetValue(editor, EventCallback.Factory.Create(new object(), () => notifications++));
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Reviewed");
        Assert.Equal("Reviewed", Assert.Single(inputs.Entries).Text);
        await Call(editor, "BuildProposalAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Assert.Equal(0, notifications);
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
        await Call(editor, "CompareAsync");
        Assert.Contains("<Note>A &amp; B</Note>", (string)Field(editor, "_before").GetValue(editor)!);
        Assert.Contains("<Note>Reviewed</Note>", (string)Field(editor, "_after").GetValue(editor)!);
        await Call(editor, "ApplyAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Contains("Reviewed", settings["xsltText"]);
        Assert.False(inputs.HasEntries);
        Assert.Equal("{\"unused\":\"retained\"}", settings["parametersJson"]);
        Assert.Equal("keep", settings["unknown-setting"]);
        Assert.Equal(".custom", settings["outputExtension"]);
        Assert.Equal(1, notifications);
        Invoke(editor, "OnParametersSet");
        await Call(editor, "UndoAsync");
        Assert.Equal(original, JsonSerializer.Serialize(settings));
        Assert.Equal(2, notifications);
    }

    [Fact]
    public async Task ClearedConstant_CanBeReopenedSelectedAndEditedThroughTheUi()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Call(editor, "AnalyzeAsync");
        var originalField = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", originalField.Id, "");
        await Call(editor, "BuildProposalAsync");
        Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        var serializedSettings = JsonSerializer.Serialize(Settings(editor));
        var reopenedSettings = JsonSerializer.Deserialize<Dictionary<string, string>>(serializedSettings)!;
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(reopenedSettings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Assert.Single(Analysis(renderer.Editor).Fields, item => item.Label == "Text in Note" && item.Value == "");
            var connection = $"Select XSLT connection {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", connection, "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            Assert.Equal("", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Restored" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("<Note>Restored</Note>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("Restored", reopenedSettings["xsltText"]);
            Assert.Equal("keep", reopenedSettings["unknown-setting"]);
        });
    }

    [Fact]
    public async Task SchemaHints_FollowTheRenderedEditorOwner()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var second = new Dictionary<string, string>(first);
            var root = await renderer.MountAsync(first);
            await renderer.EventAsync(root, "aria-label", "XSLT source XSD", "oninput", new ChangeEventArgs { Value = "source hint" });
            await renderer.EventAsync(root, "aria-label", "XSLT target XSD", "oninput", new ChangeEventArgs { Value = "target hint" });
            await renderer.ReplaceAsync(root, first);
            Assert.Equal("source hint", renderer.Value(root, "XSLT source XSD"));
            Assert.Equal("target hint", renderer.Value(root, "XSLT target XSD"));
            await renderer.ReplaceAsync(root, second);
            Assert.Equal("", renderer.Value(root, "XSLT source XSD"));
            Assert.Equal("", renderer.Value(root, "XSLT target XSD"));
            Assert.Equal(first, second);
        });
    }

    [Fact]
    public async Task NoOpProposal_ExplainsDisabledApplyAndDoesNotMutateSettings()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Call(editor, "AnalyzeAsync");
            await Call(editor, "BuildProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await editor.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("Outputs match exactly for this sample", html);
            Assert.Contains("Apply is disabled because the proposed XSLT is identical", html);
            Assert.Matches("<button[^>]*disabled[^>]*>Apply proposed XSLT to this map</button>", html);
            await Call(editor, "ApplyAsync");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Null(Field(editor, "_undo").GetValue(editor));
            Assert.Contains("identical to the original", (string)Field(editor, "_error").GetValue(editor)!);
        });
    }

    [Fact]
    public async Task ChangedProposal_WithMatchingSampleOutputCanBeAppliedAndUndone()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Call(editor, "AnalyzeAsync");
            var field = Analysis(editor).Fields.Single(item => item.Value == "b:Details/b:CaseId");
            Invoke(editor, "Edit", field.Id, "b:Details/b:Other");
            await Call(editor, "BuildProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
            await Call(editor, "CompareAsync");
            Assert.Equal(Field(editor, "_before").GetValue(editor), Field(editor, "_after").GetValue(editor));
            Field(editor, "_approved").SetValue(editor, true);
            await editor.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("Matching outputs do not prevent applying a changed stylesheet", html);
            Assert.Matches("<button(?![^>]*disabled)[^>]*>Apply proposed XSLT to this map</button>", html);
            await Call(editor, "ApplyAsync");
            Assert.Contains("b:Details/b:Other", settings["xsltText"]);
            await Call(editor, "UndoAsync");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData("build")]
    [InlineData("compare")]
    [InlineData("apply")]
    public async Task AncestorMutation_CannotBeReauthorizedByLocalReviewActions(string stage)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        var (workspace, parent) = AttachWorkspace(editor);
        var original = JsonSerializer.Serialize(Settings(editor));
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(item => item.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Reviewed");
        if (stage != "build") await Call(editor, "BuildProposalAsync");
        if (stage == "apply")
        {
            Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
        }
        workspace.RecordMutation(parent.Identity, "changed");
        workspace.RecordMutation(parent.Identity, "parent source");
        Invoke(editor, "OnParametersSet");
        var scope = (MappingOwnerScope)Field(editor, "_workspaceScope").GetValue(editor)!;
        Assert.Equal(MappingCapabilityStatus.SourceOnly, workspace.GetCapability(scope.Identity, "BuildProposal").Status);
        Assert.Equal(MappingCapabilityStatus.Unavailable, workspace.GetCapability(scope.Identity, "Apply").Status);
        if (stage == "build") await Call(editor, "BuildProposalAsync");
        else if (stage == "compare")
        {
            Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await Call(editor, "CompareAsync");
        }
        else await Call(editor, "ApplyAsync");
        Assert.Equal(original, JsonSerializer.Serialize(Settings(editor)));
        Assert.Contains("changed", (string)Field(editor, "_error").GetValue(editor)!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(stage == "apply" ? 2 : 0, handler.PreviewRequests);
        Assert.Equal("Reviewed", ((Dictionary<string, string>)Field(editor, "_values").GetValue(editor)!)[field.Id]);
    }

    [Fact]
    public async Task RenderedWorkspace_RejectsReviewedApplyAfterAncestorChange()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession();
            workspace.BeginDraft("rendered flow");
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing, ["other"] = "keep" };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "Reviewed" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            workspace.RecordMutation(workspace.Root.Identity);
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("review changed", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Equal("keep", settings["other"]);
        });
    }

    [Fact]
    public async Task LocalSampleAndFieldChanges_RetainValidUndoAfterDraftIsReverted()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        AttachWorkspace(editor);
        var original = JsonSerializer.Serialize(Settings(editor));
        await Prepare(editor);
        Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(item => item.Value == "Reviewed");
        Invoke(editor, "Edit", field.Id, "new draft");
        await Call(editor, "UndoAsync");
        Assert.Contains("protect unapplied visual edits", (string)Field(editor, "_error").GetValue(editor)!);
        Invoke(editor, "Edit", field.Id, "Reviewed");
        Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'><b:Other/></b:Billing>" });
        await Call(editor, "UndoAsync");
        Assert.Equal(original, JsonSerializer.Serialize(Settings(editor)));
    }

    [Fact]
    public async Task StaleFieldDraft_CanBeRevertedAndReanalyzedForTheCurrentOwner()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var (workspace, parent) = AttachWorkspace(editor);
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(item => item.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "draft");
        workspace.RecordMutation(parent.Identity, "changed");
        Invoke(editor, "OnParametersSet");
        await Call(editor, "AnalyzeAsync");
        Assert.Contains("protect unapplied visual edits", (string)Field(editor, "_error").GetValue(editor)!);
        Invoke(editor, "Edit", field.Id, "A & B");
        await Call(editor, "BuildProposalAsync");
        Assert.Contains("owner changed", (string)Field(editor, "_error").GetValue(editor)!);
        await Call(editor, "AnalyzeAsync");
        Invoke(editor, "Edit", Analysis(editor).Fields.Single(item => item.Value == "A & B").Id, "new draft");
        await Call(editor, "BuildProposalAsync");
        Assert.Contains("new draft", (string)Field(editor, "_proposed").GetValue(editor)!);
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Fact]
    public async Task LocalSampleChange_RetainsCurrentProposalButNotStaleUndo()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var (workspace, parent) = AttachWorkspace(editor);
        await Prepare(editor);
        Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Contains("Reviewed", Settings(editor)["xsltText"]);
        var applied = JsonSerializer.Serialize(Settings(editor));
        workspace.RecordMutation(parent.Identity, "changed");
        workspace.RecordMutation(parent.Identity, "parent source");
        Invoke(editor, "OnParametersSet");
        Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'><b:Other/></b:Billing>" });
        await Call(editor, "UndoAsync");
        Assert.Equal(applied, JsonSerializer.Serialize(Settings(editor)));
        Assert.Contains("undo is blocked", (string)Field(editor, "_error").GetValue(editor)!);
    }

    [Fact]
    public async Task ManualConnection_WorkspaceReviewAppliesAndUndoes()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
        Settings(editor)["xsltText"] = source;
        Invoke(editor, "OnParametersSet");
        AttachWorkspace(editor);
        await Call(editor, "AnalyzeAsync");
        var field = Assert.Single(Analysis(editor).Fields, item => item.CanConnect);
        Invoke(editor, "SetManualConnectionDraft", new XsltVisualEditViewModel(field.Id, "/Input/Value"));
        await (Task)Invoke(editor, "BuildManualConnectionAsync", field.Id)!;
        Assert.NotNull(Field(editor, "_proposed").GetValue(editor));
        Assert.Equal(source, Settings(editor)["xsltText"]);
        Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<Input><Value>mapped</Value></Input>" });
        await Call(editor, "CompareAsync");
        Assert.Equal("mapped", XDocument.Parse((string)Field(editor, "_after").GetValue(editor)!).Root!.Element("Value")!.Value);
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Contains("/Input/Value", Settings(editor)["xsltText"]);
        await Call(editor, "UndoAsync");
        Assert.Equal(source, Settings(editor)["xsltText"]);
    }

    [Fact]
    public async Task StaticConnection_ProposesComparesAppliesAndUndoesWithoutOverwritingDrafts()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Existing><xsl:value-of select='/Input/Value'/></Existing><Empty/></Result></xsl:template></xsl:stylesheet>";
        Settings(editor)["xsltText"] = source;
        Invoke(editor, "OnParametersSet");
        AttachWorkspace(editor);
        await Call(editor, "AnalyzeAsync");
        var field = Assert.Single(Analysis(editor).Fields, item => item.CanConnect);
        Invoke(editor, "SetManualConnectionDraft", new XsltVisualEditViewModel(field.Id, "/Input/Other"));
        await (Task)Invoke(editor, "BuildStaticConnectionAsync", ("/Input/Value", "/Result/Empty"))!;
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
        Assert.Contains("unapplied edits", (string)Field(editor, "_error").GetValue(editor)!);
        Invoke(editor, "SetManualConnectionDraft", new XsltVisualEditViewModel(field.Id, ""));
        await (Task)Invoke(editor, "BuildStaticConnectionAsync", ("/Input/Value", "/Result/Empty"))!;
        Assert.NotNull(Field(editor, "_proposed").GetValue(editor));
        Assert.Equal(source, Settings(editor)["xsltText"]);
        Invoke(editor, "SetSample", new ChangeEventArgs { Value = "<Input><Value>A</Value><Value>B</Value></Input>" });
        await Call(editor, "CompareAsync");
        var output = XDocument.Parse((string)Field(editor, "_after").GetValue(editor)!);
        Assert.Equal("A", output.Root!.Element("Empty")!.Value);
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Assert.Contains("/Input/Value", Settings(editor)["xsltText"]);
        await Call(editor, "UndoAsync");
        Assert.Equal(source, Settings(editor)["xsltText"]);
    }

    [Fact]
    public async Task InspectedRepeatedScalar_ExplainsScopeAndRejectsRootTarget()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("repeat hints");
            const string xslt = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Root/><xsl:for-each select='/Input/Item'><Row/></xsl:for-each></Result></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = xslt };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT source sample for tree hints", "oninput", new ChangeEventArgs { Value = "<Input><Item>A</Item><Item>B</Item></Input>" });
            await renderer.ButtonAsync(root, "Inspect source XML sample");
            await renderer.EventAsync(root, "aria-label", "Select source /Input/Item", "onclick", new MouseEventArgs());
            Assert.Contains("requires an existing repeat context at or below", renderer.Text(root));
            await renderer.EventAsync(root, "aria-label", "Select source /Input/Item", "ondragstart", new DragEventArgs());
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Root", "ondrop", new DragEventArgs());
            Assert.Contains("source must be within its current context", renderer.Text(root));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(xslt, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", "Select source /Input/Item", "ondragstart", new DragEventArgs());
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Row", "ondrop", new DragEventArgs());
            Assert.NotNull(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(xslt, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InspectedSource_DragRejectsHintChangeAndStaleOwner(bool sample)
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("inspected drag");
            const string xslt = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
            const string schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
            var settings = new Dictionary<string, string> { ["xsltText"] = xslt };
            var root = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var label = sample ? "XSLT source sample for tree hints" : "XSLT source XSD";
            var input = sample ? "<Input><Value/></Input>" : schema;
            var inspect = sample ? "Inspect source XML sample" : "Inspect source XSD";
            await renderer.EventAsync(root, "aria-label", label, "oninput", new ChangeEventArgs { Value = input });
            await renderer.ButtonAsync(root, inspect);
            Assert.Contains("Select source /Input/Value", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "Select source /Input/Value", "ondragstart", new DragEventArgs());
            await renderer.EventAsync(root, "aria-label", label, "oninput", new ChangeEventArgs { Value = input + " " });
            await renderer.EventAsync(root, "aria-label", "Select target /Result/Value", "ondrop", new DragEventArgs());
            Assert.Contains("changed during the drag", renderer.Text(root));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(xslt, settings["xsltText"]);
            await (Task)Invoke(renderer.Editor, "BuildStaticConnectionAsync", ("/Input/Value", "/Result/Value"))!;
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(xslt, settings["xsltText"]);

            await renderer.ButtonAsync(root, inspect);
            Assert.Contains("Select source /Input/Value", renderer.AriaLabels(root));
            var other = new MappingWorkspaceSession(); other.BeginDraft("other owner");
            await renderer.ReplaceWorkspaceAsync(root, other);
            await (Task)Invoke(renderer.Editor, "BuildStaticConnectionAsync", ("/Input/Value", "/Result/Value"))!;
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(xslt, settings["xsltText"]);
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task InspectedSource_HintChangeInvalidatesPendingOrReviewedProposal(bool pendingRequest, bool sample)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        const string xslt = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
        const string schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var settings = new Dictionary<string, string> { ["xsltText"] = xslt };
        var root = await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("inspected proposal");
            var id = await renderer.MountWorkspaceAsync(settings, workspace);
            await renderer.ButtonAsync(id, "Analyze inline XSLT");
            await renderer.EventAsync(id, "aria-label", sample ? "XSLT source sample for tree hints" : "XSLT source XSD", "oninput", new ChangeEventArgs { Value = sample ? "<Input><Value/></Input>" : schema });
            await renderer.ButtonAsync(id, sample ? "Inspect source XML sample" : "Inspect source XSD");
            return id;
        });
        if (pendingRequest) handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var proposal = renderer.Dispatcher.InvokeAsync(() => (Task)Invoke(renderer.Editor, "BuildStaticConnectionAsync", ("/Input/Value", "/Result/Value"))!);
        if (pendingRequest) await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        else await proposal.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            if (!pendingRequest) Assert.NotNull(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            await renderer.EventAsync(root, "aria-label", sample ? "XSLT source sample for tree hints" : "XSLT source XSD", "oninput", new ChangeEventArgs { Value = sample ? "<Input><Changed/></Input>" : schema + " " });
        });
        if (pendingRequest) handler.Pause!.SetResult(true);
        await proposal.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() =>
        {
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Contains("manual path draft is retained", renderer.Text(root));
            Assert.True(((PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!).HasEntries);
            Assert.Equal(xslt, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task ManualConnection_MountedWorkspaceApplyClearsOnlyItsPendingInput()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("manual connection");
            const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            await renderer.MountWorkspaceAsync(settings, workspace);
            await Call(renderer.Editor, "AnalyzeAsync");
            var field = Assert.Single(Analysis(renderer.Editor).Fields, item => item.CanConnect);
            Invoke(renderer.Editor, "SetManualConnectionDraft", new XsltVisualEditViewModel(field.Id, "/Input/Value"));
            var inputs = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.True(inputs.HasEntries);
            await (Task)Invoke(renderer.Editor, "BuildManualConnectionAsync", field.Id)!;
            Invoke(renderer.Editor, "SetSample", new ChangeEventArgs { Value = "<Input><Value>mapped</Value></Input>" });
            await Call(renderer.Editor, "CompareAsync");
            Field(renderer.Editor, "_approved").SetValue(renderer.Editor, true);
            await Call(renderer.Editor, "ApplyAsync");
            Assert.Contains("/Input/Value", settings["xsltText"]);
            Assert.False(inputs.HasEntries);
            await Call(renderer.Editor, "UndoAsync");
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task ManualConnection_OwnerChangeRejectsDelayedProposalAndRetainsPendingInput()
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
        Settings(editor)["xsltText"] = source;
        Invoke(editor, "OnParametersSet");
        var (workspace, parent) = AttachWorkspace(editor);
        await Call(editor, "AnalyzeAsync");
        var field = Assert.Single(Analysis(editor).Fields, item => item.CanConnect);
        Invoke(editor, "SetManualConnectionDraft", new XsltVisualEditViewModel(field.Id, "/Input/Value"));
        var inputs = (PendingMappingInputs)Field(editor, "_localInputs").GetValue(editor)!;
        Assert.True(inputs.HasEntries);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = (Task)Invoke(editor, "BuildManualConnectionAsync", field.Id)!;
        var first = await Task.WhenAny(handler.Entered.Task, pending).WaitAsync(TestContext.Current.CancellationToken);
        if (first == pending) await pending;
        Assert.Same(handler.Entered.Task, first);
        workspace.RecordMutation(parent.Identity, "changed");
        Invoke(editor, "OnParametersSet");
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
        Assert.True(inputs.HasEntries);
        Assert.Equal(source, Settings(editor)["xsltText"]);
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("proposal")]
    [InlineData("comparison")]
    public async Task AncestorMutation_RejectsDelayedResponses(string operation)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        var (workspace, parent) = AttachWorkspace(editor);
        if (operation != "analyze") await Prepare(editor);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Call(editor, operation == "analyze" ? "AnalyzeAsync" : operation == "proposal" ? "BuildProposalAsync" : "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        workspace.RecordMutation(parent.Identity, "changed");
        workspace.RecordMutation(parent.Identity, "parent source");
        Invoke(editor, "OnParametersSet");
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        if (operation == "analyze") Assert.Null(Field(editor, "_analysis").GetValue(editor));
        if (operation == "proposal") Assert.Null(Field(editor, "_proposed").GetValue(editor));
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Assert.Null(Field(editor, "_after").GetValue(editor));
        Assert.Equal(operation == "comparison" ? 1 : 0, handler.PreviewRequests);
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("proposal")]
    [InlineData("comparison")]
    public async Task ReplacingWorkspace_CannotRevivePriorReviewOrItsDelayedResponse(string operation)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        var (first, parent) = AttachWorkspace(editor);
        if (operation != "analyze") await Prepare(editor);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Call(editor, operation == "analyze" ? "AnalyzeAsync" : operation == "proposal" ? "BuildProposalAsync" : "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = new MappingWorkspaceSession();
        second.BeginDraft("second");
        Property(editor, "MappingWorkspace").SetValue(editor, second);
        Property(editor, "ParentOwnerScope").SetValue(editor, second.Root);
        Invoke(editor, "OnParametersSet");
        Property(editor, "MappingWorkspace").SetValue(editor, first);
        Property(editor, "ParentOwnerScope").SetValue(editor, parent);
        Invoke(editor, "OnParametersSet");
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        if (operation == "analyze") Assert.Null(Field(editor, "_analysis").GetValue(editor));
        if (operation == "proposal") Assert.Null(Field(editor, "_proposed").GetValue(editor));
        Assert.Null(Field(editor, "_before").GetValue(editor));
        await Call(editor, "CompareAsync");
        Assert.Contains("changed", (string)Field(editor, "_error").GetValue(editor)!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(operation == "comparison" ? 1 : 0, handler.PreviewRequests);
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Theory]
    [InlineData("xsltPath", @"C:\maps\original.xslt")]
    [InlineData("xsltText", "{{secret:map}}")]
    [InlineData("xsltText", "<broken>")]
    public async Task FailedAnalysis_PreservesAllSettingsAndReportsWhy(string key, string value)
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        Settings(editor)[key] = value;
        Invoke(editor, "OnParametersSet");
        var original = JsonSerializer.Serialize(Settings(editor));
        await Call(editor, "AnalyzeAsync");
        Assert.NotEmpty((string)Field(editor, "_error").GetValue(editor)!);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Equal(original, JsonSerializer.Serialize(Settings(editor)));
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("proposal")]
    [InlineData("comparison")]
    public async Task StaleResponse_CannotRestoreReviewAfterSettingsChange(string operation)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        if (operation != "analyze") await Prepare(editor);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Call(editor, operation == "analyze" ? "AnalyzeAsync" : operation == "proposal" ? "BuildProposalAsync" : "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Settings(editor)["parametersJson"] = "{\"newer\":\"value\"}";
        Invoke(editor, "OnParametersSet");
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Assert.Null(Field(editor, "_after").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Theory]
    [InlineData("analyze")]
    [InlineData("proposal")]
    [InlineData("comparison")]
    public async Task StaleOperation_CannotUnlockNewOwnerAnalysis(string operation)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        if (operation != "analyze") await Prepare(editor);
        var oldPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Pause = oldPause;
        var oldOperation = Call(editor, operation == "analyze" ? "AnalyzeAsync" : operation == "proposal" ? "BuildProposalAsync" : "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        var second = new Dictionary<string, string>(Settings(editor));
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        handler.Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var newPause = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        handler.Pause = newPause;
        var newOperation = Call(editor, "AnalyzeAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        oldPause.SetResult(true);
        await oldOperation.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        newPause.SetResult(true);
        await newOperation.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        Assert.NotNull(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.Equal(XsltVisualProposalTests.Billing, second["xsltText"]);
    }

    [Fact]
    public async Task VisualAndSampleChanges_InvalidateComparisonAndFailedPreviewCannotApply()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Prepare(editor);
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        Invoke(editor, "ClearComparison");
        await Call(editor, "ApplyAsync");
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
        var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Later");
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
        await Call(editor, "BuildProposalAsync");
        Field(editor, "_sample").SetValue(editor, "not XML");
        await Call(editor, "CompareAsync");
        Assert.Contains("cannot be applied", (string)Field(editor, "_error").GetValue(editor)!);
        Assert.Null(Field(editor, "_before").GetValue(editor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MidComparisonEdits_StopSecondPreviewAndInvalidateApproval(bool editField)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        using var editor = Editor(http);
        await Prepare(editor);
        handler.Pause = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Call(editor, "CompareAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (editField)
        {
            var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
            Invoke(editor, "Edit", field.Id, "Newer edit");
        }
        else
        {
            Field(editor, "_sample").SetValue(editor, "<Different/>");
            Invoke(editor, "ClearComparison");
        }
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
        handler.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, handler.PreviewRequests);
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Assert.Null(Field(editor, "_after").GetValue(editor));
        Assert.False((bool)Field(editor, "_approved").GetValue(editor)!);
        Assert.Equal(XsltVisualProposalTests.Billing, Settings(editor)["xsltText"]);
    }

    [Fact]
    public async Task NavigationDisposal_CancelsPendingAnalysisWithoutPublishingAnError()
    {
        var handler = new ProposalHandler { Pause = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var http = Client(handler);
        var editor = Editor(http);
        var pending = Call(editor, "AnalyzeAsync");
        await handler.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        editor.Dispose();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_error").GetValue(editor));
        Assert.False((bool)Field(editor, "_busy").GetValue(editor)!);
    }

    [Fact]
    public async Task Undo_DoesNotOverwriteInterveningSourceEdit()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Prepare(editor);
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        Settings(editor)["xsltText"] = "manual later edit";
        await Call(editor, "UndoAsync");
        Assert.Equal("manual later edit", Settings(editor)["xsltText"]);
        Assert.Contains("protect newer edits", (string)Field(editor, "_error").GetValue(editor)!);
    }

    [Fact]
    public async Task RenderedEditor_LabelsFieldsAndKeepsUnsupportedOutlineReadOnly()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Call(editor, "AnalyzeAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            var html = rendered.ToHtmlString();
            Assert.Contains("aria-label=\"XSLT visual outline\"", html);
            Assert.Contains("aria-label=\"XSLT visual field", html);
            Assert.Contains("FullySupported", html);
            Assert.Contains("aria-label=\"Graphical XSLT mapping designer\"", html);
            Assert.Contains("class=\"value-link", html);
            Assert.Contains("class=\"structure-link", html);
            Assert.Contains("rows=\"2\"", html);
            var category = Analysis(editor).Fields.Single(field => field.Value == "demo");
            var value = Analysis(editor).Fields.Single(field => field.Value == "b:Details/b:CaseId");
            var outline = html[html.IndexOf("<ul class=\"xslt-outline\"", StringComparison.Ordinal)..];
            var summary = outline.IndexOf("Output Summary", StringComparison.Ordinal);
            var categoryInput = outline.IndexOf($"XSLT visual field {category.Id}:", StringComparison.Ordinal);
            var caseNode = outline.IndexOf("Output Case", StringComparison.Ordinal);
            var valueInput = outline.IndexOf($"XSLT visual field {value.Id}:", StringComparison.Ordinal);
            var noteNode = outline.IndexOf("Output Note", StringComparison.Ordinal);
            Assert.True(summary < categoryInput && categoryInput < caseNode && caseNode < valueInput && valueInput < noteNode);
            Assert.DoesNotContain("Apply proposed XSLT to this map", html);
            await Prepare(editor);
            await Call(editor, "CompareAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            html = rendered.ToHtmlString();
            Assert.Contains("aria-label=\"Changed XSLT fields\"", html);
            Assert.Contains("Before:", html);
            Assert.Contains("After:", html);
            Assert.Contains("aria-label=\"Original XSLT source\"", html);
            Assert.Contains("aria-label=\"Proposed XSLT source\"", html);
            Assert.Contains("tabindex=\"0\" role=\"region\"", html);
            Assert.Contains("Outputs differ for this sample", html);
            Assert.Contains("including any behavior differences", html);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            settings["xsltText"] = XsltVisualProposalTests.Billing.Replace("\n", "\r\n", StringComparison.Ordinal)
                .Replace("<xsl:output", "<xsl:param name='p'/><xsl:output", StringComparison.Ordinal);
            var unsupportedSource = settings["xsltText"];
            var unsupportedSettings = JsonSerializer.Serialize(settings);
            await editor.SetParametersAsync(ParameterView.Empty);
            await Call(editor, "AnalyzeAsync");
            await editor.SetParametersAsync(ParameterView.Empty);
            html = rendered.ToHtmlString();
            Assert.Contains("PartiallySupported", html);
            Assert.Contains("xsl:param", html);
            Assert.DoesNotContain("Build proposed XSLT", html);
            Assert.DoesNotContain("aria-label=\"XSLT visual field", html);
            Assert.Contains("Read-only canvas", html);
            Assert.DoesNotContain("aria-label=\"Canvas XSLT field", html);
            await Call(editor, "BuildProposalAsync");
            Assert.Equal(unsupportedSource, settings["xsltText"]);
            Assert.Equal(unsupportedSettings, JsonSerializer.Serialize(settings));
            Assert.Null(Field(editor, "_proposed").GetValue(editor));
        });
    }

    [Fact]
    public async Task UnifiedMap_RefreshesSourceFieldAfterVisualApplyAndUndoWithoutParentCallback()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var rendered = await renderer.RenderComponentAsync<XmlMapEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Module"] = "xslt-render", ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Prepare(editor);
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Contains("<Note>Reviewed</Note>", WebUtility.HtmlDecode(rendered.ToHtmlString()));
            await Call(editor, "UndoAsync");
            Assert.Contains("<Note>A &amp; B</Note>", WebUtility.HtmlDecode(rendered.ToHtmlString()));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task UnappliedVisualText_SurvivesOwnerSwitchWithoutChangingEitherStylesheet()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var inputs = new PendingMappingInputs();
        editor.SharedInputs = inputs;
        await Prepare(editor);
        var first = Settings(editor);
        var other = new Dictionary<string, string>(first);
        Property(editor, "Settings").SetValue(editor, other);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("Reviewed", Assert.Single(inputs.Entries).Text);
        Assert.Equal(XsltVisualProposalTests.Billing, first["xsltText"]);
        Assert.Equal(first["xsltText"], other["xsltText"]);
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        inputs.Clear();
        Assert.False(inputs.HasEntries);
    }

    [Fact]
    public async Task DiscardingVisualText_InvalidatesReviewAndRestoresField()
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            await renderer.RenderComponentAsync<XsltVisualProposalEditor>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            var editor = activator.Editor!;
            await Prepare(editor);
            var inputs = (PendingMappingInputs)Field(editor, "_localInputs").GetValue(editor)!;
            inputs.Remove(Assert.Single(inputs.Entries).Key);
            Assert.Null(Field(editor, "_proposed").GetValue(editor));
            var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
            Assert.Equal(field.Value, ((Dictionary<string, string>)Field(editor, "_values").GetValue(editor)!)[field.Id]);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task SwitchingToIdenticalMap_ClearsReviewAndCannotUndoAnotherMap()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        await Prepare(editor);
        await Call(editor, "CompareAsync");
        Field(editor, "_approved").SetValue(editor, true);
        await Call(editor, "ApplyAsync");
        var otherMap = new Dictionary<string, string>(Settings(editor));
        Property(editor, "Settings").SetValue(editor, otherMap);
        await Call(editor, "UndoAsync");
        Assert.Contains("Reviewed", otherMap["xsltText"]);
        Invoke(editor, "OnParametersSet");
        Assert.Null(Field(editor, "_undo").GetValue(editor));
        Assert.Null(Field(editor, "_analysis").GetValue(editor));
        Assert.Null(Field(editor, "_proposed").GetValue(editor));
    }

    [Fact]
    public async Task ComparisonFixtures_AreScopedToOwnerAndRestoredOnReturn()
    {
        using var http = Client(new ProposalHandler());
        using var editor = Editor(http);
        var first = Settings(editor);
        var second = new Dictionary<string, string>(first);
        Field(editor, "_sample").SetValue(editor, "<First />");
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<First />", Field(editor, "_sample").GetValue(editor));
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("", Field(editor, "_sample").GetValue(editor));
        await Prepare(editor);
        Assert.Null(Field(editor, "_before").GetValue(editor));
        Field(editor, "_sample").SetValue(editor, "<Second />");
        Property(editor, "Settings").SetValue(editor, first);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<First />", Field(editor, "_sample").GetValue(editor));
        Property(editor, "Settings").SetValue(editor, second);
        Invoke(editor, "OnParametersSet");
        Assert.Equal("<Second />", Field(editor, "_sample").GetValue(editor));
        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData("render-dispatch", false)]
    [InlineData("render-dispatch", true)]
    [InlineData("map-dispatch-augment", true)]
    [InlineData("native", true)]
    [InlineData("odx", true)]
    public async Task EmptyMap_NestedCreationAndUndoPreserveSiblingChoices(string owner, bool pipeline)
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var empty = new Dictionary<string, string> { ["custom"] = "keep" };
            var sibling = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["custom"] = "sibling" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = empty }, new { module = "xslt-render", settings = sibling } });
            var top = new Dictionary<string, string> { ["metadataKey"] = "Map", ["batchMode"] = "PerSelection", ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new { value = "North", module = pipeline ? "render-pipeline" : "xslt-render", settings = pipeline ? new Dictionary<string, string> { ["stagesJson"] = stages } : empty },
                new { value = "South", module = "xslt-render", settings = sibling }
            }) };
            ModuleViewModel[] modules = [new("xslt-render", "XSLT", "Render", "Custom stylesheet", [], [], [], []), new("render-pipeline", "Pipeline", "Render", "Ordered maps", [], [], [], [])];
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("nested empty map");
            RenderFragment child = builder =>
            {
                builder.OpenComponent<RenderDispatchEditor>(0);
                builder.AddAttribute(1, "Settings", top);
                builder.AddAttribute(2, "Modules", modules);
                builder.AddAttribute(3, "NativeSelectionMode", owner == "native");
                builder.AddAttribute(4, "OdxMode", owner == "odx");
                builder.AddAttribute(5, "SettingsModule", owner);
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<MappingWorkspaceSession>>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = workspace, ["ChildContent"] = child }));
            Assert.True(activator.Dispatch.TryOpenChoice("North"));
            var editor = activator.Target(pipeline);
            Assert.Same(workspace, editor.MappingWorkspace);
            await Call(editor, "CreateEmptyStylesheetAsync");
            var choices = Mulse.Modules.Mapping.RenderDispatchDefinition.Read(top["casesJson"]);
            Assert.Equal(JsonSerializer.Serialize(sibling), JsonSerializer.Serialize(choices[1].Settings));
            var selected = pipeline ? Mulse.Modules.Mapping.RenderPipelineDefinition.Read(choices[0].Settings["stagesJson"])[0].Settings : choices[0].Settings;
            Assert.Contains("<Result", selected["xsltText"]);
            Assert.Equal("keep", selected["custom"]);
            await Call(editor, "UndoAsync");
            choices = Mulse.Modules.Mapping.RenderDispatchDefinition.Read(top["casesJson"]);
            selected = pipeline ? Mulse.Modules.Mapping.RenderPipelineDefinition.Read(choices[0].Settings["stagesJson"])[0].Settings : choices[0].Settings;
            Assert.False(selected.ContainsKey("xsltText"));
            Assert.Equal("keep", selected["custom"]);
            Assert.Equal(JsonSerializer.Serialize(sibling), JsonSerializer.Serialize(choices[1].Settings));
        });
    }

    [Theory]
    [InlineData("render-dispatch", false)]
    [InlineData("render-dispatch", true)]
    [InlineData("map-dispatch-augment", true)]
    [InlineData("native", true)]
    [InlineData("odx", true)]
    public async Task NestedProposal_PropagatesThroughChoicesAndStagesAndReopensWithoutIdentityLoss(string owner, bool pipeline)
    {
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var map = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing, ["parametersJson"] = "{\"unused\":\"retained\"}", ["outputExtension"] = ".custom", ["unknown-setting"] = "keep" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "xslt-render", settings = map } });
            var top = new Dictionary<string, string> { ["metadataKey"] = "Map", ["batchMode"] = "PerSelection", ["casesJson"] = JsonSerializer.Serialize(new[]
            {
                new { value = "North", module = pipeline ? "render-pipeline" : "xslt-render", settings = pipeline ? new Dictionary<string, string> { ["stagesJson"] = stages } : map },
                new { value = "South", module = "xslt-render", settings = map }
            }) };
            ModuleViewModel[] modules = [new("xslt-render", "XSLT", "Render", "Custom stylesheet", [], [], [], []), new("render-pipeline", "Pipeline", "Render", "Ordered maps", [], [], [], [])];
            var notifications = 0;
            var parameters = new Dictionary<string, object?> { ["Settings"] = top, ["Modules"] = modules, ["NativeSelectionMode"] = owner == "native", ["OdxMode"] = owner == "odx", ["SettingsModule"] = owner,
                ["Changed"] = EventCallback.Factory.Create(new object(), () => notifications++) };
            await renderer.RenderComponentAsync<RenderDispatchEditor>(ParameterView.FromDictionary(parameters));
            Assert.All(activator.Editors, item => Assert.False(item.Active));
            Assert.True(activator.Dispatch.TryOpenChoice("North"));
            var editor = activator.Target(pipeline);
            Assert.True(editor.Active);
            Assert.False(activator.TargetChoice("South").Active);
            var original = top["casesJson"];
            await Prepare(editor);
            await Call(editor, "CompareAsync");
            Assert.Equal(original, top["casesJson"]);
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Equal(1, notifications);
            var choices = Mulse.Modules.Mapping.RenderDispatchDefinition.Read(top["casesJson"]);
            Assert.Equal(new[] { "North", "South" }, choices.Select(choice => choice.Value));
            Assert.Equal(pipeline ? "render-pipeline" : "xslt-render", choices[0].Module);
            Assert.Equal(JsonSerializer.Serialize(map), JsonSerializer.Serialize(choices[1].Settings));
            IReadOnlyDictionary<string, string> changed = choices[0].Settings;
            if (pipeline)
            {
                var parsed = Mulse.Modules.Mapping.RenderPipelineDefinition.Read(changed["stagesJson"]);
                Assert.Equal(new[] { "xslt-render", "xslt-render" }, parsed.Select(stage => stage.Module));
                Assert.Equal(JsonSerializer.Serialize(map), JsonSerializer.Serialize(parsed[1].Settings));
                changed = parsed[0].Settings;
            }
            Assert.Contains("Reviewed", changed["xsltText"]);
            Assert.Equal(map["parametersJson"], changed["parametersJson"]);
            Assert.Equal(map["outputExtension"], changed["outputExtension"]);
            Assert.Equal("keep", changed["unknown-setting"]);
            Assert.Equal("Map", top["metadataKey"]);
            Assert.Equal("PerSelection", top["batchMode"]);
            parameters["Settings"] = JsonSerializer.Deserialize<Dictionary<string, string>>(JsonSerializer.Serialize(top))!;
            await renderer.RenderComponentAsync<RenderDispatchEditor>(ParameterView.FromDictionary(parameters));
            var reopened = activator.Target(pipeline);
            Assert.Equal(changed["xsltText"], Settings(reopened)["xsltText"]);
            Assert.Null(Field(reopened, "_undo").GetValue(reopened));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeStatement_XsltApplyAndUndoStayOnExactOwner(bool pipeline)
    {
        var map = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["custom"] = "keep" };
        var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map } });
        var native = new NativeFlowEditorModel { Nodes = [new() { Id = "first", Kind = "Render", Module = pipeline ? "render-pipeline" : "xslt-render", Settings = pipeline ? new() { ["stagesJson"] = stages } : map }, new() { Id = "second", Kind = "Render", Module = "unavailable", Settings = new() { ["opaque"] = "sibling" } }] };
        var source = JsonSerializer.Serialize(native, JsonSerializerOptions.Web);
        var owner = new Dictionary<string, string> { ["flowJson"] = source, ["other"] = "keep" };
        var handler = new ProposalHandler();
        using var http = Client(handler);
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ModuleViewModel[] modules = [new("xslt-render", "XSLT", "Render", "Custom stylesheet", [], [], [], []), new("render-pipeline", "Pipeline", "Render", "Ordered maps", [], [], [], [])];
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("native nested");
            RenderFragment child = builder =>
            {
                builder.OpenComponent<NativeFlowEditor>(0);
                builder.AddAttribute(1, "Owner", owner);
                builder.AddAttribute(2, "Value", owner["flowJson"]);
                builder.AddAttribute(3, "ValueChanged", EventCallback.Factory.Create<string>(new object(), value => owner["flowJson"] = value));
                builder.AddAttribute(4, "Modules", modules);
                builder.AddAttribute(5, "MappingOnly", true);
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<MappingWorkspaceSession>>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = workspace, ["ChildContent"] = child }));
            var editor = Assert.Single(activator.Editors);
            Assert.Equal(pipeline ? "renderer-pipeline" : "native-map-statement", editor.ParentOwnerScope?.Kind);
            await Call(editor, "AnalyzeAsync");
            await Call(editor, "AnalyzeStructureAsync");
            var analysis = Assert.IsType<XsltStructuralAnalysisResponseViewModel>(Field(editor, "_structuralAnalysis").GetValue(editor));
            Invoke(editor, "SetStructuralParent", new ChangeEventArgs { Value = Assert.Single(analysis.Parents, item => item.Name == "Result").Handle });
            Invoke(editor, "SetStructuralName", new ChangeEventArgs { Value = "Last" });
            await Call(editor, "BuildStructuralProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<Input><Value>A</Value></Input>");
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            var applied = JsonSerializer.Deserialize<NativeFlowEditorModel>(owner["flowJson"], JsonSerializerOptions.Web)!;
            var appliedSettings = pipeline ? RenderPipelineDefinition.Read(applied.Nodes[0].Settings["stagesJson"])[0].Settings : applied.Nodes[0].Settings;
            Assert.Contains("<Last", appliedSettings["xsltText"]);
            Assert.Equal("keep", owner["other"]);
            Assert.Equal("sibling", applied.Nodes[1].Settings["opaque"]);
            Assert.True((bool)Invoke(editor, "UndoCurrent")!);
            await Call(editor, "UndoAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            var restored = JsonSerializer.Deserialize<NativeFlowEditorModel>(owner["flowJson"], JsonSerializerOptions.Web)!;
            var settings = pipeline ? RenderPipelineDefinition.Read(restored.Nodes[0].Settings["stagesJson"])[0].Settings : restored.Nodes[0].Settings;
            Assert.Equal(StructuralSource, settings["xsltText"]);
            Assert.Equal("sibling", restored.Nodes[1].Settings["opaque"]);
        });
    }

    [Fact]
    public async Task OdxSendPipeline_XsltApplyUndoKeepsMountedOwnerAndSiblingSettings()
    {
        var source = UnifiedEmbeddedMappingUiTests.Source();
        using var sourceDocument = JsonDocument.Parse(source);
        var sendId = sourceDocument.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
        var map = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["custom"] = "keep" };
        var owner = new Dictionary<string, string>
        {
            ["programJson"] = source,
            ["sendsJson"] = JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "sink", settings = new Dictionary<string, string> { ["destination"] = "keep" }, pipeline = new[] { new { module = "xslt-render", settings = map } } } })
        };
        using var http = Client(new ProposalHandler());
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ModuleViewModel[] modules = [new("xslt-render", "XSLT", "Render", "Custom stylesheet", [], [], [], []), new("sink", "Sink", "Deliver", "Delivery", [], [], [], [])];
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("odx send nested");
            RenderFragment child = builder =>
            {
                builder.OpenComponent<OdxSendEditor>(0);
                builder.AddAttribute(1, "Settings", owner);
                builder.AddAttribute(2, "Modules", modules);
                builder.AddAttribute(3, "MappingOnly", true);
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<MappingWorkspaceSession>>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = workspace, ["ChildContent"] = child }));
            var editor = Assert.Single(activator.Editors);
            var pipelineEditor = Assert.IsType<RenderPipelineEditor>(Field(activator, "_pipeline").GetValue(activator));
            var pipelineScope = Assert.IsType<MappingOwnerScope>(Field(pipelineEditor, "_workspaceScope").GetValue(pipelineEditor));
            var sendScope = Assert.IsType<MappingOwnerScope>(pipelineEditor.ParentOwnerScope);
            var sibling = workspace.GetOwner(pipelineScope, new object(), "sibling", "unchanged");
            workspace.SetCapabilities(sibling.Identity, [new("Preview", MappingCapabilityStatus.Editable, "")]);
            var siblingTicket = workspace.BeginOperation(sibling.Identity, "Preview", "unchanged");
            await Call(editor, "AnalyzeAsync");
            await Call(editor, "AnalyzeStructureAsync");
            var analysis = Assert.IsType<XsltStructuralAnalysisResponseViewModel>(Field(editor, "_structuralAnalysis").GetValue(editor));
            Invoke(editor, "SetStructuralParent", new ChangeEventArgs { Value = Assert.Single(analysis.Parents, item => item.Name == "Result").Handle });
            Invoke(editor, "SetStructuralName", new ChangeEventArgs { Value = "Last" });
            await Call(editor, "BuildStructuralProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<Input><Value>A</Value></Input>");
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            var ticket = Assert.IsType<MappingOperationTicket>(Field(editor, "_undoTicket").GetValue(editor));
            var currentPipeline = Assert.IsType<MappingOwnerScope>(Field(pipelineEditor, "_workspaceScope").GetValue(pipelineEditor));
            Assert.True((bool)Invoke(editor, "UndoCurrent")!, $"ticket={ticket.Revision}, current={workspace.Get(ticket.Owner).Revision}, editors={activator.Editors.Count}, pipeline={pipelineScope.Revision}/{currentPipeline.Revision}/{workspace.Get(pipelineScope.Identity).Revision}, send={sendScope.Revision}/{workspace.Get(sendScope.Identity).Revision}");
            Assert.False(workspace.IsCurrent(siblingTicket, "unchanged"));
            Assert.Same(editor, Assert.Single(activator.Editors));
            var binding = Assert.Single(Mulse.Modules.Orchestration.OdxSendBindings.Read(owner["sendsJson"]));
            Assert.Contains("<Last", binding.Pipeline[0].Settings["xsltText"]);
            Assert.Equal("keep", binding.Settings["destination"]);
            await Call(editor, "UndoAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            binding = Assert.Single(Mulse.Modules.Orchestration.OdxSendBindings.Read(owner["sendsJson"]));
            Assert.Equal(StructuralSource, binding.Pipeline[0].Settings["xsltText"]);
            Assert.Equal(source, owner["programJson"]);
            Assert.Equal("keep", binding.Settings["destination"]);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuralAppend_NestedChoiceSaveReopenAndProductionDispatchPreserveSiblings(bool pipeline)
    {
        const string identity = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><xsl:copy-of select='.'/></xsl:template></xsl:stylesheet>";
        var map = new Dictionary<string, string> { ["xsltText"] = StructuralSource, ["custom"] = "keep" };
        var siblingStage = new Dictionary<string, string> { ["xsltText"] = identity, ["custom"] = "second stage" };
        var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "xslt-render", settings = siblingStage } });
        var top = new Dictionary<string, string> { ["metadataKey"] = "Map", ["batchMode"] = "PerSelection", ["custom"] = "owner", ["casesJson"] = JsonSerializer.Serialize(new[]
        {
            new { value = "North", module = pipeline ? "render-pipeline" : "xslt-render", settings = pipeline ? new Dictionary<string, string> { ["stagesJson"] = stages, ["custom"] = "pipeline" } : map },
            new { value = "South", module = "xslt-render", settings = map }
        }) };
        var originalCases = top["casesJson"];
        var baseline = XmlMappingTests.Pipeline();
        var flow = new PipelineDefinition
        {
            Id = baseline.Id, Enabled = false, Fetches = baseline.Fetches, Parses = baseline.Parses,
            Deliveries = [new() { Render = new() { Module = "render-dispatch", Settings = top }, Delivers = baseline.Deliveries[0].Delivers }]
        };
        var handler = new ProposalHandler();
        using var http = Client(handler);
        var designer = new Designer();
        Property(designer, "ApiClient").SetValue(designer, new MulseApiClient(http));
        Property(designer, "Navigation").SetValue(designer, new TestNavigation());
        Invoke(designer, "BuildFromFlow", FlowView(flow));
        var node = ((System.Collections.IEnumerable)Property(designer, "MappingNodes").GetValue(designer)!).Cast<object>()
            .Single(item => (string)Property(item, "ModuleId").GetValue(item)! == "render-dispatch");
        var settings = (Dictionary<string, string>)Property(node, "Settings").GetValue(node)!;
        var activator = new ProposalActivator();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            ModuleViewModel[] modules = [new("xslt-render", "XSLT", "Render", "Custom stylesheet", [], [], [], []), new("render-pipeline", "Pipeline", "Render", "Ordered maps", [], [], [], [])];
            var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("nested designer save");
            RenderFragment child = builder =>
            {
                builder.OpenComponent<RenderDispatchEditor>(0);
                builder.AddAttribute(1, "Settings", settings);
                builder.AddAttribute(2, "Modules", modules);
                builder.AddAttribute(3, "SettingsModule", "render-dispatch");
                builder.CloseComponent();
            };
            await renderer.RenderComponentAsync<CascadingValue<MappingWorkspaceSession>>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = workspace, ["ChildContent"] = child }));
            Assert.True(activator.Dispatch.TryOpenChoice("North"));
            var editor = activator.Target(pipeline);
            Assert.Same(workspace, editor.MappingWorkspace);
            await Call(editor, "AnalyzeAsync");
            await Call(editor, "AnalyzeStructureAsync");
            var analysis = Assert.IsType<XsltStructuralAnalysisResponseViewModel>(Field(editor, "_structuralAnalysis").GetValue(editor));
            var parent = Assert.Single(analysis.Parents, item => item.Name == "Result");
            Invoke(editor, "SetStructuralParent", new ChangeEventArgs { Value = parent.Handle });
            Invoke(editor, "SetStructuralName", new ChangeEventArgs { Value = "Last" });
            await Call(editor, "BuildStructuralProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<Input><Value>A</Value></Input>");
            await Call(editor, "CompareAsync");
            Assert.Equal(originalCases, settings["casesJson"]);
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            Assert.Contains("<Last", Settings(editor)["xsltText"]);
            Assert.NotEqual(originalCases, settings["casesJson"]);
            var undoTicket = Assert.IsType<MappingOperationTicket>(Field(editor, "_undoTicket").GetValue(editor));
            Assert.True((bool)Invoke(editor, "UndoCurrent")!, $"ticket={undoTicket.Revision}, current={workspace.Get(undoTicket.Owner).Revision}, parent={editor.ParentOwnerScope?.Kind}");
            await Call(editor, "UndoAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            Assert.Equal(StructuralSource, Settings(editor)["xsltText"]);
            var undoneChoices = RenderDispatchDefinition.Read(settings["casesJson"]);
            var undoneSettings = pipeline ? RenderPipelineDefinition.Read(undoneChoices[0].Settings["stagesJson"])[0].Settings : undoneChoices[0].Settings;
            Assert.Equal(StructuralSource, undoneSettings["xsltText"]);
            Assert.Equal(map, undoneChoices[1].Settings);
            await Call(editor, "AnalyzeAsync");
            await Call(editor, "AnalyzeStructureAsync");
            analysis = Assert.IsType<XsltStructuralAnalysisResponseViewModel>(Field(editor, "_structuralAnalysis").GetValue(editor));
            parent = Assert.Single(analysis.Parents, item => item.Name == "Result");
            Invoke(editor, "SetStructuralParent", new ChangeEventArgs { Value = parent.Handle });
            Invoke(editor, "SetStructuralName", new ChangeEventArgs { Value = "Last" });
            await Call(editor, "BuildStructuralProposalAsync");
            Field(editor, "_sample").SetValue(editor, "<Input><Value>A</Value></Input>");
            await Call(editor, "CompareAsync");
            Field(editor, "_approved").SetValue(editor, true);
            await Call(editor, "ApplyAsync");
            Assert.Null(Field(editor, "_error").GetValue(editor));
            var applied = Settings(editor)["xsltText"];
            workspace.RecordMutation(workspace.Root.Identity);
            workspace.RecordMutation(workspace.Root.Identity);
            await Call(editor, "UndoAsync");
            Assert.Contains("protect newer edits", (string)Field(editor, "_error").GetValue(editor)!);
            Assert.Equal(applied, Settings(editor)["xsltText"]);
        });
        await Call(designer, "SaveAsync");
        Assert.Null(Field(designer, "_errorMessage").GetValue(designer));
        var saved = Assert.IsType<PipelineDefinition>(handler.Saved);
        Invoke(designer, "BuildFromFlow", FlowView(saved));
        var reopenedNode = ((System.Collections.IEnumerable)Property(designer, "MappingNodes").GetValue(designer)!).Cast<object>()
            .Single(item => (string)Property(item, "ModuleId").GetValue(item)! == "render-dispatch");
        var reopened = (Dictionary<string, string>)Property(reopenedNode, "Settings").GetValue(reopenedNode)!;
        Assert.Equal("owner", reopened["custom"]);
        Assert.Equal("PerSelection", reopened["batchMode"]);
        var choices = RenderDispatchDefinition.Read(reopened["casesJson"]);
        Assert.Equal(new[] { "North", "South" }, choices.Select(choice => choice.Value));
        Assert.Equal(map, choices[1].Settings);
        IReadOnlyDictionary<string, string> edited = choices[0].Settings;
        if (pipeline)
        {
            Assert.Equal("pipeline", edited["custom"]);
            var reopenedStages = RenderPipelineDefinition.Read(edited["stagesJson"]);
            Assert.Equal(new[] { "xslt-render", "xslt-render" }, reopenedStages.Select(stage => stage.Module));
            Assert.Equal(siblingStage, reopenedStages[1].Settings);
            edited = reopenedStages[0].Settings;
        }
        Assert.Equal("keep", edited["custom"]);
        Assert.Contains("<Last", edited["xsltText"]);

        var catalog = new FakeExecutableModuleCatalog().AddRender(new XsltRenderModule());
        await using var runtimeServices = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var invoker = new Service.Modules.RenderModuleInvoker(runtimeServices);
        catalog.AddRender(new RenderPipelineModule(invoker));
        var batch = new IntegrationBatch([new("north.xml", BinaryData.FromString("<Input><Value>A</Value></Input>"), "application/xml", new Dictionary<string, string> { ["Map"] = "North" }),
            new("south.xml", BinaryData.FromString("<Input><Value>B</Value></Input>"), "application/xml", new Dictionary<string, string> { ["Map"] = "South" })]);
        var result = await new RenderDispatchModule(invoker).RenderAsync(new("test", "nested-append", DateTimeOffset.UtcNow), batch,
            new() { Module = "render-dispatch", Settings = reopened }, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Count);
        var north = System.Xml.Linq.XDocument.Parse(result.Payloads[0].GetText());
        var south = System.Xml.Linq.XDocument.Parse(result.Payloads[1].GetText());
        Assert.Equal("A", north.Root!.Element("First")!.Value);
        Assert.NotNull(north.Root.Element("Last"));
        Assert.Equal("B", south.Root!.Element("First")!.Value);
        Assert.Null(south.Root.Element("Last"));
    }

    [Fact]
    public async Task CanvasEvents_EditCompareInvalidateApplyAndUndoWithoutChangingOtherSettings()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing, ["outputExtension"] = ".custom", ["unknown-setting"] = "keep", ["parametersJson"] = "{\"unused\":\"retained\"}" };
            var original = JsonSerializer.Serialize(settings);
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "A & B");
            Assert.Contains("Tree navigation", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "Find target paths", "oninput", new ChangeEventArgs { Value = "no-match" });
            Assert.Equal(original, JsonSerializer.Serialize(settings));
            await renderer.EventAsync(root, "aria-label", $"Select XSLT connection {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            Assert.Equal("", renderer.Value(root, "Find target paths") ?? "");
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Graphical review" });
            Assert.Equal("Graphical review", renderer.Value(root, input));
            Assert.Equal(original, JsonSerializer.Serialize(settings));
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal("Graphical review", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "New graphical review" });
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            Assert.False((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Contains("<Note>New graphical review</Note>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("New graphical review", settings["xsltText"]);
            Assert.False(pending.HasEntries);
            Assert.Equal(".custom", settings["outputExtension"]);
            Assert.Equal("keep", settings["unknown-setting"]);
            Assert.Equal("{\"unused\":\"retained\"}", settings["parametersJson"]);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(original, JsonSerializer.Serialize(settings));
        });
    }

    [Fact]
    public async Task SharedTree_DuplicateOutputsEditExactFieldAndRepeatDraftUpdatesSourcePaths()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:source'><xsl:template match='/s:In'><Out><xsl:for-each select='s:Item'><xsl:choose><xsl:when test='s:Enabled'><Value><xsl:value-of select='s:A'/></Value></xsl:when><xsl:otherwise><Value><xsl:value-of select='s:B'/></Value></xsl:otherwise></xsl:choose></xsl:for-each></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var first = analysis.Fields.Single(item => item.Value == "s:A");
            var second = analysis.Fields.Single(item => item.Value == "s:B");
            var repeat = analysis.Fields.Single(item => item.Label == "Repeat source path");
            string Connection(XsltVisualFieldViewModel item) => $"Select XSLT connection {item.Id}: {item.Label}";
            string Input(XsltVisualFieldViewModel item) => $"Canvas XSLT field {item.Id}: {item.Label}";
            await renderer.EventAsync(root, "aria-label", Connection(second), "onclick", new MouseEventArgs());
            Assert.Equal("s:B", renderer.Value(root, Input(second)));
            Assert.DoesNotContain(Input(first), renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", Input(second), "oninput", new ChangeEventArgs { Value = "s:Other" });
            Assert.Contains("Select source /{urn:source}In/{urn:source}Item/{urn:source}Other", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", Connection(first), "onclick", new MouseEventArgs());
            Assert.Equal("s:A", renderer.Value(root, Input(first)));
            await renderer.EventAsync(root, "aria-label", Connection(repeat), "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", Input(repeat), "oninput", new ChangeEventArgs { Value = "s:Replacement" });
            Assert.Contains("Select source /{urn:source}In/{urn:source}Replacement/{urn:source}A", renderer.AriaLabels(root));
            Assert.DoesNotContain("Select source /{urn:source}In/{urn:source}Item/{urn:source}A", renderer.AriaLabels(root));
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Contains("Select source /{urn:source}In/{urn:source}Item/{urn:source}A", renderer.AriaLabels(root));
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("select=\"s:A\"", proposed);
            Assert.Contains("select=\"s:Other\"", proposed);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task SharedTree_RejectsDragWhenSourceDraftChangesDuringGesture()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Out><Existing><xsl:value-of select='/In/Value'/></Existing><Empty/></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Assert.Single(Analysis(renderer.Editor).Fields, item => item.Label == "Source value path");
            await renderer.EventAsync(root, "aria-label", "Select source /In/Value", "ondragstart", new DragEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Select XSLT connection {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "/In/Other" });
            await renderer.EventAsync(root, "aria-label", "Select target /Out/Empty", "ondrop", new DragEventArgs());
            Assert.Contains("changed during the drag", renderer.Text(root));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task SharedTree_LargeXsltOutputSearchOpensExactSourceBackedField()
    {
        var outputs = string.Concat(Enumerable.Range(0, 1100).Select(index => $"<F{index:D4}/>"));
        var source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Out>"
            + outputs + "<ZValue><xsl:value-of select='/In/Id'/></ZValue></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "/In/Id");
            Assert.DoesNotContain("Select target /Out/ZValue", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", "Find target paths", "oninput", new ChangeEventArgs { Value = "ZValue" });
            Assert.Contains("Select target /Out/ZValue", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", $"Select XSLT connection {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            Assert.Contains("Select target /Out/ZValue", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "/In/Other" });
            Assert.Equal(source, settings["xsltText"]);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Contains("select=\"/In/Other\"", (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasSelection_RevertZoomAndOwnerSwitchPreserveDraftIsolation()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = field.NodeIndex.ToString() });
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            Assert.Equal("A & B", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", "Zoom out XSLT canvas", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Reset canvas zoom");
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Draft" });
            await renderer.EventAsync(root, "aria-label", $"Revert XSLT canvas field {field.Id}", "onclick", new MouseEventArgs());
            Assert.Equal("A & B", renderer.Value(root, input));
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.False(pending.HasEntries);
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Recover this canvas draft" });
            var other = new Dictionary<string, string>(settings);
            await renderer.ReplaceAsync(root, other);
            Assert.Equal("Recover this canvas draft", Assert.Single(pending.Entries).Text);
            Assert.Null(Field(renderer.Editor, "_analysis").GetValue(renderer.Editor));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Equal(settings["xsltText"], other["xsltText"]);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = field.NodeIndex.ToString() });
            Assert.Equal("A & B", renderer.Value(root, input));
        });
    }

    [Fact]
    public async Task CanvasNestedControlProperties_ValidatePathsAndCompareChangedConditionalBehavior()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:source' exclude-result-prefixes='s'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/s:In'><Out><xsl:for-each select='s:Item'><xsl:choose><xsl:when test=\"s:Flag = 'yes'\"><Row><xsl:value-of select='s:Value'/></Row></xsl:when><xsl:otherwise><Skipped/></xsl:otherwise></xsl:choose></xsl:for-each></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "s:Value");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.ButtonAsync(root, "Select enclosing node");
            await renderer.ButtonAsync(root, "Select enclosing node");
            var condition = Analysis(renderer.Editor).Fields.Single(field => field.Label == "Condition XPath");
            var input = $"Canvas XSLT field {condition.Id}: {condition.Label}";
            Assert.Equal("s:Flag = 'yes'", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "//s:Flag" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Contains("Unable to build proposal", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "s:Flag = 'no'" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<In xmlns='urn:source'><Item><Flag>yes</Flag><Value>First</Value></Item><Item><Flag>no</Flag><Value>Second</Value></Item></In>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            Assert.Equal("<Out><Row>First</Row><Skipped /></Out>", (string)Field(renderer.Editor, "_before").GetValue(renderer.Editor)!);
            Assert.Equal("<Out><Skipped /><Row>Second</Row></Out>", (string)Field(renderer.Editor, "_after").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasMultiValueNodes_SelectExactAttributeAndConnectionWithoutEditingSiblings()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Out first='one' second='two'>text</Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var fields = Analysis(renderer.Editor).Fields;
            var first = fields.Single(field => field.Value == "one");
            var second = fields.Single(field => field.Value == "two");
            Assert.Equal(first.NodeIndex, second.NodeIndex);
            string Label(XsltVisualFieldViewModel field) => $"Canvas XSLT field {field.Id}: {field.Label}";
            string ValueLabel(XsltVisualFieldViewModel field) => $"Select XSLT value {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", ValueLabel(second), "onclick", new MouseEventArgs());
            Assert.Equal("two", renderer.Value(root, Label(second)));
            Assert.DoesNotContain(Label(first), renderer.AriaLabels(root));
            Assert.Equal("true", renderer.AttributeValue(root, ValueLabel(second), "aria-pressed"));
            Assert.Equal("false", renderer.AttributeValue(root, ValueLabel(first), "aria-pressed"));
            await renderer.EventAsync(root, "aria-label", Label(second), "oninput", new ChangeEventArgs { Value = "changed" });
            await renderer.ButtonAsync(root, "Show all node properties");
            Assert.Equal("one", renderer.Value(root, Label(first)));
            Assert.Equal("changed", renderer.Value(root, Label(second)));
            await renderer.EventAsync(root, "data-field-id", first.Id, "onclick", new MouseEventArgs());
            Assert.Equal("one", renderer.Value(root, Label(first)));
            Assert.DoesNotContain(Label(second), renderer.AriaLabels(root));
            Assert.Equal("false", renderer.AttributeValue(root, ValueLabel(second), "aria-pressed"));
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Contains("first=\"one\" second=\"changed\"", (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!);
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasFinder_SearchesOriginalAndEditedValuesWithoutLosingSelectionOrReview()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(field => field.Value == "A & B");
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            var nodeIndex = field.NodeIndex.ToString();
            await renderer.EventAsync(root, "aria-label", "Search XSLT canvas nodes", "oninput", new ChangeEventArgs { Value = "  TEXT IN NOTE  " });
            Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root));
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = nodeIndex });
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Find this draft" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            foreach (var query in new[] { "find THIS draft", "a & b" })
            {
                await renderer.EventAsync(root, "aria-label", "Search XSLT canvas nodes", "oninput", new ChangeEventArgs { Value = query });
                Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root));
                Assert.Equal("Find this draft", renderer.Value(root, input));
            }
            await renderer.EventAsync(root, "aria-label", "Show only edited XSLT nodes", "onclick", new MouseEventArgs());
            Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root));
            await renderer.EventAsync(root, "aria-label", "Search XSLT canvas nodes", "oninput", new ChangeEventArgs { Value = "no matches" });
            Assert.Equal(new[] { "", nodeIndex }, renderer.OptionValues(root)); // Selected node stays available outside the filter.
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            Assert.NotNull(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = "" });
            Assert.Equal(new[] { "" }, renderer.OptionValues(root));
            await renderer.ButtonAsync(root, "Clear node search");
            Assert.Equal(Analysis(renderer.Editor).Outline.Count + 1, renderer.OptionValues(root).Count);
            Assert.Equal("false", renderer.AttributeValue(root, "Show only edited XSLT nodes", "aria-pressed"));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasChildNavigation_DisambiguatesRepeatedValuePathsByTheirOutputParent()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Out><First><xsl:value-of select='/In/Value'/></First><Second><xsl:value-of select='/In/Value'/></Second></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var secondOutput = analysis.Outline.Select((node, index) => (node, index)).Single(item => item.node.Label == "Output Second");
            var fields = analysis.Fields.Where(field => field.Value == "/In/Value").ToArray();
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = secondOutput.index.ToString() });
            await renderer.EventAsync(root, "aria-label", $"Select XSLT child node {fields[1].NodeIndex}: xsl:value-of", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {fields[1].Id}: {fields[1].Label}";
            Assert.Equal("/In/Value", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "/In/Other" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Equal("<Out><First>A</First><Second>B</Second></Out>", XsltVisualProposalTests.Preview(proposed, "<In><Value>A</Value><Other>B</Other></In>"));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task Reanalysis_ProtectsActiveFieldRecoveryAndReviewUntilExplicitRevert()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var field = analysis.Fields.Single(field => field.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Keep draft" });
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            var key = Assert.Single(pending.Entries).Key;
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = Field(renderer.Editor, "_proposed").GetValue(renderer.Editor);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.Same(analysis, Analysis(renderer.Editor));
            Assert.Equal(proposed, Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Equal("Keep draft", renderer.Value(root, input));
            Assert.Same(key, Assert.Single(pending.Entries).Key);
            Assert.Contains("protect unapplied visual edits", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            await renderer.EventAsync(root, "aria-label", $"Revert XSLT canvas field {field.Id}", "onclick", new MouseEventArgs());
            Assert.False(pending.HasEntries);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.NotSame(analysis, Analysis(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_error").GetValue(renderer.Editor));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task FieldDraftHistory_CoalescesTypingRestoresRecoveryAndClearsRedoAfterNewEdit()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            var category = Analysis(renderer.Editor).Fields.Single(item => item.Value == "demo");
            async Task EditField(XsltVisualFieldViewModel field, string text)
            {
                await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
                await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = text });
            }
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            await EditField(note, "First");
            await EditField(note, "First complete");
            await EditField(category, "changed");
            Assert.Equal(2, pending.Entries.Count);
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Equal("demo", renderer.Value(root, $"Canvas XSLT field {category.Id}: {category.Label}"));
            Assert.Equal("First complete", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.False(pending.HasEntries);
            Assert.NotNull(renderer.AttributeValue(root, "Undo XSLT field edit", "disabled"));
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal("First complete", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal(2, pending.Entries.Count);
            await renderer.ButtonAsync(root, "Undo field edit");
            await EditField(note, "Replacement");
            Assert.NotNull(renderer.AttributeValue(root, "Redo XSLT field edit", "disabled"));
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal("Replacement", Assert.Single(pending.Entries).Text);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task FieldDraftHistory_InvalidatesReviewButUnchangedInputDoesNot()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {note.Id}: {note.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {note.Id}: {note.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Reviewed" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Reviewed" });
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            Assert.NotNull(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Equal("A & B", renderer.Value(root, input));
            Assert.Null(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            Assert.Null(Field(renderer.Editor, "_after").GetValue(renderer.Editor));
            Assert.False((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Redo field edit");
            Assert.Equal("Reviewed", renderer.Value(root, input));
            await Call(renderer.Editor, "ApplyAsync");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task FieldDraftHistory_DiscardAndOwnerChangeCannotResurrectOldInput()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {note.Id}: {note.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {note.Id}: {note.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Discard me" });
            await renderer.ButtonAsync(root, "Discard this unapplied text");
            Assert.Equal("A & B", renderer.Value(root, input));
            Assert.NotNull(renderer.AttributeValue(root, "Undo XSLT field edit", "disabled"));
            Assert.NotNull(renderer.AttributeValue(root, "Redo XSLT field edit", "disabled"));
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.Equal("A & B", renderer.Value(root, input));
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Other owner recovery" });
            await renderer.ReplaceAsync(root, new Dictionary<string, string>(settings));
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.NotNull(renderer.AttributeValue(root, "Undo XSLT field edit", "disabled"));
            Assert.NotNull(renderer.AttributeValue(root, "Redo XSLT field edit", "disabled"));
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal("Other owner recovery", Assert.Single(pending.Entries).Text);
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task UndoAppliedStylesheet_ProtectsNewerGraphicalDraftUntilFieldUndo()
    {
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings);
            await Prepare(renderer.Editor);
            await Call(renderer.Editor, "CompareAsync");
            Field(renderer.Editor, "_approved").SetValue(renderer.Editor, true);
            await Call(renderer.Editor, "ApplyAsync");
            var applied = settings["xsltText"];
            await renderer.ReplaceAsync(root, settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var note = Analysis(renderer.Editor).Fields.Single(item => item.Value == "Reviewed");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {note.Id}: {note.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {note.Id}: {note.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "New work" });
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(applied, settings["xsltText"]);
            Assert.Equal("New work", renderer.Value(root, input));
            Assert.Contains("protect unapplied visual edits", (string)Field(renderer.Editor, "_error").GetValue(renderer.Editor)!);
            var pending = (PendingMappingInputs)Field(renderer.Editor, "_localInputs").GetValue(renderer.Editor)!;
            Assert.Equal("New work", Assert.Single(pending.Entries).Text);
            await renderer.ButtonAsync(root, "Undo field edit");
            Assert.False(pending.HasEntries);
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task CanvasBranchFocus_CompactsGraphAndPreservesHiddenEditsInFullProposal()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Out><First>one</First><Second><Value>two</Value></Second></Out></xsl:template></xsl:stylesheet>";
        using var http = Client(new ProposalHandler());
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = source };
            var root = await renderer.MountAsync(settings);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var analysis = Analysis(renderer.Editor);
            var first = analysis.Fields.Single(item => item.Value == "one");
            var value = analysis.Fields.Single(item => item.Value == "two");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {first.Id}: {first.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {first.Id}: {first.Label}", "oninput", new ChangeEventArgs { Value = "hidden draft" });
            var second = analysis.Outline.Select((node, index) => (node, index)).Single(item => item.node.Label == "Output Second");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = second.index.ToString() });
            await renderer.ButtonAsync(root, "Focus selected branch");
            Assert.DoesNotContain($"Select XSLT node {first.NodeIndex}: Output First", renderer.AriaLabels(root));
            Assert.Contains($"Select XSLT node {value.NodeIndex}: Output Value", renderer.AriaLabels(root));
            await renderer.EventAsync(root, "aria-label", $"Select XSLT child node {value.NodeIndex}: Output Value", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {value.Id}: {value.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "visible draft" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Equal("<Out><First>hidden draft</First><Second><Value>visible draft</Value></Second></Out>", XsltVisualProposalTests.Preview(proposed, "<In/>"));
            await renderer.ButtonAsync(root, "Show entire map");
            Assert.Equal("visible draft", renderer.Value(root, input));
            Assert.Contains($"Select XSLT node {first.NodeIndex}: Output First", renderer.AriaLabels(root));
            Assert.NotNull(Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Focus selected branch");
            await renderer.EventAsync(root, "aria-label", "Find XSLT canvas node", "onchange", new ChangeEventArgs { Value = first.NodeIndex.ToString() });
            Assert.NotNull(renderer.AttributeValue(root, "Show entire map", "disabled"));
            Assert.Contains($"Select XSLT node {value.NodeIndex}: Output Value", renderer.AriaLabels(root));
            await renderer.ReplaceAsync(root, new Dictionary<string, string>(settings));
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            Assert.Contains($"Select XSLT node {first.NodeIndex}: Output First", renderer.AriaLabels(root));
            Assert.Equal(source, settings["xsltText"]);
        });
    }

    [Fact]
    public async Task SourceTabDownload_ExcludesUnappliedVisualProposal()
    {
        using var http = Client(new ProposalHandler());
        var browser = new ExportBrowser();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(browser).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings, tabbed: true);
            await renderer.ButtonAsync(root, "Analyze inline XSLT");
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            await renderer.EventAsync(root, "aria-label", $"Canvas XSLT field {field.Id}: {field.Label}", "oninput", new ChangeEventArgs { Value = "Not yet applied" });
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            var proposed = (string)Field(renderer.Editor, "_proposed").GetValue(renderer.Editor)!;
            Assert.Contains("Not yet applied", proposed);
            await renderer.ButtonAsync(root, "Source");
            await renderer.ButtonAsync(root, "Download inline XSLT");
            Assert.Equal(XsltVisualProposalTests.Billing, System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(browser.Content!)));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Equal(proposed, Field(renderer.Editor, "_proposed").GetValue(renderer.Editor));
        });
    }

    [Fact]
    public async Task TabbedEditor_AutomaticallyAnalyzesOnlyWhenActiveAndPreservesReviewAcrossViews()
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing };
            var root = await renderer.MountAsync(settings, tabbed: true, autoAnalyze: true, active: false);
            Assert.Equal(0, handler.AnalysisRequests);
            await renderer.SetActiveAsync(root, true);
            Assert.Equal(1, handler.AnalysisRequests);
            var field = Analysis(renderer.Editor).Fields.Single(item => item.Value == "A & B");
            await renderer.EventAsync(root, "aria-label", $"Select XSLT value {field.Id}: {field.Label}", "onclick", new MouseEventArgs());
            var input = $"Canvas XSLT field {field.Id}: {field.Label}";
            await renderer.EventAsync(root, "aria-label", input, "oninput", new ChangeEventArgs { Value = "Reviewed" });
            await renderer.ButtonAsync(root, "Protocol");
            await renderer.ButtonAsync(root, "Source");
            await renderer.ButtonAsync(root, "Test");
            await renderer.ButtonAsync(root, "Design");
            Assert.Equal("Reviewed", renderer.Value(root, input));
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Equal(1, handler.AnalysisRequests);
            await renderer.ButtonAsync(root, "Build proposed XSLT");
            Assert.Equal("Test", Field(renderer.Editor, "_view").GetValue(renderer.Editor)!.ToString());
            await renderer.EventAsync(root, "aria-label", "XSLT proposal comparison input", "oninput", new ChangeEventArgs { Value = "<b:Billing xmlns:b='urn:billing'/>" });
            await renderer.ButtonAsync(root, "Compare original and proposed output");
            await renderer.EventAsync(root, "type", "checkbox", "onchange", new ChangeEventArgs { Value = true });
            await renderer.ButtonAsync(root, "Design");
            await renderer.ButtonAsync(root, "Test");
            Assert.True((bool)Field(renderer.Editor, "_approved").GetValue(renderer.Editor)!);
            await renderer.ButtonAsync(root, "Apply proposed XSLT to this map");
            Assert.Contains("Reviewed", settings["xsltText"]);
            await renderer.ButtonAsync(root, "Design");
            Assert.Contains(Analysis(renderer.Editor).Fields, item => item.Value == "Reviewed");
            await renderer.ButtonAsync(root, "Undo last visual XSLT apply");
            Assert.Equal(XsltVisualProposalTests.Billing, settings["xsltText"]);
            Assert.Contains(Analysis(renderer.Editor).Fields, item => item.Value == "A & B");
        });
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("<xsl:stylesheet />", "C:\\maps\\billing.xslt")]
    public async Task TabbedEditor_EmptyAndPathBackedMapsDoNotAutoAnalyze(string text, string path)
    {
        var handler = new ProposalHandler();
        using var http = Client(handler);
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http))
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new CanvasRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = text, ["xsltPath"] = path };
            var root = await renderer.MountAsync(settings, tabbed: true, autoAnalyze: true);
            Assert.Equal(0, handler.AnalysisRequests);
            Assert.Null(Field(renderer.Editor, "_analysis").GetValue(renderer.Editor));
            await renderer.ButtonAsync(root, "Source");
            await renderer.ButtonAsync(root, "Test");
            Assert.Equal(text, settings["xsltText"]);
            Assert.Equal(path, settings["xsltPath"]);
        });
    }

#pragma warning disable BL0006 // Dispatch real canvas events, including nested components.
    private sealed class CanvasRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public XsltVisualProposalEditor Editor { get; private set; } = null!;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("XSLT canvas rendering failed.", exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<int> MountAsync(Dictionary<string, string> settings, bool tabbed = false, bool autoAnalyze = false, bool active = true)
        {
            Editor = (XsltVisualProposalEditor)InstantiateComponent(typeof(XsltVisualProposalEditor));
            var root = AssignRootComponentId(Editor);
            await RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Settings"] = settings, ["Tabbed"] = tabbed, ["AutoAnalyze"] = autoAnalyze, ["Active"] = active }));
            return root;
        }
        public async Task<int> MountWorkspaceAsync(Dictionary<string, string> settings, MappingWorkspaceSession workspace)
        {
            var host = (WorkspaceHost)InstantiateComponent(typeof(WorkspaceHost));
            var root = AssignRootComponentId(host);
            await RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?>
                { ["Settings"] = settings, ["Workspace"] = workspace, ["Capture"] = (Action<XsltVisualProposalEditor>)(editor => Editor = editor) }));
            return root;
        }
        public Task ReplaceAsync(int root, Dictionary<string, string> settings)
            => RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
        public Task ReplaceWorkspaceAsync(int root, MappingWorkspaceSession workspace)
            => RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Workspace"] = workspace }));
        public Task SetActiveAsync(int root, bool active)
            => RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Active"] = active }));
        public string? Value(int root, string label) => AttributeValue(root, label, "value");
        public string? AttributeValue(int root, string label, string attribute) => Element(root, frames => Attribute(frames, "aria-label", label))
            .FirstOrDefault(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == attribute).AttributeValue?.ToString();
        public IReadOnlyList<string> AriaLabels(int root) => Attributes(root, null, "aria-label");
        public IReadOnlyList<string> OptionValues(int root)
        {
            foreach (var id in Components(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "select") continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (!Attribute(children, "aria-label", "Find XSLT canvas node")) continue;
                    return children.Select((child, position) => (child, position))
                        .Where(item => item.child.FrameType == RenderTreeFrameType.Element && item.child.ElementName == "option")
                        .Select(item => children.Skip(item.position + 1).TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute)
                            .First(child => child.AttributeName == "value").AttributeValue)
                        .Select(value => value is true ? "" : value?.ToString() ?? "").ToArray();
                }
            }
            throw new InvalidOperationException("XSLT canvas finder not found.");
        }
        public string Text(int root) => string.Concat(Components(root).SelectMany(id =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).Where(frame => frame.FrameType == RenderTreeFrameType.Text).Select(frame => frame.TextContent);
        }));
        private IReadOnlyList<string> Attributes(int root, string? elementName, string attribute)
        {
            var values = new List<string>();
            foreach (var id in Components(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || elementName is not null && frame.ElementName != elementName) continue;
                    values.AddRange(frames.Array.Skip(index + 1).TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute)
                        .Where(child => child.AttributeName == attribute).Select(child => child.AttributeValue is true ? "" : child.AttributeValue?.ToString() ?? ""));
                }
            }
            return values;
        }
        public Task EventAsync(int root, string attribute, string value, string eventName, EventArgs args)
            => DispatchEventAsync(Element(root, frames => Attribute(frames, attribute, value)).Single(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == eventName).AttributeEventHandlerId, null, args);
        public Task ButtonAsync(int root, string text)
            => DispatchEventAsync(Element(root, frames => frames.Any(frame => frame.FrameType == RenderTreeFrameType.Text && frame.TextContent.Trim() == text))
                .Single(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
        private static bool Attribute(RenderTreeFrame[] frames, string name, string value)
            => frames.TakeWhile(frame => frame.FrameType == RenderTreeFrameType.Attribute).Any(frame => frame.AttributeName == name && frame.AttributeValue?.ToString() == value);
        private RenderTreeFrame[] Element(int root, Func<RenderTreeFrame[], bool> matches)
        {
            foreach (var id in Components(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element) continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (matches(children) && children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).Any(child => child.AttributeName.StartsWith("on", StringComparison.Ordinal) || child.AttributeName == "value")) return children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).ToArray();
                }
            }
            throw new InvalidOperationException("Requested XSLT canvas element not found.");
        }
        private IEnumerable<int> Components(int root)
        {
            yield return root;
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
                if (frames.Array[index].FrameType == RenderTreeFrameType.Component)
                    foreach (var id in Components(frames.Array[index].ComponentId)) yield return id;
        }
    }

    private sealed class WorkspaceHost : ComponentBase
    {
        [Parameter] public Dictionary<string, string> Settings { get; set; } = [];
        [Parameter] public MappingWorkspaceSession Workspace { get; set; } = default!;
        [Parameter] public Action<XsltVisualProposalEditor> Capture { get; set; } = default!;

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<MappingWorkspaceSession>>(0);
            builder.AddAttribute(1, "Value", Workspace);
            builder.AddAttribute(2, "ChildContent", (RenderFragment)(child =>
            {
                child.OpenComponent<XsltVisualProposalEditor>(0);
                child.AddAttribute(1, "Settings", Settings);
                child.AddComponentReferenceCapture(2, component => Capture((XsltVisualProposalEditor)component));
                child.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }
#pragma warning restore BL0006

    private static async Task Prepare(XsltVisualProposalEditor editor)
    {
        await Call(editor, "AnalyzeAsync");
        var field = Analysis(editor).Fields.Single(field => field.Value == "A & B");
        Invoke(editor, "Edit", field.Id, "Reviewed");
        await Call(editor, "BuildProposalAsync");
        Field(editor, "_sample").SetValue(editor, "<b:Billing xmlns:b='urn:billing'/>");
    }
    private static (MappingWorkspaceSession Workspace, MappingOwnerScope Parent) AttachWorkspace(XsltVisualProposalEditor editor)
    {
        var workspace = new MappingWorkspaceSession();
        workspace.BeginDraft("test flow");
        var parent = workspace.GetOwner(workspace.Root, new object(), "container", "parent source");
        Property(editor, "MappingWorkspace").SetValue(editor, workspace);
        Property(editor, "ParentOwnerScope").SetValue(editor, parent);
        Invoke(editor, "OnParametersSet");
        return (workspace, parent);
    }
    private static XsltVisualProposalEditor Editor(HttpClient http)
    {
        var editor = new XsltVisualProposalEditor();
        Property(editor, "ApiClient").SetValue(editor, new MulseApiClient(http));
        Property(editor, "Settings").SetValue(editor, new Dictionary<string, string> { ["xsltText"] = XsltVisualProposalTests.Billing,
            ["parametersJson"] = "{\"unused\":\"retained\"}", ["outputExtension"] = ".custom", ["unknown-setting"] = "keep" });
        Invoke(editor, "OnParametersSet");
        return editor;
    }
    private static readonly JsonSerializerOptions FlowOptions = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private static FlowViewModel FlowView(PipelineDefinition pipeline) => JsonSerializer.Deserialize<FlowViewModel>(JsonSerializer.Serialize(FlowMappings.MapFlow(pipeline), FlowOptions), FlowOptions)!;
    private static HttpClient Client(ProposalHandler handler) => new(handler) { BaseAddress = new("http://localhost/") };
    private static Dictionary<string, string> Settings(object editor) => (Dictionary<string, string>)Property(editor, "Settings").GetValue(editor)!;
    private static XsltVisualProposalResponseViewModel Analysis(object editor) => (XsltVisualProposalResponseViewModel)Field(editor, "_analysis").GetValue(editor)!;
    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);
    private static Task Call(object target, string name) => (Task)Invoke(target, name)!;
    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/designer");
        protected override void NavigateToCore(string uri, bool forceLoad) => Uri = ToAbsoluteUri(uri).ToString();
    }

    private sealed class ProposalActivator : IComponentActivator
    {
        public XsltVisualProposalEditor? Editor { get; private set; }
        public List<XsltVisualProposalEditor> Editors { get; } = [];
        private RenderPipelineEditor? _pipeline;
        private RenderDispatchEditor? _dispatch;
        public RenderDispatchEditor Dispatch => _dispatch!;
        public XsltVisualProposalEditor TargetChoice(string value)
        {
            var choice = ((System.Collections.IEnumerable)Field(_dispatch!, "_choices").GetValue(_dispatch!)!).Cast<object>()
                .Single(item => (string)Property(item, "Value").GetValue(item)! == value);
            return Editors.Single(editor => ReferenceEquals(Settings(editor), Settings(choice)));
        }
        public XsltVisualProposalEditor Target(bool pipeline)
        {
            object owner = pipeline ? _pipeline! : _dispatch!;
            var first = ((System.Collections.IEnumerable)Field(owner, pipeline ? "_stages" : "_choices").GetValue(owner)!).Cast<object>().First();
            return Editors.Single(editor => ReferenceEquals(Settings(editor), Settings(first)));
        }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)Activator.CreateInstance(type)!;
            if (component is XsltVisualProposalEditor editor) { Editor = editor; Editors.Add(editor); }
            if (component is RenderPipelineEditor stages) _pipeline = stages;
            if (component is RenderDispatchEditor choices) _dispatch = choices;
            return component;
        }
    }
#pragma warning disable BL0016 // These test doubles do not invoke JavaScript.
    private sealed class ExportBrowser : Microsoft.JSInterop.IJSRuntime, Microsoft.JSInterop.IJSObjectReference
    {
        public string? Content { get; private set; }
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (identifier == "downloadFile") Content = (string)args![2]!;
            return typeof(T) == typeof(Microsoft.JSInterop.IJSObjectReference) ? ValueTask.FromResult((T)(object)this) : ValueTask.FromResult(default(T)!);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => Result<T>();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Result<T>();
        }

        private static ValueTask<T> Result<T>() => typeof(T) == typeof(Microsoft.JSInterop.IJSObjectReference)
            ? ValueTask.FromResult((T)(object)new NoJsReference())
            : ValueTask.FromResult(default(T)!);

        private sealed class NoJsReference : Microsoft.JSInterop.IJSObjectReference
        {
            public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => Result<T>();
            public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Result<T>();
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
#pragma warning restore BL0016
    private sealed class ProposalHandler : HttpMessageHandler
    {
        private readonly Service.Mapping.XsltStructuralProposal _structural = new(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
        public PipelineDefinition? Saved { get; private set; }
        public TaskCompletionSource<bool>? Pause { get; set; }
        public TaskCompletionSource<bool> Entered { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PreviewRequests { get; private set; }
        public int AnalysisRequests { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath is "/api/config-values/usages" or "/api/config-values/references")
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<string>()) };
            if (request.RequestUri.AbsolutePath.EndsWith("/maps/preview", StringComparison.Ordinal)) PreviewRequests++;
            if (request.RequestUri.AbsolutePath.EndsWith("/visual-proposal", StringComparison.Ordinal)) AnalysisRequests++;
            await request.Content!.LoadIntoBufferAsync(cancellationToken);
            if (Pause is not null) { Entered.TrySetResult(true); await Pause.Task.WaitAsync(cancellationToken); }
            try
            {
                var path = request.RequestUri.AbsolutePath;
                if (path == "/api/flows" || path.StartsWith("/api/flows/", StringComparison.Ordinal))
                {
                    var text = await request.Content.ReadAsStringAsync(cancellationToken);
                    Saved = request.Method == HttpMethod.Post ? FlowMappings.MapPipeline(JsonSerializer.Deserialize<CreateFlowRequest>(text, FlowOptions)!)
                        : FlowMappings.MapPipeline(JsonSerializer.Deserialize<UpdateFlowRequest>(text, FlowOptions)!);
                    return new(HttpStatusCode.OK) { Content = JsonContent.Create(FlowMappings.MapFlow(Saved), options: FlowOptions) };
                }
                object result = path.EndsWith("/visual-proposal", StringComparison.Ordinal)
                    ? Service.Mapping.XsltVisualProposal.Analyze((await request.Content.ReadFromJsonAsync<XsltVisualProposalRequest>(cancellationToken))!, cancellationToken)
                    : path.EndsWith("/structure/analyze", StringComparison.Ordinal)
                        ? _structural.Analyze((await request.Content.ReadFromJsonAsync<XsltStructuralAnalysisRequest>(cancellationToken))!, cancellationToken)
                        : path.EndsWith("/structure/append", StringComparison.Ordinal)
                            ? _structural.Append((await request.Content.ReadFromJsonAsync<XsltStructuralAppendRequest>(cancellationToken))!, cancellationToken)
                            : path.EndsWith("/structure/remove", StringComparison.Ordinal)
                                ? _structural.Remove((await request.Content.ReadFromJsonAsync<XsltStructuralRemoveRequest>(cancellationToken))!, cancellationToken)
                                : path.EndsWith("/structure/connect", StringComparison.Ordinal)
                                    ? _structural.Connect((await request.Content.ReadFromJsonAsync<XsltStructuralConnectRequest>(cancellationToken))!, cancellationToken)
                                    : path.EndsWith("/structure/reorder", StringComparison.Ordinal)
                                        ? _structural.Reorder((await request.Content.ReadFromJsonAsync<XsltStructuralReorderRequest>(cancellationToken))!, cancellationToken)
                                        : path.EndsWith("/structure/repeat", StringComparison.Ordinal)
                                            ? _structural.Repeat((await request.Content.ReadFromJsonAsync<XsltStructuralRepeatRequest>(cancellationToken))!, cancellationToken)
                                        : path == "/api/flow-designer/xml-mapping/schemas"
                                        ? Service.Mapping.XmlSchemaInspector.Analyze((await request.Content.ReadFromJsonAsync<XmlSchemaAnalysisRequest>(cancellationToken))!.Schemas, cancellationToken)
                                        : Service.Mapping.XmlMapWorkspacePreview.Evaluate((await request.Content.ReadFromJsonAsync<XmlMapWorkspaceRequest>(cancellationToken))!, cancellationToken);
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType()) };
            }
            catch (ArgumentException exception)
            {
                return new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = exception.Message }) };
            }
        }
    }
}
