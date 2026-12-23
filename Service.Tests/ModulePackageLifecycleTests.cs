using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mulse.Modules;
using Mulse.Modules.Security;
using Service;

namespace Service.Tests;

public sealed class ModulePackageLifecycleTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mulse-package-tests-" + Guid.NewGuid());
    private readonly List<WeakReference> _unloadingContexts = [];
    private readonly List<Service.Mapping.ModuleDataContractResponse> _retainedContracts = [];
    private readonly ServiceProvider _services = new ServiceCollection().AddLogging()
        .AddMulsePlatform(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), AppContext.BaseDirectory)
        .AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new FakeHostEnvironment())
        .AddSingleton<IRuntimeConfigurationStore>(new FakeRuntimeConfigurationStore(new RuntimeMulseState()))
        .BuildServiceProvider();

    private RuntimeConfigurationStore Store() => new(Options.Create(new MulseOptions
    {
        RuntimeStatePath = Path.Combine(_directory, "state.json"), PluginDirectories = ["plugins"]
    }), new FakeHostEnvironment { ContentRootPath = _directory }, NoOpRuntimeStatePayloadProtector.Instance);

    private ModuleCatalog Catalog(RuntimeConfigurationStore store) => new(_services, store,
        new FakeHostEnvironment { ContentRootPath = _directory }, TimeProvider.System, NullLogger<ModuleCatalog>.Instance);

    [Fact]
    public async Task BuiltInPackages_CannotBeOverwrittenOrDisabledAndStateRemainsUnchanged()
    {
        var store = Store();
        var catalog = Catalog(store);
        var builtin = catalog.GetPackages().First(package => package.SourceKind == RuntimePackageSourceKind.BuiltIn);
        foreach (var enabled in new[] { false, true })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
            {
                Id = builtin.Id, AssemblyPath = builtin.AssemblyPath, Enabled = enabled
            }, CancellationToken.None));
        }
        Assert.Empty(store.GetState().ManagedPackages);
        Assert.True(catalog.GetPackages().Single(package => package.Id == builtin.Id).IsLoaded);
    }

    [Fact]
    public async Task ProspectiveConfigPin_ProtectsReferencedPluginBeforeConfigIsSaved()
    {
        var token = TestContext.Current.CancellationToken;
        var pluginDirectory = Path.Combine(_directory, "plugins");
        Directory.CreateDirectory(pluginDirectory);
        var assemblyPath = Path.Combine(pluginDirectory, "Mulse.SamplePlugin.dll");
        File.Copy(typeof(Mulse.SamplePlugin.RegexReplaceTransformModule).Assembly.Location, assemblyPath);
        var store = Store();
        var catalog = Catalog(store);
        await catalog.UpsertManagedPackageAsync(new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = true }, token);
        var flow = new PipelineDefinition { Id = "draft", Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = "{{config:prospective}}" } }] };
        const string mapping = "{\"fields\":[{\"kind\":\"Transform\",\"targetPath\":\"/code\",\"transformModule\":\"regex-replace-transform\",\"transformInputs\":[{\"sourcePath\":\"/id\"}]}]}";
        var config = new Dictionary<string, string> { ["prospective"] = mapping };
        Assert.Null(store.TryGetConfigValue("prospective"));
        using (catalog.PinFlowModules(flow, config))
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(
                new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = false }, token));
            Assert.Contains("active module executions", error.Message);
        }
        await catalog.UpsertManagedPackageAsync(new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = false }, token);
        Assert.Throws<InvalidOperationException>(() => catalog.PinFlowModules(flow, config));
    }

    [Fact]
    public async Task DisabledPackage_StaysRegisteredAcrossSynchronizationAndRestart()
    {
        var store = Store();
        var catalog = Catalog(store);
        var result = await catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "offline", AssemblyPath = "C:\\missing\\offline.dll", Enabled = false
        }, CancellationToken.None);
        Assert.False(result.IsLoaded);
        await catalog.SynchronizeAsync(CancellationToken.None);
        var restartedStore = Store();
        var restartedCatalog = Catalog(restartedStore);
        await restartedCatalog.SynchronizeAsync(CancellationToken.None);
        Assert.False(restartedCatalog.GetPackages().Single(package => package.Id == "offline").IsLoaded);
        Assert.False(restartedStore.GetState().ManagedPackages.Single().Enabled);
    }

    [Fact]
    public async Task FailedLoad_DoesNotPersistEnabledRegistration()
    {
        var store = Store();
        var catalog = Catalog(store);
        await Assert.ThrowsAsync<ArgumentException>(() => catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "missing", AssemblyPath = "C:\\missing\\plugin.dll", Enabled = true
        }, CancellationToken.None));
        Assert.Empty(Store().GetState().ManagedPackages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_FailedPackageDisablesOnlyDependentFlowsAndCanRecover(bool corrupt)
    {
        var store = Store();
        var brokenPath = Path.Combine(_directory, "broken", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(brokenPath)!);
        if (corrupt) await File.WriteAllTextAsync(brokenPath, "not an assembly", TestContext.Current.CancellationToken);
        await store.UpsertManagedPackageAsync(new() { Id = "broken", AssemblyPath = brokenPath, Enabled = true }, TestContext.Current.CancellationToken);
        var healthyPath = Path.Combine(_directory, "healthy", "plugin.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(healthyPath)!);
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, healthyPath);
        await store.UpsertManagedPackageAsync(new() { Id = "healthy", AssemblyPath = healthyPath, Enabled = true }, TestContext.Current.CancellationToken);
        await store.UpsertFlowAsync(Flow("affected", "sample-text-batch-render", render: true), TestContext.Current.CancellationToken);
        await store.UpsertFlowAsync(Flow("healthy-flow", "lifecycle-test-fetch"), TestContext.Current.CancellationToken);
        await store.UpsertFlowAsync(Flow("built-in-flow", "file-system-fetch"), TestContext.Current.CancellationToken);
        await store.UpsertRetryStateAsync(new() { FlowId = "affected", ExecutionId = "pending", StageId = "render:0" }, TestContext.Current.CancellationToken);

        var catalog = Catalog(store);
        using var worker = new ModuleSynchronizationService(catalog, NullLogger<ModuleSynchronizationService>.Instance);
        await worker.StartingAsync(TestContext.Current.CancellationToken);

        var persisted = Store().GetState();
        var affected = Assert.Single(persisted.Pipelines, flow => flow.Id == "affected");
        Assert.False(affected.Enabled);
        Assert.All(persisted.Pipelines.Where(flow => flow.Id != affected.Id), flow => Assert.True(flow.Enabled));
        Assert.Equal("pending", Assert.Single(persisted.PendingRetries).ExecutionId);
        Assert.Equal(new[] { "Render: sample-text-batch-render" }, Service.Flows.FlowModuleDependencies.FindMissing(affected, catalog.GetAll()));
        var failed = Assert.Single(catalog.GetPackages(), package => package.Id == "broken");
        Assert.False(failed.IsLoaded);
        Assert.Contains(corrupt ? "dependencies" : "not found", Service.Models.ModulePackageResponse.From(failed).LoadFailure);
        Assert.True(Assert.Single(catalog.GetPackages(), package => package.Id == "healthy").IsLoaded);

        File.Copy(typeof(Mulse.SamplePlugin.SamplePluginInstaller).Assembly.Location, brokenPath, overwrite: true);
        await catalog.SynchronizeAsync(TestContext.Current.CancellationToken);
        var repaired = Assert.Single(catalog.GetPackages(), package => package.Id == "broken");
        Assert.True(repaired.IsLoaded);
        Assert.Null(repaired.LoadFailure);
        Assert.Empty(Service.Flows.FlowModuleDependencies.FindMissing(affected, catalog.GetAll()));
        Assert.False(Assert.Single(Store().GetState().Pipelines, flow => flow.Id == affected.Id).Enabled);

        // Unload the fixture assemblies before deleting their shadow copies on Windows.
        await store.DeleteFlowAsync(affected.Id, TestContext.Current.CancellationToken);
        await store.DeleteFlowAsync("healthy-flow", TestContext.Current.CancellationToken);
        await catalog.RemoveManagedPackageAsync("broken", TestContext.Current.CancellationToken);
        await catalog.RemoveManagedPackageAsync("healthy", TestContext.Current.CancellationToken);

        static PipelineDefinition Flow(string id, string module, bool render = false) => new()
        {
            Id = id,
            Fetches = [new() { Id = "fetch", Fetch = new() { Module = render ? "file-system-fetch" : module } }],
            Parses = [new() { Id = "parse", Parse = new() { Module = "json-parse" }, FetchNodeIds = ["fetch"] }],
            Deliveries = [new() { Render = new() { Module = render ? module : "json-render" } }]
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiscoveryDuringExecution_ListsOnlyCompatiblePackagesAsUnloaded(bool subdirectory)
    {
        var store = Store();
        var catalog = Catalog(store);
        await catalog.SynchronizeAsync(CancellationToken.None);
        var pluginDirectory = Path.Combine(_directory, "plugins");
        var packageDirectory = subdirectory ? Path.Combine(pluginDirectory, "fixture") : pluginDirectory;
        Directory.CreateDirectory(packageDirectory);
        var assemblyPath = Path.Combine(packageDirectory, "fixture.dll");
        await File.WriteAllTextAsync(assemblyPath, "incomplete upload", TestContext.Current.CancellationToken);
        File.Copy(typeof(NullLogger).Assembly.Location, Path.Combine(pluginDirectory, "ordinary-library.dll"));
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.DoesNotContain(catalog.GetPackages(), package => package.Id is "fixture" or "ordinary-library");
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, assemblyPath, overwrite: true);
        await catalog.SynchronizeAsync(CancellationToken.None);
        var discovered = Assert.Single(catalog.GetPackages(), package => package.Id == "fixture");
        Assert.False(discovered.IsLoaded);
        Assert.Equal(RuntimePackageSourceKind.AutoDiscovered, discovered.SourceKind);
        Assert.DoesNotContain(catalog.GetAll(), module => module.Descriptor.Id == "lifecycle-test-fetch");
        Assert.Empty(store.GetState().ManagedPackages);
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.False(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        var restarted = Catalog(Store());
        await restarted.SynchronizeAsync(CancellationToken.None);
        Assert.False(restarted.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        File.Delete(assemblyPath);
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.DoesNotContain(catalog.GetPackages(), package => package.Id == "fixture");
    }

    [Fact]
    public async Task Discovery_PrefersCurrentFrameworkAssemblyAndFallsBackToLegacy()
    {
        var packageDirectory = Path.Combine(_directory, "plugins", "fixture");
        var legacyAssemblyPath = Path.Combine(packageDirectory, "fixture.dll");
        var targetFrameworkAssemblyPath = Path.Combine(packageDirectory, "net11.0", "fixture.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(targetFrameworkAssemblyPath)!);
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, legacyAssemblyPath);
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, targetFrameworkAssemblyPath);

        var catalog = Catalog(Store());
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.Equal(targetFrameworkAssemblyPath, catalog.GetPackages().Single(package => package.Id == "fixture").AssemblyPath);

        File.Delete(targetFrameworkAssemblyPath);
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.Equal(legacyAssemblyPath, catalog.GetPackages().Single(package => package.Id == "fixture").AssemblyPath);
    }

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public async Task ManagedPackageUpsert_UsesCompatibleFrameworkAssemblyAndKeepsPersistedPath(string framework)
    {
        var packageDirectory = Path.Combine(_directory, "plugins", "fixture");
        var legacyAssemblyPath = Path.Combine(packageDirectory, "fixture.dll");
        var targetFrameworkAssemblyPath = Path.Combine(packageDirectory, framework, "fixture.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(targetFrameworkAssemblyPath)!);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", framework, "Mulse.SamplePlugin.dll"), targetFrameworkAssemblyPath);

        var store = Store();
        var catalog = Catalog(store);
        var package = await catalog.UpsertManagedPackageAsync(new()
        {
            Id = "fixture", AssemblyPath = legacyAssemblyPath, Enabled = true
        }, CancellationToken.None);
        Assert.Equal(targetFrameworkAssemblyPath, package.AssemblyPath);
        Assert.Equal(legacyAssemblyPath, store.GetState().ManagedPackages.Single().AssemblyPath);

        var restartedCatalog = Catalog(store);
        await restartedCatalog.SynchronizeAsync(CancellationToken.None);
        Assert.Equal(targetFrameworkAssemblyPath, restartedCatalog.GetPackages().Single(candidate => candidate.Id == "fixture").AssemblyPath);
        await restartedCatalog.UpsertManagedPackageAsync(new() { Id = "fixture", AssemblyPath = legacyAssemblyPath, Enabled = false }, CancellationToken.None);
        await catalog.UpsertManagedPackageAsync(new() { Id = "fixture", AssemblyPath = legacyAssemblyPath, Enabled = false }, CancellationToken.None);
    }

    [Fact]
    public async Task Discovery_SelectsNewestCompatibleFolderThenLegacy_IgnoringUnsupportedFolders()
    {
        var packageDirectory = Path.Combine(_directory, "plugins", "fixture");
        Directory.CreateDirectory(packageDirectory);
        var legacy = Path.Combine(packageDirectory, "fixture.dll");
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, legacy);
        foreach (var framework in new[] { "net7.0", "net8.0", "net9.0", "net10.0", "net11.0", "net12.0", "net48" })
        {
            var directory = Path.Combine(packageDirectory, framework);
            Directory.CreateDirectory(directory);
            File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, Path.Combine(directory, "fixture.dll"));
        }
        var catalog = Catalog(Store());
        foreach (var framework in new[] { "net11.0", "net10.0", "net9.0", "net8.0" })
        {
            await catalog.SynchronizeAsync(TestContext.Current.CancellationToken);
            var expected = Path.Combine(packageDirectory, framework, "fixture.dll");
            Assert.Equal(expected, catalog.GetPackages().Single(package => package.Id == "fixture").AssemblyPath);
            File.Delete(expected);
        }
        await catalog.SynchronizeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(legacy, catalog.GetPackages().Single(package => package.Id == "fixture").AssemblyPath);
    }

    [Theory]
    [InlineData(".NETCoreApp,Version=v12.0", false)]
    [InlineData(".NETCoreApp,Version=v12.0", true)]
    [InlineData(".NETCoreApp,Version=v07.0", false)]
    [InlineData(".NETStandard,Version=v2.0", false)]
    [InlineData(".NETFramework,Version=4.8", false)]
    public async Task UnsupportedAssemblyTarget_IsNotDiscoveredOrPersisted_EvenInCompatibleFolder(string target, bool compatibleFolder)
    {
        var directory = Path.Combine(_directory, "plugins", "fixture");
        if (compatibleFolder) directory = Path.Combine(directory, "net11.0");
        Directory.CreateDirectory(directory);
        var assemblyPath = Path.Combine(directory, "fixture.dll");
        var bytes = File.ReadAllBytes(typeof(Mulse.SamplePlugin.SamplePluginInstaller).Assembly.Location);
        var original = System.Text.Encoding.UTF8.GetBytes(".NETCoreApp,Version=v11.0");
        var replacement = System.Text.Encoding.UTF8.GetBytes(target);
        Assert.Equal(original.Length, replacement.Length);
        var offset = bytes.AsSpan().IndexOf(original);
        Assert.True(offset >= 0, "The fixture must contain its generated target framework metadata.");
        replacement.CopyTo(bytes, offset);
        await File.WriteAllBytesAsync(assemblyPath, bytes, TestContext.Current.CancellationToken);
        var store = Store();
        var catalog = Catalog(store);
        await catalog.SynchronizeAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain(catalog.GetPackages(), package => package.Id == "fixture");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(new()
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = true
        }, TestContext.Current.CancellationToken));
        var expected = target == ".NETCoreApp,Version=v12.0"
            ? "Module requires .NET 12.0"
            : $"Module target '{new System.Runtime.Versioning.FrameworkName(target).FullName}' is unsupported";
        Assert.Contains(expected, error.Message);
        Assert.Empty(Store().GetState().ManagedPackages);
        Assert.DoesNotContain(catalog.GetAll(), module => module.PackageId == "fixture");
    }

    [Fact]
    public async Task ManagedPackageUpsert_DoesNotRewriteCustomAssemblyPaths()
    {
        var customDirectory = Path.Combine(_directory, "user-supplied");
        var assemblyPath = Path.Combine(customDirectory, "fixture.dll");
        var adjacentTargetFrameworkAssemblyPath = Path.Combine(customDirectory, "net11.0", "fixture.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(adjacentTargetFrameworkAssemblyPath)!);
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, assemblyPath);
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, adjacentTargetFrameworkAssemblyPath);

        var store = Store();
        var catalog = Catalog(store);
        var package = await catalog.UpsertManagedPackageAsync(new()
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = true
        }, CancellationToken.None);
        Assert.Equal(assemblyPath, package.AssemblyPath);
        Assert.Equal(assemblyPath, store.GetState().ManagedPackages.Single().AssemblyPath);
        await catalog.UpsertManagedPackageAsync(new() { Id = "fixture", AssemblyPath = assemblyPath, Enabled = false }, CancellationToken.None);
    }

    [Fact]
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    public async Task ExcelPackage_IsDiscoveredUnloadedAndSuppliesWorkingParseAndRenderModules()
    {
        var pluginDirectory = Path.Combine(_directory, "plugins", "Mulse.Excel");
        Directory.CreateDirectory(pluginDirectory);
        var assemblyPath = Path.Combine(pluginDirectory, "Mulse.Excel.dll");
        File.Copy(typeof(Mulse.Excel.ExcelModuleInstaller).Assembly.Location, assemblyPath);
        var store = Store();
        var catalog = Catalog(store);
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.False(catalog.GetPackages().Single(package => package.Id == "Mulse.Excel").IsLoaded);
        await catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "Mulse.Excel", AssemblyPath = assemblyPath, Enabled = true
        }, CancellationToken.None);
        Assert.Equal(2, catalog.GetPackages().Single(package => package.Id == "Mulse.Excel").ModuleCount);
        var context = new FlowExecutionContext("excel", "test", DateTimeOffset.UtcNow);
        await using (var render = await catalog.LeaseRenderAsync("excel-render", CancellationToken.None))
        await using (var parse = await catalog.LeaseParseAsync("excel-parse", CancellationToken.None))
        {
            var loadContext = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(render.Module.GetType().Assembly)!;
            Assert.True(loadContext.IsCollectible);
            _unloadingContexts.Add(new WeakReference(loadContext, trackResurrection: true));
            Assert.Equal("Mulse.Excel", render.Entry.PackageId);
            var json = new IntegrationBatch([new("rows.json", BinaryData.FromString("[{\"Name\":\"Excel\"}]"), "application/json", new Dictionary<string, string>())]);
            var workbook = await render.Module.RenderAsync(context, json, new ModuleStepDefinition(), CancellationToken.None);
            var parsed = await parse.Module.ParseAsync(context, workbook, new ModuleStepDefinition(), CancellationToken.None);
            Assert.Equal("[{\"Name\":\"Excel\"}]", parsed.Payloads.Single().Content.ToString());
        }
        await catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "Mulse.Excel", AssemblyPath = assemblyPath, Enabled = false
        }, CancellationToken.None);
        Assert.DoesNotContain(catalog.GetAll(), module => module.PackageId == "Mulse.Excel");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExternalValueTransform_MapsThroughHostInvoker_Reloads_AndProtectsSavedDependencies(bool invoke)
        => await ExerciseExternalTransformAsync(invoke);

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public async Task CompiledTargetPlugin_InvokesSharedContracts_Reloads_AndUnloads(string framework)
        => await ExerciseExternalTransformAsync(true, framework);

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public async Task TypedMappingPlugin_DiscoversContractsMapsNestedValuesReloadsAndUnloadsWithoutMetadataRoots(string framework)
        => await ExerciseTypedMappingAsync(framework);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task ExerciseTypedMappingAsync(string framework)
    {
        var token = TestContext.Current.CancellationToken;
        var sourceDirectory = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", framework);
        var pluginDirectory = Path.Combine(_directory, "typed-plugin");
        Directory.CreateDirectory(pluginDirectory);
        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(pluginDirectory, Path.GetRelativePath(sourceDirectory, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!); File.Copy(file, destination);
        }
        var path = Path.Combine(pluginDirectory, "Mulse.SamplePlugin.dll");
        var store = Store(); var catalog = Catalog(store);
        await catalog.UpsertManagedPackageAsync(new() { Id = "typed-plugin", AssemblyPath = path, Enabled = true }, token);
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).AddSingleton<IModuleInvoker, ModuleInvoker>().BuildServiceProvider();
        var invoker = services.GetRequiredService<IModuleInvoker>();
        try
        {
            var entry = Assert.Single(catalog.GetAll(), module => module.Descriptor.Id == "sample-plugin-typed-map");
            Assert.True(entry.SupportsDataContract); Assert.Equal(ModuleKind.Transform, entry.Descriptor.Kind);
            var contract = await Service.Mapping.ModuleDataContractDiscovery.DescribeAsync(catalog, entry.Descriptor.Id, token);
            _retainedContracts.Add(contract);
            Assert.Equal("Object", contract.Contract.Input!.Kind); Assert.Equal("Object", contract.Contract.Output!.Kind);
            Assert.Contains(contract.Contract.Input.Properties, property => property.Name == "lines" && property.Shape.Kind == "Array");
            Assert.Contains(contract.Contract.Output.Properties, property => property.Name == "total" && property.Shape.Kind == "Number");
            RecordTransformContext(catalog);
            var mapping = System.Text.Json.JsonSerializer.Serialize(new Mulse.Modules.Mapping.ParsedDataMap
            {
                Fields = [new() { Kind = "Array", SourcePath = "/orders", TargetPath = "/rows", Fields = [new()
                {
                    SourcePath = "", TargetPath = "/summary", TransformChain = [new()
                    { Module = entry.Descriptor.Id, Settings = new() { [ModuleDataContracts.FingerprintSetting] = contract.Fingerprint } }]
                }] }]
            }, Mulse.Modules.Mapping.ParsedDataMapping.JsonOptions);
            const string input = """{"orders":[{"orderId":"A","lines":[{"sku":"X","quantity":2,"unitPrice":3.5}]},{"orderId":"B","lines":[{"sku":"Y","quantity":1,"unitPrice":4}]}]}""";
            var context = new FlowExecutionContext("typed-map", "execution", DateTimeOffset.UnixEpoch);
            var output = await Mulse.Modules.Mapping.ParsedDataMapping.MapAsync(mapping, input, "Json", token, invoker, context);
            using var json = System.Text.Json.JsonDocument.Parse(output);
            var rows = json.RootElement[0].GetProperty("rows");
            Assert.Equal(new[] { "A", "B" }, rows.EnumerateArray().Select(row => row.GetProperty("summary").GetProperty("orderId").GetString()));
            Assert.Equal(new[] { 7m, 4m }, rows.EnumerateArray().Select(row => row.GetProperty("summary").GetProperty("total").GetDecimal()));
            Task<ModulePackageInfo> reload;
            await using (var lease = await catalog.LeaseTransformAsync(entry.Descriptor.Id, token))
            {
                Assert.IsAssignableFrom<IModuleDataContractProvider>(lease.Module);
                var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(new() { Id = "typed-plugin", AssemblyPath = path, Enabled = false }, token));
                Assert.Contains("active module executions", blocked.Message);
                File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
                reload = catalog.ReloadPackageAsync("typed-plugin", token);
                Assert.False(reload.IsCompleted);
            }
            await reload.WaitAsync(token);
            var refreshed = await Service.Mapping.ModuleDataContractDiscovery.DescribeAsync(catalog, entry.Descriptor.Id, token);
            _retainedContracts.Add(refreshed);
            Assert.Equal(contract.Fingerprint, refreshed.Fingerprint);
            Assert.Equal(output, await Mulse.Modules.Mapping.ParsedDataMapping.MapAsync(mapping, input, "Json", token, invoker, context));
            RecordTransformContext(catalog);
            var invalid = mapping.Replace(contract.Fingerprint, new string('0', 64), StringComparison.Ordinal);
            var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => Mulse.Modules.Mapping.ParsedDataMapping.MapAsync(invalid, input, "Json", token, invoker, context));
            Assert.Contains("contract changed", changed.Message);
        }
        finally { await catalog.UpsertManagedPackageAsync(new() { Id = "typed-plugin", AssemblyPath = path, Enabled = false }, token); }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Service.Mapping.ModuleDataContractDiscovery.DescribeAsync(catalog, "sample-plugin-typed-map", token));
    }

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    public void CompiledOlderTargetPlugin_DoesNotDependOnUnsupportedDotNet11Packages(string framework)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", framework, "Mulse.SamplePlugin.deps.json");
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        var libraries = document.RootElement.GetProperty("libraries").EnumerateObject().Select(property => property.Name).ToArray();
        foreach (var package in new[] { "Microsoft.Extensions.Http", "Microsoft.Extensions.DependencyInjection", "System.Memory.Data" })
            Assert.Single(libraries, name => name.StartsWith(package + "/", StringComparison.OrdinalIgnoreCase));

        foreach (var entry in libraries.Where(name => name.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("Microsoft.Bcl.", StringComparison.OrdinalIgnoreCase)
                     || name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)))
            Assert.True(Version.Parse(entry[(entry.IndexOf('/') + 1)..]).Major <= 8, $"{framework} has an unsupported dependency: {entry}");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task ExerciseExternalTransformAsync(bool invoke, string? framework = null)
    {
        var pluginDirectory = Path.Combine(_directory, "plugins", "Mulse.SamplePlugin");
        Directory.CreateDirectory(pluginDirectory);
        var assemblyPath = Path.Combine(pluginDirectory, "Mulse.SamplePlugin.dll");
        if (framework is null)
            File.Copy(typeof(Mulse.SamplePlugin.RegexReplaceTransformModule).Assembly.Location, assemblyPath);
        else
        {
            var sourceDirectory = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", framework);
            foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
            {
                var destination = Path.Combine(pluginDirectory, Path.GetRelativePath(sourceDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(file, destination);
            }
        }
        var store = Store();
        var catalog = Catalog(store);
        await catalog.SynchronizeAsync(default);
        Assert.DoesNotContain(catalog.GetAll(), entry => entry.Descriptor.Id == "regex-replace-transform");
        await catalog.UpsertManagedPackageAsync(new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = true }, default);
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog)
            .AddSingleton<Mulse.Modules.Abstractions.IRenderModuleInvoker, Service.Modules.RenderModuleInvoker>()
            .AddSingleton<IModuleInvoker, Service.Modules.ModuleInvoker>().BuildServiceProvider();
        var invoker = services.GetRequiredService<IModuleInvoker>();
        const string mapping = """
            {"fields":[{"kind":"Transform","targetPath":"/code","transformModule":"regex-replace-transform",
            "transformSettings":{"pattern":"[^0-9]","replacement":""},"transformInputs":[{"sourcePath":"/id"}]}]}
            """;
        var context = new FlowExecutionContext("plugin-map", "test", DateTimeOffset.UtcNow);
        try
        {
            if (framework is not null)
            {
                await using var fetch = await catalog.LeaseFetchAsync("sample-plugin-typed-fetch", default);
                var assembly = fetch.Module.GetType().Assembly;
                var attribute = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>(assembly)!;
                Assert.Equal($".NETCoreApp,Version=v{framework[3..]}", attribute.FrameworkName);
                Assert.Same(typeof(TypedFetchModule<>).Assembly, fetch.Module.GetType().BaseType!.Assembly);
                var loadContext = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(assembly)!;
                Assert.DoesNotContain(loadContext.Assemblies, item => item.GetName().Name == "Mulse.Modules");
                var batch = await fetch.Module.FetchAsync(context, IntegrationBatch.Empty, new(), default);
                Assert.Equal(3, batch.Payloads.Count);
                using var first = System.Text.Json.JsonDocument.Parse(batch.Payloads[0].Content.ToString());
                Assert.Equal("sku-001", first.RootElement.GetProperty("id").GetString());
                Assert.Equal(9.99m, first.RootElement.GetProperty("price").GetDecimal());
            }
            if (invoke) Assert.Equal("[{\"code\":\"123\"}]", await Mulse.Modules.Mapping.ParsedDataMapping.MapAsync(mapping, "{\"id\":\"A-123\"}", "Json", default, invoker, context));
            RecordTransformContext(catalog);
            await store.UpsertFlowAsync(new() { Id = "plugin-map", Enabled = false,
                Augments = [new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = mapping } }] }, default);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(
                new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = false }, default));
            Assert.Contains("plugin-map", error.Message);
            if (invoke)
            {
                File.SetLastWriteTimeUtc(assemblyPath, File.GetLastWriteTimeUtc(assemblyPath).AddSeconds(2));
                await catalog.ReloadPackageAsync("Mulse.SamplePlugin", default);
                Assert.Equal("[{\"code\":\"45\"}]", await Mulse.Modules.Mapping.ParsedDataMapping.MapAsync(mapping, "{\"id\":\"B-45\"}", "Json", default, invoker, context));
                var dispatch = new Mulse.Modules.BuiltIn.Render.RenderDispatchModule(services.GetRequiredService<Mulse.Modules.Abstractions.IRenderModuleInvoker>());
                var rendered = await dispatch.RenderAsync(context, new([new("order.json",
                    BinaryData.FromString("{\"orderId\":\"O1\",\"lineCount\":1,\"total\":12,\"summarizedAtUtc\":\"2026-01-01T00:00:00Z\"}"),
                    "application/json", new Dictionary<string, string> { ["map"] = "receipt" })]), new()
                    {
                        Settings = new() { ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"receipt\",\"module\":\"sample-plugin-typed-render\"}]" }
                    }, default);
                Assert.Contains("Order: O1", rendered.Payloads.Single().GetText());
                var receipt = rendered.Payloads.Single();
                var combined = await dispatch.RenderAsync(context, new([receipt, receipt]), new() { Settings = new()
                {
                    ["metadataKey"] = "map", ["batchMode"] = "PerSelection",
                    ["casesJson"] = "[{\"value\":\"receipt\",\"module\":\"sample-text-batch-render\",\"settings\":{\"header\":\"H\",\"separator\":\"|\",\"trailer\":\"T\"}}]"
                } }, default);
                Assert.Equal("H" + receipt.GetText() + "|" + receipt.GetText() + "T", combined.Payloads.Single().GetText());
                Assert.Equal("2", combined.Payloads.Single().Metadata["batch.count"]);
                RecordTransformContext(catalog);
                await store.UpsertFlowAsync(new() { Id = "plugin-map", Enabled = false, Augments = [new()
                {
                    Module = "map-dispatch-augment", Settings = new() { ["metadataKey"] = "map", ["casesJson"] = "[{\"value\":\"receipt\",\"module\":\"sample-text-batch-render\"}]" }
                }] }, default);
                var rendererDependency = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(
                    new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = false }, default));
                Assert.Contains("plugin-map", rendererDependency.Message);
            }
        }
        finally
        {
            await store.DeleteFlowAsync("plugin-map", default);
            await catalog.UpsertManagedPackageAsync(new() { Id = "Mulse.SamplePlugin", AssemblyPath = assemblyPath, Enabled = false }, default);
        }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Mulse.Modules.Mapping.ParsedDataMapping.MapAsync(mapping, "{\"id\":\"C\"}", "Json", default, invoker, context));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void RecordTransformContext(IModuleCatalog catalog)
    {
        var lease = catalog.LeaseTransformAsync("regex-replace-transform", default).GetAwaiter().GetResult();
        try
        {
            var context = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(lease.Module.GetType().Assembly)!;
            Assert.True(context.IsCollectible);
            // A short weak reference can clear before finalization releases the loaded DLL.
            _unloadingContexts.Add(new WeakReference(context, trackResurrection: true));
        }
        finally { lease.DisposeAsync().GetAwaiter().GetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutoDiscoveredPackage_RejectsUseThenUnloadsDurablyAndCanBeLoadedAgain(bool enabledFlow)
        => await ExercisePackageLifecycleAsync(enabledFlow);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task ExercisePackageLifecycleAsync(bool enabledFlow)
    {
        var pluginDirectory = Path.Combine(_directory, "plugins");
        Directory.CreateDirectory(pluginDirectory);
        var assemblyPath = Path.Combine(pluginDirectory, "fixture.dll");
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, assemblyPath);
        var store = Store();
        var catalog = Catalog(store);
        await catalog.SynchronizeAsync(CancellationToken.None);
        Assert.False(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        Assert.DoesNotContain(catalog.GetAll(), module => module.Descriptor.Id == "lifecycle-test-fetch");
        await catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = true
        }, CancellationToken.None);
        Assert.True(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        Assert.Contains(catalog.GetAll(), module => module.Descriptor.Id == "lifecycle-test-fetch");
        var registration = new ManagedModulePackageDefinition { Id = "fixture", AssemblyPath = assemblyPath, Enabled = false };
        await store.UpsertFlowAsync(new PipelineDefinition
        {
            Id = "dependent-flow", Enabled = enabledFlow,
            Fetches = [new FetchNodeDefinition { Id = "f", Fetch = new ModuleStepDefinition { Module = "LIFECYCLE-TEST-FETCH" } }]
        }, CancellationToken.None);
        var referenced = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(registration, CancellationToken.None));
        Assert.Contains("dependent-flow", referenced.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RemoveManagedPackageAsync("fixture", CancellationToken.None));
        Assert.True(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        Assert.True(Store().GetState().ManagedPackages.Single().Enabled);
        using (catalog.PinFlowModules(store.GetState().Pipelines.Single()))
        {
            await store.DeleteFlowAsync("dependent-flow", CancellationToken.None);
            var running = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(registration, CancellationToken.None));
            Assert.Contains("active module executions", running.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RemoveManagedPackageAsync("fixture", CancellationToken.None));
        }
        using (var lockedState = new FileStream(Path.Combine(_directory, "state.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => catalog.UpsertManagedPackageAsync(registration, CancellationToken.None));
            Assert.Contains(catalog.GetAll(), module => module.Descriptor.Id == "lifecycle-test-fetch");
            Assert.True(store.GetState().ManagedPackages.Single().Enabled);
        }
        await using (var lease = await catalog.LeaseFetchAsync("lifecycle-test-fetch", CancellationToken.None))
        {
            _unloadingContexts.Add(new WeakReference(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(lease.Module.GetType().Assembly), trackResurrection: true));
            var active = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.UpsertManagedPackageAsync(registration, CancellationToken.None));
            Assert.Contains("active module executions", active.Message);
            await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RemoveManagedPackageAsync("fixture", CancellationToken.None));
            Assert.True(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
            Assert.True(Store().GetState().ManagedPackages.Single().Enabled);
        }
        Assert.False((await catalog.UpsertManagedPackageAsync(registration, CancellationToken.None)).IsLoaded);
        Assert.DoesNotContain(catalog.GetAll(), module => module.Descriptor.Id == "lifecycle-test-fetch");
        await catalog.SynchronizeAsync(CancellationToken.None);
        var restartedStore = Store();
        var restartedCatalog = Catalog(restartedStore);
        await restartedCatalog.SynchronizeAsync(CancellationToken.None);
        Assert.False(restartedCatalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        var loaded = await restartedCatalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = true
        }, CancellationToken.None);
        Assert.True(loaded.IsLoaded);
        Assert.True(Store().GetState().ManagedPackages.Single().Enabled);
        Assert.Contains(restartedCatalog.GetAll(), module => module.Descriptor.Id == "lifecycle-test-fetch");
        await restartedCatalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = false
        }, CancellationToken.None);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingSourceReceipts_BlockPackageUnloadEvenWithoutSavedFlowReference(bool checkpoint)
    {
        var pluginDirectory = Path.Combine(_directory, "plugins");
        Directory.CreateDirectory(pluginDirectory);
        var assemblyPath = Path.Combine(pluginDirectory, "fixture.dll");
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, assemblyPath);
        var store = Store();
        var catalog = Catalog(store);
        await catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = true
        }, CancellationToken.None);
        var receipt = new FetchProcessingReceipt("receipt", "fetch", new ModuleStepDefinition { Module = "lifecycle-test-fetch" }, new());
        if (checkpoint)
            await store.UpsertOrchestrationCheckpointAsync(new FlowOrchestrationCheckpoint
            {
                FlowId = "pending", CorrelationKey = "key", SourceReceipts = [receipt]
            }, CancellationToken.None);
        else
            await store.UpsertRetryStateAsync(new FlowRetryState
            {
                FlowId = "pending", ExecutionId = "execution", StageId = "source-outcome", SourceReceipts = [receipt]
            }, CancellationToken.None);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RemoveManagedPackageAsync("fixture", CancellationToken.None));
        Assert.Contains("pending source outcome receipts", error.Message);
        Assert.True(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        if (checkpoint) await store.DeleteOrchestrationCheckpointAsync("pending", "key", CancellationToken.None);
        else await store.DeleteAllRetryStateForExecutionAsync("pending", "execution", CancellationToken.None);
        await catalog.UpsertManagedPackageAsync(new ManagedModulePackageDefinition
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = false
        }, CancellationToken.None);
        Assert.False(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
    }

    [Fact]
    public async Task PendingRetryDefinition_BlocksPackageUnloadWithoutCurrentFlowReference()
    {
        var pluginDirectory = Path.Combine(_directory, "plugins");
        Directory.CreateDirectory(pluginDirectory);
        var assemblyPath = Path.Combine(pluginDirectory, "fixture.dll");
        File.Copy(typeof(LifecycleTestInstaller).Assembly.Location, assemblyPath);
        var store = Store();
        var catalog = Catalog(store);
        await catalog.UpsertManagedPackageAsync(new()
        {
            Id = "fixture", AssemblyPath = assemblyPath, Enabled = true
        }, TestContext.Current.CancellationToken);
        await store.UpsertRetryStateAsync(new()
        {
            FlowId = "pending", ExecutionId = "execution", StageId = "fetch:f",
            PipelineSnapshot = new()
            {
                Id = "pending", Fetches = [new() { Id = "f", Fetch = new() { Module = "lifecycle-test-fetch" } }]
            }
        }, TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RemoveManagedPackageAsync("fixture", TestContext.Current.CancellationToken));
        Assert.Contains("pending processing retry definitions", error.Message);
        Assert.True(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
        await store.DeleteAllRetryStateForExecutionAsync("pending", "execution", TestContext.Current.CancellationToken);
        await catalog.UpsertManagedPackageAsync(new() { Id = "fixture", AssemblyPath = assemblyPath, Enabled = false }, TestContext.Current.CancellationToken);
        Assert.False(catalog.GetPackages().Single(package => package.Id == "fixture").IsLoaded);
    }

    public void Dispose()
    {
        _services.Dispose();
        for (var attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (attempt > 0 && _unloadingContexts.All(context => !context.IsAlive)) break;
        }
        Assert.All(_unloadingContexts, context => Assert.False(context.IsAlive, "The unloaded plugin context is still rooted."));
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
        Assert.False(Directory.Exists(_directory));
    }
}

public sealed class LifecycleTestInstaller : Mulse.Modules.Abstractions.IModuleInstaller
{
    public void Install(Mulse.Modules.Abstractions.IModuleRegistryBuilder builder) => builder.AddFetch<LifecycleTestFetch>();
}

public sealed class LifecycleTestFetch : Mulse.Modules.Abstractions.IFetchModule
{
    public ModuleDescriptor Descriptor { get; } = new("lifecycle-test-fetch", "Lifecycle test", ModuleKind.Fetch, "Test-only plugin module.");

    public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken cancellationToken)
        => Task.FromResult(IntegrationBatch.Empty);
}

