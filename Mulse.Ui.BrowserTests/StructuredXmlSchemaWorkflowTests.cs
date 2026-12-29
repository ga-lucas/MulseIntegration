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
using Mulse.Modules.Mapping;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class StructuredXmlSchemaWorkflowTests
{
    [Fact]
    public async Task SourceSchemaHintsConnectAndPersistThroughRestart()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-shared-schema-" + Guid.NewGuid().ToString("N"));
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
            const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" xmlns="urn:source" elementFormDefault="qualified"><xs:element name="Order"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            var mapping = JsonSerializer.Serialize(new ParsedDataMap { OutputFields = ["/id"] }, ParsedDataMapping.JsonOptions);
            const string shape = "{\"root\":{\"name\":\"Result\"}}";
            var settings = new Dictionary<string, string> { ["mappingJson"] = mapping, ["shapeJson"] = shape, ["sourceSchemasJson"] = JsonSerializer.Serialize(new[] { schema }), ["targetSchemasJson"] = JsonSerializer.Serialize(new[] { targetSchema }), ["custom"] = "preserve" };
            var flow = new PipelineDefinition
            {
                Id = "browser-shared-schema", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "structured-xml-map-render", Settings = settings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using (var context = await browser.NewContextAsync(new() { BaseURL = address }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-shared-schema");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Structured XML mapping workspace" });
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source paths from attached XSDs", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("These paths are transient", new() { Exact = false })).ToBeVisibleAsync();
                var map = editor.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor" });
                await map.GetByRole(AriaRole.Button, new() { Name = "Select source /{urn:source}Order/{urn:source}Id/text()", Exact = true }).ClickAsync();
                await map.GetByRole(AriaRole.Button, new() { Name = "Select target /id", Exact = true }).ClickAsync();
                await map.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                await Expect(map.GetByRole(AriaRole.Button, new() { Name = "Select connection to /id", Exact = true })).ToBeVisibleAsync();
                Assert.Equal(mapping, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["mappingJson"]);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover output names from attached XSDs", Exact = true }).ClickAsync();
                var output = editor.GetByRole(AriaRole.Region, new() { Name = "Structured XML output editor" });
                await output.GetByRole(AriaRole.Button, new() { Name = "Use XSD output Number (Text)", Exact = true }).ClickAsync();
                await output.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                var views = output.GetByRole(AriaRole.Group, new() { Name = "XML shape mapping views" });
                await views.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await output.GetByLabel("XML shape sample JSON").FillAsync("{\"id\":\"example\"}");
                await output.GetByRole(AriaRole.Button, new() { Name = "Discover source choices", Exact = true }).ClickAsync();
                await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                await output.GetByRole(AriaRole.Button, new() { Name = "Select source /id", Exact = true }).ClickAsync();
                await output.GetByRole(AriaRole.Button, new() { Name = "Select target /Number", Exact = true }).ClickAsync();
                await output.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                await output.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape", Exact = true }).ClickAsync();
                await editor.GetByText("4. Test the complete XML map", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Structured XML map sample input").FillAsync("<Order xmlns='urn:source'><Id>42</Id></Order>");
                await editor.GetByLabel("Structured XML map expected output").FillAsync("<Result><Number>42</Number></Result>");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Expected XML matches the output.", new() { Exact = true })).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-shared-schema'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", saved["custom"]);
            Assert.Equal(settings["sourceSchemasJson"], saved["sourceSchemasJson"]);
            Assert.Equal(settings["targetSchemasJson"], saved["targetSchemasJson"]);
            var field = Assert.Single(ParsedDataMapping.ReadMap(saved["mappingJson"]).Fields);
            Assert.Equal("xml:/{urn:source}Order/{urn:source}Id/text()", field.SourcePath);
            Assert.Equal("/id", field.TargetPath);
            var input = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Order xmlns='urn:source'><Id>42</Id></Order>"), "application/xml", new Dictionary<string, string> { ["marker"] = "retained" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync("structured-xml-map-render", new("flow", "run", DateTimeOffset.UnixEpoch), input, saved, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("42", XDocument.Parse(payload.GetText()).Root!.Element("Number")!.Value);
            Assert.Equal("retained", payload.Metadata["marker"]);
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-shared-schema");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select connection to /id", Exact = true })).ToBeVisibleAsync();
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
}
