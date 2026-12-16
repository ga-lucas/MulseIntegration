using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class XmlMapPreviewStaleResponseTests
{
    [Fact]
    public async Task OlderPreviewCompletingLast_DoesNotClearNewerPublishedResult()
    {
        var handler = new GatedPreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = CreatePreview(http);

        var first = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.Gates[0].Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "edited input" });
        var second = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.Gates[1].Entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        handler.Gates[1].Release.TrySetResult();
        await second.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("result-2", Assert.IsType<XmlMapWorkspaceResponseViewModel>(Field(preview, "_preview").GetValue(preview)).OutputXml);

        handler.Gates[0].Release.TrySetResult();
        await first.WaitAsync(TestContext.Current.CancellationToken);

        Assert.Equal("result-2", Assert.IsType<XmlMapWorkspaceResponseViewModel>(Field(preview, "_preview").GetValue(preview)).OutputXml);
    }

    [Fact]
    public async Task OlderPreviewCompletingWhileNewerPending_DoesNotClearBusyState()
    {
        var handler = new GatedPreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = CreatePreview(http);

        var first = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.Gates[0].Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Invoke(preview, "SetSampleInput", new ChangeEventArgs { Value = "edited input" });
        var second = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.Gates[1].Entered.Task.WaitAsync(TestContext.Current.CancellationToken);

        handler.Gates[0].Release.TrySetResult();
        await first.WaitAsync(TestContext.Current.CancellationToken);

        try
        {
            Assert.True((bool)Field(preview, "_busy").GetValue(preview)!);
        }
        finally
        {
            handler.Gates[1].Release.TrySetResult();
            await second.WaitAsync(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerSwitch_RejectsLatePreviewAndRestoresOnlyOwnersFixtures(bool explicitOwner)
    {
        var handler = new GatedPreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = CreatePreview(http);
        var firstSettings = (Dictionary<string, string>)Property(preview, "Settings").GetValue(preview)!;
        var firstOwner = explicitOwner ? new object() : firstSettings;
        var secondSettings = new Dictionary<string, string>(firstSettings);
        var secondOwner = explicitOwner ? new object() : secondSettings;
        if (explicitOwner) { Property(preview, "Owner").SetValue(preview, firstOwner); Invoke(preview, "OnParametersSet"); }
        Field(preview, "_sample").SetValue(preview, "<First />");
        Field(preview, "_expected").SetValue(preview, "<Expected />");
        Field(preview, "_selection").SetValue(preview, "first-choice");
        Field(preview, "_copy").SetValue(preview, "first stylesheet");
        Field(preview, "_useCopy").SetValue(preview, true);
        Field(preview, "_partsRootName").SetValue(preview, "FirstRoot");
        var parts = (System.Collections.IList)Field(preview, "_parts").GetValue(preview)!;
        Property(parts[0]!, "Content").SetValue(parts[0], "<FirstPart />");
        var pending = (Task)Invoke(preview, "PreviewAsync")!;
        await handler.Gates[0].Entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Field(preview, "_useMultiInput").SetValue(preview, true);
        if (explicitOwner)
        {
            Property(preview, "Settings").SetValue(preview, new Dictionary<string, string>(firstSettings));
            Invoke(preview, "OnParametersSet");
            Assert.True((bool)Field(preview, "_busy").GetValue(preview)!);
            Assert.Equal("<First />", Field(preview, "_sample").GetValue(preview));
        }
        Property(preview, "Settings").SetValue(preview, secondSettings);
        if (explicitOwner) Property(preview, "Owner").SetValue(preview, secondOwner);
        Invoke(preview, "OnParametersSet");
        Assert.False((bool)Field(preview, "_busy").GetValue(preview)!);
        Assert.Equal("", Field(preview, "_sample").GetValue(preview));
        Assert.Equal("", Field(preview, "_expected").GetValue(preview));
        Assert.Equal("", Field(preview, "_copy").GetValue(preview));
        Assert.False((bool)Field(preview, "_useCopy").GetValue(preview)!);
        Assert.False((bool)Field(preview, "_useMultiInput").GetValue(preview)!);
        Assert.Equal("<Input0 />", Property(parts[0]!, "Content").GetValue(parts[0]));
        Field(preview, "_sample").SetValue(preview, "<Second />");
        Property(preview, "Settings").SetValue(preview, firstSettings);
        if (explicitOwner) Property(preview, "Owner").SetValue(preview, firstOwner);
        Invoke(preview, "OnParametersSet");
        handler.Gates[0].Release.TrySetResult();
        await pending.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Null(Field(preview, "_preview").GetValue(preview));
        Assert.Null(Field(preview, "_runtimePreview").GetValue(preview));
        Assert.Equal("<First />", Field(preview, "_sample").GetValue(preview));
        Assert.Equal("<Expected />", Field(preview, "_expected").GetValue(preview));
        Assert.Equal("first-choice", Field(preview, "_selection").GetValue(preview));
        Assert.Equal("first stylesheet", Field(preview, "_copy").GetValue(preview));
        Assert.True((bool)Field(preview, "_useCopy").GetValue(preview)!);
        Assert.True((bool)Field(preview, "_useMultiInput").GetValue(preview)!);
        Assert.Equal("FirstRoot", Field(preview, "_partsRootName").GetValue(preview));
        Assert.Equal("<FirstPart />", Property(parts[0]!, "Content").GetValue(parts[0]));
        Property(preview, "Settings").SetValue(preview, secondSettings);
        if (explicitOwner) Property(preview, "Owner").SetValue(preview, secondOwner);
        Invoke(preview, "OnParametersSet");
        Assert.Equal("<Second />", Field(preview, "_sample").GetValue(preview));
        Assert.Equal(firstSettings, secondSettings);
    }

    [Fact]
    public void JoinSettingsChange_InvalidatesPublishedResultAndPluginConsent()
    {
        using var preview = new JoinMappingPreview();
        var settings = new Dictionary<string, string> { ["mappingJson"] = "[]" };
        Property(preview, "Settings").SetValue(preview, settings);
        Invoke(preview, "OnParametersSet");
        Field(preview, "_preview").SetValue(preview, new MappingRuntimePreviewResponseViewModel(1, "join", "Synthetic", [], new(0, 0), null));
        Field(preview, "_allowTrustedPlugins").SetValue(preview, true);
        Invoke(preview, "OnParametersSet");
        Assert.NotNull(Field(preview, "_preview").GetValue(preview));
        settings["mappingJson"] = "[{\"sourceKind\":\"Transform\"}]";
        Invoke(preview, "OnParametersSet");
        Assert.Null(Field(preview, "_preview").GetValue(preview));
        Assert.False((bool)Field(preview, "_allowTrustedPlugins").GetValue(preview)!);
    }

    private static XmlMapPreview CreatePreview(HttpClient http)
    {
        var preview = new XmlMapPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "xml-mapping-render");
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string> { ["mappingJson"] = "{}" });
        Invoke(preview, "OnParametersSet");
        return preview;
    }

    private static FieldInfo Field(object target, string name)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static PropertyInfo Property(object target, string name)
        => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

    private static object? Invoke(object target, string name, params object?[] args)
        => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private sealed class GatedPreviewHandler : HttpMessageHandler
    {
        public PreviewGate[] Gates { get; } = [new(), new()];
        private int _requestCount;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _requestCount) - 1;
            if ((uint)index >= (uint)Gates.Length)
                throw new InvalidOperationException("Unexpected extra preview request.");

            var gate = Gates[index];
            gate.Entered.TrySetResult();
            await gate.Release.Task.WaitAsync(cancellationToken);
            var result = new XmlMapWorkspaceResponseViewModel($"result-{index + 1}", null, null, "xml-mapping-render", null);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(result, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
        }
    }

    private sealed class PreviewGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
