using Mulse.Modules;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

public sealed record StructuredXmlShapeRequest(string ShapeJson, string? SampleJson);
public sealed record StructuredXmlShapeResponse(string? OutputXml);

public static class StructuredXmlShapeEndpoints
{
    public static void MapStructuredXmlShapeEndpoints(this WebApplication app)
    {
        app.MapPost("/api/flow-designer/structured-xml-shape/check", async (StructuredXmlShapeRequest request, HttpResponse response, CancellationToken cancellationToken) =>
        {
            response.Headers.CacheControl = "no-store";
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (request.ShapeJson is null || (long)request.ShapeJson.Length + (request.SampleJson?.Length ?? 0) > ParsedDataMapping.MaxCharacters)
                    throw new ArgumentException("Shape and sample exceed the aggregate 1000000 character limit.");
                StructuredXmlShape.Read(request.ShapeJson);
                if (request.SampleJson is null) return Results.Ok(new StructuredXmlShapeResponse(null));
                var renderer = new StructuredXmlShapeRenderModule();
                var payload = new IntegrationPayload("sample.json", BinaryData.FromString(request.SampleJson), "application/json", new Dictionary<string, string>());
                var step = new ModuleStepDefinition { Settings = new() { ["shapeJson"] = request.ShapeJson } };
                var batch = await renderer.RenderAsync(new FlowExecutionContext("shape-preview", "synthetic", DateTimeOffset.UtcNow), new IntegrationBatch([payload]), step, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return Results.Ok(new StructuredXmlShapeResponse(batch.Payloads.Single().GetText()));
            }
            catch (ArgumentException ex)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid XML shape or sample", detail: ex.Message);
            }
        }).WithTags("Designer").WithSummary("Validate or synthetically preview an explicit XML output shape");
    }
}
