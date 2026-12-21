using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class MappingWorkflowTests : IAsyncLifetime
{
    private const string SourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:input' xmlns:i='urn:input' elementFormDefault='qualified'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
    private const string InvoiceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:invoice' elementFormDefault='qualified'><xs:element name='Invoice'><xs:complexType><xs:sequence><xs:element name='Extra' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
    private const string TargetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/><xs:element name='Extra' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element><xs:element name='First' type='xs:string'/><xs:element name='Second' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
    private WebApplication _app = null!;
    private IPlaywright _playwright = null!;
    private IBrowser _browser = null!;
    private IBrowserContext _context = null!;
    private IPage _page = null!;

    public async ValueTask InitializeAsync()
    {
        _app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken);
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new() { Headless = true });
        _context = await _browser.NewContextAsync(new() { BaseURL = address });
        _page = await _context.NewPageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_context is not null) await _context.DisposeAsync();
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
        if (_app is not null) await BrowserHarnessHost.StopAsync(_app, TestContext.Current.CancellationToken);
    }

    private ILocator Button(string name) => _page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
    private ILocator Region(string name) => _page.GetByRole(AriaRole.Region, new() { Name = name, Exact = true });
    private ILocator Status(string text) => _page.GetByRole(AriaRole.Status).Filter(new() { HasText = text });

    private async Task OpenEditorAsync()
    {
        await _page.GotoAsync("/");
        await Button("Analyze inline XSLT").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await _page.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
    }

    private async Task CompareAndApproveAsync(string sample)
    {
        await _page.GetByLabel("XSLT proposal comparison input").FillAsync(sample);
        await Button("Compare original and proposed output").ClickAsync();
        await Expect(Region("Proposed sample output")).ToBeVisibleAsync();
        await _page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
    }

    private async Task ApplyAsync()
    {
        await Button("Apply proposed XSLT to this map").ClickAsync();
        await Expect(Status("Applied to this editor draft only")).ToBeVisibleAsync();
        await Button("Design").ClickAsync();
    }

    private async Task UndoAsync()
    {
        await Button("Undo last visual XSLT apply").ClickAsync();
        await Expect(Status("Restored the original stylesheet in this draft")).ToBeVisibleAsync();
    }

    private async Task SelectAsync(string label, string option)
        => await _page.GetByLabel(label).SelectOptionAsync(new SelectOptionValue { Label = option });

    private static void Before(string text, string first, string second)
    {
        var a = text.IndexOf(first, StringComparison.Ordinal);
        var b = text.IndexOf(second, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, $"Expected {first} before {second} in: {text}");
    }

    [Fact]
    public async Task ManualConnection_WithoutSchemasReviewsAppliesAndUndoes()
    {
        await _page.GotoAsync("/");
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Button("Select target /Result/Group/Value").ClickAsync();
        var path = _page.Locator("[aria-label^='Source XPath for empty output']");
        await Expect(path).ToHaveCountAsync(1);
        await path.FillAsync("/i:Input/i:Value");
        await Button("Review manual connection").ClickAsync();
        await Expect(Region("Proposed XSLT source")).ToContainTextAsync("/i:Input/i:Value");
        await Expect(_page.GetByText("No schema, cardinality, loop or missing-value behavior is inferred.", new() { Exact = false })).ToBeVisibleAsync();
        await CompareAndApproveAsync("<Input xmlns='urn:input'><Value>first</Value><Value>second</Value></Input>");
        var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal("first", output.Root!.Element("Group")!.Element("Value")!.Value);
        await ApplyAsync();
        await UndoAsync();
        await Button("Analyze inline XSLT").ClickAsync();
        await Button("Select target /Result/Group/Value").ClickAsync();
        await Expect(_page.Locator("[aria-label^='Source XPath for empty output']")).ToHaveValueAsync("");
    }

    [Fact]
    public async Task EmptyMap_CreateUndoAndEditNamespacedRoot()
    {
        await _page.GotoAsync("/?empty=1");
        await Expect(Button("Create empty XSLT map")).ToBeEnabledAsync();
        await Button("Protocol").ClickAsync();
        await _page.GetByLabel("Protocol XML expected output").FillAsync("<invoice:Invoice xmlns:invoice='urn:invoice'><invoice:Example>synthetic</invoice:Example></invoice:Invoice>");
        await Button("Use expected XML root for a new map").ClickAsync();
        await Expect(Status("Selected the expected XML root for the new-map form")).ToBeVisibleAsync();
        await Button("Design").ClickAsync();
        await Expect(_page.GetByLabel("Output root name", new() { Exact = true })).ToHaveValueAsync("Invoice");
        await Expect(_page.GetByLabel("Output root namespace URI (optional)")).ToHaveValueAsync("urn:invoice");
        await Button("Protocol").ClickAsync();
        await _page.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
        await _page.GetByLabel("XSLT target XSD").FillAsync(InvoiceSchema);
        await Button("Inspect target XSD").ClickAsync();
        await Button("Use target root /n1:Invoice for starter map").ClickAsync();
        await Button("Design").ClickAsync();
        await Expect(_page.GetByLabel("Output root name", new() { Exact = true })).ToHaveValueAsync("Invoice");
        await Expect(_page.GetByLabel("Output root namespace URI (optional)")).ToHaveValueAsync("urn:invoice");
        await Button("Create empty XSLT map").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Expect(Status("Created an empty XSLT map in this draft only")).ToBeVisibleAsync();
        await Button("Undo last visual XSLT apply").ClickAsync();
        await Expect(Button("Create empty XSLT map")).ToBeVisibleAsync();
        await Button("Create empty XSLT map").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await _page.GetByText("Structural XSLT edits", new() { Exact = true }).ClickAsync();
        await Button("Find insertion parents").ClickAsync();
        await _page.GetByLabel("Insertion parent").SelectOptionAsync(new SelectOptionValue { Index = 1 });
        await _page.GetByLabel("XSLT new element name").FillAsync("Extra");
        await Button("Propose empty element").ClickAsync();
        await CompareAndApproveAsync("<Input/>");
        var xml = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal(XName.Get("Invoice", "urn:invoice"), xml.Root!.Name);
        Assert.Equal(XName.Get("Extra", "urn:invoice"), Assert.Single(xml.Root.Elements()).Name);
        await ApplyAsync();
        await Button("Analyze inline XSLT").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Button("Protocol").ClickAsync();
        await _page.GetByLabel("XSLT source XSD").FillAsync(SourceSchema);
        await Button("Inspect source XSD").ClickAsync();
        await _page.GetByText("urn:input:Input").ClickAsync();
        await Button("Select source field /n1:Input/n1:Value").ClickAsync();
        await _page.GetByText("urn:invoice:Invoice").ClickAsync();
        await Button("Select target field /n1:Invoice/n1:Extra").ClickAsync();
        await Button("Design").ClickAsync();
        if (!await Button("Find connectable output fields").IsVisibleAsync())
            await _page.GetByText("Structural XSLT edits", new() { Exact = true }).ClickAsync();
        await Button("Find connectable output fields").ClickAsync();
        await _page.GetByLabel("XSLT connection target").SelectOptionAsync(new SelectOptionValue { Index = 1 });
        await Button("Propose field connection").ClickAsync();
        await Expect(Region("Proposed XSLT source")).ToContainTextAsync("/src1:Input/src1:Value");
        await CompareAndApproveAsync("<Input xmlns='urn:input'><Value>created-map-value</Value></Input>");
        var connected = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal("created-map-value", connected.Root!.Element(XName.Get("Extra", "urn:invoice"))!.Value);
        Assert.DoesNotContain("urn:input", connected.ToString(), StringComparison.Ordinal);
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task EmptyMap_ReviewSampleStructureAndConnectNestedField()
    {
        await _page.GotoAsync("/?empty=1");
        await Button("Protocol").ClickAsync();
        await _page.GetByLabel("Protocol XML test input").FillAsync("<Input><Value>runtime</Value></Input>");
        await Button("Discover source fields from Test input").ClickAsync();
        await _page.GetByLabel("Protocol XML expected output").FillAsync("<Invoice><Customer><Name>sample-only-value</Name></Customer><Total>123</Total></Invoice>");
        await Button("Review empty output structure from expected XML").ClickAsync();
        await Expect(Region("Reviewed XSLT starter structure")).ToContainTextAsync("<Customer>");
        await Expect(Region("Reviewed XSLT starter structure")).Not.ToContainTextAsync("sample-only-value");
        await Button("Discard reviewed structure").ClickAsync();
        await Expect(Region("Reviewed XSLT starter structure")).ToHaveCountAsync(0);
        await Button("Review empty output structure from expected XML").ClickAsync();
        await Button("Create XSLT map from reviewed structure").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Button("Select source /Input/Value").ClickAsync();
        await Button("Select target /Invoice/Customer/Name").ClickAsync();
        await Button("Review selected connection").ClickAsync();
        await CompareAndApproveAsync("<Input><Value>runtime</Value></Input>");
        var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal("runtime", output.Root!.Element("Customer")!.Element("Name")!.Value);
        Assert.Equal("", output.Root.Element("Total")!.Value);
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task EmptyMap_RepeatedSampleReviewsSingleShapeThenConfiguresRepeat()
    {
        const string input = "<Input><Item><Value>first</Value></Item><Item><Value>second</Value></Item></Input>";
        await _page.GotoAsync("/?empty=1");
        await Button("Protocol").ClickAsync();
        await _page.GetByLabel("Protocol XML test input").FillAsync(input);
        await Button("Discover source fields from Test input").ClickAsync();
        await _page.GetByLabel("Protocol XML expected output").FillAsync("<Result><Row code='sample-code'><Value>sample1</Value></Row><Row code='other'><Value>sample2</Value></Row></Result>");
        await Button("Review empty output structure from expected XML").ClickAsync();
        var review = Region("Reviewed XSLT starter structure");
        await Expect(review).ToContainTextAsync("No repeat is created");
        await Expect(review).ToContainTextAsync("/Result/Row");
        await Expect(review).Not.ToContainTextAsync("sample1");
        await Button("Create single-output structure (no repeats)").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await _page.GetByLabel("XSLT connection to create").SelectOptionAsync("repeat");
        await Button("Select source /Input/Item").DragToAsync(Button("Select target /Result/Row"));
        await CompareAndApproveAsync(input);
        var blank = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal(2, blank.Root!.Elements("Row").Count());
        Assert.All(blank.Root.Elements("Row"), row => { Assert.Equal("", row.Element("Value")!.Value); Assert.Equal("", row.Attribute("code")!.Value); });
        await ApplyAsync();
        await Button("Select source /Input/Item/Value").DragToAsync(Button("Select target /Result/Row/Value"));
        await CompareAndApproveAsync(input);
        var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal(new[] { "first", "second" }, output.Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
        await ApplyAsync();
    }

    [Fact]
    public async Task EmptyMap_SampleAttributesAreEmptyEditableLiterals()
    {
        await _page.GotoAsync("/?empty=1");
        await Button("Protocol").ClickAsync();
        await _page.GetByLabel("Protocol XML expected output").FillAsync("<Invoice code='sample-secret'><Customer id='sample-id'><Name>sample-name</Name></Customer></Invoice>");
        await Button("Review empty output structure from expected XML").ClickAsync();
        var review = Region("Reviewed XSLT starter structure");
        await Expect(review).ToContainTextAsync("Attributes are empty literals, not source connections");
        await Expect(review).Not.ToContainTextAsync("sample-secret");
        await Button("Create XSLT map from reviewed structure").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Button("Select target /Invoice/@code").ClickAsync();
        await _page.Locator("[aria-label^='Canvas XSLT field']").FillAsync("constant");
        await Button("Build proposed XSLT").ClickAsync();
        await CompareAndApproveAsync("<Input/>");
        var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal("constant", output.Root!.Attribute("code")!.Value);
        Assert.Equal("", output.Root.Element("Customer")!.Attribute("id")!.Value);
        Assert.Equal("", output.Root.Element("Customer")!.Element("Name")!.Value);
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task EmptyMap_AppendsRequiredSchemaFieldsInOrder()
    {
        const string schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='First' type='xs:string'/><xs:element name='Second' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        await _page.GotoAsync("/?empty=1");
        await _page.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
        await _page.GetByLabel("XSLT target XSD").FillAsync(schema);
        await Button("Inspect target XSD").ClickAsync();
        await Expect(Button("Create empty XSLT map")).ToBeEnabledAsync();
        await Button("Create empty XSLT map").ClickAsync();
        foreach (var name in new[] { "First", "Second" })
        {
            await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            await Button("Find insertion parents").ClickAsync();
            await _page.GetByLabel("Insertion parent").SelectOptionAsync(new SelectOptionValue { Index = 1 });
            await _page.GetByLabel("XSLT new element name").FillAsync(name);
            await Button("Propose empty element").ClickAsync();
            await Expect(_page.GetByText("later required elements may still be missing.", new() { Exact = false }).Last).ToBeVisibleAsync();
            await CompareAndApproveAsync("<Input/>");
            var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
            Assert.Equal(name == "First" ? ["First"] : new[] { "First", "Second" }, output.Root!.Elements().Select(element => element.Name.LocalName));
            await ApplyAsync();
            if (name == "First")
            {
                await Button("Analyze inline XSLT").ClickAsync();
                await _page.GetByLabel("XSLT source XSD").FillAsync(SourceSchema);
                await Button("Inspect source XSD").ClickAsync();
                await _page.GetByText("urn:input:Input").ClickAsync();
                await Button("Select source field /n1:Input/n1:Value").ClickAsync();
                await _page.GetByText("Result", new() { Exact = true }).ClickAsync();
                await Button("Select target field /Result/First").ClickAsync();
                await Button("Find connectable output fields").ClickAsync();
                await _page.GetByLabel("XSLT connection target").SelectOptionAsync(new SelectOptionValue { Index = 1 });
                await Button("Propose field connection").ClickAsync();
                await CompareAndApproveAsync("<Input xmlns='urn:input'><Value>partial</Value></Input>");
                await Expect(Region("Proposed sample output")).ToContainTextAsync("partial");
                await ApplyAsync();
                await Button("Analyze inline XSLT").ClickAsync();
            }
        }
    }

    [Fact]
    public async Task NestedSchemaConnection_ReviewApplyAndUndo()
    {
        await OpenEditorAsync();
        await _page.GetByLabel("XSLT source XSD").FillAsync(SourceSchema);
        await Button("Inspect source XSD").ClickAsync();
        await _page.GetByText("urn:input:Input").ClickAsync();
        await Button("Select source field /n1:Input/n1:Value").ClickAsync();
        await _page.GetByLabel("XSLT target XSD").FillAsync(TargetSchema);
        await Button("Inspect target XSD").ClickAsync();
        await _page.GetByText("Result", new() { Exact = true }).ClickAsync();
        await Button("Select target field /Result/Group/Value").ClickAsync();
        await Button("Find connectable output fields").ClickAsync();
        var targetPicker = _page.GetByLabel("XSLT connection target");
        await Expect(targetPicker.Locator("option")).ToHaveCountAsync(2);
        await Expect(targetPicker.Locator("option:checked")).ToHaveTextAsync("Line 1: /Result/Group/Value");
        await Button("Propose field connection").ClickAsync();
        await Expect(Region("Proposed XSLT source")).ToContainTextAsync("/i:Input/i:Value");
        await CompareAndApproveAsync("<i:Input xmlns:i='urn:input'><i:Value>browser-value</i:Value></i:Input>");
        await Expect(Region("Proposed sample output")).ToContainTextAsync("browser-value");
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task RootReorder_ReviewApplyAndUndo()
    {
        await OpenEditorAsync();
        await Button("Find reorderable elements").ClickAsync();
        await SelectAsync("XSLT reorder target", "Line 1: /Result/Second");
        await Button("Move selected output element earlier").ClickAsync();
        Before((await Region("Proposed XSLT source").TextContentAsync())!, "<Second", "<First");
        await CompareAndApproveAsync("<Input/>");
        Before((await Region("Proposed sample output").TextContentAsync())!, "<Second", "<First");
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task RootAppend_ReviewApplyAndUndo()
    {
        await _page.GotoAsync("/");
        await Button("Analyze inline XSLT").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await _page.GetByText("Structural XSLT edits", new() { Exact = true }).ClickAsync();
        await Button("Find insertion parents").ClickAsync();
        await _page.GetByLabel("Insertion parent").SelectOptionAsync(new SelectOptionValue { Index = 1 });
        await _page.GetByLabel("XSLT new element name").FillAsync("Extra");
        await Button("Propose empty element").ClickAsync();
        await Expect(Region("Proposed XSLT source")).ToContainTextAsync("<Extra");
        await CompareAndApproveAsync("<Input/>");
        await Expect(Region("Proposed sample output")).ToContainTextAsync("<Extra");
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task EmptyAttribute_CreateReviewConnectAndUndo()
    {
        await _page.GotoAsync("/?empty=1");
        await Button("Create empty XSLT map").ClickAsync();
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await _page.GetByText("Structural XSLT edits", new() { Exact = true }).ClickAsync();
        await Button("Find insertion parents").ClickAsync();
        await _page.GetByLabel("Insertion parent").SelectOptionAsync(new SelectOptionValue { Index = 1 });
        await _page.GetByLabel("XSLT new output type").SelectOptionAsync("Attribute");
        await _page.GetByLabel("XSLT new attribute name").FillAsync("code");
        await Button("Propose empty attribute").ClickAsync();
        await Expect(Region("Proposed XSLT source")).ToContainTextAsync("code=\"\"");
        await CompareAndApproveAsync("<Input><Code>mapped</Code></Input>");
        Assert.Equal("", (string?)XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!).Root!.Attribute("code"));
        await ApplyAsync();
        await Button("Select target /Result/@code").ClickAsync();
        await _page.Locator("[aria-label^='Source XPath for empty output']").FillAsync("/Input/Code");
        await Button("Review manual connection").ClickAsync();
        await CompareAndApproveAsync("<Input><Code>mapped</Code></Input>");
        Assert.Equal("mapped", (string?)XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!).Root!.Attribute("code"));
        await ApplyAsync();
        await Button("Select target /Result").ClickAsync();
        await Button("Add child output to selected target").ClickAsync();
        var append = Region("Add child output");
        await append.GetByLabel("XSLT new element name").FillAsync("Note");
        await append.GetByRole(AriaRole.Button, new() { Name = "Propose empty element", Exact = true }).ClickAsync();
        await CompareAndApproveAsync("<Input><Code>mapped</Code></Input>");
        var extended = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!).Root!;
        Assert.Equal("mapped", (string?)extended.Attribute("code"));
        Assert.NotNull(extended.Element("Note"));
        await ApplyAsync();
        await UndoAsync();
        await Button("Select target /Result/@code").ClickAsync();
        await Button("Review removing this attribute").ClickAsync();
        await Button("Cancel attribute removal").ClickAsync();
        await Button("Review removing this attribute").ClickAsync();
        await CompareAndApproveAsync("<Input><Code>mapped</Code></Input>");
        Assert.Null(XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!).Root!.Attribute("code"));
        await ApplyAsync();
        await UndoAsync();
    }

    private async Task ProposeNestedAppendAsync()
    {
        await _page.GetByLabel("XSLT target XSD").FillAsync(TargetSchema);
        await Button("Find insertion parents").ClickAsync();
        await SelectAsync("Insertion parent", "Line 1: /Result/Group");
        await _page.GetByLabel("XSLT new element name").FillAsync("Extra");
        await Button("Propose empty element").ClickAsync();
    }

    [Fact]
    public async Task NestedAppend_UsesSchemaAndReviewsExactParent()
    {
        await OpenEditorAsync();
        await ProposeNestedAppendAsync();
        await Expect(_page.GetByText("Proposed append of")).ToContainTextAsync("/Result/Group");
        await Expect(Region("Proposed XSLT source")).ToContainTextAsync("<Extra");
        await CompareAndApproveAsync("<Input/>");
        await Expect(Region("Proposed sample output")).ToContainTextAsync("<Extra");
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task NestedReorder_EnforcesSiblingBoundariesAndUndo()
    {
        await OpenEditorAsync();
        await ProposeNestedAppendAsync();
        await CompareAndApproveAsync("<Input/>");
        await ApplyAsync();
        await _page.GetByLabel("XSLT target XSD").FillAsync("");
        await Button("Find reorderable elements").ClickAsync();
        await SelectAsync("XSLT reorder target", "Line 1: /Result/Group/Value");
        await Expect(Button("Move selected output element earlier")).ToBeDisabledAsync();
        await SelectAsync("XSLT reorder target", "Line 1: /Result/Group/Extra");
        await Expect(Button("Move selected output element later")).ToBeDisabledAsync();
        await Button("Move selected output element earlier").ClickAsync();
        var review = _page.GetByText("Proposed one-position reorder of");
        await Expect(review).ToContainTextAsync("/Result/Group/Extra");
        await Expect(review).ToContainTextAsync("/Result/Group/Value");
        Before((await Region("Proposed XSLT source").TextContentAsync())!, "<Extra", "<Value");
        await CompareAndApproveAsync("<Input/>");
        Before((await Region("Proposed sample output").TextContentAsync())!, "<Extra", "<Value");
        await ApplyAsync();
        await UndoAsync();
    }

    [Theory]
    [InlineData("Line 1: /Result/Second", "<Second", "<First", false)]
    [InlineData("Line 1: /Result/Group/Value", "<Value", "<Group", true)]
    public async Task RemoveElement_ReviewApplyAndUndo(string selection, string removed, string retained, bool nested)
    {
        await OpenEditorAsync();
        await Button("Find removable elements").ClickAsync();
        await SelectAsync("XSLT removal target", selection);
        await Button("Propose element removal").ClickAsync();
        if (nested) await Expect(_page.GetByText("Proposed removal of")).ToContainTextAsync("/Result/Group/Value");
        await Expect(Region("Proposed XSLT source")).Not.ToContainTextAsync(removed);
        await CompareAndApproveAsync("<Input/>");
        await Expect(Region("Proposed sample output")).Not.ToContainTextAsync(removed);
        await Expect(Region("Proposed sample output")).ToContainTextAsync(retained);
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task SchemaConnection_RequiresExplicitChoiceForDuplicateTargetsAndReportsMissingTarget()
    {
        await _page.GotoAsync("/?duplicates=1");
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await _page.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
        await _page.GetByLabel("XSLT source XSD").FillAsync(SourceSchema);
        await Button("Inspect source XSD").ClickAsync();
        await _page.GetByText("urn:input:Input").ClickAsync();
        await Button("Select source field /n1:Input/n1:Value").ClickAsync();
        await _page.GetByLabel("XSLT target XSD").FillAsync(TargetSchema);
        await Button("Inspect target XSD").ClickAsync();
        await _page.GetByText("Result", new() { Exact = true }).ClickAsync();
        await Button("Select target field /Result/Group/Value").ClickAsync();
        await Button("Find connectable output fields").ClickAsync();
        var picker = _page.GetByLabel("XSLT connection target");
        await Expect(picker.Locator("option")).ToHaveCountAsync(3);
        await Expect(picker).ToHaveValueAsync("");
        await Expect(Button("Propose field connection")).ToBeDisabledAsync();
        await Button("Select target field /Result/Group/Extra").ClickAsync();
        await Button("Find connectable output fields").ClickAsync();
        await Expect(_page.GetByText("No empty or single-value-expression output leaf matches the selected target schema path.")).ToBeVisibleAsync();
        await Expect(_page.GetByLabel("XSLT connection target")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task TargetPath_OpensLiteralEditorAndAppliesReviewedChange()
    {
        await _page.GotoAsync("/");
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        Assert.Equal("relative", await _page.Locator(".tree-canvas").EvaluateAsync<string>("element => getComputedStyle(element).position"));
        await Button("Select target /Result/Group").ClickAsync();
        await Expect(_page.GetByRole(AriaRole.Group, new() { Name = "Selected XSLT target values" })).ToContainTextAsync("no directly editable values");
        await Expect(_page.Locator("[aria-label^='Canvas XSLT field']")).ToHaveCountAsync(0);
        var target = Button("Select target /Result/Group/Value");
        await target.FocusAsync();
        await _page.Keyboard.PressAsync("Enter");
        await Expect(target).ToHaveAttributeAsync("aria-pressed", "true");
        var field = _page.Locator("[aria-label^='Canvas XSLT field']");
        await Expect(field).ToHaveCountAsync(1);
        await field.FillAsync("created from target");
        await Button("Build proposed XSLT").ClickAsync();
        await CompareAndApproveAsync("<Input/>");
        await Expect(Region("Proposed sample output")).ToContainTextAsync("created from target");
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task TargetPath_WithMultipleBranchesRequiresExplicitValueSelection()
    {
        await _page.GotoAsync("/?branches=1");
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Button("Select target /Result/Value").ClickAsync();
        var choices = _page.GetByRole(AriaRole.Group, new() { Name = "Selected XSLT target values" });
        await Expect(choices).ToContainTextAsync("2 value(s)");
        await Expect(_page.Locator("[aria-label^='Canvas XSLT field']")).ToHaveCountAsync(0);
        var buttons = choices.GetByRole(AriaRole.Button);
        await Expect(buttons).ToHaveCountAsync(2);
        await Expect(buttons.Nth(0)).ToContainTextAsync("if /Input/A");
        await Expect(buttons.Nth(1)).ToContainTextAsync("if /Input/B");
        await buttons.Nth(1).ClickAsync();
        var field = _page.Locator("[aria-label^='Canvas XSLT field']");
        await Expect(field).ToHaveValueAsync("second");
        await field.FillAsync("changed-second");
        await Button("Build proposed XSLT").ClickAsync();
        await CompareAndApproveAsync("<Input><A/><B/></Input>");
        var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal(new[] { "first", "changed-second" }, output.Root!.Elements("Value").Select(element => element.Value));
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task SourcePath_WithMultipleTargetsRequiresExplicitConnectionSelection()
    {
        await _page.GotoAsync("/?sources=1");
        await Expect(_page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
        await Button("Select source /Input").ClickAsync();
        await Expect(_page.GetByRole(AriaRole.Group, new() { Name = "Selected XSLT source values" })).ToContainTextAsync("no directly connected values");
        await Button("Select source /Input/Value").ClickAsync();
        var choices = _page.GetByRole(AriaRole.Group, new() { Name = "Selected XSLT source values" });
        await Expect(choices).ToContainTextAsync("2 value(s)");
        await Expect(_page.Locator("[aria-label^='Canvas XSLT field']")).ToHaveCountAsync(0);
        var buttons = choices.GetByRole(AriaRole.Button);
        await Expect(buttons).ToHaveCountAsync(2);
        await Expect(buttons.Nth(0)).ToContainTextAsync("/Result/First");
        await Expect(buttons.Nth(1)).ToContainTextAsync("/Result/Second");
        await buttons.Nth(1).ClickAsync();
        var field = _page.Locator("[aria-label^='Canvas XSLT field']");
        await Expect(field).ToHaveValueAsync("/Input/Value");
        await field.FillAsync("/Input/Other");
        await Button("Build proposed XSLT").ClickAsync();
        await CompareAndApproveAsync("<Input><Value>original</Value><Other>changed</Other></Input>");
        var output = XDocument.Parse((await Region("Proposed sample output").TextContentAsync())!);
        Assert.Equal("original", output.Root!.Element("First")!.Value);
        Assert.Equal("changed", output.Root.Element("Second")!.Value);
        await ApplyAsync();
        await UndoAsync();
    }

    [Fact]
    public async Task NarrowCanvas_RemainsReadableKeyboardAccessibleAndPannable()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Mulse.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        var css = await File.ReadAllTextAsync(Path.Combine(root.FullName, "Mulse.Ui", "Components", "Pages", "Designer.razor.css"), TestContext.Current.CancellationToken);
        var script = (await File.ReadAllTextAsync(Path.Combine(root.FullName, "Mulse.Ui", "wwwroot", "js", "flow-canvas.js"), TestContext.Current.CancellationToken))
            .Replace("export function ", "function ", StringComparison.Ordinal);
        await _page.SetViewportSizeAsync(390, 844);
        await _page.SetContentAsync($$"""
            <style>:root{--accent:#005fcc;--surface-panel:#fff;--surface-page:#fff;--text-primary:#111;--border-subtle:#888;--radius-sm:3px}body{margin:0}{{css}}</style>
            <div class="designer-shell"><div class="designer-surface"><div class="flow-workspace">
            <div class="canvas-surface"><div class="zoom-controls"><button>Fit</button></div>
            <svg class="flow-canvas" width="100%" height="100%" viewBox="0 0 2200 650">
            <foreignObject class="route-branch-label" x="1000" y="200" width="250" height="88">
            <button type="button" class="route-branch-button" aria-label="Edit conditions for Billing"><strong>Route 1: Billing</strong><span>Metadata TransportType Equals FILE</span></button>
            </foreignObject></svg></div></div></div></div>
            """);
        await _page.AddScriptTagAsync(new() { Content = script + "\nwindow.initFixture = initialize; window.zoomFixture = zoomBy;" });
        await _page.EvaluateAsync("""
            () => {
                window.calls = [];
                window.initFixture(document.querySelector('svg'), { invokeMethodAsync: (...args) => window.calls.push(args) });
                document.querySelector('.route-branch-button').addEventListener('click', () => window.calls.push(['branch']));
            }
            """);
        var branch = Button("Edit conditions for Billing");
        var metrics = await branch.EvaluateAsync<JsonElement>("el => { const r = el.getBoundingClientRect(), s = el.closest('.canvas-surface'); return { scale: r.width / 250, font: parseFloat(getComputedStyle(el).fontSize), scrollWidth: s.scrollWidth, width: s.clientWidth }; }");
        Assert.True(metrics.GetProperty("scrollWidth").GetDouble() > metrics.GetProperty("width").GetDouble() * 4, metrics.ToString());
        Assert.True(metrics.GetProperty("scale").GetDouble() * metrics.GetProperty("font").GetDouble() >= 9, metrics.ToString());
        await Button("Fit").FocusAsync();
        await _page.Keyboard.PressAsync("Tab");
        Assert.True(await branch.EvaluateAsync<bool>("el => document.activeElement === el && getComputedStyle(el).outlineStyle !== 'none'"));
        var controls = (await _page.Locator(".zoom-controls").BoundingBoxAsync())!;
        var surface = _page.Locator(".canvas-surface");
        var viewport = (await surface.BoundingBoxAsync())!;
        Assert.True(controls.X >= viewport.X && controls.X + controls.Width <= viewport.X + viewport.Width);
        await _page.Keyboard.PressAsync("Enter");
        await _page.Keyboard.PressAsync("Space");
        await branch.ClickAsync();
        Assert.Equal(3, await _page.EvaluateAsync<int>("() => window.calls.filter(call => call[0] === 'branch').length"));
        var svg = _page.Locator("svg");
        await surface.EvaluateAsync("el => { el.scrollLeft = 0; }");
        var before = await svg.EvaluateAsync<JsonElement>("el => ({ x: el.viewBox.baseVal.x, scale: el.getScreenCTM().a })");
        var box = (await surface.BoundingBoxAsync())!;
        await _page.Mouse.MoveAsync(box.X + 120, box.Y + 120);
        await _page.Mouse.DownAsync();
        await _page.Mouse.MoveAsync(box.X + 170, box.Y + 120, new() { Steps = 3 });
        await _page.Mouse.UpAsync();
        var after = await svg.EvaluateAsync<double>("el => el.viewBox.baseVal.x");
        Assert.True(Math.Abs(after - (before.GetProperty("x").GetDouble() - 50 / before.GetProperty("scale").GetDouble())) < 0.1);
        const string center = "el => { const r = el.closest('.canvas-surface').getBoundingClientRect(); return new DOMPoint((r.left + r.right) / 2, (r.top + r.bottom) / 2).matrixTransform(el.getScreenCTM().inverse()).x; }";
        var widthBefore = await svg.EvaluateAsync<double>("el => el.viewBox.baseVal.width");
        var focusBefore = await svg.EvaluateAsync<double>(center);
        await _page.EvaluateAsync("() => window.zoomFixture(document.querySelector('svg'), 1.25, { invokeMethodAsync() {} })");
        Assert.True(await svg.EvaluateAsync<double>("el => el.viewBox.baseVal.width") < widthBefore);
        Assert.True(Math.Abs(await svg.EvaluateAsync<double>(center) - focusBefore) < 0.25);
        await _page.SetViewportSizeAsync(1280, 844);
        Assert.Equal("0px", await svg.EvaluateAsync<string>("el => getComputedStyle(el).minWidth"));
    }
}
