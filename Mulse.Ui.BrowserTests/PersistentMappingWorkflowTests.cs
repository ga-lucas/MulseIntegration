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
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(false, true, true, false, false)]
    [InlineData(false, true, false, true, false)]
    [InlineData(false, true, false, true, true)]
    public async Task Designer_ReviewedConnectionPersistsAcrossHostRestart(bool native, bool pipeline, bool dispatch, bool odx, bool odxSend)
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
            const string original = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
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
                await page.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
                await page.Locator("[aria-label^='Source XPath for empty output']").FillAsync("/Input/Value");
                await page.GetByRole(AriaRole.Button, new() { Name = "Review manual connection", Exact = true }).ClickAsync();
                await page.GetByLabel("XSLT proposal comparison input").FillAsync("<Input><Value>persisted</Value></Input>");
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("persisted");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch, odx, odxSend)["xsltText"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Graphical", Exact = true }).Last.ClickAsync();
                var graphical = page.GetByLabel("Graphical mapping view");
                await Expect(graphical.GetByText("Applied to this editor draft only", new() { Exact = false })).ToBeVisibleAsync();
                await graphical.GetByRole(AriaRole.Button, new() { Name = "Undo last visual XSLT apply", Exact = true }).ClickAsync();
                await Expect(graphical.GetByText("Restored the original stylesheet in this draft", new() { Exact = false })).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
                await page.Locator("[aria-label^='Source XPath for empty output']").FillAsync("/Input/Value");
                await page.GetByRole(AriaRole.Button, new() { Name = "Review manual connection", Exact = true }).ClickAsync();
                await page.GetByLabel("XSLT proposal comparison input").FillAsync("<Input><Value>persisted</Value></Input>");
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("persisted");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch, odx, odxSend)["xsltText"]);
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
            Assert.Contains("/Input/Value", settings["xsltText"]);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Value>reopened</Value></Input>"), "application/xml", new Dictionary<string, string>())]);
            var result = await new XsltRenderModule().RenderAsync(new("test", "persistent-browser", DateTimeOffset.UtcNow), batch,
                new() { Module = "xslt-render", Settings = settings }, TestContext.Current.CancellationToken);
            Assert.Equal("reopened", XDocument.Parse(Assert.Single(result.Payloads).GetText()).Root!.Element("Value")!.Value);
            await using var reopenedContext = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopenedContext.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-persistent-map");
            await Expect(reopenedPage.GetByRole(AriaRole.Textbox, new() { Name = "Flow ID", Exact = true })).ToHaveValueAsync(flow.Id);
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (dispatch || odx && !odxSend) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
            await Expect(reopenedPage.Locator("[aria-label^='Canvas XSLT field']")).ToHaveValueAsync("/Input/Value");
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
                await editor.GetByText("Prime XSLT mapping with source and target XSDs").ClickAsync();
                ILocator Button(string name) => editor.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
                async Task ReviewAndApplyAsync()
                {
                    await editor.GetByLabel("XSLT proposal comparison input").FillAsync("<Input/>");
                    await Button("Compare original and proposed output").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToBeVisibleAsync();
                    await editor.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                    await Button("Apply proposed XSLT to this map").ClickAsync();
                    await Expect(editor.GetByRole(AriaRole.Status).Filter(new() { HasText = "Applied to this editor draft only" })).ToBeVisibleAsync();
                    await Button("Graphical").Last.ClickAsync();
                }
                await Button("Find insertion parents").ClickAsync();
                await editor.GetByLabel("Insertion parent").SelectOptionAsync(new SelectOptionValue { Label = $"Line 1: {parentPath}" });
                await editor.GetByLabel("XSLT new element name").FillAsync("Extra");
                await Button("Propose empty element").ClickAsync();
                await ReviewAndApplyAsync();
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
                await editor.GetByRole(AriaRole.Button, new() { Name = "XSLT", Exact = true }).ClickAsync();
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
            await reopenedEditor.GetByRole(AriaRole.Button, new() { Name = "XSLT", Exact = true }).ClickAsync();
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
            var parsedMap = new ParsedDataMap { InputFields = ["/id"], OutputFields = ["/old"], Fields = [new() { SourcePath = "/id", TargetPath = "/old" }] };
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
                if (dispatch || odx && !odxSend) await page.GetByRole(AriaRole.Button, new() { Name = $"Edit map for choice {choiceName}", Exact = true }).ClickAsync();
                if (parsed)
                {
                    var editor = page.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor" });
                    await editor.GetByLabel("New target path").FillAsync("/invoice");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Add target path", Exact = true }).ClickAsync();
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
                }
                else
                {
                    var editor = page.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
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
                var output = await ParsedDataMapping.MapAsync(settings["mappingJson"], "[{\"id\":\"42\"}]", "Json", TestContext.Current.CancellationToken);
                using var result = JsonDocument.Parse(output);
                Assert.Equal("42", result.RootElement[0].GetProperty("old").GetString());
                Assert.Equal("42", result.RootElement[0].GetProperty("invoice").GetString());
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
                await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select connection to /invoice", Exact = true })).ToBeVisibleAsync();
            else
            {
                var editor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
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
                var graphical = page.GetByLabel("Graphical join mapping view");
                await Expect(graphical.GetByLabel("Left source", new() { Exact = true })).ToHaveValueAsync("left");
                await Expect(graphical.GetByLabel("Right source *", new() { Exact = true })).ToHaveValueAsync("right");
                await Expect(graphical.GetByLabel("Result cardinality", new() { Exact = true })).ToHaveValueAsync("FanOut");
                await graphical.GetByText("Join kind", new() { Exact = true }).ClickAsync();
                await Expect(graphical.GetByLabel("Join kind", new() { Exact = true })).ToBeFocusedAsync();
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
                await target.BlurAsync();
                await Expect(target).ToHaveValueAsync("leftLabelXYZ");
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
