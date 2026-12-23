using Mulse.Modules;
using Service.Modules;

namespace Service.Mapping;

public sealed record ModuleDataContractResponse(string ModuleId, string PackageId, string Fingerprint, ModuleDataContract Contract);

public static class ModuleDataContractDiscovery
{
    public static Task<ModuleDataContractResponse> DescribeAsync(IModuleCatalog catalog, string moduleId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var entry = catalog.GetAll().FirstOrDefault(module => string.Equals(module.Descriptor.Id, moduleId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Module '{moduleId}' is not available. Load its package or refresh the catalog.");
        return entry.Descriptor.Kind switch
        {
            ModuleKind.Fetch => DescribeLeaseAsync(catalog.LeaseFetchAsync(moduleId, cancellationToken), cancellationToken),
            ModuleKind.Parse => DescribeLeaseAsync(catalog.LeaseParseAsync(moduleId, cancellationToken), cancellationToken),
            ModuleKind.OrchestrationAugment => DescribeLeaseAsync(catalog.LeaseOrchestrationAugmentAsync(moduleId, cancellationToken), cancellationToken),
            ModuleKind.Render => DescribeLeaseAsync(catalog.LeaseRenderAsync(moduleId, cancellationToken), cancellationToken),
            ModuleKind.Deliver => DescribeLeaseAsync(catalog.LeaseDeliverAsync(moduleId, cancellationToken), cancellationToken),
            ModuleKind.Transform => DescribeLeaseAsync(catalog.LeaseTransformAsync(moduleId, cancellationToken), cancellationToken),
            _ => throw new NotSupportedException($"Module '{moduleId}' does not expose a supported data contract.")
        };
    }

    private static async Task<ModuleDataContractResponse> DescribeLeaseAsync<T>(ValueTask<ModuleLease<T>> pendingLease,
        CancellationToken cancellationToken) where T : class, IModule
    {
        await using var lease = await pendingLease.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (lease.Module is not IModuleDataContractProvider provider)
            throw new NotSupportedException($"Module '{lease.Entry.Descriptor.Id}' does not declare JSON data contracts. Existing modules can opt in without changing their module kind.");
        var original = provider.DescribeDataContract();
        if (original.Version != 1) throw new NotSupportedException("Unsupported module data-contract version.");
        var count = 0;
        var contract = new ModuleDataContract(1, Copy(original.Input, 0, ref count), Copy(original.Output, 0, ref count));
        cancellationToken.ThrowIfCancellationRequested();
        return new(lease.Entry.Descriptor.Id, lease.Entry.PackageId, ModuleDataContracts.Fingerprint(contract), contract);
    }

    private static ModuleDataShape? Copy(ModuleDataShape? shape, int depth, ref int count)
    {
        if (shape is null) return null;
        if (depth > ModuleDataContracts.MaxDepth + 1 || ++count > 2 * (ModuleDataContracts.MaxProperties + 1)
            || shape.Properties is null || shape.Properties.Count > ModuleDataContracts.MaxProperties
            || shape.Reason?.Length > 8192 || shape.Kind is not ("Object" or "Array" or "Dictionary" or "String" or "Boolean" or "Integer" or "Number" or "Unknown"))
            throw new InvalidOperationException("The module returned an invalid or oversized JSON data contract.");
        if ((shape.Kind is "Array" or "Dictionary") ? shape.Item is null || shape.Properties.Count > 0
            : shape.Item is not null || shape.Kind != "Object" && shape.Properties.Count > 0)
            throw new InvalidOperationException("The module returned an inconsistent JSON data contract.");
        if (shape.Kind == "Unknown" && string.IsNullOrWhiteSpace(shape.Reason))
            throw new InvalidOperationException("An unknown module shape requires an explicit reason.");
        var properties = new List<ModuleDataProperty>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in shape.Properties)
        {
            if (property is null || property.Name is null || property.Name.Length > 4096 || property.Shape is null || !names.Add(property.Name))
                throw new InvalidOperationException("The module returned an invalid or duplicate JSON property contract.");
            properties.Add(new(property.Name, property.Required, Copy(property.Shape, depth + 1, ref count)!));
        }
        return new(shape.Kind, shape.Nullable, properties.ToArray(), Copy(shape.Item, depth + 1, ref count), shape.Reason);
    }

    public static void MapModuleDataContractEndpoints(this WebApplication app)
    {
        app.MapGet("/api/modules/{moduleId}/data-contract", async (string moduleId, IModuleCatalog catalog, HttpResponse response, CancellationToken token) =>
        {
            response.Headers.CacheControl = "no-store";
            try { return Results.Ok(await DescribeAsync(catalog, moduleId, token)); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
            { return Results.Problem(statusCode: 400, title: "Unable to inspect module data contract", detail: ex.Message); }
        }).WithTags("Modules").WithSummary("Inspect the currently installed module's declared JSON shapes using its normal package lease")
            .WithDescription("Returns serialization metadata, not sample values. Does not invoke mapping functions, fetches or deliveries. Loaded plugins remain trusted in-process code; metadata discovery is not sandboxing.")
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status400BadRequest);
    }
}
