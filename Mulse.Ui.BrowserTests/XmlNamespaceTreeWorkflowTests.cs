using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.CompatibilityPack.Mapping;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class XmlNamespaceTreeWorkflowTests
{
    [Fact]
    public async Task AliasedSchemaPaths_DisplayAndConnectWithoutChangingExistingMap()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xml-alias-" + Guid.NewGuid().ToString("N"));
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
            const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" xmlns="urn:source" elementFormDefault="qualified"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Other" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" xmlns="urn:target" elementFormDefault="qualified"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Other" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            var mapping = new XmlMappingDefinition
            {
                Version = 2, TargetRoot = "t:Out", Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
                SourceSchemas = [sourceSchema], TargetSchemas = [targetSchema], ValidateSource = false, ValidateTarget = false,
                Fields = [new() { SourcePath = "/s:In/s:Value", TargetPath = "t:Value" }]
            };
            var original = JsonSerializer.Serialize(mapping, JsonSerializerOptions.Web);
            var flow = new PipelineDefinition
            {
                Id = "browser-xml-alias", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = original, ["custom"] = "preserve" } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using (var context = await browser.NewContextAsync(new() { BaseURL = address }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xml-alias");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var unified = page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                var editor = unified.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
                var source = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /n1:In/n1:Other", Exact = true });
                var target = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /n1:Out/n1:Other", Exact = true });
                await Expect(source).ToBeVisibleAsync();
                await Expect(target).ToBeVisibleAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select source /s:In", Exact = true })).ToHaveCountAsync(0);
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /t:Out", Exact = true })).ToHaveCountAsync(0);
                var existing = editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /n1:Out/n1:Value", Exact = true });
                await Expect(existing).ToBeVisibleAsync();
                await existing.ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Show source 1 /n1:In/n1:Value", Exact = true })).ToBeVisibleAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Show target /n1:Out/n1:Value", Exact = true })).ToBeVisibleAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["mappingJson"]);
                await source.PressAsync("Enter");
                await target.PressAsync("Enter");
                var connect = editor.GetByRole(AriaRole.Button, new() { Name = "Connect fields", Exact = true });
                await Expect(connect).ToBeEnabledAsync();
                await connect.PressAsync("Enter");
                var added = editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /n1:Out/n1:Other", Exact = true });
                await Expect(added).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(added).ToHaveCountAsync(0);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await Expect(added).ToBeVisibleAsync();
                var views = unified.GetByRole(AriaRole.Group, new() { Name = "Map representation", Exact = true });
                await views.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await unified.GetByLabel("Protocol XML test input").FillAsync("<In xmlns='urn:source'><Value>A</Value><Other>B</Other></In>");
                await unified.GetByLabel("Protocol XML expected output").FillAsync("<Out xmlns='urn:target'><Value>A</Value><Other>B</Other></Out>");
                await views.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await unified.GetByRole(AriaRole.Button, new() { Name = "Preview XML mapping", Exact = true }).ClickAsync();
                await Expect(unified.GetByText("Expected XML matches.", new() { Exact = true })).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xml-alias'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var settings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", settings["custom"]);
            var saved = JsonSerializer.Deserialize<XmlMappingDefinition>(settings["mappingJson"], JsonSerializerOptions.Web)!;
            Assert.Equal("/s:In/s:Value", saved.Fields[0].SourcePath);
            Assert.Equal("t:Value", saved.Fields[0].TargetPath);
            var input = new IntegrationBatch([new("input.xml", BinaryData.FromString("<In xmlns='urn:source'><Value>A</Value><Other>B</Other></In>"), "application/xml", new Dictionary<string, string> { ["marker"] = "retained" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync("xml-mapping-render", new("flow", "execution", DateTimeOffset.UnixEpoch), input, settings, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("retained", payload.Metadata["marker"]);
            XNamespace ns = "urn:target";
            var output = XDocument.Parse(payload.GetText()).Root!;
            Assert.Equal(ns + "Out", output.Name);
            Assert.Equal("A", output.Element(ns + "Value")!.Value);
            Assert.Equal("B", output.Element(ns + "Other")!.Value);
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xml-alias");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await Expect(reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Select XML field /n1:Out/n1:Other", Exact = true })).ToBeVisibleAsync();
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
