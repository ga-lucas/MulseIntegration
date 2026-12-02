using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Mulse.Modules;

namespace Service.Modules;

public sealed class ModuleCatalog : IModuleCatalog
{
    private readonly object _syncRoot = new();
    private readonly IServiceProvider _serviceProvider;
    private readonly IRuntimeConfigurationStore _runtimeConfigurationStore;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ModuleCatalog> _logger;
    private readonly Dictionary<string, RegisteredPackage> _packagesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RegisteredModule> _modulesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (ModulePackageInfo Info, DateTime LastWriteTimeUtc)> _discoveredPackages = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _packageLoadFailures = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _synchronizationGate = new(1, 1);

    public ModuleCatalog(
        IServiceProvider serviceProvider,
        IRuntimeConfigurationStore runtimeConfigurationStore,
        IHostEnvironment environment,
        TimeProvider timeProvider,
        ILogger<ModuleCatalog> logger)
    {
        _serviceProvider = serviceProvider;
        _runtimeConfigurationStore = runtimeConfigurationStore;
        _environment = environment;
        _timeProvider = timeProvider;
        _logger = logger;

        var builtInAssemblyPath = GetBuiltInAssemblyPath(typeof(BuiltInModuleInstaller).Assembly);
        var builtInPackage = CreatePackageFromInstaller(
            packageId: "builtin.core",
            sourceKind: RuntimePackageSourceKind.BuiltIn,
            sourceAssemblyPath: builtInAssemblyPath,
            installerFactory: static () => [new BuiltInModuleInstaller()],
            loadContext: null,
            sourceFileLastWriteTimeUtc: File.Exists(builtInAssemblyPath)
                ? File.GetLastWriteTimeUtc(builtInAssemblyPath)
                : DateTime.UtcNow);

        // CompatibilityPack is wired in as a project-referenced built-in (like builtin.core above) rather
        // than a hot-loadable plugin, since it isn't expected to change independently of the host. It would
        // be straightforward to convert it to a hot-loadable plugin the same way Mulse.Hl7 and
        // Mulse.Dbms.SqlServer are (see those projects' <OutDir> and the plugins/ directory convention
        // below) if that's ever needed: remove the ProjectReference from Service.csproj, add an <OutDir>
        // pointing at Service/plugins/Mulse.CompatibilityPack/ to its csproj, and delete this registration.
        var compatibilityAssemblyPath = GetBuiltInAssemblyPath(typeof(Mulse.CompatibilityPack.CompatibilityPackInstaller).Assembly);
        var compatibilityPackage = CreatePackageFromInstaller(
            packageId: "builtin.compatibility",
            sourceKind: RuntimePackageSourceKind.BuiltIn,
            sourceAssemblyPath: compatibilityAssemblyPath,
            installerFactory: static () => [new Mulse.CompatibilityPack.CompatibilityPackInstaller()],
            loadContext: null,
            sourceFileLastWriteTimeUtc: File.Exists(compatibilityAssemblyPath)
                ? File.GetLastWriteTimeUtc(compatibilityAssemblyPath)
                : DateTime.UtcNow);

        AddOrReplacePackage(builtInPackage, replaceExisting: true, previousPackage: out _);
        AddOrReplacePackage(compatibilityPackage, replaceExisting: true, previousPackage: out _);

        // Mulse.Hl7 and Mulse.Dbms.SqlServer are NOT project-referenced by Service; they build directly into
        // Service/plugins/<AssemblyName>/ (see their csproj <OutDir>) and are picked up by the auto-discovery
        // pass in SynchronizeAsync -> DiscoverAutoPackages. New packages are listed unloaded until an
        // operator loads them. Activation uses a collectible AssemblyLoadContext, allowing later unload
        // or reload without restarting the host, unlike the built-in packages registered above.
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Bundled assemblies have no location; the executable identifies their built-in package.")]
    private static string GetBuiltInAssemblyPath(Assembly assembly) => ResolveBuiltInAssemblyPath(assembly.Location, Environment.ProcessPath);

    internal static string ResolveBuiltInAssemblyPath(string assemblyLocation, string? processPath) =>
        string.IsNullOrEmpty(assemblyLocation)
            ? processPath ?? throw new InvalidOperationException("The bundled application path is unavailable.")
            : assemblyLocation;

    public IReadOnlyList<ModuleCatalogEntry> GetAll()
    {
        lock (_syncRoot)
        {
            var disabled = _runtimeConfigurationStore.GetState().ManagedPackages.Where(package => !package.Enabled)
                .Select(package => package.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return _modulesById.Values
                .Where(module => !module.Package.IsUnloading && !disabled.Contains(module.Package.Id))
                .Select(static module => module.Entry)
                .OrderBy(static entry => entry.Descriptor.Kind)
                .ThenBy(static entry => entry.Descriptor.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public IReadOnlyList<ModulePackageInfo> GetPackages()
    {
        lock (_syncRoot)
        {
            var loadedPackages = _packagesById.Values
                .Select(static package => package.ToInfo())
                .ToArray();
            var loadedIds = loadedPackages.Select(static package => package.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var managedPackages = _runtimeConfigurationStore.GetState().ManagedPackages;
            var unloadedManagedPackages = managedPackages
                .Where(package => !loadedIds.Contains(package.Id))
                .Select(static package => new ModulePackageInfo(
                    package.Id,
                    package.AssemblyPath,
                    RuntimePackageSourceKind.Managed,
                    false,
                    DateTimeOffset.MinValue,
                    0));

            var registeredIds = managedPackages.Select(package => package.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var discoveredPackages = _discoveredPackages.Values.Select(candidate => candidate.Info)
                .Where(package => !loadedIds.Contains(package.Id) && !registeredIds.Contains(package.Id));
            return loadedPackages
                .Concat(unloadedManagedPackages)
                .Concat(discoveredPackages)
                .Select(package => package with { LoadFailure = _packageLoadFailures.GetValueOrDefault(package.Id) })
                .OrderBy(static package => package.SourceKind)
                .ThenBy(static package => package.Id, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    public ValueTask<ModuleLease<IFetchModule>> LeaseFetchAsync(string moduleId, CancellationToken cancellationToken)
    {
        return LeaseAsync<IFetchModule>(moduleId, ModuleKind.Fetch, cancellationToken);
    }

    public ValueTask<ModuleLease<IParseModule>> LeaseParseAsync(string moduleId, CancellationToken cancellationToken)
    {
        return LeaseAsync<IParseModule>(moduleId, ModuleKind.Parse, cancellationToken);
    }

    public ValueTask<ModuleLease<IOrchestrationAugmentModule>> LeaseOrchestrationAugmentAsync(string moduleId, CancellationToken cancellationToken)
    {
        return LeaseAsync<IOrchestrationAugmentModule>(moduleId, ModuleKind.OrchestrationAugment, cancellationToken);
    }

    public ValueTask<ModuleLease<IRenderModule>> LeaseRenderAsync(string moduleId, CancellationToken cancellationToken)
    {
        return LeaseAsync<IRenderModule>(moduleId, ModuleKind.Render, cancellationToken);
    }

    public ValueTask<ModuleLease<IDeliverModule>> LeaseDeliverAsync(string moduleId, CancellationToken cancellationToken)
    {
        return LeaseAsync<IDeliverModule>(moduleId, ModuleKind.Deliver, cancellationToken);
    }

    public ValueTask<ModuleLease<ITransformModule>> LeaseTransformAsync(string moduleId, CancellationToken cancellationToken)
    {
        return LeaseAsync<ITransformModule>(moduleId, ModuleKind.Transform, cancellationToken);
    }

    public IDisposable PinFlowModules(PipelineDefinition flow)
    {
        lock (_syncRoot)
        {
            var configValues = _runtimeConfigurationStore.GetState().ConfigValues;
            if (flow.Enabled) FlowModuleDependencies.EnsureAvailable(flow, GetAll(), configValues);
            var packages = FlowModuleDependencies.References(flow, configValues)
                .Select(reference => _modulesById.GetValueOrDefault(reference.Id)?.Package)
                .OfType<RegisteredPackage>().Where(package => !package.IsUnloading).Distinct().ToArray();
            foreach (var package in packages) package.ActiveLeaseCount++;
            return new ModuleUsageLease(() =>
            {
                foreach (var package in packages) ReleaseLease(package);
            });
        }
    }

    public async Task SynchronizeAsync(CancellationToken cancellationToken)
    {
        await _synchronizationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var runtimeState = _runtimeConfigurationStore.GetState();

            foreach (var managedPackage in runtimeState.ManagedPackages)
            {
                if (!managedPackage.Enabled)
                {
                    await UnloadPackageIfExistsAsync(managedPackage.Id, cancellationToken).ConfigureAwait(false);
                    ClearPackageLoadFailure(managedPackage.Id);
                    continue;
                }

                try
                {
                    var assemblyPath = ResolveManagedAssemblyPath(managedPackage, runtimeState.PluginDirectories);
                    await LoadOrReloadPackageAsync(managedPackage.Id, assemblyPath, RuntimePackageSourceKind.Managed, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    RecordPackageLoadFailure(managedPackage.Id, exception);
                }
            }

            var managedPackageIds = runtimeState.ManagedPackages.Select(static package => package.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var staleManagedPackageId in GetPackages()
                .Where(static package => package.SourceKind == RuntimePackageSourceKind.Managed)
                .Select(static package => package.Id)
                .Where(packageId => !managedPackageIds.Contains(packageId))
                .ToArray())
            {
                await UnloadPackageIfExistsAsync(staleManagedPackageId, cancellationToken).ConfigureAwait(false);
            }

            var autoDiscoveredPackages = DiscoverAutoPackages(runtimeState.PluginDirectories);
            foreach (var autoPackage in autoDiscoveredPackages)
            {
                if (managedPackageIds.Contains(autoPackage.Id))
                {
                    continue;
                }

                try
                {
                    if (TryGetPackage(autoPackage.Id) is not null)
                    {
                        await LoadOrReloadPackageAsync(autoPackage.Id, autoPackage.AssemblyPath, RuntimePackageSourceKind.AutoDiscovered, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        DiscoverUnloadedPackage(autoPackage);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    lock (_syncRoot) _discoveredPackages.Remove(autoPackage.Id);
                    _logger.LogWarning(exception, "Skipping auto-discovered package {PackageId} at {AssemblyPath}: it is not a compatible module package.", autoPackage.Id, autoPackage.AssemblyPath);
                }
            }

            var discoveredIds = autoDiscoveredPackages.Select(static package => package.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            lock (_syncRoot)
            {
                foreach (var staleId in _discoveredPackages.Keys.Where(id => !discoveredIds.Contains(id)).ToArray())
                    _discoveredPackages.Remove(staleId);
            }

            foreach (var staleAutoPackageId in GetPackages()
                .Where(static package => package.SourceKind == RuntimePackageSourceKind.AutoDiscovered)
                .Select(static package => package.Id)
                .Where(packageId => !discoveredIds.Contains(packageId))
                .ToArray())
            {
                await UnloadPackageIfExistsAsync(staleAutoPackageId, cancellationToken).ConfigureAwait(false);
            }

            lock (_syncRoot)
                foreach (var staleId in _packageLoadFailures.Keys.Where(id => !managedPackageIds.Contains(id)).ToArray())
                    _packageLoadFailures.Remove(staleId);

            var disabled = await _runtimeConfigurationStore.DisableFlowsWithMissingModulesAsync(GetAll(), cancellationToken).ConfigureAwait(false);
            foreach (var flowId in disabled)
                _logger.LogWarning("Disabled flow {FlowId} because one or more module dependencies are unavailable.", flowId);
        }
        finally
        {
            _synchronizationGate.Release();
        }
    }

    private void RecordPackageLoadFailure(string packageId, Exception exception)
    {
        var reason = exception is ArgumentException { ParamName: "assemblyPath" }
            ? "The plugin assembly was not found. Restore the package files or correct the assembly path."
            : "Check that the package targets a supported .NET version and that its dependencies are installed. See the Service log for details.";
        lock (_syncRoot)
        {
            if (_packageLoadFailures.GetValueOrDefault(packageId) == reason) return;
            _packageLoadFailures[packageId] = reason;
        }
        _logger.LogWarning(exception, "Module package {PackageId} could not be loaded or updated.", packageId);
    }

    private void ClearPackageLoadFailure(string packageId)
    {
        lock (_syncRoot) _packageLoadFailures.Remove(packageId);
    }

    public async Task<ModulePackageInfo> UpsertManagedPackageAsync(ManagedModulePackageDefinition package, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(package.Id))
        {
            throw new ArgumentException("Package id is required.", nameof(package));
        }

        if (string.IsNullOrWhiteSpace(package.AssemblyPath))
        {
            throw new ArgumentException("Assembly path is required.", nameof(package));
        }

        await _synchronizationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryGetPackage(package.Id)?.SourceKind == RuntimePackageSourceKind.BuiltIn)
            {
                throw new InvalidOperationException("Built-in packages cannot be changed or unloaded.");
            }
            if (package.Enabled)
            {
                var pluginDirectories = _runtimeConfigurationStore.GetState().PluginDirectories;
                var assemblyPath = ResolveManagedAssemblyPath(package, pluginDirectories);
                await LoadOrReloadPackageAsync(package.Id, assemblyPath, RuntimePackageSourceKind.Managed, cancellationToken).ConfigureAwait(false);
                await _runtimeConfigurationStore.UpsertManagedPackageAsync(package, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await ChangeAndUnloadAsync(package.Id,
                    () => _runtimeConfigurationStore.UpsertManagedPackageAsync(package, cancellationToken), cancellationToken).ConfigureAwait(false);
                ClearPackageLoadFailure(package.Id);
            }
            return GetPackages().First(packageInfo => string.Equals(packageInfo.Id, package.Id, StringComparison.OrdinalIgnoreCase));
        }
        finally { _synchronizationGate.Release(); }
    }

    public async Task<ModulePackageInfo> ReloadPackageAsync(string packageId, CancellationToken cancellationToken)
    {
        await _synchronizationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var package = GetRegisteredPackage(packageId);
            if (package.SourceKind == RuntimePackageSourceKind.BuiltIn)
            {
                throw new InvalidOperationException("Built-in packages cannot be reloaded.");
            }

            await LoadOrReloadPackageAsync(package.Id, package.SourceAssemblyPath, package.SourceKind, cancellationToken).ConfigureAwait(false);
            return GetPackages().First(packageInfo => string.Equals(packageInfo.Id, package.Id, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _synchronizationGate.Release();
        }
    }

    public async Task RemoveManagedPackageAsync(string packageId, CancellationToken cancellationToken)
    {
        await _synchronizationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ChangeAndUnloadAsync(packageId,
                () => _runtimeConfigurationStore.DeleteManagedPackageAsync(packageId, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _synchronizationGate.Release(); }
    }

    private async Task ChangeAndUnloadAsync(string packageId, Func<Task> persist, CancellationToken cancellationToken)
    {
        var package = PreparePackageUnload(packageId);
        try
        {
            await persist().ConfigureAwait(false);
            await UnloadPackageIfExistsAsync(packageId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_syncRoot)
            {
                if (package is not null && _packagesById.TryGetValue(packageId, out var current) && ReferenceEquals(package, current))
                    package.IsUnloading = false;
            }
        }
    }

    private RegisteredPackage? PreparePackageUnload(string packageId)
    {
        lock (_syncRoot)
        {
            if (!_packagesById.TryGetValue(packageId, out var package)) return null;
            if (package.SourceKind == RuntimePackageSourceKind.BuiltIn)
                throw new InvalidOperationException("Built-in packages cannot be changed or unloaded.");
            var state = _runtimeConfigurationStore.GetState();
            var dependentFlows = state.Pipelines
                .Where(flow => FlowModuleDependencies.References(flow, state.ConfigValues).Any(reference => package.Modules.ContainsKey(reference.Id)))
                .Select(flow => flow.Id).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            if (dependentFlows.Length > 0)
                throw new InvalidOperationException($"Package '{packageId}' is used by saved flows: {string.Join(", ", dependentFlows)}. Remove or replace these references (including disabled flows) before unloading or removing the package.");
            if (state.PendingRetries.Any(retry => retry.PipelineSnapshot is { } snapshot
                && FlowModuleDependencies.References(snapshot).Any(reference => package.Modules.ContainsKey(reference.Id))))
                throw new InvalidOperationException($"Package '{packageId}' is required by pending processing retry definitions. Complete those executions before unloading or removing it.");
            var pendingSources = state.PendingRetries.SelectMany(retry => retry.SourceReceipts)
                .Concat(state.OrchestrationCheckpoints.SelectMany(checkpoint => checkpoint.SourceReceipts));
            if (pendingSources.Any(receipt => package.Modules.ContainsKey(receipt.Step.Module)))
                throw new InvalidOperationException($"Package '{packageId}' is required by pending source outcome receipts. Complete or explicitly discard those executions/checkpoints before unloading or removing it.");
            if (package.ActiveLeaseCount > 0)
                throw new InvalidOperationException($"Package '{packageId}' is in use by active module executions. Wait for them to finish before unloading or removing it.");
            package.IsUnloading = true;
            return package;
        }
    }

    private async ValueTask<ModuleLease<TModule>> LeaseAsync<TModule>(string moduleId, ModuleKind kind, CancellationToken cancellationToken) where TModule : class, IModule
    {
        cancellationToken.ThrowIfCancellationRequested();

        RegisteredModule moduleState;
        lock (_syncRoot)
        {
            if (!_modulesById.TryGetValue(moduleId, out moduleState!))
            {
                throw new KeyNotFoundException($"No {kind} module with id '{moduleId}' is registered.");
            }

            if (moduleState.Entry.Descriptor.Kind != kind)
            {
                throw new InvalidOperationException($"Module '{moduleId}' is not a {kind} module.");
            }
            if (moduleState.Package.IsUnloading)
                throw new InvalidOperationException($"Package '{moduleState.Package.Id}' is unloading. Its modules are not available.");

            moduleState.Package.ActiveLeaseCount++;
        }

        try
        {
            var provider = moduleState.ImplementationType.IsCollectible ? new PluginServiceProvider(_serviceProvider) : _serviceProvider;
            var instance = (TModule)ActivatorUtilities.CreateInstance(provider, moduleState.ImplementationType);
            return new ModuleLease<TModule>(instance, moduleState.Entry, async () =>
            {
                await DisposeModuleAsync(instance).ConfigureAwait(false);
                ReleaseLease(moduleState.Package);
            });
        }
        catch
        {
            ReleaseLease(moduleState.Package);
            throw;
        }
    }

    private RegisteredPackage GetRegisteredPackage(string packageId)
    {
        lock (_syncRoot)
        {
            if (_packagesById.TryGetValue(packageId, out var package))
            {
                return package;
            }
        }

        throw new KeyNotFoundException($"No module package with id '{packageId}' is registered.");
    }

    private string ResolveManagedAssemblyPath(ManagedModulePackageDefinition package, IEnumerable<string> pluginDirectories)
    {
        var fullAssemblyPath = Path.GetFullPath(Path.IsPathRooted(package.AssemblyPath)
            ? package.AssemblyPath
            : Path.Combine(_environment.ContentRootPath, package.AssemblyPath));
        if (!string.Equals(Path.GetFileNameWithoutExtension(fullAssemblyPath), package.Id, StringComparison.OrdinalIgnoreCase))
        {
            return package.AssemblyPath;
        }

        var packageDirectory = Path.GetDirectoryName(fullAssemblyPath);
        if (packageDirectory is null || !string.Equals(Path.GetFileName(packageDirectory), package.Id, StringComparison.OrdinalIgnoreCase))
        {
            return package.AssemblyPath;
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var configuredDirectory in pluginDirectories.Where(static directory => !string.IsNullOrWhiteSpace(directory)))
        {
            var fullDirectory = Path.GetFullPath(Path.IsPathRooted(configuredDirectory)
                ? configuredDirectory
                : Path.Combine(_environment.ContentRootPath, configuredDirectory));
            var expectedPackageDirectory = Path.GetFullPath(Path.Combine(fullDirectory, package.Id));
            if (string.Equals(packageDirectory, expectedPackageDirectory, pathComparison))
            {
                return TryGetTargetFrameworkAssemblyPath(packageDirectory, package.Id) ?? package.AssemblyPath;
            }
        }

        return package.AssemblyPath;
    }

    private static string? TryGetTargetFrameworkAssemblyPath(string packageDirectory, string packageId)
    {
        var targetFrameworkName = typeof(ModuleCatalog).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
        if (string.IsNullOrWhiteSpace(targetFrameworkName))
        {
            return null;
        }

        var targetFramework = new FrameworkName(targetFrameworkName);
        if (!string.Equals(targetFramework.Identifier, ".NETCoreApp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        for (var major = targetFramework.Version.Major; major >= 8; major--)
        {
            var targetFrameworkDirectory = $"net{major}.0";
            var assemblyPath = Path.Combine(packageDirectory, targetFrameworkDirectory, packageId + ".dll");
            if (File.Exists(assemblyPath)) return assemblyPath;
        }
        return null;
    }

    private IReadOnlyList<ManagedModulePackageDefinition> DiscoverAutoPackages(IEnumerable<string> pluginDirectories)
    {
        var discoveredPackages = new Dictionary<string, ManagedModulePackageDefinition>(StringComparer.OrdinalIgnoreCase);

        foreach (var configuredDirectory in pluginDirectories.Where(static directory => !string.IsNullOrWhiteSpace(directory)))
        {
            var fullDirectory = Path.GetFullPath(Path.IsPathRooted(configuredDirectory)
                ? configuredDirectory
                : Path.Combine(_environment.ContentRootPath, configuredDirectory));

            if (!Directory.Exists(fullDirectory))
            {
                continue;
            }

            // Each immediate subdirectory is treated as one plugin package, whose main assembly is expected
            // to share the subdirectory's name - this matches every module project's <OutDir> convention
            // (e.g. plugins/Mulse.Hl7/Mulse.Hl7.dll, plugins/Mulse.Dbms.SqlServer/Mulse.Dbms.SqlServer.dll).
            // Scoping discovery this way (rather than scanning every *.dll recursively) avoids misidentifying
            // a plugin's own copied dependency assemblies (Dapper.dll, Microsoft.Data.SqlClient.dll, etc.) as
            // separate packages in their own right.
            foreach (var pluginDirectory in Directory.EnumerateDirectories(fullDirectory))
            {
                var packageId = Path.GetFileName(pluginDirectory);
                if (string.Equals(packageId, "Mulse.Modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var mainAssemblyPath = TryGetTargetFrameworkAssemblyPath(pluginDirectory, packageId)
                    ?? Path.Combine(pluginDirectory, packageId + ".dll");
                if (!File.Exists(mainAssemblyPath))
                {
                    continue;
                }

                discoveredPackages.TryAdd(packageId, new ManagedModulePackageDefinition
                {
                    Id = packageId,
                    AssemblyPath = mainAssemblyPath,
                    Enabled = false
                });
            }

            // Also support a bare .dll dropped directly under the configured directory (no subfolder),
            // preserving the original flat-file discovery behavior for that layout.
            foreach (var assemblyPath in Directory.EnumerateFiles(fullDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
            {
                var packageId = Path.GetFileNameWithoutExtension(assemblyPath);
                if (string.Equals(packageId, "Mulse.Modules", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                discoveredPackages.TryAdd(packageId, new ManagedModulePackageDefinition
                {
                    Id = packageId,
                    AssemblyPath = assemblyPath,
                    Enabled = false
                });
            }
        }

        return discoveredPackages.Values.ToArray();
    }

    private void DiscoverUnloadedPackage(ManagedModulePackageDefinition candidate)
    {
        var lastWriteTimeUtc = File.GetLastWriteTimeUtc(candidate.AssemblyPath);
        lock (_syncRoot)
        {
            if (_discoveredPackages.TryGetValue(candidate.Id, out var existing)
                && existing.Info.AssemblyPath == candidate.AssemblyPath && existing.LastWriteTimeUtc == lastWriteTimeUtc)
                return;
        }

        var shadowPath = ShadowCopyAssembly(candidate.Id, candidate.AssemblyPath);
        PluginCompatibility.EnsureSupported(shadowPath);
        var context = new PluginLoadContext(shadowPath);
        try
        {
            var assembly = context.LoadFromAssemblyPath(shadowPath);
            if (!assembly.GetTypes().Any(type => type is { IsAbstract: false, IsInterface: false }
                && typeof(IModuleInstaller).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null))
                throw new InvalidOperationException("The assembly has no compatible public parameterless module installer.");
        }
        finally { context.Unload(); }

        lock (_syncRoot)
        {
            _discoveredPackages[candidate.Id] = (new ModulePackageInfo(candidate.Id, candidate.AssemblyPath,
                RuntimePackageSourceKind.AutoDiscovered, false, DateTimeOffset.MinValue, 0), lastWriteTimeUtc);
        }
    }

    private async Task LoadOrReloadPackageAsync(string packageId, string assemblyPath, RuntimePackageSourceKind sourceKind, CancellationToken cancellationToken)
    {
        var fullAssemblyPath = Path.GetFullPath(Path.IsPathRooted(assemblyPath)
            ? assemblyPath
            : Path.Combine(_environment.ContentRootPath, assemblyPath));

        if (!File.Exists(fullAssemblyPath))
        {
            throw new ArgumentException($"Plugin assembly '{fullAssemblyPath}' was not found.", nameof(assemblyPath));
        }

        var sourceLastWriteTimeUtc = File.GetLastWriteTimeUtc(fullAssemblyPath);
        var existingPackage = TryGetPackage(packageId);
        if (existingPackage is not null
            && string.Equals(existingPackage.SourceAssemblyPath, fullAssemblyPath, StringComparison.OrdinalIgnoreCase)
            && existingPackage.SourceKind == sourceKind
            && existingPackage.SourceFileLastWriteTimeUtc == sourceLastWriteTimeUtc)
        {
            ClearPackageLoadFailure(packageId);
            return;
        }

        var package = CreatePackageFromAssembly(packageId, sourceKind, fullAssemblyPath, sourceLastWriteTimeUtc);
        RegisteredPackage? previousPackage;
        try
        {
            AddOrReplacePackage(package, replaceExisting: true, out previousPackage);
        }
        catch
        {
            package.LoadContext?.Unload();
            throw;
        }

        if (previousPackage is not null)
        {
            await UnloadPackageAsync(previousPackage, cancellationToken).ConfigureAwait(false);
        }

        ClearPackageLoadFailure(packageId);
        _logger.LogInformation("Loaded module package {PackageId} from {AssemblyPath}.", packageId, fullAssemblyPath);
    }

    private RegisteredPackage? TryGetPackage(string packageId)
    {
        lock (_syncRoot)
        {
            _packagesById.TryGetValue(packageId, out var package);
            return package;
        }
    }

    private void AddOrReplacePackage(RegisteredPackage package, bool replaceExisting, out RegisteredPackage? previousPackage)
    {
        lock (_syncRoot)
        {
            previousPackage = null;
            if (_packagesById.TryGetValue(package.Id, out var existingPackage))
            {
                if (!replaceExisting)
                {
                    throw new InvalidOperationException($"Package '{package.Id}' is already loaded.");
                }

                previousPackage = existingPackage;
            }

            foreach (var module in package.Modules.Values)
            {
                if (_modulesById.TryGetValue(module.Entry.Descriptor.Id, out var existingModule)
                    && !string.Equals(existingModule.Package.Id, package.Id, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Module id '{module.Entry.Descriptor.Id}' is already provided by package '{existingModule.Package.Id}'.");
                }
            }

            if (previousPackage is not null)
            {
                foreach (var moduleId in previousPackage.Modules.Keys)
                {
                    _modulesById.Remove(moduleId);
                }
            }

            _packagesById[package.Id] = package;
            foreach (var module in package.Modules)
            {
                _modulesById[module.Key] = module.Value;
            }
        }
    }

    private RegisteredPackage CreatePackageFromAssembly(string packageId, RuntimePackageSourceKind sourceKind, string sourceAssemblyPath, DateTime sourceFileLastWriteTimeUtc)
    {
        var shadowAssemblyPath = ShadowCopyAssembly(packageId, sourceAssemblyPath);
        PluginCompatibility.EnsureSupported(shadowAssemblyPath);
        var loadContext = new PluginLoadContext(shadowAssemblyPath);
        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(shadowAssemblyPath);
            return CreatePackageFromInstaller(
                packageId,
                sourceKind,
                sourceAssemblyPath,
                () => CreateInstallersFromAssembly(assembly),
                loadContext,
                sourceFileLastWriteTimeUtc);
        }
        catch
        {
            loadContext.Unload();
            throw;
        }
    }

    private RegisteredPackage CreatePackageFromInstaller(
        string packageId,
        RuntimePackageSourceKind sourceKind,
        string sourceAssemblyPath,
        Func<IReadOnlyList<IModuleInstaller>> installerFactory,
        PluginLoadContext? loadContext,
        DateTime sourceFileLastWriteTimeUtc)
    {
        var builder = new ModuleRegistryBuilder();
        foreach (var installer in installerFactory())
        {
            installer.Install(builder);
        }

        var package = new RegisteredPackage(
            packageId,
            sourceKind,
            sourceAssemblyPath,
            _timeProvider.GetUtcNow(),
            sourceFileLastWriteTimeUtc,
            loadContext);

        foreach (var registration in builder.Registrations)
        {
            var provider = registration.ImplementationType.IsCollectible ? new PluginServiceProvider(_serviceProvider) : _serviceProvider;
            var module = (IModule)ActivatorUtilities.CreateInstance(provider, registration.ImplementationType);
            try
            {
                if (module.Descriptor.Kind != registration.Kind)
                {
                    throw new InvalidOperationException($"Module '{registration.ImplementationType.FullName}' declared descriptor kind '{module.Descriptor.Kind}' but was registered as '{registration.Kind}'.");
                }

                var entry = new ModuleCatalogEntry(
                    packageId,
                    sourceKind,
                    sourceAssemblyPath,
                    module.Descriptor,
                    module is IPushTriggeredFetchModule,
                    module is IConfirmedDeliveryModule { IsConfirmationAvailable: true });

                package.Modules.Add(entry.Descriptor.Id, new RegisteredModule(entry, registration.ImplementationType, package));
            }
            finally
            {
                DisposeModuleAsync(module).GetAwaiter().GetResult();
            }
        }

        return package;
    }

    private static IReadOnlyList<IModuleInstaller> CreateInstallersFromAssembly(Assembly assembly)
    {
        return assembly.GetTypes()
            .Where(type => type is { IsAbstract: false, IsInterface: false }
                && typeof(IModuleInstaller).IsAssignableFrom(type))
            .OrderBy(static type => type.FullName, StringComparer.Ordinal)
            .Select(type => (IModuleInstaller)(Activator.CreateInstance(type)
                ?? throw new InvalidOperationException($"Unable to instantiate module installer '{type.FullName}'.")))
            .ToArray();
    }

    private string ShadowCopyAssembly(string packageId, string sourceAssemblyPath)
    {
        var sourceDirectory = Path.GetDirectoryName(sourceAssemblyPath)
            ?? throw new InvalidOperationException($"Assembly path '{sourceAssemblyPath}' does not have a parent directory.");
        var shadowDirectory = Path.Combine(_environment.ContentRootPath, "Runtime", "PluginCache", packageId, Guid.CreateVersion7().ToString());
        Directory.CreateDirectory(shadowDirectory);

        foreach (var filePath in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var targetPath = Path.Combine(shadowDirectory, Path.GetFileName(filePath));
            File.Copy(filePath, targetPath, overwrite: true);
        }

        return Path.Combine(shadowDirectory, Path.GetFileName(sourceAssemblyPath));
    }

    private async Task UnloadPackageIfExistsAsync(string packageId, CancellationToken cancellationToken)
    {
        RegisteredPackage? package;
        lock (_syncRoot)
        {
            if (!_packagesById.TryGetValue(packageId, out package))
            {
                return;
            }

            if (package.SourceKind == RuntimePackageSourceKind.BuiltIn)
            {
                throw new InvalidOperationException("Built-in packages cannot be unloaded.");
            }
            if (package.ActiveLeaseCount > 0)
                throw new InvalidOperationException($"Package '{packageId}' is in use by active module executions. Unloading must wait until they finish.");

            _packagesById.Remove(packageId);
            foreach (var moduleId in package.Modules.Keys)
            {
                _modulesById.Remove(moduleId);
            }
        }

        await UnloadPackageAsync(package, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Unloaded module package {PackageId}.", packageId);
    }

    private async Task UnloadPackageAsync(RegisteredPackage package, CancellationToken cancellationToken)
    {
        Task waitForLeasesTask;
        lock (_syncRoot)
        {
            package.IsUnloading = true;
            waitForLeasesTask = package.ActiveLeaseCount == 0 ? Task.CompletedTask : package.WhenIdle.Task;
        }

        await CompleteUnloadAsync().WaitAsync(cancellationToken).ConfigureAwait(false);

        async Task CompleteUnloadAsync()
        {
            await waitForLeasesTask.ConfigureAwait(false);
            package.LoadContext?.Unload();
        }
    }

    private void ReleaseLease(RegisteredPackage package)
    {
        lock (_syncRoot)
        {
            package.ActiveLeaseCount--;
            if (package.ActiveLeaseCount == 0 && package.IsUnloading)
            {
                package.WhenIdle.TrySetResult();
            }
        }
    }

    private static async ValueTask DisposeModuleAsync(object module)
    {
        switch (module)
        {
            case IAsyncDisposable asyncDisposable:
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                break;
            case IDisposable disposable:
                disposable.Dispose();
                break;
        }
    }

    private sealed class RegisteredPackage
    {
        public RegisteredPackage(
            string id,
            RuntimePackageSourceKind sourceKind,
            string sourceAssemblyPath,
            DateTimeOffset lastLoadedAt,
            DateTime sourceFileLastWriteTimeUtc,
            PluginLoadContext? loadContext)
        {
            Id = id;
            SourceKind = sourceKind;
            SourceAssemblyPath = sourceAssemblyPath;
            LastLoadedAt = lastLoadedAt;
            SourceFileLastWriteTimeUtc = sourceFileLastWriteTimeUtc;
            LoadContext = loadContext;
        }

        public string Id { get; }

        public RuntimePackageSourceKind SourceKind { get; }

        public string SourceAssemblyPath { get; }

        public DateTimeOffset LastLoadedAt { get; }

        public DateTime SourceFileLastWriteTimeUtc { get; }

        public PluginLoadContext? LoadContext { get; }

        public Dictionary<string, RegisteredModule> Modules { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int ActiveLeaseCount { get; set; }

        public bool IsUnloading { get; set; }

        public TaskCompletionSource WhenIdle { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ModulePackageInfo ToInfo() => new(Id, SourceAssemblyPath, SourceKind, true, LastLoadedAt, Modules.Count);
    }

    private sealed record RegisteredModule(ModuleCatalogEntry Entry, Type ImplementationType, RegisteredPackage Package);
}
