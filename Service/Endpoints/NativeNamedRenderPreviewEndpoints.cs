using Microsoft.AspNetCore.Mvc;
using Mulse.Modules.Abstractions;
using Service.Mapping;

namespace Service.Endpoints;

public static class NativeNamedRenderPreviewEndpoints
{
    public static WebApplication MapNativeNamedRenderPreviewEndpoints(this WebApplication app)
    {
        app.MapPost("/api/flow-designer/native/named-render-preview", PreviewAsync)
            .WithMetadata(new RequestSizeLimitAttribute(16_000_000))
            .WithTags("Designer")
            .WithSummary("Preview one static native named-message renderer with explicit synthetic inputs")
            .Produces<NativeNamedRenderPreviewResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);
        return app;
    }

    private static async Task<IResult> PreviewAsync(NativeNamedRenderPreviewRequest request, IRenderModuleInvoker renderers, ILoggerFactory loggerFactory, CancellationToken cancellationToken)
    {
        try
        {
            return TypedResults.Ok(await NativeNamedRenderPreview.EvaluateAsync(request, renderers, cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var statusCode = exception is ArgumentException ? StatusCodes.Status400BadRequest : StatusCodes.Status500InternalServerError;
            loggerFactory.CreateLogger("NativeNamedRenderPreview").LogWarning("Synthetic named-message preview failed with status {StatusCode}.", statusCode);
            return TypedResults.Problem(statusCode: statusCode, detail: "Named-message preview failed. Check the selected static renderer, explicit input bindings, fixtures and preview limits; no partial result was returned.");
        }
    }
}
