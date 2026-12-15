using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

#pragma warning disable BL0006 // Inspect render-tree event handlers to exercise real Blazor interactions.
public sealed class XmlMappingInteractionTests
{
    [Fact]
    public async Task VisualOperationInput_UpdatesSharedDraftAndRequiresReviewForDestructiveChange()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/Value", TargetPath = "Value", Operations = [new() { Kind = "Prefix", Argument = "old" }] }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 literal for Value", "oninput", new ChangeEventArgs { Value = "new" });
            Assert.Equal("new", renderer.Value(root, "XML operation literal argument"));
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 literal for Value", "onchange", new ChangeEventArgs { Value = "new" });
            Assert.Equal("new", renderer.SavedOperation().Argument);
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 for Value", "onchange", new ChangeEventArgs { Value = "UppercaseAscii" });
            Assert.Equal("Prefix", renderer.SavedOperation().Kind);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal("Prefix", renderer.Value(root, "Operation 1 for Value"));
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 for Value", "onchange", new ChangeEventArgs { Value = "UppercaseAscii" });
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Equal("UppercaseAscii", renderer.SavedOperation().Kind);
            Assert.Null(renderer.SavedOperation().Argument);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal("Prefix", renderer.SavedOperation().Kind);
            Assert.Equal("new", renderer.SavedOperation().Argument);
        });
    }

    [Fact]
    public async Task VisualFormulaBuilders_ShareDraftsReviewAndUndo()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { TargetPath = "Value", Expression = XmlFormula.Starter() }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Visual literal formula argument", "oninput", new ChangeEventArgs { Value = "suffix" });
            Assert.Equal("suffix", renderer.Value(root, "Literal formula argument"));
            await renderer.DispatchButtonAsync(root, "Review visual literal argument");
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal("suffix", renderer.Value(root, "Visual literal formula argument"));
            await renderer.DispatchButtonAsync(root, "Review visual literal argument");
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Contains("suffix", renderer.Editor.Value);
            Assert.Equal(string.Empty, renderer.Value(root, "Visual literal formula argument"));
            await renderer.DispatchButtonAsync(root, "Review visual formula wrapper");
            Assert.True(renderer.HasButton(root, "Confirm change"));
            var beforeWrapper = renderer.Editor.Value;
            await renderer.DispatchAsync(root, "aria-label", "Visual formula wrapper function", "onchange", new ChangeEventArgs { Value = "StringLowerCase" });
            Assert.False(renderer.HasButton(root, "Confirm change"));
            Assert.Equal(beforeWrapper, renderer.Editor.Value);
            Assert.Equal("StringLowerCase", renderer.Value(root, "Formula wrapper function"));
            await renderer.DispatchButtonAsync(root, "Review visual formula wrapper");
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var field = JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0];
            Assert.Equal("StringLowerCase", field.Expression!.Function);
            Assert.Equal("suffix", field.Expression.Arguments[0].Arguments[^1].Constant);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task VisualFormulaArgument_ReorderRequiresConfirmationAndCanBeUndone()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { TargetPath = "Value", Expression = new() { Kind = "Function", Function = "StringConcat", Arguments = [new() { Kind = "Constant", Constant = "A" }, new() { Kind = "Constant", Constant = "B" }, new() { Kind = "Constant", Constant = "C" }] } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Review moving formula argument 1 down for Value", "onclick", new MouseEventArgs());
            Assert.Equal(json, renderer.Editor.Value);
            Assert.True(renderer.HasButton(root, "Confirm change"));
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var changed = JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(new[] { "B", "A", "C" }, changed.Fields[0].Expression!.Arguments.Select(argument => argument.Constant));
            await renderer.DispatchAsync(root, "aria-label", "Review removing formula argument 3 for Value", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Equal(2, JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0].Expression!.Arguments.Count);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task VisualFormulaCondition_SharesDraftAndReviewsRemoval()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { TargetPath = "Value", Expression = XmlFormula.Starter(), Condition = new() { Kind = "Constant", Constant = "true" } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "oninput", new ChangeEventArgs { Value = "LogicalEq(" });
            Assert.Equal("LogicalEq(", renderer.Value(root, "XML mapping condition"));
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "onchange", new ChangeEventArgs { Value = "LogicalEq(" });
            Assert.Equal(json, renderer.Editor.Value);
            Assert.Equal("LogicalEq(", renderer.Value(root, "Visual XML mapping condition"));
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "oninput", new ChangeEventArgs { Value = "" });
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "onchange", new ChangeEventArgs { Value = "" });
            Assert.True(renderer.HasButton(root, "Confirm change"));
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal("'true'", renderer.Value(root, "Visual XML mapping condition"));
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "onchange", new ChangeEventArgs { Value = "" });
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Null(JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0].Condition);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task CanvasScopeNodes_OpenTheirExactRepeatRecordAndFieldWithoutChangingMap()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Row" }, new() { SourcePath = "/In/Other", TargetPath = "Other" }],
            RecordConditions = [new() { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } }, new() { TargetPath = "Other", Condition = new() { Kind = "Constant", Constant = "false" } }],
            Fields = [new() { TargetPath = "Row/Value", Expression = XmlFormula.Starter(), Condition = new() { Kind = "Constant", Constant = "true" } }, new() { SourcePath = "/In/Other/Value", TargetPath = "Other/Value" }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas repeat Row for Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Row", renderer.Value(root, "XML repeat target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas repeat Other for Other/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Other", renderer.Value(root, "XML repeat target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas record condition Row for Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Row", renderer.Value(root, "XML conditional record target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas record condition Other for Other/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Other", renderer.Value(root, "XML conditional record target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas field condition for Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("'true'", renderer.Value(root, "Visual XML mapping condition"));
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    private sealed class MappingRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public XmlMappingEditor Editor { get; private set; } = null!;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Mapping rendering failed.", exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<int> MountAsync(string json)
        {
            Editor = (XmlMappingEditor)InstantiateComponent(typeof(XmlMappingEditor));
            var root = AssignRootComponentId(Editor);
            await RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(XmlMappingEditor.Value)] = json }));
            return root;
        }
        public XmlStringOperationViewModel SavedOperation() => JsonSerializer.Deserialize<XmlMappingViewModel>(Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0].Operations[0];
        public string? Value(int root, string ariaLabel) => Element(root, "aria-label", ariaLabel)
            .FirstOrDefault(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "value").AttributeValue?.ToString();
        public Task DispatchAsync(int root, string attribute, string value, string eventName, EventArgs args)
            => DispatchEventAsync(Element(root, attribute, value).Single(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == eventName).AttributeEventHandlerId, null, args);
        public bool HasButton(int root, string text) => ComponentIds(root).Any(id =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            for (var index = 0; index < frames.Count; index++)
            {
                var frame = frames.Array[index];
                if (frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button"
                    && frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).Any(child => child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == text)) return true;
            }
            return false;
        });
        public Task DispatchButtonAsync(int root, string text)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (children.Any(child => child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == text))
                        return DispatchEventAsync(children.Single(child => child.FrameType == RenderTreeFrameType.Attribute && child.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
                }
            }
            throw new InvalidOperationException($"Button '{text}' not found.");
        }
        private RenderTreeFrame[] Element(int root, string attribute, string value)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element) continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    var attributes = children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).ToArray();
                    if (attributes.Any(child => child.AttributeName == attribute && child.AttributeValue?.ToString() == value)) return attributes;
                }
            }
            throw new InvalidOperationException($"Element '{attribute}={value}' not found.");
        }
        private IEnumerable<int> ComponentIds(int root)
        {
            yield return root;
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
                if (frames.Array[index].FrameType == RenderTreeFrameType.Component)
                    foreach (var id in ComponentIds(frames.Array[index].ComponentId)) yield return id;
        }
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No API request is expected.");
    }
    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
            => identifier == "Blazor._internal.InputFile.init" ? ValueTask.FromResult(default(T)!) : throw new NotSupportedException(identifier);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<T>(identifier, args);
    }
}
#pragma warning restore BL0006
