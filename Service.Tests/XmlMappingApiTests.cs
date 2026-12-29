using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.CompatibilityPack;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Middleware;

namespace Service.Tests;

public sealed class XmlMappingApiTests
{
    [Fact]
    public async Task UiPreviewClient_UsesRuntimeEngineAndSurfacesInvalidMappingsAndSamples()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        ApiTestValidation.Register(builder.Services);
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Preview must not use flow creation or analysis."));
        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapDesignerEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            var client = new MulseApiClient(http);
            var xsltProposal = await client.AnalyzeXsltVisualProposalAsync(new(XsltVisualProposalTests.Billing), TestContext.Current.CancellationToken);
            Assert.Equal("FullySupported", xsltProposal.Classification);
            Assert.Equal(XsltVisualProposalTests.Billing, xsltProposal.ProposedXslt);
            var proposalField = xsltProposal.Fields.Single(field => field.Value == "demo");
            using var proposedResponse = await http.PostAsJsonAsync("/api/flow-designer/xslt/visual-proposal", new XsltVisualProposalRequestViewModel(XsltVisualProposalTests.Billing, [new(proposalField.Id, "reviewed")]), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, proposedResponse.StatusCode);
            Assert.True(proposedResponse.Headers.CacheControl?.NoStore);
            Assert.Contains("reviewed", (await proposedResponse.Content.ReadFromJsonAsync<XsltVisualProposalResponseViewModel>(TestContext.Current.CancellationToken))!.ProposedXslt!);
            using var invalidProposal = await http.PostAsJsonAsync("/api/flow-designer/xslt/visual-proposal", new XsltVisualProposalRequestViewModel("<broken>"), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidProposal.StatusCode);
            Assert.True(invalidProposal.Headers.CacheControl?.NoStore);
            Assert.Contains("Unable to analyze", await invalidProposal.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            var compiled = await client.CompileXmlMappingAsync(new(XmlMappingTests.Json()), TestContext.Current.CancellationToken);
            Assert.Equal(new XmlMappingEngine(XmlMappingTests.Json()).Xslt, compiled.Xslt);
            var unified = await client.PreviewXmlMapWorkspaceAsync(new("xml-mapping-render", new() { ["mappingJson"] = XmlMappingTests.Json() }, XmlMappingTests.Sample), TestContext.Current.CancellationToken);
            var xsltPreview = await client.PreviewXmlMapWorkspaceAsync(new("xslt-render", XmlMapWorkspaceTests.XsltSettings(), "<Input><Value>42</Value></Input>", "<Result><Value>id:42</Value></Result>"), TestContext.Current.CancellationToken);
            Assert.True(xsltPreview.MatchesExpected);
            var pipelinePreview = await client.PreviewXmlMapWorkspaceAsync(new("render-pipeline", XmlMapPipelinePreviewTests.Settings(), XmlMapPipelinePreviewTests.Input, "<Final><Text>id:42</Text></Final>"), TestContext.Current.CancellationToken);
            Assert.True(pipelinePreview.MatchesExpected);
            Assert.Null(pipelinePreview.Xslt);
            Assert.Equal(2, pipelinePreview.Stages!.Count);
            Assert.Equal("xml-mapping-render", pipelinePreview.Stages[1].Renderer);
            Assert.Equal(pipelinePreview.OutputXml, pipelinePreview.Stages[1].OutputXml);
            var reversed = Mulse.Modules.Mapping.RenderPipelineDefinition.Read(XmlMapPipelinePreviewTests.Settings()["stagesJson"]).Reverse();
            using var brokenPipeline = await http.PostAsJsonAsync("/api/flow-designer/maps/preview", new XmlMapWorkspaceRequestViewModel("render-pipeline", new() { ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(reversed, System.Text.Json.JsonSerializerOptions.Web) }, XmlMapPipelinePreviewTests.Input), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, brokenPipeline.StatusCode);
            Assert.True(brokenPipeline.Headers.CacheControl?.NoStore);
            var brokenBody = await brokenPipeline.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains("Pipeline stage 1 (xml-mapping-render)", brokenBody);
            Assert.DoesNotContain("outputXml", brokenBody);
            const string templates = """
                <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:output omit-xml-declaration="yes"/>
                  <xsl:template match="/"><Result><xsl:apply-templates select="/Input/Value"/></Result></xsl:template>
                  <xsl:template match="Value"><Value><xsl:value-of select="."/></Value></xsl:template>
                </xsl:stylesheet>
                """;
            var templatePreview = await client.PreviewXmlMapWorkspaceAsync(new("xslt-render", new() { ["xsltText"] = templates }, "<Input><Value>42</Value></Input>", "<Result><Value>42</Value></Result>"), TestContext.Current.CancellationToken);
            Assert.True(templatePreview.MatchesExpected);
            Assert.Equal(templates, templatePreview.Xslt);
            var recursive = templates.Replace("select=\"/Input/Value\"", "select=\".\"", StringComparison.Ordinal);
            using var runaway = await http.PostAsJsonAsync("/api/flow-designer/maps/preview", new XmlMapWorkspaceRequestViewModel("xslt-render", new() { ["xsltText"] = recursive }, "<Input/>"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, runaway.StatusCode);
            Assert.True(runaway.Headers.CacheControl?.NoStore);
            var runawayBody = await runaway.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains("64 nested template calls", runawayBody);
            Assert.DoesNotContain("outputXml", runawayBody);
            using var invalidMap = await http.PostAsJsonAsync("/api/flow-designer/xml-mapping/compile", new XmlMappingCompileRequestViewModel(""), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, invalidMap.StatusCode);
            using var response = await http.PostAsJsonAsync("/api/flow-designer/maps/preview", new XmlMapWorkspaceRequestViewModel("xslt-render", XmlMapWorkspaceTests.XsltSettings(), "<Input/>"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var pathError = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PreviewXmlMapWorkspaceAsync(new("xslt-render", new() { ["xsltPath"] = "not-read.xslt" }, "<Input/>"), TestContext.Current.CancellationToken));
            Assert.Contains("does not read", pathError.Message);
            var preview = await client.PreviewXmlMappingAsync(new(XmlMappingTests.Json(), XmlMappingTests.Sample), TestContext.Current.CancellationToken);
            Assert.Equal(preview.OutputXml, unified.OutputXml);
            Assert.Equal(preview.Xslt, unified.Xslt);
            var module = new XmlMappingRenderModule();
            var rendered = await module.RenderAsync(new FlowExecutionContext("preview", "execution", DateTimeOffset.UtcNow), new IntegrationBatch([new IntegrationPayload("sample.xml", BinaryData.FromString(XmlMappingTests.Sample), "application/xml", new Dictionary<string, string>())]), new ModuleStepDefinition { Module = module.Descriptor.Id, Settings = new() { ["mappingJson"] = XmlMappingTests.Json() } }, TestContext.Current.CancellationToken);
            Assert.Equal(Assert.Single(rendered.Payloads).GetText(), preview.OutputXml);
            Assert.Equal(new XmlMappingEngine(XmlMappingTests.Json()).Xslt, preview.Xslt);
            var operations = XmlMappingTests.Json(new Mulse.CompatibilityPack.Mapping.XmlMappingDefinition
            {
                Version = 2, Fields = [new() { SourcePath = "/Input/Value", TargetPath = "Value", Operations = [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.UppercaseAscii }] }]
            });
            var operationPreview = await client.PreviewXmlMappingAsync(new(operations, "<Input><Value>abc</Value></Input>"), TestContext.Current.CancellationToken);
            Assert.Equal(new XmlMappingEngine(operations).Transform("<Input><Value>abc</Value></Input>", cancellationToken: TestContext.Current.CancellationToken), operationPreview.OutputXml);
            Assert.Contains("ABC", operationPreview.OutputXml);
            var invalidOperations = operations.Replace("UppercaseAscii", "UnknownOperation", StringComparison.Ordinal);
            Assert.Contains("Invalid XML mapping JSON", (await Assert.ThrowsAsync<InvalidOperationException>(() => client.PreviewXmlMappingAsync(new(invalidOperations, "<Input/>"), TestContext.Current.CancellationToken))).Message);
            var tree = await client.AnalyzeXmlMappingSchemasAsync(new([NativeMapImportTests.SourceXsd]), TestContext.Current.CancellationToken);
            Assert.Contains(tree.Roots.Single().Fields, field => field.Path == "/n1:Order/n1:Id");
            var proposal = await client.ImportNativeXmlMappingAsync(new(NativeMapImportTests.Map(), [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd]), TestContext.Current.CancellationToken);
            Assert.Contains("tn1:Result", proposal.MappingJson);
            Assert.NotEmpty(proposal.Warnings);
            using var sharedResponse = await http.PostAsJsonAsync("/api/flow-designer/xml-mapping/shared-conversion",
                new XmlMappingSharedConversionRequestViewModel(proposal.MappingJson, [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd]), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, sharedResponse.StatusCode);
            Assert.True(sharedResponse.Headers.CacheControl?.NoStore);
            var sharedProposal = await sharedResponse.Content.ReadFromJsonAsync<SharedXmlMappingConversionViewModel>(TestContext.Current.CancellationToken);
            Assert.NotNull(sharedProposal);
            Assert.Contains("Fields", sharedProposal.MappingJson);
            Assert.Contains("Result", sharedProposal.ShapeJson);
            Assert.NotEmpty(sharedProposal.Warnings);
            var sharedRequest = new XmlMappingImportRequestViewModel(NativeMapImportTests.Map(), [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd]);
            using var directResponse = await http.PostAsJsonAsync("/api/flow-designer/xml-mapping/import-shared", sharedRequest, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, directResponse.StatusCode);
            Assert.True(directResponse.Headers.CacheControl?.NoStore);
            var direct = await client.ImportSharedXmlMappingAsync(sharedRequest, TestContext.Current.CancellationToken);
            Assert.Equal(sharedProposal.MappingJson, direct.Shared.MappingJson);
            Assert.Equal(sharedProposal.ShapeJson, direct.Shared.ShapeJson);
            Assert.NotEmpty(direct.Warnings);
            Assert.Empty(direct.PendingFunctions);
            var sharedError = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ImportSharedXmlMappingAsync(new(NativeMapImportTests.Map("Order/Item"), [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd]), TestContext.Current.CancellationToken));
            Assert.Contains("non-repeating target", sharedError.Message);
            var conversionError = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ImportNativeXmlMappingAsync(new(NativeMapImportTests.Map("Order/Item"), [NativeMapImportTests.SourceXsd], [NativeMapImportTests.TargetXsd]), TestContext.Current.CancellationToken));
            Assert.Contains("non-repeating target", conversionError.Message);
            var schemaError = await Assert.ThrowsAsync<InvalidOperationException>(() => client.AnalyzeXmlMappingSchemasAsync(new(["<!DOCTYPE x SYSTEM 'file:///not-read'><x/>"]), TestContext.Current.CancellationToken));
            Assert.Contains("DTD", schemaError.Message);
            var invalid = await Assert.ThrowsAsync<InvalidOperationException>(() => client.PreviewXmlMappingAsync(new(XmlMappingTests.Json(), "<wrong />"), TestContext.Current.CancellationToken));
            Assert.Contains("exactly one scalar", invalid.Message);
            using var missing = await http.PostAsJsonAsync("/api/flow-designer/xml-mapping/preview", new XmlMappingPreviewRequestViewModel("", ""), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            using var unsafeXml = await http.PostAsJsonAsync("/api/flow-designer/xml-mapping/preview", new XmlMappingPreviewRequestViewModel(XmlMappingTests.Json(), "<!DOCTYPE x SYSTEM 'file:///not-read'><x/>"), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, unsafeXml.StatusCode);
            Assert.Contains("DTD", await unsafeXml.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            using var future = await http.PostAsJsonAsync("/api/flow-designer/xml-mapping/preview", new XmlMappingPreviewRequestViewModel(XmlMappingTests.Json(XmlMappingTests.Map with { Version = 3 }), XmlMappingTests.Sample), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, future.StatusCode);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }
}
