using System.Diagnostics;
using System.Text;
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
    bool AllowTrustedPlugins = false, IReadOnlyList<string>? ExpectedOutputContentTypes = null);

public sealed record MappingRuntimePreviewOutput(string Name, string Content, string ContentType, IReadOnlyDictionary<string, string> Metadata);
public sealed record MappingRuntimePreviewCall(string Module, int InputCount, IReadOnlyList<string> SelectionValues);
public sealed record MappingRuntimePreviewDiagnostics(
    int InputCount, int OutputCount, int? LeftRowCount = null, int? RightRowCount = null,
    int? MatchedPairCount = null, int? UnmatchedLeftCount = null, int? UnmatchedRightCount = null,
    string? JoinKind = null, string? Cardinality = null, string? DispatchBatchMode = null,
    IReadOnlyList<MappingRuntimePreviewCall>? Calls = null);
public sealed record MappingRuntimePreviewOutputComparison(
    int OutputIndex, string ActualContentType, string ExpectedContentType, string ActualFormat, string ExpectedFormat,
    bool ActualFormatValid, bool ExpectedFormatValid, bool FormatsMatch, bool Matches, string? Diagnostic);
public sealed record MappingRuntimePreviewComparisonDiagnostics(
    int ActualOutputCount, int ExpectedOutputCount, bool OutputCountMatches,
    IReadOnlyList<MappingRuntimePreviewOutputComparison> Outputs);
public sealed record MappingRuntimePreviewResponse(
    int Version, string Backend, string ExecutionMode, IReadOnlyList<MappingRuntimePreviewOutput> Outputs,
    MappingRuntimePreviewDiagnostics Diagnostics, bool? MatchesExpected, string? ExecutionWarning = null,
    MappingRuntimePreviewComparisonDiagnostics? ComparisonDiagnostics = null);
public sealed record MappingRuntimePreviewModuleCapability(string Module, string Capability, string Reason);
public sealed record MappingRuntimePreviewBackendCapability(
    string Backend, string Capability, string Reason, IReadOnlyList<MappingRuntimePreviewModuleCapability> Modules);
public sealed record MappingRuntimePreviewCapabilityResponse(
    int Version, IReadOnlyList<MappingRuntimePreviewBackendCapability> Backends, string LimitsAndWarnings);

public static class MappingRuntimePreview
{
    public const int CurrentVersion = 1;
    public const int MaxRequestBodyBytes = 16_000_000;
    private const int MaxInputs = 64;
    private const int MaxPayloadCharacters = 1_000_000;
    private const int MaxAggregateCharacters = 4_000_000;
    private static readonly HashSet<string> DispatchableRenderers = new(StringComparer.Ordinal)
        { "xml-mapping-render", "xslt-render" };

    public static MappingRuntimePreviewCapabilityResponse DescribeCapabilities() => new(CurrentVersion,
    [
        new(MultiSourceJoinMapAugmentModule.ModuleId, "PreviewableBuiltIn",
            "The built-in join backend runs on synthetic sourceId-tagged JSON. Configured transform mappings require explicit trusted-plugin acknowledgement.",
        [
            new(MultiSourceJoinMapAugmentModule.ModuleId, "PreviewableBuiltIn", "Uses the production join implementation."),
            new("configured-transform", "PreviewableTrustedPlugin", "Runs trusted configured transform modules only after explicit acknowledgement; code is not sandboxed.")
        ]),
        new(RenderDispatchDefinition.ModuleId, "PreviewableBuiltIn",
            "Only inline visual XML maps and inline XSLT 1.0 are invoked. Other renderers, file paths and config/secret references are rejected.",
        [
            new("xml-mapping-render", "PreviewableBuiltIn", "Invoked through the production renderer."),
            new("xslt-render", "PreviewableBuiltIn", "Invoked through the production renderer with inline stylesheet text only."),
            new("other-renderers", "SourceOnlyNotPreviewable", "Plugin and other renderer modules are not invoked by synthetic dispatch preview.")
        ]),
        new(RenderPipelineDefinition.ModuleId, "PreviewableBuiltIn",
            "Supports 1-32 ordered inline XML map or XSLT stages, optionally preceded by xml-parts-render; xml-parts-render may also run alone. Other stages and nested pipelines are rejected before invocation.",
        [
            new("xml-parts-render", "PreviewableBuiltIn", "Allowed only as the first stage, including a one-stage pipeline."),
            new("xml-mapping-render", "PreviewableBuiltIn", "Uses the production renderer with an inline map."),
            new("xslt-render", "PreviewableBuiltIn", "Uses the production renderer with an inline stylesheet.")
        ])
    ], "The encoded HTTP request body is limited to 16,000,000 bytes, independently of decoded content limits. Requests accept 1-64 inputs, at most 1,000,000 bytes or characters per input or expected fixture and 4,000,000 aggregate bytes or characters; input metadata is limited to 65,536 aggregate bytes or characters. Join preview limits each source to 10,000 rows and 100,000 row comparisons. A scenario permits at most 128 backend calls and 16,384 diagnostic-trace characters, with a 15-second cooperative deadline and 16,000,000 aggregate bytes/characters processed across stages and transforms. Outputs are limited to 64 payloads, 1,000,000 bytes or characters per payload, 4,000,000 aggregate bytes or characters and 65,536 aggregate metadata bytes or characters; dispatch totals are checked after each renderer call, pipeline outputs at each stage, and join records as they are materialized. Backends can allocate before returning. Cancellation is cooperative; no hard timeout or process isolation is provided.");

    public static async Task<MappingRuntimePreviewResponse> EvaluateAsync(
        MappingRuntimePreviewRequest request, IServiceProvider services, CancellationToken cancellationToken)
    {
        Validate(request);
        request = request with
        {
            Settings = new Dictionary<string, string>(request.Settings, request.Settings.Comparer),
            ExpectedOutputs = request.ExpectedOutputs?.ToArray(),
            ExpectedOutputContentTypes = request.ExpectedOutputContentTypes?.ToArray()
        };
        using var budget = new ScenarioBudget(cancellationToken);
        var scenarioToken = budget.Token;
        var payloads = request.Inputs.Select(input => new IntegrationPayload(
            Path.GetFileName(string.IsNullOrWhiteSpace(input.Name) ? "sample.json" : input.Name),
            BinaryData.FromString(input.Content), input.ContentType,
            new Dictionary<string, string>(input.Metadata ?? [], StringComparer.OrdinalIgnoreCase))).ToArray();
        var batch = new IntegrationBatch(payloads);
        budget.CheckBatch(batch, "input");
        var context = new FlowExecutionContext("mapping-preview", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        var hasTrustedTransformMapping = request.Backend == MultiSourceJoinMapAugmentModule.ModuleId
            && ContainsTransformMapping(request.Settings.GetValueOrDefault("mappingJson", ""));

        IntegrationBatch output;
        MappingRuntimePreviewDiagnostics diagnostics;
        IReadOnlyList<string>? outputFormats = null;
        if (request.Backend == MultiSourceJoinMapAugmentModule.ModuleId)
        {
            if (hasTrustedTransformMapping && !request.AllowTrustedPlugins)
                throw new ArgumentException("Join mappings with transform plugins require explicit AllowTrustedPlugins=true. Transform code is trusted and is not sandboxed by preview.");
            var join = new MultiSourceJoinMapAugmentModule(new BudgetedModuleInvoker(services.GetRequiredService<IModuleInvoker>(), budget));
            (IntegrationBatch Batch, JoinExecutionDiagnostics Diagnostics) result;
            try
            {
                result = await join.AugmentWithDiagnosticsAsync(context, batch,
                    new ModuleStepDefinition { Module = request.Backend, Settings = request.Settings }, scenarioToken,
                    new JoinExecutionLimits(MaximumRowsPerSide: 10_000, MaximumRowComparisons: 100_000,
                        MaximumOutputCount: MaxInputs, MaximumPayloadCharacters: MaxPayloadCharacters,
                        MaximumAggregateCharacters: MaxAggregateCharacters)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.DeadlineExceeded)
            {
                throw budget.CreateDeadlineException();
            }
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
            var tracing = new TracingRenderInvoker(invoker, request.Settings.GetValueOrDefault("metadataKey", ""), replaceFormatsOnEachCall: false, captureFormats: request.ExpectedOutputs is not null, budget);
            var dispatch = new RenderDispatchModule(tracing);
            try
            {
                output = await dispatch.RenderAsync(context, batch,
                    new ModuleStepDefinition { Module = request.Backend, Settings = request.Settings }, scenarioToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.DeadlineExceeded)
            {
                throw budget.CreateDeadlineException();
            }
            outputFormats = tracing.OutputFormats;
            diagnostics = new(payloads.Length, output.Payloads.Count, DispatchBatchMode: request.Settings.GetValueOrDefault("batchMode", "PerPayload"));
        }
        else if (request.Backend == RenderPipelineDefinition.ModuleId)
        {
            var stages = RenderPipelineDefinition.Read(request.Settings.GetValueOrDefault("stagesJson", ""));
            ValidatePipelineStages(stages);
            var invoker = services.GetRequiredService<IRenderModuleInvoker>();
            var tracing = new TracingRenderInvoker(invoker, "", replaceFormatsOnEachCall: true, captureFormats: request.ExpectedOutputs is not null, budget);
            var pipeline = new RenderPipelineModule(tracing);
            try
            {
                output = await pipeline.RenderAsync(context, batch,
                    new ModuleStepDefinition { Module = request.Backend, Settings = request.Settings }, scenarioToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.DeadlineExceeded)
            {
                throw budget.CreateDeadlineException();
            }
            outputFormats = tracing.OutputFormats;
            diagnostics = new(payloads.Length, output.Payloads.Count);
        }
        else
        {
            throw new ArgumentException("Synthetic runtime preview supports only the multi-source join, renderer dispatch, and ordered renderer pipeline backends.");
        }

        budget.CheckBatch(output, "output");

        var outputs = output.Payloads.Select(payload => new MappingRuntimePreviewOutput(
            payload.Name, payload.GetText(), payload.ContentType, new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase))).ToArray();
        bool? matches = null;
        MappingRuntimePreviewComparisonDiagnostics? comparison = null;
        if (request.ExpectedOutputs is { } expectedOutputs)
        {
            (matches, comparison) = CompareExpectedOutputs(outputs, expectedOutputs, request.ExpectedOutputContentTypes, outputFormats, scenarioToken);
        }
        budget.ThrowIfStopped();
        var warning = hasTrustedTransformMapping
            ? "A trusted transform plugin executed without sandbox isolation; this synthetic preview is not an execution approval."
            : null;
        return new(CurrentVersion, request.Backend, request.ExecutionMode, outputs,
            diagnostics with { OutputCount = outputs.Length, Calls = budget.Calls.Count == 0 ? diagnostics.Calls : budget.Calls.ToArray() },
            matches, warning, comparison);
    }

    private static void ValidatePipelineStages(IReadOnlyList<RenderPipelineStage> stages)
    {
        for (var index = 0; index < stages.Count; index++)
        {
            var stage = stages[index];
            var settings = new Dictionary<string, string>(stage.Settings, StringComparer.OrdinalIgnoreCase);
            if (stage.Module != "xml-mapping-render" && stage.Module != "xslt-render"
                && !(index == 0 && stage.Module == "xml-parts-render"))
                throw new ArgumentException("Synthetic pipeline preview allows only inline xml-mapping-render and xslt-render stages, optionally preceded by xml-parts-render; other stages are not invoked.");
            if (settings.Values.Any(value => ConfigValueResolver.TokenPattern().IsMatch(value)))
                throw new ArgumentException("Synthetic pipeline preview never resolves config/secret references; use inline settings.");
            if (stage.Module == "xslt-render")
            {
                if (!string.IsNullOrWhiteSpace(settings.GetValueOrDefault("xsltPath")))
                    throw new ArgumentException("Synthetic pipeline preview does not read XSLT files; use an inline stylesheet.");
                if (string.IsNullOrWhiteSpace(settings.GetValueOrDefault("xsltText")))
                    throw new ArgumentException("Synthetic pipeline preview requires an inline XSLT stylesheet.");
            }
            if (stage.Module == "xml-mapping-render" && string.IsNullOrWhiteSpace(settings.GetValueOrDefault("mappingJson")))
                throw new ArgumentException("Synthetic pipeline preview requires an inline XML mapping.");
            ValidateInlineJsonReferences(settings);
        }
    }

    internal static void ValidateInlineJsonReferences(IReadOnlyDictionary<string, string> settings)
    {
        foreach (var key in new[] { "mappingJson", "parametersJson" })
        {
            if (!settings.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value)) continue;
            try
            {
                using var document = JsonDocument.Parse(value);
                if (ContainsReference(document.RootElement))
                    throw new ArgumentException("Synthetic pipeline preview never resolves config/secret references; use inline settings.");
            }
            catch (JsonException exception)
            {
                throw new ArgumentException($"Synthetic pipeline preview requires valid inline {key} JSON.", exception);
            }
        }
    }

    private static bool ContainsReference(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => ConfigValueResolver.TokenPattern().IsMatch(element.GetString()!),
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsReference),
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsReference(property.Value)),
        _ => false
    };

    private static void Validate(MappingRuntimePreviewRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Version != CurrentVersion) throw new ArgumentException($"Unsupported mapping preview scenario version {request.Version}; expected {CurrentVersion}.");
        if (!string.Equals(request.ExecutionMode, "Synthetic", StringComparison.Ordinal)) throw new ArgumentException("Mapping runtime preview executionMode must be Synthetic.");
        if (request.Settings is null || request.Settings.Count > 128 || request.Settings.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
            || request.Settings.Sum(pair => (long)pair.Key.Length + pair.Value.Length) > MaxAggregateCharacters
            || request.Settings.Sum(pair => (long)Encoding.UTF8.GetByteCount(pair.Key) + Encoding.UTF8.GetByteCount(pair.Value)) > MaxAggregateCharacters)
            throw new ArgumentException("Preview settings must contain at most 128 entries and 4,000,000 bytes or characters in total.");
        if (request.Inputs is null || request.Inputs.Count is < 1 or > MaxInputs) throw new ArgumentException($"Supply 1 to {MaxInputs} synthetic input payloads.");
        long total = 0;
        long totalBytes = 0;
        long metadataCharacters = 0;
        long metadataBytes = 0;
        foreach (var input in request.Inputs)
        {
            if (input is null || string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 256 || input.Content is null
                || input.ContentType is null || input.ContentType.Length > 256
                || input.Content.Length > MaxPayloadCharacters || input.Metadata is { Count: > 128 }
                || input.Metadata?.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null || pair.Key.Length > 256 || pair.Value.Length > 4096) == true)
                throw new ArgumentException("Each synthetic payload requires a bounded name, content, content type and metadata.");
            var inputBytes = Encoding.UTF8.GetByteCount(input.Content);
            if (inputBytes > MaxPayloadCharacters)
                throw new ArgumentException("Each synthetic payload requires a bounded name, content, content type and metadata.");
            total += input.Content.Length;
            totalBytes += inputBytes;
            if (total > MaxAggregateCharacters || totalBytes > MaxAggregateCharacters)
                throw new ArgumentException("Synthetic input payloads exceed 4,000,000 aggregate bytes or characters.");
            if (input.Metadata is not null)
            {
                metadataCharacters += input.Metadata.Sum(pair => (long)pair.Key.Length + pair.Value.Length);
                metadataBytes += input.Metadata.Sum(pair => (long)Encoding.UTF8.GetByteCount(pair.Key) + Encoding.UTF8.GetByteCount(pair.Value));
                if (metadataCharacters > 65_536 || metadataBytes > 65_536)
                    throw new ArgumentException("Synthetic input metadata exceeds 65,536 aggregate bytes or characters.");
            }
        }
        if (request.ExpectedOutputs is { Count: > MaxInputs })
            throw new ArgumentException("Expected output fixtures exceed the bounded payload count or size.");
        long expectedBytes = 0, expectedCharacters = 0;
        if (request.ExpectedOutputs is { } expected)
        {
            foreach (var value in expected)
            {
                if (value is null || value.Length > MaxPayloadCharacters)
                    throw new ArgumentException("Expected output fixtures exceed the bounded payload count or size.");
                var valueBytes = Encoding.UTF8.GetByteCount(value);
                if (valueBytes > MaxPayloadCharacters)
                    throw new ArgumentException("Expected output fixtures exceed the bounded payload count or size.");
                expectedCharacters += value.Length;
                expectedBytes += valueBytes;
                if (expectedCharacters > MaxAggregateCharacters || expectedBytes > MaxAggregateCharacters)
                    throw new ArgumentException("Expected output fixtures exceed 4,000,000 aggregate bytes or characters.");
            }
        }
        if (request.ExpectedOutputContentTypes is { } contentTypes
            && (request.ExpectedOutputs is null || contentTypes.Count != request.ExpectedOutputs.Count
                || contentTypes.Any(value => value is null || value.Length > 256)))
            throw new ArgumentException("Expected output content types must contain one bounded value for each expected output.");
    }

    private static (bool Matches, MappingRuntimePreviewComparisonDiagnostics Diagnostics) CompareExpectedOutputs(
        IReadOnlyList<MappingRuntimePreviewOutput> actual, IReadOnlyList<string> expected,
        IReadOnlyList<string>? expectedContentTypes, IReadOnlyList<string>? outputFormats, CancellationToken cancellationToken)
    {
        var countMatches = actual.Count == expected.Count;
        var comparisons = new List<MappingRuntimePreviewOutputComparison>(Math.Min(actual.Count, expected.Count));
        for (var index = 0; index < Math.Min(actual.Count, expected.Count); index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var actualOutput = actual[index];
            var actualFormat = outputFormats is { Count: var count } && count == actual.Count
                ? outputFormats[index]
                : MappingOutputComparison.FormatFromContentType(actualOutput.ContentType);
            var expectedContentType = expectedContentTypes is null ? actualOutput.ContentType : expectedContentTypes[index];
            var expectedFormat = expectedContentTypes is null ? actualFormat : MappingOutputComparison.FormatFromContentType(expectedContentType);
            var result = MappingOutputComparison.Compare(actualOutput.Content, actualFormat, expected[index], expectedFormat, cancellationToken);
            comparisons.Add(new(index + 1, actualOutput.ContentType, expectedContentType,
                result.ActualFormat, result.ExpectedFormat, result.ActualFormatValid, result.ExpectedFormatValid,
                result.FormatsMatch, result.Matches, result.Diagnostic));
        }

        var resultMatches = countMatches && comparisons.All(comparison => comparison.Matches);
        return (resultMatches, new(actual.Count, expected.Count, countMatches, comparisons));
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

    internal sealed class TracingRenderInvoker(IRenderModuleInvoker inner, string? metadataKey, bool replaceFormatsOnEachCall,
        bool captureFormats, ScenarioBudget budget) : IRenderModuleInvoker
    {
        public List<string> OutputFormats { get; } = [];

        public async Task<IntegrationBatch> RenderAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            budget.CheckBatch(batch, $"renderer {moduleId} input");
            IReadOnlyList<string> values = string.IsNullOrEmpty(metadataKey)
                ? []
                : batch.Payloads.Select(payload => payload.Metadata.GetValueOrDefault(metadataKey, "")).Distinct(StringComparer.Ordinal).ToArray();
            budget.RecordCall(moduleId, batch.Payloads.Count, values);
            var rendererFormat = captureFormats ? moduleId switch
            {
                "xml-mapping-render" => "XML",
                "xslt-render" => XmlMapWorkspacePreview.InspectXsltOutputFormat(
                    settings.FirstOrDefault(pair => string.Equals(pair.Key, "xsltText", StringComparison.OrdinalIgnoreCase)).Value ?? ""),
                _ => null
            } : null;
            IntegrationBatch rendered;
            try
            {
                rendered = await inner.RenderAsync(moduleId, context, batch, settings, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.DeadlineExceeded)
            {
                throw budget.CreateDeadlineException();
            }
            budget.CheckBatch(rendered, $"renderer {moduleId} output", accumulateDispatchOutput: !replaceFormatsOnEachCall);
            if (replaceFormatsOnEachCall) OutputFormats.Clear();
            foreach (var payload in rendered.Payloads)
                OutputFormats.Add(rendererFormat ?? MappingOutputComparison.FormatFromContentType(payload.ContentType));
            return rendered;
        }
    }

    private sealed class BudgetedModuleInvoker(IModuleInvoker inner, ScenarioBudget budget) : IModuleInvoker
    {
        public async Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context,
            IReadOnlyList<JsonNode?> inputs, IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
        {
            budget.ThrowIfStopped();
            if (inputs.Count > 128 || settings.Count > 128)
                throw new ArgumentException("Configured transform calls are limited to 128 inputs and 128 settings.");
            budget.RecordCall(moduleId, inputs.Count, []);
            long inputCharacters = 0, inputBytes = 0;
            foreach (var input in inputs)
            {
                if (input is not null)
                {
                    var json = input.ToJsonString();
                    var bytes = Encoding.UTF8.GetByteCount(json);
                    if (json.Length > MaxPayloadCharacters || bytes > MaxPayloadCharacters)
                        throw new ArgumentException("A configured transform input exceeds the 1,000,000-byte or character preview limit.");
                    inputCharacters += json.Length;
                    inputBytes += bytes;
                }
            }
            foreach (var pair in settings)
            {
                if (pair.Key is null || pair.Value is null || pair.Key.Length > MaxPayloadCharacters || pair.Value.Length > MaxPayloadCharacters)
                    throw new ArgumentException("Configured transform settings contain invalid or oversized values.");
                inputCharacters += pair.Key.Length + (long)pair.Value.Length;
                inputBytes += Encoding.UTF8.GetByteCount(pair.Key) + (long)Encoding.UTF8.GetByteCount(pair.Value);
            }
            if (inputCharacters > MaxAggregateCharacters || inputBytes > MaxAggregateCharacters)
                throw new ArgumentException("Configured transform inputs and settings exceed 4,000,000 aggregate bytes or characters.");
            budget.AddTransformWork(inputCharacters, inputBytes);

            JsonNode? result;
            try
            {
                result = await inner.InvokeTransformAsync(moduleId, context, inputs, settings, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (budget.DeadlineExceeded)
            {
                throw budget.CreateDeadlineException();
            }

            budget.ThrowIfStopped();
            if (result is not null)
            {
                var json = result.ToJsonString();
                var bytes = Encoding.UTF8.GetByteCount(json);
                if (json.Length > MaxPayloadCharacters || bytes > MaxPayloadCharacters)
                    throw new ArgumentException("A configured transform result exceeds the 1,000,000-byte or character preview limit; no partial result was returned.");
                budget.AddTransformWork(json.Length, bytes);
            }
            return result;
        }
    }

    internal sealed class ScenarioBudget : IDisposable
    {
        private const int MaxCalls = 128;
        private const int MaxTraceCharacters = 16_384;
        private static readonly TimeSpan CooperativeDeadline = TimeSpan.FromSeconds(15);
        private readonly CancellationToken _requestToken;
        private readonly CancellationTokenSource _deadline;
        private readonly Stopwatch _elapsed = Stopwatch.StartNew();
        private int _traceCharacters;
        private long _processedCharacters, _processedBytes;
        private int _dispatchOutputCount;
        private long _dispatchOutputCharacters, _dispatchOutputBytes, _dispatchMetadataCharacters, _dispatchMetadataBytes;

        public ScenarioBudget(CancellationToken requestToken)
        {
            _requestToken = requestToken;
            _deadline = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
            _deadline.CancelAfter(CooperativeDeadline);
        }

        public CancellationToken Token => _deadline.Token;
        public bool DeadlineExceeded => !_requestToken.IsCancellationRequested && _deadline.IsCancellationRequested;
        public List<MappingRuntimePreviewCall> Calls { get; } = [];

        public void ThrowIfStopped()
        {
            _requestToken.ThrowIfCancellationRequested();
            if (_deadline.IsCancellationRequested || _elapsed.Elapsed >= CooperativeDeadline)
                throw CreateDeadlineException();
        }

        public void RecordCall(string module, int inputCount, IReadOnlyList<string> values)
        {
            ThrowIfStopped();
            var traceCharacters = module.Length + values.Sum(value => value.Length);
            if (Calls.Count >= MaxCalls || _traceCharacters + traceCharacters > MaxTraceCharacters)
                throw new ArgumentException("Synthetic preview exceeded its bounded backend-call or diagnostic-trace budget; no partial result was returned.");
            _traceCharacters += traceCharacters;
            Calls.Add(new(module, inputCount, values.ToArray()));
        }

        public void CheckBatch(IntegrationBatch batch, string stage, bool accumulateDispatchOutput = false)
        {
            ThrowIfStopped();
            if (batch.Payloads.Count > MaxInputs)
                throw new ArgumentException($"Synthetic preview {stage} exceeds the {MaxInputs}-payload limit; no partial result was returned.");
            long aggregateBytes = 0, aggregateCharacters = 0, aggregateMetadataCharacters = 0, aggregateMetadataBytes = 0;
            foreach (var payload in batch.Payloads)
            {
                ThrowIfStopped();
                var bytes = payload.Content.ToMemory().Length;
                if (bytes > MaxPayloadCharacters)
                    throw new ArgumentException($"Synthetic preview {stage} contains a payload larger than 1,000,000 bytes or characters; no partial result was returned.");
                var characters = payload.GetText().Length;
                if (characters > MaxPayloadCharacters)
                    throw new ArgumentException($"Synthetic preview {stage} contains a payload larger than 1,000,000 bytes or characters; no partial result was returned.");
                aggregateBytes += bytes;
                aggregateCharacters += characters;
                if (payload.Name.Length > 256 || payload.ContentType.Length > 256 || payload.Metadata.Count > 128
                    || payload.Metadata.Any(pair => pair.Key.Length > 256 || pair.Value.Length > 4096))
                    throw new ArgumentException($"Synthetic preview {stage} contains oversized payload metadata; no partial result was returned.");
                aggregateMetadataCharacters += payload.Metadata.Sum(pair => (long)pair.Key.Length + pair.Value.Length);
                aggregateMetadataBytes += payload.Metadata.Sum(pair => (long)Encoding.UTF8.GetByteCount(pair.Key) + Encoding.UTF8.GetByteCount(pair.Value));
            }
            if (aggregateBytes > MaxAggregateCharacters || aggregateCharacters > MaxAggregateCharacters
                || aggregateMetadataCharacters > 65_536 || aggregateMetadataBytes > 65_536)
                throw new ArgumentException($"Synthetic preview {stage} exceeds the bounded aggregate payload or metadata size; no partial result was returned.");
            if (accumulateDispatchOutput)
            {
                _dispatchOutputCount += batch.Payloads.Count;
                _dispatchOutputBytes += aggregateBytes;
                _dispatchOutputCharacters += aggregateCharacters;
                _dispatchMetadataBytes += aggregateMetadataBytes;
                _dispatchMetadataCharacters += aggregateMetadataCharacters;
                if (_dispatchOutputCount > MaxInputs || _dispatchOutputBytes > MaxAggregateCharacters || _dispatchOutputCharacters > MaxAggregateCharacters
                    || _dispatchMetadataBytes > 65_536 || _dispatchMetadataCharacters > 65_536)
                    throw new ArgumentException("Synthetic dispatch preview exceeds its aggregate output count, payload or metadata limit; no partial result was returned.");
            }
            _processedBytes += aggregateBytes;
            _processedCharacters += aggregateCharacters;
            if (_processedBytes > 16_000_000 || _processedCharacters > 16_000_000)
                throw new ArgumentException("Synthetic preview exceeded its 16,000,000-byte or character whole-scenario processing budget; no partial result was returned.");
        }

        public void AddTransformWork(long characters, long bytes)
        {
            ThrowIfStopped();
            _processedCharacters += characters;
            _processedBytes += bytes;
            if (_processedCharacters > 16_000_000 || _processedBytes > 16_000_000)
                throw new ArgumentException("Synthetic preview exceeded its 16,000,000-byte or character whole-scenario processing budget; no partial result was returned.");
        }

        public ArgumentException CreateDeadlineException()
            => new("Synthetic preview exceeded its 15-second cooperative execution budget. Cancellation is cooperative; this is not a hard timeout and a non-cooperative backend may continue running.");

        public void Dispose() => _deadline.Dispose();
    }
}
