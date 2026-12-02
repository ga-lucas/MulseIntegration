using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Service.Tests;

public sealed class WorkerPackageStagerTests
{
    private static string DotnetHost => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    [Fact]
    public async Task VerifiedGenerationSurvivesSourceReplacementAndCanRunInWorker()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-package-stage-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staging);
        try
        {
            var fixture = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", "net11.0");
            foreach (var file in Directory.EnumerateFiles(fixture)) File.Copy(file, Path.Combine(source, Path.GetFileName(file)));
            Directory.CreateDirectory(Path.Combine(source, "data"));
            await File.WriteAllTextAsync(Path.Combine(source, "data", "version.txt"), "first");
            var firstManifest = await ManifestAsync(source);
            var first = await WorkerPackageStager.StageAsync("Mulse.SamplePlugin", "first", source, staging, firstManifest, default);
            await File.WriteAllTextAsync(Path.Combine(source, "data", "version.txt"), "second");
            var second = await WorkerPackageStager.StageAsync("Mulse.SamplePlugin", "second", source, staging, await ManifestAsync(source), default);
            await File.WriteAllTextAsync(Path.Combine(source, "Mulse.SamplePlugin.dll"), "replaced");
            Assert.NotEqual(first.DirectoryPath, second.DirectoryPath);
            Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(first.DirectoryPath, "data", "version.txt")));
            Assert.Equal("second", await File.ReadAllTextAsync(Path.Combine(second.DirectoryPath, "data", "version.txt")));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var journal = new WorkerStageJournalFixture();
            await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, typeof(Mulse.FlowWorker.Program).Assembly.Location,
                TimeSpan.FromSeconds(15), timeout.Token);
            await journal.ConnectAsync(worker, "orders", "execution-1", timeout.Token);
            await worker.LoadParsePackageAsync(first.PackageId, first.Generation, first.AssemblyPath, timeout.Token);
            var bytes = System.Text.Encoding.UTF8.GetBytes("123|Widget|12.5");
            await using var input = new MemoryStream(bytes, writable: false);
            var envelope = new Mulse.WorkerProtocol.WorkerBatchEnvelope(
                [new Mulse.WorkerProtocol.WorkerPayloadDescriptor("widget.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
            var result = await worker.InvokeStageAsync("parse", "execution-1", DateTimeOffset.UtcNow, "parse:sample",
                "sample-plugin-typed-parse", new Dictionary<string, string>(), envelope, [input], timeout.Token, first.PackageId, first.Generation);
            using var json = System.Text.Json.JsonDocument.Parse(Assert.Single(result.Payloads));
            Assert.Equal("123", json.RootElement.GetProperty("id").GetString());
            await worker.StopAsync(TimeSpan.FromSeconds(10), timeout.Token);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MismatchedFilesNeverPublishAndRemovePartialStaging()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-package-stage-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var staging = Path.Combine(root, "staging");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staging);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "original");
            var manifest = await ManifestAsync(source);
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "modified");
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", source, staging, manifest, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "short");
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", source, staging, manifest, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "longer than original");
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", source, staging, manifest, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "original");
            await File.WriteAllTextAsync(Path.Combine(source, "dependency.txt"), "original");
            var completeManifest = await ManifestAsync(source);
            await File.WriteAllTextAsync(Path.Combine(source, "dependency.txt"), "modified");
            var ordered = completeManifest.OrderBy(file => file.RelativePath == "sample.dll" ? 0 : 1).ToArray();
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", source, staging, ordered, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidManifestIsRejectedBeforeStaging()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-package-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var hash = new string('A', 64);
            WorkerPackageFile assembly = new("sample.dll", 0, hash);
            foreach (var invalid in new[] { "../escape", "/absolute", "nested/../escape", "nested\\escape", "nested//escape" })
                await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                    [assembly, new WorkerPackageFile(invalid, 0, hash)], default));
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                [assembly, new WorkerPackageFile("SAMPLE.dll", 0, hash)], default));
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                [new WorkerPackageFile("sample.dll", WorkerPackageStager.MaxBytes + 1, hash)], default));
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                [new WorkerPackageFile("sample.dll", 0, "bad")], default));
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root, [], default));
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                Enumerable.Repeat(assembly, WorkerPackageStager.MaxFiles + 1).ToArray(), default));
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                [new WorkerPackageFile("other.dll", 0, hash)], default));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkerPackageStager.StageAsync("sample", "one", root, root,
                [assembly], cancelled.Token));
            Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SymbolicLinksAreRejectedInManifestPaths()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "mulse-package-stage-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(root, "source");
        var staging = Path.Combine(root, "staging");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(outside);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(source, "sample.dll"), "assembly");
            await File.WriteAllTextAsync(Path.Combine(outside, "dependency.txt"), "dependency");
            Directory.CreateSymbolicLink(Path.Combine(source, "linked"), outside);
            var manifest = new[]
            {
                new WorkerPackageFile("sample.dll", 8, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("assembly")))),
                new WorkerPackageFile("linked/dependency.txt", 10, Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("dependency"))))
            };
            await Assert.ThrowsAsync<InvalidDataException>(() => WorkerPackageStager.StageAsync("sample", "one", source, staging, manifest, default));
            Assert.Empty(Directory.EnumerateFileSystemEntries(staging));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<WorkerPackageFile[]> ManifestAsync(string directory)
    {
        var entries = new List<WorkerPackageFile>();
        foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            await using var stream = File.OpenRead(path);
            var digest = await SHA256.HashDataAsync(stream);
            entries.Add(new WorkerPackageFile(Path.GetRelativePath(directory, path).Replace(Path.DirectorySeparatorChar, '/'),
                stream.Length, Convert.ToHexString(digest)));
        }
        return entries.ToArray();
    }
}
