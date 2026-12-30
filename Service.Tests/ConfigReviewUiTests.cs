using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using ConfigPage = Mulse.Ui.Components.Pages.ConfigValues;

namespace Service.Tests;

public sealed class ConfigReviewUiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static ConfigReviewViewModel Review()
        => new(2, 2, 1, 1,
        [
            new("missing", "Blocker", "sftp-host", "'sftp-host' is used by 1 flow(s) but has no stored value <b>x</b>", "Cannot run.", ["sftp_host"], ["orders"], "Enter a value."),
            new("unused", "Info", "old-key", "'old-key' is not used by any saved flow", "Maybe old.", [], [], "Delete it if not needed.")
        ], ["Only names are shown."]);

    [Fact]
    public async Task TheCheckRunsOnlyWhenAskedForAndShowsNamesEscaped()
    {
        await Render(Review(), async (page, rendered, handler) =>
        {
            var before = rendered.ToHtmlString();
            Assert.Contains("data-testid=\"config-review-open\"", before);
            Assert.Equal(0, handler.Requests);

            await Invoke(page, "ShowReviewAsync");
            var html = rendered.ToHtmlString();

            Assert.Equal(1, handler.Requests);
            Assert.Contains("1 missing, 1 unused, 2 finding(s) in all", html);
            Assert.Contains("&lt;b&gt;x&lt;/b&gt;", html);
            Assert.Contains("Similar names: sftp_host", html);
            Assert.Contains("Flows: orders", html);
            Assert.Contains("Only names are shown.", html);
        });
    }

    [Fact]
    public async Task ACleanCheckSaysSoPlainly()
    {
        await Render(new(3, 3, 0, 0, [], []), async (page, rendered, _) =>
        {
            await Invoke(page, "ShowReviewAsync");

            Assert.Contains("Nothing to report for 3 stored value(s) and 3 referenced name(s).", rendered.ToHtmlString());
        });
    }

    [Fact]
    public async Task AnUnavailableCheckIsAQuietHintAndThePageStillWorks()
    {
        await Render(null, async (page, rendered, _) =>
        {
            await Invoke(page, "ShowReviewAsync");
            var html = rendered.ToHtmlString();

            Assert.Contains("data-testid=\"config-review-unavailable\"", html);
            Assert.Contains("Stored values", html);
        });
    }

    [Fact]
    public async Task ClosingTheCheckBringsBackTheButton()
    {
        await Render(Review(), async (page, rendered, _) =>
        {
            await Invoke(page, "ShowReviewAsync");
            await Invoke(page, "CloseReview");
            await Task.Yield();
            var html = rendered.ToHtmlString();

            Assert.Contains("data-testid=\"config-review-open\"", html);
            Assert.DoesNotContain("config-review-summary", html);
        });
    }

    [Fact]
    public async Task StoredImportedMap_OffersXsltButNotRetiredXmlEditor()
    {
        const string reference = "biztalk-map.Order";
        var handler = new Handler();
        handler.Values[reference] = new(reference, "<xsl:stylesheet />", Guid.NewGuid());
        await Render(null, (page, rendered, _) =>
        {
            var html = rendered.ToHtmlString();
            Assert.Contains("Edit XSLT visually", html);
            Assert.DoesNotContain("Edit XML map visually", html);
            return Task.CompletedTask;
        }, handler);
    }

    [Theory]
    [InlineData("parsed-data-map", "biztalk-map.Order-shared", "mappingJson")]
    [InlineData("structured-xml-shape", "biztalk-map.Order-shared-shape", "shapeJson")]
    [InlineData("xslt-render", "biztalk-map.Order", "xsltText")]
    public async Task StoredSharedEditor_ReviewsSavesAndDetectsConflicts(string module, string reference, string key)
    {
        var original = module switch
        {
            "parsed-data-map" => JsonSerializer.Serialize(new ParsedDataMapViewModel(), Json),
            "xslt-render" => XsltVisualProposalTests.Billing,
            _ => "{\"root\":{\"name\":\"Result\"}}"
        };
        var handler = new Handler();
        handler.Values[reference] = new(reference, original, Guid.NewGuid());
        handler.Values["unrelated"] = new("unrelated", "keep", Guid.NewGuid());
        await Render(null, async (page, rendered, state) =>
        {
            var html = rendered.ToHtmlString();
            Assert.Contains(module switch { "parsed-data-map" => "Edit shared map visually", "xslt-render" => "Edit XSLT visually", _ => "Edit XML shape visually" }, html);
            Assert.DoesNotContain("Edit XML map visually", html);
            await Invoke(page, "OpenMap", state.Values[reference], module);
            if (module == "parsed-data-map") Assert.Single(state.Components.OfType<ParsedDataMappingEditor>());
            else if (module == "xslt-render")
            {
                Assert.Single(state.Components.OfType<XsltMapEditor>());
                Assert.Empty(state.Components.OfType<XmlMapEditor>());
            }
            else Assert.Single(state.Components.OfType<StructuredXmlShapeEditor>());

            var draft = typeof(ConfigPage).GetField("_mapDraft", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!;
            var settings = (Dictionary<string, string>)draft.GetType().GetProperty("Settings")!.GetValue(draft)!;
            await new EventCallback(page, (Action)(() => settings[key] = original + " ")).InvokeAsync();
            await Invoke(page, "RequestMapSave");
            Assert.Contains("Confirm shared map save", rendered.ToHtmlString());
            await Invoke(page, "SaveMapAsync");
            Assert.Equal(original + " ", state.Values[reference].Value);
            Assert.Equal("keep", state.Values["unrelated"].Value);
            await Invoke(page, "RequestMapClose");
            await Invoke(page, "OpenMap", state.Values[reference], module);
            draft = typeof(ConfigPage).GetField("_mapDraft", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(page)!;
            settings = (Dictionary<string, string>)draft.GetType().GetProperty("Settings")!.GetValue(draft)!;
            Assert.Equal(original + " ", settings[key]);

            await new EventCallback(page, (Action)(() => settings[key] = original + "  ")).InvokeAsync();
            await Invoke(page, "RequestMapSave");
            await new EventCallback(page, (Action)(() => settings[key] = original + "   ")).InvokeAsync();
            await new EventCallback(page, (Action)(() => settings[key] = original + "  ")).InvokeAsync();
            await Invoke(page, "SaveMapAsync");
            Assert.Contains("changed after review", rendered.ToHtmlString());
            Assert.Equal(original + " ", state.Values[reference].Value);
            await Invoke(page, "RequestMapSave");
            state.Values[reference] = new(reference, original, Guid.NewGuid());
            await Invoke(page, "SaveMapAsync");
            Assert.Contains("changed or was deleted", rendered.ToHtmlString());
            Assert.Equal(original, state.Values[reference].Value);
            Assert.Equal(original + "  ", settings[key]);
        }, handler);
    }

    [Fact]
    public async Task StoredSharedMap_CanCompleteAndSaveAnImportedFunctionStub()
    {
        const string reference = "biztalk-map.Order-shared";
        var map = new ParsedDataMapViewModel
        {
            CustomFunctions = [new() { Name = "Imported", Parameters = [new() { Name = "value" }] }]
        };
        var handler = new Handler();
        handler.Values[reference] = new(reference, JsonSerializer.Serialize(map, Json), Guid.NewGuid());
        await Render(null, async (page, rendered, state) =>
        {
            await Invoke(page, "OpenMap", state.Values[reference], "parsed-data-map");
            Assert.Contains("This is an unimplemented stub", rendered.ToHtmlString());
            var editor = Assert.Single(state.Components.OfType<ParsedDataMappingEditor>());
            var draft = (ParsedDataMapViewModel)typeof(ParsedDataMappingEditor).GetField("_map", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(editor)!;
            var update = typeof(ParsedDataMappingEditor).GetMethod("UpdateFormulaFunctionBody", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await new EventCallback(editor, (Action)(() => update.Invoke(editor, [draft.CustomFunctions[0], "$value"]))).InvokeAsync();
            await Invoke(page, "RequestMapSave");
            await Invoke(page, "SaveMapAsync");
            var saved = JsonSerializer.Deserialize<ParsedDataMapViewModel>(state.Values[reference].Value, Json)!;
            Assert.Equal("Parameter", saved.CustomFunctions[0].Body!.Kind);
            Assert.Equal("value", saved.CustomFunctions[0].Body!.Name);
        }, handler);
    }

    private static Task Invoke(ConfigPage page, string name, params object?[] args)
        => new EventCallback(page, (Func<Task>)(() => typeof(ConfigPage).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(page, args) as Task ?? Task.CompletedTask)).InvokeAsync();

    private static async Task Render(ConfigReviewViewModel? review, Func<ConfigPage, HtmlRootComponent, Handler, Task> test, Handler? handler = null)
    {
        handler ??= new Handler { Review = review };
        using var http = new HttpClient(handler) { BaseAddress = new("http://localhost") };
        var activator = new Activator();
        handler.Components = activator.Components;
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IComponentActivator>(activator)
            .AddSingleton<NavigationManager>(new TestNavigationManager())
            .AddSingleton<Microsoft.JSInterop.IJSRuntime>(new StaticRenderJsRuntime())
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ConfigPage>(ParameterView.Empty);
            await test(Assert.Single(activator.Components.OfType<ConfigPage>()), rendered, handler);
        });
    }

    private sealed class Activator : IComponentActivator
    {
        public List<IComponent> Components { get; } = [];

        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)System.Activator.CreateInstance(type)!;
            Components.Add(component);
            return component;
        }
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("http://localhost/", "http://localhost/");
    }

    private sealed class StaticRenderJsRuntime : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw new NotSupportedException("Static rendering must not invoke JavaScript.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw new NotSupportedException("Static rendering must not invoke JavaScript.");
    }

    private sealed class Handler : HttpMessageHandler
    {
        public ConfigReviewViewModel? Review { get; init; }
        public Dictionary<string, ConfigValueViewModel> Values { get; } = new();
        public List<IComponent> Components { get; set; } = [];

        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/config-values" && request.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Values.Values.ToArray(), options: Json) };
            if (path.StartsWith("/api/config-values/", StringComparison.Ordinal) && path.EndsWith("/if-revision", StringComparison.Ordinal) && request.Method == HttpMethod.Put)
            {
                var reference = Uri.UnescapeDataString(path["/api/config-values/".Length..^"/if-revision".Length]);
                var update = await request.Content!.ReadFromJsonAsync<RevisionUpdate>(Json, cancellationToken);
                if (update is null || !Values.TryGetValue(reference, out var current) || current.Revision != update.ExpectedRevision)
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                var revision = Guid.NewGuid();
                Values[reference] = new(reference, update.Value, revision);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { revision }, options: Json) };
            }
            if (path == "/api/workspace/encryption")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new RuntimeEncryptionViewModel(false, true, "MULSE_KEY", null), options: Json) };
            if (path == "/api/assist/config-review")
            {
                Requests++;
                return Review is null
                    ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("unavailable") }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Review, options: Json) };
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(Array.Empty<object>()) };
        }
    }

    private sealed record RevisionUpdate(Guid ExpectedRevision, string Value);
}
