using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.Modules.Mapping;
using Mulse.Modules.Sdk;

namespace Service.Tests;

public sealed class StructuredAugmentModuleTests
{
    private static IntegrationPayload Payload(string text, string name = "input.txt")
        => new(name, BinaryData.FromString(text), "text/plain", new Dictionary<string, string> { ["sourceId"] = "source", ["correlationId"] = "kept" });

    [Fact]
    public async Task ExistingModuleContractCanTransformTextToJsonWithoutBoilerplate()
    {
        var token = TestContext.Current.CancellationToken;
        IOrchestrationAugmentModule module = new ExampleModule(StructuredDataFormat.Text, StructuredDataFormat.Json,
            (input, _) => Task.FromResult<JsonNode?>(new JsonObject { ["value"] = input!.GetValue<string>().ToUpperInvariant() }));
        var result = await module.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("hello"), Payload("world", "second.txt")]), new(), token);
        Assert.Equal(2, result.Count);
        Assert.Equal("input.json", result.Payloads[0].Name);
        Assert.Equal("application/json", result.Payloads[0].ContentType);
        Assert.Equal("""{"value":"HELLO"}""", result.Payloads[0].GetText());
        Assert.Equal("""{"value":"WORLD"}""", result.Payloads[1].GetText());
        Assert.Equal("source", result.Payloads[0].Metadata["sourceId"]);
        Assert.Equal("kept", result.Payloads[0].Metadata["correlationId"]);
    }

    [Fact]
    public async Task ModulesCanSelectFormatPerPayload()
    {
        var token = TestContext.Current.CancellationToken;
        IOrchestrationAugmentModule module = new PerPayloadModule();
        var json = Payload("\"hello\"", "first.json") with { ContentType = "application/json" };
        var text = Payload("world", "second.txt");
        var result = await module.AugmentAsync(ParsedDataMappingTests.Context, new([json, text]), new(), token);
        Assert.Equal("application/json", result.Payloads[0].ContentType);
        Assert.Equal("\"HELLO\"", result.Payloads[0].GetText());
        Assert.Equal("text/plain", result.Payloads[1].ContentType);
        Assert.Equal("WORLD", result.Payloads[1].GetText());
        Assert.Equal("second.txt", result.Payloads[1].Name);
    }

    [Fact]
    public async Task JsonNullIsAValueAndXmlOutputUsesUtf8WithoutChangingTheTree()
    {
        var token = TestContext.Current.CancellationToken;
        IOrchestrationAugmentModule nullModule = new ExampleModule(StructuredDataFormat.Json, StructuredDataFormat.Json,
            (_, _) => Task.FromResult<JsonNode?>(null));
        var nullResult = await nullModule.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("{}")]), new(), token);
        Assert.Equal("null", Assert.Single(nullResult.Payloads).GetText());

        var xml = StructuredXml.Parse("""<?xml version="1.0" encoding="utf-16"?><r/>""", token);
        IOrchestrationAugmentModule xmlModule = new ExampleModule(StructuredDataFormat.Json, StructuredDataFormat.Xml,
            (_, _) => Task.FromResult<JsonNode?>(xml));
        var result = await xmlModule.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("{}")] ), new(), token);
        var output = Assert.Single(result.Payloads);
        Assert.Equal("input.xml", output.Name);
        Assert.Equal("application/xml", output.ContentType);
        var actual = XDocument.Load(output.Content.ToStream());
        Assert.Equal("utf-8", actual.Declaration!.Encoding);
        Assert.Equal("utf-16", xml["declaration"]!["encoding"]!.GetValue<string>());
    }

    [Fact]
    public async Task XmlInputUsesDeclaredEncodingWithoutByteOrderMark()
    {
        const string xml = "<?xml version=\"1.0\" encoding=\"iso-8859-1\"?><r>caf\u00e9</r>";
        var payload = new IntegrationPayload("input.xml", BinaryData.FromBytes(System.Text.Encoding.Latin1.GetBytes(xml)), "application/xml", new Dictionary<string, string>());
        IOrchestrationAugmentModule module = new ExampleModule(StructuredDataFormat.Xml, StructuredDataFormat.Xml,
            (input, _) => Task.FromResult(input));
        var result = await module.AugmentAsync(ParsedDataMappingTests.Context, new([payload]), new(), TestContext.Current.CancellationToken);
        var document = XDocument.Load(Assert.Single(result.Payloads).Content.ToStream());
        Assert.Equal("caf\u00e9", document.Root!.Value);
        Assert.Equal("utf-8", document.Declaration!.Encoding);
    }

    [Fact]
    public async Task InvalidInputAndOutputNameTheModuleAndPayload()
    {
        var token = TestContext.Current.CancellationToken;
        IOrchestrationAugmentModule invalidInput = new ExampleModule(StructuredDataFormat.Json, StructuredDataFormat.Json,
            (input, _) => Task.FromResult(input));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => invalidInput.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("{")]), new(), token));
        Assert.Contains("structured-example", exception.Message);
        Assert.Contains("input.txt", exception.Message);
        Assert.IsType<ArgumentException>(exception.InnerException);
        IOrchestrationAugmentModule invalidOutput = new ExampleModule(StructuredDataFormat.Json, StructuredDataFormat.Xml,
            (_, _) => Task.FromResult<JsonNode?>(new JsonObject()));
        exception = await Assert.ThrowsAsync<InvalidOperationException>(() => invalidOutput.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("{}")]), new(), token));
        Assert.Contains("structured-example", exception.Message);
        Assert.Contains("input.txt", exception.Message);
        Assert.IsType<ArgumentException>(exception.InnerException);
        var malformedXml = StructuredXml.Parse("<r/>", token);
        malformedXml["children"]!.AsArray().Add(malformedXml["children"]![0]!.DeepClone());
        IOrchestrationAugmentModule invalidDocument = new ExampleModule(StructuredDataFormat.Json, StructuredDataFormat.Xml,
            (_, _) => Task.FromResult<JsonNode?>(malformedXml));
        exception = await Assert.ThrowsAsync<InvalidOperationException>(() => invalidDocument.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("{}")]), new(), token));
        Assert.Contains("structured-example", exception.Message);
        Assert.IsType<ArgumentException>(exception.InnerException);
    }

    [Fact]
    public async Task CancellationAfterTransformDoesNotReturnTheLateResult()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        IOrchestrationAugmentModule module = new ExampleModule(StructuredDataFormat.Json, StructuredDataFormat.Json,
            (_, _) => { entered.SetResult(); return completion.Task; });
        var operation = module.AugmentAsync(ParsedDataMappingTests.Context, new([Payload("{}")]), new(), cancelled.Token);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        cancelled.Cancel();
        completion.SetResult(JsonValue.Create("late"));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => module.AugmentAsync(ParsedDataMappingTests.Context, IntegrationBatch.Empty, new(), cancelled.Token));
    }

    private sealed class PerPayloadModule : StructuredAugmentModule
    {
        public override ModuleDescriptor Descriptor { get; } = new("structured-per-payload", "Per payload", ModuleKind.OrchestrationAugment, "Test module");
        protected override StructuredDataFormat GetInputFormat(IntegrationPayload payload, ModuleStepDefinition step)
            => payload.ContentType == "text/plain" ? StructuredDataFormat.Text : StructuredDataFormat.Json;
        protected override StructuredDataFormat GetOutputFormat(IntegrationPayload payload, ModuleStepDefinition step)
            => GetInputFormat(payload, step);
        protected override Task<JsonNode?> TransformAsync(FlowExecutionContext context, JsonNode? input, IntegrationPayload sourcePayload,
            ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<JsonNode?>(JsonValue.Create(input!.GetValue<string>().ToUpperInvariant()));
        }
    }

    private sealed class ExampleModule(StructuredDataFormat inputFormat, StructuredDataFormat outputFormat,
        Func<JsonNode?, CancellationToken, Task<JsonNode?>> transform) : StructuredAugmentModule
    {
        public override ModuleDescriptor Descriptor { get; } = new("structured-example", "Structured example", ModuleKind.OrchestrationAugment, "Test module");
        protected override StructuredDataFormat InputFormat => inputFormat;
        protected override StructuredDataFormat OutputFormat => outputFormat;
        protected override Task<JsonNode?> TransformAsync(FlowExecutionContext context, JsonNode? input, IntegrationPayload sourcePayload,
            ModuleStepDefinition step, CancellationToken cancellationToken) => transform(input, cancellationToken);
    }
}
