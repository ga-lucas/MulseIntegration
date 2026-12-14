using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Models;

namespace Service.Tests;

public sealed class RoutingQuarantineApiTests
{
    [Fact]
    public async Task QuarantineEndpoints_EnforceAuthorization_OptInPayload_NoStore_AndDeliberateRetention()
    {
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var store = fixture.Legacy();
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fetch", new([new("private-payload-name", BinaryData.FromString("private-quarantine-content"), "text/plain", new Dictionary<string, string>())])))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse")).AddRender(DelegateModuleFactory.PassthroughRender("render"))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver", delivered));
        PipelineDefinition Flow(bool repair) => new()
        {
            Id = "routing", Routing = new("FirstMatch", "Quarantine"),
            Fetches = [new() { Id = "f", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "p", FetchNodeIds = ["f"], Parse = new() { Module = "parse" } }],
            Deliveries = [new()
            {
                Render = new() { Module = "render", Settings = repair ? [] : new() { ["conditionJson"] = "[{\"source\":\"Metadata\",\"path\":\"absent\",\"operator\":\"Exists\"}]" } },
                Delivers = [new() { Deliver = new() { Module = "deliver" } }]
            }]
        };
        FlowRuntime Runtime(bool repair) => new(new FakeFlowDefinitionService(Flow(repair)), catalog, new FlowOrchestrationStateStore(store),
            new FlowRetryStateStore(store), new ConfigValueResolver(store), TimeProvider.System, NullLogger<FlowRuntime>.Instance);
        await Runtime(false).ExecuteAsync("routing", TestContext.Current.CancellationToken);
        var checkpoint = Assert.Single(store.GetState().OrchestrationCheckpoints);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails(); builder.Services.AddExceptionHandler<Service.Middleware.ApiExceptionHandler>();
        builder.Services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, Authentication>("Test", _ => { });
        builder.Services.AddAuthorization(options => options.FallbackPolicy = new AuthorizationPolicyBuilder("Test").RequireAuthenticatedUser().RequireClaim("workspace", "allowed").Build());
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton<IRuntimeConfigurationStore>(store);
        builder.Services.AddSingleton<IFlowOrchestrationStateStore>(new FlowOrchestrationStateStore(store));
        builder.Services.AddSingleton<IFlowRuntime>(Runtime(true)); builder.Services.AddSingleton(TimeProvider.System);
        await using var app = builder.Build();
        app.UseExceptionHandler(); app.UseAuthentication(); app.UseAuthorization(); app.MapRoutingQuarantineEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            var path = "/api/quarantine/routing/" + checkpoint.CorrelationKey;
            using var unauthorized = await http.GetAsync("/api/quarantine/", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            http.DefaultRequestHeaders.Add("Authorization", "Test wrong");
            using var forbidden = await http.GetAsync("/api/quarantine/", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            http.DefaultRequestHeaders.Remove("Authorization"); http.DefaultRequestHeaders.Add("Authorization", "Test allowed");
            using var list = await http.GetAsync("/api/quarantine/", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode); Assert.True(list.Headers.CacheControl?.NoStore);
            var body = await list.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("private-payload-name", body); Assert.DoesNotContain("private-quarantine-content", body); Assert.DoesNotContain("originalDefinition", body);
            using var hidden = await http.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.True(hidden.Headers.CacheControl?.NoStore);
            Assert.Empty((await hidden.Content.ReadFromJsonAsync<RoutingQuarantineDetail>(TestContext.Current.CancellationToken))!.Payloads);
            using var revealed = await http.GetAsync(path + "?includePayload=true", TestContext.Current.CancellationToken);
            Assert.True(revealed.Headers.CacheControl?.NoStore);
            var detail = (await revealed.Content.ReadFromJsonAsync<RoutingQuarantineDetail>(TestContext.Current.CancellationToken))!;
            Assert.Equal("private-quarantine-content", Assert.Single(detail.Payloads).Restore().GetText());
            Assert.Equal([0], detail.UnmatchedPayloadIndices);
            var client = new MulseApiClient(http);
            Assert.Single(await client.GetRoutingQuarantineAsync(TestContext.Current.CancellationToken));
            Assert.Empty(await client.GetRoutingQuarantineAsync(TestContext.Current.CancellationToken, 200));
            using var invalidPage = await http.GetAsync("/api/quarantine/?skip=-1", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidPage.StatusCode);
            using var missing = await http.GetAsync("/api/quarantine/routing/missing", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            var preview = await client.PreviewRoutingQuarantineAsync("routing", checkpoint.CorrelationKey, TestContext.Current.CancellationToken);
            Assert.Equal(0, preview.UnmatchedCount); Assert.Empty(delivered);
            using var stale = await http.PostAsJsonAsync(path + "/release", new RoutingQuarantineAction("RELEASE", "Reviewed local-only destination.", detail.Summary.Version, "stale"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode); Assert.Empty(delivered);
            var result = await client.ResolveRoutingQuarantineAsync("routing", checkpoint.CorrelationKey,
                new("RELEASE", "Reviewed local-only destination.", preview.Version, preview.DefinitionHash), false, TestContext.Current.CancellationToken);
            Assert.Equal("Completed", result.Outcome); Assert.Single(delivered);
            var terminal = Assert.Single(store.GetState().OrchestrationCheckpoints);
            Assert.Empty(terminal.Payloads);
            var action = new RoutingQuarantineAction("PURGE", "Retention window passed; audit archived.", terminal.RoutingQuarantine!.Version);
            using var earlyPurge = await http.PostAsJsonAsync(path + "/purge", action, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, earlyPurge.StatusCode);
            await store.UpsertOrchestrationCheckpointAsync(new()
            {
                FlowId = terminal.FlowId, CorrelationKey = terminal.CorrelationKey, InstanceId = terminal.InstanceId,
                RoutingQuarantine = terminal.RoutingQuarantine with { ResolvedAt = DateTimeOffset.UtcNow.AddDays(-31) }
            }, TestContext.Current.CancellationToken);
            await client.PurgeRoutingQuarantineAsync("routing", checkpoint.CorrelationKey, new(action.Confirmation, action.Evidence, action.Version), TestContext.Current.CancellationToken);
            Assert.Empty(store.GetState().OrchestrationCheckpoints);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    private sealed class Authentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Test ", StringComparison.Ordinal)) return Task.FromResult(AuthenticateResult.NoResult());
            var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim("workspace", header[5..])], "Test"));
            return Task.FromResult(AuthenticateResult.Success(new(principal, "Test")));
        }
    }
}
