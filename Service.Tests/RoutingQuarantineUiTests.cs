using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Pages;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class RoutingQuarantineUiTests
{
    private const string Secret = "sensitive-quarantine-content";

    [Fact]
    public async Task Inspection_IsPayloadOptIn_ShowsUnmatchedIdentity_AndRequiresPreviewEvidenceAndExactAction()
    {
        using var handler = new Handler();
        await RenderAsync(handler, async (page, html) =>
        {
            Assert.Contains("Unresolved batches never expire", html()); Assert.DoesNotContain(Secret, html());
            await InvokeAsync(page, "InspectAsync", handler.Summary, false);
            Assert.DoesNotContain(Secret, html()); Assert.Contains("Reveal retained payloads", html());
            await InvokeAsync(page, "InspectAsync", handler.Summary, true);
            Assert.Contains(Secret, html()); Assert.Contains("originally unmatched", html()); Assert.Contains("originally matched; held with batch", html());
            await InvokeAsync(page, "InspectAsync", handler.Summary, false);
            Assert.DoesNotContain(Secret, html());
            Set(page, "_confirmation", "release"); Set(page, "_evidence", "Verified synthetic destination and batch.");
            await InvokeAsync(page, "ResolveAsync", false);
            Assert.Empty(handler.Resolutions); Assert.Contains("Type the exact action", html());
            Set(page, "_confirmation", "RELEASE");
            await InvokeAsync(page, "ResolveAsync", false);
            Assert.Empty(handler.Resolutions); Assert.Contains("Preview the current routing", html());
            await InvokeAsync(page, "PreviewAsync");
            Assert.Contains("0 unmatched", html()); Assert.Contains("No modules were invoked", html());
            await InvokeAsync(page, "ResolveAsync", false);
            var action = Assert.Single(handler.Resolutions);
            Assert.Equal("RELEASE", action.Confirmation); Assert.Equal("version", action.Version); Assert.Equal("definition-hash", action.DefinitionHash);
            Assert.Contains("Released", html()); Assert.DoesNotContain(Secret, html());
            await InvokeAsync(page, "RefreshAsync");
            Assert.DoesNotContain("Selected quarantine", html());
        });
    }

    [Fact]
    public async Task FailedResolution_ShowsProblemWithoutRetainedPayloadOrSuccessMessage()
    {
        using var handler = new Handler { FailRelease = true };
        await RenderAsync(handler, async (page, html) =>
        {
            await InvokeAsync(page, "InspectAsync", handler.Summary, true);
            await InvokeAsync(page, "PreviewAsync");
            Set(page, "_confirmation", "RELEASE"); Set(page, "_evidence", "Reviewed current routing before release.");
            await InvokeAsync(page, "ResolveAsync", false);
            Assert.Contains("Flow changed; preview again", html()); Assert.Contains("role=\"alert\"", html());
            Assert.DoesNotContain(Secret, html()); Assert.DoesNotContain("Completed:", html());
        });
    }

    [Fact]
    public async Task CompletedResultWithDeliveryFailure_IsShownAsHeldNotSuccessful()
    {
        using var handler = new Handler { KeepHeld = true };
        await RenderAsync(handler, async (page, html) =>
        {
            await InvokeAsync(page, "InspectAsync", handler.Summary, false);
            await InvokeAsync(page, "PreviewAsync");
            Set(page, "_confirmation", "RELEASE"); Set(page, "_evidence", "Reviewed synthetic batch and current routing.");
            await InvokeAsync(page, "ResolveAsync", false);
            Assert.Contains("Recovery remains held", html()); Assert.Contains("role=\"alert\"", html());
            Assert.DoesNotContain("Completed:", html()); Assert.Contains("No second release is allowed", html());
        });
    }

    [Theory]
    [InlineData("Releasing")]
    [InlineData("Discarding")]
    public async Task StartedRecovery_CannotOfferAnotherRelease(string state)
    {
        using var handler = new Handler { State = state };
        await RenderAsync(handler, async (page, html) =>
        {
            await InvokeAsync(page, "InspectAsync", handler.Summary, false);
            Assert.Contains("No second release is allowed", html());
            Assert.DoesNotContain("Preview current routing before release", html());
            Assert.DoesNotContain(">Release held batch using previewed routing", html());
            Set(page, "_confirmation", "DISCARD"); Set(page, "_evidence", "Reviewed pending recovery and accepted abandonment.");
            await InvokeAsync(page, "ResolveAsync", true);
            Assert.Equal("DISCARD", Assert.Single(handler.Resolutions).Confirmation);
            Assert.Contains("Discarded", html());
        });
    }

    private static void Set(RoutingQuarantine page, string field, object value)
        => typeof(RoutingQuarantine).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, value);
    private static async Task InvokeAsync(RoutingQuarantine page, string method, params object[] arguments)
    {
        var result = typeof(RoutingQuarantine).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, arguments);
        if (result is Task task) await task;
        await page.SetParametersAsync(ParameterView.Empty);
    }
    private static async Task RenderAsync(Handler handler, Func<RoutingQuarantine, Func<string>, Task> test)
    {
        using var http = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://localhost") };
        await using var services = new ServiceCollection().AddLogging().AddSingleton<IMulseApiClient>(new MulseApiClient(http)).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            RoutingQuarantine? page = null;
            var root = await renderer.RenderComponentAsync<Host>(ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(Host.Capture)] = (Action<RoutingQuarantine>)(component => page = component) }));
            Assert.NotNull(page); await test(page, root.ToHtmlString);
        });
    }
    private sealed class Host : ComponentBase
    {
        [Parameter] public Action<RoutingQuarantine>? Capture { get; set; }
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<RoutingQuarantine>(0); builder.AddComponentReferenceCapture(1, component => Capture?.Invoke((RoutingQuarantine)component)); builder.CloseComponent();
        }
    }
    private sealed class Handler : HttpMessageHandler
    {
        public string State { get; set; } = "Pending";
        public bool FailRelease { get; init; }
        public bool KeepHeld { get; init; }
        public List<RoutingQuarantineActionViewModel> Resolutions { get; } = [];
        public RoutingQuarantineViewModel Summary => new("held", "billing", "execution", State, "version", DateTimeOffset.UtcNow, null, 2, 1, null);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/api/quarantine/") return Ok(new[] { Summary });
                Assert.Equal("/api/quarantine/billing/held", path);
                var payloads = request.RequestUri.Query.Contains("includePayload=true", StringComparison.Ordinal)
                    ? new RoutingQuarantinePayloadViewModel[] { new("matched", Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret)), "text/plain", []), new("unmatched", "", "text/plain", []) } : [];
                return Ok(new RoutingQuarantineDetailViewModel(Summary, payloads, [1]));
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            if (path.EndsWith("/preview", StringComparison.Ordinal)) return Ok(new RoutingQuarantinePreviewViewModel("version", "definition-hash", [2], 0));
            Assert.Contains(path, new[] { "/api/quarantine/billing/held/release", "/api/quarantine/billing/held/discard" });
            var action = await request.Content!.ReadFromJsonAsync<RoutingQuarantineActionViewModel>(cancellationToken);
            Resolutions.Add(Assert.IsType<RoutingQuarantineActionViewModel>(action));
            if (FailRelease) return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new Microsoft.AspNetCore.Mvc.ProblemDetails { Detail = "Flow changed; preview again" }) };
            State = KeepHeld ? "Releasing" : path.EndsWith("/discard", StringComparison.Ordinal) ? "Discarded" : "Released";
            return Ok(new FlowRunViewModel("billing", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 2, [], Detail: "Resolution finished."));
        }
        private static HttpResponseMessage Ok<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
