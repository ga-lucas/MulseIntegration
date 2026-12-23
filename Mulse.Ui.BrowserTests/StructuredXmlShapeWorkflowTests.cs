using System.Net;
using System.Net.Http.Json;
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
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class StructuredXmlShapeWorkflowTests
{
    [Theory]
    [InlineData("standalone", false)]
    [InlineData("pipeline", false)]
    [InlineData("dispatch", false)]
    [InlineData("pipeline", true)]
    [InlineData("dispatch", true)]
    public async Task GuidedShapeBuildsNestedOutputAndPersists(string owner, bool flowView)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-shape-workflow-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        var previewGate = new PreviewGate();
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable, () => new DelayedPreviewHandler(previewGate));
            var module = owner switch { "pipeline" => "render-pipeline", "dispatch" => "render-dispatch", _ => "structured-xml-shape-render" };
            var shapeSettings = new Dictionary<string, string> { ["custom"] = "preserved" };
            const string identity = """<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:template match="@*|node()"><xsl:copy><xsl:apply-templates select="@*|node()"/></xsl:copy></xsl:template></xsl:stylesheet>""";
            var settings = owner switch
            {
                "pipeline" => new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(new[] { new { module = "structured-xml-shape-render", settings = shapeSettings }, new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserved" } } }) },
                "dispatch" => new Dictionary<string, string> { ["casesJson"] = JsonSerializer.Serialize(new[] { new { value = "A", module = "structured-xml-shape-render", settings = shapeSettings }, new { value = "B", module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserved" } } }), ["metadataKey"] = "route" },
                _ => shapeSettings
            };
            var flow = new PipelineDefinition
            {
                Id = "browser-structured-shape", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = module, Settings = settings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            if (owner == "standalone")
            {
                using var client = new HttpClient { BaseAddress = new Uri(address) };
                const string endpoint = "/api/flow-designer/structured-xml-shape/check";
                const string valid = """{"root":{"name":"r","text":{"path":"/x"}}}""";
                using var response = await client.PostAsJsonAsync(endpoint, new { shapeJson = valid, sampleJson = """{"x":"test"}""" }, token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.True(response.Headers.CacheControl?.NoStore);
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                Assert.Equal("<r>test</r>", body.RootElement.GetProperty("outputXml").GetString());
                using var invalidShape = await client.PostAsJsonAsync(endpoint, new { shapeJson = "{}", sampleJson = (string?)null }, token);
                Assert.Equal(HttpStatusCode.BadRequest, invalidShape.StatusCode);
                using var invalidSample = await client.PostAsJsonAsync(endpoint, new { shapeJson = valid, sampleJson = "[{},{}]" }, token);
                Assert.Equal(HttpStatusCode.BadRequest, invalidSample.StatusCode);
                using var oversized = await client.PostAsJsonAsync(endpoint, new { shapeJson = valid, sampleJson = new string('x', 1_000_000) }, token);
                Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
            }
            await using (var context = await browser.NewContextAsync(new() { BaseURL = address }))
            {
                var page = await context.NewPageAsync();
                await page.SetViewportSizeAsync(1600, 1200);
                await page.GotoAsync("/designer/browser-structured-shape");
                if (flowView) await page.Locator(".flow-node.stage-render").ClickAsync();
                else await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (owner == "dispatch") await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Structured XML output editor", Exact = true });
                Task ShapeViewAsync(string view) => editor.GetByRole(AriaRole.Group, new() { Name = "XML shape mapping views" })
                    .GetByRole(AriaRole.Button, new() { Name = view, Exact = true }).ClickAsync();
                async Task OpenSettingsAsync()
                {
                    var summary = editor.GetByText("Output settings", new() { Exact = true });
                    if (await summary.Locator("..").GetAttributeAsync("open") is null) await summary.ClickAsync();
                }
                async Task ConnectGraphicallyAsync(string sourcePath, string targetPath)
                {
                    var source = editor.GetByRole(AriaRole.Button, new() { Name = "Select source " + sourcePath, Exact = true });
                    var target = editor.GetByRole(AriaRole.Button, new() { Name = "Select target " + targetPath, Exact = true });
                    await Expect(target).ToBeVisibleAsync();
                    if (flowView)
                    {
                        await source.ClickAsync();
                        await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                        await target.ClickAsync();
                        await editor.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                    }
                    else
                    {
                        await editor.GetByRole(AriaRole.Region, new() { Name = "Scrollable tree mapping canvas", Exact = true })
                            .EvaluateAsync("element => element.scrollIntoView({ block: 'center' })");
                        await source.DragToAsync(target);
                    }
                    await Expect(editor.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
                    await Expect(source).ToHaveAttributeAsync("aria-pressed", "true");
                }
                async Task SwitchViewAsync()
                {
                    if (flowView)
                    {
                        await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                        await page.GetByRole(AriaRole.Tab, new() { Name = "Flow", Exact = true }).ClickAsync();
                    }
                    else if (owner == "standalone")
                    {
                        await page.GetByRole(AriaRole.Tab, new() { Name = "Flow", Exact = true }).ClickAsync();
                        await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                    }
                    else
                    {
                        var views = page.GetByRole(AriaRole.Group, new() { Name = owner == "pipeline" ? "Renderer pipeline mapping views" : "Renderer choice mapping views" });
                        await views.GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
                        await views.GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                    }
                }
                await editor.GetByLabel("XML shape root name").FillAsync("orders");
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Correct, apply, or explicitly discard all unapplied mapping text before saving.", new() { Exact = false })).ToBeVisibleAsync();
                await page.Locator(".mapping-drafts summary").ClickAsync();
                await page.GetByLabel("Unapplied New XML root name").Locator("..").GetByRole(AriaRole.Button, new() { Name = "Discard this unapplied text" }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape root name")).ToHaveValueAsync("");
                await editor.GetByLabel("XML shape root name").FillAsync("orders");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Start output shape" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discard draft" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Keep draft" }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape element name")).Not.ToBeVisibleAsync();
                await OpenSettingsAsync();
                await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("orders");
                await editor.GetByLabel("New XML shape output name").FillAsync("recover separately");
                await page.Locator(".mapping-drafts summary").ClickAsync();
                await page.GetByLabel("Unapplied Structured XML output shape draft").Locator("..").GetByRole(AriaRole.Button, new() { Name = "Discard this unapplied text" }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape root name")).ToBeVisibleAsync();
                await Expect(page.GetByLabel("Unapplied New XML output name")).ToHaveValueAsync("recover separately");
                await page.GetByLabel("Unapplied New XML output name").Locator("..").GetByRole(AriaRole.Button, new() { Name = "Discard this unapplied text" }).ClickAsync();
                await editor.GetByLabel("XML shape root name").FillAsync("orders");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Start output shape" }).ClickAsync();
                await ShapeViewAsync("Protocol");
                await editor.GetByLabel("XML shape sample JSON").FillAsync("""{"x":1,"x":2}""");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source choices" }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "duplicate property" })).ToBeVisibleAsync();
                await editor.GetByLabel("XML shape sample JSON").FillAsync("[{},{}]");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source choices" }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "exactly one mapped record" })).ToBeVisibleAsync();
                await editor.GetByLabel("XML shape sample JSON").FillAsync("""[{"id":"TEMP-SAMPLE","":"blank","a/b":"x","x":1,"X":2,"customer > firstName":"literal","customer":{"firstName":"Ada"},"lines":[null,{"sku":"A"},{"sku":"B"}]}]""");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover source choices" }).ClickAsync();
                await ShapeViewAsync("Design");
                await OpenSettingsAsync();
                await Expect(editor.GetByLabel("Element source", new() { Exact = true }).Locator("option[value='/']")).ToHaveTextAsync("(empty property name)");
                await Expect(editor.GetByLabel("Element source", new() { Exact = true }).Locator("option[value='/a~1b']")).ToHaveTextAsync("a/b");
                await Expect(editor.GetByLabel("Element source", new() { Exact = true }).Locator("option[value='/customer > firstName']")).ToHaveTextAsync("\"customer > firstName\"");
                await Expect(editor.GetByLabel("Element source", new() { Exact = true }).Locator("option[value='/x']")).ToHaveTextAsync("x");
                await Expect(editor.GetByLabel("Element source", new() { Exact = true }).Locator("option[value='/X']")).ToHaveTextAsync("X");
                await Expect(editor.GetByLabel("Element source", new() { Exact = true }).Locator("option[value='/customer/firstName']")).ToHaveTextAsync("customer > firstName");
                await editor.GetByLabel("New XML shape output name").FillAsync("id");
                await Expect(editor.GetByLabel("XML shape selected element")).ToBeDisabledAsync();
                await page.Locator(".mapping-drafts summary").ClickAsync();
                await Expect(page.GetByLabel("Unapplied New XML output name")).ToHaveValueAsync("id");
                await page.GetByLabel("Unapplied New XML output name").Locator("..").GetByRole(AriaRole.Button, new() { Name = "Discard this unapplied text" }).ClickAsync();
                await Expect(editor.GetByLabel("New XML shape output name")).ToHaveValueAsync("");
                await editor.GetByLabel("New XML shape output name").FillAsync("id");
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Correct, apply, or explicitly discard all unapplied mapping text before saving.", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByLabel("New XML shape output type").SelectOptionAsync("Attribute");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                var idSource = editor.GetByRole(AriaRole.Button, new() { Name = "Select source /id", Exact = true });
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /@id", Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
                await idSource.FocusAsync();
                await Expect(idSource).ToBeFocusedAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(idSource).ToHaveAttributeAsync("aria-pressed", "true");
                var idTarget = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /@id", Exact = true });
                await idTarget.FocusAsync();
                await Expect(idTarget).ToBeFocusedAsync();
                await page.Keyboard.PressAsync("Enter");
                await Expect(idTarget).ToHaveAttributeAsync("aria-pressed", "true");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Source for attribute id", new() { Exact = true })).ToHaveValueAsync("/id");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo shape edit", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Source for attribute id", new() { Exact = true })).ToHaveValueAsync("");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo shape edit", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Source for attribute id", new() { Exact = true })).ToHaveValueAsync("/id");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select source /x", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /@id", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Connect selected fields", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "already has a connection" })).ToBeVisibleAsync();
                await Expect(editor.GetByLabel("Source for attribute id", new() { Exact = true })).ToHaveValueAsync("/id");
                await editor.GetByLabel("New XML shape output name").FillAsync("line");
                await editor.GetByLabel("New XML shape output type").SelectOptionAsync("Repeat");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("orders");
                await Expect(editor.GetByLabel("XML shape connection kind")).ToHaveValueAsync("Repeat");
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /line", Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
                await ConnectGraphicallyAsync("/lines", "/line");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /line", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Open selected output", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Element source", new() { Exact = true })).ToHaveValueAsync("/lines");
                await editor.GetByLabel("XML element null policy").SelectOptionAsync("Omit");
                await editor.GetByLabel("New XML shape output name").FillAsync("sku");
                await editor.GetByLabel("New XML shape output type").SelectOptionAsync("Text");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("line");
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Select target /sku", Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
                await ConnectGraphicallyAsync("/sku", "/sku");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Select target /sku", Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Open selected output", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Element text source", new() { Exact = true })).ToHaveValueAsync("/sku");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Remove text value" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Cancel text removal" }).ClickAsync();
                await editor.GetByLabel("XML shape selected element").SelectOptionAsync("0/0");
                await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("line");
                await editor.GetByLabel("New XML shape output name").FillAsync("empty");
                await editor.GetByLabel("New XML shape output type").SelectOptionAsync("Empty");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                await editor.GetByLabel("XML shape selected element").SelectOptionAsync("0");
                await editor.GetByLabel("New XML shape output name").FillAsync("customer");
                await editor.GetByLabel("New XML shape output type").SelectOptionAsync("Object");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape connection kind")).ToHaveValueAsync("Object");
                await ConnectGraphicallyAsync("/customer", "/customer");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Open selected output", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Element source", new() { Exact = true })).ToHaveValueAsync("/customer");
                await editor.GetByLabel("New XML shape output name").FillAsync("firstName");
                await editor.GetByLabel("New XML shape output type").SelectOptionAsync("Text");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Add output", Exact = true }).ClickAsync();
                await ConnectGraphicallyAsync("/firstName", "/firstName");
                await ShapeViewAsync("Test");
                previewGate.Arm();
                var pendingPreview = editor.GetByRole(AriaRole.Button, new() { Name = "Preview XML output" }).ClickAsync();
                await previewGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                if (owner == "standalone") { await ShapeViewAsync("Protocol"); await ShapeViewAsync("Test"); }
                else await SwitchViewAsync();
                previewGate.Release.TrySetResult();
                await pendingPreview;
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "changed during validation" })).ToBeVisibleAsync();
                await Expect(editor.GetByLabel("XML shape preview output")).ToHaveCountAsync(0);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview XML output" }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape preview output")).ToHaveValueAsync("<orders id=\"TEMP-SAMPLE\"><line><sku>A</sku><empty /></line><line><sku>B</sku><empty /></line><customer><firstName>Ada</firstName></customer></orders>");
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Correct, apply, or explicitly discard all unapplied mapping text before saving.", new() { Exact = false })).ToBeVisibleAsync();
                await ShapeViewAsync("Design");
                await editor.GetByLabel("XML shape selected element").SelectOptionAsync("0");
                await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("orders");
                await editor.GetByLabel("XML shape element name").FillAsync("bad:name");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape" }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "Unable to apply" })).ToBeVisibleAsync();
                await editor.GetByLabel("XML shape element name").FillAsync("orders");
                previewGate.Arm();
                var pendingApply = editor.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape" }).ClickAsync();
                await previewGate.Started.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
                await SwitchViewAsync();
                previewGate.Release.TrySetResult();
                await pendingApply;
                await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "changed during validation" })).ToBeVisibleAsync();
                await Expect(editor.GetByText("Unapplied output shape changes.", new() { Exact = true })).ToBeVisibleAsync();
                await ShapeViewAsync("Source");
                await Expect(editor.GetByLabel("XML shape JSON", new() { Exact = true })).ToHaveValueAsync("");
                Assert.DoesNotContain("shapeJson", JsonSerializer.Serialize(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings));
                await ShapeViewAsync("Design");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape" }).ClickAsync();
                await Expect(editor.GetByText("Shape applied to the flow draft.", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Undo shape edit", Exact = true })).ToBeDisabledAsync();
                await editor.GetByLabel("XML shape element name").FillAsync("temporary-after-apply");
                await Expect(editor.GetByText("Unapplied output shape changes.", new() { Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo shape edit", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("orders");
                await Expect(editor.GetByText("Unapplied output shape changes.", new() { Exact = true })).ToHaveCountAsync(0);
                await ShapeViewAsync("Source");
                var appliedSource = await editor.GetByLabel("XML shape JSON", new() { Exact = true }).InputValueAsync();
                var download = await page.RunAndWaitForDownloadAsync(() => editor.GetByRole(AriaRole.Button, new() { Name = "Download JSON", Exact = true }).ClickAsync());
                Assert.Equal("xml-output-shape.json", download.SuggestedFilename);
                await using (var stream = await download.CreateReadStreamAsync())
                {
                    Assert.NotNull(stream);
                    using var reader = new StreamReader(stream);
                    Assert.Equal(appliedSource, await reader.ReadToEndAsync(token));
                }
                Assert.DoesNotContain("TEMP-SAMPLE", appliedSource);
                await ShapeViewAsync("Design");
                if (owner != "standalone")
                {
                    var workspace = page.Locator(flowView ? "#flow-workspace" : "#mapping-workspace");
                    await editor.GetByLabel("New XML shape output name").FillAsync("pending");
                    await Expect(editor.GetByLabel("XML shape selected element")).ToBeDisabledAsync();
                    await workspace.GetByLabel("custom", new() { Exact = true }).FillAsync("changed-name");
                    await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "owner or saved shape changed" })).ToBeVisibleAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Discard draft" }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm discard" }).ClickAsync();
                    await Expect(editor.GetByLabel("New XML shape output name")).ToHaveValueAsync("");
                    await editor.GetByLabel("XML shape element name").FillAsync("temporary");
                    await Expect(editor.GetByText("Unapplied output shape changes.", new() { Exact = true })).ToBeVisibleAsync();
                    await workspace.GetByLabel("custom", new() { Exact = true }).FillAsync("changed");
                    await Expect(editor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "owner or saved shape changed" })).ToBeVisibleAsync();
                    await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape" })).ToBeDisabledAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Discard draft" }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm discard" }).ClickAsync();
                    await Expect(editor.GetByLabel("XML shape element name")).ToHaveValueAsync("orders");
                    await workspace.GetByLabel("custom", new() { Exact = true }).FillAsync("preserved");
                }
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-structured-shape'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
            var shapeJson = owner switch
            {
                "pipeline" => JsonDocument.Parse(saved["stagesJson"]).RootElement[0].GetProperty("settings").GetProperty("shapeJson").GetString()!,
                "dispatch" => JsonDocument.Parse(saved["casesJson"]).RootElement[0].GetProperty("settings").GetProperty("shapeJson").GetString()!,
                _ => saved["shapeJson"]
            };
            Assert.DoesNotContain("TEMP-SAMPLE", shapeJson);
            var input = new IntegrationBatch([new("input.json", BinaryData.FromString("""[{"id":"actual","lines":[{"sku":"X"},{"sku":"Y"}],"customer":{"firstName":"Grace"}}]"""), "application/json", new Dictionary<string, string> { ["marker"] = "kept", ["route"] = "A" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "execution", DateTimeOffset.UnixEpoch), input, saved, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("kept", payload.Metadata["marker"]);
            var xml = XDocument.Parse(payload.GetText());
            Assert.Equal("actual", xml.Root!.Attribute("id")!.Value);
            Assert.Equal(new[] { "X", "Y" }, xml.Descendants("sku").Select(node => node.Value));
            Assert.Equal(2, xml.Descendants("empty").Count());
            Assert.Equal("Grace", Assert.Single(xml.Descendants("firstName")).Value);
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-structured-shape");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (owner == "dispatch") await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Structured XML output editor", Exact = true });
            await Expect(reopenedEditor.GetByLabel("XML shape selected element")).ToBeVisibleAsync();
            await reopenedEditor.GetByLabel("XML shape selected element").SelectOptionAsync("0/0/0");
            await reopenedEditor.GetByText("Output settings", new() { Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("Element text source", new() { Exact = true })).ToHaveValueAsync("/sku");
            {
                var unsupported = owner switch
                {
                    "standalone" => """{"root":{"name":"r","future":true}}""",
                    "pipeline" => """{"root":{"name":"r","name":"other"}}""",
                    _ => """{"root":{"name":"r","missing":"Omit"}}"""
                };
                await reopenedEditor.GetByRole(AriaRole.Group, new() { Name = "XML shape mapping views" })
                    .GetByRole(AriaRole.Button, new() { Name = "Source", Exact = true }).ClickAsync();
                await reopenedEditor.GetByLabel("XML shape JSON", new() { Exact = true }).FillAsync(unsupported);
                await Expect(reopenedEditor.GetByRole(AriaRole.Alert).Filter(new() { HasText = "original source is preserved" })).ToBeVisibleAsync();
                await Expect(reopenedEditor.GetByLabel("XML shape JSON", new() { Exact = true })).ToHaveValueAsync(unsupported);
                await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(reopenedPage.GetByText("Saved flow 'browser-structured-shape'", new() { Exact = false })).ToBeVisibleAsync();
                var sourceSettings = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings;
                var storedSource = owner switch
                {
                    "standalone" => sourceSettings["shapeJson"],
                    "pipeline" => JsonDocument.Parse(sourceSettings["stagesJson"]).RootElement[0].GetProperty("settings").GetProperty("shapeJson").GetString(),
                    _ => JsonDocument.Parse(sourceSettings["casesJson"]).RootElement[0].GetProperty("settings").GetProperty("shapeJson").GetString()
                };
                Assert.Equal(unsupported, storedSource);
            }
        }
        finally
        {
            previewGate.Release.TrySetResult();
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" }) if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private sealed class PreviewGate
    {
        private int _armed;
        public TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Arm()
        {
            Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Interlocked.Exchange(ref _armed, 1);
        }
        public bool Take() => Interlocked.Exchange(ref _armed, 0) == 1;
    }

    private sealed class DelayedPreviewHandler(PreviewGate gate) : DelegatingHandler(new HttpClientHandler())
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == "/api/flow-designer/structured-xml-shape/check" && gate.Take())
            {
                gate.Started.TrySetResult();
                await gate.Release.Task.WaitAsync(cancellationToken);
            }
            return await base.SendAsync(request, cancellationToken);
        }
    }
}
