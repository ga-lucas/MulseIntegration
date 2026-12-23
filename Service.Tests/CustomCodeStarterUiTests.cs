using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class CustomCodeStarterUiTests
{
    [Theory]
    [InlineData("Fetch", "IFetchModule", "FetchAsync", "AddFetch", "Fetch")]
    [InlineData("Parse", "IParseModule", "ParseAsync", "AddParse", "Parse")]
    [InlineData("Augment", "IOrchestrationAugmentModule", "AugmentAsync", "AddOrchestrationAugment", "OrchestrationAugment")]
    [InlineData("Render", "IRenderModule", "RenderAsync", "AddRender", "Render")]
    [InlineData("Deliver", "IDeliverModule", "DeliverAsync", "AddDeliver", "Deliver")]
    [InlineData("Transform", "ITransformModule", "InvokeAsync", "AddTransform", "Transform")]
    public async Task Starter_UsesTheRequestedContractAndExplainsTrustedDeployment(string phase, string contract, string method, string registration, string kind)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<CustomCodeStarter>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Phase"] = phase }));
            var html = WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("Add C# code to this step / phase", html);
            Assert.Contains("not inline in the designer", html);
            Assert.Contains("trusted server code, not in a sandbox", html);
            Assert.Contains("explicitly load", html);
            Assert.Contains($"class MyModule : {contract}", html);
            Assert.Contains($"ModuleKind.{kind}", html);
            Assert.Contains($" {method}(", html);
            Assert.Contains($"builder.{registration}<MyModule>()", html);
            Assert.Contains("cancellationToken.ThrowIfCancellationRequested()", html);
            Assert.Contains("throw new NotImplementedException", html);
        });
    }

    [Fact]
    public async Task ParsedMappingTransformEditor_ExposesCustomTransformStarter()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var rendered = await renderer.RenderComponentAsync<ParsedMappingTransformEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(ParsedMappingTransformEditor.Settings)] = new Dictionary<string, string>(),
                [nameof(ParsedMappingTransformEditor.Inputs)] = new List<ParsedDataTransformInputViewModel>()
            }));
            var html = WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains("<summary>Create a custom transform</summary>", html);
            Assert.Contains("class MyModule : ITransformModule", html);
            Assert.Contains("trusted server code, not in a sandbox", html);
        });
    }

    [Theory]
    [InlineData("Augment", "IOrchestrationAugmentModule")]
    [InlineData("Render", "IRenderModule")]
    [InlineData("Deliver", "IDeliverModule")]
    [InlineData("InvokeTransform", "ITransformModule")]
    public async Task NativeModuleSteps_ShowMatchingStarterWithoutChangingTheNode(string kind, string contract)
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var node = new NativeFlowNodeViewModel { Id = "step", Kind = kind, Module = "existing" };
            var changes = 0;
            var rendered = await renderer.RenderComponentAsync<NativeFlowNodesEditor>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Nodes"] = new List<NativeFlowNodeViewModel> { node },
                ["Changed"] = EventCallback.Factory.Create(new object(), () => changes++)
            }));
            var html = WebUtility.HtmlDecode(rendered.ToHtmlString());
            Assert.Contains($"class MyModule : {contract}", html);
            Assert.Equal("existing", node.Module);
            Assert.Equal(0, changes);
        });
    }
}
