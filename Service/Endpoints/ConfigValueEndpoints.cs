using Microsoft.AspNetCore.Http.HttpResults;
using Service.Models;

namespace Service.Endpoints;

public static class ConfigValueEndpoints
{
    public static WebApplication MapConfigValueEndpoints(this WebApplication app)
    {
        app.MapGet("/api/config-values/references", (IRuntimeConfigurationStore store) =>
            TypedResults.Ok(store.GetState().ConfigValues.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray()))
            .WithName("GetConfigReferences").WithTags("Configuration")
            .WithSummary("List reference names without their stored values");

        app.MapGet("/api/config-values/mapping-environment-names", (MappingEnvironmentPolicy policy) => TypedResults.Ok(policy.Names))
            .WithName("GetMappingEnvironmentNames").WithTags("Configuration")
            .WithSummary("List host-allowed environment variable names for mapping, without values");

        app.MapGet("/api/config-values", Ok<ConfigValueResponse[]> (IRuntimeConfigurationStore runtimeConfigurationStore, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var state = runtimeConfigurationStore.GetState();
                var response = state.ConfigValues
                    .OrderBy(static entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => new ConfigValueResponse(entry.Key, entry.Value, state.ConfigRevisions.GetValueOrDefault(entry.Key)))
                    .ToArray();
                return TypedResults.Ok(response);
            })
            .WithName("GetConfigValues")
            .WithSummary("List stored config/secret values")
            .WithDescription("Returns every stored value that resolves a {{config:reference}} or {{secret:reference}} placeholder token. Combine with a flow's configurationRequirements (from BizTalk import or the designer) to see which references still need a value before the flow can run.")
            .WithTags("Configuration")
            .Produces<ConfigValueResponse[]>(StatusCodes.Status200OK);

        app.MapGet("/api/config-values/usages", Ok<ConfigReferenceUsageResponse[]> (IFlowDefinitionService flowDefinitionService, IConfigValueResolver configValueResolver, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var usages = configValueResolver.FindReferenceUsages(flowDefinitionService.GetAll())
                    .OrderBy(static usage => usage.IsResolved)
                    .ThenBy(static usage => usage.FlowId, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(static usage => usage.SettingPath, StringComparer.OrdinalIgnoreCase)
                    .Select(static usage => new ConfigReferenceUsageResponse(usage.Reference, usage.FlowId, usage.SettingPath, usage.IsResolved))
                    .ToArray();
                return TypedResults.Ok(usages);
            })
            .WithName("GetConfigValueUsages")
            .WithSummary("Find stored configuration references used across flows")
            .WithDescription("Scans flow settings for {{config:reference}}/{{secret:reference}} tokens and explicit stored-value connections in top-level parsed-data maps, reporting where each is used and whether it has a value. Unresolved references are listed first.")
            .WithTags("Configuration")
            .Produces<ConfigReferenceUsageResponse[]>(StatusCodes.Status200OK);

        app.MapPut("/api/config-values/{reference}", async Task<Ok<ConfigValueResponse>> (string reference, SetConfigValueRequest request, IRuntimeConfigurationStore runtimeConfigurationStore, CancellationToken cancellationToken) =>
            {
                var state = await runtimeConfigurationStore.SetConfigValueAsync(reference, request.Value, cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(new ConfigValueResponse(reference, request.Value, state.ConfigRevisions.GetValueOrDefault(reference)));
            })
            .WithName("SetConfigValue")
            .WithSummary("Create or update a config/secret value")
            .WithDescription("Sets the value that resolves a {{config:reference}} or {{secret:reference}} placeholder token wherever it appears across any flow's settings. Values are persisted with the rest of the runtime state and benefit from the same optional at-rest encryption.")
            .WithTags("Configuration")
            .Produces<ConfigValueResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest);

        app.MapPut("/api/config-values/{reference}/if-unchanged", async Task<Results<NoContent, Conflict, BadRequest>> (string reference, ConditionalConfigValueRequest request, IRuntimeConfigurationStore store, CancellationToken cancellationToken) =>
        {
            if (request.Expected is null || request.Value is null || request.Expected.Length > 1_000_000 || request.Value.Length > 1_000_000)
                return TypedResults.BadRequest();
            return await store.TrySetConfigValueAsync(reference, request.Expected, request.Value, cancellationToken).ConfigureAwait(false)
                ? TypedResults.NoContent() : TypedResults.Conflict();
        })
            .WithName("SetConfigValueIfUnchanged")
            .WithSummary("Update an existing config value only when its content is unchanged")
            .WithTags("Configuration");

        app.MapPut("/api/config-values/{reference}/if-revision", async Task<Results<Ok<ConfigValueRevisionResponse>, Conflict, BadRequest>> (string reference, RevisionConfigValueRequest request, IRuntimeConfigurationStore store, CancellationToken cancellationToken) =>
        {
            if (request.ExpectedRevision == Guid.Empty || request.Value is null || request.Value.Length > 1_000_000)
                return TypedResults.BadRequest();
            var revision = await store.TrySetConfigValueAtRevisionAsync(reference, request.ExpectedRevision, request.Value, cancellationToken).ConfigureAwait(false);
            return revision is { } committed ? TypedResults.Ok(new ConfigValueRevisionResponse(committed)) : TypedResults.Conflict();
        })
            .WithName("SetConfigValueAtRevision")
            .WithSummary("Update an existing config value only at its current revision")
            .WithTags("Configuration");

        app.MapDelete("/api/config-values/{reference}", async Task<NoContent> (string reference, IRuntimeConfigurationStore runtimeConfigurationStore, CancellationToken cancellationToken) =>
            {
                await runtimeConfigurationStore.DeleteConfigValueAsync(reference, cancellationToken).ConfigureAwait(false);
                return TypedResults.NoContent();
            })
            .WithName("DeleteConfigValue")
            .WithSummary("Delete a config/secret value")
            .WithDescription("Removes a stored config/secret value. Any flow still referencing it via {{config:reference}}/{{secret:reference}} will fail to run with a clear 'unresolved configuration reference' error until it's set again.")
            .WithTags("Configuration")
            .Produces(StatusCodes.Status204NoContent);

        return app;
    }
}
