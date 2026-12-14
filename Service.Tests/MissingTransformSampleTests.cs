using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Modules.ControlFlow;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Service.Assist;
using Service.Execution;
using Service.Models;

namespace Service.Tests;

public sealed class MissingTransformSampleTests
{
    private const string ModuleId = "sample-partner-code-normalize";

    private static Task<string> ReadSampleAsync() => File.ReadAllTextAsync(
        Path.Combine(AppContext.BaseDirectory, "samples", "missing-transform", "native-flow.json"),
        TestContext.Current.CancellationToken);

    [Fact]
    public async Task SampleIsEditableAndOffersTheMissingTransformPrompt()
    {
        var json = await ReadSampleAsync();
        var definition = NativeFlowDefinition.Read(json);
        var editor = JsonSerializer.Deserialize<NativeFlowEditorModel>(json, JsonSerializerOptions.Web);
        Assert.NotNull(editor);
        Assert.Equal(definition.Nodes.Count, editor.Nodes.Count);
        Assert.Null(editor.Nodes[3].Expression!.Literal);

        var catalog = new ReadOnlyCatalog();
        var missing = Assert.Single(new AssistExplainer(catalog).ExplainFlow(json).MissingModules!);
        Assert.Equal((ModuleId, "Transform"), (missing.Module, missing.Kind));
        var prompt = new AssistModuleAuthoring(catalog).Build(json, ModuleId, "Normalize partner codes.");
        Assert.Contains("ITransformModule", prompt.Prompt);
        Assert.Contains("passes 1 argument(s)", prompt.Prompt);
    }

    [Fact]
    public async Task NativeEditorOpensTheSampleAndShowsTheExpectedMissingModuleWarning()
    {
        var json = await ReadSampleAsync();
        await using var services = new ServiceCollection().AddLogging().AddSingleton<Microsoft.JSInterop.IJSRuntime, NoJs>().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<NativeFlowEditor>(
            ParameterView.FromDictionary(new Dictionary<string, object?> { ["Value"] = json, ["Modules"] = Array.Empty<ModuleViewModel>() }))).ToHtmlString());
        Assert.DoesNotContain("Original JSON is preserved", html);
        Assert.Contains("Some nodes are incomplete", html);
        Assert.Contains("Explain this flow", html);
    }

    [Fact]
    public async Task IsolatedSampleRequiresAMockAndWritesItsResultToMetadata()
    {
        var json = await ReadSampleAsync();
        var input = new NativeFlowTestPayload("sample.json", "{}", "application/json", new() { ["group"] = "test", ["messageId"] = "1" });
        var request = new NativeFlowTestRequest(json, input, []);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NativeFlowTestRunner.RunAsync(request, TestContext.Current.CancellationToken));
        Assert.Contains("No explicit Transform mock", error.Message);

        request.Mocks.Add(new("Transform", ModuleId, new("result.txt", "AC42", "text/plain", new())));
        var result = await NativeFlowTestRunner.RunAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal("Continue", result.Status);
        var call = Assert.Single(result.Calls);
        Assert.Equal(ModuleId, call.Module);
        Assert.Equal("\"  ac-42  \"", Assert.Single(call.Input).Content);
        Assert.Equal("AC42", Assert.Single(result.Output).Metadata["normalizedPartnerCode"]);
    }

    private sealed class NoJs : Microsoft.JSInterop.IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => throw new NotSupportedException();
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotSupportedException();
    }
}
