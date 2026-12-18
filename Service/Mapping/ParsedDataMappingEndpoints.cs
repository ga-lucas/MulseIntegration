using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules;
using Mulse.Modules.BuiltIn.Augment;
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
                catch (ArgumentException exception)
                {
                    return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Bad Request", detail: exception.Message);
                }
            })
            .WithTags("Designer").WithSummary("Discover fields from supplied parsed data or an explicitly selected sample parser")
            .Produces<ParsedDataInspection>().ProducesProblem(StatusCodes.Status400BadRequest);
        app.MapPost("/api/flow-designer/parsed-mapping/preview", async (ParsedDataPreviewRequest request, IServiceProvider services, CancellationToken ct) =>
            {
                if (!request.AllowTrustedPlugins && ParsedDataMapping.TransformModules(ParsedDataMapping.ReadMap(request.MappingJson)).Any())
                    throw new ArgumentException("Mapping preview with transform plugins requires explicit AllowTrustedPlugins=true. Plugin code is trusted and is not sandboxed by preview.");
                var output = await ParsedDataMapping.MapAsync(request.MappingJson, request.ParsedData, request.Format, ct,
                    services.GetService<IModuleInvoker>(), new("mapping-preview", Guid.NewGuid().ToString("n"), DateTimeOffset.UtcNow));
                bool? matches = null;
                if (!string.IsNullOrWhiteSpace(request.ExpectedJson))
                {
                    JsonNode? actual;
                    JsonNode? expected;
                    try
                    {
                        actual = JsonNode.Parse(output);
                        expected = JsonNode.Parse(request.ExpectedJson);
                        if (expected is null) throw new JsonException("Expected JSON cannot be null as the root fixture.");
                    }
                    catch (JsonException ex)
                    {
                        throw new ArgumentException("Expected output must be valid JSON, and the actual preview must remain valid JSON.", ex);
                    }
                    matches = JsonNode.DeepEquals(actual, expected);
                }
                return TypedResults.Ok(new ParsedDataPreviewResponse(output, matches));
            })
            .WithTags("Designer").WithSummary("Preview a parsed-data map without fetching or delivering")
            .ProducesProblem(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> InspectAsync(ParsedDataSampleRequest request, IServiceProvider services, CancellationToken ct)
    {
        if (request.Upstream is not null) ValidateUpstream(request);
        if (request.ParserModule is null)
            return TypedResults.Ok(ParsedDataMapping.Inspect(request.Text, request.Format, request.RecordPath, ct));
        if (!request.AllowTrustedPlugins)
            throw new ArgumentException("Sample inspection with a parser plugin requires explicit AllowTrustedPlugins=true. Plugin code is trusted and is not sandboxed by preview.");
        if (request.Text is null || request.Text.Length > ParsedDataMapping.MaxCharacters)
            throw new ArgumentException("Sample text exceeds 1000000 characters.");
        if (request.BinaryContent is { Length: > 13_981_016 }) throw new ArgumentException("Binary samples are limited to 10 MiB.");
        byte[]? bytes = null;
        if (request.BinaryContent is not null)
        {
            try { bytes = Convert.FromBase64String(request.BinaryContent); }
            catch (FormatException ex) { throw new ArgumentException("Binary sample is not base64.", ex); }
            if (bytes.Length > 10 * 1024 * 1024) throw new ArgumentException("Binary samples are limited to 10 MiB.");
        }
        var catalog = services.GetRequiredService<IModuleCatalog>();
        await using var parser = await catalog.LeaseParseAsync(request.ParserModule, ct);
        var payload = new IntegrationPayload(Path.GetFileName(request.FileName ?? "sample"),
            bytes is null ? BinaryData.FromString(request.Text) : BinaryData.FromBytes(bytes),
            request.ContentType ?? (bytes is null ? "text/plain" : "application/octet-stream"), new Dictionary<string, string>());
        var context = new FlowExecutionContext("mapping-sample", Guid.NewGuid().ToString("n"), DateTimeOffset.UtcNow);
        var parserSettings = request.Upstream is null ? request.ParserSettings ?? [] : new Dictionary<string, string>(request.ParserSettings ?? [], StringComparer.OrdinalIgnoreCase);
        var parsed = await parser.Module.ParseAsync(context,
            new IntegrationBatch([payload]), new ModuleStepDefinition { Module = request.ParserModule, Settings = parserSettings }, ct);
        if (parsed.Count == 0) throw new ArgumentException("The selected parser produced no sample records.");
        if (request.Upstream is { } upstream)
        {
            CheckUpstreamBatch(parsed);
            parsed = new IntegrationBatch(parsed.Payloads.Select(item => item with
            {
                Metadata = new Dictionary<string, string>(item.Metadata, StringComparer.OrdinalIgnoreCase) { ["sourceId"] = upstream.SourceId }
            }).ToArray());
            CheckUpstreamBatch(parsed);
            var augment = new ParsedDataMapAugmentModule(services.GetService<IModuleInvoker>());
            foreach (var step in upstream.Steps)
            {
                ct.ThrowIfCancellationRequested();
                parsed = await augment.AugmentAsync(context, parsed, new ModuleStepDefinition { Module = step.Module, Settings = new(step.Settings, StringComparer.OrdinalIgnoreCase) }, ct);
                CheckUpstreamBatch(parsed);
            }
        }
        var fields = new HashSet<string>(StringComparer.Ordinal);
        var samples = new List<string>();
        var recordCount = 0;
        var totalCharacters = 0;
        foreach (var item in parsed.Payloads)
        {
            var inspection = ParsedDataMapping.Inspect(item.GetText(), request.Format, request.RecordPath, ct);
            foreach (var field in inspection.Fields) fields.Add(field);
            if (fields.Count > ParsedDataMapping.MaxFields) throw new ArgumentException("Sample exceeds 256 discoverable paths.");
            samples.Add(inspection.ParsedData);
            totalCharacters += inspection.ParsedData.Length;
            if (totalCharacters > ParsedDataMapping.MaxCharacters) throw new ArgumentException("Parsed sample output exceeds 1000000 characters. Use a smaller sample.");
            recordCount += inspection.RecordCount;
        }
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
            ParsedDataMapping.ReadMap(mapping);
            using var document = JsonDocument.Parse(mapping);
            if (ContainsReference(document.RootElement))
                throw new ArgumentException("Upstream mapping JSON cannot contain configuration or secret references.");
        }
    }

    private static bool ContainsReference(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()?.Contains("{{", StringComparison.Ordinal) == true,
        JsonValueKind.Array => element.EnumerateArray().Any(ContainsReference),
        JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsReference(property.Value)),
        _ => false
    };

    private static void CheckUpstreamBatch(IntegrationBatch batch)
    {
        if (batch.Count > 128) throw new ArgumentException("Upstream sample output exceeds 128 payloads.");
        long size = 0;
        foreach (var item in batch.Payloads)
        {
            size += item.Content.ToMemory().Length + item.Name.Length + item.ContentType.Length;
            foreach (var pair in item.Metadata) size += pair.Key.Length + pair.Value.Length;
            if (size > ParsedDataMapping.MaxCharacters) throw new ArgumentException("Upstream sample output exceeds the aggregate size limit.");
        }
    }
}
