using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.DependencyInjection;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;

namespace Mulse.FlowWorker;

internal sealed class WorkerModuleHost : IAsyncDisposable
{
    private readonly Dictionary<string, LoadedPackage> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string PackageId, string Generation)> _loadedGenerations = [];
    private readonly Dictionary<string, string> _executionPackages = new(StringComparer.OrdinalIgnoreCase);
    private readonly IServiceProvider _services = new ServiceCollection().AddLogging().AddSingleton(TimeProvider.System).BuildServiceProvider();

    public async Task LoadParsePackageAsync(string packageId, string generation, string assemblyPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        ArgumentException.ThrowIfNullOrWhiteSpace(generation);
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyPath);
        if (!Path.IsPathFullyQualified(assemblyPath) || !File.Exists(assemblyPath))
            throw new InvalidDataException("The package assembly path must identify an existing absolute file.");
        if (!string.Equals(Path.GetFileNameWithoutExtension(assemblyPath), packageId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The package ID must match the package assembly name.");
        var generationKey = (packageId.ToUpperInvariant(), generation);
        if (_loadedGenerations.Contains(generationKey))
            throw new InvalidOperationException("A package generation cannot be loaded more than once in a worker.");
        if (_executionPackages.ContainsKey(packageId))
            throw new InvalidOperationException("A package used by the assigned execution cannot be replaced in this worker.");

        var loadContext = new WorkerPluginLoadContext(assemblyPath);
        var modules = new Dictionary<(ModuleKind Kind, string Id), IModule>();
        var augmentTypes = new List<Type>();
        var fetchTypes = new List<Type>();
        try
        {
            var assembly = loadContext.LoadFromAssemblyPath(assemblyPath);
            foreach (var installerType in assembly.GetTypes()
                .Where(type => type is { IsAbstract: false, IsInterface: false } && typeof(IModuleInstaller).IsAssignableFrom(type))
                .OrderBy(type => type.FullName, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var installer = (IModuleInstaller)(Activator.CreateInstance(installerType)
                    ?? throw new InvalidOperationException($"Unable to instantiate module installer '{installerType.FullName}'."));
                var registrations = new WorkerModuleRegistryBuilder();
                installer.Install(registrations);
                foreach (var (kind, registration) in registrations.Modules)
                {
                    if (kind == ModuleKind.OrchestrationAugment)
                    {
                        augmentTypes.Add(registration);
                        continue;
                    }
                    if (kind == ModuleKind.Fetch)
                    {
                        fetchTypes.Add(registration);
                        continue;
                    }
                    var module = (IModule)ActivatorUtilities.CreateInstance(_services, registration);
                    try
                    {
                        if (module.Descriptor.Kind != kind || string.IsNullOrWhiteSpace(module.Descriptor.Id))
                            throw new InvalidOperationException($"Module '{registration.FullName}' declared an invalid descriptor.");
                        if (!modules.TryAdd((kind, module.Descriptor.Id.ToUpperInvariant()), module))
                            throw new InvalidOperationException($"Package '{packageId}' registered duplicate {kind} module '{module.Descriptor.Id}'.");
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                    {
                        await DisposeModulesAsync([module], exception).ConfigureAwait(false);
                        throw;
                    }
                }
            }

            if (modules.Count == 0 && augmentTypes.Count == 0 && fetchTypes.Count == 0) throw new InvalidDataException($"Package '{packageId}' does not register any supported modules.");
            cancellationToken.ThrowIfCancellationRequested();
            var replacement = new LoadedPackage(generation, loadContext, modules, augmentTypes, fetchTypes);
            if (_packages.Remove(packageId, out var previous)) await previous.DisposeAsync().ConfigureAwait(false);
            _packages[packageId] = replacement;
            _loadedGenerations.Add(generationKey);
            modules = [];
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            try { await DisposeModulesAsync(modules.Values, exception).ConfigureAwait(false); }
            finally { loadContext.Unload(); }
            throw;
        }
    }

    public async Task<IntegrationBatch> InvokeAsync(ModuleKind kind, string packageId, string generation, string moduleId,
        FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step, bool pinForExecution, CancellationToken cancellationToken)
    {
        if (!_packages.TryGetValue(packageId, out var package) || package.Generation != generation
            || (_executionPackages.TryGetValue(packageId, out var pinned) && pinned != generation))
            throw new WorkerModuleGenerationException();
        if (pinForExecution) _executionPackages.TryAdd(packageId, generation);
        if (kind == ModuleKind.OrchestrationAugment) await package.ActivateAugmentsAsync(_services, cancellationToken).ConfigureAwait(false);
        if (kind == ModuleKind.Fetch) await package.ActivateFetchesAsync(_services, cancellationToken).ConfigureAwait(false);
        if (!package.Modules.TryGetValue((kind, moduleId.ToUpperInvariant()), out var module))
            throw new InvalidDataException($"{kind} module '{moduleId}' is not registered by package '{packageId}'.");
        if (kind == ModuleKind.Fetch && module is IFetchOutcomeModule) throw new WorkerFetchOutcomeUnsupportedException();
        return await (kind switch
        {
            ModuleKind.Fetch => ((IFetchModule)module).FetchAsync(context, batch, step, cancellationToken),
            ModuleKind.Parse => ((IParseModule)module).ParseAsync(context, batch, step, cancellationToken),
            ModuleKind.OrchestrationAugment => ((IOrchestrationAugmentModule)module).AugmentAsync(context, batch, step, cancellationToken),
            ModuleKind.Render => ((IRenderModule)module).RenderAsync(context, batch, step, cancellationToken),
            _ => throw new InvalidOperationException("Unsupported worker module kind.")
        }).ConfigureAwait(false);
    }

    public IDeliverModule PrepareDelivery(string packageId, string generation, string moduleId, bool pinForExecution)
    {
        if (!_packages.TryGetValue(packageId, out var package) || package.Generation != generation
            || (_executionPackages.TryGetValue(packageId, out var pinned) && pinned != generation))
            throw new WorkerModuleGenerationException();
        if (pinForExecution) _executionPackages.TryAdd(packageId, generation);
        if (!package.Modules.TryGetValue((ModuleKind.Deliver, moduleId.ToUpperInvariant()), out var module)
            || module is not IDeliverModule deliver)
            throw new InvalidDataException($"Deliver module '{moduleId}' is not registered by package '{packageId}'.");
        if (deliver is IRequestResponseDeliverModule or IConfirmedDeliveryModule)
            throw new WorkerDeliveryUnsupportedException("Response-capturing and confirmed deliveries are not supported by this worker stage.");
        return deliver;
    }

    public Task InvokeDeliveryAsync(IDeliverModule module, FlowExecutionContext context, IntegrationBatch batch,
        ModuleStepDefinition step, CancellationToken cancellationToken)
        => module.DeliverAsync(context, batch, step, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        List<Exception> failures = [];
        foreach (var package in _packages.Values)
        {
            try { await package.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException) { failures.Add(exception); }
        }
        _packages.Clear();
        try { if (_services is IDisposable disposable) disposable.Dispose(); }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException) { failures.Add(exception); }
        if (failures.Count > 0) throw new WorkerModuleCleanupException(failures);
    }

    private static async ValueTask DisposeModulesAsync(IEnumerable<IModule> modules, Exception? original = null)
    {
        List<Exception> failures = [];
        foreach (var module in modules)
        {
            try
            {
                if (module is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                else if (module is IDisposable disposable) disposable.Dispose();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException) { failures.Add(exception); }
        }
        if (failures.Count > 0)
        {
            if (original is not null) failures.Insert(0, original);
            throw new WorkerModuleCleanupException(failures);
        }
    }

    private sealed class LoadedPackage(string generation, WorkerPluginLoadContext loadContext,
        Dictionary<(ModuleKind Kind, string Id), IModule> modules, List<Type> augmentTypes, List<Type> fetchTypes)
    {
        public string Generation { get; } = generation;
        public Dictionary<(ModuleKind Kind, string Id), IModule> Modules { get; } = modules;
        private bool _augmentsActivated;
        private bool _fetchesActivated;

        public async Task ActivateFetchesAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            if (_fetchesActivated) return;
            await ActivateAsync(fetchTypes, ModuleKind.Fetch, services, cancellationToken).ConfigureAwait(false);
            _fetchesActivated = true;
        }

        public async Task ActivateAugmentsAsync(IServiceProvider services, CancellationToken cancellationToken)
        {
            if (_augmentsActivated) return;
            await ActivateAsync(augmentTypes, ModuleKind.OrchestrationAugment, services, cancellationToken).ConfigureAwait(false);
            _augmentsActivated = true;
        }

        private async Task ActivateAsync(IEnumerable<Type> types, ModuleKind kind, IServiceProvider services, CancellationToken cancellationToken)
        {
            var activated = new Dictionary<(ModuleKind Kind, string Id), IModule>();
            try
            {
                foreach (var type in types)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var module = (IModule)ActivatorUtilities.CreateInstance(services, type);
                    try
                    {
                        if (module.Descriptor.Kind != kind || string.IsNullOrWhiteSpace(module.Descriptor.Id)
                            || !activated.TryAdd((kind, module.Descriptor.Id.ToUpperInvariant()), module))
                            throw new InvalidOperationException($"{kind} module '{type.FullName}' has an invalid or duplicate descriptor.");
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
                    {
                        await DisposeModulesAsync([module], exception).ConfigureAwait(false);
                        throw;
                    }
                }
                foreach (var (key, module) in activated) Modules.Add(key, module);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
            {
                await DisposeModulesAsync(activated.Values, exception).ConfigureAwait(false);
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            try { await DisposeModulesAsync(Modules.Values).ConfigureAwait(false); }
            finally
            {
                Modules.Clear();
                loadContext.Unload();
            }
        }
    }
}

internal sealed class WorkerModuleCleanupException(IEnumerable<Exception> failures)
    : AggregateException("Worker plugin cleanup failed; the worker cannot be reused.", failures);

internal sealed class WorkerModuleGenerationException : InvalidOperationException
{
    public WorkerModuleGenerationException() : base("The requested package generation is not loaded.") { }
}

internal sealed class WorkerFetchOutcomeUnsupportedException : NotSupportedException
{
    public WorkerFetchOutcomeUnsupportedException() : base("Fetch outcome callbacks are not supported by this worker protocol.") { }
}

internal sealed class WorkerDeliveryUnsupportedException(string message) : NotSupportedException(message)
{
}

internal sealed class WorkerModuleRegistryBuilder : IModuleRegistryBuilder
{
    public List<(ModuleKind Kind, Type Type)> Modules { get; } = [];

    public void AddFetch<TModule>() where TModule : class, IFetchModule => Modules.Add((ModuleKind.Fetch, typeof(TModule)));
    public void AddParse<TModule>() where TModule : class, IParseModule => Modules.Add((ModuleKind.Parse, typeof(TModule)));
    public void AddOrchestrationAugment<TModule>() where TModule : class, IOrchestrationAugmentModule => Modules.Add((ModuleKind.OrchestrationAugment, typeof(TModule)));
    public void AddRender<TModule>() where TModule : class, IRenderModule => Modules.Add((ModuleKind.Render, typeof(TModule)));
    public void AddDeliver<TModule>() where TModule : class, IDeliverModule => Modules.Add((ModuleKind.Deliver, typeof(TModule)));
    public void AddTransform<TModule>() where TModule : class, ITransformModule { }
}

internal sealed class WorkerPluginLoadContext : AssemblyLoadContext
{
    private readonly AssemblyDependencyResolver _resolver;

    public WorkerPluginLoadContext(string assemblyPath) : base(isCollectible: true) => _resolver = new AssemblyDependencyResolver(assemblyPath);

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        var binaryDataAssembly = typeof(BinaryData).Assembly;
        if (string.Equals(binaryDataAssembly.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
        {
            var actualVersion = binaryDataAssembly.GetName().Version;
            if (assemblyName.Version is { } requested && actualVersion is { } actual && requested > actual)
                throw new FileLoadException("The worker's BinaryData contract assembly is older than the plugin requires.");
            return binaryDataAssembly;
        }
        var shared = Default.Assemblies.FirstOrDefault(assembly =>
            string.Equals(assembly.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
        if (shared is not null) return shared;
        var path = _resolver.ResolveAssemblyToPath(assemblyName);
        return path is null ? null : LoadFromAssemblyPath(path);
    }

    protected override nint LoadUnmanagedDll(string unmanagedDllName)
    {
        var path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
        return path is null ? 0 : LoadUnmanagedDllFromPath(path);
    }
}
