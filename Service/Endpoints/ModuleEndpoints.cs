using Microsoft.AspNetCore.Http.HttpResults;
using Mulse.Modules;
using Service.Models;

namespace Service.Endpoints;

public static class ModuleEndpoints
{
    public static WebApplication MapModuleEndpoints(this WebApplication app)
    {
        Service.Mapping.ModuleDataContractDiscovery.MapModuleDataContractEndpoints(app);
        app.MapGet("/api/modules", Ok<ModuleResponse[]> (IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var response = moduleCatalog.GetAll()
                    .Select(static module => new ModuleResponse(
                        module.Descriptor.Id,
                        module.Descriptor.DisplayName,
                        module.Descriptor.Kind,
                        module.Descriptor.Description,
                        module.PackageId,
                        module.PackageSourceKind,
                        module.AssemblyPath,
                        MapSettings(module.Descriptor.Settings),
                        MapFormats(module.Descriptor.Recommendation),
                        MapProtocols(module.Descriptor.Recommendation),
                        MapCapabilities(module.Descriptor.Recommendation),
                        module.SupportsPushTrigger,
                        module.SupportsConfirmation,
                        module.SupportsDataContract))
                    .ToArray();

                return TypedResults.Ok(response);
            })
            .WithName("GetModules")
            .WithSummary("List available modules")
            .WithDescription("Returns every registered input, orchestration augment, output, and transform module available to configured flows, including the package that currently supplies each module and the settings needed to configure it.")
            .WithTags("Modules")
            .Produces<ModuleResponse[]>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapGet("/api/module-packages", Ok<ModulePackageResponse[]> (IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = moduleCatalog.GetPackages()
                    .Select(ModulePackageResponse.From)
                    .ToArray();
                return TypedResults.Ok(response);
            })
            .WithName("GetModulePackages")
            .WithSummary("List runtime module packages")
            .WithDescription("Returns the runtime module packages that are currently loaded or managed by the service.")
            .WithTags("Modules")
            .Produces<ModulePackageResponse[]>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapGet("/api/module-packages/{packageId}", Results<Ok<ModulePackageResponse>, NotFound> (string packageId, IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var package = moduleCatalog.GetPackages()
                    .FirstOrDefault(candidate => string.Equals(candidate.Id, packageId, StringComparison.OrdinalIgnoreCase));

                return package is null
                    ? TypedResults.NotFound()
                    : TypedResults.Ok(ModulePackageResponse.From(package));
            })
            .WithName("GetModulePackageById")
            .WithSummary("Get a runtime module package")
            .WithDescription("Returns a single runtime module package by id.")
            .WithTags("Modules")
            .Produces<ModulePackageResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status404NotFound);

        app.MapPost("/api/module-packages", async Task<Created<ModulePackageResponse>> (CreateModulePackageRequest request, IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                var package = await moduleCatalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
                {
                    Id = request.Id,
                    AssemblyPath = request.AssemblyPath,
                    Enabled = request.Enabled
                }, cancellationToken).ConfigureAwait(false);

                return TypedResults.Created($"/api/module-packages/{package.Id}", ModulePackageResponse.From(package));
            })
            .WithName("CreateModulePackage")
            .WithSummary("Create a managed runtime module package")
            .WithDescription("Registers and loads a managed runtime plugin assembly without restarting the service.")
            .WithTags("Modules")
            .Produces<ModulePackageResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPut("/api/module-packages/{packageId}", async Task<Ok<ModulePackageResponse>> (string packageId, UpdateModulePackageRequest request, IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                if (!string.Equals(packageId, request.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("The package id in the route must match the payload.", nameof(packageId));
                }

                var package = await moduleCatalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
                {
                    Id = request.Id,
                    AssemblyPath = request.AssemblyPath,
                    Enabled = request.Enabled
                }, cancellationToken).ConfigureAwait(false);

                return TypedResults.Ok(ModulePackageResponse.From(package));
            })
            .WithName("UpdateModulePackage")
            .WithSummary("Update a managed runtime module package")
            .WithDescription("Updates the assembly path or enabled state for a managed runtime plugin package and reloads it in place.")
            .WithTags("Modules")
            .Produces<ModulePackageResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapPatch("/api/module-packages/{packageId}/enabled", async Task<Ok<ModulePackageResponse>> (string packageId, SetModulePackageEnabledRequest request, IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                var existing = moduleCatalog.GetPackages().FirstOrDefault(package => string.Equals(package.Id, packageId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException($"No module package with id '{packageId}' was found.");
                if (existing.SourceKind == RuntimePackageSourceKind.BuiltIn)
                {
                    throw new InvalidOperationException("Built-in packages cannot be loaded or unloaded.");
                }
                if (!request.Enabled && request.Confirmation != "UNLOAD PACKAGE")
                {
                    throw new ArgumentException("Confirm package unloading with UNLOAD PACKAGE. Dependent flows may stop working.");
                }
                var updated = await moduleCatalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
                {
                    Id = existing.Id,
                    AssemblyPath = existing.AssemblyPath,
                    Enabled = request.Enabled
                }, cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(ModulePackageResponse.From(updated));
            })
            .WithName("SetModulePackageEnabled")
            .WithSummary("Load or unload a plugin package while retaining its registration")
            .WithTags("Modules")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        app.MapPost("/api/module-packages/{packageId}/reload", async Task<Ok<ModulePackageResponse>> (string packageId, IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                var package = await moduleCatalog.ReloadPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
                return TypedResults.Ok(ModulePackageResponse.From(package));
            })
            .WithName("ReloadModulePackage")
            .WithSummary("Reload a runtime module package")
            .WithDescription("Reloads a runtime plugin package from disk without restarting the service.")
            .WithTags("Modules")
            .Produces<ModulePackageResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        app.MapDelete("/api/module-packages/{packageId}", async Task<NoContent> (string packageId, IModuleCatalog moduleCatalog, CancellationToken cancellationToken) =>
            {
                await moduleCatalog.RemoveManagedPackageAsync(packageId, cancellationToken).ConfigureAwait(false);
                return TypedResults.NoContent();
            })
            .WithName("DeleteModulePackage")
            .WithSummary("Delete a managed runtime module package")
            .WithDescription("Unloads a managed runtime plugin package and removes it from the runtime configuration store.")
            .WithTags("Modules")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return app;
    }

    private static IReadOnlyList<ModuleSettingResponse> MapSettings(IReadOnlyList<ModuleSettingDescriptor> settings)
    {
        return settings
            .Select(static setting => new ModuleSettingResponse(
                setting.Key,
                setting.Label,
                setting.Description,
                setting.IsRequired,
                setting.InputKind.ToString(),
                setting.DefaultValue,
                setting.Options?.Select(static option => new ModuleSettingOptionResponse(option.Value, option.Label)).ToArray() ?? []))
            .ToArray();
    }

    private static IReadOnlyList<string> MapFormats(ModuleRecommendationProfile? recommendation)
    {
        return recommendation?.SupportedFormats.Select(static format => format.ToString()).ToArray() ?? [];
    }

    private static IReadOnlyList<string> MapProtocols(ModuleRecommendationProfile? recommendation)
    {
        return recommendation?.Protocols.Select(static protocol => protocol.ToString()).ToArray() ?? [];
    }

    private static IReadOnlyList<string> MapCapabilities(ModuleRecommendationProfile? recommendation)
    {
        return recommendation?.Capabilities.Select(static capability => capability.ToString()).ToArray() ?? [];
    }
}
