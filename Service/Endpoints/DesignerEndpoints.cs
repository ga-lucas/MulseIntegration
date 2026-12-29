using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Mulse.Modules;
using Service.Mapping;
using Service.Models;

namespace Service.Endpoints;

public static class DesignerEndpoints
{
    public static WebApplication MapDesignerEndpoints(this WebApplication app)
    {
        Service.Mapping.ParsedDataMappingEndpoints.MapParsedDataMappingEndpoints(app);
        Service.Mapping.StructuredXmlShapeEndpoints.MapStructuredXmlShapeEndpoints(app);
        Service.Mapping.MappingPluginScaffold.MapMappingPluginScaffoldEndpoints(app);
        app.MapPost("/api/flow-designer/xslt/visual-proposal", (XsltVisualProposalRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            {
                response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(Service.Mapping.XsltVisualProposal.Analyze(request, cancellationToken));
            })
            .WithName("AnalyzeXsltVisualProposal")
            .WithSummary("Analyze inline XSLT and propose supported field edits without modifying a flow")
            .WithDescription("Conservative single-template XSLT 1.0 subset. Unsupported constructs produce a read-only outline, never partial conversion. No file/network/config/secret access or transformation. Proposed serialization may normalize lexical formatting; review source and synthetic output before explicitly applying. Does not convert to native mapping JSON.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xslt/structure/analyze", (XsltStructuralAnalysisRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var protection = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                return TypedResults.Ok(new XsltStructuralProposal(protection).Analyze(request, cancellationToken));
            })
            .WithName("AnalyzeXsltStructure")
            .WithSummary("Analyze source-bound literal output targets for a structural proposal")
            .WithDescription("Returns time-limited opaque handles scoped to source, schemas, selected paths, operation, owner and revision. Connection analysis validates field types and returns eligible leaves matching the exact expanded target path; proposal creation still validates the resulting sequence. No flow is changed. The owner and revision are client draft concurrency tokens, not authorization or server-side concurrency control.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xslt/structure/append", (XsltStructuralAppendRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var protection = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                return TypedResults.Ok(new XsltStructuralProposal(protection).Append(request, cancellationToken));
            })
            .WithName("ProposeXsltLiteralAppend")
            .WithSummary("Propose one source-backed literal output insertion without changing a flow")
            .WithDescription("Rejects stale or altered handles, source, owner, revision and target schema. The proposal requires source review, synthetic comparison and explicit application by the client; schema checking does not attach runtime validation.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xslt/structure/connect", (XsltStructuralConnectRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var protection = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                return TypedResults.Ok(new XsltStructuralProposal(protection).Connect(request, cancellationToken));
            })
            .WithName("ProposeXsltSchemaFieldConnection")
            .WithSummary("Propose one schema-assisted source-field connection to an exact output leaf")
            .WithDescription("Requires explicitly selected source and target XSDs, unique non-repeating simple string fields, and a protected target handle bound to both schemas. Missing source namespace prefixes are declared locally on the value instruction. The proposal does not change the flow; review, synthetic comparison and explicit application are required.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xslt/structure/remove", (XsltStructuralRemoveRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var protection = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                return TypedResults.Ok(new XsltStructuralProposal(protection).Remove(request, cancellationToken));
            })
            .WithName("ProposeXsltLiteralRemoval")
            .WithSummary("Propose removal of one exact literal child of the static document-root output")
            .WithDescription("Rejects stale handles, unsupported subtrees and schema-invalid resulting sequences. The proposal requires source review, synthetic comparison and explicit application; comments and processing instructions cannot be removed as part of the output subtree.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xslt/structure/repeat", (XsltStructuralRepeatRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var protection = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                return TypedResults.Ok(new XsltStructuralProposal(protection).Repeat(request, cancellationToken));
            })
            .WithName("ProposeXsltStaticRepeat")
            .WithSummary("Propose a repeat around a blank static output structure")
            .WithDescription("A protected handle binds source, owner, revision and source path. The explicit absolute XPath is not schema validated; review source and compare synthetic output before applying.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xslt/structure/reorder", (XsltStructuralReorderRequest request, HttpContext context, CancellationToken cancellationToken) =>
            {
                context.Response.Headers.CacheControl = "no-store";
                var protection = context.RequestServices.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>();
                return TypedResults.Ok(new XsltStructuralProposal(protection).Reorder(request, cancellationToken));
            })
            .WithName("ProposeXsltLiteralReorder")
            .WithSummary("Propose one source-backed swap of adjacent static output elements")
            .WithDescription("Both protected handles bind the exact source, schema, owner, revision and reorder analysis. Only adjacent literal elements may swap across whitespace; comments, instructions, CDATA and significant text are barriers. An optional target XSD checks the resulting direct-child sequence. The proposal requires source review, synthetic comparison and explicit application.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xml-mapping/compile",  (XmlMappingCompileRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            {
                response.Headers.CacheControl = "no-store";
                cancellationToken.ThrowIfCancellationRequested();
                return TypedResults.Ok(new XmlMappingCompiledResponse(new Mulse.CompatibilityPack.XmlMappingEngine(request.MappingJson).Xslt));
            })
            .WithName("CompileXmlMapping")
            .WithSummary("Inspect generated XSLT for the authoritative visual definition without executing it")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapGet("/api/flow-designer/maps/runtime-preview/capabilities", () =>
                TypedResults.Ok(Service.Mapping.MappingRuntimePreview.DescribeCapabilities()))
            .WithName("GetMappingRuntimePreviewCapabilities")
            .WithSummary("Describe synthetic mapping preview backends, module allowlists and execution limitations")
            .WithDescription("Capability metadata for the runtime-preview endpoint. It does not execute modules or approve production execution.")
            .WithTags("Designer");

        app.MapPost("/api/flow-designer/maps/runtime-preview", PreviewMappingRuntimeAsync)
            .Accepts<MappingRuntimePreviewRequest>("application/json")
            .Produces<MappingRuntimePreviewResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType)
            .WithName("PreviewMappingRuntimeScenario")
            .WithSummary("Execute a versioned synthetic join, renderer-dispatch, or ordered renderer pipeline against actual backends")
            .WithDescription(
                "Accepts one transient synthetic input batch and inline backend settings only. The orchestrator does not create flows or invoke fetch or delivery modules. " +
                "Expected outputs use the selected XSLT's compiled OutputSettings.OutputMethod when available (the renderer's ContentType and metadata are not changed); other outputs use their declared content types, and expected content type is inferred from the effective actual format unless explicitly supplied. " +
                "JSON uses structural equality (object property order ignored, array order significant), XML uses semantic expanded-name equality (prefixes, namespace declarations, attribute order and declarations ignored; child order significant; element-only indentation is ignored unless xml:space='preserve'; mixed-content whitespace, comments and processing instructions remain significant), and text/HTML uses exact text without XML parsing. " +
                "Comparison diagnostics report validity for both actual and expected formats. Join and structured XML renderer transforms require AllowTrustedPlugins=true; trusted code is not sandboxed and may perform arbitrary I/O. " +
                "Dispatch allows inline visual XML, structured XML and inline XSLT, without file or config/secret references; structured-map transforms require explicit acknowledgement. " +
                "Pipeline preview allows 1-32 inline XML-map, structured XML-map or XSLT stages, optionally preceded by xml-parts-render, which may also run alone; structured-map transforms require explicit acknowledgement. All stages are checked before invocation. " +
                "Join preview limits rows, pair comparisons and materialized output; renderer outputs are bounded at each stage. The whole scenario has a cooperative 15-second deadline and bounded backend-call/trace budgets. " +
                "These are not hard timeouts or process isolation; plugins may allocate before returning. GET /api/flow-designer/maps/runtime-preview/capabilities lists backend/module classifications and current limits.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/maps/preview", (XmlMapWorkspaceRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            {
                response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(Service.Mapping.XmlMapWorkspacePreview.Evaluate(request, cancellationToken));
            })
            .WithName("PreviewXmlMapWorkspace")
            .WithSummary("Test an inline XML map, ordered map pipeline or exact selection choice using synthetic XML")
            .WithDescription("No flow, plugins, file paths, config/secret resolution or deliveries. Expected outputs use the effective XSLT output method: XML is compared by expanded names and ordered children (prefixes, namespace declarations, attribute order and declarations are ignored; element-only indentation is ignored unless xml:space='preserve'; mixed-content whitespace, comments and processing instructions remain significant); text and HTML are compared exactly and never parsed as XML; AutoDetect is compared as exact text conservatively. Diagnostics report actual and expected format validation. Pipelines use 1-32 visual XML/inline XSLT stages in saved order and return intermediate outputs only on full success; each stage output is limited to 1000000 characters and the output/stylesheet trace to 4000000. Inline XSLT 1.0 supports templates, modes, sorting and keys; the whole preview shares 10000 execution checkpoints and a cooperative 5-second deadline, with 64 nested template calls and 128 XML nesting levels (not a hard timeout/process sandbox). Imports, includes, apply-imports, scripts and document() remain blocked. Preview is not production equivalence.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/conditions/preview", (ConditionPreviewRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            {
                response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(Service.Flows.ConditionPreview.Evaluate(request, cancellationToken));
            })
            .WithName("PreviewFlowConditions")
            .WithSummary("Evaluate synthetic messages against condition groups without invoking modules or deliveries")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xml-mapping/schemas", (XmlSchemaAnalysisRequest request, CancellationToken cancellationToken) =>
                TypedResults.Ok(Service.Mapping.XmlSchemaInspector.Analyze(request.Schemas, cancellationToken)))
            .WithName("AnalyzeXmlMappingSchemas")
            .WithSummary("Inspect supplied XSDs for namespace-correct mapping paths and cardinality")
            .WithDescription("Compiles only supplied schema text; no external file/network resolution. Unsupported schema constructs are shown explicitly. This is not a BizTalk execution approval.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xml-mapping/import", (XmlMappingImportRequest request, CancellationToken cancellationToken) =>
                TypedResults.Ok(Service.Mapping.BizTalkNativeMapConverter.Convert(request.MapXml, request.SourceSchemas, request.TargetSchemas, cancellationToken)))
            .WithName("ImportNativeXmlMapping")
            .WithSummary("Convert a supported scalar BizTalk map to an editable native mapping proposal")
            .WithDescription("Requires explicit source/target schemas. Rejects unsupported constructs rather than dropping links. No script execution, deployment-policy association, flow modification, or execution approval.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xml-mapping/import-shared", (XmlMappingImportRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            {
                response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(Service.Mapping.BizTalkSharedMapConverter.Convert(request.MapXml, request.SourceSchemas, request.TargetSchemas, cancellationToken));
            })
            .WithName("ImportSharedXmlMapping")
            .WithSummary("Create a shared XML map and shape proposal from a supported BizTalk grid map")
            .WithDescription("Requires supplied source and target schemas. Unsupported constructs and record-building scripts fail without a partial proposal. Scalar scripting functoids become non-executable stubs. The proposal does not modify a flow or approve execution.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xml-mapping/shared-conversion", (XmlMappingSharedConversionRequest request, HttpResponse response, CancellationToken cancellationToken) =>
            {
                response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(Service.Mapping.XmlMappingSharedConverter.Convert(request.MappingJson, request.SourceSchemas, request.TargetSchemas, cancellationToken));
            })
            .WithName("ProposeSharedXmlMappingConversion")
            .WithSummary("Propose a review-only conversion from a supported legacy XML mapping definition to the shared engine")
            .WithDescription("Requires source and target XSDs, supplied directly or embedded in the legacy definition. Supports schema-backed scalar links/constants, first-occurrence selection, missing-value policies, explicit empty output containers, nested or independent paired repeats, supported repeat conditions, formula trees/custom functions including parameterized RecordCount, RecordPosition, IndexValue and cumulative helpers, and all five legacy string operations. Repeat formulas include enclosing RecordPosition, descendant and non-enclosing-scope RecordCount selectors, single-scope current/parent/root formula reads, nested and eligible non-enclosing-scope IndexValue selections, one-selector descendant folds, root-level record/value folds and descendant-record folds with optional predicates. Mixed-scope formulas, counts of active repeat records, and other unsupported semantics fail explicitly; no flow, owner, or legacy definition is modified, and the candidate requires per-map save/reopen/runtime equivalence review.")
            .WithTags("Designer")
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/xml-mapping/preview", (XmlMappingPreviewRequest request, CancellationToken cancellationToken) =>
            {
                var engine = new Mulse.CompatibilityPack.XmlMappingEngine(request.MappingJson);
                return TypedResults.Ok(new XmlMappingPreviewResponse(engine.Transform(request.SampleXml, cancellationToken), engine.Xslt));
            })
            .WithName("PreviewXmlMapping")
            .WithSummary("Preview a saved XML mapping against sample XML")
            .WithDescription("Uses the execution engine with no flow execution, file access, scripts, external document resolution, or delivery. Preview success does not approve an imported flow.")
            .WithTags("Designer")
            .Produces<XmlMappingPreviewResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/native/test", async (NativeFlowTestRequest request, CancellationToken cancellationToken) =>
                TypedResults.Ok(await Service.Execution.NativeFlowTestRunner.RunAsync(request, cancellationToken).ConfigureAwait(false)))
            .WithName("TestNativeFlowIsolated")
            .WithSummary("Test a native control-flow definition using synthetic input and explicit mocks")
            .WithDescription("No real modules or workspace checkpoints are accessed. Suspended tests cannot be resumed; unresolved nodes remain blocked. Results do not approve migration.")
            .WithTags("Designer")
            .Produces<NativeFlowTestResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/native/compare", async (NativeFlowCompareRequest request, CancellationToken cancellationToken) =>
            {
                var response = await Service.Execution.NativeFlowCompareRunner.RunAsync(request, cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(response);
            })
            .WithName("CompareNativeFlowWithRealOutput")
            .WithSummary("Compare supplied real output with Mulse's output and classify each difference")
            .WithDescription("Deterministic and local: no AI is called and no real module is invoked. A match means the supplied samples match, not that the flows are equivalent. Samples may contain real data and are not stored.")
            .WithTags("Designer")
            .Produces<NativeFlowCompareResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPost("/api/flow-designer/analyze", async Task<Ok<FlowDesignResponse>> (AnalyzeFlowDesignRequest request, IFlowDesignService flowDesignService, CancellationToken cancellationToken) =>
            {
                var response = await flowDesignService.AnalyzeAsync(request, cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(response);
            })
            .WithName("AnalyzeFlowDesignSample")
            .WithSummary("Analyze uploaded or pasted sample data")
            .WithDescription("Detects text payload formats and proposes module/field mappings. XLS/XLSX samples use binaryContent (base64, up to 10 MiB) with empty textContent; workbook inference checks container structure without executing plugin code or extracting cells.")
            .WithTags("Designer")
            .Produces<FlowDesignResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPost("/api/flow-designer/flows", async Task<Created<FlowResponse>> (CreateDesignedFlowRequest request, IFlowDesignService flowDesignService, CancellationToken cancellationToken) =>
            {
                var created = await flowDesignService.CreateFlowAsync(request, cancellationToken).ConfigureAwait(false);
                return TypedResults.Created($"/api/flows/{created.Id}", FlowMappings.MapFlow(created));
            })
            .WithName("CreateFlowFromDesigner")
            .WithSummary("Create a flow from the WYSIWYG designer")
            .WithDescription("Creates a runtime-configurable flow from a designer-authored module selection, settings, and visual field mapping document.")
            .WithTags("Designer")
            .Produces<FlowResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return app;
    }

    private static async Task<IResult> PreviewMappingRuntimeAsync(HttpRequest request, HttpResponse response,
        IServiceProvider services, CancellationToken cancellationToken)
    {
        response.Headers.CacheControl = "no-store";
        if (!request.HasJsonContentType())
            return TypedResults.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, detail: "The preview request must use a JSON content type.");
        if (request.ContentLength > MappingRuntimePreview.MaxRequestBodyBytes)
            return PreviewRequestTooLarge();

        await using var buffer = new MemoryStream();
        var chunk = new byte[81_920];
        while (true)
        {
            var remaining = MappingRuntimePreview.MaxRequestBodyBytes - buffer.Length;
            var read = await request.Body.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, remaining + 1)), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (read > remaining) return PreviewRequestTooLarge();
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        buffer.Position = 0;
        var originalBody = request.Body;
        MappingRuntimePreviewRequest? scenario;
        try
        {
            request.Body = buffer;
            scenario = await request.ReadFromJsonAsync<MappingRuntimePreviewRequest>(cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "The preview request must contain valid JSON.");
        }
        finally
        {
            request.Body = originalBody;
        }
        if (scenario is null)
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "The preview request must contain a JSON object.");
        try
        {
            return TypedResults.Ok(await MappingRuntimePreview.EvaluateAsync(scenario, services, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var statusCode = exception switch
            {
                ArgumentException => StatusCodes.Status400BadRequest,
                KeyNotFoundException => StatusCodes.Status404NotFound,
                InvalidOperationException => StatusCodes.Status409Conflict,
                _ => StatusCodes.Status500InternalServerError
            };
            var detail = PreviewFailureDetail(exception, scenario.Version);
            services.GetRequiredService<ILoggerFactory>().CreateLogger("MappingRuntimePreview")
                .LogWarning("Synthetic mapping preview failed with status {StatusCode}; trace {TraceIdentifier}.", statusCode, request.HttpContext.TraceIdentifier);
            return TypedResults.Problem(statusCode: statusCode, detail: detail);
        }
    }

    private static string PreviewFailureDetail(Exception exception, int version)
    {
        var message = exception.Message;
        if (exception is ArgumentException && message.StartsWith("Module 'render-dispatch' requires every payload to select a configured renderer via metadata ", StringComparison.Ordinal))
            return "Every synthetic input must select a configured renderer using the configured metadata key; selection values are case-sensitive.";
        if (message == $"Unsupported mapping preview scenario version {version}; expected {MappingRuntimePreview.CurrentVersion}."
            || message is "Join mappings with transform plugins require explicit AllowTrustedPlugins=true. Transform code is trusted and is not sandboxed by preview."
                or "Structured XML mapping with transform plugins requires explicit AllowTrustedPlugins=true. Transform code is trusted and is not sandboxed by preview."
                or "Mapping runtime preview executionMode must be Synthetic."
                or "Synthetic dispatch preview allows only structured-xml-map-render and xslt-render choices; other renderer code is not invoked."
                or "Synthetic dispatch preview never resolves config/secret references; use inline settings."
                or "Synthetic dispatch preview does not read XSLT files; use an inline stylesheet."
                or "Synthetic dispatch preview requires inline XML mapping settings."
                or "Synthetic dispatch preview requires an inline structured XML output shape."
                or "Synthetic pipeline preview allows only inline structured-xml-map-render and xslt-render stages, optionally preceded by xml-parts-render; other stages are not invoked."
                or "Synthetic pipeline preview never resolves config/secret references; use inline settings."
                or "Synthetic pipeline preview does not read XSLT files; use an inline stylesheet."
                or "Synthetic pipeline preview requires an inline XSLT stylesheet."
                or "Synthetic pipeline preview requires inline XML mapping settings."
                or "Synthetic pipeline preview requires an inline structured XML output shape."
                or "Synthetic pipeline preview requires valid inline mappingJson JSON."
                or "Synthetic pipeline preview requires valid inline parametersJson JSON."
                or "Synthetic runtime preview supports only the multi-source join, renderer dispatch, and ordered renderer pipeline backends."
                or "Invalid render dispatch casesJson."
                or "Synthetic preview exceeded its bounded backend-call or diagnostic-trace budget; no partial result was returned."
                or "Synthetic preview exceeded its 16,000,000-byte or character whole-scenario processing budget; no partial result was returned."
                or "Synthetic dispatch preview exceeds its aggregate output count, payload or metadata limit; no partial result was returned."
                or "Synthetic join preview exceeds the 100000-comparison work limit; no partial result was returned."
                or "Synthetic preview exceeded its 15-second cooperative execution budget. Cancellation is cooperative; this is not a hard timeout and a non-cooperative backend may continue running."
                or "Synthetic preview renderer structured-xml-map-render output contains a payload larger than 1,000,000 bytes or characters; no partial result was returned."
                or "Synthetic preview renderer xslt-render output contains a payload larger than 1,000,000 bytes or characters; no partial result was returned."
                or "Synthetic preview renderer xml-parts-render output contains a payload larger than 1,000,000 bytes or characters; no partial result was returned.")
            return message;
        return exception is ArgumentException
            ? "The synthetic preview request or mapping is invalid or exceeds a preview limit; check the selected backend, inputs and settings. No partial result was returned."
            : "The synthetic preview could not complete. Check the selected backend, inputs and mapping; no partial result was returned.";
    }

    private static IResult PreviewRequestTooLarge()
        => TypedResults.Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
            detail: $"The encoded preview request body must not exceed {MappingRuntimePreview.MaxRequestBodyBytes:N0} bytes.");
}
