using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class NativeNamedRenderPreviewUiTests
{
    private const string Flow = "{\"version\":1,\"nodes\":[{\"id\":\"map\",\"kind\":\"Render\",\"module\":\"xml-mapping-render\"}]}";

    [Fact]
    public async Task DisposeCancelsTheOutstandingPreviewRequest()
    {
        await using var fixture = new Fixture();
        var component = await fixture.RenderAsync();
        var preview = await fixture.StartPreviewAsync(component);
        var request = await fixture.NextRequestAsync();

        await fixture.Dispatcher.InvokeAsync(component.Dispose);
        Assert.True(request.CancellationToken.IsCancellationRequested);
        await preview.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(fixture.Field<bool>(component, "_running"));
        Assert.Null(fixture.Field<NativeNamedRenderPreviewResponseViewModel?>(component, "_result"));
    }

    [Fact]
    public async Task SupersededPreviewFinallyCannotClearTheNewerOperationBusyState()
    {
        await using var fixture = new Fixture();
        var component = await fixture.RenderAsync();
        var firstPreview = await fixture.StartPreviewAsync(component);
        var firstRequest = await fixture.NextRequestAsync();

        var secondPreview = await fixture.StartPreviewAsync(component);
        var secondRequest = await fixture.NextRequestAsync();
        Assert.True(firstRequest.CancellationToken.IsCancellationRequested);
        await firstPreview.WaitAsync(TestContext.Current.CancellationToken);
        Assert.True(fixture.Field<bool>(component, "_running"));

        secondRequest.Complete(Response("newest"));
        await secondPreview.WaitAsync(TestContext.Current.CancellationToken);
        Assert.False(fixture.Field<bool>(component, "_running"));
        Assert.Equal("newest", fixture.Field<NativeNamedRenderPreviewResponseViewModel?>(component, "_result")!.Output.Content);
    }

    [Fact]
    public async Task WorkspaceRevisionChangeCancelsAndInvalidatesTheCurrentPreview()
    {
        await using var fixture = new Fixture(withWorkspace: true);
        var component = await fixture.RenderAsync();
        var preview = await fixture.StartPreviewAsync(component);
        var request = await fixture.NextRequestAsync();

        fixture.Workspace!.RecordMutation(fixture.OwnerScope!.Identity, Flow);
        await fixture.Dispatcher.InvokeAsync(() => fixture.Invoke(component, "OnParametersSet"));
        Assert.True(request.CancellationToken.IsCancellationRequested);
        await preview.WaitAsync(TestContext.Current.CancellationToken);

        Assert.False(fixture.Field<bool>(component, "_running"));
        Assert.Null(fixture.Field<NativeNamedRenderPreviewResponseViewModel?>(component, "_result"));
        Assert.Equal(fixture.Workspace.Get(fixture.OwnerScope.Identity).Revision, fixture.Field<long>(component, "_workspaceRevision"));
    }

    private static HttpResponseMessage Response(string content)
        => new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new NativeNamedRenderPreviewResponseViewModel("map", ["first"], "mapped",
                new("mapped", "result.xml", content, "application/xml", new()), "synthetic preview"),
                options: new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly BlockingHandler _handler = new();
        private readonly HtmlRenderer _renderer;
        private NativeNamedRenderPreview? _component;

        public Fixture(bool withWorkspace = false)
        {
            _services = new ServiceCollection().AddLogging()
                .AddSingleton<IMulseApiClient>(new MulseApiClient(new HttpClient(_handler) { BaseAddress = new Uri("http://localhost/") }))
                .BuildServiceProvider();
            _renderer = new HtmlRenderer(_services, _services.GetRequiredService<ILoggerFactory>());
            Owner = new() { ["flowJson"] = Flow };
            if (withWorkspace)
            {
                Workspace = new MappingWorkspaceSession();
                Workspace.BeginDraft("test-flow");
                OwnerScope = Workspace.GetOwner(Workspace.Root, Owner, "native-map-statement", Flow);
            }
        }

        public MappingWorkspaceSession? Workspace { get; }
        public MappingOwnerScope? OwnerScope { get; }
        public Dictionary<string, string> Owner { get; }
        public Dispatcher Dispatcher => _renderer.Dispatcher;

        public Task<NativeNamedRenderPreview> RenderAsync() => Dispatcher.InvokeAsync(async () =>
        {
            await _renderer.RenderComponentAsync<Host>(ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(Host.Capture)] = (Action<NativeNamedRenderPreview>)(component => _component = component),
                [nameof(Host.Workspace)] = Workspace,
                [nameof(Host.OwnerScope)] = OwnerScope,
                [nameof(Host.Owner)] = Owner
            }));
            return _component ?? throw new InvalidOperationException("The named renderer preview component did not render.");
        });

        public async Task<Task> StartPreviewAsync(NativeNamedRenderPreview component)
        {
            Task? preview = null;
            await Dispatcher.InvokeAsync(() => { preview = (Task)Invoke(component, "PreviewAsync")!; });
            return preview!;
        }

        public Task<PendingRequest> NextRequestAsync()
            => _handler.NextRequestAsync(TestContext.Current.CancellationToken);

        public T Field<T>(object instance, string name)
            => (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

        public object? Invoke(object instance, string method)
            => instance.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(instance, null);

        public async ValueTask DisposeAsync()
        {
            await _renderer.DisposeAsync();
            await _services.DisposeAsync();
            _handler.Dispose();
        }

        private sealed class BlockingHandler : HttpMessageHandler
        {
            private readonly ConcurrentQueue<PendingRequest> _requests = new();
            private readonly SemaphoreSlim _available = new(0);

            public Task<PendingRequest> NextRequestAsync(CancellationToken cancellationToken)
                => ReadAsync(cancellationToken);

            private async Task<PendingRequest> ReadAsync(CancellationToken cancellationToken)
            {
                while (true)
                {
                    if (_requests.TryDequeue(out var request)) return request;
                    await _available.WaitAsync(cancellationToken);
                }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var pending = new PendingRequest(cancellationToken);
                _requests.Enqueue(pending);
                _available.Release();
                return await pending.Response.Task.WaitAsync(cancellationToken);
            }
        }
    }

    private sealed class PendingRequest(CancellationToken cancellationToken)
    {
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public TaskCompletionSource<HttpResponseMessage> Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete(HttpResponseMessage response) => Response.TrySetResult(response);
    }

    private sealed class Host : ComponentBase
    {
        [Parameter] public Action<NativeNamedRenderPreview>? Capture { get; set; }
        [Parameter] public MappingWorkspaceSession? Workspace { get; set; }
        [Parameter] public MappingOwnerScope? OwnerScope { get; set; }
        [Parameter] public Dictionary<string, string>? Owner { get; set; }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<MappingWorkspaceSession?>>(0);
            builder.AddAttribute(1, "Value", Workspace);
            builder.AddAttribute(2, "IsFixed", false);
            builder.AddAttribute(3, "ChildContent", (RenderFragment)(workspaceBuilder =>
            {
                workspaceBuilder.OpenComponent<CascadingValue<MappingOwnerScope?>>(0);
                workspaceBuilder.AddAttribute(1, "Value", OwnerScope);
                workspaceBuilder.AddAttribute(2, "IsFixed", false);
                workspaceBuilder.AddAttribute(3, "ChildContent", (RenderFragment)(ownerBuilder =>
                {
                    ownerBuilder.OpenComponent<NativeNamedRenderPreview>(0);
                    ownerBuilder.AddAttribute(1, nameof(NativeNamedRenderPreview.FlowJson), Flow);
                    ownerBuilder.AddAttribute(2, nameof(NativeNamedRenderPreview.NodeId), "map");
                    ownerBuilder.AddAttribute(3, nameof(NativeNamedRenderPreview.InputMessages), new[] { "first" });
                    ownerBuilder.AddAttribute(4, nameof(NativeNamedRenderPreview.Owner), Owner);
                    ownerBuilder.AddComponentReferenceCapture(5, value => Capture?.Invoke((NativeNamedRenderPreview)value));
                    ownerBuilder.CloseComponent();
                }));
                workspaceBuilder.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }
}
