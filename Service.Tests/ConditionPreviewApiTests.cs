using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Service.Endpoints;
using Service.Models;

namespace Service.Tests;

public sealed class ConditionPreviewApiTests
{
    [Fact]
    public async Task PreviewEndpoint_EvaluatesWithoutAnyRuntimeServices_AndReturnsNoStore()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<Service.Middleware.ApiExceptionHandler>();
        ApiTestValidation.Register(builder.Services);
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Condition preview must never resolve flow design services."));
        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapDesignerEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            var request = new ConditionPreviewRequest(
                [new("File", "[{\"source\":\"Metadata\",\"path\":\"TransportType\",\"operator\":\"Equals\",\"value\":\"FILE\"}]"), new("All", "[]")],
                [new("file", "{}", "application/json", new() { ["TransportType"] = "FILE" }), new("unknown", "{}", "application/json", [])]);
            using var response = await client.PostAsJsonAsync("/api/flow-designer/conditions/preview", request, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            var result = await response.Content.ReadFromJsonAsync<ConditionPreviewResponse>(TestContext.Current.CancellationToken);
            Assert.NotNull(result);
            Assert.Equal([0, 1], result.Results[0].MatchingGroups);
            Assert.Equal([1], result.Results[1].MatchingGroups);
            using var policyResponse = await client.PostAsJsonAsync("/api/flow-designer/conditions/preview", request with
            { Routing = new("FirstMatch", "Fail", 1) }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, policyResponse.StatusCode);
            var policyResult = await policyResponse.Content.ReadFromJsonAsync<ConditionPreviewResponse>(TestContext.Current.CancellationToken);
            Assert.NotNull(policyResult);
            Assert.Equal([0], policyResult.Results[0].MatchingGroups);
            Assert.Equal([1], policyResult.Results[1].MatchingGroups);
            using var invalidPolicy = await client.PostAsJsonAsync("/api/flow-designer/conditions/preview", request with
            { Routing = new("FirstMatch", "Fail", 0) }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidPolicy.StatusCode);
            using var invalid = await client.PostAsJsonAsync("/api/flow-designer/conditions/preview",
                request with { Groups = [new("Invalid", "[null]")] }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[null]")]
    public void PreviewRejectsEmptyOrNullSamples(string samplesJson)
    {
        var samples = System.Text.Json.JsonSerializer.Deserialize<List<ConditionSample>>(samplesJson)!;
        Assert.Throws<ArgumentException>(() => Service.Flows.ConditionPreview.Evaluate(new([new("All", "[]")], samples), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PreviewRejectsOversizeSamplesAndConditionGroups()
    {
        var sample = new ConditionSample("sample", new string('x', 262145), "text/plain", []);
        Assert.Throws<ArgumentException>(() => Service.Flows.ConditionPreview.Evaluate(new([new("All", "[]")], [sample]), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => Service.Flows.ConditionPreview.Evaluate(new(Enumerable.Repeat(new ConditionGroup("All", "[]"), 65).ToArray(),
            [sample with { Content = "{}" }]), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void PreviewHonorsCancellation()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => Service.Flows.ConditionPreview.Evaluate(
            new([new("All", "[]")], [new("sample", "{}", "application/json", [])]), cancellation.Token));
    }
}
