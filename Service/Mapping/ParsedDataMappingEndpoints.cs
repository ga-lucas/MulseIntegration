using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.BuiltIn.Transform;
using Mulse.Modules.Mapping;
using Service.Modules;

namespace Service.Mapping;

public sealed record ParsedDataUpstreamStep(string Module, Dictionary<string, string> Settings);
public sealed record ParsedDataUpstreamRequest(string SourceId, string TargetSourceId, IReadOnlyList<ParsedDataUpstreamStep> Steps, bool TargetHasCondition = false);
public sealed record ParsedDataSampleRequest(
    string Text, string Format = "Auto", string RecordPath = "", string? ParserModule = null,
    Dictionary<string, string>? ParserSettings = null, string? BinaryContent = null, string? FileName = null, string? ContentType = null,
    bool AllowTrustedPlugins = false, ParsedDataUpstreamRequest? Upstream = null);
public sealed record ParsedDataPreviewRequest(string MappingJson, string ParsedData, string Format = "Auto", string? ExpectedJson = null, bool AllowTrustedPlugins = false);
public sealed record ParsedDataPreviewResponse(string OutputJson, bool? MatchesExpected);

public static class ParsedDataMappingEndpoints
{
    public static void MapParsedDataMappingEndpoints(this WebApplication app)
    {
        app.MapPost("/api/flow-designer/parsed-mapping/inspect", async (ParsedDataSampleRequest request, IServiceProvider services, CancellationToken ct) =>
            {
                try { return await InspectAsync(request, services, ct); }
                catch (PluginFailureException)
                {
                    ct.ThrowIfCancellationRequested();
                    return PluginFailureProblem();
                }
                catch (ArgumentException exception)
                {
                    ct.ThrowIfCancellationRequested();
                    return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad Request", detail: exception.Message);
                }
            })
            .WithTags("Designer").WithSummary("Discover fields from supplied parsed data or an explicitly selected sample parser")
            .Produces<ParsedDataInspection>().ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status500InternalServerError);
        app.MapPost("/api/flow-designer/parsed-mapping/preview", async (ParsedDataPreviewRequest request, IServiceProvider services, CancellationToken ct) =>
            {
                try { return await PreviewAsync(request, services, ct); }
                catch (PluginFailureException)
                {
                    ct.ThrowIfCancellationRequested();
                    return PluginFailureProblem();
                }
                catch (ArgumentException exception)
                {
                    ct.ThrowIfCancellationRequested();
                    return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad Request", detail: exception.Message);
                }
            })
            .WithTags("Designer").WithSummary("Preview a parsed-data map without fetching or delivering")
            .ProducesProblem(StatusCodes.Status400BadRequest).ProducesProblem(StatusCodes.Status500InternalServerError);
    }

    private sealed class PluginFailureException : Exception;

    private static IResult PluginFailureProblem() => TypedResults.Problem(statusCode: StatusCodes.Status500InternalServerError,
        title: "Plugin execution failed", detail: "The trusted sample plugin failed. No preview result was produced.");

    private static async Task<T> CallPluginAsync<T>(Func<Task<T>> action, IServiceProvider services, string operation, CancellationToken ct)
    {
        try { return await action(); }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception exception)
        {
            services.GetService<ILoggerFactory>()?.CreateLogger(typeof(ParsedDataMappingEndpoints).FullName!)
                .LogWarning("Parsed-data sample {Operation} failed ({ExceptionType}).", operation, exception.GetType().Name);
            throw new PluginFailureException();
        }
    }

    private sealed class SafePluginInvoker(IModuleInvoker inner, IServiceProvider services) : IModuleInvoker
    {
        public Task<JsonNode?> InvokeTransformAsync(string moduleId, FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => CallPluginAsync(() => inner.InvokeTransformAsync(moduleId, context, inputs, settings, cancellationToken), services, "transform", cancellationToken);
    }

    private static IModuleInvoker? GetSafeInvoker(IServiceProvider services)
    {
        var invoker = services.GetService<IModuleInvoker>();
        return invoker is null ? null : new SafePluginInvoker(invoker, services);
    }

    private static async Task<IResult> PreviewAsync(ParsedDataPreviewRequest request, IServiceProvider services, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckRequestSize(Length(request.MappingJson) + Length(request.ParsedData) + Length(request.Format) + Length(request.ExpectedJson));
        CheckFormat(request.Format);
        var map = ParsedDataMapping.ReadMap(request.MappingJson);
        RejectStoredValuePreview(map);
        if (!request.AllowTrustedPlugins && ParsedDataMapping.TransformModules(map).Any())
            throw new ArgumentException("Mapping preview with transform plugins requires explicit AllowTrustedPlugins=true. Plugin code is trusted and is not sandboxed by preview.");
        JsonNode? expected = null;
        var hasExpected = !string.IsNullOrWhiteSpace(request.ExpectedJson);
        if (hasExpected)
        {
            try { expected = JsonNode.Parse(request.ExpectedJson!) ?? throw new JsonException("Expected JSON cannot be null as the root fixture."); }
            catch (JsonException ex) { throw new ArgumentException("Expected output must be valid JSON and cannot have a null root.", ex); }
        }
        ct.ThrowIfCancellationRequested();
        var output = await ParsedDataMapping.MapAsync(request.MappingJson, request.ParsedData, request.Format, ct,
            GetSafeInvoker(services), new("mapping-preview", Guid.NewGuid().ToString("n"), DateTimeOffset.UtcNow));
        ct.ThrowIfCancellationRequested();
        bool? matches = hasExpected ? JsonNode.DeepEquals(JsonNode.Parse(output), expected) : null;
        ct.ThrowIfCancellationRequested();
        return TypedResults.Ok(new ParsedDataPreviewResponse(output, matches));
    }

    private static long Length(string? value) => value?.Length ?? 0;

    private static void CheckRequestSize(long size)
    {
        if (size > ParsedDataMapping.MaxCharacters)
            throw new ArgumentException("Request text and settings exceed the aggregate 1000000 character limit.");
    }

    private static void CheckFormat(string? format)
    {
        if (format is not ("Auto" or "Json" or "Xml" or "Text"))
            throw new ArgumentException($"Unknown parsed-data format '{format}'.");
    }

    private static long SettingsSize(Dictionary<string, string>? settings)
    {
        if (settings is null) return 0;
        if (settings.Count > 64 || settings.Any(pair => pair.Value is null))
            throw new ArgumentException("Parser and stage settings must contain at most 64 non-null values.");
        return settings.Sum(pair => (long)pair.Key.Length + pair.Value.Length);
    }

    private static void ValidateInspectRequest(ParsedDataSampleRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Text is null) throw new ArgumentException("Sample text must not be null.");
        CheckFormat(request.Format);
        var size = Length(request.Text) + Length(request.Format) + Length(request.RecordPath) + Length(request.ParserModule)
            + Length(request.FileName) + Length(request.ContentType) + SettingsSize(request.ParserSettings);
        if (request.Upstream is { } upstream)
        {
            if (upstream.Steps is null || upstream.Steps.Count > 16)
                throw new ArgumentException("Upstream inspection supports at most 16 preceding mapping stages.");
            size += Length(upstream.SourceId) + Length(upstream.TargetSourceId);
            foreach (var step in upstream.Steps)
            {
                ct.ThrowIfCancellationRequested();
                if (step is null) throw new ArgumentException("Upstream stages cannot be null.");
                size += Length(step.Module) + SettingsSize(step.Settings);
            }
        }
        CheckRequestSize(size);
        ParsedDataMapping.ReadMap(JsonSerializer.Serialize(new ParsedDataMap { RecordPath = request.RecordPath }, ParsedDataMapping.JsonOptions));
        if (request.BinaryContent is { Length: > 13_981_016 }) throw new ArgumentException("Binary samples are limited to 10 MiB.");
    }

    private static async Task<IResult> InspectAsync(ParsedDataSampleRequest request, IServiceProvider services, CancellationToken ct)
    {
        ValidateInspectRequest(request, ct);
        if (request.Upstream is not null) ValidateUpstream(request);
        if (request.ParserModule is null)
        {
            var inspection = ParsedDataMapping.Inspect(request.Text, request.Format, request.RecordPath, ct);
            ct.ThrowIfCancellationRequested();
            return TypedResults.Ok(inspection);
        }
        if (!request.AllowTrustedPlugins)
            throw new ArgumentException("Sample inspection with a parser plugin requires explicit AllowTrustedPlugins=true. Plugin code is trusted and is not sandboxed by preview.");
        byte[]? bytes = null;
        if (request.BinaryContent is not null)
        {
            try { bytes = Convert.FromBase64String(request.BinaryContent); }
            catch (FormatException ex) { throw new ArgumentException("Binary sample is not base64.", ex); }
            if (bytes.Length > 10 * 1024 * 1024) throw new ArgumentException("Binary samples are limited to 10 MiB.");
        }
        ct.ThrowIfCancellationRequested();
        var catalog = services.GetRequiredService<IModuleCatalog>();
        IResult result;
        var parser = await CallPluginAsync(async () => await catalog.LeaseParseAsync(request.ParserModule, ct), services, "parser lease", ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            result = await InspectParsedAsync(request, services, parser.Module, bytes, ct);
        }
        finally
        {
            await CallPluginAsync(async () => { await parser.DisposeAsync(); return true; }, services, "parser release", ct);
        }
        ct.ThrowIfCancellationRequested();
        return result;
    }

    private static async Task<IResult> InspectParsedAsync(ParsedDataSampleRequest request, IServiceProvider services, IParseModule parser, byte[]? bytes, CancellationToken ct)
    {
        var payload = new IntegrationPayload(Path.GetFileName(request.FileName ?? "sample"),
            bytes is null ? BinaryData.FromString(request.Text) : BinaryData.FromBytes(bytes),
            request.ContentType ?? (bytes is null ? "text/plain" : "application/octet-stream"), new Dictionary<string, string>());
        var context = new FlowExecutionContext("mapping-sample", Guid.NewGuid().ToString("n"), DateTimeOffset.UtcNow);
        var parserSettings = request.Upstream is null ? request.ParserSettings ?? [] : new Dictionary<string, string>(request.ParserSettings ?? [], StringComparer.OrdinalIgnoreCase);
        var parsed = await CallPluginAsync(() => parser.ParseAsync(context,
            new IntegrationBatch([payload]), new ModuleStepDefinition { Module = request.ParserModule!, Settings = parserSettings }, ct), services, "parser", ct);
        ct.ThrowIfCancellationRequested();
        CheckSampleBatch(parsed, ct);
        if (parsed.Count == 0) throw new ArgumentException("The selected parser produced no sample records.");
        if (request.Upstream is { } upstream)
        {
            parsed = new IntegrationBatch(parsed.Payloads.Select(item => item with
            {
                Metadata = new Dictionary<string, string>(item.Metadata, StringComparer.OrdinalIgnoreCase) { ["sourceId"] = upstream.SourceId }
            }).ToArray());
            CheckSampleBatch(parsed, ct);
            var augment = new ParsedDataMapAugmentModule(GetSafeInvoker(services));
            foreach (var step in upstream.Steps)
            {
                ct.ThrowIfCancellationRequested();
                parsed = await augment.AugmentAsync(context, parsed, new ModuleStepDefinition { Module = step.Module, Settings = new(step.Settings, StringComparer.OrdinalIgnoreCase) }, ct);
                ct.ThrowIfCancellationRequested();
                CheckSampleBatch(parsed, ct);
            }
        }
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var samples = new List<string>();
        var recordCount = 0;
        long totalCharacters = 0;
        foreach (var item in parsed.Payloads)
        {
            ct.ThrowIfCancellationRequested();
            var inspection = ParsedDataMapping.Inspect(item.GetText(), request.Format, request.RecordPath, ct);
            foreach (var field in inspection.Fields) fields.Add(field);
            if (fields.Count > ParsedDataMapping.MaxFields) throw new ArgumentException("Sample exceeds 256 discoverable paths.");
            totalCharacters += inspection.ParsedData.Length;
            if (totalCharacters > ParsedDataMapping.MaxCharacters) throw new ArgumentException("Parsed sample output exceeds 1000000 characters. Use a smaller sample.");
            samples.Add(inspection.ParsedData);
            recordCount += inspection.RecordCount;
        }
        ct.ThrowIfCancellationRequested();
        return TypedResults.Ok(new ParsedDataInspection(samples[0], fields.Order(StringComparer.Ordinal).ToArray(), recordCount, samples));
    }

    private static void ValidateUpstream(ParsedDataSampleRequest request)
    {
        var upstream = request.Upstream!;
        if (request.ParserModule is null || string.IsNullOrWhiteSpace(upstream.SourceId))
            throw new ArgumentException("Upstream inspection requires a selected source parser and source ID.");
        if (!request.AllowTrustedPlugins)
            throw new ArgumentException("Upstream inspection requires explicit AllowTrustedPlugins=true; plugins are not sandboxed.");
        if (!string.IsNullOrWhiteSpace(upstream.TargetSourceId) && !string.Equals(upstream.SourceId, upstream.TargetSourceId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The selected source does not match this mapping's source filter.");
        if (upstream.TargetHasCondition) throw new ArgumentException("Conditional target mappings are not supported in upstream inspection.");
        if (upstream.Steps is null || upstream.Steps.Count > 16)
            throw new ArgumentException("Upstream inspection supports at most 16 preceding mapping stages.");
        static void CheckSettings(Dictionary<string, string>? settings)
        {
            if (settings is null || settings.Count > 64 || settings.Any(pair => pair.Value is null || pair.Value.Contains("{{", StringComparison.Ordinal))
                || settings.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != settings.Count)
                throw new ArgumentException("Upstream settings must be present, bounded, unique ignoring case and contain no configuration or secret references.");
            if (settings.Keys.Any(key => string.Equals(key, "conditionJson", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Conditional upstream parser or mapping stages are not supported.");
            if (settings.Sum(pair => (long)pair.Key.Length + pair.Value.Length) > ParsedDataMapping.MaxCharacters)
                throw new ArgumentException("Upstream settings exceed the size limit.");
        }
        CheckSettings(request.ParserSettings ?? []);
        foreach (var step in upstream.Steps)
        {
            if (step is null || step.Module != "parsed-data-map-augment")
                throw new ArgumentException("Upstream inspection only supports preceding parsed-data mapping stages; no stages were run.");
            CheckSettings(step.Settings);
            var settings = new Dictionary<string, string>(step.Settings, StringComparer.OrdinalIgnoreCase);
            if (!settings.TryGetValue("mappingJson", out var mapping))
                throw new ArgumentException("An upstream mapping stage has no mapping JSON.");
            RejectStoredValuePreview(ParsedDataMapping.ReadMap(mapping));
            if (settings.TryGetValue("inputFormat", out var inputFormat) && !string.IsNullOrWhiteSpace(inputFormat)) CheckFormat(inputFormat);
            using var document = JsonDocument.Parse(mapping);
            if (ContainsReference(document.RootElement))
                throw new ArgumentException("Upstream mapping JSON cannot contain configuration or secret references.");
        }
    }

    private static void RejectStoredValuePreview(ParsedDataMap map)
    {
        if (ParsedDataMapping.TransformModules(map).Any(module => module.Equals(StoredValueTransformModule.ModuleId, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Synthetic preview does not resolve stored application values or environment variables. Use a separate synthetic mapping without these connections.");
    }

    private static bool ContainsReference(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()?.Contains("{{", StringComparison.Ordinal) == true,
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsReference),
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsReference(property.Value)),
        _ => false
    };

    private static void CheckSampleBatch(IntegrationBatch batch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (batch?.Payloads is null) throw new ArgumentException("The parser or mapping stage returned an invalid sample batch.");
        if (batch.Count > 128) throw new ArgumentException("Sample output exceeds 128 payloads.");
        long size = 0;
        foreach (var item in batch.Payloads)
        {
            ct.ThrowIfCancellationRequested();
            if (item?.Content is null || item.Name is null || item.ContentType is null || item.Metadata is null)
                throw new ArgumentException("The parser or mapping stage returned an invalid sample payload.");
            if (item.Metadata.Count > 1024) throw new ArgumentException("Sample payload metadata exceeds 1024 entries.");
            size += (long)item.Content.ToMemory().Length + item.Name.Length + item.ContentType.Length;
            foreach (var pair in item.Metadata)
            {
                ct.ThrowIfCancellationRequested();
                if (pair.Value is null) throw new ArgumentException("Sample metadata values must not be null.");
                size += (long)pair.Key.Length + pair.Value.Length;
                if (size > ParsedDataMapping.MaxCharacters) throw new ArgumentException("Sample output exceeds the aggregate size limit.");
            }
            if (size > ParsedDataMapping.MaxCharacters) throw new ArgumentException("Sample output exceeds the aggregate size limit.");
        }
    }
}
