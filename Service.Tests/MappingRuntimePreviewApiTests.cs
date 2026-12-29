using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.CompatibilityPack;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Mulse.Modules.Workflow;
using Service.Endpoints;
using Service.Mapping;
using Service.Middleware;

namespace Service.Tests;

public sealed class MappingRuntimePreviewApiTests
{
    [Fact]
    public async Task Capabilities_DescribeBuiltInTrustedPluginAndSourceOnlyPathsWithoutInvokingModules()
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        using var response = await server.Client.GetAsync("/api/flow-designer/maps/runtime-preview/capabilities", TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var capabilities = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewCapabilityResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(capabilities);
        Assert.Equal(MappingRuntimePreview.CurrentVersion, capabilities.Version);
        var dispatch = Assert.Single(capabilities.Backends, backend => backend.Backend == RenderDispatchDefinition.ModuleId);
        Assert.Equal("PreviewableBuiltIn", dispatch.Capability);
        Assert.Equal("PreviewableTrustedPlugin", Assert.Single(dispatch.Modules, module => module.Module == "structured-xml-map-render").Capability);
        Assert.Equal("PreviewableBuiltIn", Assert.Single(dispatch.Modules, module => module.Module == "xslt-render").Capability);
        Assert.Equal("SourceOnlyNotPreviewable", Assert.Single(dispatch.Modules, module => module.Module == "other-renderers").Capability);
        var join = Assert.Single(capabilities.Backends, backend => backend.Backend == MultiSourceJoinMapAugmentModule.ModuleId);
        Assert.Equal("PreviewableTrustedPlugin", Assert.Single(join.Modules, module => module.Module == "configured-transform").Capability);
        var structuredXml = Assert.Single(capabilities.Backends, backend => backend.Backend == StructuredXmlMapRenderModule.ModuleId);
        Assert.Equal("PreviewableBuiltIn", structuredXml.Capability);
        Assert.Equal("PreviewableTrustedPlugin", Assert.Single(structuredXml.Modules, module => module.Module == "configured-transform").Capability);
        var pipeline = Assert.Single(capabilities.Backends, backend => backend.Backend == RenderPipelineDefinition.ModuleId);
        Assert.Contains("1-32 ordered inline structured XML map or XSLT stages", pipeline.Reason, StringComparison.Ordinal);
        Assert.Equal("PreviewableTrustedPlugin", Assert.Single(pipeline.Modules, module => module.Module == "structured-xml-map-render").Capability);
        Assert.Equal("PreviewableBuiltIn", Assert.Single(pipeline.Modules, module => module.Module == "xslt-render").Capability);
        Assert.Contains("16,000,000 bytes", capabilities.LimitsAndWarnings, StringComparison.Ordinal);
        Assert.Contains("no hard timeout", capabilities.LimitsAndWarnings, StringComparison.Ordinal);
        Assert.Empty(invoker.Modules);
    }

    [Fact]
    public async Task StructuredXmlMap_RequiresExplicitTransformTrustBeforeInvocation()
    {
        await using var server = await StartAsync(moduleInvoker: new NoopTransformInvoker());
        var request = StructuredXmlMapRequest(allowTrustedPlugins: false);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(body.Contains("AllowTrustedPlugins", StringComparison.Ordinal), body);
    }

    [Fact]
    public async Task StructuredXmlMap_RunsProductionRendererAndReturnsExpectedComparison()
    {
        await using var server = await StartAsync(moduleInvoker: new RecordingTransformInvoker());
        var request = StructuredXmlMapRequest(allowTrustedPlugins: true) with { ExpectedOutputs = ["<Output id=\"trusted-transform-result\" />"] };
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.True(preview.MatchesExpected);
        Assert.Contains("trusted-transform-result", Assert.Single(preview.Outputs).Content, StringComparison.Ordinal);
        Assert.Contains("without sandbox isolation", preview.ExecutionWarning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StructuredXmlPipelineStage_RequiresTrustAndUsesProductionRenderer()
    {
        var transforms = new RecordingTransformInvoker();
        await using var server = await StartAsync(moduleInvoker: transforms);
        var map = StructuredXmlMapRequest(allowTrustedPlugins: true);
        var stages = new[] { new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, map.Settings) };
        var settings = new Dictionary<string, string>
        {
            ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };
        var request = new MappingRuntimePreviewRequest(1, RenderPipelineDefinition.ModuleId, "Synthetic", settings,
            [new("input.xml", "<Input id='source-value' />", "application/xml", new())], ["<Output id=\"trusted-transform-result\" />"]);

        using var denied = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains("AllowTrustedPlugins=true", await denied.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(0, transforms.Calls);

        using var accepted = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request with { AllowTrustedPlugins = true }, TestContext.Current.CancellationToken);
        accepted.EnsureSuccessStatusCode();
        var preview = await accepted.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.True(preview.MatchesExpected);
        Assert.Contains("without sandbox isolation", preview.ExecutionWarning, StringComparison.Ordinal);
        Assert.Contains(preview.Diagnostics.Calls!, call => call.Module == "structured-xml-map-render");
        Assert.Equal(1, transforms.Calls);
        Assert.Equal("trusted-transform-result", System.Xml.Linq.XDocument.Parse(Assert.Single(preview.Outputs).Content).Root!.Attribute("id")!.Value);
    }

    [Fact]
    public async Task StructuredXmlDispatchChoice_RequiresTrustAndUsesProductionRenderer()
    {
        var transforms = new RecordingTransformInvoker();
        await using var server = await StartAsync(moduleInvoker: transforms);
        var map = StructuredXmlMapRequest(allowTrustedPlugins: true);
        var choice = new RenderDispatchCase { Value = "structured", Module = StructuredXmlMapRenderModule.ModuleId, Settings = map.Settings };
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map",
            ["casesJson"] = System.Text.Json.JsonSerializer.Serialize(new[] { choice }, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [new("input.xml", "<Input id='source-value' />", "application/xml", new() { ["map"] = "structured" })],
            ["<Output id=\"trusted-transform-result\" />"]);

        using var denied = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        Assert.Contains("AllowTrustedPlugins=true", await denied.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal(0, transforms.Calls);

        using var accepted = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request with { AllowTrustedPlugins = true }, TestContext.Current.CancellationToken);
        accepted.EnsureSuccessStatusCode();
        var preview = await accepted.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.True(preview.MatchesExpected);
        Assert.Equal("structured", Assert.Single(preview.Diagnostics.Calls!, call => call.Module == StructuredXmlMapRenderModule.ModuleId).SelectionValues.Single());
        Assert.Equal(1, transforms.Calls);
    }

    [Fact]
    public async Task JoinScenario_UsesRuntimeSemanticsAndReturnsBoundedDiagnostics()
    {
        await using var server = await StartAsync();
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", JoinSettings(),
        [
            Payload("L", "left.json", "{\"id\":1,\"sku\":\"A\"}", "L"),
            Payload("L", "left-2.json", "{\"id\":2,\"sku\":\"B\"}", "L"),
            Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\",\"qty\":3}", "R"),
            Payload("R", "right-2.json", "{\"id\":1,\"sku\":\"A\",\"qty\":4}", "R")
        ]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.Equal(1, preview.Version);
        Assert.Equal("Synthetic", preview.ExecutionMode);
        Assert.Equal(2, preview.Diagnostics.LeftRowCount);
        Assert.Equal(2, preview.Diagnostics.RightRowCount);
        Assert.Equal(2, preview.Diagnostics.MatchedPairCount);
        Assert.Equal(1, preview.Diagnostics.UnmatchedLeftCount);
        Assert.Equal(0, preview.Diagnostics.UnmatchedRightCount);
        Assert.Equal(3, preview.Diagnostics.OutputCount);
        Assert.Equal(3, preview.Outputs.Count);
        Assert.Equal("Left", preview.Outputs[0].Metadata["joinKind"]);
        Assert.Contains("\"qty\":3", preview.Outputs[0].Content);
        Assert.Contains("\"qty\":4", preview.Outputs[1].Content);
        Assert.True(preview.Outputs.All(output => output.Metadata["sourceId"] == MultiSourceJoinMapAugmentModule.ModuleId));
    }

    [Theory]
    [InlineData("Inner", 1, 1, 0)]
    [InlineData("Left", 1, 1, 1)]
    [InlineData("Right", 1, 1, 1)]
    [InlineData("Full", 1, 1, 2)]
    public async Task JoinScenario_UsesRequestedJoinKindIncludingZeroOutputDiagnostics(string kind, int expectedUnmatchedLeft, int expectedUnmatchedRight, int expectedOutputCount)
    {
        await using var server = await StartAsync();
        var settings = JoinSettings();
        settings["joinKind"] = kind;
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
        [Payload("L", "left.json", "{\"id\":1}", "L"), Payload("R", "right.json", "{\"id\":2}", "R")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.Equal(expectedUnmatchedLeft, preview.Diagnostics.UnmatchedLeftCount);
        Assert.Equal(expectedUnmatchedRight, preview.Diagnostics.UnmatchedRightCount);
        Assert.Equal(expectedOutputCount, preview.Diagnostics.OutputCount);
        Assert.Equal(kind, preview.Diagnostics.JoinKind);
    }

    [Fact]
    public async Task JoinScenario_ExpandsArrayPayloadsAndBuildsNestedOutput()
    {
        await using var server = await StartAsync();
        var settings = JoinSettings();
        settings["resultCardinality"] = "Nested";
        settings["nestedTargetPath"] = "details";
        settings["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"$.id\",\"targetField\":\"id\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"$.qty\",\"targetField\":\"qty\"}]";
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
        [
            Payload("L", "left-array.json", "[{\"id\":1,\"sku\":\"A\"},{\"id\":2,\"sku\":\"B\"}]", "L"),
            Payload("R", "right-array.json", "[{\"id\":1,\"sku\":\"A\",\"qty\":7},{\"id\":2,\"sku\":\"B\",\"qty\":8}]", "R")
        ]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.Equal(2, preview.Diagnostics.LeftRowCount);
        Assert.Equal(2, preview.Diagnostics.RightRowCount);
        Assert.Equal(2, preview.Diagnostics.MatchedPairCount);
        Assert.Equal("Nested", preview.Diagnostics.Cardinality);
        Assert.Equal(2, preview.Outputs.Count);
        Assert.Contains("\"details\":[{\"qty\":7}]", preview.Outputs[0].Content);
    }

    [Fact]
    public async Task XmlPartsPipeline_PreservesConfiguredOrderRootNamespaceAndRuntimeMetadataSemantics()
    {
        var invoker = new ActualXmlPipelineInvoker();
        await using var server = await StartAsync(renderInvoker: invoker);
        const string aggregateNamespace = "urn:parts";
        var mapping = ParsedDataMappingTests.MapJson(
            new() { SourcePath = $"xml:/{{{aggregateNamespace}}}Root/InputMessagePart_0/{{urn:billing}}Billing/{{urn:billing}}Id/text()", TargetPath = "/billingId" },
            new() { SourcePath = $"xml:/{{{aggregateNamespace}}}Root/InputMessagePart_1/{{urn:index}}MessageIndexer/{{urn:index}}Count/text()", TargetPath = "/indexCount" });
        var shape = System.Text.Json.JsonSerializer.Serialize(new StructuredXmlShape
        {
            Root = new StructuredXmlElementShape
            {
                Name = "Result",
                Children =
                [
                    new() { Name = "BillingId", Text = new() { Path = "/billingId" } },
                    new() { Name = "IndexCount", Text = new() { Path = "/indexCount" } }
                ]
            }
        }, ParsedDataMapping.JsonOptions);
        var stages = new[]
        {
            new RenderPipelineStage("xml-parts-render", new Dictionary<string, string>
            {
                ["rootName"] = "Root", ["rootNamespace"] = aggregateNamespace,
                ["partNames"] = "InputMessagePart_0,InputMessagePart_1", ["outputName"] = "aggregate.xml"
            }),
            new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string> { ["mappingJson"] = mapping, ["shapeJson"] = shape })
        };
        var settings = new Dictionary<string, string>
        {
            ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };
        var request = new MappingRuntimePreviewRequest(1, "render-pipeline", "Synthetic", settings,
        [
            new("billing.xml", "<Billing xmlns='urn:billing'><Id>42</Id></Billing>", "application/xml", new() { ["private"] = "billing-secret" }),
            new("index.xml", "<MessageIndexer xmlns='urn:index'><Count>2</Count></MessageIndexer>", "application/xml", new() { ["private"] = "index-secret" })
        ]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);

        Assert.NotNull(preview);
        var calls = preview.Diagnostics.Calls;
        Assert.NotNull(calls);
        Assert.Equal(new[] { "xml-parts-render", StructuredXmlMapRenderModule.ModuleId }, calls.Select(call => call.Module));
        Assert.Equal(new[] { 2, 1 }, calls.Select(call => call.InputCount));
        var mapInput = Assert.Single(invoker.PartsOutput!.Payloads);
        Assert.Equal("aggregate.xml", mapInput.Name);
        Assert.Equal("application/xml", mapInput.ContentType);
        Assert.Empty(mapInput.Metadata);
        var aggregate = System.Xml.Linq.XDocument.Parse(mapInput.GetText()).Root!;
        Assert.Equal(System.Xml.Linq.XName.Get("Root", aggregateNamespace), aggregate.Name);
        Assert.Equal(new[] { "InputMessagePart_0", "InputMessagePart_1" }, aggregate.Elements().Select(element => element.Name.LocalName));
        Assert.Equal("Billing", aggregate.Elements().First().Elements().Single().Name.LocalName);
        Assert.Equal("MessageIndexer", aggregate.Elements().Last().Elements().Single().Name.LocalName);
        var output = Assert.Single(preview.Outputs);
        Assert.Equal("aggregate.xml", output.Name);
        Assert.Equal("application/xml", output.ContentType);
        Assert.Equal(StructuredXmlMapRenderModule.ModuleId, output.Metadata["renderedBy"]);
        Assert.Equal("Xml", output.Metadata["renderedFormat"]);
        Assert.False(output.Metadata.ContainsKey("private"));
        Assert.Equal("42", System.Xml.Linq.XDocument.Parse(output.Content).Root!.Element("BillingId")!.Value);
        Assert.Equal("2", System.Xml.Linq.XDocument.Parse(output.Content).Root!.Element("IndexCount")!.Value);
        Assert.Equal(1, preview.Diagnostics.OutputCount);
        Assert.Equal("render-pipeline", preview.Backend);
        Assert.Equal("Synthetic", preview.ExecutionMode);
    }

    [Fact]
    public async Task XmlPartsPipeline_RejectsWrongStageOrderBeforeInvokingAnyRenderer()
    {
        var invoker = new ActualXmlPipelineInvoker();
        await using var server = await StartAsync(renderInvoker: invoker);
        var stages = new[]
        {
            new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, StructuredXmlMapRequest(false).Settings),
            new RenderPipelineStage("xml-parts-render", new Dictionary<string, string>
            {
                ["rootName"] = "Root", ["partNames"] = "a", ["outputName"] = "parts.xml"
            })
        };
        var request = new MappingRuntimePreviewRequest(1, "render-pipeline", "Synthetic",
            new() { ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) },
            [new("one.xml", "<one />", "application/xml"), new("two.xml", "<two />", "application/xml")]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(invoker.Modules);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("other stages are not invoked", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("xsltPath", "private-path.xsl", "does not read XSLT files")]
    [InlineData("xsltText", "{{secret:private-value}}", "never resolves config/secret references")]
    [InlineData("parametersJson", "{", "requires valid inline parametersJson JSON")]
    public async Task PipelinePreflight_ReturnsSafeSpecificDiagnosticsWithoutInvokingStages(string key, string value, string diagnostic)
    {
        var invoker = new ActualXmlPipelineInvoker();
        await using var server = await StartAsync(renderInvoker: invoker);
        var settings = new Dictionary<string, string> { ["xsltText"] = XmlMapWorkspaceTests.Stylesheet, [key] = value };
        var stages = new[] { new RenderPipelineStage("xslt-render", settings) };
        var request = new MappingRuntimePreviewRequest(1, "render-pipeline", "Synthetic",
            new() { ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) },
            [new("sample.xml", "<Input />", "application/xml")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(diagnostic, body, StringComparison.Ordinal);
        if (value.Length > 1) Assert.DoesNotContain(value, body, StringComparison.Ordinal);
        Assert.Empty(invoker.Modules);
    }

    [Fact]
    public async Task XmlPartsPipeline_MapFailureDoesNotReturnIntermediateAggregate()
    {
        var invoker = new ActualXmlPipelineInvoker();
        await using var server = await StartAsync(renderInvoker: invoker);
        var stages = new[]
        {
            new RenderPipelineStage("xml-parts-render", new Dictionary<string, string>
            {
                ["rootName"] = "Root", ["partNames"] = "first,second", ["outputName"] = "parts.xml"
            }),
            new RenderPipelineStage(StructuredXmlMapRenderModule.ModuleId, new Dictionary<string, string>
            {
                ["mappingJson"] = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "xml:/Root/first/Missing/text()", TargetPath = "/value" }),
                ["shapeJson"] = "{\"root\":{\"name\":\"Result\",\"children\":[{\"name\":\"Value\",\"text\":{\"path\":\"/value\"}}]}}"
            })
        };
        var request = new MappingRuntimePreviewRequest(1, "render-pipeline", "Synthetic",
            new() { ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) },
            [new("one.xml", "<one>private-first</one>", "application/xml"), new("two.xml", "<two />", "application/xml")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.False(response.IsSuccessStatusCode, body);
        Assert.Equal(new[] { "xml-parts-render" }, invoker.Modules);
        Assert.DoesNotContain("private-first", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DispatchScenario_UsesExactSelectionAndCurrentBatchGrouping()
    {
        var renderInvoker = new XmlOutputDispatchRenderInvoker();
        await using var server = await StartAsync(renderInvoker);
        const string stylesheet = "<xsl:stylesheet version=\"1.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:output method=\"xml\"/><xsl:template match=\"/\"><Output/></xsl:template></xsl:stylesheet>";
        var settings = DispatchSettings("PerSelection", stylesheet);
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
        [Payload("input", "1.xml", "<one/>", "A"), Payload("input", "2.xml", "<two/>", "B"), Payload("input", "3.xml", "<three/>", "A")],
        ["<output>one/|xslt-render</output>", "<output>three/|xslt-render</output>", "<output>two/|xslt-render</output>"],
        ExpectedOutputContentTypes: ["application/xml", "application/xml", "application/xml"]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.True(preview.MatchesExpected);
        Assert.Equal("PerSelection", preview.Diagnostics.DispatchBatchMode);
        var calls = preview.Diagnostics.Calls;
        Assert.NotNull(calls);
        Assert.Equal(new[] { "A", "B" }, calls.SelectMany(call => call.SelectionValues));
        Assert.Equal(new[] { "xslt-render", "xslt-render" }, renderInvoker.Modules);
        Assert.Equal(new[] { 2, 1 }, calls.Select(call => call.InputCount));
    }

    [Fact]
    public async Task JoinScenario_ComparesJsonStructurallyAndReportsFormats()
    {
        await using var server = await StartAsync();
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", JoinSettings(),
        [Payload("L", "left.json", "{\"id\":1,\"sku\":\"A\"}", "L"), Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\",\"qty\":2}", "R")],
        ["{\"qty\":2,\"id\":1}"], ExpectedOutputContentTypes: ["application/json"]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);

        Assert.NotNull(preview);
        Assert.True(preview.MatchesExpected);
        var comparison = Assert.Single(preview.ComparisonDiagnostics!.Outputs);
        Assert.Equal("JSON", comparison.ActualFormat);
        Assert.True(comparison.ActualFormatValid);
        Assert.True(comparison.ExpectedFormatValid);
        Assert.True(comparison.FormatsMatch);
    }

    [Fact]
    public async Task RuntimePreview_ComparesXmlByExpandedNamesIgnoringPrefixesAttributesAndWhitespace()
    {
        const string actualXml = "<p:Result xmlns:p=\"urn:result\" a=\"1\" b=\"2\"><p:Value>42</p:Value></p:Result>";
        const string expectedXml = "<?xml version=\"1.0\"?><q:Result b=\"2\" xmlns:q=\"urn:result\" a=\"1\">\n  <q:Value>42</q:Value>\n</q:Result>";
        var invoker = new FixedOutputRenderInvoker(actualXml, "application/xml");
        await using var server = await StartAsync(renderInvoker: invoker);
        var stages = new[] { new RenderPipelineStage("xslt-render", new Dictionary<string, string> { ["xsltText"] = XmlMapWorkspaceTests.Stylesheet }) };
        var settings = new Dictionary<string, string>
        {
            ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };
        var request = new MappingRuntimePreviewRequest(1, "render-pipeline", "Synthetic", settings,
            [new("input.xml", "<input />", "application/xml")], [expectedXml], ExpectedOutputContentTypes: ["application/xml"]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);

        Assert.NotNull(preview);
        Assert.Equal(actualXml, Assert.Single(preview.Outputs).Content);
        Assert.True(preview.MatchesExpected);
        Assert.True(Assert.Single(preview.ComparisonDiagnostics!.Outputs).FormatsMatch);
    }

    [Theory]
    [InlineData("<root><value> </value></root>", "<root><value /></root>")]
    [InlineData("<root xml:space='preserve'> <child /></root>", "<root xml:space='preserve'><child /></root>")]
    [InlineData("<root>before <b/> after</root>", "<root>before<b/>after</root>")]
    public async Task RuntimePreview_XmlComparisonPreservesSignificantWhitespace(string actual, string expected)
    {
        await using var server = await StartAsync(new FixedOutputRenderInvoker(actual, "application/xml"));
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"xslt-render\",\"settings\":{\"xsltText\":\"<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Output/></xsl:template></xsl:stylesheet>\"}}]"
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [new("input.xml", "<input/>", "application/xml", new() { ["map"] = "A" })], [expected]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.False(preview.MatchesExpected);
        Assert.True(Assert.Single(preview.ComparisonDiagnostics!.Outputs).ActualFormatValid);
    }

    [Fact]
    public void RuntimePreview_UsesSharedComparatorForHtmlTextWithoutXmlParsing()
    {
        var comparison = MappingOutputComparison.Compare("<html>", "HTML", "<html>", "HTML", TestContext.Current.CancellationToken);

        Assert.True(comparison.Matches);
        Assert.Equal("HTML", comparison.ActualFormat);
        Assert.True(comparison.ActualFormatValid);
        Assert.True(comparison.ExpectedFormatValid);
    }

    [Fact]
    public void RuntimePreview_UsesSharedComparatorForUnsupportedMediaType()
    {
        var comparison = MappingOutputComparison.Compare("bytes", "Unknown", "bytes", "Unknown", TestContext.Current.CancellationToken);

        Assert.False(comparison.Matches);
        Assert.False(comparison.ActualFormatValid);
        Assert.False(comparison.ExpectedFormatValid);
        Assert.Contains("unsupported content type", comparison.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimePreview_UsesSharedComparatorForDeclaredFormatMismatch()
    {
        var comparison = MappingOutputComparison.Compare("<html>", "HTML", "<expected />", "XML", TestContext.Current.CancellationToken);

        Assert.False(comparison.Matches);
        Assert.True(comparison.ActualFormatValid);
        Assert.True(comparison.ExpectedFormatValid);
        Assert.False(comparison.FormatsMatch);
        Assert.Contains("does not match", comparison.Diagnostic, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{broken}", "{\"value\":1}", false, true)]
    [InlineData("{\"value\":1}", "{broken}", true, false)]
    public void RuntimePreview_UsesSharedComparatorForJsonValidation(string actual, string expected, bool actualValid, bool expectedValid)
    {
        var comparison = MappingOutputComparison.Compare(actual, "JSON", expected, "JSON", TestContext.Current.CancellationToken);

        Assert.False(comparison.Matches);
        Assert.Equal(actualValid, comparison.ActualFormatValid);
        Assert.Equal(expectedValid, comparison.ExpectedFormatValid);
        Assert.NotNull(comparison.Diagnostic);
    }

    [Fact]
    public async Task DispatchScenario_PerPayloadPreservesInputOrder()
    {
        var renderInvoker = new XmlOutputDispatchRenderInvoker();
        await using var server = await StartAsync(renderInvoker);
        const string stylesheet = "<xsl:stylesheet version=\"1.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:output method=\"xml\"/><xsl:template match=\"/\"><Output/></xsl:template></xsl:stylesheet>";
        var settings = DispatchSettings("PerPayload", stylesheet);
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "1.xml", "<one/>", "A"), Payload("input", "2.xml", "<two/>", "B"), Payload("input", "3.xml", "<three/>", "A")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.Equal(new[] { "xslt-render", "xslt-render", "xslt-render" }, renderInvoker.Modules);
        Assert.Equal(new[] { 1, 1, 1 }, preview.Diagnostics.Calls!.Select(call => call.InputCount));
        Assert.Equal(new[] { "one/|xslt-render", "two/|xslt-render", "three/|xslt-render" },
            preview.Outputs.Select(output => System.Xml.Linq.XElement.Parse(output.Content).Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchScenario_MissingOrUnknownSelectionsFailWithoutCallingRenderers(bool missing)
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"xslt-render\",\"settings\":{}}]"
        };
        var payload = Payload("input", "1.xml", "one", missing ? "A" : "unknown");
        if (missing) payload.Metadata!.Remove("map");
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings, [payload]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("Every synthetic input must select a configured renderer", body, StringComparison.Ordinal);
        Assert.Empty(invoker.Modules);
    }

    [Theory]
    [InlineData("xslt-render", "XsltPath", "C:\\\\not-read.xslt")]
    [InlineData("xslt-render", "xsltText", "{{config:stylesheet}}")]
    [InlineData("structured-xml-map-render", "mappingJson", "{{secret:mapping}}")]
    public async Task DispatchScenario_RejectsFileAndConfigReferencesBeforeAnyInvocation(string module, string key, string value)
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var choiceSettings = new Dictionary<string, string> { [key] = value };
        if (module == StructuredXmlMapRenderModule.ModuleId) choiceSettings["shapeJson"] = "{\"root\":{\"name\":\"Output\"}}";
        var cases = new[] { new { value = "A", module, settings = choiceSettings } };
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = System.Text.Json.JsonSerializer.Serialize(cases)
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "1.xml", "one", "A")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(invoker.Modules);
        Assert.DoesNotContain("outputs", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DispatchScenario_RejectsCaseVariantRendererId()
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"XML-MAPPING-RENDER\",\"settings\":{}}]"
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "1.xml", "one", "A")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(invoker.Modules);
    }

    [Theory]
    [InlineData("\"Transform\"")]
    [InlineData("3")]
    public async Task JoinScenario_TransformMappingsRequireExplicitTrustedPluginAcknowledgement(string sourceKind)
    {
        await using var server = await StartAsync();
        var settings = JoinSettings();
        settings["mappingJson"] = "[{\"SourceKind\":" + sourceKind + ",\"sourcePath\":\"$.id\",\"targetField\":\"id\"}]";
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
            [Payload("L", "left.json", "{\"id\":1,\"sku\":\"A\"}", "L"), Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\"}", "R")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("AllowTrustedPlugins", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
    }

    [Fact]
    public async Task JoinScenario_ReportsUncontainedPluginExecutionAfterExplicitAcknowledgement()
    {
        await using var server = await StartAsync(moduleInvoker: new RecordingTransformInvoker());
        var settings = JoinSettings();
        settings["mappingJson"] = "[{\"sourceKind\":\"Transform\",\"targetField\":\"value\",\"transformModule\":\"trusted-transform\",\"transformInputs\":[{\"sourceKind\":\"Left\",\"sourcePath\":\"$.id\"}]}]";
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
            [Payload("L", "left.json", "{\"id\":1,\"sku\":\"A\"}", "L"), Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\"}", "R")],
            AllowTrustedPlugins: true);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var preview = await response.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(preview);
        Assert.Contains("without sandbox isolation", preview.ExecutionWarning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RendererOutputLimitIsAppliedAtStageBoundaryAndReturnsNoPartialResult()
    {
        var invoker = new FixedOutputRenderInvoker(new string('x', 1_000_001), "text/plain");
        await using var server = await StartAsync(invoker);
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic",
            DispatchSettings("PerPayload", ""), [Payload("input", "input.xml", "sample", "A")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("renderer xslt-render output", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("count", 2, 64)]
    [InlineData("payload", 4, 4)]
    [InlineData("payload-bytes", 4, 4)]
    [InlineData("metadata", 16, 16)]
    [InlineData("metadata-bytes", 16, 16)]
    public async Task DispatchAggregateLimits_StopBeforeLaterInvocationsAndReturnNoPartialOutput(string limit, int allowedCalls, int allowedOutputs)
    {
        var invoker = new ExpandingRenderInvoker(limit);
        await using var server = await StartAsync(invoker);
        MappingRuntimePreviewRequest Request(int count) => new(1, RenderDispatchDefinition.ModuleId, "Synthetic",
            DispatchSettings("PerPayload", ""),
            Enumerable.Range(0, count).Select(index => Payload("input", $"{index}.xml", "sample", "A")).ToArray());

        using var atLimit = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", Request(allowedCalls), TestContext.Current.CancellationToken);
        atLimit.EnsureSuccessStatusCode();
        var result = await atLimit.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(allowedOutputs, result.Outputs.Count);
        Assert.Equal(allowedCalls, invoker.CallCount);

        invoker.CallCount = 0;
        using var overLimit = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", Request(allowedCalls + 2), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);
        Assert.Equal(allowedCalls + 1, invoker.CallCount);
        var body = await overLimit.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("aggregate output count, payload or metadata limit", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DispatchAggregateLimits_ApplyAcrossSelectionGroupsBeforeLaterGroupsRun()
    {
        var invoker = new ExpandingRenderInvoker("count");
        await using var server = await StartAsync(invoker);
        var settings = DispatchSettings("PerSelection", "");
        settings["casesJson"] = System.Text.Json.JsonSerializer.Serialize(new[]
        {
            new RenderDispatchCase { Value = "A", Module = "xslt-render", Settings = new() },
            new RenderDispatchCase { Value = "B", Module = "xslt-render", Settings = new() },
            new RenderDispatchCase { Value = "C", Module = "xslt-render", Settings = new() },
            new RenderDispatchCase { Value = "D", Module = "xslt-render", Settings = new() }
        });
        MappingRuntimePreviewRequest Request(params string[] selections) => new(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            selections.Select((selection, index) => Payload("input", $"{index}.xml", "sample", selection)).ToArray());

        using var atLimit = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", Request("A", "B", "A"), TestContext.Current.CancellationToken);
        atLimit.EnsureSuccessStatusCode();
        var result = await atLimit.Content.ReadFromJsonAsync<MappingRuntimePreviewResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(64, result.Outputs.Count);
        Assert.Equal(2, invoker.CallCount);

        invoker.CallCount = 0;
        using var overLimit = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", Request("A", "B", "C", "D"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);
        Assert.Equal(3, invoker.CallCount);
        var body = await overLimit.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("aggregate output count, payload or metadata limit", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, 500000, true)]
    [InlineData(false, 500001, false)]
    [InlineData(true, 500000, true)]
    [InlineData(true, 500001, false)]
    public async Task InputAndExpectedFixtureLimits_CountUtf8BytesBeforeInvokingRenderer(bool expectedFixture, int characters, bool accepted)
    {
        var invoker = new ExpandingRenderInvoker("single");
        await using var server = await StartAsync(invoker);
        var value = new string('\u00e9', characters);
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic",
            DispatchSettings("PerPayload", ""), [Payload("input", "input.xml", expectedFixture ? "sample" : value, "A")],
            expectedFixture ? [value] : null);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(accepted ? 1 : 0, invoker.CallCount);
        if (!accepted) Assert.DoesNotContain("outputs", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task JoinCrossProductStopsAtComparisonBudgetBeforeProducingPartialOutput()
    {
        await using var server = await StartAsync();
        var settings = JoinSettings();
        settings["joinKind"] = "Inner";
        settings["joinKeysJson"] = "[{\"leftPath\":\"$.id\",\"rightPath\":\"$.id\"}]";
        settings["mappingJson"] = "[]";
        var left = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 317).Select(id => new { id }));
        var right = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(1_000, 317).Select(id => new { id }));
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
            [Payload("L", "left.json", left, "L"), Payload("R", "right.json", right, "R")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("100000-comparison work limit", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);

        using var services = new ServiceCollection().AddSingleton<IModuleInvoker, NoopTransformInvoker>().BuildServiceProvider();
        var module = new MultiSourceJoinMapAugmentModule(services.GetRequiredService<IModuleInvoker>());
        var batch = new IntegrationBatch([
            new("left.json", BinaryData.FromString(left), "application/json", new Dictionary<string, string> { ["sourceId"] = "L" }),
            new("right.json", BinaryData.FromString(right), "application/json", new Dictionary<string, string> { ["sourceId"] = "R" })]);
        var exception = await Assert.ThrowsAsync<ArgumentException>(async () => await module.AugmentWithDiagnosticsAsync(
            new("test", "join", DateTimeOffset.UtcNow), batch,
            new ModuleStepDefinition { Module = MultiSourceJoinMapAugmentModule.ModuleId, Settings = settings },
            TestContext.Current.CancellationToken,
            new JoinExecutionLimits(10_000, 100_000, 64, 1_000_000, 4_000_000)));
        Assert.Contains("100000-comparison work limit", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RequestBodyLimit_EnforcesExactEncodedByteBoundaryBeforeBackendInvocation(bool chunked, bool tooLarge)
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"xslt-render\",\"settings\":{}}]"
        };
        var scenario = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "input.xml", "<input />", "A")]);
        var json = System.Text.Json.JsonSerializer.Serialize(scenario, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var size = MappingRuntimePreview.MaxRequestBodyBytes + (tooLarge ? 1 : 0);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/flow-designer/maps/runtime-preview")
        {
            Content = new StringContent(json.PadRight(size), System.Text.Encoding.UTF8, "application/json")
        };
        if (chunked) request.Headers.TransferEncodingChunked = true;
        using var response = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(tooLarge ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        if (tooLarge)
        {
            Assert.Empty(invoker.Modules);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Contains("16,000,000", body, StringComparison.Ordinal);
            Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
        }
        else Assert.Equal("xslt-render", Assert.Single(invoker.Modules));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestBodyLimit_CountsMultibyteUtf8OnChunkedRequests(bool tooLarge)
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"xslt-render\",\"settings\":{}}]"
        };
        var scenario = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "input.xml", "<input>\u00e9</input>", "A")]);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        var json = System.Text.Json.JsonSerializer.Serialize(scenario, options);
        var extraBytes = System.Text.Encoding.UTF8.GetByteCount(json) - json.Length;
        Assert.True(extraBytes > 0);
        var size = MappingRuntimePreview.MaxRequestBodyBytes + (tooLarge ? 1 : 0);
        var body = json.PadRight(size - extraBytes);
        Assert.Equal(size, System.Text.Encoding.UTF8.GetByteCount(body));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/flow-designer/maps/runtime-preview")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
        request.Headers.TransferEncodingChunked = true;
        using var response = await server.Client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(tooLarge ? HttpStatusCode.RequestEntityTooLarge : HttpStatusCode.OK, response.StatusCode);
        if (tooLarge) Assert.Empty(invoker.Modules);
        else Assert.Equal("xslt-render", Assert.Single(invoker.Modules));
    }

    [Theory]
    [InlineData("{", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("null", "application/json", HttpStatusCode.BadRequest)]
    [InlineData("{}", "text/plain", HttpStatusCode.UnsupportedMediaType)]
    public async Task RequestBody_InvalidJsonOrMediaTypeFailsWithoutBackendInvocation(string body, string contentType, HttpStatusCode status)
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        using var content = new StringContent(body, System.Text.Encoding.UTF8, contentType);
        using var response = await server.Client.PostAsync("/api/flow-designer/maps/runtime-preview", content, TestContext.Current.CancellationToken);
        Assert.Equal(status, response.StatusCode);
        Assert.Empty(invoker.Modules);
    }

    [Fact]
    public async Task InvalidAndPluginDispatchScenariosFailWithoutCallingRenderers()
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"untrusted-renderer\",\"settings\":{}}]"
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "1.xml", "one", "A")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("allows only structured-xml-map-render and xslt-render", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Empty(invoker.Modules);
    }

    [Fact]
    public async Task DispatchScenario_RejectsRetiredXmlMappingRendererBeforeInvocation()
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"A\",\"module\":\"xml-mapping-render\",\"settings\":{}}]"
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "1.xml", "one", "A")]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("other renderer code is not invoked", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Empty(invoker.Modules);
    }

    [Fact]
    public async Task Pipeline_RejectsRetiredXmlMappingRendererBeforeInvocation()
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var stages = new[] { new RenderPipelineStage("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = "{}" }) };
        var request = new MappingRuntimePreviewRequest(1, RenderPipelineDefinition.ModuleId, "Synthetic",
            new() { ["stagesJson"] = System.Text.Json.JsonSerializer.Serialize(stages, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)) },
            [new("input.xml", "<Input />", "application/xml")]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("other stages are not invoked", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Empty(invoker.Modules);
    }

    [Fact]
    public async Task DispatchFailureAfterFirstInvocation_ReturnsNoPartialOutput()
    {
        var invoker = new RecordingRenderInvoker { FailOnCall = 2 };
        await using var server = await StartAsync(invoker);
        var settings = new Dictionary<string, string>
        {
            ["metadataKey"] = "map", ["batchMode"] = "PerPayload",
            ["casesJson"] = "[{\"value\":\"A\",\"module\":\"xslt-render\",\"settings\":{}}]"
        };
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "1.xml", "one", "A"), Payload("input", "2.xml", "two", "A")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(2, invoker.Modules.Count);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("one|xslt-render", body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("argument", HttpStatusCode.BadRequest)]
    [InlineData("invalid-operation", HttpStatusCode.Conflict)]
    [InlineData("unexpected", HttpStatusCode.InternalServerError)]
    [InlineData("cancelled", HttpStatusCode.InternalServerError)]
    public async Task BackendFailure_DoesNotDiscloseExceptionContentInResponseOrLogs(string kind, HttpStatusCode status)
    {
        const string secret = "private-payload-and-settings";
        var logs = new CaptureLogProvider();
        var invoker = new FailingRenderInvoker(kind, secret + new string('x', 100_000));
        await using var server = await StartAsync(renderInvoker: invoker, logProvider: logs);
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic",
            DispatchSettings("PerPayload", ""), [Payload("input", "input.xml", secret, "A")]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);

        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
        Assert.True(body.Length < 2_000);
        Assert.Contains(logs.Messages, message => message.Contains("Synthetic mapping preview failed", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeNamedStructuredPreview_UsesProductionRendererOverHttp(bool transform)
    {
        var invoker = new StructuredNamedRenderInvoker();
        await using var server = await StartAsync(renderInvoker: invoker);
        var settings = StructuredXmlMapRequest(false).Settings;
        if (!transform)
            settings["mappingJson"] = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap { SourcePath = "xml:/Input/@id", TargetPath = "/id" });
        var flow = System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 1, durable = true,
            nodes = new[] { new { id = "map", kind = "Render", module = StructuredXmlMapRenderModule.ModuleId, settings, inputMessages = new[] { "in" }, messageName = "out" } }
        });
        var request = new NativeNamedRenderPreviewRequest(flow, "map", [new("in", "sample.xml", "<Input id='42'/>", "application/xml", new() { ["keep"] = "original" })]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/native/named-render-preview", request, TestContext.Current.CancellationToken);
        if (transform)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(0, invoker.Calls);
        }
        else
        {
            response.EnsureSuccessStatusCode();
            var preview = await response.Content.ReadFromJsonAsync<NativeNamedRenderPreviewResponse>(TestContext.Current.CancellationToken);
            Assert.NotNull(preview);
            Assert.Equal("42", System.Xml.Linq.XDocument.Parse(preview.Output.Content).Root!.Attribute("id")!.Value);
            Assert.Equal("original", preview.Output.Metadata["keep"]);
            Assert.Equal(StructuredXmlMapRenderModule.ModuleId, preview.Output.Metadata["renderedBy"]);
            Assert.Equal(1, invoker.Calls);
        }
    }

    [Theory]
    [InlineData("argument", HttpStatusCode.BadRequest)]
    [InlineData("unexpected", HttpStatusCode.InternalServerError)]
    public async Task NativeNamedRendererFailure_DoesNotDiscloseExceptionContent(string kind, HttpStatusCode status)
    {
        const string secret = "private-renderer-content";
        var logs = new CaptureLogProvider();
        var invoker = new FailingRenderInvoker(kind, secret + new string('x', 100_000));
        await using var server = await StartAsync(renderInvoker: invoker, logProvider: logs);
        const string flow = "{\"version\":1,\"durable\":true,\"nodes\":[{\"id\":\"map\",\"kind\":\"Render\",\"module\":\"xslt-render\",\"settings\":{\"xsltText\":\"inline\"},\"inputMessages\":[\"in\"],\"messageName\":\"out\"}]}";
        var request = new NativeNamedRenderPreviewRequest(flow, "map", [new("in", "sample.xml", "<a/>", "application/xml", new())]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/native/named-render-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        Assert.True(body.Length < 2_000);
        Assert.Contains(logs.Messages, message => message.Contains("Synthetic named-message preview failed", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task TrustedTransformFailure_DoesNotDiscloseExceptionContentInResponseOrLogs()
    {
        const string secret = "private-transform-detail";
        var logs = new CaptureLogProvider();
        await using var server = await StartAsync(moduleInvoker: new FailingTransformInvoker(secret + new string('x', 100_000)), logProvider: logs);
        var settings = JoinSettings();
        settings["mappingJson"] = "[{\"sourceKind\":\"Transform\",\"targetField\":\"value\",\"transformModule\":\"trusted-transform\",\"transformInputs\":[{\"sourceKind\":\"Left\",\"sourcePath\":\"$.id\"}]}]";
        var request = new MappingRuntimePreviewRequest(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings,
            [Payload("L", "left.json", "{\"id\":1,\"sku\":\"A\"}", "L"), Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\"}", "R")],
            AllowTrustedPlugins: true);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);

        Assert.False(response.IsSuccessStatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(secret, body, StringComparison.Ordinal);
        Assert.DoesNotContain("outputs", body, StringComparison.OrdinalIgnoreCase);
        Assert.True(body.Length < 2_000);
        Assert.Contains(logs.Messages, message => message.Contains("Synthetic mapping preview failed", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidConfiguration_DoesNotDiscloseItsContents()
    {
        const string secret = "private-config-value";
        var settings = DispatchSettings("PerPayload", "");
        settings["casesJson"] = "[{\"value\":\"" + secret + "\",\"module\":]";
        var logs = new CaptureLogProvider();
        await using var server = await StartAsync(logProvider: logs);
        var request = new MappingRuntimePreviewRequest(1, RenderDispatchDefinition.ModuleId, "Synthetic", settings,
            [Payload("input", "input.xml", "sample", "A")]);

        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);

        Assert.False(response.IsSuccessStatusCode);
        Assert.DoesNotContain(secret, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.DoesNotContain(logs.Messages, message => message.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnsupportedNativeNamedMessageBackend_FailsClosed()
    {
        var invoker = new RecordingRenderInvoker();
        await using var server = await StartAsync(invoker);
        var request = new MappingRuntimePreviewRequest(1, "native-named-message-transform", "Synthetic", JoinSettings(),
            [Payload("L", "input.json", "{}", "L")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(invoker.Modules);
        Assert.DoesNotContain("outputs", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScenarioVersionAndModeAreValidatedAndPreviewDoesNotCreateFlows()
    {
        await using var server = await StartAsync();
        var request = new MappingRuntimePreviewRequest(2, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", JoinSettings(),
            [Payload("left", "left.json", "{}", "L")]);
        using var response = await server.Client.PostAsJsonAsync("/api/flow-designer/maps/runtime-preview", request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("version", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, string> DispatchSettings(string batchMode, string xsltText)
    {
        const string defaultStylesheet = "<xsl:stylesheet version=\"1.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:template match=\"/\"><Output/></xsl:template></xsl:stylesheet>";
        var stylesheet = string.IsNullOrEmpty(xsltText) ? defaultStylesheet : xsltText;
        var choices = new[]
        {
            new RenderDispatchCase { Value = "A", Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } },
            new RenderDispatchCase { Value = "B", Module = "xslt-render", Settings = new() { ["xsltText"] = stylesheet } }
        };
        return new Dictionary<string, string>
        {
            ["metadataKey"] = "map",
            ["batchMode"] = batchMode,
            ["casesJson"] = System.Text.Json.JsonSerializer.Serialize(choices, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))
        };
    }

    private static MappingRuntimePreviewRequest StructuredXmlMapRequest(bool allowTrustedPlugins)
    {
        var mapping = ParsedDataMappingTests.MapJson(new ParsedDataFieldMap
        {
            Kind = "Transform", TargetPath = "/id", TransformModule = "trusted-transform",
            TransformInputs = [new() { SourcePath = "xml:/Input/@id" }]
        });
        var shape = System.Text.Json.JsonSerializer.Serialize(new StructuredXmlShape
        {
            Root = new StructuredXmlElementShape { Name = "Output", Path = "", Attributes = [new() { Name = "id", Path = "/id" }] }
        }, ParsedDataMapping.JsonOptions);
        return new(1, StructuredXmlMapRenderModule.ModuleId, "Synthetic",
            new() { ["mappingJson"] = mapping, ["shapeJson"] = shape },
            [new("input.xml", "<Input id='source-value' />", "application/xml", new())],
            AllowTrustedPlugins: allowTrustedPlugins);
    }

    private static Dictionary<string, string> JoinSettings() => new()
    {
        ["leftSourceId"] = "L",
        ["rightSourceId"] = "R",
        ["joinKeysJson"] = "[{\"leftPath\":\"$.id\",\"rightPath\":\"$.id\"},{\"leftPath\":\"$.sku\",\"rightPath\":\"$.sku\"}]",
        ["joinKind"] = "Left",
        ["resultCardinality"] = "FanOut",
        ["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"$.id\",\"targetField\":\"id\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"$.qty\",\"targetField\":\"qty\"}]"
    };

    private static MappingRuntimePreviewPayload Payload(string sourceId, string file, string content, string selected)
        => new(file, content, "application/json", new Dictionary<string, string> { ["map"] = selected, ["sourceId"] = sourceId });

    private static async Task<TestServer> StartAsync(IRenderModuleInvoker? renderInvoker = null, IModuleInvoker? moduleInvoker = null, ILoggerProvider? logProvider = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        if (logProvider is not null) builder.Logging.AddProvider(logProvider);
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        builder.Services.AddSingleton(moduleInvoker ?? new NoopTransformInvoker());
        builder.Services.AddSingleton<IRenderModuleInvoker>(renderInvoker ?? new RecordingRenderInvoker());
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Synthetic preview must not create flows."));
        var app = builder.Build();
        app.UseExceptionHandler();
        app.MapDesignerEndpoints();
        app.MapNativeNamedRenderPreviewEndpoints();
        await app.StartAsync(TestContext.Current.CancellationToken);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new TestServer(app, new HttpClient { BaseAddress = new Uri(address) });
    }

    private sealed class TestServer(WebApplication app, HttpClient client) : IAsyncDisposable
    {
        public HttpClient Client { get; } = client;
        public async ValueTask DisposeAsync() { Client.Dispose(); await app.DisposeAsync(); }
    }

    private sealed class NoopTransformInvoker : IModuleInvoker
    {
        public Task<System.Text.Json.Nodes.JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context,
            IReadOnlyList<System.Text.Json.Nodes.JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No transform should be invoked by these join fixtures.");
    }

    private sealed class RecordingTransformInvoker : IModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<System.Text.Json.Nodes.JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context,
            IReadOnlyList<System.Text.Json.Nodes.JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<System.Text.Json.Nodes.JsonNode?>(System.Text.Json.Nodes.JsonValue.Create("trusted-transform-result"));
        }
    }

    private sealed class FailingTransformInvoker(string message) : IModuleInvoker
    {
        public Task<System.Text.Json.Nodes.JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context,
            IReadOnlyList<System.Text.Json.Nodes.JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new InvalidOperationException(message);
    }

    private sealed class XmlOutputDispatchRenderInvoker : IRenderModuleInvoker
    {
        public List<string> Modules { get; } = [];

        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Modules.Add(moduleId);
            var results = batch.Payloads.Select(payload => new IntegrationPayload(payload.Name,
                BinaryData.FromString(new System.Xml.Linq.XElement("output", $"{System.Xml.Linq.XElement.Parse(payload.GetText()).Name.LocalName}/|{moduleId}").ToString(System.Xml.Linq.SaveOptions.DisableFormatting)),
                "application/xml", payload.Metadata)).ToArray();
            return Task.FromResult(new IntegrationBatch(results));
        }
    }

    private sealed class CaptureLogProvider : ILoggerProvider
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CaptureLogger(Messages);
        public void Dispose() { }

        private sealed class CaptureLogger(System.Collections.Concurrent.ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception) + exception);
        }
    }

    private sealed class FailingRenderInvoker(string kind, string message) : IRenderModuleInvoker
    {
        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw kind switch
            {
                "argument" => new ArgumentException(message),
                "invalid-operation" => new InvalidOperationException(message),
                "cancelled" => new OperationCanceledException(message),
                _ => new Exception(message)
            };
    }

    private sealed class StructuredNamedRenderInvoker : IRenderModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Assert.Equal(StructuredXmlMapRenderModule.ModuleId, moduleId);
            Calls++;
            return new StructuredXmlMapRenderModule().RenderAsync(context, batch,
                new ModuleStepDefinition { Module = moduleId, Settings = new Dictionary<string, string>(settings, StringComparer.OrdinalIgnoreCase) }, cancellationToken);
        }
    }

    private sealed class RecordingRenderInvoker : IRenderModuleInvoker
    {
        public List<string> Modules { get; } = [];
        public int? FailOnCall { get; init; }
        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Modules.Add(moduleId);
            if (Modules.Count == FailOnCall) throw new InvalidOperationException("Renderer failed.");
            var result = batch.Payloads.Select(payload => payload with { Content = BinaryData.FromString(payload.GetText() + "|" + moduleId) }).ToArray();
            return Task.FromResult(new IntegrationBatch(result));
        }
    }

    private sealed class FixedOutputRenderInvoker(string content, string contentType) : IRenderModuleInvoker
    {
        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new IntegrationBatch([new IntegrationPayload("output", BinaryData.FromString(content), contentType, new Dictionary<string, string>())]));
        }
    }

    private sealed class ExpandingRenderInvoker(string limit) : IRenderModuleInvoker
    {
        public int CallCount { get; set; }

        public Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CallCount++;
            var content = limit switch { "payload" => new string('x', 1_000_000), "payload-bytes" => new string('\u00e9', 500_000), _ => "x" };
            var metadata = limit switch
            {
                "metadata" => new Dictionary<string, string> { ["k"] = new string('m', 4095) },
                "metadata-bytes" => new Dictionary<string, string> { ["k"] = new string('\u00e9', 2047) + "m" },
                _ => new Dictionary<string, string>()
            };
            var payload = new IntegrationPayload("output", BinaryData.FromString(content), "text/plain", metadata);
            return Task.FromResult(new IntegrationBatch(Enumerable.Repeat(payload, limit == "count" ? 32 : 1).ToArray()));
        }
    }

    private sealed class ActualXmlPipelineInvoker : IRenderModuleInvoker
    {
        private readonly XmlPartsRenderModule _parts = new();
        public List<string> Modules { get; } = [];
        public IntegrationBatch? PartsOutput { get; private set; }

        public async Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            Modules.Add(moduleId);
            if (moduleId != "xml-parts-render") throw new InvalidOperationException("Unexpected renderer invocation: " + moduleId);
            PartsOutput = await _parts.RenderAsync(context, batch,
                new() { Module = moduleId, Settings = new(settings, StringComparer.OrdinalIgnoreCase) }, cancellationToken);
            return PartsOutput;
        }
    }

    }
