using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class JoinPreviewPluginPolicyUiTests
{
    [Theory]
    [InlineData("3")]
    [InlineData("\"3\"")]
    [InlineData("\"Transform\"")]
    [InlineData("\"transform\"")]
    public async Task TransformEnumRepresentations_ShowAcknowledgmentAndAllowPreview(string sourceKind)
    {
        var handler = new PreviewHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        var client = new MulseApiClient(http);
        var settings = new Dictionary<string, string> { ["mappingJson"] = "[{\"SourceKind\":" + sourceKind + ",\"transformModule\":\"trusted\"}]" };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(client).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<JoinMappingPreview>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Settings"] = settings }));
            Assert.Contains("I trust and explicitly allow transform plugins", rendered.ToHtmlString());
        });
        using var preview = new JoinMappingPreview();
        Property(preview, "ApiClient").SetValue(preview, client);
        Property(preview, "Settings").SetValue(preview, settings);
        Property(preview, "LeftSourceId").SetValue(preview, "left");
        Property(preview, "RightSourceId").SetValue(preview, "right");
        Field(preview, "_leftSample").SetValue(preview, "{}");
        Field(preview, "_rightSample").SetValue(preview, "{}");
        await (Task)Invoke(preview, "PreviewAsync")!;
        Assert.Null(handler.RuntimeRequest);
        Assert.Contains("Explicitly allow", (string)Field(preview, "_error").GetValue(preview)!);
        Field(preview, "_allowTrustedPlugins").SetValue(preview, true);
        await (Task)Invoke(preview, "PreviewAsync")!;
        Assert.True(handler.RuntimeRequest!.AllowTrustedPlugins);
        Assert.NotNull(Field(preview, "_preview").GetValue(preview));
    }

    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, null);

    private sealed class PreviewHandler : HttpMessageHandler
    {
        public MappingRuntimePreviewRequestViewModel? RuntimeRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RuntimeRequest = await request.Content!.ReadFromJsonAsync<MappingRuntimePreviewRequestViewModel>(cancellationToken);
            var response = new MappingRuntimePreviewResponseViewModel(1, RuntimeRequest!.Backend, "Synthetic", [],
                new(2, 0, 1, 1, 0, 1, 0, "Left", "FanOut"), null);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }
}
