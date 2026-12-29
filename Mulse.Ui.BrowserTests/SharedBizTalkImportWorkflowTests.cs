using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Mulse.Ui.Models;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class SharedBizTalkImportWorkflowTests
{
    [Theory]
    [InlineData("standalone")]
    [InlineData("pipeline")]
    [InlineData("dispatch")]
    [InlineData("native")]
    public async Task ReviewedImportCanBeUndoneSavedAndExecuted(string owner)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-shared-import-" + Guid.NewGuid().ToString("N"));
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
            const string source = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string target = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Result" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string map = """<mapsource><SrcTree RootNode_Name="In"/><TrgTree RootNode_Name="Out"/><Pages><Page Name="page"><Links><Link LinkID="1" LinkFrom="/*[local-name()='&lt;Schema&gt;']/*[local-name()='In']/*[local-name()='Value']" LinkTo="/*[local-name()='&lt;Schema&gt;']/*[local-name()='Out']/*[local-name()='Result']"/></Links></Page></Pages></mapsource>""";
            const string identity = """<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:template match="@*|node()"><xsl:copy><xsl:apply-templates select="@*|node()"/></xsl:copy></xsl:template></xsl:stylesheet>""";
            var originalMap = JsonSerializer.Serialize(new ParsedDataMap(), ParsedDataMapping.JsonOptions);
            var originalShape = "{\"root\":{\"name\":\"Before\"}}";
            var inner = new Dictionary<string, string> { ["mappingJson"] = originalMap, ["shapeJson"] = originalShape, ["marker"] = "preserve" };
            var module = owner switch { "pipeline" => "render-pipeline", "dispatch" => "render-dispatch", _ => "structured-xml-map-render" };
            var settings = owner switch
            {
                "pipeline" => new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(new[] { new { module = "structured-xml-map-render", settings = inner }, new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserve" } } }), ["outer"] = "preserve" },
                "dispatch" => new Dictionary<string, string> { ["casesJson"] = JsonSerializer.Serialize(new[] { new { value = "A", module = "structured-xml-map-render", settings = inner }, new { value = "B", module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserve" } } }), ["metadataKey"] = "route", ["outer"] = "preserve" },
                _ => inner
            };
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes =
            [new() { Id = "receive", Kind = "Receive", Channel = "input", MessageName = "input" },
             new() { Id = "selected-map", Kind = "Render", Module = "structured-xml-map-render", Settings = inner, InputMessages = ["input"], MessageName = "result" },
             new() { Id = "sibling", Kind = "Render", Module = "xslt-render", Settings = new() { ["xsltText"] = identity, ["sibling"] = "preserve" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-shared-import", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = owner == "native" ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "preserve" } }] : [],
                Deliveries = [new() { Render = new() { Module = owner == "native" ? "json-render" : module, Settings = owner == "native" ? [] : settings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using (var context = await browser.NewContextAsync(new() { BaseURL = address }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-shared-import");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (owner == "dispatch") await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Structured XML mapping workspace", Exact = true });
                await editor.GetByText("Import a BizTalk grid map for review", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("BizTalk map XML for shared import").FillAsync(map);
                await editor.GetByLabel("Shared import source XSD").FillAsync(source);
                await editor.GetByLabel("Shared import target XSD").FillAsync(target);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Create shared map proposal", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Proposed shared mapping JSON")).ToBeVisibleAsync();
                async Task ApplyAsync()
                {
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Review replacing this map and shape", Exact = true }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map replacement", Exact = true }).ClickAsync();
                }
                await ApplyAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo shared map import", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Undo shared map import", Exact = true })).ToHaveCountAsync(0);
                await editor.GetByText("4. Test the complete XML map", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Structured XML map sample input").FillAsync("<In><Value>hello</Value></In>");
                await editor.GetByLabel("Structured XML map expected output").FillAsync("<Before/>");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Expected XML matches the output.", new() { Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Create shared map proposal", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Proposed shared mapping JSON")).ToBeVisibleAsync();
                await ApplyAsync();
                await editor.GetByLabel("Structured XML map sample input").FillAsync("<In><Value>hello</Value></In>");
                await editor.GetByLabel("Structured XML map expected output").FillAsync("<Out><Result>hello</Result></Out>");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Expected XML matches the output.", new() { Exact = true })).ToBeVisibleAsync();
                var persisted = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
                var beforeSave = persisted.Deliveries[0].Render.Settings;
                if (owner == "native")
                {
                    var original = JsonSerializer.Deserialize<NativeFlowEditorModel>(persisted.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                    Assert.Equal(originalMap, original.Nodes.Single(node => node.Id == "selected-map").Settings["mappingJson"]);
                }
                else if (owner == "standalone") Assert.Equal(originalMap, beforeSave["mappingJson"]);
                else
                {
                    using var entries = JsonDocument.Parse(beforeSave[owner == "pipeline" ? "stagesJson" : "casesJson"]);
                    Assert.Equal(originalMap, entries.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString());
                }
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-shared-import'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var savedFlow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var saved = savedFlow.Deliveries[0].Render.Settings;
            if (owner == "native")
            {
                Assert.Equal("preserve", savedFlow.Augments[0].Settings["owner-setting"]);
                var native = JsonSerializer.Deserialize<NativeFlowEditorModel>(savedFlow.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                Assert.Equal("preserve", native.Nodes.Single(node => node.Id == "sibling").Settings["sibling"]);
                saved = native.Nodes.Single(node => node.Id == "selected-map").Settings;
            }
            if (owner is "pipeline" or "dispatch")
            {
                Assert.Equal("preserve", saved["outer"]);
                using var entries = JsonDocument.Parse(saved[owner == "pipeline" ? "stagesJson" : "casesJson"]);
                Assert.Equal("preserve", entries.RootElement[1].GetProperty("settings").GetProperty("sibling").GetString());
                Assert.Equal("preserve", entries.RootElement[0].GetProperty("settings").GetProperty("marker").GetString());
                Assert.False(entries.RootElement[0].GetProperty("settings").TryGetProperty("sourceSchemasJson", out _));
            }
            else
            {
                Assert.Equal("preserve", saved["marker"]);
                Assert.False(saved.ContainsKey("sourceSchemasJson"));
            }
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<In><Value>hello</Value></In>"), "application/xml", new Dictionary<string, string> { ["route"] = "A", ["marker"] = "retained" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "run", DateTimeOffset.UnixEpoch), batch, saved, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("retained", payload.Metadata["marker"]);
            Assert.Equal("hello", XDocument.Parse(payload.GetText()).Root!.Element("Result")!.Value);
            if (owner == "native")
            {
                var store = app.Services.GetRequiredService<IFlowOrchestrationStateStore>();
                var nativeInput = new IntegrationPayload("input.xml", BinaryData.FromString("<In><Value>hello</Value></In>"), "application/xml",
                    new Dictionary<string, string> { ["group"] = "import-group", ["messageId"] = "import-message", ["channel"] = "input", ["marker"] = "retained" });
                var nativeContext = new FlowExecutionContext(flow.Id, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                var executor = new NativeControlFlowAugmentModule(new RejectingAugmentInvoker(), app.Services.GetRequiredService<IRenderModuleInvoker>(), store, app.Services.GetRequiredService<TimeProvider>());
                await executor.AugmentAsync(nativeContext, new IntegrationBatch([nativeInput]), savedFlow.Augments.Single(), token);
                Assert.Equal(FlowExecutionDisposition.Continue, nativeContext.Disposition);
                var correlation = NativeDurableExecutor.CorrelationKey("import-group");
                var checkpoint = await store.GetAsync(flow.Id, correlation, token);
                Assert.Equal("Completed", checkpoint?.Native?.State.Status);
                var mapped = Assert.Single(checkpoint!.Native!.State.Messages["result"]).Restore();
                Assert.Equal("hello", XDocument.Parse(mapped.GetText()).Root!.Element("Result")!.Value);
                Assert.Equal("retained", mapped.Metadata["marker"]);
                Assert.Equal("structured-xml-map-render", mapped.Metadata["mappedBy"]);
                await store.DeleteAsync(flow.Id, correlation, token);
            }
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-shared-import");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (owner == "dispatch") await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Structured XML mapping workspace", Exact = true });
            var reopenedMap = reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor", Exact = true });
            await Expect(reopenedMap.GetByRole(AriaRole.Button, new() { Name = "Select connection to /Result", Exact = true })).ToBeVisibleAsync();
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

    private sealed class RejectingAugmentInvoker : IAugmentModuleInvoker
    {
        public Task<IntegrationBatch> AugmentAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new NotSupportedException($"Native import fixture unexpectedly invoked augment '{moduleId}'.");
    }
}
