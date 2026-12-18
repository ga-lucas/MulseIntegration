using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.Modules.Pipeline;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class RuntimePipelinePreviewWorkflowTests
{
    [Fact]
    public async Task Designer_PreviewsSavedPipelineThroughProductionRenderers()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-runtime-preview-" + Guid.NewGuid().ToString("N"));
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
            const string first = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Middle><xsl:value-of select='/Input/Value'/></Middle></xsl:template></xsl:stylesheet>";
            const string second = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><xsl:value-of select='/Middle'/></Result></xsl:template></xsl:stylesheet>";
            var stages = JsonSerializer.Serialize(new[]
            {
                new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = first } },
                new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = second } }
            });
            var flow = new PipelineDefinition
            {
                Id = "runtime-pipeline-preview", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "render-pipeline", Settings = new() { ["stagesJson"] = stages } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, TestContext.Current.CancellationToken);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using var context = await browser.NewContextAsync(new() { BaseURL = address });
            var page = await context.NewPageAsync();
            await page.GotoAsync("/designer/runtime-pipeline-preview");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            var tabs = page.Locator("[aria-label='Renderer pipeline mapping views']");
            await tabs.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
            var test = page.Locator("[aria-label='Renderer pipeline test view']");
            await Expect(test).ToBeVisibleAsync();
            await test.GetByLabel("XML map synthetic input", new() { Exact = true }).FillAsync("<Input><Value>42</Value></Input>");
            await test.GetByLabel("XML map expected output", new() { Exact = true }).FillAsync("<Result>42</Result>");
            await test.GetByRole(AriaRole.Button, new() { Name = "Preview production pipeline with one input", Exact = true }).ClickAsync();
            await Expect(test.GetByText("Expected output matches using the backend-aware comparison.")).ToBeVisibleAsync();
            var calls = test.GetByRole(AriaRole.List, new() { Name = "Production renderer calls" });
            await Expect(calls.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);
            await Expect(calls).ToContainTextAsync("xslt-render: 1 input payload(s)");
            Assert.Equal(stages, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Deliveries[0].Render.Settings["stagesJson"]);

            const string joinedTransform = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><xsl:value-of select='/Root/First/A'/><xsl:value-of select='/Root/Second/B'/></Result></xsl:template></xsl:stylesheet>";
            var joinedStages = JsonSerializer.Serialize(new[]
            {
                new { module = "xml-parts-render", settings = new Dictionary<string, string> { ["rootName"] = "Root", ["partNames"] = "First,Second", ["outputName"] = "joined.xml" } },
                new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = joinedTransform } }
            });
            var multiFlow = new PipelineDefinition
            {
                Id = "runtime-pipeline-multi-preview", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Deliveries = [new() { Render = new() { Module = "render-pipeline", Settings = new() { ["stagesJson"] = joinedStages } }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(multiFlow, TestContext.Current.CancellationToken);
            await page.GotoAsync("/designer/runtime-pipeline-multi-preview");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            await tabs.GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
            await test.GetByLabel("Use multiple ordered XML inputs for production preview").CheckAsync();
            await test.GetByLabel("XML input part 1", new() { Exact = true }).FillAsync("<A>1</A>");
            await test.GetByLabel("XML input part 2", new() { Exact = true }).FillAsync("<B>2</B>");
            await test.GetByLabel("XML map expected output", new() { Exact = true }).FillAsync("<Result>12</Result>");
            await test.GetByRole(AriaRole.Button, new() { Name = "Preview production pipeline with ordered inputs", Exact = true }).ClickAsync();
            await Expect(test.GetByText("Expected output matches using the backend-aware comparison.")).ToBeVisibleAsync();
            await Expect(test).ToContainTextAsync("Input payloads: 2 / outputs: 1");
            await Expect(calls.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(2);
            await Expect(calls.GetByRole(AriaRole.Listitem).Nth(0)).ToContainTextAsync("xml-parts-render: 2 input payload(s)");
            await Expect(calls.GetByRole(AriaRole.Listitem).Nth(1)).ToContainTextAsync("xslt-render: 1 input payload(s)");
            await Expect(test).ToContainTextAsync("Metadata:");
            Assert.Equal(joinedStages, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(multiFlow.Id).Deliveries[0].Render.Settings["stagesJson"]);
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
}
