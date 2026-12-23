using System.IO.Compression;
using System.Net.Http.Json;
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
using Service.Flows;
using Service.Modules;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class TypedMappingPluginWorkflowTests
{
    [Theory]
    [InlineData("record")]
    [InlineData("nested")]
    [InlineData("repeat")]
    public async Task GraphicalTypedMappingGeneratesReviewsPreviewsAndPersistsThroughRestart(string scope)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-typed-map-browser-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory); Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null; IPlaywright? playwright = null; IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var source = scope == "nested" ? "/order" : "";
            var map = new ParsedDataMap { InputFields = [scope == "repeat" ? "/orders" : source], OutputFields = [scope == "repeat" ? "/rows" : "/summary"] };
            if (scope == "repeat") map.Fields.Add(new() { Kind = "Array", SourcePath = "/orders", TargetPath = "/rows", InputFields = [""], OutputFields = ["/summary"] });
            var original = JsonSerializer.Serialize(map, ParsedDataMapping.JsonOptions);
            var flow = new PipelineDefinition
            {
                Id = "browser-typed-map", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = original, ["custom"] = "preserved" } }],
                Deliveries = [new() { Render = new() { Module = "json-render" }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            const string order = """{"orderId":"ENTRYLEVEL-A","lines":[{"sku":"X","quantity":2,"unitPrice":3.5}]}""";
            const string second = """{"orderId":"ENTRYLEVEL-B","lines":[{"sku":"Y","quantity":1,"unitPrice":4}]}""";
            var sample = scope switch { "nested" => "{\"order\":" + order + "}", "repeat" => "{\"orders\":[" + order + "," + second + "]}", _ => order };
            playwright = await Playwright.CreateAsync(); browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var packagePath = SamplePluginPath();
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app) }))
            {
                var page = await context.NewPageAsync(); await page.SetViewportSizeAsync(1600, 1200);
                await page.GotoAsync("/designer/browser-typed-map"); await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor", Exact = true });
                var views = editor.GetByRole(AriaRole.Group, new() { Name = "Map representation", Exact = true });
                Task View(string view) => views.GetByRole(AriaRole.Button, new() { Name = view, Exact = true }).ClickAsync();
                await View("Protocol"); await editor.GetByLabel("Protocol parsed sample input").FillAsync(sample);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Discover input fields", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("transient paths across", new() { Exact = false })).ToBeVisibleAsync();
                await editor.GetByText("Build a custom mapping plugin (developer)", new() { Exact = true }).ClickAsync();
                if (scope != "record") await editor.GetByLabel("Plugin input example scope").SelectOptionAsync(new SelectOptionValue { Label = scope == "nested" ? "/order" : "/orders/0" });
                await editor.GetByRole(AriaRole.Button, new() { Name = "Generate mapping plugin starter", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Download plugin starter ZIP", Exact = true })).ToBeVisibleAsync();
                await editor.GetByText("Generated C# source", new() { Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Generated mapping plugin C#")).ToContainTextAsync("TypedTransformModule<InputData, OutputData>");
                var generatedSource = await editor.GetByLabel("Generated mapping plugin C#").InputValueAsync();
                Assert.Contains("JsonPropertyName(\"orderId\")", generatedSource); Assert.DoesNotContain("ENTRYLEVEL", generatedSource);
                var downloadTask = page.WaitForDownloadAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Download plugin starter ZIP", Exact = true }).ClickAsync();
                var download = await downloadTask; var downloadPath = Path.Combine(directory, "starter.zip"); await download.SaveAsAsync(downloadPath);
                using (var archive = ZipFile.OpenRead(downloadPath))
                {
                    Assert.Contains(archive.Entries, entry => entry.FullName == "CustomMap.csproj");
                    using var reader = new StreamReader(archive.GetEntry("CustomMap.cs")!.Open());
                    Assert.Equal(generatedSource, await reader.ReadToEndAsync(token), ignoreLineEndingDifferences: true);
                }
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings["mappingJson"]);
                using var http = new HttpClient { BaseAddress = new Uri(Address(app)) };
                using var install = await http.PostAsJsonAsync("/api/module-packages", new { id = "typed-browser-plugin", assemblyPath = packagePath, enabled = true }, token);
                Assert.True(install.IsSuccessStatusCode, await install.Content.ReadAsStringAsync(token));
                await editor.GetByText("Use an installed module's output structure", new() { Exact = true }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Refresh installed modules", Exact = true }).ClickAsync();
                await editor.GetByLabel("Module output contract source").SelectOptionAsync("sample-plugin-typed-map");
                var protocolContract = editor.GetByRole(AriaRole.Region, new() { Name = "Installed module data contract", Exact = true });
                await protocolContract.GetByRole(AriaRole.Button, new() { Name = "Refresh installed contract", Exact = true }).ClickAsync();
                await Expect(protocolContract.GetByText("Contract version 1", new() { Exact = false })).ToBeVisibleAsync();
                await protocolContract.GetByRole(AriaRole.Button, new() { Name = "Use output fields as input hints", Exact = true }).ClickAsync();
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings["mappingJson"]);
                await View("Design");
                if (scope == "repeat")
                {
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /rows", Exact = true }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Open selected child scope", Exact = true }).ClickAsync();
                }
                var sourceNode = editor.GetByRole(AriaRole.Button, new() { Name = "Select source " + (source.Length == 0 ? "(whole record)" : source), Exact = true });
                var targetNode = editor.GetByRole(AriaRole.Button, new() { Name = "Select target /summary", Exact = true });
                await sourceNode.ScrollIntoViewIfNeededAsync(); await targetNode.ScrollIntoViewIfNeededAsync();
                await Expect(sourceNode).ToBeVisibleAsync(); await Expect(targetNode).ToBeVisibleAsync(); await sourceNode.DragToAsync(targetNode);
                var connection = editor.GetByRole(AriaRole.Button, new() { Name = "Select connection to /summary", Exact = true }); await Expect(connection).ToBeVisibleAsync(); await connection.ClickAsync();
                var transforms = editor.GetByRole(AriaRole.Region, new() { Name = "Selected parsed-data connection transforms", Exact = true });
                await transforms.GetByText("Add a custom typed mapping", new() { Exact = true }).ClickAsync();
                await transforms.GetByRole(AriaRole.Button, new() { Name = "Refresh installed mapping plugins", Exact = true }).ClickAsync();
                await transforms.GetByLabel("Choose typed mapping plugin").SelectOptionAsync("sample-plugin-typed-map");
                var contract = transforms.GetByRole(AriaRole.Region, new() { Name = "Installed module data contract", Exact = true });
                await contract.GetByRole(AriaRole.Button, new() { Name = "Refresh installed contract", Exact = true }).ClickAsync();
                await Expect(contract.GetByText("Contract version 1", new() { Exact = false })).ToBeVisibleAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(0);
                await contract.GetByRole(AriaRole.Button, new() { Name = "Use this reviewed contract", Exact = true }).ClickAsync();
                await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(1);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo map edit", Exact = true }).ClickAsync();
                await connection.ClickAsync(); await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(0);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Redo map edit", Exact = true }).ClickAsync();
                await connection.ClickAsync(); await Expect(transforms.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(1);
                await View("Test");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview parsed-data mapping", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Alert)).ToContainTextAsync("AllowTrustedPlugins=true");
                await editor.GetByLabel("I trust and explicitly allow parser and transform plugins to execute for sample inspection and mapping preview").CheckAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview parsed-data mapping", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("ENTRYLEVEL-A");
                if (scope == "repeat") await Expect(editor.GetByLabel("Mapped preview")).ToContainTextAsync("ENTRYLEVEL-B");
                Assert.Equal(original, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings["mappingJson"]);
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-typed-map'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token); app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            await app.Services.GetRequiredService<IModuleCatalog>().SynchronizeAsync(token);
            var saved = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments[0].Settings;
            Assert.Equal("preserved", saved["custom"]); Assert.DoesNotContain("ENTRYLEVEL", saved["mappingJson"]);
            var definition = JsonSerializer.Deserialize<ParsedDataMap>(saved["mappingJson"], ParsedDataMapping.JsonOptions)!;
            var field = Assert.Single(scope == "repeat" ? Assert.Single(definition.Fields).Fields : definition.Fields);
            var step = Assert.Single(field.TransformChain); Assert.Equal("sample-plugin-typed-map", step.Module); Assert.Equal(64, step.Settings["__dataContract"].Length);
            Assert.DoesNotContain("/lineCount", definition.InputFields);
            var result = await ParsedDataMapping.MapAsync(saved["mappingJson"], sample, "Json", token, app.Services.GetRequiredService<IModuleInvoker>(), new("test", "typed-mapping", DateTimeOffset.UnixEpoch));
            using (var json = JsonDocument.Parse(result))
            {
                var summaries = scope == "repeat" ? json.RootElement[0].GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("summary")).ToArray() : [json.RootElement[0].GetProperty("summary")];
                Assert.Equal(scope == "repeat" ? new[] { "ENTRYLEVEL-A", "ENTRYLEVEL-B" } : new[] { "ENTRYLEVEL-A" }, summaries.Select(summary => summary.GetProperty("orderId").GetString()));
                Assert.Equal(7m, summaries[0].GetProperty("total").GetDecimal());
            }
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app) });
            var reopenedPage = await reopened.NewPageAsync(); await reopenedPage.GotoAsync("/designer/browser-typed-map");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor", Exact = true });
            await reopenedEditor.GetByRole(AriaRole.Group, new() { Name = "Map representation", Exact = true }).GetByRole(AriaRole.Button, new() { Name = "Test", Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("Mapping sample data")).ToHaveValueAsync("");
            await Expect(reopenedEditor.GetByLabel("I trust and explicitly allow parser and transform plugins to execute for sample inspection and mapping preview")).Not.ToBeCheckedAsync();
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync(); playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static string Address(WebApplication app) => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
    private static string SamplePluginPath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Mulse.slnx"))) root = root.Parent;
        var path = Path.Combine(root?.FullName ?? throw new InvalidOperationException("Repository root was not found."), "Service", "plugins", "Mulse.SamplePlugin", "net11.0", "Mulse.SamplePlugin.dll");
        Assert.True(File.Exists(path), "Build the sample plugin before running typed mapping acceptance."); return path;
    }
}
