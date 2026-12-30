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

public sealed class StructuredXmlNestedWorkflowTests
{
    [Theory]
    [InlineData("standalone")]
    [InlineData("sample")]
    [InlineData("pipeline")]
    [InlineData("dispatch")]
    [InlineData("proposal")]
    [InlineData("proposal-pipeline")]
    [InlineData("proposal-dispatch")]
    public async Task NestedRepeatsAreAuthoredAndExecutedAfterRestart(string owner)
    {
        var proposal = owner.StartsWith("proposal", StringComparison.Ordinal);
        var kind = owner.StartsWith("proposal-", StringComparison.Ordinal) ? owner["proposal-".Length..] : owner;
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-shared-nested-" + Guid.NewGuid().ToString("N"));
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
            const string input = "<In><Row><Item><Id>A</Id></Item><Item><Id>B</Id></Item></Row><Row><Item><Id>C</Id></Item></Row></In>";
            var expected = owner == "sample" ? "<Out><Row><Item><Value>A</Value><Empty/></Item><Item><Value>B</Value><Empty/></Item></Row><Row><Item><Value>C</Value><Empty/></Item></Row></Out>"
                : proposal ? "<Out><Row><Item><Value>X</Value></Item><Item><Value>B</Value></Item></Row><Row><Item><Value>C</Value></Item></Row></Out>"
                : "<Out><Row><Item><Value>A</Value></Item><Item><Value>B</Value></Item></Row><Row><Item><Value>C</Value></Item></Row></Out>";
            var sample = proposal ? "{\"Row\":[{\"Item\":[{\"Value\":\"A\"},{\"Value\":\"B\"}]},{\"Item\":[{\"Value\":\"C\"}]}]}"
                : "{\"rows\":[{\"items\":[{\"value\":\"A\"},{\"value\":\"B\"}]},{\"items\":[{\"value\":\"C\"}]}]}";
            var mapping = JsonSerializer.Serialize(new ParsedDataMap(), ParsedDataMapping.JsonOptions);
            var inner = new Dictionary<string, string> { ["mappingJson"] = mapping, ["shapeJson"] = "{\"root\":{\"name\":\"Out\"}}", ["marker"] = "preserve" };
            if (owner != "sample") inner["sourceSchemasJson"] = JsonSerializer.Serialize(new[] { schema });
            const string identity = """<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:template match="@*|node()"><xsl:copy><xsl:apply-templates select="@*|node()"/></xsl:copy></xsl:template></xsl:stylesheet>""";
            var module = kind switch { "pipeline" => "render-pipeline", "dispatch" => "render-dispatch", _ => "structured-xml-map-render" };
            var settings = kind switch
            {
                "pipeline" => new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(new[] { new { module = "structured-xml-map-render", settings = inner }, new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserve" } } }), ["outer"] = "preserve" },
                "dispatch" => new Dictionary<string, string> { ["casesJson"] = JsonSerializer.Serialize(new[] { new { value = "A", module = "structured-xml-map-render", settings = inner }, new { value = "B", module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserve" } } }), ["metadataKey"] = "route", ["outer"] = "preserve" },
                _ => inner
            };
            var flow = new PipelineDefinition
            {
                Id = "browser-shared-nested", Enabled = false,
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
                await page.GotoAsync("/designer/browser-shared-nested");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (kind == "dispatch") await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Structured XML mapping workspace", Exact = true });
                if (owner != "sample")
                {
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source paths from attached XSDs", Exact = true }).ClickAsync();
                    await Expect(editor.GetByText("These paths are transient", new() { Exact = false })).ToBeVisibleAsync();
                }
                var map = editor.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor", Exact = true });
                await map.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                if (owner == "sample")
                {
                    await map.GetByLabel("Protocol sample content").SelectOptionAsync("Source");
                    await map.GetByLabel("Protocol sample parser").SelectOptionAsync("structured-xml-map-sample");
                    await map.GetByLabel("Parsed-data mapping protocol").GetByLabel("I trust and explicitly allow parser and transform plugins to execute for sample inspection and mapping preview").CheckAsync();
                    await map.GetByLabel("Protocol parsed sample input").FillAsync(input);
                    await map.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
                    await Expect(map.GetByText("transient paths across", new() { Exact = false })).ToBeVisibleAsync();
                }
                await map.GetByLabel("Protocol expected output").FillAsync("[" + sample + "]");
                await map.GetByRole(AriaRole.Button, new() { Name = "Discover output fields from expected output", Exact = true }).ClickAsync();
                await Expect(map.GetByText("Discovered root output fields", new() { Exact = false })).ToBeVisibleAsync();
                await map.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                async Task ConnectMapAsync(string source, string target, bool repeat)
                {
                    if (repeat) await map.GetByLabel("Connection to create").SelectOptionAsync("Array");
                    await map.GetByRole(AriaRole.Button, new() { Name = "Select source " + source, Exact = true }).ClickAsync();
                    await map.GetByRole(AriaRole.Button, new() { Name = "Select target " + target, Exact = true }).ClickAsync();
                    await map.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                    await Expect(map.GetByRole(AriaRole.Button, new() { Name = "Select connection to " + target, Exact = true })).ToBeVisibleAsync();
                    if (repeat) await map.GetByRole(AriaRole.Button, new() { Name = "Open selected child scope", Exact = true }).ClickAsync();
                }
                var rowPath = proposal ? "/Row" : "/rows";
                var itemPath = proposal ? "/Item" : "/items";
                var valuePath = proposal ? "/Value" : "/value";
                await ConnectMapAsync("/In/Row", rowPath, true);
                await ConnectMapAsync("/Item", itemPath, true);
                await ConnectMapAsync("/Id/text()", valuePath, false);
                await map.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await Expect(map.GetByRole(AriaRole.Button, new() { Name = "Select connection to " + valuePath, Exact = true })).ToHaveCountAsync(0);
                await map.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await Expect(map.GetByRole(AriaRole.Button, new() { Name = "Select connection to " + valuePath, Exact = true })).ToBeVisibleAsync();
                if (proposal)
                {
                    await map.GetByRole(AriaRole.Button, new() { Name = "Select connection to " + valuePath, Exact = true }).ClickAsync();
                    var transforms = map.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data connection transforms", Exact = true });
                    await transforms.GetByText("Replace text", new() { Exact = true }).ClickAsync();
                    await transforms.GetByLabel("Text to find").FillAsync("A");
                    await transforms.GetByLabel("Replacement text").FillAsync("X");
                    await transforms.GetByRole(AriaRole.Button, new() { Name = "Add text replacement", Exact = true }).ClickAsync();
                    await Expect(transforms.GetByRole(AriaRole.Listitem)).ToContainTextAsync("Replace");
                }
                var shape = editor.GetByRole(AriaRole.Region, new() { Name = "Structured XML output editor", Exact = true });
                var views = shape.GetByRole(AriaRole.Group, new() { Name = "XML shape mapping views" });
                await views.GetByRole(AriaRole.Button, new() { Name = "Protocol", Exact = true }).ClickAsync();
                await shape.GetByRole(AriaRole.Button, new() { Name = "Discover source choices from current map", Exact = true }).ClickAsync();
                await Expect(shape.GetByText("Source choices were derived from the current map", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(shape.GetByLabel("XML shape sample JSON")).ToHaveValueAsync("");
                await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                async Task AddShapeAsync(string name, string kind, string source)
                {
                    await shape.GetByLabel("New XML shape output name").FillAsync(name);
                    await shape.GetByLabel("New XML shape output type").SelectOptionAsync(kind);
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Select source " + source, Exact = true }).ClickAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Select target /" + name, Exact = true }).ClickAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                    if (kind == "Repeat") await shape.GetByRole(AriaRole.Button, new() { Name = "Open selected output", Exact = true }).ClickAsync();
                }
                if (proposal)
                {
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Propose outputs from current map", Exact = true }).ClickAsync();
                    await Expect(shape.GetByLabel("Proposed output shape")).ToBeVisibleAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Cancel output proposal", Exact = true }).ClickAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Propose outputs from current map", Exact = true }).ClickAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Add proposed outputs to draft", Exact = true }).ClickAsync();
                    await Expect(shape.GetByRole(AriaRole.Button, new() { Name = "Select connection to /Row", Exact = true })).ToBeVisibleAsync();
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Undo shape edit", Exact = true }).ClickAsync();
                    await Expect(shape.GetByRole(AriaRole.Button, new() { Name = "Select connection to /Row", Exact = true })).ToHaveCountAsync(0);
                    await shape.GetByRole(AriaRole.Button, new() { Name = "Redo shape edit", Exact = true }).ClickAsync();
                    await Expect(shape.GetByRole(AriaRole.Button, new() { Name = "Select connection to /Row", Exact = true })).ToBeVisibleAsync();
                }
                else
                {
                    await AddShapeAsync("Row", "Repeat", "/rows");
                    await AddShapeAsync("Item", "Repeat", "/items");
                    await AddShapeAsync("Value", "Text", "/value");
                    if (owner == "sample")
                    {
                        await shape.GetByLabel("New XML shape output name").FillAsync("Empty");
                        await shape.GetByLabel("New XML shape output type").SelectOptionAsync("Empty");
                        await shape.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                    }
                }
                await shape.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape", Exact = true }).ClickAsync();
                await editor.GetByText("4. Test the complete XML map", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Structured XML map sample input").FillAsync(input);
                await editor.GetByLabel("Structured XML map expected output").FillAsync(expected);
                if (proposal) await editor.GetByLabel("I trust and allow configured transform plugins to execute for this preview").CheckAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Expected XML matches the output.", new() { Exact = true })).ToBeVisibleAsync();
                var beforeSave = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
                if (kind is not ("pipeline" or "dispatch")) Assert.Equal(mapping, beforeSave["mappingJson"]);
                else
                {
                    using var originalEntries = JsonDocument.Parse(beforeSave[kind == "pipeline" ? "stagesJson" : "casesJson"]);
                    Assert.Equal(mapping, originalEntries.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString());
                }
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-shared-nested'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            if (owner == "sample") Assert.False(saved.ContainsKey("sourceSchemasJson"));
            if (kind is "pipeline" or "dispatch")
            {
                Assert.Equal("preserve", saved["outer"]);
                using var entries = JsonDocument.Parse(saved[kind == "pipeline" ? "stagesJson" : "casesJson"]);
                Assert.Equal("preserve", entries.RootElement[1].GetProperty("settings").GetProperty("sibling").GetString());
            }
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string> { ["route"] = "A", ["marker"] = "retained" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "run", DateTimeOffset.UnixEpoch), batch, saved, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("retained", payload.Metadata["marker"]);
            var rows = XDocument.Parse(payload.GetText()).Root!.Elements("Row").ToArray();
            Assert.Equal(2, rows.Length);
            Assert.Equal(new[] { proposal ? "X" : "A", "B" }, rows[0].Elements("Item").Select(item => item.Element("Value")!.Value));
            Assert.Equal(new[] { "C" }, rows[1].Elements("Item").Select(item => item.Element("Value")!.Value));
            if (owner == "sample") Assert.All(rows.SelectMany(row => row.Elements("Item")), item => Assert.NotNull(item.Element("Empty")));
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-shared-nested");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (kind == "dispatch") await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            var reopenedMap = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor", Exact = true });
            await Expect(reopenedMap.GetByRole(AriaRole.Button, new() { Name = proposal ? "Select connection to /Row" : "Select connection to /rows", Exact = true })).ToBeVisibleAsync();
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
