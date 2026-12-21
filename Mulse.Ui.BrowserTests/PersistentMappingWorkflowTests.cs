using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.CompatibilityPack;
using Mulse.CompatibilityPack.Mapping;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Mapping;
using Mulse.Modules.Orchestration;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Mulse.Ui.Models;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class PersistentMappingWorkflowTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Designer_SampleStarterPersistsNestedConnectionAcrossRestart(bool repeat)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-starter-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var settings = new Dictionary<string, string> { ["custom"] = "retain" };
            var flow = new PipelineDefinition
            {
                Id = "browser-sample-starter", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "xslt-render", Settings = settings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-sample-starter");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                var input = repeat ? "<Input><Item><Value>runtime</Value></Item><Item><Value>second</Value></Item></Input>" : "<Input><Value>runtime</Value></Input>";
                await editor.GetByLabel("Protocol XML test input").FillAsync(input);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input", Exact = true }).ClickAsync();
                await editor.GetByLabel("Protocol XML expected output").FillAsync(repeat ? "<Invoice><Customer code='sample-attribute'><Name>sample-only</Name></Customer><Customer code='other'><Name>other</Name></Customer><Total/></Invoice>" : "<Invoice><Customer><Name>sample-only</Name></Customer><Total/></Invoice>");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review empty output structure from expected XML", Exact = true }).ClickAsync();
                if (repeat) await Expect(editor.GetByText("No repeat is created", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = repeat ? "Create single-output structure (no repeats)" : "Create XSLT map from reviewed structure", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                if (repeat)
                {
                    await editor.GetByLabel("XSLT connection to create").SelectOptionAsync("repeat");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /Input/Item", Exact = true })
                        .DragToAsync(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Invoice/Customer", Exact = true }));
                    await editor.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                    await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                }
                await editor.GetByRole(AriaRole.Button, new() { Name = repeat ? "Select source /Input/Item/Value" : "Select source /Input/Value", Exact = true })
                    .DragToAsync(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Invoice/Customer/Name", Exact = true }));
                await editor.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("runtime");
                await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                if (repeat)
                {
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /Input/Item/Value", Exact = true })
                        .DragToAsync(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Invoice/Customer/@code", Exact = true }));
                    await editor.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("code=\"runtime\"");
                    await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                }
                Assert.False(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings.ContainsKey("xsltText"));
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-sample-starter'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("retain", saved["custom"]);
            Assert.DoesNotContain("sample-only", saved["xsltText"], StringComparison.Ordinal);
            var productionInput = repeat ? "<Input><Item><Value>production</Value></Item><Item><Value>another</Value></Item></Input>" : "<Input><Value>production</Value></Input>";
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(productionInput), "application/xml", new Dictionary<string, string>())]);
            var rendered = await new XsltRenderModule().RenderAsync(new("test", "starter", DateTimeOffset.UtcNow), batch, new() { Module = "xslt-render", Settings = saved }, token);
            var result = XDocument.Parse(Assert.Single(rendered.Payloads).GetText());
            Assert.Equal(repeat ? new[] { "production", "another" } : new[] { "production" }, result.Root!.Elements("Customer").Select(customer => customer.Element("Name")!.Value));
            if (repeat) Assert.Equal(new[] { "production", "another" }, result.Root.Elements("Customer").Select(customer => customer.Attribute("code")!.Value));
            Assert.Equal("", result.Root.Element("Total")!.Value);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-sample-starter");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            if (repeat)
            {
                await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Invoice/Customer/@code", Exact = true }).ClickAsync();
                await Expect(reopenedPage.Locator("[aria-label^='Canvas XSLT field']")).ToHaveValueAsync("Value");
            }
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Invoice/Customer/Name", Exact = true }).ClickAsync();
            await Expect(reopenedPage.Locator("[aria-label^='Canvas XSLT field']")).ToHaveValueAsync(repeat ? "Value" : "/Input/Value");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false, false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, false, false)]
    [InlineData(false, true, true, false, false, false, false)]
    [InlineData(false, true, false, true, false, false, false)]
    [InlineData(false, true, false, true, true, false, false)]
    [InlineData(true, true, false, false, false, true, false)]
    [InlineData(false, true, true, false, false, true, false)]
    [InlineData(false, true, false, true, true, true, false)]
    [InlineData(true, true, false, false, false, true, true)]
    [InlineData(false, true, true, false, false, true, true)]
    [InlineData(false, true, false, true, true, true, true)]
    [InlineData(true, true, false, false, false, true, true, true)]
    [InlineData(false, true, true, false, false, true, true, true)]
    [InlineData(false, true, false, true, true, true, true, true)]
    [InlineData(true, true, false, false, false, true, true, true, true)]
    [InlineData(false, true, true, false, false, true, true, true, true)]
    [InlineData(false, true, false, true, true, true, true, true, true)]
    [InlineData(true, true, false, false, false, true, true, true, true, true)]
    [InlineData(false, true, true, false, false, true, true, true, true, true)]
    [InlineData(false, true, false, true, true, true, true, true, true, true)]
    [InlineData(true, true, false, false, false, true, true, true, true, false, true)]
    [InlineData(false, true, true, false, false, true, true, true, true, false, true)]
    [InlineData(false, true, false, true, true, true, true, true, true, false, true)]
    [InlineData(true, true, false, false, false, true, true, true, true, false, false, true)]
    [InlineData(false, true, true, false, false, true, true, true, true, false, false, true)]
    [InlineData(false, true, false, true, true, true, true, true, true, false, false, true)]
    [InlineData(true, true, false, false, false, true, true, true, true, false, false, true, true)]
    [InlineData(false, true, true, false, false, true, true, true, true, false, false, true, true)]
    [InlineData(false, true, false, true, true, true, true, true, true, false, false, true, true)]
    public async Task Designer_ReviewedConnectionPersistsAcrossHostRestart(bool native, bool pipeline, bool dispatch, bool odx, bool odxSend, bool drag, bool schemaDrag, bool sampleDrag = false, bool repeat = false, bool conditional = false, bool repeatScalar = false, bool attribute = false, bool removeAttribute = false)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-persistence-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result>"
                + (repeat ? "<xsl:for-each select='/Input/Item'>" : "")
                + (conditional ? "<xsl:choose><xsl:when test=\"@active = 'yes'\">" : "")
                + (repeat ? (attribute ? "<Row code=''>" : "<Row>") : "")
                + (drag && !schemaDrag ? "<Existing><xsl:value-of select='/Input/Value'/></Existing>" : "") + (repeatScalar ? "" : "<Value/>")
                + (repeat ? "</Row>" : "")
                + (conditional ? "</xsl:when><xsl:otherwise><Skipped/></xsl:otherwise></xsl:choose>" : "")
                + (repeat ? "</xsl:for-each>" : "") + "</Result></xsl:template></xsl:stylesheet>";
            var targetPath = attribute ? "/Result/Row/@code" : repeatScalar ? "/Result/Row" : repeat ? "/Result/Row/Value" : "/Result/Value";
            var sourcePath = repeatScalar ? "/Input/Item" : repeat ? "/Input/Item/Value" : "/Input/Value";
            var xpath = repeatScalar ? "." : repeat ? "Value" : "/Input/Value";
            var input = repeatScalar ? "<Input><Item>persisted</Item><Item>second</Item></Input>" : repeat ? "<Input><Item active='yes'><Value>persisted</Value></Item><Item active='no'><Value>second</Value></Item></Input>" : "<Input><Value>persisted</Value></Input>";
            var map = new Dictionary<string, string> { ["xsltText"] = original, ["custom"] = "retain" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "json-render", settings = new Dictionary<string, string> { ["stage-sibling"] = "keep" } } });
            var pipelineSettings = new Dictionary<string, string> { ["stagesJson"] = stages, ["pipeline-setting"] = "preserve" };
            var choiceName = odx ? "Demo.BillingMap" : "North";
            var choices = JsonSerializer.Serialize(new[] { new { value = choiceName, module = "render-pipeline", settings = pipelineSettings }, new { value = "South", module = "json-render", settings = new Dictionary<string, string> { ["choice-sibling"] = "keep" } } });
            var dispatchSettings = new Dictionary<string, string> { ["metadataKey"] = "route", ["batchMode"] = "PerSelection", ["casesJson"] = choices, ["dispatch-setting"] = "preserve" };
            var odxSource = OdxSource();
            using var sourceDocument = JsonDocument.Parse(odxSource);
            var sendId = sourceDocument.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
            var sends = odxSend ? JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "logging-deliver", settings = new Dictionary<string, string> { ["destination-setting"] = "keep" }, pipeline = JsonSerializer.Deserialize<JsonElement>(stages) } }) : "[]";
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes = [new() { Id = "selected-map", Kind = "Render", Module = pipeline ? "render-pipeline" : "xslt-render", InputMessages = ["second", "first"], MessageName = "result", Settings = pipeline ? pipelineSettings : map }, new() { Id = "sibling", Kind = "Render", Module = "json-render", Settings = new() { ["opaque"] = "keep" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-persistent-map", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = native ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "preserve" } }]
                    : odx ? [new() { Module = "odx-program-augment", Settings = new() { ["programJson"] = odxSource, ["casesJson"] = choices, ["sendsJson"] = sends, ["owner-setting"] = "preserve" } }] : [],
                Deliveries = [new() { Render = new() { Module = native || odx ? "json-render" : dispatch ? "render-dispatch" : "xslt-render", Settings = native || odx ? [] : dispatch ? dispatchSettings : map }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, TestContext.Current.CancellationToken);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-persistent-map");
                await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (dispatch || odx && !odxSend) await page.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetPath, Exact = true }).ClickAsync();
                await page.Locator("[aria-label^='Source XPath for empty output']").FillAsync(xpath);
                await page.GetByRole(AriaRole.Button, new() { Name = "Review manual connection", Exact = true }).ClickAsync();
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("persisted");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch, odx, odxSend)["xsltText"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                var graphical = page.GetByLabel("Graphical mapping view");
                await Expect(graphical.GetByText("Applied to this editor draft only", new() { Exact = false })).ToBeVisibleAsync();
                await graphical.GetByRole(AriaRole.Button, new() { Name = "Undo last visual XSLT apply", Exact = true }).ClickAsync();
                await Expect(graphical.GetByText("Restored the original stylesheet in this draft", new() { Exact = false })).ToBeVisibleAsync();
                if (schemaDrag)
                {
                    const string schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
                    var ownerView = odxSend ? page.GetByRole(AriaRole.Group, new() { Name = "ODX send-adapter map stages" }) : page.Locator("body");
                    var stageView = pipeline ? ownerView.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }) : ownerView;
                    var editor = stageView.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await editor.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
                    await editor.GetByLabel(sampleDrag ? "XSLT source sample for tree hints" : "XSLT source XSD").FillAsync(sampleDrag ? input : schema);
                    await editor.GetByRole(AriaRole.Button, new() { Name = sampleDrag ? "Inspect source XML sample" : "Inspect source XSD", Exact = true }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                }
                if (drag)
                    await page.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourcePath, Exact = true })
                        .DragToAsync(page.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetPath, Exact = true }));
                else
                {
                    await page.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
                    await page.Locator("[aria-label^='Source XPath for empty output']").FillAsync("/Input/Value");
                    await page.GetByRole(AriaRole.Button, new() { Name = "Review manual connection", Exact = true }).ClickAsync();
                }
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("persisted");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch, odx, odxSend)["xsltText"]);
                if (removeAttribute)
                {
                    await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                    await page.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetPath, Exact = true }).ClickAsync();
                    await page.GetByRole(AriaRole.Button, new() { Name = "Review removing this attribute", Exact = true }).ClickAsync();
                    await page.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                    await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                    var proposed = XDocument.Parse((await page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" }).TextContentAsync())!);
                    var proposedRows = proposed.Root!.Elements("Row").ToArray();
                    Assert.Equal(2, proposedRows.Length);
                    Assert.All(proposedRows, row => Assert.Null(row.Attribute("code")));
                    await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                }
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-persistent-map'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var reopened = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var settings = MapSettings(reopened, native, pipeline, dispatch, odx, odxSend);
            if (odx)
            {
                var odxOwner = reopened.Augments[0].Settings;
                Assert.Equal(odxSource, odxOwner["programJson"]);
                Assert.Equal("preserve", odxOwner["owner-setting"]);
                if (odxSend)
                {
                    Assert.Equal(choices, odxOwner["casesJson"]);
                    var binding = Assert.Single(OdxSendBindings.Read(odxOwner["sendsJson"]));
                    Assert.Equal(sendId, binding.NodeId);
                    Assert.Equal("logging-deliver", binding.Module);
                    Assert.Equal("keep", binding.Settings["destination-setting"]);
                    Assert.Equal(new[] { "xslt-render", "json-render" }, binding.Pipeline.Select(stage => stage.Module));
                    Assert.Equal("keep", binding.Pipeline[1].Settings["stage-sibling"]);
                }
                else Assert.Equal("[]", odxOwner["sendsJson"]);
                var reopenedChoices = RenderDispatchDefinition.Read(odxOwner["casesJson"]);
                Assert.Equal(new[] { choiceName, "South" }, reopenedChoices.Select(choice => choice.Value));
                Assert.Equal("keep", reopenedChoices[1].Settings["choice-sibling"]);
                Assert.Equal("preserve", reopenedChoices[0].Settings["pipeline-setting"]);
                var reopenedStages = RenderPipelineDefinition.Read(reopenedChoices[0].Settings["stagesJson"]);
                Assert.Equal(new[] { "xslt-render", "json-render" }, reopenedStages.Select(stage => stage.Module));
                Assert.Equal("keep", reopenedStages[1].Settings["stage-sibling"]);
            }
            if (dispatch)
            {
                var dispatchOwner = reopened.Deliveries[0].Render.Settings;
                Assert.Equal("route", dispatchOwner["metadataKey"]);
                Assert.Equal("PerSelection", dispatchOwner["batchMode"]);
                Assert.Equal("preserve", dispatchOwner["dispatch-setting"]);
                var reopenedChoices = RenderDispatchDefinition.Read(dispatchOwner["casesJson"]);
                Assert.Equal(new[] { "North", "South" }, reopenedChoices.Select(choice => choice.Value));
                Assert.Equal("keep", reopenedChoices[1].Settings["choice-sibling"]);
                Assert.Equal("preserve", reopenedChoices[0].Settings["pipeline-setting"]);
                var reopenedStages = RenderPipelineDefinition.Read(reopenedChoices[0].Settings["stagesJson"]);
                Assert.Equal(new[] { "xslt-render", "json-render" }, reopenedStages.Select(stage => stage.Module));
                Assert.Equal("keep", reopenedStages[1].Settings["stage-sibling"]);
            }
            if (native)
            {
                Assert.Equal("preserve", reopened.Augments[0].Settings["owner-setting"]);
                var definition = JsonSerializer.Deserialize<NativeFlowEditorModel>(reopened.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                Assert.Equal(new[] { "second", "first" }, definition.Nodes[0].InputMessages);
                Assert.Equal("result", definition.Nodes[0].MessageName);
                Assert.Equal("keep", definition.Nodes[1].Settings["opaque"]);
                if (pipeline)
                {
                    Assert.Equal("preserve", definition.Nodes[0].Settings["pipeline-setting"]);
                    var reopenedStages = RenderPipelineDefinition.Read(definition.Nodes[0].Settings["stagesJson"]);
                    Assert.Equal(new[] { "xslt-render", "json-render" }, reopenedStages.Select(stage => stage.Module));
                    Assert.Equal("keep", reopenedStages[1].Settings["stage-sibling"]);
                }
            }
            Assert.Equal("retain", settings["custom"]);
            if (removeAttribute) Assert.DoesNotContain("xsl:attribute", settings["xsltText"], StringComparison.Ordinal);
            else Assert.Contains(xpath, settings["xsltText"]);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string>())]);
            var result = await new XsltRenderModule().RenderAsync(new("test", "persistent-browser", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = settings }, TestContext.Current.CancellationToken);
            var resultRoot = XDocument.Parse(Assert.Single(result.Payloads).GetText()).Root!;
            if (conditional)
            {
                Assert.Equal(new[] { "Row", "Skipped" }, resultRoot.Elements().Select(element => element.Name.LocalName));
                Assert.Equal("persisted", resultRoot.Element("Row")!.Element("Value")!.Value);
            }
            else if (removeAttribute)
            {
                var rows = resultRoot.Elements("Row").ToArray();
                Assert.Equal(2, rows.Length);
                Assert.All(rows, row => Assert.Null(row.Attribute("code")));
            }
            else if (attribute) Assert.Equal(new[] { "persisted", "second" }, resultRoot.Elements("Row").Select(row => (string?)row.Attribute("code")));
            else if (repeatScalar) Assert.Equal(new[] { "persisted", "second" }, resultRoot.Elements("Row").Select(row => row.Value));
            else if (repeat) Assert.Equal(new[] { "persisted", "second" }, resultRoot.Elements("Row").Select(row => row.Element("Value")!.Value));
            else Assert.Equal("persisted", resultRoot.Element("Value")!.Value);
            await using var reopenedContext = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopenedContext.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-persistent-map");
            await Expect(reopenedPage.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch || odx && !odxSend) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            if (removeAttribute)
                await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetPath, Exact = true })).ToHaveCountAsync(0);
            else
            {
                await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetPath, Exact = true }).ClickAsync();
                await Expect(reopenedPage.Locator("[aria-label^='Canvas XSLT field']")).ToHaveValueAsync(xpath);
            }
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Designer_XsltLiteralAndTransformPersistAcrossRestart(bool dispatch, bool narrow)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xslt-values-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            const string original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Value><xsl:value-of select='/Input/Value'/></Value></Result></xsl:template></xsl:stylesheet>";
            var map = new Dictionary<string, string> { ["xsltText"] = original, ["custom"] = "retain" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "json-render", settings = new Dictionary<string, string> { ["sibling"] = "keep" } } });
            var choices = JsonSerializer.Serialize(new[] { new { value = "North", module = "render-pipeline", settings = new Dictionary<string, string> { ["stagesJson"] = stages } } });
            var flow = new PipelineDefinition
            {
                Id = "browser-xslt-values", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = dispatch ? "render-dispatch" : "xslt-render", Settings = dispatch ? new() { ["casesJson"] = choices, ["metadataKey"] = "route", ["batchMode"] = "PerSelection" } : map }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                if (narrow) await page.SetViewportSizeAsync(390, 900);
                await page.GotoAsync("/designer/browser-xslt-values");
                await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (dispatch) await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice North", Exact = true }).ClickAsync();
                var editor = (dispatch ? page.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }) : page.Locator("body"))
                    .GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                ILocator Button(string name) => editor.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
                await Expect(editor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                await Button("Select target /Result/Value").ClickAsync();
                await editor.Locator("[aria-label^='String transform for XSLT field']").SelectOptionAsync("upper-ascii");
                await Button("Review string transform").ClickAsync();
                async Task ReviewAsync(string expected)
                {
                    await editor.GetByLabel("XSLT proposal comparison input").FillAsync("<Input><Value>aBc é</Value></Input>");
                    await Button("Compare original and proposed output").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync(expected);
                    await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await Button("Apply proposed XSLT to this map").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Status).Filter(new() { HasText = "Applied to this editor draft only" })).ToBeVisibleAsync();
                    await Button("Design").Last.ClickAsync();
                    await Expect(editor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                }
                await ReviewAsync("ABC é");
                await Button("Select target /Result").ClickAsync();
                await Button("Add child output to selected target").ClickAsync();
                await editor.GetByLabel("XSLT new element name").FillAsync("Note");
                await editor.GetByLabel("XSLT new element literal text").FillAsync("Fixed & ready");
                var drafts = page.Locator("details.mapping-drafts");
                Assert.False(await drafts.EvaluateAsync<bool>("element => element.open"));
                await drafts.Locator("summary").ClickAsync();
                await Expect(drafts.GetByLabel("Unapplied New XSLT output literal text")).ToHaveValueAsync("Fixed & ready");
                await drafts.Locator("summary").ClickAsync();
                await Button("Propose element with literal text").ClickAsync();
                await ReviewAsync("Fixed &amp; ready");
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), false, dispatch, dispatch, false, false)["xsltText"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xslt-values'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var saved = MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), false, dispatch, dispatch, false, false);
            Assert.Equal("retain", saved["custom"]);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Value>aBc é</Value></Input>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "values", DateTimeOffset.UtcNow), batch, new() { Module = "xslt-render", Settings = saved }, token);
            var root = XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!;
            Assert.Equal("ABC é", root.Element("Value")!.Value);
            Assert.Equal("Fixed & ready", root.Element("Note")!.Value);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xslt-values");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice North", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
            await Expect(reopenedPage.Locator("[aria-label^='String transform for XSLT field']")).ToHaveValueAsync("upper-ascii");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false, "standalone", false, false)]
    [InlineData(true, "standalone", false, false)]
    [InlineData(false, "native-pipeline", false, false)]
    [InlineData(false, "dispatch-pipeline", false, false)]
    [InlineData(false, "standalone", true, false)]
    [InlineData(true, "standalone", true, false)]
    [InlineData(false, "native-pipeline", true, false)]
    [InlineData(false, "dispatch-pipeline", true, false)]
    [InlineData(true, "standalone", false, true)]
    [InlineData(true, "standalone", true, true)]
    [InlineData(true, "native-pipeline", true, true)]
    [InlineData(true, "dispatch-pipeline", true, true)]
    public async Task Designer_XsltRepeatDragAndKeyboardPersistAcrossRestart(bool namespaced, string owner, bool nestedInput, bool newNamespace)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xslt-repeat-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        var original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'" + (newNamespace ? "" : " xmlns:i='urn:input' exclude-result-prefixes='i'") + "><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Before/><Row><Group><Value/></Group></Row><After/></Result></xsl:template></xsl:stylesheet>";
        var sample = nestedInput ? (namespaced ? "<Input xmlns='urn:input'><Group><Item><Value>first</Value></Item><Item><Value>second</Value></Item></Group><Group><Item><Value>third</Value></Item></Group></Input>"
                : "<Input><Group><Item><Value>first</Value></Item><Item><Value>second</Value></Item></Group><Group><Item><Value>third</Value></Item></Group></Input>")
            : namespaced ? "<Input xmlns='urn:input'><Item><Value>first</Value></Item><Item><Value>second</Value></Item></Input>"
            : "<Input><Item><Value>first</Value></Item><Item><Value>second</Value></Item></Input>";
        var itemPath = namespaced ? (nestedInput ? "/{urn:input}Input/{urn:input}Group" : "/{urn:input}Input/{urn:input}Item")
            : nestedInput ? "/Input/Group" : "/Input/Item";
        var nestedItemPath = itemPath + (namespaced ? "/{urn:input}Item" : "/Item");
        var valuePath = (nestedInput ? nestedItemPath : itemPath) + (namespaced ? "/{urn:input}Value" : "/Value");
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var native = owner == "native-pipeline";
            var dispatch = owner == "dispatch-pipeline";
            var pipeline = native || dispatch;
            var map = new Dictionary<string, string> { ["xsltText"] = original, ["custom"] = "preserve" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "json-render", settings = new Dictionary<string, string> { ["sibling"] = "keep" } } });
            var pipelineSettings = new Dictionary<string, string> { ["stagesJson"] = stages, ["pipeline-setting"] = "keep" };
            var choices = JsonSerializer.Serialize(new[] { new { value = "North", module = "render-pipeline", settings = pipelineSettings }, new { value = "South", module = "json-render", settings = new Dictionary<string, string> { ["choice-sibling"] = "keep" } } });
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes = [new() { Id = "selected-map", Kind = "Render", Module = "render-pipeline", InputMessages = ["input"], MessageName = "result", Settings = pipelineSettings }, new() { Id = "sibling", Kind = "Render", Module = "json-render", Settings = new() { ["opaque"] = "keep" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-xslt-repeat", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = native ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "keep" } }] : [],
                Deliveries = [new() { Render = new() { Module = native ? "json-render" : dispatch ? "render-dispatch" : "xslt-render", Settings = native ? [] : dispatch ? new() { ["casesJson"] = choices, ["metadataKey"] = "route", ["batchMode"] = "PerSelection" } : map }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xslt-repeat");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (dispatch) await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice North", Exact = true }).ClickAsync();
                var stageView = pipeline ? page.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }) : page.Locator("body");
                var editor = stageView.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                await Expect(editor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await editor.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
                await editor.GetByLabel("XSLT source sample for tree hints").FillAsync(sample);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Inspect source XML sample", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Synthetic sample paths are available", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                var canvas = page.GetByLabel("Graphical mapping view");
                await canvas.GetByLabel("XSLT connection to create").SelectOptionAsync("repeat");
                if (nestedInput) await Expect(canvas.GetByRole(AriaRole.Button, new() { Name = "Select source " + nestedItemPath, Exact = true })).ToBeVisibleAsync();
                await canvas.GetByRole(AriaRole.Button, new() { Name = "Select source " + itemPath, Exact = true })
                    .DragToAsync(canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Row", Exact = true }));
                await Expect(page.GetByText("Proposed repeating", new() { Exact = false })).ToBeVisibleAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch, false, false)["xsltText"]);
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(sample);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                await canvas.GetByRole(AriaRole.Button, new() { Name = "Undo last visual XSLT apply", Exact = true }).ClickAsync();
                await Expect(canvas.GetByText("Restored the original stylesheet in this draft", new() { Exact = false })).ToBeVisibleAsync();
                await canvas.GetByLabel("XSLT connection to create").SelectOptionAsync("repeat");
                var source = canvas.GetByRole(AriaRole.Button, new() { Name = "Select source " + itemPath, Exact = true });
                var target = canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Row", Exact = true });
                await source.FocusAsync(); await page.Keyboard.PressAsync("Enter");
                await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                await target.FocusAsync(); await page.Keyboard.PressAsync("Enter");
                await Expect(target).ToHaveAttributeAsync("aria-pressed", "true");
                await canvas.GetByRole(AriaRole.Button, new() { Name = "Review selected repeat", Exact = true }).ClickAsync();
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(sample);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                await Expect(canvas.GetByText("Applied to this editor draft only", new() { Exact = false })).ToBeVisibleAsync();
                if (nestedInput)
                {
                    await canvas.GetByLabel("XSLT connection to create").SelectOptionAsync("repeat");
                    await canvas.GetByRole(AriaRole.Button, new() { Name = "Select source " + nestedItemPath, Exact = true })
                        .DragToAsync(canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Row/Group", Exact = true }));
                    await Expect(page.GetByText("Proposed repeating", new() { Exact = false })).ToBeVisibleAsync();
                    await page.GetByLabel("XSLT proposal comparison input").FillAsync(sample);
                    await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                    await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                    await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                    await Expect(canvas.GetByText("Applied to this editor draft only", new() { Exact = false })).ToBeVisibleAsync();
                }
                await canvas.GetByRole(AriaRole.Button, new() { Name = "Select source " + valuePath, Exact = true })
                    .DragToAsync(canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Row/Group/Value", Exact = true }));
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(sample);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("second");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                if (nestedInput)
                {
                    await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                    await canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Row/Group", Exact = true }).ClickAsync();
                    await canvas.GetByRole(AriaRole.Button, new() { Name = "Add child output to selected target", Exact = true }).ClickAsync();
                    await Expect(editor.GetByLabel("XSLT new element name")).ToBeVisibleAsync();
                    await editor.GetByLabel("XSLT new element name").FillAsync("Extra");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Propose empty element", Exact = true }).ClickAsync();
                    await page.GetByLabel("XSLT proposal comparison input").FillAsync(sample);
                    await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                    await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                }
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xslt-repeat'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var reopenedFlow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var settings = MapSettings(reopenedFlow, native, pipeline, dispatch, false, false);
            Assert.Equal("preserve", settings["custom"]);
            if (native)
            {
                Assert.Equal("keep", reopenedFlow.Augments[0].Settings["owner-setting"]);
                var reopenedNative = JsonSerializer.Deserialize<NativeFlowEditorModel>(reopenedFlow.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                Assert.Equal("keep", reopenedNative.Nodes[1].Settings["opaque"]);
                Assert.Equal("keep", RenderPipelineDefinition.Read(reopenedNative.Nodes[0].Settings["stagesJson"])[1].Settings["sibling"]);
            }
            if (dispatch)
            {
                var reopenedChoices = RenderDispatchDefinition.Read(reopenedFlow.Deliveries[0].Render.Settings["casesJson"]);
                Assert.Equal("keep", reopenedChoices[1].Settings["choice-sibling"]);
                Assert.Equal("keep", RenderPipelineDefinition.Read(reopenedChoices[0].Settings["stagesJson"])[1].Settings["sibling"]);
            }
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(sample), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "xslt-repeat", DateTimeOffset.UtcNow), batch, new() { Module = "xslt-render", Settings = settings }, token);
            var outputText = Assert.Single(output.Payloads).GetText();
            if (newNamespace) Assert.DoesNotContain("urn:input", outputText, StringComparison.Ordinal);
            var result = XDocument.Parse(outputText).Root!;
            Assert.Equal(new[] { "Before", "Row", "Row", "After" }, result.Elements().Select(element => element.Name.LocalName));
            var rows = result.Elements("Row").ToArray();
            if (nestedInput)
            {
                Assert.Equal(new[] { "first", "second" }, rows[0].Elements("Group").Select(element => element.Element("Value")!.Value));
                Assert.Equal(new[] { "third" }, rows[1].Elements("Group").Select(element => element.Element("Value")!.Value));
                Assert.All(rows.SelectMany(row => row.Elements("Group")), group => Assert.NotNull(group.Element("Extra")));
            }
            else Assert.Equal(new[] { "first", "second" }, rows.Select(element => element.Element("Group")!.Element("Value")!.Value));
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xslt-repeat");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice North", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Row", Exact = true })).ToBeVisibleAsync();
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Designer_XsltStaticDragRequiresReviewAndPersistsAcrossRestart(bool namespaced)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xslt-drag-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var sourcePath = namespaced ? "/s:Input/s:Value" : "/Input/Value";
            var sourceLabel = namespaced ? "/{urn:input}Input/{urn:input}Value" : "/Input/Value";
            var sample = namespaced ? "<Input xmlns='urn:input'><Value>A</Value><Value>B</Value></Input>" : "<Input><Value>A</Value><Value>B</Value></Input>";
            var original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:input' exclude-result-prefixes='s'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Existing><xsl:value-of select='" + sourcePath + "'/></Existing><Empty/></Result></xsl:template></xsl:stylesheet>";
            var flow = new PipelineDefinition
            {
                Id = "browser-xslt-drag", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "xslt-render", Settings = new() { ["xsltText"] = original, ["custom"] = "preserve" } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xslt-drag");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                var mapEditor = page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" });
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await mapEditor.GetByLabel("Protocol XML test input").FillAsync(sample);
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input" }).ClickAsync();
                await mapEditor.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
                await Expect(mapEditor.GetByLabel("XSLT source sample for tree hints")).ToHaveValueAsync(sample);
                await Expect(mapEditor.GetByText("Synthetic sample paths are available", new() { Exact = false })).ToBeVisibleAsync();
                await mapEditor.GetByLabel("Protocol XML test input").FillAsync("<broken");
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input" }).ClickAsync();
                await Expect(mapEditor.GetByRole(AriaRole.Alert)).ToBeVisibleAsync();
                await Expect(mapEditor.GetByLabel("XSLT source sample for tree hints")).ToHaveValueAsync(sample);
                await mapEditor.GetByLabel("Protocol XML test input").FillAsync(sample);
                await mapEditor.GetByLabel("Protocol XML expected output").FillAsync("<Result><Existing>A</Existing><Empty /></Result>");
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await Expect(mapEditor.GetByLabel("XML map synthetic input", new() { Exact = true })).ToHaveValueAsync(sample);
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Preview XML mapping", Exact = true }).ClickAsync();
                await Expect(mapEditor.GetByText("Expected output matches exactly (AutoDetect).", new() { Exact = true })).ToBeVisibleAsync();
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
                await Expect(mapEditor.GetByLabel("XSLT text", new() { Exact = true })).ToHaveValueAsync(original);
                await mapEditor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourceLabel, Exact = true })
                    .DragToAsync(page.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Empty", Exact = true }));
                var comparison = page.GetByLabel("XSLT proposal comparison input");
                await page.GetByRole(AriaRole.Button, new() { Name = "Use Test input for comparison", Exact = true }).ClickAsync();
                await Expect(comparison).ToHaveValueAsync(sample);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("<Empty>A</Empty>");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Use Test input for comparison", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true })).ToHaveCountAsync(0);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["xsltText"]);
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                var graphical = page.GetByLabel("Graphical mapping view");
                await graphical.GetByRole(AriaRole.Button, new() { Name = "Undo last visual XSLT apply", Exact = true }).ClickAsync();
                await Expect(graphical.GetByText("Restored the original stylesheet in this draft", new() { Exact = false })).ToBeVisibleAsync();
                await page.SetViewportSizeAsync(390, 900);
                var canvasWidth = await graphical.Locator(".tree-canvas").EvaluateAsync<double>("element => element.getBoundingClientRect().width");
                Assert.Equal(480, canvasWidth);
                var sourceRoot = namespaced ? "/{urn:input}Input" : "/Input";
                var sourceBranch = graphical.GetByRole(AriaRole.Button, new() { Name = "Collapse source " + sourceRoot, Exact = true });
                var targetBranch = graphical.GetByRole(AriaRole.Button, new() { Name = "Collapse target /Result", Exact = true });
                var sourceBox = (await graphical.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourceRoot, Exact = true }).BoundingBoxAsync())!;
                var targetBox = (await graphical.GetByRole(AriaRole.Button, new() { Name = "Select target /Result", Exact = true }).BoundingBoxAsync())!;
                var sourceBranchBox = (await sourceBranch.BoundingBoxAsync())!;
                var targetBranchBox = (await targetBranch.BoundingBoxAsync())!;
                Assert.True(sourceBranchBox.X + sourceBranchBox.Width <= sourceBox.X);
                Assert.True(targetBranchBox.X + targetBranchBox.Width <= targetBox.X);
                await sourceBranch.ClickAsync();
                await graphical.GetByRole(AriaRole.Button, new() { Name = "Expand source " + sourceRoot, Exact = true }).ClickAsync();
                await targetBranch.ClickAsync();
                await graphical.GetByRole(AriaRole.Button, new() { Name = "Expand target /Result", Exact = true }).ClickAsync();
                var source = graphical.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourceLabel, Exact = true });
                await source.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                var target = graphical.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Empty", Exact = true });
                await target.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(target).ToHaveAttributeAsync("aria-pressed", "true");
                var review = graphical.GetByRole(AriaRole.Button, new() { Name = "Review selected connection", Exact = true });
                await Expect(review).ToBeEnabledAsync();
                await review.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await comparison.FillAsync(sample);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("<Empty>A</Empty>");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xslt-drag'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var settings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", settings["custom"]);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(sample), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "xslt-drag", DateTimeOffset.UtcNow), batch, new() { Module = "xslt-render", Settings = settings }, token);
            var root = XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!;
            Assert.Equal("A", root.Element("Existing")!.Value);
            Assert.Equal("A", root.Element("Empty")!.Value);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xslt-drag");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Empty", Exact = true })).ToBeVisibleAsync();
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(true, true, false, false, false, false)]
    [InlineData(false, true, true, false, false, false)]
    [InlineData(false, true, false, true, false, false)]
    [InlineData(false, true, false, true, true, false)]
    [InlineData(false, false, false, false, false, true)]
    [InlineData(true, false, false, false, false, true)]
    [InlineData(true, true, false, false, false, true)]
    [InlineData(false, true, true, false, false, true)]
    [InlineData(false, true, false, true, false, true)]
    [InlineData(false, true, false, true, true, true)]
    public async Task Designer_StructuralEditsPersistAcrossHostRestart(bool native, bool pipeline, bool dispatch, bool odx, bool odxSend, bool nested)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-structure-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var outputTemplate = nested ? "<Result><Group><First/><Second>two</Second></Group><Other/></Result>" : "<Result><First/><Second>two</Second></Result>";
            var original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'>" + outputTemplate + "</xsl:template></xsl:stylesheet>";
            var parentPath = nested ? "/Result/Group" : "/Result";
            var map = new Dictionary<string, string> { ["xsltText"] = original, ["custom"] = "retain" };
            var secondMapping = JsonSerializer.Serialize(new { version = 1, targetRoot = "Final", fields = new[] { new { sourcePath = parentPath + "/Second", targetPath = "Text" } } });
            var stages = JsonSerializer.Serialize(new[] { new { module = "xslt-render", settings = map }, new { module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = secondMapping, ["stage-sibling"] = "keep" } } });
            var pipelineSettings = new Dictionary<string, string> { ["stagesJson"] = stages, ["pipeline-setting"] = "preserve" };
            var choiceName = odx ? "Demo.BillingMap" : "North";
            var choices = JsonSerializer.Serialize(new[] { new { value = choiceName, module = "render-pipeline", settings = pipelineSettings }, new { value = "South", module = "json-render", settings = new Dictionary<string, string> { ["choice-sibling"] = "keep" } } });
            var odxSource = OdxSource();
            using var sourceDocument = JsonDocument.Parse(odxSource);
            var sendId = sourceDocument.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
            var sends = odxSend ? JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "logging-deliver", settings = new Dictionary<string, string> { ["destination-setting"] = "keep" }, pipeline = JsonSerializer.Deserialize<JsonElement>(stages) } }) : "[]";
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes = [new() { Id = "selected-map", Kind = "Render", Module = pipeline ? "render-pipeline" : "xslt-render", InputMessages = ["second", "first"], MessageName = "result", Settings = pipeline ? pipelineSettings : map }, new() { Id = "sibling", Kind = "Render", Module = "json-render", Settings = new() { ["opaque"] = "keep" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-structural-map", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = native ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "preserve" } }]
                    : odx ? [new() { Module = "odx-program-augment", Settings = new() { ["programJson"] = odxSource, ["casesJson"] = choices, ["sendsJson"] = sends, ["owner-setting"] = "preserve" } }] : [],
                Deliveries = [new() { Render = new() { Module = native || odx ? "json-render" : dispatch ? "render-dispatch" : "xslt-render", Settings = native || odx ? [] : dispatch ? new() { ["casesJson"] = choices, ["metadataKey"] = "route", ["batchMode"] = "PerSelection" } : map }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, TestContext.Current.CancellationToken);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-structural-map");
                await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (dispatch || odx && !odxSend) await page.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
                var ownerView = odxSend ? page.GetByRole(AriaRole.Group, new() { Name = "ODX send-adapter map stages" }) : page.Locator("body");
                var stageView = pipeline ? ownerView.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }) : ownerView;
                var editor = stageView.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                await Expect(editor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                var schemaChoice = !native && !pipeline && !dispatch && !odx && !nested;
                if (schemaChoice)
                {
                    const string schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='First' type='xs:string'/><xs:element name='Second' type='xs:string'/><xs:element name='Extra' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await editor.GetByText("Prime XSLT mapping with source and target XSDs", new() { Exact = false }).ClickAsync();
                    await editor.GetByLabel("XSLT target XSD").FillAsync(schema);
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Inspect target XSD", Exact = true }).ClickAsync();
                    await Expect(editor.GetByText("Target structure from supplied XSD", new() { Exact = false })).ToBeVisibleAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                }
                await editor.GetByText("Structural XSLT edits", new() { Exact = true }).ClickAsync();
                ILocator Button(string name) => editor.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
                async Task ReviewAndApplyAsync()
                {
                    await editor.GetByLabel("XSLT proposal comparison input").FillAsync("<Input/>");
                    await Button("Compare original and proposed output").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToBeVisibleAsync();
                    await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await Button("Apply proposed XSLT to this map").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Status).Filter(new() { HasText = "Applied to this editor draft only" })).ToBeVisibleAsync();
                    await Button("Design").Last.ClickAsync();
                    var structuralEdits = editor.GetByText("Structural XSLT edits", new() { Exact = true });
                    await Expect(structuralEdits).ToBeVisibleAsync();
                    if (await structuralEdits.Locator("..").GetAttributeAsync("open") is null)
                        await structuralEdits.ClickAsync();
                }
                if (schemaChoice)
                {
                    await Button("Select target " + parentPath).ClickAsync();
                    await Button("Add child output to selected target").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Add child output" })).ToBeVisibleAsync();
                    await editor.GetByLabel("XSLT target XSD child name").SelectOptionAsync("Extra");
                }
                else
                {
                    await Button("Find insertion parents").ClickAsync();
                    await editor.GetByLabel("Insertion parent").SelectOptionAsync(new SelectOptionValue { Label = $"Line 1: {parentPath}" });
                    await editor.GetByLabel("XSLT new element name").FillAsync("Extra");
                }
                await Button("Propose empty element").ClickAsync();
                await ReviewAndApplyAsync();
                if (schemaChoice)
                {
                    await Button("Protocol").ClickAsync();
                    await editor.GetByLabel("XSLT target XSD").FillAsync("");
                    await Button("Design").Last.ClickAsync();
                }
                await Button("Find reorderable elements").ClickAsync();
                await editor.GetByLabel("XSLT reorder target").SelectOptionAsync(new SelectOptionValue { Label = $"Line 1: {parentPath}/Extra" });
                await Button("Move selected output element earlier").ClickAsync();
                await ReviewAndApplyAsync();
                async Task RemoveFirstAsync()
                {
                    await Button("Find removable elements").ClickAsync();
                    await editor.GetByLabel("XSLT removal target").SelectOptionAsync(new SelectOptionValue { Label = $"Line 1: {parentPath}/First" });
                    await Button("Propose element removal").ClickAsync();
                    await ReviewAndApplyAsync();
                }
                await RemoveFirstAsync();
                await Button("Undo last visual XSLT apply").ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Status).Filter(new() { HasText = "Restored the original stylesheet in this draft" })).ToBeVisibleAsync();
                var structuralEditsAfterUndo = editor.GetByText("Structural XSLT edits", new() { Exact = true });
                await Expect(structuralEditsAfterUndo).ToBeVisibleAsync();
                if (await structuralEditsAfterUndo.Locator("..").GetAttributeAsync("open") is null)
                    await structuralEditsAfterUndo.ClickAsync();
                await RemoveFirstAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch, odx, odxSend)["xsltText"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-structural-map'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var reopened = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var settings = MapSettings(reopened, native, pipeline, dispatch, odx, odxSend);
            Assert.Equal("retain", settings["custom"]);
            if (dispatch || odx)
            {
                var owner = odx ? reopened.Augments[0].Settings : reopened.Deliveries[0].Render.Settings;
                var savedChoices = RenderDispatchDefinition.Read(owner["casesJson"]);
                Assert.Equal(new[] { choiceName, "South" }, savedChoices.Select(choice => choice.Value));
                Assert.Equal("keep", savedChoices[1].Settings["choice-sibling"]);
                Assert.Equal("preserve", savedChoices[0].Settings["pipeline-setting"]);
                Assert.Equal("keep", RenderPipelineDefinition.Read(savedChoices[0].Settings["stagesJson"])[1].Settings["stage-sibling"]);
                if (odx)
                {
                    Assert.Equal(odxSource, owner["programJson"]);
                    Assert.Equal("preserve", owner["owner-setting"]);
                    if (odxSend)
                    {
                        Assert.Equal(choices, owner["casesJson"]);
                        var binding = Assert.Single(OdxSendBindings.Read(owner["sendsJson"]));
                        Assert.Equal(sendId, binding.NodeId);
                        Assert.Equal("keep", binding.Settings["destination-setting"]);
                        Assert.Equal(new[] { "xslt-render", "xml-mapping-render" }, binding.Pipeline.Select(stage => stage.Module));
                        Assert.Equal("keep", binding.Pipeline[1].Settings["stage-sibling"]);
                    }
                    else Assert.Equal("[]", owner["sendsJson"]);
                }
            }
            if (native)
            {
                Assert.Equal("preserve", reopened.Augments[0].Settings["owner-setting"]);
                var definition = JsonSerializer.Deserialize<NativeFlowEditorModel>(reopened.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                Assert.Equal(new[] { "second", "first" }, definition.Nodes[0].InputMessages);
                Assert.Equal("result", definition.Nodes[0].MessageName);
                Assert.Equal("keep", definition.Nodes[1].Settings["opaque"]);
                if (pipeline)
                {
                    Assert.Equal("preserve", definition.Nodes[0].Settings["pipeline-setting"]);
                    Assert.Equal("keep", RenderPipelineDefinition.Read(definition.Nodes[0].Settings["stagesJson"])[1].Settings["stage-sibling"]);
                }
            }
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string>())]);
            var result = await new XsltRenderModule().RenderAsync(new("test", "structural-browser", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = settings }, TestContext.Current.CancellationToken);
            var root = XDocument.Parse(Assert.Single(result.Payloads).GetText()).Root!;
            if (nested) Assert.Equal(new[] { "Group", "Other" }, root.Elements().Select(element => element.Name.LocalName));
            var parent = nested ? root.Element("Group")! : root;
            Assert.Equal(new[] { "Extra", "Second" }, parent.Elements().Select(element => element.Name.LocalName));
            if (pipeline)
            {
                Dictionary<string, string> savedPipeline;
                if (odxSend)
                    savedPipeline = new() { ["stagesJson"] = JsonSerializer.Serialize(OdxSendBindings.Read(reopened.Augments[0].Settings["sendsJson"])[0].Pipeline, JsonSerializerOptions.Web) };
                else if (native)
                    savedPipeline = JsonSerializer.Deserialize<NativeFlowEditorModel>(reopened.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!.Nodes[0].Settings;
                else
                    savedPipeline = new(RenderDispatchDefinition.Read((odx ? reopened.Augments[0].Settings : reopened.Deliveries[0].Render.Settings)["casesJson"])[0].Settings);
                var invoker = app.Services.GetRequiredService<IRenderModuleInvoker>();
                var pipelineResult = await new Mulse.Modules.BuiltIn.Render.RenderPipelineModule(invoker).RenderAsync(new("test", "structural-pipeline", DateTimeOffset.UtcNow), batch,
                    new() { Module = "render-pipeline", Settings = savedPipeline }, TestContext.Current.CancellationToken);
                Assert.Equal("two", XDocument.Parse(Assert.Single(pipelineResult.Payloads).GetText()).Root!.Element("Text")!.Value);
                if (dispatch)
                {
                    var selectedBatch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input/>"), "application/xml", new Dictionary<string, string> { ["route"] = choiceName })]);
                    var dispatchResult = await new Mulse.Modules.BuiltIn.Render.RenderDispatchModule(invoker).RenderAsync(new("test", "structural-dispatch", DateTimeOffset.UtcNow), selectedBatch,
                        new() { Module = "render-dispatch", Settings = reopened.Deliveries[0].Render.Settings }, TestContext.Current.CancellationToken);
                    Assert.Equal("two", XDocument.Parse(Assert.Single(dispatchResult.Payloads).GetText()).Root!.Element("Text")!.Value);
                }
            }
            await using var reopenedContext = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopenedContext.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-structural-map");
            await Expect(reopenedPage.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch || odx && !odxSend) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
            var reopenedOwner = odxSend ? reopenedPage.GetByRole(AriaRole.Group, new() { Name = "ODX send-adapter map stages" }) : reopenedPage.Locator("body");
            var reopenedStage = pipeline ? reopenedOwner.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }) : reopenedOwner;
            var reopenedEditor = reopenedStage.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
            await Expect(reopenedEditor.GetByRole(AriaRole.Button, new() { Name = $"Select target {parentPath}/Extra", Exact = true })).ToBeVisibleAsync();
            await Expect(reopenedEditor.GetByRole(AriaRole.Button, new() { Name = $"Select target {parentPath}/First", Exact = true })).ToHaveCountAsync(0);
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task StoredImportedXmlMap_VisualEditConflictsAndPersistsWithoutChangingReferences()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-shared-map-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var token = TestContext.Current.CancellationToken;
            const string reference = "biztalk-map.OrderToResult-0123456789";
            const string original = "{\"version\":1,\"targetRoot\":\"Result\",\"fields\":[{\"sourcePath\":\"/Input/Value\",\"targetPath\":\"Value\"}]}";
            var store = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>();
            await store.SetConfigValueAsync(reference, original, token);
            var choices = JsonSerializer.Serialize(new[] { new { value = "Example.Map", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = "{{config:" + reference + "}}" } } });
            var native = new NativeFlowEditorModel { Durable = true, RenderChoicesJson = choices, Nodes = [new() { Id = "sibling", Kind = "Render", Module = "json-render", Settings = new() { ["custom"] = "keep" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-imported-shared-map", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(native, JsonSerializerOptions.Web) } }],
                Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-imported-shared-map");
                await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice Example.Map", Exact = true }).ClickAsync();
                await Expect(page.GetByText("This imported map is a shared stored configuration value", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Open configuration in a new tab" })).ToHaveAttributeAsync("href", "/config-values");
                await page.GotoAsync("/config-values");
                var row = page.GetByRole(AriaRole.Row).Filter(new() { HasText = reference });
                var rawValue = row.GetByLabel($"Value for {reference}");
                await rawValue.FillAsync("unsaved raw draft");
                await row.GetByRole(AriaRole.Button, new() { Name = "Edit XML map visually", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
                await Expect(editor.GetByText("changes every flow", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await editor.GetByText("Map settings - roots, namespaces and validation").ClickAsync();
                var root = editor.GetByLabel("XML target root");
                await root.FillAsync("Invoice");
                await root.BlurAsync();
                await Expect(root).ToHaveValueAsync("Invoice");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit" }).ClickAsync();
                await Expect(root).ToHaveValueAsync("Result");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit" }).ClickAsync();
                await Expect(root).ToHaveValueAsync("Invoice");
                Assert.Equal(original, store.TryGetConfigValue(reference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
                await Expect(editor.GetByLabel("Known shared map usages")).ToContainTextAsync(flow.Id);
                await Expect(editor.GetByLabel("Known shared map usages")).ToContainTextAsync("flowJson");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel shared map save" }).ClickAsync();
                Assert.Equal(original, store.TryGetConfigValue(reference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
                await root.FillAsync("ChangedAfterReview");
                await root.BlurAsync();
                await root.FillAsync("Invoice");
                await root.BlurAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
                await Expect(page.GetByText("map draft changed after review", new() { Exact = false })).ToBeVisibleAsync();
                Assert.Equal(original, store.TryGetConfigValue(reference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
                await Expect(page.GetByText("Saved shared map", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(page.GetByText("separate unsaved raw value was retained", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(rawValue).ToHaveValueAsync("unsaved raw draft");
                var saved = store.TryGetConfigValue(reference)!;
                Assert.Equal("Invoice", XDocument.Parse(new XmlMappingEngine(saved).Transform("<Input><Value>42</Value></Input>", token)).Root!.Name.LocalName);
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var persisted = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>().TryGetConfigValue(reference)!;
            var result = XDocument.Parse(new XmlMappingEngine(persisted).Transform("<Input><Value>42</Value></Input>", token));
            Assert.Equal("Invoice", result.Root!.Name.LocalName);
            Assert.Equal("42", result.Root.Element("Value")!.Value);
            var savedFlow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            Assert.False(savedFlow.Enabled);
            var definition = JsonSerializer.Deserialize<NativeFlowEditorModel>(savedFlow.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
            Assert.Equal(choices, definition.RenderChoicesJson);
            Assert.Equal("keep", definition.Nodes[0].Settings["custom"]);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/config-values");
            await reopenedPage.GetByRole(AriaRole.Row).Filter(new() { HasText = reference }).GetByRole(AriaRole.Button, new() { Name = "Edit XML map visually" }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await reopenedEditor.GetByText("Map settings - roots, namespaces and validation").ClickAsync();
            var reopenedRoot = reopenedEditor.GetByLabel("XML target root");
            await Expect(reopenedRoot).ToHaveValueAsync("Invoice");
            await reopenedRoot.FillAsync("Draft");
            await reopenedRoot.BlurAsync();
            var reopenedStore = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>();
            await reopenedStore.SetConfigValueAsync(reference, original, token);
            await reopenedStore.SetConfigValueAsync(reference, persisted, token);
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
            await Expect(reopenedPage.GetByText("stored map changed or was deleted", new() { Exact = false })).ToBeVisibleAsync();
            Assert.Equal(persisted, reopenedStore.TryGetConfigValue(reference));
            await Expect(reopenedRoot).ToHaveValueAsync("Draft");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Inspect current stored map" }).ClickAsync();
            var comparison = reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Shared map conflict comparison" });
            await Expect(comparison.GetByLabel("Current stored shared map")).ToHaveValueAsync(persisted);
            await Expect(comparison.GetByLabel("Previously opened shared map")).ToHaveValueAsync(persisted);
            await Expect(comparison.GetByLabel("Draft shared map")).ToContainTextAsync("Draft");
            await reopenedRoot.FillAsync("RevisedDraft");
            await reopenedRoot.BlurAsync();
            await reopenedRoot.FillAsync("Draft");
            await reopenedRoot.BlurAsync();
            await comparison.GetByRole(AriaRole.Button, new() { Name = "Keep draft and use current value as save base" }).ClickAsync();
            await Expect(reopenedPage.GetByText("draft changed after the conflict comparison", new() { Exact = false })).ToBeVisibleAsync();
            Assert.Equal(persisted, reopenedStore.TryGetConfigValue(reference));
            await reopenedRoot.FillAsync("RevisedDraft");
            await reopenedRoot.BlurAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Inspect current stored map" }).ClickAsync();
            await comparison.GetByRole(AriaRole.Button, new() { Name = "Keep draft and use current value as save base" }).ClickAsync();
            await Expect(reopenedRoot).ToHaveValueAsync("RevisedDraft");
            await reopenedStore.SetConfigValueAsync(reference, original, token);
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
            await Expect(reopenedPage.GetByText("stored map changed or was deleted", new() { Exact = false })).ToBeVisibleAsync();
            Assert.Equal(original, reopenedStore.TryGetConfigValue(reference));
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Inspect current stored map" }).ClickAsync();
            await comparison.GetByRole(AriaRole.Button, new() { Name = "Keep draft and use current value as save base" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
            await Expect(reopenedPage.GetByText("Saved shared map", new() { Exact = false })).ToBeVisibleAsync();
            var recovered = reopenedStore.TryGetConfigValue(reference)!;
            Assert.Equal("RevisedDraft", XDocument.Parse(new XmlMappingEngine(recovered).Transform("<Input><Value>42</Value></Input>", token)).Root!.Name.LocalName);
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var finalStore = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>();
            Assert.Equal(recovered, finalStore.TryGetConfigValue(reference));
            await using var finalContext = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var finalPage = await finalContext.NewPageAsync();
            await finalPage.GotoAsync("/config-values");
            await finalPage.GetByRole(AriaRole.Row).Filter(new() { HasText = reference }).GetByRole(AriaRole.Button, new() { Name = "Edit XML map visually" }).ClickAsync();
            var finalEditor = finalPage.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
            await finalEditor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await finalEditor.GetByText("Map settings - roots, namespaces and validation").ClickAsync();
            var finalRoot = finalEditor.GetByLabel("XML target root");
            await finalRoot.FillAsync("RetainedAfterDelete");
            await finalRoot.BlurAsync();
            await finalStore.DeleteConfigValueAsync(reference, token);
            await finalEditor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
            await finalEditor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
            await finalEditor.GetByRole(AriaRole.Button, new() { Name = "Inspect current stored map" }).ClickAsync();
            await Expect(finalPage.GetByText("stored map was deleted", new() { Exact = false })).ToBeVisibleAsync();
            await Expect(finalRoot).ToHaveValueAsync("RetainedAfterDelete");
            Assert.Null(finalStore.TryGetConfigValue(reference));
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task StoredImportedXslt_ReviewedVisualEditPersistsAcrossHostRestart()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-shared-xslt-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            var token = TestContext.Current.CancellationToken;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            const string reference = "biztalk-map.Custom-0123456789";
            const string original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
            var store = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>();
            await store.SetConfigValueAsync(reference, original, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/config-values");
                await page.GetByRole(AriaRole.Row).Filter(new() { HasText = reference }).GetByRole(AriaRole.Button, new() { Name = "Edit XSLT visually" }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
                await Expect(editor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value" }).ClickAsync();
                await editor.Locator("[aria-label^='Source XPath for empty output']").FillAsync("/Input/Value");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review manual connection" }).ClickAsync();
                await editor.GetByLabel("XSLT proposal comparison input").FillAsync("<Input><Value>42</Value></Input>");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output" }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("42");
                await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map" }).ClickAsync();
                await Expect(editor.GetByLabel("Test mapping view").GetByText("Applied to this editor draft only", new() { Exact = false })).ToBeVisibleAsync();
                Assert.Equal(original, store.TryGetConfigValue(reference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
                var source = editor.GetByLabel("XSLT text", new() { Exact = true });
                var reviewedSource = await source.InputValueAsync();
                await source.FillAsync(reviewedSource + " ");
                await source.FillAsync(reviewedSource);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
                await Expect(page.GetByText("map draft changed after review", new() { Exact = false })).ToBeVisibleAsync();
                Assert.Equal(original, store.TryGetConfigValue(reference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
                await Expect(page.GetByText("Saved shared map", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var persisted = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>().TryGetConfigValue(reference)!;
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Value>42</Value></Input>"), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "stored-xslt", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = new() { ["xsltText"] = persisted } }, token);
            Assert.Equal("42", XDocument.Parse(Assert.Single(output.Payloads).GetText()).Root!.Element("Value")!.Value);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/config-values");
            await reopenedPage.GetByRole(AriaRole.Row).Filter(new() { HasText = reference }).GetByRole(AriaRole.Button, new() { Name = "Edit XSLT visually" }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
            await Expect(reopenedEditor.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value" }).ClickAsync();
            await Expect(reopenedEditor.Locator("[aria-label^='Canvas XSLT field']")).ToHaveValueAsync("/Input/Value");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
            var reopenedSource = reopenedEditor.GetByLabel("XSLT text", new() { Exact = true });
            await reopenedSource.FillAsync(persisted + " ");
            var reopenedStore = app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>();
            await reopenedStore.SetConfigValueAsync(reference, original, token);
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
            await Expect(reopenedPage.GetByText("stored map changed or was deleted", new() { Exact = false })).ToBeVisibleAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Inspect current stored map" }).ClickAsync();
            var comparison = reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Shared map conflict comparison" });
            await Expect(comparison.GetByLabel("Current stored shared map")).ToHaveValueAsync(original);
            await Expect(comparison.GetByLabel("Draft shared map")).ToHaveValueAsync(persisted + " ");
            await comparison.GetByRole(AriaRole.Button, new() { Name = "Keep draft and use current value as save base" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
            await Expect(reopenedPage.GetByText("Saved shared map", new() { Exact = false })).ToBeVisibleAsync();
            Assert.Equal(persisted + " ", reopenedStore.TryGetConfigValue(reference));
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(false, true, false, false, false, false)]
    [InlineData(false, true, true, false, false, false)]
    [InlineData(false, true, false, true, false, false)]
    [InlineData(false, true, false, true, true, false)]
    [InlineData(false, true, false, false, false, true)]
    [InlineData(false, false, false, false, false, true)]
    public async Task Designer_ParsedAndXmlGraphicalEditsPersistAcrossHostRestart(bool parsed, bool pipeline, bool dispatch, bool odx, bool odxSend, bool native)
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-native-map-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var parsedMap = new ParsedDataMap { InputFields = ["/id", "/customer/name"], OutputFields = ["/old", "/details/name"], Fields = [new() { SourcePath = "/id", TargetPath = "/old" }] };
            var xmlMap = new XmlMappingDefinition { TargetRoot = "Result", Fields = [new() { SourcePath = "/Input/Value", TargetPath = "Value" }] };
            var original = parsed ? JsonSerializer.Serialize(parsedMap, ParsedDataMapping.JsonOptions) : JsonSerializer.Serialize(xmlMap, JsonSerializerOptions.Web);
            var mapSettings = new Dictionary<string, string> { ["mappingJson"] = original, ["custom"] = "retain" };
            var stages = JsonSerializer.Serialize(new[] { new { module = "xml-mapping-render", settings = mapSettings }, new { module = "json-render", settings = new Dictionary<string, string> { ["sibling"] = "preserve" } } });
            var pipelineSettings = new Dictionary<string, string> { ["stagesJson"] = stages, ["pipeline-setting"] = "retain" };
            var choiceName = odx ? "Demo.BillingMap" : "North";
            var choices = JsonSerializer.Serialize(new[] { new { value = choiceName, module = "render-pipeline", settings = pipelineSettings }, new { value = "South", module = "json-render", settings = new Dictionary<string, string> { ["choice-sibling"] = "preserve" } } });
            var dispatchSettings = new Dictionary<string, string> { ["metadataKey"] = "route", ["batchMode"] = "PerSelection", ["casesJson"] = choices };
            var odxSource = OdxSource();
            using var sourceDocument = JsonDocument.Parse(odxSource);
            var sendId = sourceDocument.RootElement.GetProperty("roots")[0].GetProperty("children")[0].GetProperty("children")[1].GetProperty("id").GetInt32();
            var sends = odxSend ? JsonSerializer.Serialize(new[] { new { nodeId = sendId, module = "logging-deliver", settings = new Dictionary<string, string> { ["destination"] = "preserve" }, pipeline = JsonSerializer.Deserialize<JsonElement>(stages) } }) : "[]";
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes = [new() { Id = "selected-map", Kind = "Render", Module = pipeline ? "render-pipeline" : "xml-mapping-render", InputMessages = ["first", "second"], MessageName = "result", Settings = pipeline ? pipelineSettings : mapSettings }, new() { Id = "sibling", Kind = "Render", Module = "json-render", Settings = new() { ["opaque"] = "preserve" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-native-map", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = parsed ? [new() { Module = "parsed-data-map-augment", Settings = mapSettings }] : native ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "retain" } }] : odx ? [new() { Module = "odx-program-augment", Settings = new() { ["programJson"] = odxSource, ["casesJson"] = choices, ["sendsJson"] = sends, ["owner-setting"] = "retain" } }] : [],
                Deliveries = [new() { Render = new() { Module = parsed || odx || native ? "json-render" : dispatch ? "render-dispatch" : pipeline ? "render-pipeline" : "xml-mapping-render", Settings = parsed || odx || native ? [] : dispatch ? dispatchSettings : pipeline ? pipelineSettings : mapSettings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, TestContext.Current.CancellationToken);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-native-map");
                await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (dispatch)
                {
                    var choice = page.GetByRole(AriaRole.Group, new() { Name = "Dynamic map / renderer choices", Exact = true });
                    var choiceViews = choice.GetByRole(AriaRole.Group, new() { Name = "Renderer choice mapping views" });
                    await choiceViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await choice.GetByLabel("Choice protocol input").FillAsync("<Input><Value>choice</Value></Input>");
                    await choice.GetByLabel("Choice protocol expected output").FillAsync("<Expected />");
                    await choiceViews.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                    var choiceTest = choice.GetByLabel("Renderer choice test view");
                    await Expect(choiceTest.GetByLabel("XML map synthetic input", new() { Exact = true })).ToHaveValueAsync("<Input><Value>choice</Value></Input>");
                    await Expect(choiceTest.GetByLabel("XML map expected output", new() { Exact = true })).ToHaveValueAsync("<Expected />");
                    await choiceTest.GetByLabel("XML map expected output", new() { Exact = true }).FillAsync("<Updated />");
                    await choiceViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await Expect(choice.GetByLabel("Choice protocol expected output")).ToHaveValueAsync("<Updated />");
                    await choiceViews.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                }
                if (dispatch || odx && !odxSend) await page.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
                if (pipeline && !odx && !native)
                {
                    var stagesEditor = page.GetByRole(AriaRole.Group, new() { Name = "Ordered renderer stages", Exact = true });
                    var stageViews = stagesEditor.GetByRole(AriaRole.Group, new() { Name = "Renderer pipeline mapping views" });
                    await stageViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await stagesEditor.GetByLabel("Pipeline protocol input").FillAsync("<Input><Value>pipeline</Value></Input>");
                    await stagesEditor.GetByLabel("Pipeline protocol expected output").FillAsync("<Expected />");
                    await stageViews.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                    var stageTest = stagesEditor.GetByLabel("Renderer pipeline test view");
                    await Expect(stageTest.GetByLabel("XML map synthetic input", new() { Exact = true })).ToHaveValueAsync("<Input><Value>pipeline</Value></Input>");
                    await Expect(stageTest.GetByLabel("XML map expected output", new() { Exact = true })).ToHaveValueAsync("<Expected />");
                    await stageTest.GetByLabel("XML map expected output", new() { Exact = true }).FillAsync("<Updated />");
                    await stageViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await Expect(stagesEditor.GetByLabel("Pipeline protocol expected output")).ToHaveValueAsync("<Updated />");
                    await stageViews.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                }
                if (parsed)
                {
                    var editor = page.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor" });
                    var manualPaths = editor.GetByText("Add paths manually", new() { Exact = true });
                    await Expect(editor.GetByLabel("New target path")).ToBeHiddenAsync();
                    await manualPaths.PressAsync("Enter");
                    await editor.GetByLabel("New target path").FillAsync("/invoice");
                    await manualPaths.PressAsync("Enter");
                    await manualPaths.PressAsync("Enter");
                    await Expect(editor.GetByLabel("New target path")).ToHaveValueAsync("/invoice");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Add target path", Exact = true }).ClickAsync();
                    var finder = editor.GetByLabel("Find paths and connections", new() { Exact = true });
                    var sourceSearch = finder.GetByLabel("Find source paths", new() { Exact = true });
                    await Expect(sourceSearch).ToBeHiddenAsync();
                    await finder.Locator("summary").PressAsync("Enter");
                    await sourceSearch.FillAsync("customer");
                    await Expect(editor.GetByText("Search filters are active.", new() { Exact = false })).ToBeVisibleAsync();
                    await finder.Locator("summary").PressAsync("Enter");
                    await Expect(sourceSearch).ToBeHiddenAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Clear search and show all paths", Exact = true }).ClickAsync();
                    var source = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /id", Exact = true });
                    var target = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /invoice", Exact = true });
                    var connect = editor.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true });
                    await source.PressAsync("Enter");
                    await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                    await target.PressAsync("Enter");
                    await Expect(target).ToHaveAttributeAsync("aria-pressed", "true");
                    await Expect(connect).ToBeEnabledAsync();
                    await connect.PressAsync("Enter");
                    var connection = editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /invoice", Exact = true });
                    await Expect(connection).ToBeVisibleAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                    await Expect(connection).ToHaveCountAsync(0);
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                    await Expect(connection).ToBeVisibleAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /customer/name", Exact = true })
                        .DragToAsync(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /details/name", Exact = true }));
                    var nested = editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /details/name", Exact = true });
                    await Expect(nested).ToBeVisibleAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                    await Expect(nested).ToHaveCountAsync(0);
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                    await Expect(nested).ToBeVisibleAsync();
                }
                else
                {
                    var editor = page.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
                    await page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" }).GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await editor.GetByText("Map settings - roots, namespaces and validation").ClickAsync();
                    await editor.GetByLabel("XML target root").FillAsync("Invoice");
                    await editor.GetByLabel("XML target root").BlurAsync();
                    await Expect(editor.GetByLabel("XML target root")).ToHaveValueAsync("Invoice");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                    await Expect(editor.GetByLabel("XML target root")).ToHaveValueAsync("Result");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                    await Expect(editor.GetByLabel("XML target root")).ToHaveValueAsync("Invoice");
                }
                var stored = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
                var storedSettings = parsed ? stored.Augments[0].Settings : MapSettings(stored, native, pipeline, dispatch, odx, odxSend);
                Assert.Equal(original, storedSettings["mappingJson"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-native-map'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var reopened = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var reopenedRender = reopened.Deliveries[0].Render.Settings;
            var nativeDefinition = native ? JsonSerializer.Deserialize<NativeFlowEditorModel>(reopened.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)! : null;
            var reopenedPipeline = native ? nativeDefinition!.Nodes[0].Settings : dispatch ? RenderDispatchDefinition.Read(reopenedRender["casesJson"])[0].Settings : odx && !odxSend ? RenderDispatchDefinition.Read(reopened.Augments[0].Settings["casesJson"])[0].Settings : reopenedRender;
            var settings = parsed ? reopened.Augments[0].Settings : MapSettings(reopened, native, pipeline, dispatch, odx, odxSend);
            if (native)
            {
                Assert.Equal("retain", reopened.Augments[0].Settings["owner-setting"]);
                Assert.Equal(new[] { "first", "second" }, nativeDefinition!.Nodes[0].InputMessages);
                Assert.Equal("result", nativeDefinition.Nodes[0].MessageName);
                Assert.Equal("preserve", nativeDefinition.Nodes[1].Settings["opaque"]);
            }
            if (odx)
            {
                var owner = reopened.Augments[0].Settings;
                Assert.Equal(odxSource, owner["programJson"]);
                Assert.Equal("retain", owner["owner-setting"]);
                if (odxSend)
                {
                    Assert.Equal(choices, owner["casesJson"]);
                    var binding = Assert.Single(OdxSendBindings.Read(owner["sendsJson"]));
                    Assert.Equal(sendId, binding.NodeId);
                    Assert.Equal("preserve", binding.Settings["destination"]);
                    Assert.Equal(new[] { "xml-mapping-render", "json-render" }, binding.Pipeline.Select(stage => stage.Module));
                    Assert.Equal("preserve", binding.Pipeline[1].Settings["sibling"]);
                }
                else
                {
                    Assert.Equal("[]", owner["sendsJson"]);
                    var odxChoices = RenderDispatchDefinition.Read(owner["casesJson"]);
                    Assert.Equal(new[] { choiceName, "South" }, odxChoices.Select(choice => choice.Value));
                    Assert.Equal("preserve", odxChoices[1].Settings["choice-sibling"]);
                }
            }
            if (dispatch)
            {
                var reopenedChoices = RenderDispatchDefinition.Read(reopenedRender["casesJson"]);
                Assert.Equal(new[] { "North", "South" }, reopenedChoices.Select(choice => choice.Value));
                Assert.Equal("preserve", reopenedChoices[1].Settings["choice-sibling"]);
                Assert.Equal("PerSelection", reopenedRender["batchMode"]);
            }
            if (pipeline && !odxSend)
            {
                Assert.Equal("retain", reopenedPipeline["pipeline-setting"]);
                var reopenedStages = RenderPipelineDefinition.Read(reopenedPipeline["stagesJson"]);
                Assert.Equal(new[] { "xml-mapping-render", "json-render" }, reopenedStages.Select(stage => stage.Module));
                Assert.Equal("preserve", reopenedStages[1].Settings["sibling"]);
            }
            Assert.Equal("retain", settings["custom"]);
            Assert.NotEqual(original, settings["mappingJson"]);
            if (parsed)
            {
                var output = await ParsedDataMapping.MapAsync(settings["mappingJson"], "[{\"id\":\"42\",\"customer\":{\"name\":\"Ada\"}}]", "Json", TestContext.Current.CancellationToken);
                using var result = JsonDocument.Parse(output);
                Assert.Equal("42", result.RootElement[0].GetProperty("old").GetString());
                Assert.Equal("42", result.RootElement[0].GetProperty("invoice").GetString());
                Assert.Equal("Ada", result.RootElement[0].GetProperty("details").GetProperty("name").GetString());
            }
            else
            {
                var output = new XmlMappingEngine(settings["mappingJson"]).Transform("<Input><Value>42</Value></Input>", TestContext.Current.CancellationToken);
                var result = XDocument.Parse(output);
                Assert.Equal("Invoice", result.Root!.Name.LocalName);
                Assert.Equal("42", result.Root.Element("Value")!.Value);
            }
            await using var reopenedContext = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopenedContext.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-native-map");
            await Expect(reopenedPage.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch || odx && !odxSend) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
            if (parsed)
            {
                await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select connection to /invoice", Exact = true })).ToBeVisibleAsync();
                await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select connection to /details/name", Exact = true })).ToBeVisibleAsync();
            }
            else
            {
                var editor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
                await reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" }).GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await editor.GetByText("Map settings - roots, namespaces and validation").ClickAsync();
                await Expect(editor.GetByLabel("XML target root")).ToHaveValueAsync("Invoice");
            }
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true, true)]
    [InlineData(true, true, false, true, true)]
    [InlineData(false, true, false, true, false, true)]
    [InlineData(true, true, false, true, false, true)]
    [InlineData(false, false, false, true, false, true)]
    [InlineData(true, false, false, true, false, true)]
    [InlineData(false, true, false, true, false, false, true)]
    [InlineData(true, true, false, true, false, false, true)]
    public async Task Designer_XsltInspectedSourceConnectsFirstFieldAndPersists(bool namespaced, bool sample, bool scalarRoot = false, bool repeat = false, bool conditional = false, bool repeatScalar = false, bool elementTemplate = false)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xslt-first-field-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var original = repeat
                ? "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'" + (namespaced ? " xmlns:i='urn:input' exclude-result-prefixes='i'" : "") + "><xsl:output omit-xml-declaration='yes'/><xsl:template match='" + (elementTemplate ? namespaced ? "/i:Input" : "/Input" : "/") + "'><Result><xsl:for-each select='" + (elementTemplate ? namespaced ? "i:Item" : "Item" : namespaced ? "/i:Input/i:Item" : "/Input/Item") + "'>"
                    + (conditional ? "<xsl:choose><xsl:when test=\"@id = '1'\">" : "")
                    + (repeatScalar ? "<Row/>" : "<Row><Existing><xsl:value-of select='@id'/></Existing><Value/></Row>")
                    + (conditional ? "</xsl:when><xsl:otherwise><Skipped/></xsl:otherwise></xsl:choose>" : "")
                    + "</xsl:for-each></Result></xsl:template></xsl:stylesheet>"
                : "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
            var schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' " + (namespaced ? "targetNamespace='urn:input' elementFormDefault='qualified'" : "") + "><xs:element name='Input'><xs:complexType><xs:sequence>"
                + (repeatScalar ? "<xs:element name='Item' type='xs:string' maxOccurs='unbounded'/>" : repeat ? "<xs:element name='Item' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence><xs:attribute name='id' type='xs:string'/></xs:complexType></xs:element>" : "<xs:element name='Value' type='xs:string'/>")
                + "</xs:sequence></xs:complexType></xs:element></xs:schema>";
            var input = repeatScalar ? "<Input" + (namespaced ? " xmlns='urn:input'" : "") + "><Item>mapped</Item><Item>second</Item><Item/></Input>"
                : repeat ? "<Input" + (namespaced ? " xmlns='urn:input'" : "") + "><Item id='1'><Value>mapped</Value></Item><Item id='2'><Value>second</Value></Item><Item id='3'/></Input>"
                : scalarRoot ? (namespaced ? "<Input xmlns='urn:input'>mapped</Input>" : "<Input>mapped</Input>")
                : namespaced ? "<Input xmlns='urn:input'><Value>mapped</Value></Input>" : "<Input><Value>mapped</Value></Input>";
            var sourceLabel = repeatScalar ? (namespaced ? "/{urn:input}Input/{urn:input}Item" : "/Input/Item")
                : repeat ? (namespaced ? "/{urn:input}Input/{urn:input}Item/{urn:input}Value" : "/Input/Item/Value")
                : scalarRoot ? (namespaced ? "/{urn:input}Input" : "/Input")
                : namespaced ? "/{urn:input}Input/{urn:input}Value" : "/Input/Value";
            var targetLabel = repeatScalar ? "/Result/Row" : repeat ? "/Result/Row/Value" : "/Result/Value";
            var expectedOutput = repeatScalar ? "<Row>mapped</Row>" : "<Value>mapped</Value>";
            var flow = new PipelineDefinition
            {
                Id = "browser-xslt-first-field", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "xslt-render", Settings = new() { ["xsltText"] = original, ["custom"] = "preserve" } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xslt-first-field");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await page.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
                var sourceInput = page.GetByLabel(sample ? "XSLT source sample for tree hints" : "XSLT source XSD");
                var sourceText = sample ? input : schema;
                var inspect = page.GetByRole(AriaRole.Button, new() { Name = sample ? "Inspect source XML sample" : "Inspect source XSD", Exact = true });
                await sourceInput.FillAsync(sourceText);
                await inspect.ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                var source = page.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourceLabel, Exact = true });
                await Expect(source).ToBeVisibleAsync();
                await source.DragToAsync(page.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetLabel, Exact = true }));
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync(expectedOutput);
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["xsltText"]);
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).Last.ClickAsync();
                var graphical = page.GetByLabel("Graphical mapping view");
                await graphical.GetByRole(AriaRole.Button, new() { Name = "Undo last visual XSLT apply", Exact = true }).ClickAsync();
                await Expect(graphical.GetByText("Restored the original stylesheet in this draft", new() { Exact = false })).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await sourceInput.FillAsync(sourceText + " ");
                await inspect.ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await Expect(source).ToBeVisibleAsync();
                await source.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                var target = page.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetLabel, Exact = true });
                await target.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                var review = page.GetByRole(AriaRole.Button, new() { Name = "Review selected connection", Exact = true });
                await Expect(review).ToBeEnabledAsync();
                await review.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await page.GetByLabel("XSLT proposal comparison input").FillAsync(input);
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync(expectedOutput);
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xslt-first-field'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", saved["custom"]);
            Assert.Equal(2, saved.Count);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string>())]);
            var output = await new XsltRenderModule().RenderAsync(new("test", "xslt-first-field", DateTimeOffset.UtcNow), batch, new() { Module = "xslt-render", Settings = saved }, token);
            var rendered = Assert.Single(output.Payloads).GetText();
            var result = XDocument.Parse(rendered).Root!;
            if (conditional)
            {
                Assert.Equal(new[] { "Row", "Skipped", "Skipped" }, result.Elements().Select(element => element.Name.LocalName));
                Assert.Equal("mapped", result.Element("Row")!.Element("Value")!.Value);
            }
            else if (repeatScalar) Assert.Equal(new[] { "mapped", "second", "" }, result.Elements("Row").Select(row => row.Value));
            else if (repeat) Assert.Equal(new[] { "mapped", "second", "" }, result.Elements("Row").Select(row => row.Element("Value")!.Value));
            else Assert.Equal("mapped", result.Element("Value")!.Value);
            Assert.DoesNotContain("urn:input", rendered, StringComparison.Ordinal);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xslt-first-field");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourceLabel, Exact = true })).ToBeVisibleAsync();
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await reopenedPage.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
            await Expect(reopenedPage.GetByLabel("XSLT source sample for tree hints")).ToHaveValueAsync("");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Designer_ParsedArrayDragSaveReopenAndExecute()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-array-drag-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        var environmentName = "MULSE_BROWSER_MAP_" + Guid.NewGuid().ToString("N");
        const string environmentValue = "env \"value\" \\ path {{config:do-not-expand}}";
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        Environment.SetEnvironmentVariable(environmentName, environmentValue);
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0", "--Mulse:Mapping:AllowedEnvironmentVariables:0", environmentName], "Development", token, database, keyVariable);
            const string storedValue = "literal \"quoted\" \\ path\n{{config:never-expand}}";
            await app.Services.GetRequiredService<Service.Execution.IRuntimeConfigurationStore>().SetConfigValueAsync("browser-stored-value", storedValue, token);
            var original = JsonSerializer.Serialize(new ParsedDataMap(), ParsedDataMapping.JsonOptions);
            var flow = new PipelineDefinition
            {
                Id = "browser-array-drag", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = original, ["custom"] = "preserve" } }],
                Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-array-drag");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor" });
                await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await editor.GetByText("Discover from target sample", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Target structured sample").FillAsync("{\"old\":0}");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover output fields", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Add discovered target paths to this scope", Exact = true })).ToBeEnabledAsync();
                await editor.GetByLabel("Protocol expected output").FillAsync("[{\"lines\":[{\"code\":\"example\",\"blank\":\"\",\"optional\":null,\"runId\":\"example\",\"stored\":\"example\",\"env\":\"example\"}]}]");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover output fields from expected output", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Discovered root output fields from the expected output", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(editor.GetByLabel("Target structured sample")).ToHaveValueAsync("{\"old\":0}");
                await editor.GetByLabel("Protocol parsed sample input").FillAsync("{\"orders\":[{\"id\":\"A\"},{\"id\":\"B\"}]}");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("transient paths across", new() { Exact = false })).ToBeVisibleAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings["mappingJson"]);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add discovered source paths to root", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Mapping sample data")).ToHaveValueAsync("{\"orders\":[{\"id\":\"A\"},{\"id\":\"B\"}]}");
                await Expect(editor.GetByLabel("Parsed-data expected output")).ToHaveValueAsync("[{\"lines\":[{\"code\":\"example\",\"blank\":\"\",\"optional\":null,\"runId\":\"example\",\"stored\":\"example\",\"env\":\"example\"}]}]");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover output fields from expected output", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Discovered root output fields from the expected output", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByLabel("Parsed-data expected output").FillAsync("");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /lines", Exact = true })).ToBeVisibleAsync();
                await editor.GetByLabel("Connection to create").SelectOptionAsync("Array");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /orders", Exact = true })
                    .DragToAsync(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /lines", Exact = true }));
                await Expect(editor.GetByLabel("Connection to create")).ToHaveValueAsync("Field");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /lines", Exact = true })).ToHaveCountAsync(0);
                await editor.GetByLabel("Connection to create").SelectOptionAsync("Array");
                var repeatSource = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /orders", Exact = true });
                await repeatSource.PressAsync("Enter");
                await Expect(repeatSource).ToHaveAttributeAsync("aria-pressed", "true");
                var repeatTarget = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /lines", Exact = true });
                await repeatTarget.PressAsync("Enter");
                await Expect(repeatTarget).ToHaveAttributeAsync("aria-pressed", "true");
                var connectRepeat = editor.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true });
                await Expect(connectRepeat).ToBeEnabledAsync();
                await connectRepeat.PressAsync("Enter");
                await Expect(editor.GetByLabel("Connection to create")).ToHaveValueAsync("Field");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Open selected child scope", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /code", Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /id", Exact = true })
                    .DragToAsync(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /code", Exact = true }));
                var connection = editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /code", Exact = true });
                await Expect(connection).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Back to parent mappings", Exact = true })).ToBeVisibleAsync();
                await Expect(connection).ToHaveCountAsync(0);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToHaveCountAsync(0);
                var sourceField = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /id", Exact = true });
                await sourceField.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(sourceField).ToHaveAttributeAsync("aria-pressed", "true");
                var targetField = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /code", Exact = true });
                await targetField.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(targetField).ToHaveAttributeAsync("aria-pressed", "true");
                var connect = editor.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true });
                await Expect(connect).ToBeEnabledAsync();
                await connect.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(connection).ToBeVisibleAsync();
                await connection.PressAsync("Enter");
                var transforms = editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data connection transforms" });
                await transforms.GetByLabel("Choose parsed-data transform").SelectOptionAsync("lowercase-transform");
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Add selected parsed-data transform", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToContainTextAsync("Lower case");
                await transforms.GetByLabel("Choose parsed-data transform").SelectOptionAsync("trim-transform");
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Add selected parsed-data transform", Exact = true }).ClickAsync();
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Move transform 2 up", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem).First).ToContainTextAsync("Trim");
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Review removing transform 1", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel change", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Review removing transform 1", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(1);
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToContainTextAsync("Lower case");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await connection.ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await connection.ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(1);
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToContainTextAsync("Lower case");
                await transforms.GetByLabel("Parsed-data literal transform text").FillAsync("ID-");
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Add prefix", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);
                await transforms.GetByLabel("Parsed-data literal transform text").FillAsync("!");
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Add suffix", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(3);
                var canvas = editor.GetByRole(AriaRole.Region, new() { Name = "Graphical tree mapping" });
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /blank", Exact = true }).PressAsync("Enter");
                await canvas.GetByRole(AriaRole.Button, new() { Name = "Add constant", Exact = true }).PressAsync("Enter");
                var constant = editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data constant" });
                await Expect(constant).ToContainTextAsync("/blank");
                await constant.GetByLabel("Mapping constant type").SelectOptionAsync("Number");
                await constant.GetByLabel("Mapping constant", new() { Exact = true }).FillAsync("not-a-number");
                await connection.ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /blank", Exact = true }).ClickAsync();
                await Expect(constant.GetByLabel("Mapping constant", new() { Exact = true })).ToHaveValueAsync("not-a-number");
                await Expect(constant.GetByRole(AriaRole.Alert)).ToContainTextAsync("Invalid constant");
                await constant.GetByLabel("Mapping constant", new() { Exact = true }).FillAsync("0");
                await constant.GetByLabel("Mapping constant", new() { Exact = true }).BlurAsync();
                await constant.GetByLabel("Mapping constant type").SelectOptionAsync("Text");
                await constant.GetByRole(AriaRole.Button, new() { Name = "Confirm type change", Exact = true }).ClickAsync();
                await Expect(constant.GetByLabel("Mapping constant", new() { Exact = true })).ToHaveValueAsync("");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /optional", Exact = true }).PressAsync("Enter");
                await canvas.GetByRole(AriaRole.Button, new() { Name = "Add constant", Exact = true }).PressAsync("Enter");
                await Expect(constant).ToContainTextAsync("/optional");
                await Expect(constant.GetByLabel("Mapping constant type")).ToHaveValueAsync("Null");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /runId", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Parsed-data runtime value", new() { Exact = true })).ToBeHiddenAsync();
                await editor.GetByText("Add a runtime value", new() { Exact = true }).PressAsync("Enter");
                await editor.GetByLabel("Parsed-data runtime value", new() { Exact = true }).SelectOptionAsync("execution-id");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add runtime value", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data runtime value" })).ToContainTextAsync("Execution ID");
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings["mappingJson"]);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await editor.GetByLabel("I trust and explicitly allow parser and transform plugins to execute for sample inspection and mapping preview").CheckAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview parsed-data mapping", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("\"code\":\"ID-a!\"");
                await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("\"code\":\"ID-b!\"");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await canvas.GetByText("Find paths and connections", new() { Exact = true }).ClickAsync();
                await canvas.GetByLabel("Find target paths").FillAsync("not-found");
                await editor.GetByText("Create an output", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("New empty output name", new() { Exact = true }).FillAsync("stored-extra");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Choose a value for this output", Exact = true }).ClickAsync();
                await Expect(canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /stored-extra", Exact = true })).ToBeVisibleAsync();
                await editor.GetByText("Add a stored application value", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Stored application value", new() { Exact = true }).SelectOptionAsync("browser-stored-value");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review adding stored value", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "including any secret" })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data stored value" })).ToContainTextAsync("browser-stored-value");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /env", Exact = true }).ClickAsync();
                await editor.GetByText("Add an environment variable", new() { Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Load allowed names", Exact = true }).ClickAsync();
                await editor.GetByLabel("Mapping environment variable", new() { Exact = true }).SelectOptionAsync(environmentName);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review adding environment variable", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "including any secret" })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data stored value" })).ToContainTextAsync(environmentName);
                await canvas.GetByLabel("Find target paths").FillAsync("not-found");
                await editor.GetByLabel("New empty output name", new() { Exact = true }).FillAsync("new/empty");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty text output", Exact = true }).ClickAsync();
                await Expect(canvas.GetByRole(AriaRole.Button, new() { Name = "Select target /new~1empty", Exact = true })).ToBeVisibleAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data constant" })).ToContainTextAsync("/new~1empty");
                await editor.GetByLabel("New empty output name", new() { Exact = true }).FillAsync("empty-list");
                await editor.GetByLabel("New output empty value", new() { Exact = true }).SelectOptionAsync("Array");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty array output", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data constant" }).GetByLabel("Mapping constant type")).ToHaveValueAsync("EmptyArray");
                await editor.GetByLabel("New empty output name", new() { Exact = true }).FillAsync("empty-object");
                await editor.GetByLabel("New output empty value", new() { Exact = true }).SelectOptionAsync("Object");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty object output", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data constant" }).GetByLabel("Mapping constant type")).ToHaveValueAsync("EmptyObject");
                await editor.GetByLabel("New empty output name", new() { Exact = true }).FillAsync("details");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add object and edit its fields", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Mapping scope")).ToContainTextAsync("/details");
                await editor.GetByLabel("New empty output name", new() { Exact = true }).FillAsync("note");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty text output", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Back to parent mappings", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /details", Exact = true }).ClickAsync();
                await editor.GetByText("Tree and connection settings", new() { Exact = true }).ClickAsync();
                var objectConnection = editor.GetByRole(AriaRole.Region, new() { Name = "Field connections" }).Locator(".connection:visible");
                await Expect(objectConnection.GetByLabel("Create an object when input is null")).ToBeCheckedAsync();
                await objectConnection.GetByLabel("Create an object when input is null").UncheckAsync();
                await objectConnection.GetByLabel("Create an object when input is null").CheckAsync();
                await objectConnection.GetByLabel("Mapping input path").FillAsync("/id");
                await objectConnection.GetByLabel("Mapping input path").BlurAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await editor.GetByLabel("Use synthetic text for stored and environment values in this preview").CheckAsync();
                await editor.GetByLabel("Synthetic configured-value text").FillAsync("synthetic-only");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview parsed-data mapping", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("\"stored-extra\":\"synthetic-only\"");
                await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("\"env\":\"synthetic-only\"");
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-array-drag'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0", "--Mulse:Mapping:AllowedEnvironmentVariables:0", environmentName], "Development", token, database, keyVariable);
            var settings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings;
            Assert.Equal("preserve", settings["custom"]);
            Assert.DoesNotContain("example", settings["mappingJson"], StringComparison.Ordinal);
            Assert.DoesNotContain("\"A\"", settings["mappingJson"], StringComparison.Ordinal);
            var savedMap = JsonSerializer.Deserialize<ParsedDataMap>(settings["mappingJson"], ParsedDataMapping.JsonOptions)!;
            Assert.Contains("/stored-extra", Assert.Single(savedMap.Fields).OutputFields);
            Assert.DoesNotContain(storedValue, settings["mappingJson"], StringComparison.Ordinal);
            Assert.DoesNotContain(environmentValue, settings["mappingJson"], StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-only", settings["mappingJson"], StringComparison.Ordinal);
            var resolvedMapping = app.Services.GetRequiredService<Service.ConfigValues.IConfigValueResolver>().Resolve(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id)).Augments[0].Settings["mappingJson"];
            var output = await ParsedDataMapping.MapAsync(resolvedMapping, "{\"orders\":[{\"id\":\"A\"},{\"id\":\"B\"}]}", "Json", token,
                app.Services.GetRequiredService<IModuleInvoker>(), new("test", "parsed-simple-transform", DateTimeOffset.UtcNow));
            using var result = JsonDocument.Parse(output);
            var lines = result.RootElement[0].GetProperty("lines").EnumerateArray().ToArray();
            Assert.Equal(new[] { "ID-a!", "ID-b!" }, lines.Select(line => line.GetProperty("code").GetString()));
            Assert.All(lines, line => { Assert.Equal("", line.GetProperty("blank").GetString()); Assert.Equal(JsonValueKind.Null, line.GetProperty("optional").ValueKind); Assert.Equal("parsed-simple-transform", line.GetProperty("runId").GetString()); Assert.Equal(storedValue, line.GetProperty("stored-extra").GetString()); Assert.Equal(environmentValue, line.GetProperty("env").GetString()); Assert.Equal("", line.GetProperty("new/empty").GetString()); Assert.Equal(0, line.GetProperty("empty-list").GetArrayLength()); Assert.Empty(line.GetProperty("empty-object").EnumerateObject()); Assert.Equal("", line.GetProperty("details").GetProperty("note").GetString()); });
            var nullOutput = await ParsedDataMapping.MapAsync(resolvedMapping, "{\"orders\":[{\"id\":null}]}", "Json", token,
                app.Services.GetRequiredService<IModuleInvoker>(), new("test", "parsed-null-transform", DateTimeOffset.UtcNow));
            using var nullResult = JsonDocument.Parse(nullOutput);
            Assert.Equal("ID-!", nullResult.RootElement[0].GetProperty("lines")[0].GetProperty("code").GetString());
            Assert.Equal("", nullResult.RootElement[0].GetProperty("lines")[0].GetProperty("details").GetProperty("note").GetString());
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-array-drag");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor" });
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await reopenedEditor.GetByText("Discover from target sample", new() { Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("Target structured sample")).ToHaveValueAsync("");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("Mapping sample data")).ToHaveValueAsync("");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /lines", Exact = true }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Open selected child scope", Exact = true }).ClickAsync();
            var reopenedConnection = reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /code", Exact = true });
            await Expect(reopenedConnection).ToBeVisibleAsync();
            await reopenedConnection.ClickAsync();
            var reopenedTransforms = reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data connection transforms" }).GetByRole(AriaRole.Listitem);
            await Expect(reopenedTransforms).ToHaveCountAsync(3);
            await Expect(reopenedTransforms.First).ToContainTextAsync("Lower case");
            await Expect(reopenedTransforms.Nth(1)).ToContainTextAsync("Prefix \"ID-\"");
            await Expect(reopenedTransforms.Last).ToContainTextAsync("Suffix \"!\"");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /blank", Exact = true }).ClickAsync();
            var reopenedConstant = reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data constant" });
            await Expect(reopenedConstant.GetByLabel("Mapping constant type")).ToHaveValueAsync("Text");
            await Expect(reopenedConstant.GetByLabel("Mapping constant", new() { Exact = true })).ToHaveValueAsync("");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /optional", Exact = true }).ClickAsync();
            await Expect(reopenedConstant.GetByLabel("Mapping constant type")).ToHaveValueAsync("Null");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /runId", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data runtime value" })).ToContainTextAsync("Execution ID");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /stored-extra", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data stored value" })).ToContainTextAsync("browser-stored-value");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /env", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data stored value" })).ToContainTextAsync(environmentName);
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /new~1empty", Exact = true }).ClickAsync();
            await Expect(reopenedConstant.GetByLabel("Mapping constant type")).ToHaveValueAsync("Text");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /empty-list", Exact = true }).ClickAsync();
            await Expect(reopenedConstant.GetByLabel("Mapping constant type")).ToHaveValueAsync("EmptyArray");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /empty-object", Exact = true }).ClickAsync();
            await Expect(reopenedConstant.GetByLabel("Mapping constant type")).ToHaveValueAsync("EmptyObject");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /details", Exact = true }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Open selected child scope", Exact = true }).ClickAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /note", Exact = true }).ClickAsync();
            await Expect(reopenedConstant.GetByLabel("Mapping constant", new() { Exact = true })).ToHaveValueAsync("");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            Environment.SetEnvironmentVariable(environmentName, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Designer_ParsedMappingInspectsSelectedUpstreamLane()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-upstream-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var upstream = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { SourcePath = "/id", TargetPath = "/intermediate" }] }, ParsedDataMapping.JsonOptions);
            var downstream = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { SourcePath = "/intermediate", TargetPath = "/result" }] }, ParsedDataMapping.JsonOptions);
            var flow = new PipelineDefinition
            {
                Id = "browser-upstream", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } },
                    new() { Id = "other", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["sourceId"] = "parsed", ["mappingJson"] = upstream } },
                    new() { Module = "parsed-data-map-augment", Settings = new() { ["sourceId"] = "parsed", ["mappingJson"] = downstream } }],
                Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using var context = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var page = await context.NewPageAsync();
            await page.GotoAsync("/designer/browser-upstream");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await page.Locator("#active-xml-map").SelectOptionAsync(new SelectOptionValue { Index = 1 });
            var editor = page.Locator("#mapping-workspace section.parsed-map").Nth(1);
            await Expect(editor).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await editor.GetByLabel("Protocol sample content").SelectOptionAsync("Upstream");
            await editor.GetByLabel("Protocol sample parser").SelectOptionAsync("parsed");
            await editor.GetByLabel("Protocol parsed sample input").FillAsync("{\"id\":\"A\"}");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
            await Expect(editor.GetByRole(AriaRole.Alert)).ToContainTextAsync("AllowTrustedPlugins=true");
            await editor.GetByLabel("I trust and explicitly allow parser and transform plugins to execute for sample inspection and mapping preview").First.CheckAsync();
            await editor.GetByLabel("Protocol sample parser").SelectOptionAsync("other");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
            await Expect(editor.GetByRole(AriaRole.Alert)).ToContainTextAsync("does not match");
            await editor.GetByLabel("Protocol sample parser").SelectOptionAsync("parsed");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
            await Expect(editor.GetByText("transient paths across", new() { Exact = false })).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Preview parsed-data mapping", Exact = true }).ClickAsync();
            await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("\"result\":\"A\"");
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            Assert.Equal(upstream, saved.Augments[0].Settings["mappingJson"]);
            Assert.Equal(downstream, saved.Augments[1].Settings["mappingJson"]);
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task Designer_XmlProtocolSampleHintsCreateNestedMap(bool startEmpty, bool pipeline, bool dispatch)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xml-hints-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var original = startEmpty ? "" : JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2, TargetRoot = "Out" }, JsonSerializerOptions.Web);
            var stageJson = JsonSerializer.Serialize(new[]
            {
                new { module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = original, ["stage-custom"] = "preserve" } },
                new { module = "json-render", settings = new Dictionary<string, string> { ["sibling-custom"] = "preserve" } }
            });
            var choicesJson = JsonSerializer.Serialize(new[]
            {
                new { value = "A", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = original, ["stage-custom"] = "preserve" } },
                new { value = "B", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = original, ["sibling-custom"] = "preserve" } }
            });
            var renderSettings = pipeline ? new Dictionary<string, string> { ["stagesJson"] = stageJson, ["pipeline-custom"] = "preserve" }
                : dispatch ? new Dictionary<string, string> { ["casesJson"] = choicesJson, ["metadataKey"] = "route", ["dispatch-custom"] = "preserve" }
                : new Dictionary<string, string> { ["mappingJson"] = original, ["stage-custom"] = "preserve" };
            var flow = new PipelineDefinition
            {
                Id = "browser-xml-hints", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = pipeline ? "render-pipeline" : dispatch ? "render-dispatch" : "xml-mapping-render", Settings = renderSettings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            string StoredMap(WebApplication host)
            {
                var settings = host.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
                if (dispatch)
                {
                    Assert.Equal("preserve", settings["dispatch-custom"]);
                    using var choices = JsonDocument.Parse(settings["casesJson"]);
                    Assert.Equal("preserve", choices.RootElement[0].GetProperty("settings").GetProperty("stage-custom").GetString());
                    Assert.Equal("preserve", choices.RootElement[1].GetProperty("settings").GetProperty("sibling-custom").GetString());
                    Assert.Equal(original, choices.RootElement[1].GetProperty("settings").GetProperty("mappingJson").GetString());
                    return choices.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString()!;
                }
                if (!pipeline)
                {
                    Assert.Equal("preserve", settings["stage-custom"]);
                    return settings["mappingJson"];
                }
                Assert.Equal("preserve", settings["pipeline-custom"]);
                using var stages = JsonDocument.Parse(settings["stagesJson"]);
                Assert.Equal("preserve", stages.RootElement[0].GetProperty("settings").GetProperty("stage-custom").GetString());
                Assert.Equal("preserve", stages.RootElement[1].GetProperty("settings").GetProperty("sibling-custom").GetString());
                return stages.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString()!;
            }
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using var context = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var page = await context.NewPageAsync();
            await page.GotoAsync("/designer/browser-xml-hints");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch)
            {
                var choiceViews = page.GetByRole(AriaRole.Group, new() { Name = "Renderer choice mapping views" });
                await choiceViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await page.GetByLabel("Choice protocol input").FillAsync("<In><Header><Id>42</Id></Header></In>");
                await choiceViews.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            }
            if (pipeline)
            {
                var pipelineViews = page.GetByRole(AriaRole.Group, new() { Name = "Renderer pipeline mapping views" });
                await pipelineViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await page.GetByLabel("Pipeline protocol input").FillAsync("<In><Header><Id>42</Id></Header></In>");
                await pipelineViews.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await page.GetByLabel("Use multiple ordered XML inputs for production preview").CheckAsync();
                await pipelineViews.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
            }
            var editor = page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" });
            await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            if (pipeline)
            {
                var sample = editor.GetByLabel("Protocol XML test input");
                await Expect(sample).ToHaveValueAsync("");
                var copy = editor.GetByRole(AriaRole.Button, new() { Name = "Copy pipeline input sample", Exact = true });
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("");
                await Expect(editor.GetByText("multiple-input fixtures cannot be copied", new() { Exact = false })).ToBeVisibleAsync();
                var pipelineViews = page.GetByRole(AriaRole.Group, new() { Name = "Renderer pipeline mapping views" });
                await pipelineViews.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await page.GetByLabel("Use multiple ordered XML inputs for production preview").UncheckAsync();
                await pipelineViews.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("<In><Header><Id>42</Id></Header></In>");
                await sample.FillAsync("<Local/>");
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("<Local/>");
                await Expect(editor.GetByText("Clear the stage input first", new() { Exact = false })).ToBeVisibleAsync();
                await sample.FillAsync("");
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("<In><Header><Id>42</Id></Header></In>");
            }
            else if (dispatch)
            {
                var sample = editor.GetByLabel("Protocol XML test input");
                await Expect(sample).ToHaveValueAsync("");
                var copy = editor.GetByRole(AriaRole.Button, new() { Name = "Copy choice input sample", Exact = true });
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("<In><Header><Id>42</Id></Header></In>");
                await sample.FillAsync("<Local/>");
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("<Local/>");
                await Expect(editor.GetByText("Clear the choice input first", new() { Exact = false })).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice B", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Editing map for choice: B", new() { Exact = true })).ToBeVisibleAsync();
                var sibling = page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" });
                await sibling.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await Expect(sibling.GetByLabel("Protocol XML test input")).ToHaveValueAsync("");
                await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Editing map for choice: A", new() { Exact = true })).ToBeVisibleAsync();
                await Expect(sample).ToHaveValueAsync("<Local/>");
                await sample.FillAsync("");
                await copy.ClickAsync();
                await Expect(sample).ToHaveValueAsync("<In><Header><Id>42</Id></Header></In>");
            }
            else await editor.GetByLabel("Protocol XML test input").FillAsync("<In><Header><Id>42</Id></Header></In>");
            await editor.GetByLabel("Protocol XML expected output").FillAsync("<Out><Header><Number>42</Number></Header></Out>");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Discover target fields from expected XML", Exact = true }).ClickAsync();
            await Expect(editor.GetByText("Target sample hints are available in Design", new() { Exact = false })).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
            await Expect(editor.GetByLabel("XML mapping definition JSON")).ToHaveValueAsync(original);
            await Expect(editor.GetByText("Format: JSON", new() { Exact = true })).ToBeVisibleAsync();
            if (!startEmpty)
            {
                var download = await page.RunAndWaitForDownloadAsync(() => editor.GetByRole(AriaRole.Button, new() { Name = "Download JSON", Exact = true }).ClickAsync());
                Assert.Equal("mapping.json", download.SuggestedFilename);
                await using var stream = await download.CreateReadStreamAsync();
                using var reader = new StreamReader(stream!);
                Assert.Equal(original, await reader.ReadToEndAsync(token));
            }
            Assert.Equal(original, StoredMap(app));
            await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await editor.GetByLabel("Protocol XML test input").FillAsync("<broken");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input", Exact = true }).ClickAsync();
            await Expect(editor.GetByRole(AriaRole.Alert)).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
            if (startEmpty)
            {
                var start = editor.GetByRole(AriaRole.Button, new() { Name = "Start new XML map", Exact = true });
                await start.PressAsync("Enter");
                Assert.Equal(original, StoredMap(app));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(start).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
            }
            var source = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /In/Header/Id", Exact = true });
            var target = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/Number", Exact = true });
            await Expect(source).ToBeVisibleAsync();
            await source.DragToAsync(target);
            var connection = editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Number", Exact = true });
            await Expect(connection).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
            await Expect(connection).ToHaveCountAsync(0);
            await Expect(source).ToBeVisibleAsync();
            await Expect(target).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
            await Expect(connection).ToBeVisibleAsync();
            await Expect(source).ToBeVisibleAsync();
            await Expect(target).ToBeVisibleAsync();
            if (startEmpty)
            {
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToHaveCountAsync(0);
                await source.PressAsync("Enter");
                await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                await target.PressAsync("Enter");
                await Expect(target).ToHaveAttributeAsync("aria-pressed", "true");
                var connect = editor.GetByRole(AriaRole.Button, new() { Name = "Connect fields", Exact = true });
                await Expect(connect).ToBeEnabledAsync();
                await connect.PressAsync("Enter");
                await Expect(connection).ToBeVisibleAsync();
            }
            await connection.PressAsync("Enter");
            var transforms = editor.GetByRole(AriaRole.Region, new() { Name = "Selected XML connection transforms" });
            await transforms.GetByLabel("Choose XML transform").SelectOptionAsync("Prefix");
            await transforms.GetByRole(AriaRole.Button, new() { Name = "Add selected transform", Exact = true }).ClickAsync();
            await Expect(transforms.GetByLabel("Transform 1 for Header/Number", new() { Exact = true })).ToHaveValueAsync("Prefix");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
            await connection.PressAsync("Enter");
            await Expect(transforms.GetByLabel("Transform 1 for Header/Number", new() { Exact = true })).ToHaveCountAsync(0);
            var redoTransform = editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true });
            await redoTransform.ClickAsync();
            await Expect(redoTransform).ToBeDisabledAsync();
            await connection.PressAsync("Enter");
            var prefix = transforms.GetByLabel("Transform 1 text for Header/Number");
            await prefix.FillAsync("ID-");
            await prefix.BlurAsync();
            await editor.GetByText("Name an XML output without a target schema", new() { Exact = true }).ClickAsync();
            await editor.GetByText("Enter a full output path instead", new() { Exact = true }).ClickAsync();
            await editor.GetByLabel("Manual XML output for value").FillAsync("Header/Blank");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Select output for a value", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Add constant to selected target", Exact = true }).ClickAsync();
            await Expect(editor.GetByLabel("Selected XML constant text")).ToHaveValueAsync("");
            await editor.GetByLabel("Manual XML output for value").FillAsync("Header/Copy");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Select output for a value", Exact = true }).ClickAsync();
            await Expect(editor.GetByText("Target: /Out/Header/Copy", new() { Exact = true })).ToBeVisibleAsync();
            await source.PressAsync("Enter");
            await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
            var connectNamed = editor.GetByRole(AriaRole.Button, new() { Name = "Connect fields", Exact = true });
            await Expect(connectNamed).ToBeEnabledAsync();
            await connectNamed.PressAsync("Enter");
            await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Copy", Exact = true })).ToBeVisibleAsync();
            await editor.GetByLabel("XML output parent").SelectOptionAsync("Header");
            await editor.GetByLabel("New XML output name").FillAsync("EmptyBox");
            await editor.GetByLabel("XML output action").SelectOptionAsync("Container");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty container", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/EmptyBox", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Review removing empty-container marker", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel change", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Review removing empty-container marker", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
            await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/EmptyBox", Exact = true })).ToBeVisibleAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await editor.GetByLabel("Protocol XML test input").FillAsync("<In><Header><Id>42</Id></Header></In>");
            await editor.GetByLabel("Protocol XML expected output").FillAsync("<Out><Header><Number>ID-42</Number><Blank/><Copy>42</Copy><EmptyBox/></Header></Out>");
            await editor.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
            await editor.GetByRole(AriaRole.Button, new() { Name = "Preview XML mapping", Exact = true }).ClickAsync();
            await Expect(editor.GetByText("Expected XML matches.", new() { Exact = true })).ToBeVisibleAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
            await Expect(page.GetByText("Saved flow 'browser-xml-hints'", new() { Exact = false })).ToBeVisibleAsync();
            var saved = StoredMap(app);
            var output = new XmlMappingEngine(saved).Transform("<In><Header><Id>42</Id></Header></In>", token);
            Assert.Equal("ID-42", XDocument.Parse(output).Root!.Element("Header")!.Element("Number")!.Value);
            Assert.Equal("", XDocument.Parse(output).Root!.Element("Header")!.Element("Blank")!.Value);
            Assert.Equal("42", XDocument.Parse(output).Root!.Element("Header")!.Element("Copy")!.Value);
            Assert.Empty(XDocument.Parse(output).Root!.Element("Header")!.Element("EmptyBox")!.Nodes());
            await context.CloseAsync();
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var reopenedMap = StoredMap(app);
            Assert.Equal(saved, reopenedMap);
            Assert.Equal(output, new XmlMappingEngine(reopenedMap).Transform("<In><Header><Id>42</Id></Header></In>", token));
            if (dispatch)
            {
                var savedSettings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
                var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<In><Header><Id>42</Id></Header></In>"), "application/xml", new Dictionary<string, string> { ["route"] = "A", ["marker"] = "retained" })]);
                var result = await new Mulse.Modules.BuiltIn.Render.RenderDispatchModule(app.Services.GetRequiredService<IRenderModuleInvoker>()).RenderAsync(
                    new("test", "xml-choice-hints", DateTimeOffset.UtcNow), batch, new() { Module = "render-dispatch", Settings = savedSettings }, token);
                var payload = Assert.Single(result.Payloads);
                Assert.Equal("ID-42", XDocument.Parse(payload.GetText()).Root!.Element("Header")!.Element("Number")!.Value);
                Assert.Equal("retained", payload.Metadata["marker"]);
            }
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xml-hints");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" });
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
            var reopenedConnection = reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Number", Exact = true });
            await Expect(reopenedConnection).ToBeVisibleAsync();
            await reopenedConnection.PressAsync("Enter");
            await Expect(reopenedEditor.GetByLabel("Transform 1 text for Header/Number")).ToHaveValueAsync("ID-");
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Blank", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("Selected XML constant text")).ToHaveValueAsync("");
            await Expect(reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Copy", Exact = true })).ToBeVisibleAsync();
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("Protocol XML test input")).ToHaveValueAsync("");
            await Expect(reopenedEditor.GetByLabel("Protocol XML expected output")).ToHaveValueAsync("");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Designer_XmlNestedDragPersistsAcrossHostRestartAndExecutes()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xml-drag-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            const string source = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Header"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string target = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Header"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/><xs:element name="Note" type="xs:string"/><xs:element name="Empty" type="xs:string"/><xs:element name="Created" type="xs:string"/><xs:element name="Execution" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            var original = JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2, TargetRoot = "Out", SourceSchemas = [source], TargetSchemas = [target], ValidateSource = false, ValidateTarget = false }, JsonSerializerOptions.Web);
            var flow = new PipelineDefinition
            {
                Id = "browser-xml-drag", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = original, ["custom"] = "preserve" } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xml-drag");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var unified = page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor" });
                await unified.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await unified.GetByLabel("Protocol XML test input").FillAsync("<In><Other/></In>");
                await unified.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input", Exact = true }).ClickAsync();
                await Expect(unified.GetByRole(AriaRole.Alert)).ToContainTextAsync("XSD takes precedence");
                await unified.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
                var sourceNode = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /In/Header/Id", Exact = true });
                var targetNode = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/Number", Exact = true });
                await Expect(sourceNode).ToBeVisibleAsync();
                await sourceNode.DragToAsync(targetNode);
                var connection = editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Number", Exact = true });
                await Expect(connection).ToBeVisibleAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["mappingJson"]);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToHaveCountAsync(0);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToBeVisibleAsync();
                var noteTarget = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/Note", Exact = true });
                await noteTarget.PressAsync("Enter");
                await Expect(noteTarget).ToHaveAttributeAsync("aria-pressed", "true");
                var addConstant = editor.GetByRole(AriaRole.Button, new() { Name = "Add constant to selected target", Exact = true });
                await Expect(addConstant).ToBeEnabledAsync();
                await addConstant.PressAsync("Enter");
                var value = editor.GetByLabel("Selected XML constant text");
                await value.FillAsync("fixed & ready");
                await value.BlurAsync();
                var emptyTarget = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/Empty", Exact = true });
                await emptyTarget.PressAsync("Enter");
                await Expect(emptyTarget).ToHaveAttributeAsync("aria-pressed", "true");
                await Expect(addConstant).ToBeEnabledAsync();
                await addConstant.PressAsync("Enter");
                await Expect(value).ToHaveValueAsync("");
                var createdTarget = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/Created", Exact = true });
                await createdTarget.PressAsync("Enter");
                await Expect(createdTarget).ToHaveAttributeAsync("aria-pressed", "true");
                await Expect(editor.GetByLabel("XML runtime value")).ToBeHiddenAsync();
                await editor.GetByText("Add a runtime value", new() { Exact = true }).PressAsync("Enter");
                await editor.GetByLabel("XML runtime value").SelectOptionAsync("UtcDateTime");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add runtime value to selected target", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected XML runtime value" })).ToContainTextAsync("Current date and time (UTC)");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Header/Execution", Exact = true }).PressAsync("Enter");
                await editor.GetByText("Add a runtime value", new() { Exact = true }).PressAsync("Enter");
                await editor.GetByLabel("XML runtime value", new() { Exact = true }).SelectOptionAsync("ExecutionId");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add runtime value to selected target", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Selected XML runtime value" })).ToContainTextAsync("Execution ID");
                await unified.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await unified.GetByLabel("Protocol XML test input").FillAsync("<In><Header><Id>42</Id></Header></In>");
                await unified.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await Expect(unified.GetByText("Flow and execution values use a synthetic context.", new() { Exact = false })).ToBeVisibleAsync();
                await unified.GetByRole(AriaRole.Button, new() { Name = "Preview XML mapping", Exact = true }).ClickAsync();
                var previewOutput = unified.Locator("pre").First;
                await Expect(previewOutput).ToContainTextAsync("<Execution>");
                var previewExecution = XDocument.Parse((await previewOutput.TextContentAsync())!).Root!.Element("Header")!.Element("Execution")!.Value;
                Assert.True(Guid.TryParseExact(previewExecution, "N", out _));
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xml-drag'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var settings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", settings["custom"]);
            var output = new XmlMappingEngine(settings["mappingJson"], timeProvider: null, allowStubs: false, executionContext: new("browser-flow", "browser-execution", DateTimeOffset.UnixEpoch)).Transform("<In><Header><Id>42</Id></Header></In>", token);
            var header = XDocument.Parse(output).Root!.Element("Header")!;
            Assert.Equal("browser-execution", header.Element("Execution")!.Value);
            Assert.Equal("42", header.Element("Number")!.Value);
            Assert.Equal("fixed & ready", header.Element("Note")!.Value);
            Assert.Equal("", header.Element("Empty")!.Value);
            var timestamp = header.Element("Created")!.Value;
            Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", timestamp);
            Assert.True(DateTimeOffset.TryParse(timestamp, out var created));
            Assert.InRange((DateTimeOffset.UtcNow - created).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(2));
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xml-drag");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Number", Exact = true })).ToBeVisibleAsync();
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Note", Exact = true }).PressAsync("Enter");
            await Expect(reopenedPage.GetByLabel("Selected XML constant text")).ToHaveValueAsync("fixed & ready");
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Created", Exact = true }).PressAsync("Enter");
            await Expect(reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Selected XML runtime value" })).ToContainTextAsync("Current date and time (UTC)");
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Header/Execution", Exact = true }).PressAsync("Enter");
            await Expect(reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Selected XML runtime value" })).ToContainTextAsync("Execution ID");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Designer_XmlNestedRepeatsDragSaveReopenAndExecute()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-repeat-drag-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Root"><xs:complexType><xs:sequence><xs:element name="Title" type="xs:string"/><xs:element name="Rows" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Items" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Note" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            var original = JsonSerializer.Serialize(new XmlMappingDefinition { Version = 2, TargetRoot = "Output", SourceSchemas = [schema], TargetSchemas = [schema], ValidateSource = false, ValidateTarget = false }, JsonSerializerOptions.Web);
            var flow = new PipelineDefinition
            {
                Id = "browser-xml-repeats", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = original, ["custom"] = "preserve" } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xml-repeats");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
                async Task Drag(string path)
                {
                    var source = editor.GetByRole(AriaRole.Button, new() { Name = "Select source " + path, Exact = true });
                    var target = editor.GetByRole(AriaRole.Button, new() { Name = "Select target " + path, Exact = true });
                    await source.DragToAsync(target);
                }
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select source /Root/Rows", Exact = true })).ToBeVisibleAsync();
                await Drag("/Root/Rows");
                await Expect(editor.GetByText("target root changes from Output to Root", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML repeat /Root/Rows", Exact = true })).ToHaveCountAsync(0);
                await Drag("/Root/Rows");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML repeat /Root/Rows", Exact = true })).ToBeVisibleAsync();
                await Drag("/Root/Title");
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Root/Title", Exact = true })).ToBeVisibleAsync();
                await Drag("/Root/Rows/Id");
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Root/Rows/Id", Exact = true })).ToBeVisibleAsync();
                var noteTarget = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Root/Rows/Items/Note", Exact = true });
                var addConstant = editor.GetByRole(AriaRole.Button, new() { Name = "Add constant to selected target", Exact = true });
                await noteTarget.ClickAsync();
                await Expect(noteTarget).ToHaveAttributeAsync("aria-pressed", "true");
                await Expect(addConstant).ToBeDisabledAsync();
                await Expect(editor.GetByText("To add a constant here, first configure each repeating target ancestor.", new() { Exact = false })).ToBeVisibleAsync();
                await Drag("/Root/Rows/Items");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML repeat /Root/Rows/Items", Exact = true })).ToBeVisibleAsync();
                await Drag("/Root/Rows/Items/Value");
                var nestedField = editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Root/Rows/Items/Value", Exact = true });
                await Expect(nestedField).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(nestedField).ToHaveCountAsync(0);
                var sourceField = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /Root/Rows/Items/Value", Exact = true });
                await sourceField.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(sourceField).ToHaveAttributeAsync("aria-pressed", "true");
                var targetField = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Root/Rows/Items/Value", Exact = true });
                await targetField.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(targetField).ToHaveAttributeAsync("aria-pressed", "true");
                var connect = editor.GetByRole(AriaRole.Button, new() { Name = "Connect fields", Exact = true });
                await Expect(connect).ToBeEnabledAsync();
                await connect.FocusAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(nestedField).ToBeVisibleAsync();
                await nestedField.PressAsync("Enter");
                var transforms = editor.GetByRole(AriaRole.Region, new() { Name = "Selected XML connection transforms" });
                await transforms.GetByLabel("Choose XML transform").SelectOptionAsync("LowercaseAscii");
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Add selected transform", Exact = true }).ClickAsync();
                await Expect(transforms.GetByLabel("Transform 1 for Rows/Items/Value", new() { Exact = true })).ToHaveValueAsync("LowercaseAscii");
                await noteTarget.ClickAsync();
                await Expect(addConstant).ToBeEnabledAsync();
                await Expect(editor.GetByText("This output is inside configured repeats. A constant is written once per corresponding item.", new() { Exact = true })).ToBeVisibleAsync();
                await addConstant.ClickAsync();
                var constant = editor.GetByLabel("Selected XML constant text");
                await constant.FillAsync("fixed");
                await constant.BlurAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["mappingJson"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xml-repeats'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var settings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", settings["custom"]);
            var output = new XmlMappingEngine(settings["mappingJson"]).Transform("<Root><Title>T</Title><Rows><Id>1</Id><Items><Value>A</Value></Items><Items><Value>B</Value></Items></Rows><Rows><Id>2</Id><Items><Value>C</Value></Items></Rows></Root>", token);
            var result = XDocument.Parse(output).Root!;
            Assert.Equal("T", result.Element("Title")!.Value);
            var rows = result.Elements("Rows").ToArray();
            Assert.Equal(new[] { "1", "2" }, rows.Select(row => row.Element("Id")!.Value));
            Assert.Equal(new[] { "a", "b" }, rows[0].Elements("Items").Select(item => item.Element("Value")!.Value));
            Assert.Equal("c", Assert.Single(rows[1].Elements("Items")).Element("Value")!.Value);
            Assert.All(rows.SelectMany(row => row.Elements("Items")), item => Assert.Equal("fixed", item.Element("Note")!.Value));
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xml-repeats");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Root/Rows/Items/Value", Exact = true })).ToBeVisibleAsync();
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Root/Rows/Items/Note", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByLabel("Selected XML constant text")).ToHaveValueAsync("fixed");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task Designer_JoinMappingPersistsAcrossHostRestartAndExecutes()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-join-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            const string original = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"label\",\"targetField\":\"oldLeft\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"label\",\"targetField\":\"rightLabel\"}]";
            const string keys = "[{\"leftPath\":\"id\",\"rightPath\":\"id\"},{\"leftPath\":\"sku\",\"rightPath\":\"sku\"}]";
            var settings = new Dictionary<string, string> { ["leftSourceId"] = "left", ["rightSourceId"] = "right", ["joinKind"] = "Full", ["resultCardinality"] = "FanOut", ["joinKeysJson"] = keys, ["mappingJson"] = original, ["custom"] = "preserve" };
            var flow = new PipelineDefinition
            {
                Id = "browser-join", Enabled = false,
                Fetches = [new() { Id = "left-fetch", Fetch = new() { Module = "file-system-fetch" } }, new() { Id = "right-fetch", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "left", FetchNodeIds = ["left-fetch"], Parse = new() { Module = "json-parse" } }, new() { Id = "right", FetchNodeIds = ["right-fetch"], Parse = new() { Module = "json-parse" } }],
                Augments = [new() { Module = "multi-source-join-map-augment", Settings = settings }],
                Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, TestContext.Current.CancellationToken);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-join");
                await Expect(page.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Edit field mappings for", Exact = false }).ClickAsync();
                var views = page.GetByRole(AriaRole.Group, new() { Name = "Join mapping views" });
                await views.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                var setup = page.GetByLabel("Join input setup");
                await Expect(setup.GetByLabel("Left source", new() { Exact = true })).ToHaveValueAsync("left");
                await Expect(setup.GetByLabel("Right source *", new() { Exact = true })).ToHaveValueAsync("right");
                await Expect(setup.GetByLabel("Result cardinality", new() { Exact = true })).ToHaveValueAsync("FanOut");
                await setup.GetByText("Join kind", new() { Exact = true }).ClickAsync();
                await Expect(setup.GetByLabel("Join kind", new() { Exact = true })).ToBeFocusedAsync();
                await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                var graphical = page.GetByLabel("Graphical join mapping view");
                await Expect(graphical.GetByLabel("Mapping source kind").First).ToHaveValueAsync("Left");
                await Expect(graphical.GetByLabel("Mapping condition").First).ToHaveValueAsync("Always");
                await Expect(graphical.GetByRole(AriaRole.Button, new() { Name = "Remove join key" })).ToHaveCountAsync(2);
                await Expect(graphical.GetByRole(AriaRole.Button, new() { Name = "Remove mapping" })).ToHaveCountAsync(2);
                var target = graphical.GetByLabel("Mapping target field").First;
                await target.FillAsync("leftLabel");
                await target.BlurAsync();
                await Expect(target).ToHaveValueAsync("leftLabel");
                await page.GetByRole(AriaRole.Button, new() { Name = "Undo", Exact = true }).ClickAsync();
                await Expect(target).ToHaveValueAsync("oldLeft");
                await page.GetByRole(AriaRole.Button, new() { Name = "Redo", Exact = true }).ClickAsync();
                await Expect(target).ToHaveValueAsync("leftLabel");
                await target.FocusAsync();
                await target.PressAsync("End");
                await target.PressSequentiallyAsync("XYZ");
                await views.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
                await Expect(page.GetByLabel("Join field mappings JSON", new() { Exact = true })).ToHaveValueAsync(new System.Text.RegularExpressions.Regex("leftLabelXYZ"));
                await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await Expect(graphical).ToBeVisibleAsync();
                await Expect(target).ToHaveValueAsync("leftLabelXYZ");
                var sourcePath = graphical.GetByLabel("Mapping source path").First;
                await sourcePath.FocusAsync();
                await sourcePath.PressAsync("End");
                await sourcePath.PressSequentiallyAsync("XYZ");
                await sourcePath.BlurAsync();
                await Expect(sourcePath).ToHaveValueAsync("labelXYZ");
                await sourcePath.FillAsync("label");
                await sourcePath.BlurAsync();
                var leftKey = graphical.GetByLabel("Left join path").First;
                await leftKey.FocusAsync();
                await leftKey.PressAsync("End");
                await leftKey.PressSequentiallyAsync("XYZ");
                await leftKey.BlurAsync();
                await Expect(leftKey).ToHaveValueAsync("idXYZ");
                await leftKey.FillAsync("id");
                await leftKey.BlurAsync();
                await views.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
                var sourceMappings = page.GetByLabel("Join field mappings JSON");
                var sourceJson = await sourceMappings.InputValueAsync();
                await sourceMappings.FillAsync("[");
                await sourceMappings.BlurAsync();
                await Expect(page.GetByLabel("Join mapping source view").GetByRole(AriaRole.Alert)).ToContainTextAsync("repair the definition");
                await Expect(sourceMappings).ToHaveValueAsync("[");
                await sourceMappings.FillAsync(sourceJson.Replace("leftLabelXYZ", "sourceEdited", StringComparison.Ordinal));
                await sourceMappings.BlurAsync();
                await Expect(page.GetByLabel("Join mapping source view").GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
                await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await Expect(target).ToHaveValueAsync("sourceEdited");
                await target.FillAsync("leftLabelXYZ");
                await target.BlurAsync();
                await views.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                var fixtures = page.GetByLabel("Join mapping fixtures and test");
                await fixtures.GetByLabel("Join left synthetic JSON").FillAsync("[{\"id\":1,\"sku\":\"A\",\"label\":\"L\"}]");
                await fixtures.GetByLabel("Join right synthetic JSON").FillAsync("[{\"id\":1,\"sku\":\"A\",\"label\":\"R\"}]");
                await views.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await Expect(fixtures.GetByLabel("Join left synthetic JSON")).ToHaveValueAsync("[{\"id\":1,\"sku\":\"A\",\"label\":\"L\"}]");
                await fixtures.GetByRole(AriaRole.Button, new() { Name = "Preview actual join backend" }).ClickAsync();
                await Expect(fixtures.GetByText("matched pairs: 1", new() { Exact = false })).ToBeVisibleAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings["mappingJson"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-join'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings;
            Assert.Equal("preserve", saved["custom"]);
            Assert.Equal(keys, saved["joinKeysJson"]);
            Assert.Equal("left", saved["leftSourceId"]);
            Assert.Equal("right", saved["rightSourceId"]);
            Assert.Equal("Full", saved["joinKind"]);
            using (var definition = JsonDocument.Parse(saved["mappingJson"]))
                Assert.Equal(new[] { "leftLabelXYZ", "rightLabel" }, definition.RootElement.EnumerateArray().Select(row => row.GetProperty("targetField").GetString()));
            var input = new IntegrationBatch([
                new("left.json", BinaryData.FromString("[{\"id\":1,\"sku\":\"A\",\"label\":\"L\"}]"), "application/json", new Dictionary<string, string> { ["sourceId"] = "left" }),
                new("right.json", BinaryData.FromString("[{\"id\":1,\"sku\":\"A\",\"label\":\"R\"}]"), "application/json", new Dictionary<string, string> { ["sourceId"] = "right" })]);
            var join = new Mulse.Modules.Workflow.MultiSourceJoinMapAugmentModule(app.Services.GetRequiredService<IModuleInvoker>());
            var output = await join.AugmentAsync(new("test", "join-browser", DateTimeOffset.UtcNow), input, new() { Module = "multi-source-join-map-augment", Settings = saved }, TestContext.Current.CancellationToken);
            using (var result = JsonDocument.Parse(Assert.Single(output.Payloads).GetText()))
            {
                Assert.Equal("L", result.RootElement.GetProperty("leftLabelXYZ").GetString());
                Assert.Equal("R", result.RootElement.GetProperty("rightLabel").GetString());
            }
            await using var reopenedContext = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopened = await reopenedContext.NewPageAsync();
            await reopened.GotoAsync("/designer/browser-join");
            await Expect(reopened.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
            await reopened.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await reopened.GetByRole(AriaRole.Button, new() { Name = "Edit field mappings for", Exact = false }).ClickAsync();
            await Expect(reopened.GetByLabel("Graphical join mapping view").GetByLabel("Mapping target field").First).ToHaveValueAsync("leftLabelXYZ");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, TestContext.Current.CancellationToken);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private static Dictionary<string, string> MapSettings(PipelineDefinition flow, bool native, bool pipeline, bool dispatch, bool odx, bool odxSend)
    {
        if (odxSend) return new(OdxSendBindings.Read(flow.Augments[0].Settings["sendsJson"])[0].Pipeline[0].Settings, StringComparer.OrdinalIgnoreCase);
        var settings = native ? JsonSerializer.Deserialize<NativeFlowEditorModel>(flow.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!.Nodes[0].Settings
            : odx ? flow.Augments[0].Settings : flow.Deliveries[0].Render.Settings;
        if (dispatch || odx) settings = new(RenderDispatchDefinition.Read(settings["casesJson"])[0].Settings, StringComparer.OrdinalIgnoreCase);
        return pipeline ? new Dictionary<string, string>(RenderPipelineDefinition.Read(settings["stagesJson"])[0].Settings, StringComparer.OrdinalIgnoreCase) : settings;
    }

    private static string OdxSource()
    {
        const string xml = """
            <?xml version='1.0'?>
            <MetaModel xmlns='http://schemas.microsoft.com/BizTalk/2003/DesignerData'>
              <Element Type='ServiceDeclaration'><Property Name='Name' Value='Scratch'/><Element Type='ServiceBody'>
                <Element Type='Transform'><Property Name='Name' Value='Billing transform'/><Property Name='ClassName' Value='Demo.BillingMap'/>
                  <Element Type='MessagePartRef' ParentLink='Transform_InputMessagePartRef'><Property Name='MessageRef' Value='second-message'/></Element>
                  <Element Type='MessagePartRef' ParentLink='Transform_InputMessagePartRef'><Property Name='MessageRef' Value='first-message'/></Element>
                  <Element Type='MessagePartRef' ParentLink='Transform_OutputMessagePartRef'><Property Name='MessageRef' Value='result'/></Element>
                </Element>
                <Element Type='Send'><Property Name='Name' Value='Output'/><Property Name='PortName' Value='out'/><Property Name='MessageName' Value='result'/></Element>
              </Element></Element>
            </MetaModel>
            """;
        return JsonSerializer.Serialize(OdxProgramReader.Read(xml), JsonSerializerOptions.Web);
    }

    private static string Address(WebApplication app)
        => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
}
