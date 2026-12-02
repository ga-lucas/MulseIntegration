using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Service.Tests;

public sealed class WorkerPackageGenerationTests
{
    private static string DotnetHost => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    [Fact]
    public async Task RetiredGenerationRemainsUntilAllWorkersConfirmExit()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-generation-" + Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        var fixture = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", "net11.0");
        var terminator = new UnconfirmedTerminator();
        WorkerProcess? first = null;
        WorkerProcess? second = null;
        try
        {
            var generation = await WorkerPackageGeneration.StageAsync("Mulse.SamplePlugin", "one", fixture, staging,
                await ManifestAsync(fixture), default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            first = await WorkerProcess.StartAsync("orders", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
                TimeSpan.FromSeconds(15), timeout.Token, terminator: terminator);
            second = await WorkerProcess.StartAsync("invoices", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
                TimeSpan.FromSeconds(15), timeout.Token);
            using var journal = new WorkerStageJournalFixture();
            await journal.ConnectAsync(second, "invoices", "execution-1", timeout.Token);
            await first.LoadStagedPackageAsync(generation, timeout.Token);
            await second.LoadStagedPackageAsync(generation, timeout.Token);
            Assert.Throws<InvalidOperationException>(() => generation.TryDelete());
            generation.Retire();
            await Assert.ThrowsAsync<InvalidOperationException>(() => second.LoadStagedPackageAsync(generation, timeout.Token));
            Assert.False(generation.TryDelete());
            var bytes = System.Text.Encoding.UTF8.GetBytes("123|Widget|12.5");
            await using var input = new MemoryStream(bytes, writable: false);
            var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
                [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("widget.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
            var result = await second.InvokeStageAsync("parse", "execution-1", DateTimeOffset.UtcNow, "parse:sample",
                "sample-plugin-typed-parse", new Dictionary<string, string>(), envelope, [input], timeout.Token, "Mulse.SamplePlugin", "one");
            using var json = System.Text.Json.JsonDocument.Parse(Assert.Single(result.Payloads));
            Assert.Equal("123", json.RootElement.GetProperty("id").GetString());
            await second.DisposeAsync();
            Assert.False(generation.TryDelete());
            await Assert.ThrowsAsync<WorkerCleanupException>(async () => await first.DisposeAsync());
            Assert.False(generation.TryDelete());
            terminator.AllowConfirmation = true;
            await first.DisposeAsync();
            Assert.True(generation.TryDelete());
            Assert.True(generation.TryDelete());
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            terminator.AllowConfirmation = true;
            if (first is not null) await first.DisposeAsync();
            if (second is not null) await second.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReplacingGenerationDoesNotDisruptAnotherWorker()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-generation-" + Guid.NewGuid().ToString("N"));
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(staging);
        var fixture = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", "net11.0");
        WorkerProcess? oldWorker = null;
        WorkerProcess? newWorker = null;
        try
        {
            var manifest = await ManifestAsync(fixture);
            var oldGeneration = await WorkerPackageGeneration.StageAsync("Mulse.SamplePlugin", "old", fixture, staging, manifest, default);
            var newGeneration = await WorkerPackageGeneration.StageAsync("Mulse.SamplePlugin", "new", fixture, staging, manifest, default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            oldWorker = await WorkerProcess.StartAsync("orders", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
                TimeSpan.FromSeconds(15), timeout.Token);
            newWorker = await WorkerProcess.StartAsync("invoices", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
                TimeSpan.FromSeconds(15), timeout.Token);
            using var journal = new WorkerStageJournalFixture();
            await journal.ConnectAsync(newWorker, "invoices", "execution-2", timeout.Token);
            await oldWorker.LoadStagedPackageAsync(oldGeneration, timeout.Token);
            await newWorker.LoadStagedPackageAsync(newGeneration, timeout.Token);
            oldGeneration.Retire();
            Assert.False(oldGeneration.TryDelete());
            await oldWorker.DisposeAsync();
            Assert.True(oldGeneration.TryDelete());
            var bytes = System.Text.Encoding.UTF8.GetBytes("456|Gadget|9.0");
            await using var input = new MemoryStream(bytes, writable: false);
            var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
                [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("widget.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
            var result = await newWorker.InvokeStageAsync("parse", "execution-2", DateTimeOffset.UtcNow, "parse:new",
                "sample-plugin-typed-parse", new Dictionary<string, string>(), envelope, [input], timeout.Token, "Mulse.SamplePlugin", "new");
            using var json = System.Text.Json.JsonDocument.Parse(Assert.Single(result.Payloads));
            Assert.Equal("456", json.RootElement.GetProperty("id").GetString());
            newGeneration.Retire();
            Assert.False(newGeneration.TryDelete());
            await newWorker.DisposeAsync();
            Assert.True(newGeneration.TryDelete());
        }
        finally
        {
            if (oldWorker is not null) await oldWorker.DisposeAsync();
            if (newWorker is not null) await newWorker.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FailedPackageLoadKeepsLeaseUntilWorkerExit()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-generation-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staging);
        WorkerProcess? worker = null;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "invalid.dll"), "not an assembly");
            var generation = await WorkerPackageGeneration.StageAsync("invalid", "one", source, staging, await ManifestAsync(source), default);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            worker = await WorkerProcess.StartAsync("orders", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
                TimeSpan.FromSeconds(15), timeout.Token);
            await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadStagedPackageAsync(generation, timeout.Token));
            generation.Retire();
            Assert.False(generation.TryDelete());
            await worker.PingAsync(timeout.Token);
            await worker.DisposeAsync();
            Assert.True(generation.TryDelete());
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            if (worker is not null) await worker.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeletionErrorsAreReportedAndCanBeRetried()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-generation-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staging);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "sample");
            var generation = await WorkerPackageGeneration.StageAsync("sample", "one", source, staging, await ManifestAsync(source), default);
            var directory = Assert.Single(Directory.EnumerateDirectories(staging));
            generation.Retire();
            Directory.Move(directory, directory + "-moved");
            Assert.Throws<DirectoryNotFoundException>(() => generation.TryDelete());
            Directory.Move(directory + "-moved", directory);
            Assert.True(generation.TryDelete());
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<WorkerPackageFile[]> ManifestAsync(string directory)
    {
        var files = new List<WorkerPackageFile>();
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            await using var stream = File.OpenRead(path);
            files.Add(new WorkerPackageFile(Path.GetFileName(path), stream.Length,
                Convert.ToHexString(await SHA256.HashDataAsync(stream))));
        }
        return files.ToArray();
    }

    private sealed class UnconfirmedTerminator : IWorkerProcessTerminator
    {
        public bool AllowConfirmation { get; set; }
        public async Task TerminateAsync(Process process, TimeSpan confirmationTimeout)
        {
            if (AllowConfirmation)
            {
                await WorkerProcessTerminator.Instance.TerminateAsync(process, confirmationTimeout);
                return;
            }
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
            }
            throw new WorkerCleanupException("Test exit confirmation unavailable.", new TimeoutException());
        }
    }
}
