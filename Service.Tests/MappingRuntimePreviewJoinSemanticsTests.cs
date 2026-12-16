using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Workflow;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingRuntimePreviewJoinSemanticsTests
{
    private const string LeftRows = "[{\"id\":1,\"sku\":\"A\",\"label\":\"L1\"},{\"id\":1,\"sku\":\"A\",\"label\":\"L2\"},{\"id\":1,\"sku\":\"B\",\"label\":\"L3\"},{\"id\":null,\"sku\":\"A\",\"label\":\"LN\"},{\"sku\":\"A\",\"label\":\"LM\"}]";
    private const string RightRows = "[{\"id\":1,\"sku\":\"A\",\"label\":\"R1\"},{\"id\":1,\"sku\":\"A\",\"label\":\"R2\"},{\"id\":1,\"sku\":\"C\",\"label\":\"R3\"},{\"id\":null,\"sku\":\"A\",\"label\":\"RN\"},{\"sku\":\"A\",\"label\":\"RM\"}]";

    [Theory]
    [InlineData("Inner", "FanOut", 4)]
    [InlineData("Left", "FanOut", 7)]
    [InlineData("Right", "FanOut", 7)]
    [InlineData("Full", "FanOut", 10)]
    [InlineData("Inner", "Nested", 2)]
    [InlineData("Left", "Nested", 5)]
    [InlineData("Right", "Nested", 5)]
    [InlineData("Full", "Nested", 8)]
    public async Task JoinMatrix_MatchesRuntimeOutputAndMetadata(string kind, string cardinality, int count)
    {
        var settings = Settings(kind, cardinality);
        var inputs = new[] { Payload("L", "left.json", LeftRows), Payload("R", "right.json", RightRows) };
        using var services = Services();
        var preview = await MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken);
        var runtime = new MultiSourceJoinMapAugmentModule(services.GetRequiredService<IModuleInvoker>());
        var batch = new IntegrationBatch(inputs.Select(p => new IntegrationPayload(p.Name, BinaryData.FromString(p.Content), p.ContentType, p.Metadata!)).ToArray());
        var actual = await runtime.AugmentAsync(new FlowExecutionContext("test", "test", DateTimeOffset.UtcNow), batch,
            new ModuleStepDefinition { Module = MultiSourceJoinMapAugmentModule.ModuleId, Settings = settings }, TestContext.Current.CancellationToken);

        Assert.Equal("Synthetic", preview.ExecutionMode);
        Assert.Equal(count, preview.Outputs.Count);
        Assert.Equal(5, preview.Diagnostics.LeftRowCount);
        Assert.Equal(5, preview.Diagnostics.RightRowCount);
        Assert.Equal(4, preview.Diagnostics.MatchedPairCount);
        Assert.Equal(3, preview.Diagnostics.UnmatchedLeftCount);
        Assert.Equal(3, preview.Diagnostics.UnmatchedRightCount);
        Assert.Equal(count, preview.Diagnostics.OutputCount);
        Assert.Equal(actual.Payloads.Select(p => p.Name), preview.Outputs.Select(p => p.Name));
        Assert.Equal(actual.Payloads.Select(p => p.GetText()), preview.Outputs.Select(p => p.Content));
        Assert.Equal(actual.Payloads.Select(p => p.ContentType), preview.Outputs.Select(p => p.ContentType));
        for (var index = 0; index < count; index++)
        {
            Assert.Equal(actual.Payloads[index].Metadata.OrderBy(p => p.Key), preview.Outputs[index].Metadata.OrderBy(p => p.Key));
            Assert.Equal(MultiSourceJoinMapAugmentModule.ModuleId, preview.Outputs[index].Metadata["sourceId"]);
        }
        if (count > 0)
        {
            Assert.Contains("L1", preview.Outputs[0].Content);
            Assert.Contains("R1", preview.Outputs[0].Content);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("*")]
    public async Task WorkingDocument_UsesAllNonRightPayloadsInOrder(string selector)
    {
        var settings = Settings("Inner", "FanOut");
        settings["leftSourceId"] = selector;
        var inputs = new[] { Payload("previous-join", "one.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"first\"}"),
            Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"right\"}"),
            Payload("other", "two.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"second\"}") };
        using var services = Services();
        var preview = await MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "one.json", "two.json" }, preview.Outputs.Select(p => p.Name));
        Assert.Contains("first", preview.Outputs[0].Content);
        Assert.Contains("second", preview.Outputs[1].Content);
        Assert.Equal(2, preview.Diagnostics.MatchedPairCount);
        Assert.Equal("*", preview.Outputs[0].Metadata["joinLeftSourceId"]);
    }

    [Fact]
    public async Task WorkingDocument_CanUseActualPreviousJoinOutput()
    {
        using var services = Services();
        var firstSettings = Settings("Inner", "FanOut");
        firstSettings["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"id\",\"targetField\":\"id\"},{\"sourceKind\":\"Left\",\"sourcePath\":\"sku\",\"targetField\":\"sku\"},{\"sourceKind\":\"Left\",\"sourcePath\":\"label\",\"targetField\":\"label\"}]";
        var first = await MappingRuntimePreview.EvaluateAsync(Request(firstSettings,
            [Payload("L", "left.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"original\"}"), Payload("R", "right.json", "{\"id\":1,\"sku\":\"A\"}")]), services, TestContext.Current.CancellationToken);
        var prior = Assert.Single(first.Outputs);
        var secondSettings = Settings("Inner", "FanOut");
        secondSettings["leftSourceId"] = "*";
        secondSettings["rightSourceId"] = "next";
        var second = await MappingRuntimePreview.EvaluateAsync(Request(secondSettings,
            [new MappingRuntimePreviewPayload(prior.Name, prior.Content, prior.ContentType, new Dictionary<string, string>(prior.Metadata)),
             Payload("next", "next.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"next\"}")]), services, TestContext.Current.CancellationToken);
        var output = Assert.Single(second.Outputs);
        Assert.Contains("original", output.Content);
        Assert.Contains("next", output.Content);
        Assert.Equal("*", output.Metadata["joinLeftSourceId"]);
        Assert.Equal("next", output.Metadata["joinRightSourceId"]);
    }

    [Theory]
    [InlineData("[]", "[{\"id\":1}]")]
    [InlineData("[{\"id\":1}]", "[]")]
    [InlineData("[]", "[]")]
    public async Task EmptyRowSets_HaveRuntimeCountsAndNoInnerOutput(string left, string right)
    {
        using var services = Services();
        var preview = await MappingRuntimePreview.EvaluateAsync(Request(Settings("Inner", "FanOut"),
            [Payload("L", "left.json", left), Payload("R", "right.json", right)]), services, TestContext.Current.CancellationToken);
        Assert.Empty(preview.Outputs);
        Assert.Equal(0, preview.Diagnostics.MatchedPairCount);
        Assert.Equal(left == "[]" ? 0 : 1, preview.Diagnostics.UnmatchedLeftCount);
        Assert.Equal(right == "[]" ? 0 : 1, preview.Diagnostics.UnmatchedRightCount);
    }

    [Fact]
    public async Task TransformInputs_AreOrderedAndPassedWithSettings()
    {
        var invoker = new CaptureTransform();
        using var services = Services(invoker);
        var settings = Settings("Inner", "FanOut");
        settings["mappingJson"] = "[{\"sourceKind\":\"Transform\",\"targetField\":\"result\",\"transformModule\":\"trusted\",\"transformInputs\":[{\"sourceKind\":\"Right\",\"sourcePath\":\"label\"},{\"sourceKind\":\"Literal\",\"literalValue\":\"42\"},{\"sourceKind\":\"Left\",\"sourcePath\":\"label\"}],\"transformSettings\":{\"mode\":\"ordered\"}}]";
        var inputs = new[] { Payload("L", "l.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"left\"}"), Payload("R", "r.json", "{\"id\":1,\"sku\":\"A\",\"label\":\"right\"}") };
        var preview = await MappingRuntimePreview.EvaluateAsync(Request(settings, inputs) with { AllowTrustedPlugins = true }, services, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "\"right\"", "42", "\"left\"" }, invoker.Inputs);
        Assert.Equal("ordered", invoker.Mode);
        Assert.Contains("\"result\":\"done\"", Assert.Single(preview.Outputs).Content);
        Assert.Contains("without sandbox isolation", preview.ExecutionWarning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidSettingsAndOutputLimit_FailWithoutResults()
    {
        using var services = Services();
        var inputs = new[] { Payload("L", "l.json", "[1,2,3,4,5,6,7,8,9]"), Payload("R", "r.json", "[1,2,3,4,5,6,7,8]") };
        var settings = Settings("Inner", "FanOut");
        settings.Remove("rightSourceId");
        await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken));
        settings["rightSourceId"] = "R";
        settings["resultCardinality"] = "Nested";
        settings.Remove("nestedTargetPath");
        await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken));
        settings["resultCardinality"] = "FanOut";
        settings["joinKeysJson"] = "[]";
        settings["mappingJson"] = "[]";
        var error = await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken));
        Assert.Contains("no partial result", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownSourceAndInvalidInputPaths_FollowRuntimeFailureSemantics()
    {
        using var services = Services();
        var settings = Settings("Inner", "FanOut");
        var inputs = new[] { Payload("L", "left.json", "{\"id\":1}"), Payload("R", "right.json", "{\"id\":1}") };
        settings["rightSourceId"] = "not-present";
        var preview = await MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken);
        Assert.Empty(preview.Outputs);
        Assert.Equal(0, preview.Diagnostics.RightRowCount);
        Assert.Equal(1, preview.Diagnostics.UnmatchedLeftCount);

        settings["rightSourceId"] = "R";
        settings["joinKeysJson"] = "[]";
        var scalarInputs = new[] { Payload("L", "left.json", "[1]"), Payload("R", "right.json", "[1]") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => MappingRuntimePreview.EvaluateAsync(Request(settings, scalarInputs), services, TestContext.Current.CancellationToken));
        settings["mappingJson"] = "not-json";
        await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(Request(settings, inputs), services, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CancellationDuringTransform_PropagatesWithoutReturningPartialOutput()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var invoker = new CancellingTransform(cancellation);
        using var services = Services(invoker);
        var settings = Settings("Inner", "FanOut");
        settings["joinKeysJson"] = "[]";
        settings["mappingJson"] = "[{\"sourceKind\":\"Transform\",\"targetField\":\"value\",\"transformModule\":\"trusted\"}]";
        var inputs = new[] { Payload("L", "left.json", "[{},{}]"), Payload("R", "right.json", "[{}]") };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MappingRuntimePreview.EvaluateAsync(
            Request(settings, inputs) with { AllowTrustedPlugins = true }, services, cancellation.Token));
        Assert.Equal(2, invoker.Calls);
    }

    [Fact]
    public async Task CancelledAndUnsupportedScenarios_DoNotInvokeModules()
    {
        var invoker = new CaptureTransform();
        using var services = Services(invoker);
        var request = Request(Settings("Inner", "FanOut"), [Payload("L", "l.json", "{}")]);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MappingRuntimePreview.EvaluateAsync(request, services, cancellation.Token));
        await Assert.ThrowsAsync<ArgumentException>(() => MappingRuntimePreview.EvaluateAsync(request with { Backend = "native-named-message-transform" }, services, TestContext.Current.CancellationToken));
        Assert.Null(invoker.Inputs);
    }

    private static Dictionary<string, string> Settings(string kind, string cardinality) => new()
    {
        ["leftSourceId"] = "L", ["rightSourceId"] = "R", ["joinKind"] = kind,
        ["resultCardinality"] = cardinality, ["nestedTargetPath"] = "items",
        ["joinKeysJson"] = "[{\"leftPath\":\"id\",\"rightPath\":\"id\"},{\"leftPath\":\"sku\",\"rightPath\":\"sku\"}]",
        ["mappingJson"] = "[{\"sourceKind\":\"Left\",\"sourcePath\":\"label\",\"targetField\":\"left\"},{\"sourceKind\":\"Right\",\"sourcePath\":\"label\",\"targetField\":\"right\"}]"
    };

    private static MappingRuntimePreviewPayload Payload(string source, string name, string content)
        => new(name, content, "application/json", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["sourceId"] = source, ["origin"] = name });

    private static MappingRuntimePreviewRequest Request(Dictionary<string, string> settings, IReadOnlyList<MappingRuntimePreviewPayload> inputs)
        => new(1, MultiSourceJoinMapAugmentModule.ModuleId, "Synthetic", settings, inputs);

    private static ServiceProvider Services(IModuleInvoker? invoker = null)
        => new ServiceCollection().AddSingleton(invoker ?? new CaptureTransform()).BuildServiceProvider();

    private sealed class CancellingTransform(CancellationTokenSource cancellation) : IModuleInvoker
    {
        public int Calls { get; private set; }
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            if (++Calls == 2) cancellation.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<JsonNode?>(JsonValue.Create("first"));
        }
    }

    private sealed class CaptureTransform : IModuleInvoker
    {
        public string?[]? Inputs { get; private set; }
        public string? Mode { get; private set; }
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Inputs = inputs.Select(input => input?.ToJsonString()).ToArray();
            Mode = settings.GetValueOrDefault("mode");
            return Task.FromResult<JsonNode?>(JsonValue.Create("done"));
        }
    }
}
