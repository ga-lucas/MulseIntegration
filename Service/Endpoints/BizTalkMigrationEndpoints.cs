using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Service.BizTalkImport.Origin;
using Service.Models;

namespace Service.Endpoints;

public static class BizTalkMigrationEndpoints
{
    private static readonly System.Text.Json.JsonSerializerOptions ControlFlowJsonOptions = new(System.Text.Json.JsonSerializerDefaults.Web) { WriteIndented = true };

    public static WebApplication MapBizTalkMigrationEndpoints(this WebApplication app)
    {
        app.MapPost("/api/biztalk-import/rules/preview", (XmlRulePreviewRequest request, CancellationToken ct) =>
            TypedResults.Ok(Mulse.Modules.Decisions.XmlRuleRuntime.Evaluate(
                Mulse.Modules.Decisions.XmlRuleRuntime.ReadPolicy(request.PolicyJson), request.InputXml, ct)))
            .WithTags("BizTalk Migration").WithSummary("Preview native XML field rules against supplied synthetic facts; no I/O or secret resolution")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/biztalk-import/analyze", async Task<Ok<BizTalkSolutionAnalysisResponse>> (AnalyzeBizTalkSolutionRequest request, IBizTalkImportService bizTalkImportService, CancellationToken cancellationToken) =>
            {
                var response = await bizTalkImportService.AnalyzeAsync(request, cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(response);
            })
            .WithName("AnalyzeBizTalkSolution")
            .WithSummary("Analyze a BizTalk solution or project for migration")
            .WithDescription("Reads a BizTalk solution, BizTalk project, or directory, inventories the migration surface, imports binding metadata, and returns generated draft Mulse flows for assisted migration.")
            .WithTags("BizTalk Migration")
            .Produces<BizTalkSolutionAnalysisResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPost("/api/biztalk-import/flows", async Task<Created<FlowResponse>> (CreateImportedBizTalkFlowRequest request, IBizTalkImportService bizTalkImportService, IFlowDefinitionService flowDefinitionService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var candidate = await ResolveFlowCandidateAsync(request, bizTalkImportService, cancellationToken).ConfigureAwait(false);
                var created = await CreateFromCandidateAsync(candidate, request.NewFlowId, flowDefinitionService, httpContext.RequestServices, cancellationToken).ConfigureAwait(false);
                return TypedResults.Created($"/api/flows/{created.Id}", FlowMappings.MapFlow(created));
            })
            .WithName("ImportBizTalkDraftFlow")
            .WithSummary("Import a generated BizTalk draft flow")
            .WithDescription("Analyzes a BizTalk source, finds one generated draft flow by suggested id, and creates it in the runtime flow catalog as a disabled Mulse flow for migration review.")
            .WithTags("BizTalk Migration")
            .Produces<FlowResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPost("/api/biztalk-import/flows/{flowId}/update-plan", async Task<Ok<BizTalkUpdatePlan>> (string flowId, CreateImportedBizTalkFlowRequest request, IBizTalkImportService bizTalkImportService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var runtimeConfigurationStore = httpContext.RequestServices.GetRequiredService<IRuntimeConfigurationStore>();
                var candidate = await ResolveFlowCandidateAsync(request, bizTalkImportService, cancellationToken).ConfigureAwait(false);
                var snapshot = runtimeConfigurationStore.GetState();
                var existing = snapshot.Pipelines.FirstOrDefault(flow => string.Equals(flow.Id, flowId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException($"No configured flow with id '{flowId}' was found.");
                var plan = BizTalkUpdatePlanner.Plan(existing, candidate, name => snapshot.ConfigValues.GetValueOrDefault(name)).Plan;
                var protector = httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Mulse.BizTalkImport.UpdateReview.v1");
                return TypedResults.Ok(plan with { ReviewToken = Convert.ToBase64String(protector.Protect(ReviewDigest(existing, candidate, snapshot))) });
            })
            .WithName("PlanBizTalkFlowUpdate")
            .WithSummary("Plan an in-place update of an imported BizTalk flow")
            .WithDescription("Re-analyzes a BizTalk source and compares the result with a saved imported flow and the origin recorded when it was imported, piece by piece. Reports which pieces the importer changed, which you edited, and which conflict. Changes nothing.")
            .WithTags("BizTalk Migration")
            .Produces<BizTalkUpdatePlan>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        app.MapPost("/api/biztalk-import/flows/{flowId}/update", async Task<Ok<BizTalkUpdateResult>> (string flowId, UpdateImportedBizTalkFlowRequest request, IBizTalkImportService bizTalkImportService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                var flowDefinitionService = httpContext.RequestServices.GetRequiredService<IFlowDefinitionService>();
                var runtimeConfigurationStore = httpContext.RequestServices.GetRequiredService<IRuntimeConfigurationStore>();
                var candidate = await ResolveFlowCandidateAsync(request.Import, bizTalkImportService, cancellationToken).ConfigureAwait(false);
                var snapshot = runtimeConfigurationStore.GetState();
                var existing = snapshot.Pipelines.FirstOrDefault(flow => string.Equals(flow.Id, flowId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException($"No configured flow with id '{flowId}' was found.");
                string? ReadConfig(string name) => snapshot.ConfigValues.GetValueOrDefault(name);
                var protector = httpContext.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Mulse.BizTalkImport.UpdateReview.v1");
                if (!ReviewMatches(request.ReviewToken, protector, ReviewDigest(existing, candidate, snapshot)))
                    throw new InvalidOperationException("The update review is missing, invalid, or out of date. Request a fresh update plan.");
                var plan = BizTalkUpdatePlanner.Plan(existing, candidate, ReadConfig).Plan;
                switch (plan.Mode)
                {
                    case BizTalkUpdateMode.NewDraft or BizTalkUpdateMode.NoOrigin:
                        if (string.IsNullOrWhiteSpace(request.Import.NewFlowId))
                            throw new ArgumentException($"Flow '{flowId}' cannot be updated in place ({plan.Mode}): {plan.Reason} Supply Import.NewFlowId to save the new import as a separate disabled flow.");
                        var draft = await CreateFromCandidateAsync(candidate, request.Import.NewFlowId, flowDefinitionService, httpContext.RequestServices, cancellationToken).ConfigureAwait(false);
                        return TypedResults.Ok(new BizTalkUpdateResult(plan.Mode, FlowMappings.MapFlow(draft), [], [.. plan.Notes, $"Saved as new disabled flow '{draft.Id}'; flow '{flowId}' was not changed."]));
                    case BizTalkUpdateMode.NothingToDo:
                        return TypedResults.Ok(new BizTalkUpdateResult(plan.Mode, FlowMappings.MapFlow(existing), [], plan.Notes));
                }

                var applied = BizTalkUpdatePlanner.Apply(existing, candidate, ReadConfig, request.ReplacePieces.ToArray(),
                    (httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());
                var writes = applied.ConfigWrites.ToDictionary(write => write.Name, write => write.Content, StringComparer.OrdinalIgnoreCase);
                var config = ReviewConfigNames(existing, candidate).Select(name => new ImportedConfigUpdate(name, ReadConfig(name), writes.GetValueOrDefault(name))).ToArray();
                var saved = await flowDefinitionService.ReplaceImportedAtomicallyAsync(new ImportedFlowUpdate(existing, applied.Pipeline, config), cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(new BizTalkUpdateResult(BizTalkUpdateMode.InPlace, FlowMappings.MapFlow(saved), applied.Replaced, applied.Plan.Notes));
            })
            .WithName("UpdateBizTalkFlow")
            .WithSummary("Update an imported BizTalk flow in place from a fresh import")
            .WithDescription("Replaces only the selected pieces of a saved imported flow (nodes, dispatch choices, flow settings, stored config values) and keeps everything else as saved. The flow stays disabled. When the node structure differs or no origin was recorded, saves the new import as a separate disabled flow under Import.NewFlowId instead.")
            .WithTags("BizTalk Migration")
            .Produces<BizTalkUpdateResult>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPost("/api/biztalk-import/control-flow/download", async Task<FileContentHttpResult> (CreateImportedBizTalkFlowRequest request, IBizTalkImportService bizTalkImportService, CancellationToken cancellationToken) =>
            {
                var candidate = await ResolveFlowCandidateAsync(request, bizTalkImportService, cancellationToken).ConfigureAwait(false);
                var paths = candidate.DraftFlow.Migration?.Artifacts.Where(artifact => artifact.Kind == "Orchestration").Select(artifact => artifact.SourcePath).ToArray() ?? [];
                if (paths.Length != 1) throw new InvalidOperationException("Select a candidate with exactly one owned orchestration before downloading its control-flow source model.");
                var program = await Mulse.Modules.Orchestration.OdxProgramReader.ReadFileAsync(paths[0], cancellationToken).ConfigureAwait(false);
                return TypedResults.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(program, ControlFlowJsonOptions),
                    "application/json", $"{candidate.SuggestedFlowId}-control-flow.json");
            })
            .WithName("DownloadBizTalkControlFlow")
            .WithSummary("Download a structured developer ODX source model, including expressions; not executable translation approval")
            .WithDescription("Explicit source-code export preserves shape order, nesting, OIDs, source lines and property values for SDK developer bindings. Unlike the saved names-only migration inventory, it includes source expressions and literals; handle as private source code. Nothing is executed or approved.")
            .WithTags("BizTalk Migration")
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        app.MapPost("/api/biztalk-import/scaffolded-modules/download", async Task<Results<FileContentHttpResult, NotFound<string>>> (CreateImportedBizTalkFlowRequest request, IBizTalkImportService bizTalkImportService, CancellationToken cancellationToken) =>
            {
                var candidate = await ResolveFlowCandidateAsync(request, bizTalkImportService, cancellationToken).ConfigureAwait(false);
                if (candidate.ScaffoldedModules.Count == 0)
                {
                    return TypedResults.NotFound($"Flow candidate '{request.SuggestedFlowId}' has no scaffolded modules to download.");
                }

                var zipBytes = CreateScaffoldedModulesZip(candidate.ScaffoldedModules);
                return TypedResults.File(zipBytes, "application/zip", $"{request.SuggestedFlowId}-scaffolded-modules.zip");
            })
            .WithName("DownloadBizTalkScaffoldedModules")
            .WithSummary("Download scaffolded migration artifacts for a generated BizTalk draft flow as a zip")
            .WithDescription("Re-analyzes the source and downloads starter C# modules, automatically bound ODX source, per-node translation reports and partial XSLT scaffolds. ODX C# embeds original expressions/literals: handle as private source code. Unsupported bindings fail before execution; compiling or registering artifacts does not approve imported execution. Pipeline inventory excludes configuration values.")
            .WithTags("BizTalk Migration")
            .Produces(StatusCodes.Status200OK, contentType: "application/zip")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces<string>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPost("/api/biztalk-import/scaffolded-modules/{moduleId}/download", async Task<Results<FileContentHttpResult, NotFound<string>>> (string moduleId, CreateImportedBizTalkFlowRequest request, IBizTalkImportService bizTalkImportService, CancellationToken cancellationToken) =>
            {
                var candidate = await ResolveFlowCandidateAsync(request, bizTalkImportService, cancellationToken).ConfigureAwait(false);
                var module = candidate.ScaffoldedModules.FirstOrDefault(module => string.Equals(module.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase));
                if (module is null)
                {
                    return TypedResults.NotFound($"Flow candidate '{request.SuggestedFlowId}' has no scaffolded module with id '{moduleId}'.");
                }

                var bytes = System.Text.Encoding.UTF8.GetBytes(module.SourceCode);
                return TypedResults.File(bytes, "text/plain", module.FileName);
            })
            .WithName("DownloadBizTalkScaffoldedModule")
            .WithSummary("Download one scaffolded migration artifact for a generated BizTalk draft flow")
            .WithDescription("Re-analyzes the source and returns one C# module, ODX translation report or partial map stylesheet by artifact id. Automatically bound ODX C# embeds original expressions/literals and must be handled as private source code. Unsupported bindings fail explicitly; no artifact download approves imported execution.")
            .WithTags("BizTalk Migration")
            .Produces(StatusCodes.Status200OK, contentType: "text/plain")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .Produces<string>(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return app;
    }

    private static string[] ReviewConfigNames(PipelineDefinition existing, BizTalkFlowCandidateResponse candidate)
        => candidate.StoredConfigValues.Keys.Concat(existing.Migration?.Origin?.Pieces.Keys
            .Where(key => key.StartsWith(BizTalkOriginPieces.ConfigPrefix, StringComparison.Ordinal))
            .Select(key => key[BizTalkOriginPieces.ConfigPrefix.Length..]) ?? [])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    private static byte[] ReviewDigest(PipelineDefinition existing, BizTalkFlowCandidateResponse candidate, RuntimeMulseState snapshot)
    {
        var names = ReviewConfigNames(existing, candidate);
        var input = new
        {
            Existing = existing,
            Candidate = candidate.DraftFlow,
            FreshConfig = candidate.StoredConfigValues.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToArray(),
            CurrentConfig = names.Select(name => new { Name = name, Value = snapshot.ConfigValues.GetValueOrDefault(name) }).ToArray()
        };
        return SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input));
    }

    private static bool ReviewMatches(string? token, IDataProtector protector, byte[] digest)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 4096) return false;
        try { return CryptographicOperations.FixedTimeEquals(protector.Unprotect(Convert.FromBase64String(token)), digest); }
        catch (FormatException) { return false; }
        catch (CryptographicException) { return false; }
    }

    /// <summary>
    /// Re-runs BizTalk analysis for the given source path and resolves the single generated draft flow
    /// candidate matching <see cref="CreateImportedBizTalkFlowRequest.SuggestedFlowId"/>. Shared by the import
    /// and scaffolded-module-download endpoints, all of which stay stateless by recomputing analysis rather than
    /// caching it, matching the existing import endpoint's behavior.
    /// </summary>
    private static async Task<BizTalkFlowCandidateResponse> ResolveFlowCandidateAsync(
        CreateImportedBizTalkFlowRequest request,
        IBizTalkImportService bizTalkImportService,
        CancellationToken cancellationToken)
    {
        var analysis = await bizTalkImportService.AnalyzeAsync(new AnalyzeBizTalkSolutionRequest
        {
            SourcePath = request.SourcePath,
            AdditionalSourcePaths = request.AdditionalSourcePaths,
            AdditionalBindingPaths = request.AdditionalBindingPaths,
            AdditionalRulePaths = request.AdditionalRulePaths,
            GenerateNativeFlow = request.GenerateNativeFlow,
            NativePolicyVersions = request.NativePolicyVersions,
            NativeHostConfigurationPath = request.NativeHostConfigurationPath,
            NativeConfigurationHelperPaths = request.NativeConfigurationHelperPaths,
            NativeMapChoicesJson = request.NativeMapChoicesJson,
            DeriveNativeMapChoices = request.DeriveNativeMapChoices,
            Evidence = request.Evidence
        }, cancellationToken).ConfigureAwait(false);

        return analysis.FlowCandidates.FirstOrDefault(flow => string.Equals(flow.SuggestedFlowId, request.SuggestedFlowId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"No generated BizTalk draft flow with id '{request.SuggestedFlowId}' was found for source '{request.SourcePath}'.");
    }

    /// <summary>
    /// Saves a candidate as a new disabled flow, optionally under another id. Stored config values it references are written only when not already set, so edits made
    /// after an earlier import survive a re-import. Stamps the import time into the recorded origin; analysis itself stays deterministic.
    /// </summary>
    private static async Task<PipelineDefinition> CreateFromCandidateAsync(
        BizTalkFlowCandidateResponse candidate,
        string? newFlowId,
        IFlowDefinitionService flowDefinitionService,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (candidate.StoredConfigValues.Count > 0)
        {
            var runtimeConfigurationStore = services.GetRequiredService<IRuntimeConfigurationStore>();
            foreach (var (name, content) in candidate.StoredConfigValues)
                await runtimeConfigurationStore.TryAddConfigValueAsync(name, content, cancellationToken).ConfigureAwait(false);
        }

        var draft = candidate.DraftFlow;
        if (draft.Migration is { } migration)
        {
            var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
            draft = draft with { Migration = migration with { Origin = (migration.Origin ?? new MigrationOrigin(new Dictionary<string, string>())) with { ImportedUtc = now } } };
        }

        var pipeline = FlowMappings.MapPipeline(draft);
        if (!string.IsNullOrWhiteSpace(newFlowId))
            pipeline = FlowMappings.CopyPipeline(pipeline, newFlowId.Trim(), false, pipeline.Category);
        return await flowDefinitionService.CreateAsync(pipeline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Zips every scaffolded module's source code into an in-memory archive keyed by its file name.</summary>
    private static byte[] CreateScaffoldedModulesZip(IReadOnlyList<BizTalkScaffoldedModuleResponse> modules)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var module in modules)
            {
                var entry = archive.CreateEntry(module.FileName, CompressionLevel.Optimal);
                using var entryStream = entry.Open();
                using var writer = new StreamWriter(entryStream);
                writer.Write(module.SourceCode);
            }
        }

        return stream.ToArray();
    }
}

