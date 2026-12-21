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

public sealed class XmlSchemaFreeRepeatWorkflowTests
{
    [Theory]
    [InlineData("standalone", false)]
    [InlineData("standalone", true)]
    [InlineData("sample", true)]
    [InlineData("single", true)]
    [InlineData("pipeline", true)]
    [InlineData("dispatch", true)]
    public async Task NamedOutput_ConnectsNestedRepeatAndSurvivesRestart(string owner, bool drag)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-browser-xml-named-repeat-" + Guid.NewGuid().ToString("N"));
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
            const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Row" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            var mapping = new XmlMappingDefinition
            {
                Version = 2, TargetRoot = "Out", SourceSchemas = owner is "sample" or "single" ? [] : [schema], ValidateSource = false
            };
            var originalMap = JsonSerializer.Serialize(mapping, JsonSerializerOptions.Web);
            var xmlSettings = new Dictionary<string, string> { ["mappingJson"] = originalMap, ["stage-custom"] = "preserve" };
            const string identity = """<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:template match="@*|node()"><xsl:copy><xsl:apply-templates select="@*|node()"/></xsl:copy></xsl:template></xsl:stylesheet>""";
            var module = owner == "pipeline" ? "render-pipeline" : owner == "dispatch" ? "render-dispatch" : "xml-mapping-render";
            var settings = owner == "pipeline" ? new Dictionary<string, string>
            {
                ["stagesJson"] = JsonSerializer.Serialize(new[] { new { module = "xml-mapping-render", settings = xmlSettings }, new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling-custom"] = "preserve" } } }),
                ["custom"] = "preserve"
            } : owner == "dispatch" ? new Dictionary<string, string>
            {
                ["casesJson"] = JsonSerializer.Serialize(new[] { new { value = "A", module = "xml-mapping-render", settings = xmlSettings }, new { value = "B", module = "xml-mapping-render", settings = new Dictionary<string, string> { ["mappingJson"] = originalMap, ["sibling-custom"] = "preserve" } } }),
                ["metadataKey"] = "route", ["custom"] = "preserve"
            } : new Dictionary<string, string>(xmlSettings) { ["custom"] = "preserve" };
            var flow = new PipelineDefinition
            {
                Id = "browser-xml-named-repeat", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = module, Settings = settings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using (var context = await browser.NewContextAsync(new() { BaseURL = address }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-xml-named-repeat");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (owner == "dispatch") await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
                var unified = owner == "pipeline"
                    ? page.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }).GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true })
                    : page.GetByRole(AriaRole.Region, new() { Name = "Unified XML map editor", Exact = true });
                if (owner is "sample" or "single")
                {
                    var views = unified.GetByRole(AriaRole.Group, new() { Name = "Map representation", Exact = true });
                    await views.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                    await unified.GetByLabel("Protocol XML test input").FillAsync(owner == "single" ? "<In><Row><Item><Id>A</Id></Item></Row></In>" : "<In><Row><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Row><Row><Item><Id>C</Id></Item></Row></In>");
                    await unified.GetByRole(AriaRole.Button, new() { Name = "Discover source fields from Test input", Exact = true }).ClickAsync();
                    await Expect(unified.GetByText("Source sample hints are available in Design", new() { Exact = false })).ToBeVisibleAsync();
                    if (owner == "sample")
                    {
                        await unified.GetByLabel("Protocol XML expected output").FillAsync("<Out><Row><Item><Details><Existing/></Details></Item><Item><Details><Existing/></Details></Item></Row><Row><Item><Details><Existing/></Details></Item></Row></Out>");
                        await unified.GetByRole(AriaRole.Button, new() { Name = "Discover target fields from expected XML", Exact = true }).ClickAsync();
                        await Expect(unified.GetByText("Target sample hints are available in Design", new() { Exact = false })).ToBeVisibleAsync();
                    }
                    await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                }
                var editor = unified.GetByRole(AriaRole.Region, new() { Name = "XML mapping editor" });
                var source = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /In/Row/Item/Id", Exact = true });
                await Expect(source).ToBeVisibleAsync();
                await editor.GetByText("Name an XML output without a target schema", new() { Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /In/Row", Exact = true }).ClickAsync();
                await editor.GetByLabel("New XML output name").FillAsync("Row");
                var repeatAction = owner == "single" ? "Review treating selected record as repeating" : "Review repeating output from selected source";
                await editor.GetByRole(AriaRole.Button, new() { Name = repeatAction, Exact = true }).ClickAsync();
                if (owner == "single") await Expect(editor.GetByText("The sample did not show this record repeating", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel change", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("New XML output name")).ToHaveValueAsync("Row");
                await editor.GetByRole(AriaRole.Button, new() { Name = repeatAction, Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML repeat /Out/Row", Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /In/Row/Item", Exact = true }).ClickAsync();
                await editor.GetByLabel("XML output parent").SelectOptionAsync("Row");
                await editor.GetByLabel("New XML output name").FillAsync("Item");
                await editor.GetByRole(AriaRole.Button, new() { Name = repeatAction, Exact = true }).ClickAsync();
                if (owner == "single") await Expect(editor.GetByText("The sample did not show this record repeating", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm change", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML repeat /Out/Row/Item", Exact = true })).ToBeVisibleAsync();
                await editor.GetByLabel("New XML output name").FillAsync("Item");
                await editor.GetByLabel("XML output action").SelectOptionAsync("Container");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty container", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("New XML output name")).ToHaveValueAsync("");
                await editor.GetByLabel("XML output action").SelectOptionAsync("Select");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Collapse target /Out", Exact = true }).ClickAsync();
                await editor.GetByText("Find paths and connections", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Find target paths").FillAsync("not-found");
                await editor.GetByLabel("XML output parent").SelectOptionAsync("Row/Item");
                await editor.GetByLabel("New XML output name").FillAsync("Value");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select named output", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Target: /Out/Row/Item/Value", new() { Exact = true })).ToBeVisibleAsync();
                var target = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Row/Item/Value", Exact = true });
                await Expect(target).ToBeVisibleAsync();
                if (drag)
                    await source.DragToAsync(target);
                else
                {
                    await source.PressAsync("Enter");
                    await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                    await target.PressAsync("Enter");
                    var connect = editor.GetByRole(AriaRole.Button, new() { Name = "Connect fields", Exact = true });
                    await Expect(connect).ToBeEnabledAsync();
                    await connect.PressAsync("Enter");
                }
                var connection = editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Row/Item/Value", Exact = true });
                await Expect(connection).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToHaveCountAsync(0);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await Expect(connection).ToBeVisibleAsync();
                await editor.GetByText("Name an XML output without a target schema", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("XML output parent").SelectOptionAsync("Row/Item");
                await editor.GetByLabel("New XML output name").FillAsync("Empty");
                await editor.GetByLabel("XML output action").SelectOptionAsync("EmptyText");
                var addEmpty = editor.GetByRole(AriaRole.Button, new() { Name = "Add empty text output", Exact = true });
                await Expect(addEmpty).ToBeEnabledAsync();
                await addEmpty.PressAsync("Enter");
                await Expect(editor.GetByLabel("New XML output name")).ToHaveValueAsync("");
                await Expect(editor.GetByLabel("Selected XML constant text")).ToHaveValueAsync("");
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Row/Item/Empty", Exact = true })).ToBeVisibleAsync();
                if (owner == "sample")
                    await editor.GetByLabel("XML output parent").SelectOptionAsync("Row/Item/Details");
                else
                {
                    await editor.GetByLabel("New XML output name").FillAsync("Details");
                    await editor.GetByLabel("XML output action").SelectOptionAsync("TemporaryParent");
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Use name as a parent for nested fields", Exact = true }).PressAsync("Enter");
                }
                await Expect(editor.GetByLabel("XML output parent")).ToHaveValueAsync("Row/Item/Details");
                await editor.GetByLabel("New XML output name").FillAsync("Blank");
                await editor.GetByLabel("XML output action").SelectOptionAsync("EmptyText");
                await addEmpty.PressAsync("Enter");
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Row/Item/Details/Blank", Exact = true })).ToBeVisibleAsync();
                await editor.GetByLabel("New XML output name").FillAsync("Box");
                await editor.GetByLabel("XML output action").SelectOptionAsync("Container");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add empty container", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /Out/Row/Item/Details/Box", Exact = true })).ToBeVisibleAsync();
                var xmlViews = unified.GetByRole(AriaRole.Group, new() { Name = "Map representation", Exact = true });
                await xmlViews.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await unified.GetByLabel("Protocol XML test input").FillAsync("<In><Row><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Row><Row><Item><Id>C</Id></Item></Row></In>");
                await unified.GetByLabel("Protocol XML expected output").FillAsync("<Out><Row><Item><Value>A</Value><Empty/><Details><Blank/><Box/></Details></Item><Item><Value>B</Value><Empty/><Details><Blank/><Box/></Details></Item></Row><Row><Item><Value>C</Value><Empty/><Details><Blank/><Box/></Details></Item></Row></Out>");
                await xmlViews.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
                await unified.GetByRole(AriaRole.Button, new() { Name = "Preview XML mapping", Exact = true }).ClickAsync();
                await Expect(unified.GetByText("Expected XML matches.", new() { Exact = true })).ToBeVisibleAsync();
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-xml-named-repeat'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var savedSettings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            Assert.Equal("preserve", savedSettings["custom"]);
            if (owner is "sample" or "single")
            {
                var savedMap = JsonSerializer.Deserialize<XmlMappingDefinition>(savedSettings["mappingJson"], JsonSerializerOptions.Web)!;
                Assert.Empty(savedMap.SourceSchemas);
                Assert.False(savedMap.ValidateSource);
            }
            if (owner is "pipeline" or "dispatch")
            {
                using var siblings = JsonDocument.Parse(savedSettings[owner == "pipeline" ? "stagesJson" : "casesJson"]);
                Assert.Equal("preserve", siblings.RootElement[0].GetProperty("settings").GetProperty("stage-custom").GetString());
                Assert.Equal("preserve", siblings.RootElement[1].GetProperty("settings").GetProperty("sibling-custom").GetString());
                Assert.Equal(owner == "pipeline" ? identity : originalMap, siblings.RootElement[1].GetProperty("settings").GetProperty(owner == "pipeline" ? "xsltText" : "mappingJson").GetString());
            }
            var sourceBatch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<In><Row><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Row><Row><Item><Id>C</Id></Item></Row></In>"), "application/xml", new Dictionary<string, string> { ["marker"] = "retained", ["route"] = "A" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "execution", DateTimeOffset.UnixEpoch), sourceBatch, savedSettings, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("retained", payload.Metadata["marker"]);
            Assert.Equal(owner == "pipeline" ? "xslt-render" : "xml-mapping-render", payload.Metadata["renderedBy"]);
            var output = XDocument.Parse(payload.GetText());
            Assert.Equal(new[] { "A", "B", "C" }, output.Descendants("Value").Select(value => value.Value));
            Assert.Equal(3, output.Descendants("Empty").Count());
            Assert.Equal(3, output.Descendants("Details").Count(element => element.Element("Blank")?.Value == ""));
            Assert.Equal(3, output.Descendants("Box").Count(element => !element.Nodes().Any()));
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-xml-named-repeat");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (owner == "dispatch") await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            var reopenedOwner = owner == "pipeline" ? reopenedPage.GetByRole(AriaRole.Group, new() { Name = "Stage 1", Exact = true }) : reopenedPage.Locator("body");
            await Expect(reopenedOwner.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Row/Item/Value", Exact = true })).ToBeVisibleAsync();
            await Expect(reopenedOwner.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Row/Item/Empty", Exact = true })).ToBeVisibleAsync();
            await Expect(reopenedOwner.GetByRole(AriaRole.Button, new() { Name = "Select XML field /Out/Row/Item/Details/Blank", Exact = true })).ToBeVisibleAsync();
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
