using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Modules.Mapping;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Mapping;
using Service.Middleware;

namespace Service.Tests;

public sealed class MappingPluginApiTests
{
    [Fact]
    public async Task InstalledContractAndScaffoldEndpointsAreNoStoreAndNeverExecuteModulesWhilePreviewRequiresTrust()
    {
        var token = TestContext.Current.CancellationToken;
        var module = new TypedMappingContractTests.TypedTestMap();
        var catalog = new FakeExecutableModuleCatalog().AddTransform(module).AddTransform(new Mulse.Modules.BuiltIn.Transform.TrimTransformModule()).AddTransform(new InvalidContractMap()).AddTransform(new InvalidContractMap(invalidShape: true));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails(); builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        ApiTestValidation.Register(builder.Services);
        builder.Services.AddSingleton<IModuleCatalog>(catalog).AddSingleton<IModuleInvoker, ModuleInvoker>();
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Contract and scaffold inspection must not fetch data or create flows."));
        await using var app = builder.Build();
        app.UseExceptionHandler(); app.MapModuleEndpoints(); app.MapDesignerEndpoints();
        await app.StartAsync(token);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var client = new MulseApiClient(http);
            var modules = await client.GetModulesAsync(token);
            Assert.True(Assert.Single(modules, item => item.Id == module.Descriptor.Id).SupportsDataContract);
            Assert.False(Assert.Single(modules, item => item.Id == "trim-transform").SupportsDataContract);
            using var inspection = await http.GetAsync("/api/modules/typed-test-map/data-contract", token);
            Assert.Equal(HttpStatusCode.OK, inspection.StatusCode); Assert.True(inspection.Headers.CacheControl!.NoStore);
            var metadata = await client.GetModuleDataContractAsync(module.Descriptor.Id, token);
            Assert.Equal("Object", metadata.Contract.Input!.Kind); Assert.Equal("Object", metadata.Contract.Output!.Kind);
            Assert.Equal("test-package", metadata.PackageId); Assert.Equal(ModuleDataContracts.Fingerprint(module.DescribeDataContract()), metadata.Fingerprint);
            Assert.Equal(0, module.Calls);
            using var unsupported = await http.GetAsync("/api/modules/trim-transform/data-contract", token);
            Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode); Assert.True(unsupported.Headers.CacheControl!.NoStore);
            Assert.Contains("does not declare JSON data contracts", await unsupported.Content.ReadAsStringAsync(token));
            using var invalidContract = await http.GetAsync("/api/modules/invalid-contract/data-contract", token);
            Assert.Equal(HttpStatusCode.BadRequest, invalidContract.StatusCode);
            Assert.Contains("Unsupported module data-contract version", await invalidContract.Content.ReadAsStringAsync(token));
            using var invalidShape = await http.GetAsync("/api/modules/invalid-shape/data-contract", token);
            Assert.Equal(HttpStatusCode.BadRequest, invalidShape.StatusCode);
            Assert.Contains("inconsistent JSON data contract", await invalidShape.Content.ReadAsStringAsync(token));
            using var missing = await http.GetAsync("/api/modules/missing/data-contract", token);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode); Assert.True(missing.Headers.CacheControl!.NoStore);
            var request = new MappingPluginScaffoldRequestViewModel("""{"input":"PRIVATE-SAMPLE-VALUE","nested":{"id":1}}""", "Custom", "CustomMap", "custom-map");
            using var scaffoldResponse = await http.PostAsJsonAsync("/api/flow-designer/mapping-plugin/scaffold", request, token);
            Assert.Equal(HttpStatusCode.OK, scaffoldResponse.StatusCode); Assert.True(scaffoldResponse.Headers.CacheControl!.NoStore);
            var scaffold = await client.GenerateMappingPluginAsync(request, token);
            Assert.Contains("TypedTransformModule<InputData, OutputData>", scaffold.Source);
            Assert.DoesNotContain("PRIVATE-SAMPLE-VALUE", scaffold.Source); Assert.NotEmpty(Convert.FromBase64String(scaffold.ArchiveBase64));
            Assert.Equal(0, module.Calls);
            using var invalidScaffold = await http.PostAsJsonAsync("/api/flow-designer/mapping-plugin/scaffold", request with { SampleJson = """{"x":1,"x":2}""" }, token);
            Assert.Equal(HttpStatusCode.BadRequest, invalidScaffold.StatusCode); Assert.True(invalidScaffold.Headers.CacheControl!.NoStore);
            Assert.Contains("duplicate", await invalidScaffold.Content.ReadAsStringAsync(token));
            var mapping = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new() { SourcePath = "", TargetPath = "/mapped",
                TransformChain = [new() { Module = module.Descriptor.Id, Settings = new() { [ModuleDataContracts.FingerprintSetting] = metadata.Fingerprint } }] }] }, ParsedDataMapping.JsonOptions);
            var preview = new ParsedDataPreviewRequestViewModel(mapping, """{"external/id~":"A"}""");
            using var denied = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", preview, token);
            Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode); Assert.Contains("AllowTrustedPlugins=true", await denied.Content.ReadAsStringAsync(token));
            Assert.Equal(0, module.Calls);
            var result = await client.PreviewParsedDataMappingAsync(preview with { AllowTrustedPlugins = true }, token);
            Assert.Equal("A", JsonNode.Parse(result.OutputJson)![0]!["mapped"]!["identifier"]!.GetValue<string>()); Assert.Equal(1, module.Calls);
            using var stale = await http.PostAsJsonAsync("/api/flow-designer/parsed-mapping/preview", preview with
            { AllowTrustedPlugins = true, MappingJson = mapping.Replace(metadata.Fingerprint, new string('0', 64), StringComparison.Ordinal) }, token);
            Assert.False(stale.IsSuccessStatusCode); Assert.Equal(1, module.Calls);
        }
        finally { await app.StopAsync(token); }
    }

    private sealed class InvalidContractMap(bool invalidShape = false) : ITransformModule, IModuleDataContractProvider
    {
        public ModuleDescriptor Descriptor { get; } = new(invalidShape ? "invalid-shape" : "invalid-contract", "Invalid contract", ModuleKind.Transform, "Tests");
        public ModuleDataContract DescribeDataContract() => invalidShape ? new(1, null, new("Array", null, [])) : new(2, null, null);
        public Task<JsonNode?> InvokeAsync(FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs, ModuleStepDefinition step, CancellationToken cancellationToken)
            => throw new InvalidOperationException("Discovery must never execute mapping code.");
    }
}
