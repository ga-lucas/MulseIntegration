using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mulse.Modules.Mapping;
using Service;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingPluginScaffoldTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mulse-generated-map-" + Guid.NewGuid().ToString("N"));
    private readonly List<WeakReference> _contexts = [];
    private readonly List<ModuleDataContractResponse> _metadata = [];

    [Fact]
    public void SourcePreservesJsonNamesWithoutSampleValuesAndReportsUnknownSampleShapes()
    {
        var response = MappingPluginScaffold.Generate(new("""{"a/b":"PRIVATE-SAMPLE-VALUE","a-b":1,"a b":true,"":"value","class":null,"InputData":[],"nested":{"id":2},"items":[null,{"sku":"X"},{"sku":"Y"}]}""", "Custom.Namespace", "CustomMap", "custom-map"), TestContext.Current.CancellationToken);
        Assert.Contains("TypedTransformModule<InputData, OutputData>", response.Source);
        Assert.Contains("JsonPropertyName(\"a/b\")", response.Source);
        Assert.Contains("JsonPropertyName(\"\")", response.Source);
        Assert.Contains("MappingJsonContext.Default.Options", response.Source);
        Assert.Contains("builder.AddTransform<@CustomMap>()", response.Source);
        Assert.DoesNotContain("PRIVATE-SAMPLE-VALUE", response.Source);
        Assert.Contains(response.Warnings, warning => warning.Contains("optional and nullable", StringComparison.Ordinal));
        Assert.Contains(response.Warnings, warning => warning.Contains("JsonNode?", StringComparison.Ordinal));
        using var buffer = new MemoryStream(Convert.FromBase64String(response.ArchiveBase64));
        using var archive = new ZipArchive(buffer);
        Assert.Equal(new[] { "CustomMap.cs", "CustomMap.csproj", "README.txt" }, archive.Entries.Select(entry => entry.FullName));
        using var reader = new StreamReader(archive.Entries[0].Open());
        Assert.Equal(response.Source, reader.ReadToEnd());
    }

    [Theory]
    [InlineData("[{},{}]")]
    [InlineData("null")]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"items\":[{\"a\":1},{\"b\":2}]}")]
    [InlineData("{\"items\":[1,\"x\"]}")]
    [InlineData("{\"items\":[[1,2],[3,\"bad\"]]}")]
    public void AmbiguousOrInvalidSamplesRequireReviewInsteadOfSilentTypeGuessing(string sample)
        => Assert.Throws<ArgumentException>(() => MappingPluginScaffold.Generate(new(sample, "Custom", "CustomMap", "custom-map"), TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("Bad.Namespace;", "CustomMap", "custom-map")]
    [InlineData("Custom", "InputData", "custom-map")]
    [InlineData("Custom", "NestedData1", "custom-map")]
    [InlineData("Custom", "CustomMap", "../bad")]
    public void InvalidGeneratedIdentifiersAreRejected(string ns, string className, string module)
        => Assert.Throws<ArgumentException>(() => MappingPluginScaffold.Generate(new("{}", ns, className, module), TestContext.Current.CancellationToken));

    [Fact]
    public async Task GeneratedStarterCompilesInstallsMapsReloadsAndRejectsChangedReviewedContract()
        => await ExerciseGeneratedStarterAsync();

    [Fact]
    public async Task ReflectionBackedContractInspectionDoesNotRunMappingOrRootItsCollectiblePackage()
        => await ExerciseReflectionInspectionAsync();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task ExerciseReflectionInspectionAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var generated = MappingPluginScaffold.Generate(new("""{"id":"A"}""", "Custom.Namespace", "CustomMap", "custom-map"), token);
        generated = generated with { Source = generated.Source.Replace("protected override JsonSerializerOptions SerializerOptions => MappingJsonContext.Default.Options;", "protected override JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web);", StringComparison.Ordinal)
            .Replace("cancellationToken.ThrowIfCancellationRequested();", "throw new InvalidOperationException(\"Discovery must not invoke this mapping.\");", StringComparison.Ordinal) };
        var path = await CompileAsync(generated, token);
        var (services, catalog) = CreateCatalog(); using var container = services;
        await catalog.UpsertManagedPackageAsync(new() { Id = "generated-map", AssemblyPath = path, Enabled = true }, token);
        try
        {
            var metadata = await ModuleDataContractDiscovery.DescribeAsync(catalog, "custom-map", token);
            _metadata.Add(metadata); RecordContext(catalog);
            Assert.Equal("Unknown", metadata.Contract.Output!.Kind);
            Assert.Contains("source-generated", metadata.Contract.Output.Reason); Assert.Empty(metadata.Contract.Output.Properties);
            Assert.Equal("Unknown", metadata.Contract.Input!.Kind);
        }
        finally { await catalog.UpsertManagedPackageAsync(new() { Id = "generated-map", AssemblyPath = path, Enabled = false }, token); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task ExerciseGeneratedStarterAsync()
    {
        var token = TestContext.Current.CancellationToken;
        const string sample = """{"id":"not-in-generated-source","A":1,"a":2,"a/b":2,"a b":true,"a-b":false,"":null,"class":3,"InputData":[],"nested":{"id":1},"lines":[{"sku":"A","count":1}]}""";
        var generated = MappingPluginScaffold.Generate(new(sample, "Custom.Namespace", "CustomMap", "custom-map"), token);
        var path = await CompileAsync(generated, token);
        var (services, catalog) = CreateCatalog(); using var container = services;
        await catalog.UpsertManagedPackageAsync(new() { Id = "generated-map", AssemblyPath = path, Enabled = true }, token);
        using var invocationServices = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).AddSingleton<IModuleInvoker, ModuleInvoker>().BuildServiceProvider();
        var invoker = invocationServices.GetRequiredService<IModuleInvoker>();
        try
        {
            var contract = await ModuleDataContractDiscovery.DescribeAsync(catalog, "custom-map", token);
            _metadata.Add(contract); RecordContext(catalog);
            Assert.Contains(contract.Contract.Input!.Properties, property => property.Name == "a/b");
            Assert.Contains(contract.Contract.Output!.Properties, property => property.Name == "nested" && property.Shape.Kind == "Object");
            var mapping = JsonSerializer.Serialize(new ParsedDataMap { Fields = [new()
            {
                SourcePath = "", TargetPath = "/mapped", TransformChain = [new() { Module = "custom-map", Settings = new() { [ModuleDataContracts.FingerprintSetting] = contract.Fingerprint } }]
            }] }, ParsedDataMapping.JsonOptions);
            var output = await ParsedDataMapping.MapAsync(mapping, sample, "Json", token, invoker, ParsedDataMappingTests.Context);
            using var json = JsonDocument.Parse(output);
            Assert.Equal("not-in-generated-source", json.RootElement[0].GetProperty("mapped").GetProperty("id").GetString());
            Assert.Equal(2, json.RootElement[0].GetProperty("mapped").GetProperty("a/b").GetInt32());
            Assert.Equal(1, json.RootElement[0].GetProperty("mapped").GetProperty("A").GetInt32());
            Assert.Equal(2, json.RootElement[0].GetProperty("mapped").GetProperty("a").GetInt32());
            Assert.Equal(3, json.RootElement[0].GetProperty("mapped").GetProperty("class").GetInt32());
            Assert.Equal(JsonValueKind.Null, json.RootElement[0].GetProperty("mapped").GetProperty("").ValueKind);
            Assert.Equal(1, json.RootElement[0].GetProperty("mapped").GetProperty("lines")[0].GetProperty("count").GetInt32());
            await catalog.ReloadPackageAsync("generated-map", token);
            var same = await ModuleDataContractDiscovery.DescribeAsync(catalog, "custom-map", token);
            _metadata.Add(same); RecordContext(catalog); Assert.Equal(contract.Fingerprint, same.Fingerprint);
            Assert.Equal(output, await ParsedDataMapping.MapAsync(mapping, sample, "Json", token, invoker, ParsedDataMappingTests.Context));
            var changedSource = MappingPluginScaffold.Generate(new("""{"id":"x","newOutput":true}""", "Custom.Namespace", "CustomMap", "custom-map"), token);
            await CompileAsync(changedSource, token);
            await catalog.ReloadPackageAsync("generated-map", token);
            var changed = await ModuleDataContractDiscovery.DescribeAsync(catalog, "custom-map", token);
            _metadata.Add(changed); RecordContext(catalog); Assert.NotEqual(contract.Fingerprint, changed.Fingerprint);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ParsedDataMapping.MapAsync(mapping, sample, "Json", token, invoker, ParsedDataMappingTests.Context));
            Assert.Contains("contract changed", error.Message);
            var rebound = mapping.Replace(contract.Fingerprint, changed.Fingerprint, StringComparison.Ordinal);
            Assert.Contains("newOutput", await ParsedDataMapping.MapAsync(rebound, """{"id":"after-reload","newOutput":true}""", "Json", token, invoker, ParsedDataMappingTests.Context));
        }
        finally { await catalog.UpsertManagedPackageAsync(new() { Id = "generated-map", AssemblyPath = path, Enabled = false }, token); }
        await Assert.ThrowsAsync<KeyNotFoundException>(() => ModuleDataContractDiscovery.DescribeAsync(catalog, "custom-map", token));
    }

    private (ServiceProvider Services, ModuleCatalog Catalog) CreateCatalog()
    {
        var environment = new FakeHostEnvironment { ContentRootPath = _directory };
        var store = new RuntimeConfigurationStore(Options.Create(new MulseOptions { RuntimeStatePath = Path.Combine(_directory, "state.json") }), environment, NoOpRuntimeStatePayloadProtector.Instance);
        var services = new ServiceCollection().AddLogging().AddMulsePlatform(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), _directory)
            .AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(environment).AddSingleton<IRuntimeConfigurationStore>(store).BuildServiceProvider();
        return (services, new ModuleCatalog(services, store, environment, TimeProvider.System, NullLogger<ModuleCatalog>.Instance));
    }

    private async Task<string> CompileAsync(MappingPluginScaffoldResponse generated, CancellationToken token)
    {
        var projectDirectory = Path.Combine(_directory, "source"); Directory.CreateDirectory(projectDirectory);
        var reference = System.Security.SecurityElement.Escape(typeof(IModule).Assembly.Location)!;
        var project = generated.Project.Replace("<ProjectReference Include=\"..\\Mulse.Modules\\Mulse.Modules.csproj\" />", "<Reference Include=\"Mulse.Modules\"><HintPath>" + reference + "</HintPath></Reference>", StringComparison.Ordinal);
        var projectPath = Path.Combine(projectDirectory, "CustomMap.csproj");
        await File.WriteAllTextAsync(projectPath, project, token);
        await File.WriteAllTextAsync(Path.Combine(projectDirectory, "CustomMap.cs"), generated.Source, token);
        var start = new ProcessStartInfo("dotnet") { WorkingDirectory = projectDirectory, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "build", projectPath, "-c", "Release", "-m:1", "-v:q", "-p:UseSharedCompilation=false", "-p:RestoreIgnoreFailedSources=true" }) start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token); var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { if (!process.HasExited) process.Kill(entireProcessTree: true); throw; }
        Assert.True(process.ExitCode == 0, await output + Environment.NewLine + await error);
        return Path.Combine(projectDirectory, "bin", "Release", "net11.0", "CustomMap.dll");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RecordContext(IModuleCatalog catalog)
    {
        var lease = catalog.LeaseTransformAsync("custom-map", TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        try { _contexts.Add(new WeakReference(AssemblyLoadContext.GetLoadContext(lease.Module.GetType().Assembly), trackResurrection: true)); }
        finally { lease.DisposeAsync().GetAwaiter().GetResult(); }
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            GC.Collect(); GC.WaitForPendingFinalizers();
            if (attempt > 0 && _contexts.All(context => !context.IsAlive)) break;
        }
        Assert.All(_contexts, context => Assert.False(context.IsAlive, "Metadata retained an unloaded plugin context."));
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
