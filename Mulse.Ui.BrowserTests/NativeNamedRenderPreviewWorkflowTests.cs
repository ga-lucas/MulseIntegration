using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Mapping;
using Mulse.Modules.Pipeline;
using Mulse.Ui.Models;
using Service.Flows;
using Service.Mapping;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class NativeNamedRenderPreviewWorkflowTests
{
    [Fact]
    public async Task Designer_PreviewsNativeNamedMessageMapUsingExplicitOrderedFixtures()
    {
        var directory = Path.Combine(Environment.CurrentDirectory, ".test-artifacts", "native-named-render-preview-" + Guid.NewGuid().ToString("N"));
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
            var mapping = new ParsedDataMap
            {
                Fields =
                [
                    new() { SourcePath = "xml:/{urn:parts}Root/source/first/Id/text()", TargetPath = "/id" },
                    new() { SourcePath = "xml:/{urn:parts}Root/index/second/Count/text()", TargetPath = "/count" }
                ]
            };
            const string shape = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"Id\",\"text\":{\"path\":\"/id\"}},{\"name\":\"Count\",\"text\":{\"path\":\"/count\"}}]}}";
            var stages = JsonSerializer.Serialize(new object[]
            {
                new { module = "xml-parts-render", settings = new Dictionary<string, string> { ["rootName"] = "Root", ["rootNamespace"] = "urn:parts", ["partNames"] = "source,index", ["outputName"] = "parts.xml" } },
                new { module = "structured-xml-map-render", settings = new Dictionary<string, string> { ["mappingJson"] = JsonSerializer.Serialize(mapping, ParsedDataMapping.JsonOptions), ["shapeJson"] = shape } }
            });
            var native = new NativeFlowEditorModel
            {
                Durable = true,
                Nodes = [new() { Id = "named-map", Kind = "Render", Module = "render-pipeline", InputMessages = ["first", "second"], MessageName = "mapped", Settings = new() { ["stagesJson"] = stages } }]
            };
            var flow = new PipelineDefinition
            {
                Id = "native-named-preview", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(native, JsonSerializerOptions.Web) } }],
                Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, TestContext.Current.CancellationToken);
            var direct = await NativeNamedRenderPreview.EvaluateAsync(new(flow.Augments[0].Settings["flowJson"], "named-map",
                [new("first", "input-1.xml", "<first><Id>42</Id></first>", "application/xml", new()),
                 new("second", "input-2.xml", "<second><Count>2</Count></second>", "application/xml", new())]),
                app.Services.GetRequiredService<IRenderModuleInvoker>(), TestContext.Current.CancellationToken);
            Assert.Contains("<Id>42</Id>", direct.Output.Content);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using var context = await browser.NewContextAsync(new() { BaseURL = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() });
            var page = await context.NewPageAsync();
            await page.GotoAsync("/designer/native-named-preview");
            await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();

            var summary = page.GetByText("Preview this native named-message renderer with synthetic inputs", new() { Exact = true });
            await Expect(summary).ToBeVisibleAsync();
            await summary.ClickAsync();
            await page.GetByLabel("Named input content 1").FillAsync("<first><Id>42</Id></first>");
            await page.GetByLabel("Named input content 2").FillAsync("<second><Count>2</Count></second>");
            await page.GetByRole(AriaRole.Button, new() { Name = "Preview named-message mapping", Exact = true }).ClickAsync();
            var result = page.GetByRole(AriaRole.Status, new() { Name = "Native named-message preview result" });
            await Expect(result).ToContainTextAsync("first, second");
            await Expect(result).ToContainTextAsync("mapped");
            await Expect(result).ToContainTextAsync("<Id>42</Id>");
            await Expect(result).ToContainTextAsync("<Count>2</Count>");
            await Expect(result).ToContainTextAsync("No preceding flow statements");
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
