using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Workflow;
using Service.ConfigValues;

namespace Service.Mapping;

public sealed record MappingRuntimePreviewPayload(
    string Name, string Content, string ContentType = "application/json", Dictionary<string, string>? Metadata = null);

public sealed record MappingRuntimePreviewRequest(
    int Version, string Backend, string ExecutionMode, Dictionary<string, string> Settings,
    IReadOnlyList<MappingRuntimePreviewPayload> Inputs, IReadOnlyList<string>? ExpectedOutputs = null,
    bool AllowTrustedPlugins = false);

public sealed record MappingRuntimePreviewOutput(string Name, string Content, string ContentType, IReadOnlyDictionary<string, string> Metadata);
public sealed record MappingRuntimePreviewCall(string Module, int InputCount, IReadOnlyList<string> SelectionValues);
public sealed record MappingRuntimePreviewDiagnostics(
    int InputCount, int OutputCount, int? LeftRowCount = null, int? RightRowCount = null,
    int? MatchedPairCount = null, int? UnmatchedLeftCount = null, int? UnmatchedRightCount = null,
    string? JoinKind = null, string? Cardinality = null, string? DispatchBatchMode = null,
    IReadOnlyList<MappingRuntimePreviewCall>? Calls = null);
public sealed record MappingRuntimePreviewResponse(
    int Version, string Backend, string ExecutionMode, IReadOnlyList<MappingRuntimePreviewOutput> Outputs,
    MappingRuntimePreviewDiagnostics Diagnostics, bool? MatchesExpected, string? ExecutionWarning = null);

public static class MappingRuntimePreview
{
    public const int CurrentVersion = 1;
    private const int MaxInputs = 64;
    private const int MaxPayloadCharacters = 1_000_000;
    private const int MaxAggregateCharacters = 4_000_000;
    private static readonly HashSet<string> DispatchableRenderers = new(StringComparer.Ordinal)
        { "xml-mapping-render", "xslt-render" };

    public static async Task<MappingRuntimePreviewResponse> EvaluateAsync(
        MappingRuntimePreviewRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        Validate(request);
        var payloads = request.Inputs.Select(input => new IntegrationPayload(
            Path.GetFileName(string.IsNullOrWhiteSpace(input.Name) ? "sample.json" : input.Name),
            BinaryData.FromString(input.Content), input.ContentType,
            new Dictionary<string, string>(input.Metadata ?? [], StringComparer.OrdinalIgnoreCase))).ToArray();
        var batch = new IntegrationBatch(payloads);
        var context = new FlowExecutionContext("mapping-preview", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        var hasTrustedTransformMapping = request.Backend == MultiSourceJoinMapAugmentModule.ModuleId
            && ContainsTransformMapping(request.Settings.GetValueOrDefault("mappingJson", ""));

        IntegrationBatch output;
        MappingRuntimePreviewDiagnostics diagnostics;
        if (request.Backend == MultiSourceJoinMapAugmentModule.ModuleId)
        {
            if (hasTrustedTransformMapping && !request.AllowTrustedPlugins)
                throw new ArgumentException("Join mappings with transform plugins require explicit AllowTrustedPlugins=true. Transform code is trusted and is not sandboxed by preview.");
            var join = new MultiSourceJoinMapAugmentModule(services.GetRequiredService<IModuleInvoker>());
            var result = await join.AugmentWithDiagnosticsAsync(context, batch,
                new ModuleStepDefinition { Module = request.Backend, Settings = request.Settings }, cancellationToken).ConfigureAwait(false);
            output = result.Batch;
            diagnostics = new(payloads.Length, output.Payloads.Count, result.Diagnostics.LeftRowCount, result.Diagnostics.RightRowCount,
                result.Diagnostics.MatchedPairCount, result.Diagnostics.UnmatchedLeftCount, result.Diagnostics.UnmatchedRightCount,
                result.Diagnostics.JoinKind, result.Diagnostics.Cardinality);
        }
        else if (request.Backend == RenderDispatchDefinition.ModuleId)
        {
            var definitions = RenderDispatchDefinition.Read(request.Settings.GetValueOrDefault("casesJson", ""));
            if (definitions.Any(choice => !DispatchableRenderers.Contains(choice.Module)))
                throw new ArgumentException("Synthetic dispatch preview allows only xml-mapping-render and xslt-render choices; plugin and other renderer code is not invoked.");
            if (definitions.SelectMany(choice => choice.Settings.Values).Any(value => ConfigValueResolver.TokenPattern().IsMatch(value)))
                throw new ArgumentException("Synthetic dispatch preview never resolves config/secret references; use inline settings.");
            if (definitions.Where(choice => choice.Module == "xslt-render").SelectMany(choice => choice.Settings)
                .Any(pair => string.Equals(pair.Key, "xsltPath", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value)))
                throw new ArgumentException("Synthetic dispatch preview does not read XSLT files; use an inline stylesheet.");
            var invoker = services.GetRequiredService<IRenderModuleInvoker>();
            var tracing = new TracingRenderInvoker(invoker, request.Settings.GetValueOrDefault("metadataKey", ""));
            var dispatch = new RenderDispatchModule(tracing);
            output = await dispatch.RenderAsync(context, batch,
                new ModuleStepDefinition { Module = request.Backend, Settings = request.Settings }, cancellationToken).ConfigureAwait(false);
            diagnostics = new(payloads.Length, output.Payloads.Count, DispatchBatchMode: request.Settings.GetValueOrDefault("batchMode", "PerPayload"), Calls: tracing.Calls);
        }
        else if (request.Backend == RenderPipelineDefinition.ModuleId)
        {
            var stages = RenderPipelineDefinition.Read(request.Settings.GetValueOrDefault("stagesJson", ""));
            if (stages.Count != 2 || stages[0].Module != "xml-parts-render" || stages[1].Module != "xml-mapping-render")
                throw new ArgumentException("Synthetic multi-input XML map preview requires exactly the ordered xml-parts-render then xml-mapping-render stages; other pipeline stages are not invoked.");
            if (stages.SelectMany(stage => stage.Settings.Values).Any(value => ConfigValueResolver.TokenPattern().IsMatch(value)))
                throw new ArgumentException("Synthetic multi-input XML map preview never resolves config/secret references; use inline settings.");
            var invoker = services.GetRequiredService<IRenderModuleInvoker>();
            var tracing = new TracingRenderInvoker(invoker, "");
            var pipeline = new RenderPipelineModule(tracing);
            output = await pipeline.RenderAsync(context, batch,
                new ModuleStepDefinition { Module = request.Backend, Settings = request.Settings }, cancellationToken).ConfigureAwait(false);
            diagnostics = new(payloads.Length, output.Payloads.Count, Calls: tracing.Calls);
        }
        else
        {
            throw new ArgumentException("Synthetic runtime preview supports only the multi-source join, renderer dispatch, and ordered XML parts-to-map pipeline backends.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (output.Payloads.Count > MaxInputs || output.Payloads.Any(payload => payload.Content.ToMemory().Length > MaxPayloadCharacters)
            || output.Payloads.Sum(payload => (long)payload.Content.ToMemory().Length) > MaxAggregateCharacters)
            throw new ArgumentException("Synthetic preview output exceeds the bounded payload count or size; no partial result was returned.");

        var outputs = output.Payloads.Select(payload => new MappingRuntimePreviewOutput(
            payload.Name, payload.GetText(), payload.ContentType, new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase))).ToArray();
        bool? matches = request.ExpectedOutputs is null ? null : request.ExpectedOutputs.SequenceEqual(outputs.Select(item => item.Content), StringComparer.Ordinal);
        var warning = hasTrustedTransformMapping
            ? "A trusted transform plugin executed without sandbox isolation; this synthetic preview is not an execution approval."
            : null;
        return new(CurrentVersion, request.Backend, request.ExecutionMode, outputs, diagnostics with { OutputCount = outputs.Length }, matches, warning);
    }

    private static void Validate(MappingRuntimePreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Version != CurrentVersion) throw new ArgumentException($"Unsupported mapping preview scenario version {request.Version}; expected {CurrentVersion}.");
        if (!string.Equals(request.ExecutionMode, "Synthetic", StringComparison.Ordinal)) throw new ArgumentException("Mapping runtime preview executionMode must be Synthetic.");
        if (request.Settings is null || request.Settings.Count > 128 || request.Settings.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
            || request.Settings.Sum(pair => (long)pair.Key.Length + pair.Value.Length) > MaxAggregateCharacters)
            throw new ArgumentException("Preview settings must contain at most 128 entries and 4,000,000 characters in total.");
        if (request.Inputs is null || request.Inputs.Count is < 1 or > MaxInputs) throw new ArgumentException($"Supply 1 to {MaxInputs} synthetic input payloads.");
        long total = 0;
        foreach (var input in request.Inputs)
        {
            if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 256 || input.Content is null || input.ContentType is null
                || input.Content.Length > MaxPayloadCharacters || input.Metadata is { Count: > 128 }
                || input.Metadata?.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null || pair.Key.Length > 256 || pair.Value.Length > 4096) == true)
                throw new ArgumentException("Each synthetic payload requires a bounded name, content, content type and metadata.");
            total += input.Content.Length;
            if (total > MaxAggregateCharacters) throw new ArgumentException("Synthetic input payloads exceed 4,000,000 aggregate characters.");
        }
        if (request.ExpectedOutputs is { Count: > MaxInputs } || request.ExpectedOutputs?.Any(value => value is null || value.Length > MaxPayloadCharacters) == true
            || request.ExpectedOutputs?.Sum(value => (long)value.Length) > MaxAggregateCharacters)
            throw new ArgumentException("Expected output fixtures exceed the bounded payload count or size.");
    }

    private static bool ContainsTransformMapping(string mappingJson)
    {
        if (string.IsNullOrWhiteSpace(mappingJson)) return false;
        try
        {
            return MultiSourceJoinMapAugmentModule.ContainsTransformMappings(mappingJson);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("Join mappingJson must be valid JSON.", exception);
        }
    }

    private sealed class TracingRenderInvoker(IRenderModuleInvoker inner, string? metadataKey) : IRenderModuleInvoker
    {
        public List<MappingRuntimePreviewCall> Calls { get; } = [];

        public async Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            IReadOnlyList<string> values = string.IsNullOrEmpty(metadataKey)
                ? []
                : batch.Payloads.Select(payload => payload.Metadata.GetValueOrDefault(metadataKey, "")).Distinct(StringComparer.Ordinal).ToArray();
            Calls.Add(new(moduleId, batch.Payloads.Count, values));
            return await inner.RenderAsync(moduleId, context, batch, settings, cancellationToken).ConfigureAwait(false);
        }
    }
}
