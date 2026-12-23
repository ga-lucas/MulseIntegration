using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class XsltSourceExportTests
{
    [Fact]
    public async Task Download_ExportsExactCurrentDraftWithoutChangingSettings()
    {
        var browser = new Browser();
        var activator = new Activator();
        await using var services = Services(browser, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var settings = new Dictionary<string, string> { ["xsltText"] = "<?xml version='1.0' encoding='UTF-8'?><x>é &amp; text</x>\r\n", ["other"] = "keep" };
            await renderer.RenderComponentAsync<XsltSourceExport>(Parameters(settings));
            await Export(activator.Component!);
            Assert.Equal("mapping.xslt", browser.FileName);
            Assert.Equal("application/xslt+xml;charset=utf-8", browser.ContentType);
            Assert.Equal(settings["xsltText"], Encoding.UTF8.GetString(Convert.FromBase64String(browser.Content!)));
            Assert.Equal("keep", settings["other"]);
            Assert.Contains("not saved", Field(activator.Component!, "_status"));
        });
    }

    [Theory]
    [InlineData("<?xml version='1.0' encoding='utf-16'?><x/>", "", "non-UTF-8")]
    [InlineData("<x/>", "server.xslt", "without a Service path")]
    [InlineData("", "", "Provide inline")]
    public async Task InvalidInput_DoesNotDownload(string source, string path, string error)
    {
        var browser = new Browser();
        var activator = new Activator();
        await using var services = Services(browser, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<XsltSourceExport>(Parameters(new() { ["xsltText"] = source, ["xsltPath"] = path }));
            await Export(activator.Component!);
            Assert.Null(browser.Content);
            Assert.Contains(error, Field(activator.Component!, "_error"));
        });
    }

    [Fact]
    public async Task DelayedImport_CannotDownloadAfterOwnerChange()
    {
        var browser = new Browser { Pause = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var activator = new Activator();
        await using var services = Services(browser, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<XsltSourceExport>(Parameters(new() { ["xsltText"] = "<first/>" })));
        var pending = renderer.Dispatcher.InvokeAsync(() => Export(activator.Component!));
        await browser.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        await renderer.Dispatcher.InvokeAsync(() => activator.Component!.SetParametersAsync(Parameters(new() { ["xsltText"] = "<second/>" })));
        browser.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(browser.Content);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedOrInvalidUnicode_IsRejected(bool oversized)
    {
        var browser = new Browser();
        var activator = new Activator();
        await using var services = Services(browser, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var source = oversized ? new string('x', 1_000_001) : "<x>\ud800</x>";
            await renderer.RenderComponentAsync<XsltSourceExport>(Parameters(new() { ["xsltText"] = source }));
            await Export(activator.Component!);
            Assert.Contains(oversized ? "1,000,000" : "invalid Unicode", Field(activator.Component!, "_error"));
            Assert.Null(browser.Content);
        });
    }

    [Fact]
    public async Task AncestorRevisionChange_BlocksDelayedDownload()
    {
        var browser = new Browser { Pause = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var activator = new Activator();
        await using var services = Services(browser, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var workspace = new MappingWorkspaceSession(); workspace.BeginDraft("flow");
        var settings = new Dictionary<string, string> { ["xsltText"] = "<x/>" };
        var scope = workspace.GetOwner(workspace.Root, settings, "map");
        var parameters = ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings, ["Workspace"] = workspace, ["OwnerScope"] = scope });
        await renderer.Dispatcher.InvokeAsync(async () => await renderer.RenderComponentAsync<XsltSourceExport>(parameters));
        var pending = renderer.Dispatcher.InvokeAsync(() => Export(activator.Component!));
        await browser.Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        workspace.RecordMutation(workspace.Root.Identity);
        browser.Pause.SetResult(true);
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(browser.Content);
        Assert.Contains("owner changed", Field(activator.Component!, "_error"));
    }

    [Fact]
    public async Task DownloadFailure_IsReported()
    {
        var browser = new Browser { Fail = true };
        var activator = new Activator();
        await using var services = Services(browser, activator);
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            await renderer.RenderComponentAsync<XsltSourceExport>(Parameters(new() { ["xsltText"] = "<x/>" }));
            await Export(activator.Component!);
            Assert.Contains("Unable to download XSLT", Field(activator.Component!, "_error"));
            Assert.Null(browser.Content);
        });
    }

    private static ServiceProvider Services(Browser browser, Activator activator) => new ServiceCollection().AddLogging()
        .AddSingleton<IJSRuntime>(browser).AddSingleton<IComponentActivator>(activator).BuildServiceProvider();
    private static ParameterView Parameters(Dictionary<string, string> settings) => ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings });
    private static Task Export(XsltSourceExport component) => (Task)typeof(XsltSourceExport).GetMethod("ExportAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(component, null)!;
    private static string Field(XsltSourceExport component, string name) => (string)typeof(XsltSourceExport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(component)!;
    private sealed class Activator : IComponentActivator
    {
        public XsltSourceExport? Component { get; private set; }
        public IComponent CreateInstance(Type type)
        {
            var component = (IComponent)System.Activator.CreateInstance(type)!;
            if (component is XsltSourceExport export) Component = export;
            return component;
        }
    }
#pragma warning disable BL0016 // This test double does not invoke JavaScript.
    private sealed class Browser : IJSRuntime, IJSObjectReference
    {
        public TaskCompletionSource<bool>? Pause { get; init; }
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Fail { get; init; }
        public string? FileName { get; private set; }
        public string? ContentType { get; private set; }
        public string? Content { get; private set; }
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => InvokeAsync<T>(identifier, CancellationToken.None, args);
        public async ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (identifier == "import")
            {
                Entered.TrySetResult(true);
                if (Pause is not null) await Pause.Task.WaitAsync(cancellationToken);
                return (T)(object)this;
            }
            if (identifier == "downloadFile")
            {
                if (Fail) throw new JSException("download failed");
                FileName = (string)args![0]!;
                ContentType = (string)args[1]!;
                Content = (string)args[2]!;
                return default!;
            }
            throw new InvalidOperationException("Unexpected JavaScript invocation: " + identifier);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
#pragma warning restore BL0016
}
