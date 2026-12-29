using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Mapping;
using Service.ConfigValues;

namespace Service.Mapping;

public sealed record NativeNamedRenderPreviewPayload(
    string MessageName, string Name, string Content, string ContentType, Dictionary<string, string> Metadata);

public sealed record NativeNamedRenderPreviewRequest(
    string FlowJson, string NodeId, IReadOnlyList<NativeNamedRenderPreviewPayload> Inputs);

public sealed record NativeNamedRenderPreviewResponse(
    string NodeId, IReadOnlyList<string> InputMessageNames, string OutputMessageName,
    NativeNamedRenderPreviewPayload Output, string ExecutionWarning);

public static class NativeNamedRenderPreview
{
    public const int MaxRequestCharacters = 4_000_000;
    private const int MaxPayloadCharacters = 1_000_000;
    private const int MaxMetadataCharacters = 65_536;
    private static readonly HashSet<string> InlineModules = new(StringComparer.Ordinal)
        { StructuredXmlMapRenderModule.ModuleId, "xslt-render" };

    public static async Task<NativeNamedRenderPreviewResponse> EvaluateAsync(
        NativeNamedRenderPreviewRequest request, IRenderModuleInvoker renderers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(renderers);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.FlowJson is null || request.NodeId is null || request.Inputs is null)
            throw new ArgumentException("Supply a native durable definition, selected node and explicit named-message payloads.");
        if (request.FlowJson.Length > 1_000_000 || request.NodeId.Length is 0 or > 128)
            throw new ArgumentException("The native definition and selected node exceed their limits.");

        var definition = NativeFlowDefinition.Read(request.FlowJson);
        if (!definition.Durable)
            throw new ArgumentException("Named-message preview requires the saved native definition to use durable named-message execution.");
        var node = definition.AllNodes().SingleOrDefault(candidate => candidate.Id == request.NodeId)
            ?? throw new ArgumentException("The selected native node does not exist in the supplied definition.");
        if (node.Kind != NativeFlowNodeKind.Render || node.InputMessages is null || string.IsNullOrWhiteSpace(node.MessageName))
            throw new ArgumentException("Select a native Render node with explicit ordered named inputs and a named output.");
        if (node.SelectionExpression is not null || node.SettingExpressions is not null)
            throw new ArgumentException("Dynamic renderer selection or settings are not evaluated by named-message preview. Configure a static renderer binding first.");
        ValidateRenderer(node.Module, node.Settings);
        var uniqueNames = node.InputMessages.Distinct(StringComparer.Ordinal).ToArray();
        if (request.Inputs.Count != uniqueNames.Length)
            throw new ArgumentException("Provide exactly one explicitly entered payload for each distinct named message in first-use order. Repeated arguments reuse that same message payload.");

        long aggregateCharacters = request.FlowJson.Length;
        long metadataCharacters = 0;
        var suppliedMessages = new Dictionary<string, IntegrationPayload>(StringComparer.Ordinal);
        for (var index = 0; index < request.Inputs.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var supplied = request.Inputs[index];
            var expectedName = uniqueNames[index];
            if (supplied is null || supplied.MessageName is null || !string.Equals(supplied.MessageName, expectedName, StringComparison.Ordinal))
                throw new ArgumentException($"Input {index + 1} must be explicitly bound to native message '{expectedName}' in first-use order.");
            if (supplied.Name is null || supplied.Content is null || supplied.ContentType is null || supplied.Metadata is null
                || supplied.Name.Length is 0 or > 256 || supplied.ContentType.Length is 0 or > 256
                || supplied.Content.Length > MaxPayloadCharacters || supplied.Metadata.Count > 128
                || supplied.Metadata.Any(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > 128 || pair.Value is null || pair.Value.Length > 2048))
                throw new ArgumentException($"Input {index + 1} needs a bounded payload and metadata dictionary.");

            aggregateCharacters += supplied.Name.Length + supplied.Content.Length + supplied.ContentType.Length;
            foreach (var pair in supplied.Metadata)
            {
                aggregateCharacters += pair.Key.Length + pair.Value.Length;
                metadataCharacters += pair.Key.Length + pair.Value.Length;
            }
            if (aggregateCharacters > MaxRequestCharacters || metadataCharacters > MaxMetadataCharacters)
                throw new ArgumentException("Synthetic named inputs exceed the aggregate content or metadata limit.");
            suppliedMessages.Add(expectedName, new(supplied.Name, BinaryData.FromString(supplied.Content), supplied.ContentType,
                new Dictionary<string, string>(supplied.Metadata, StringComparer.Ordinal)));
        }
        var payloads = node.InputMessages.Select(name => suppliedMessages[name]).ToArray();

        using var budget = new MappingRuntimePreview.ScenarioBudget(cancellationToken);
        var input = new IntegrationBatch(payloads);
        budget.CheckBatch(input, "named renderer input");
        var context = new FlowExecutionContext("native-named-render-preview", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
        var tracing = new MappingRuntimePreview.TracingRenderInvoker(renderers, "", replaceFormatsOnEachCall: true, captureFormats: false, budget);
        IntegrationBatch output;
        try
        {
            output = node.Module == RenderPipelineDefinition.ModuleId
                ? await new RenderPipelineModule(tracing).RenderAsync(context, input,
                    new ModuleStepDefinition { Module = node.Module, Settings = node.Settings }, budget.Token).ConfigureAwait(false)
                : await tracing.RenderAsync(node.Module, context, input, node.Settings, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.DeadlineExceeded)
        {
            throw budget.CreateDeadlineException();
        }

        budget.ThrowIfStopped();
        if (output.Count != 1)
            throw new ArgumentException("The native durable executor requires a named renderer to return exactly one payload; no named output was accepted.");
        var result = output.Payloads[0];
        var resultText = result.GetText();
        var resultMetadata = new Dictionary<string, string>(result.Metadata, StringComparer.Ordinal);
        if (result.Name.Length > 256 || result.ContentType.Length > 256 || resultText.Length > MaxPayloadCharacters
            || resultMetadata.Count > 128 || resultMetadata.Any(pair => pair.Key.Length > 128 || pair.Value.Length > 2048)
            || resultMetadata.Sum(pair => (long)pair.Key.Length + pair.Value.Length) > MaxMetadataCharacters)
            throw new ArgumentException("The renderer output exceeds native named-message preview limits.");
        return new(node.Id, node.InputMessages.ToArray(), node.MessageName,
            new(node.MessageName, result.Name, resultText, result.ContentType, resultMetadata),
            "Only this static named Render node ran with the explicitly supplied synthetic payloads in native input order. No preceding flow statements, deliveries, or persistent state were executed. Real renderer code runs in-process; this is not sandboxed and has no hard timeout.");
    }

    private static void ValidateRenderer(string module, IReadOnlyDictionary<string, string> settings)
    {
        if (module == RenderPipelineDefinition.ModuleId)
        {
            if (settings.Count != 1 || !settings.TryGetValue("stagesJson", out var stagesJson))
                throw new ArgumentException("Native pipeline preview requires only its configured stagesJson binding.");
            var stages = RenderPipelineDefinition.Read(stagesJson);
            for (var index = 0; index < stages.Count; index++)
            {
                var stage = stages[index];
                if (stage.Module != StructuredXmlMapRenderModule.ModuleId && stage.Module != "xslt-render"
                    && !(index == 0 && stage.Module == "xml-parts-render"))
                    throw new ArgumentException("Named-message pipeline preview permits only inline XML parts, structured XML mapping and XSLT stages; plugin, dispatch and nested stages are rejected.");
                ValidateInlineSettings(stage.Module, stage.Settings);
            }
            return;
        }
        if (!InlineModules.Contains(module))
            throw new ArgumentException("Named-message preview permits only inline structured XML mapping, XSLT or a bounded inline renderer pipeline. No renderer binding is inferred.");
        ValidateInlineSettings(module, settings);
    }

    private static void ValidateInlineSettings(string module, IReadOnlyDictionary<string, string> settings)
    {
        if (settings.Values.Any(value => ConfigValueResolver.TokenPattern().IsMatch(value)))
            throw new ArgumentException("Named-message preview never resolves config or secret references; use inline settings.");
        MappingRuntimePreview.ValidateInlineJsonReferences(settings, module == StructuredXmlMapRenderModule.ModuleId
            ? ["shapeJson", "sourceSchemasJson", "targetSchemasJson", "sourceSchemaNamesJson", "targetSchemaNamesJson"] : null);
        if (module == StructuredXmlMapRenderModule.ModuleId)
        {
            if (settings.Keys.Any(key => key is not ("mappingJson" or "shapeJson" or "sourceSchemasJson" or "targetSchemasJson" or "sourceSchemaNamesJson" or "targetSchemaNamesJson" or "validateSource" or "validateTarget" or "sourceRoot"))
                || !settings.TryGetValue("mappingJson", out var mappingJson) || string.IsNullOrWhiteSpace(mappingJson)
                || !settings.TryGetValue("shapeJson", out var shapeJson) || string.IsNullOrWhiteSpace(shapeJson))
                throw new ArgumentException("Structured XML mapping requires inline mappingJson and shapeJson and supported contract settings only.");
            if (ParsedDataMapping.TransformModules(ParsedDataMapping.ReadMap(mappingJson)).Any())
                throw new ArgumentException("Named-message preview does not run structured mapping transform modules; use a transform-free map.");
            return;
        }
        if (module == "xslt-render")
        {
            if (settings.Keys.Any(key => key is not ("xsltText" or "parametersJson" or "outputExtension"))
                || settings.ContainsKey("xsltPath") || !settings.TryGetValue("xsltText", out var xslt) || string.IsNullOrWhiteSpace(xslt))
                throw new ArgumentException("The XSLT renderer requires inline xsltText and cannot read a stylesheet path.");
            return;
        }
        if (module == "xml-parts-render")
        {
            if (settings.Keys.Any(key => key is not ("rootName" or "rootNamespace" or "partNames" or "outputName"))
                || !settings.ContainsKey("rootName") || !settings.ContainsKey("partNames") || !settings.ContainsKey("outputName"))
                throw new ArgumentException("XML parts composition requires explicit root, ordered part names and output name settings.");
        }
    }
}
