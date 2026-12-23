using Mulse.Modules;

namespace Service.Modules;

public sealed record ModuleCatalogEntry(
    string PackageId,
    RuntimePackageSourceKind PackageSourceKind,
    string AssemblyPath,
    ModuleDescriptor Descriptor,
    bool SupportsPushTrigger = false,
    bool SupportsConfirmation = false,
    bool SupportsDataContract = false);
