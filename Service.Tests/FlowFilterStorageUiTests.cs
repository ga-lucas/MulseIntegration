using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using FlowsPage = Mulse.Ui.Components.Pages.Flows;

namespace Service.Tests;

public sealed class FlowFilterStorageUiTests
{
    [Fact]
    public async Task CategoryControl_PersistsOnChangeAndClearAcrossRenderedPages()
    {
        var browser = new BrowserStorage();
        using var http = new HttpClient(new FlowHandler()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IJSRuntime>(browser)
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<NavigationManager>(new TestNavigation()).BuildServiceProvider();
        await using var renderer = new FlowRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var first = await renderer.MountAsync();
            await renderer.ChangeAsync(first, "Category", "category:Sales");
            Assert.Contains("category:Sales", browser.Value);
            Assert.Contains("1 of 2 flow(s) match", renderer.Text(first));
            var reopened = await renderer.MountAsync();
            Assert.Contains("1 of 2 flow(s) match", renderer.Text(reopened));
            await renderer.ClickAsync(reopened, "Clear filters");
            Assert.Null(browser.Value);
            Assert.Contains("2 of 2 flow(s) match", renderer.Text(reopened));
            var cleared = await renderer.MountAsync();
            Assert.Contains("2 of 2 flow(s) match", renderer.Text(cleared));
        });
    }

    [Fact]
    public async Task FiltersAndSort_RestoreAcrossPageInstancesAndClearStoredSelection()
    {
        var browser = new BrowserStorage();
        var first = Page(browser);
        Set(first, "_search", "sql");
        Set(first, "_categoryFilter", "category:Sales");
        Set(first, "_statusFilter", "enabled");
        Set(first, "_triggerFilter", "Interval");
        Set(first, "_moduleFilter", "sql-fetch");
        Set(first, "_unresolvedOnly", true);
        Set(first, "_descending", true);
        await Call(first, "SaveFiltersAsync");

        var second = Page(browser);
        await Call(second, "RestoreFiltersAsync");
        Assert.Equal("sql", Get(second, "_search"));
        Assert.Equal("category:Sales", Get(second, "_categoryFilter"));
        Assert.Equal("enabled", Get(second, "_statusFilter"));
        Assert.Equal("Interval", Get(second, "_triggerFilter"));
        Assert.Equal("sql-fetch", Get(second, "_moduleFilter"));
        Assert.Equal(true, Get(second, "_unresolvedOnly"));
        Assert.Equal(true, Get(second, "_descending"));
        Set(second, "_flows", new FlowViewModel[]
        {
            new("Orders", true, "Interval", null, false, ["input"], ["parsed"], ["sql-fetch"], ["json-parse"], [], ["json-render"], ["http-deliver"], [], [], [], [], Category: "Sales"),
            new("Invoice", true, "Interval", null, false, ["input"], ["parsed"], ["sql-fetch"], ["json-parse"], [], ["json-render"], ["http-deliver"], [], [], [], [], Category: "Finance")
        });
        Set(second, "_configUsages", new ConfigReferenceUsageViewModel[] { new("path", "Orders", "fetch", false) });
        var filtered = (IReadOnlyList<FlowViewModel>)second.GetType().GetProperty("FilteredFlows", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(second)!;
        Assert.Equal("Orders", Assert.Single(filtered).Id);

        await Call(second, "ClearFiltersAsync");
        Assert.Null(browser.Value);
        var third = Page(browser);
        await Call(third, "RestoreFiltersAsync");
        Assert.Equal(string.Empty, Get(third, "_categoryFilter"));
        Assert.Equal(string.Empty, Get(third, "_search"));
        Assert.Equal(false, Get(third, "_descending"));
        Assert.Equal(false, Get(third, "_unresolvedOnly"));
    }

    [Fact]
    public async Task ClearWaitsForEarlierSaveAndWins()
    {
        var browser = new BrowserStorage { DelayWrite = true };
        var page = Page(browser);
        Set(page, "_categoryFilter", "category:Sales");
        var saving = Call(page, "SaveFiltersAsync");
        await browser.WriteStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
        var clearing = Call(page, "ClearFiltersAsync");
        browser.ContinueWrite.SetResult();
        await Task.WhenAll(saving, clearing).WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(browser.Value);
    }

    [Fact]
    public async Task InvalidOrUnavailableStorage_ReportsProblemWithoutBlockingFilters()
    {
        var browser = new BrowserStorage { Value = "{invalid" };
        var page = Page(browser);
        await Call(page, "RestoreFiltersAsync");
        Assert.Equal(true, Get(page, "_filterStorageReady"));
        Assert.Contains("Unable to restore", (string)Get(page, "_filterStorageError")!);
        browser.Fail = true;
        Set(page, "_categoryFilter", "none");
        await Call(page, "SaveFiltersAsync");
        Assert.Equal("none", Get(page, "_categoryFilter"));
        Assert.Contains("Unable to save", (string)Get(page, "_filterStorageError")!);
    }

    private static FlowsPage Page(BrowserStorage browser)
    {
        var page = new FlowsPage();
        page.GetType().GetProperty("JS", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, browser);
        return page;
    }
    private static object? Get(FlowsPage page, string name) => page.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page);
    private static void Set(FlowsPage page, string name, object value) => page.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);
    private static Task Call(FlowsPage page, string name) => (Task)page.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("http://localhost/", "http://localhost/flows");
    }

    private sealed class FlowHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object data = request.RequestUri!.AbsolutePath == "/api/flows"
                ? new FlowViewModel[]
                {
                    new("Orders", true, "Interval", null, false, [], [], [], [], [], [], [], [], [], [], [], Category: "Sales"),
                    new("Invoices", true, "Interval", null, false, [], [], [], [], [], [], [], [], [], [], [], Category: "Finance")
                }
                : Array.Empty<object>();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(data, data.GetType()) });
        }
    }

#pragma warning disable BL0006
    private sealed class FlowRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        protected override void HandleException(Exception exception) => throw exception;
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<int> MountAsync()
        {
            var id = AssignRootComponentId(InstantiateComponent(typeof(FlowsPage)));
            await RenderRootComponentAsync(id, ParameterView.Empty);
            return id;
        }
        public Task ChangeAsync(int root, string label, string value)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "select") continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (!children.Any(child => child.FrameType == RenderTreeFrameType.Attribute && child.AttributeName == "value" && Equals(child.AttributeValue, value))) continue;
                    var handler = children.Single(child => child.FrameType == RenderTreeFrameType.Attribute && child.AttributeName == "onchange");
                    return DispatchEventAsync(handler.AttributeEventHandlerId, null, new ChangeEventArgs { Value = value });
                }
            }
            throw new InvalidOperationException($"Control not found: {label}. Rendered: {Text(root)}");
        }
        public Task ClickAsync(int root, string label)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (children.Any(child => child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == label))
                        return DispatchEventAsync(children.Single(child => child.FrameType == RenderTreeFrameType.Attribute && child.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
                }
            }
            throw new InvalidOperationException($"Button not found: {label}");
        }
        public string Text(int root) => string.Concat(ComponentIds(root).SelectMany(id =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            return frames.Array.Take(frames.Count).Where(frame => frame.FrameType == RenderTreeFrameType.Text).Select(frame => frame.TextContent);
        }));
        private IEnumerable<int> ComponentIds(int root)
        {
            yield return root;
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
                if (frames.Array[index].FrameType == RenderTreeFrameType.Component)
                    foreach (var id in ComponentIds(frames.Array[index].ComponentId)) yield return id;
        }
    }
#pragma warning restore BL0006

#pragma warning disable BL0016 // This test double does not invoke JavaScript.
    private sealed class BrowserStorage : IJSRuntime
    {
        public string? Value { get; set; }
        public bool Fail { get; set; }
        public bool DelayWrite { get; set; }
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);
        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (Fail) throw new JSException("Storage unavailable");
            if (identifier == "localStorage.getItem") return (T)(object?)Value!;
            if (identifier == "localStorage.setItem")
            {
                if (DelayWrite)
                {
                    WriteStarted.TrySetResult();
                    await ContinueWrite.Task.WaitAsync(cancellationToken);
                }
                Value = (string)args![1]!;
            }
            else if (identifier == "localStorage.removeItem") Value = null;
            else throw new InvalidOperationException(identifier);
            return default!;
        }
    }
#pragma warning restore BL0016
}
