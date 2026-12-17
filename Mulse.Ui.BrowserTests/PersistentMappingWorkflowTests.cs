using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.Mapping;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Mulse.Ui.Models;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class PersistentMappingWorkflowTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task Designer_ReviewedConnectionPersistsAcrossHostRestart(bool native, bool pipeline, bool dispatch)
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
            var choices = JsonSerializer.Serialize(new[] { new { value = "North", module = "render-pipeline", settings = pipelineSettings }, new { value = "South", module = "json-render", settings = new Dictionary<string, string> { ["choice-sibling"] = "keep" } } });
            var dispatchSettings = new Dictionary<string, string> { ["metadataKey"] = "route", ["batchMode"] = "PerSelection", ["casesJson"] = choices, ["dispatch-setting"] = "preserve" };
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes = [new() { Id = "selected-map", Kind = "Render", Module = pipeline ? "render-pipeline" : "xslt-render", InputMessages = ["second", "first"], MessageName = "result", Settings = pipeline ? pipelineSettings : map }, new() { Id = "sibling", Kind = "Render", Module = "json-render", Settings = new() { ["opaque"] = "keep" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-persistent-map", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = native ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "preserve" } }] : [],
                Deliveries = [new() { Render = new() { Module = native ? "json-render" : dispatch ? "render-dispatch" : "xslt-render", Settings = native ? [] : dispatch ? dispatchSettings : map }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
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
                if (dispatch) await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice North", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
                await page.Locator("[aria-label^='Source XPath for empty output']").FillAsync("/Input/Value");
                await page.GetByRole(AriaRole.Button, new() { Name = "Review manual connection", Exact = true }).ClickAsync();
                await page.GetByLabel("XSLT proposal comparison input").FillAsync("<Input><Value>persisted</Value></Input>");
                await page.GetByRole(AriaRole.Button, new() { Name = "Compare original and proposed output", Exact = true }).ClickAsync();
                await Expect(page.GetByRole(AriaRole.Region, new() { Name = "Proposed sample output" })).ToContainTextAsync("persisted");
                await page.GetByLabel("I reviewed the source changes and synthetic output, including any behavior differences.").CheckAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Apply proposed XSLT to this map", Exact = true }).ClickAsync();
                Assert.Equal(original, MapSettings(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id), native, pipeline, dispatch)["xsltText"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-persistent-map'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await app.DisposeAsync();
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", TestContext.Current.CancellationToken, database, keyVariable);
            var reopened = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var settings = MapSettings(reopened, native, pipeline, dispatch);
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
            if (dispatch) await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice North", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByText("Visual subset: FullySupported")).ToBeVisibleAsync();
            await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select target /Result/Value", Exact = true }).ClickAsync();
            await Expect(reopenedPage.Locator("[aria-label^='Canvas XSLT field']")).ToHaveValueAsync("/Input/Value");
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await app.DisposeAsync();
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private static Dictionary<string, string> MapSettings(PipelineDefinition flow, bool native, bool pipeline, bool dispatch)
    {
        var settings = native ? JsonSerializer.Deserialize<NativeFlowEditorModel>(flow.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!.Nodes[0].Settings
            : flow.Deliveries[0].Render.Settings;
        if (dispatch) settings = new(RenderDispatchDefinition.Read(settings["casesJson"])[0].Settings, StringComparer.OrdinalIgnoreCase);
        return pipeline ? new Dictionary<string, string>(RenderPipelineDefinition.Read(settings["stagesJson"])[0].Settings, StringComparer.OrdinalIgnoreCase) : settings;
    }

    private static string Address(WebApplication app)
        => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
}
