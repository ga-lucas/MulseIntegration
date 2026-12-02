using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mulse.WorkerProtocol;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerProcessTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static string WorkerAssembly => typeof(Mulse.FlowWorker.Program).Assembly.Location;
    private static string DotnetHost => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    [Fact]
    public async Task WorkerAppHostStartsRespondsAndStops()
    {
        var executable = Path.Combine(Path.GetDirectoryName(WorkerAssembly)!,
            OperatingSystem.IsWindows() ? "Mulse.FlowWorker.exe" : "Mulse.FlowWorker");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var worker = await WorkerProcess.StartExecutableAsync("orders", executable, StartupTimeout, timeout.Token);
        await worker.PingAsync(timeout.Token);
        await worker.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(worker.HasExited);
    }

    [Fact]
    public async Task SeparateWorkersRespondAndStopIndependently()
    {
        await using var first = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        await using var second = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, default);
        Assert.NotEqual(first.ProcessId, second.ProcessId);
        Assert.NotEqual(first.Generation, second.Generation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PingAsync(timeout.Token);
        await second.PingAsync(timeout.Token);
        await first.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(first.HasExited);
        Assert.False(second.HasExited);
        await second.PingAsync(timeout.Token);
        await second.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(second.HasExited);
    }

    [Fact]
    public async Task UnassignedWorkerRejectsStageBeforeInvocationAndIndependentWorkerRemainsResponsive()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var journal = new WorkerStageJournalFixture();
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        await worker.LoadParsePackageAsync(packageId, "first", typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        var marker = Path.Combine(Path.GetTempPath(), "mulse-unassigned-fetch-" + Guid.NewGuid().ToString("N"));
        var allowedMarker = marker + "-allowed";
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeStageAsync("fetch", "execution-1", DateTimeOffset.UtcNow,
                "fetch:unassigned", "test-context-fetch", new Dictionary<string, string> { ["mode"] = "marker", ["marker"] = marker },
                new WorkerBatchEnvelope([]), [], timeout.Token, packageId, "first"));
            Assert.Contains("live journal", error.Message);
            Assert.False(File.Exists(marker));
            await journal.ConnectAsync(independent, "invoices", "execution-2", timeout.Token);
            await independent.LoadParsePackageAsync(packageId, "first", typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
            var result = await independent.InvokeStageAsync("fetch", "execution-2", DateTimeOffset.UtcNow, "fetch:independent", "test-context-fetch",
                new Dictionary<string, string> { ["mode"] = "marker", ["marker"] = allowedMarker }, new WorkerBatchEnvelope([]), [], timeout.Token, packageId, "first");
            Assert.Empty(result.Payloads);
            Assert.Equal("invoked", await File.ReadAllTextAsync(allowedMarker, timeout.Token));
            await worker.PingAsync(timeout.Token);
            await independent.PingAsync(timeout.Token);
        }
        finally
        {
            if (File.Exists(marker)) File.Delete(marker);
            if (File.Exists(allowedMarker)) File.Delete(allowedMarker);
        }
    }

    [Fact]
    public async Task RealWorkerEchoesBatchPayloadAndMetadata()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        var payloadBytes = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        var metadata = new Dictionary<string, string> { ["sourceId"] = "feed-a", ["correlation"] = "batch-1" };
        var receipt = new Dictionary<string, string> { ["cursor"] = "42" };
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("records.bin", "application/octet-stream", payloadBytes.Length, metadata)], receipt);
        await using var input = new MemoryStream(payloadBytes, writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await worker.RoundTripBatchAsync(envelope, [input], [output], timeout.Token);

        Assert.Equal(payloadBytes, output.ToArray());
        Assert.False(worker.HasExited);
        await worker.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task RealWorkerExecutesJsonParseModuleWithExecutionIdentity()
    {
        using var journal = new WorkerStageJournalFixture();
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        await journal.ConnectAsync(worker, "orders", "execution-1", default);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var inputEnvelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("record.txt", "text/plain", inputBytes.Length,
                new Dictionary<string, string> { ["sourceId"] = "feed-a" })]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        await using var output = new MemoryStream();
        var startedAt = DateTimeOffset.Parse("2026-11-27T14:00:00Z");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var parsedEnvelope = await worker.InvokeParseStageAsync("execution-1", startedAt, "parse:records", "json-parse",
            new Dictionary<string, string>(), inputEnvelope, [input], [output], timeout.Token);

        var result = Assert.Single(parsedEnvelope.Payloads);
        Assert.Equal("record.json", result.Name);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal("feed-a", result.Metadata["sourceId"]);
        Assert.Equal("json-parse", result.Metadata["parsedBy"]);
        Assert.Equal("Json", result.Metadata["parsedFormat"]);
        await worker.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task ParseHelperRejectsDeliveryFailuresInsteadOfDroppingThem()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var journal = new WorkerStageJournalFixture();
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        await journal.ConnectAsync(worker, "orders", "execution-1", timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        await worker.LoadParsePackageAsync(packageId, "first", typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        var bytes = System.Text.Encoding.UTF8.GetBytes("input");
        var envelope = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input.txt", "text/plain", bytes.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(bytes, writable: false);
        await using var output = new MemoryStream();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeParseStageAsync("execution-1", DateTimeOffset.UtcNow,
            "parse:failure", "test-delivery-failure-parse", new Dictionary<string, string>(), envelope, [input], [output], timeout.Token, packageId, "first"));
        Assert.Contains("context-aware", error.Message);
        Assert.Equal(0, output.Length);
        input.Position = 0;
        var result = await worker.InvokeStageAsync("parse", "execution-1", DateTimeOffset.UtcNow, "parse:context-aware",
            "test-delivery-failure-parse", new Dictionary<string, string>(), envelope, [input], timeout.Token, packageId, "first");
        Assert.Equal(bytes, Assert.Single(result.Payloads));
        Assert.Equal(new[] { "parser failure" }, result.Context.DeliveryFailures);
        input.Position = 0;
        var receiptError = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.InvokeParseStageAsync("execution-1", DateTimeOffset.UtcNow,
            "parse:receipt", "test-delivery-failure-parse", new Dictionary<string, string> { ["mode"] = "receipt" }, envelope,
            [input], [output], timeout.Token, packageId, "first"));
        Assert.Contains("context-aware", receiptError.Message);
        Assert.Equal(0, output.Length);
        input.Position = 0;
        var receiptResult = await worker.InvokeStageAsync("parse", "execution-1", DateTimeOffset.UtcNow, "parse:receipt-aware",
            "test-delivery-failure-parse", new Dictionary<string, string> { ["mode"] = "receipt" }, envelope,
            [input], timeout.Token, packageId, "first");
        Assert.Equal("parser-receipt", Assert.Single(receiptResult.Context.SourceReceipts!).Id);
        await worker.PingAsync(timeout.Token);
    }

    [Theory]
    [InlineData("net8.0")]
    [InlineData("net9.0")]
    [InlineData("net10.0")]
    [InlineData("net11.0")]
    public async Task WorkerLoadsAndReplacesHotLoadedParsePackageGenerations(string framework)
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-worker-plugin-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", framework);
        var firstDirectory = Path.Combine(root, "generation-one");
        var secondDirectory = Path.Combine(root, "generation-two");
        Directory.CreateDirectory(firstDirectory);
        Directory.CreateDirectory(secondDirectory);
        try
        {
            foreach (var file in Directory.EnumerateFiles(source))
            {
                File.Copy(file, Path.Combine(firstDirectory, Path.GetFileName(file)));
                File.Copy(file, Path.Combine(secondDirectory, Path.GetFileName(file)));
            }

            using var journal = new WorkerStageJournalFixture();
            await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
            await journal.ConnectAsync(worker, "orders", "execution-1", default);
            var invalidAssembly = Path.Combine(root, "Mulse.InvalidPlugin.dll");
            await File.WriteAllTextAsync(invalidAssembly, "not an assembly");
            await Assert.ThrowsAsync<WorkerPackageLoadException>(() =>
                worker.LoadParsePackageAsync("Mulse.InvalidPlugin", "invalid-generation", invalidAssembly, default));
            await worker.PingAsync(default);

            const string packageId = "Mulse.SamplePlugin";
            const string firstGeneration = "generation-one";
            const string secondGeneration = "generation-two";
            await worker.LoadParsePackageAsync(packageId, firstGeneration,
                Path.Combine(firstDirectory, packageId + ".dll"), default);

            var firstOutput = await InvokeSamplePluginParseAsync(worker, packageId, firstGeneration);
            await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadParsePackageAsync(packageId, firstGeneration,
                Path.Combine(secondDirectory, packageId + ".dll"), default));
            Assert.Equal(firstOutput, await InvokeSamplePluginParseAsync(worker, packageId, firstGeneration));
            using (var document = System.Text.Json.JsonDocument.Parse(firstOutput))
            {
                Assert.Equal("123", document.RootElement.GetProperty("id").GetString());
                Assert.Equal("Widget", document.RootElement.GetProperty("name").GetString());
                Assert.Equal(12.5m, document.RootElement.GetProperty("price").GetDecimal());
            }

            var invalidDirectory = Path.Combine(root, "invalid-replacement");
            Directory.CreateDirectory(invalidDirectory);
            var invalidReplacement = Path.Combine(invalidDirectory, packageId + ".dll");
            await File.WriteAllTextAsync(invalidReplacement, "not an assembly");
            await Assert.ThrowsAsync<WorkerPackageLoadException>(() =>
                worker.LoadParsePackageAsync(packageId, secondGeneration, invalidReplacement, default));
            Assert.Equal(firstOutput, await InvokeSamplePluginParseAsync(worker, packageId, firstGeneration));
            await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadParsePackageAsync(packageId, secondGeneration,
                Path.Combine(secondDirectory, packageId + ".dll"), default));
            await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadParsePackageAsync(packageId, firstGeneration,
                Path.Combine(firstDirectory, packageId + ".dll"), default));
            Assert.Equal(firstOutput, await InvokeSamplePluginParseAsync(worker, packageId, firstGeneration));
            await Assert.ThrowsAsync<WorkerStageException>(async () =>
                await InvokeSamplePluginParseAsync(worker, packageId, firstGeneration, "malformed input"));
            Assert.False(worker.HasExited);
            await worker.PingAsync(default);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FailedPackageDisposalTerminatesOnlyTheAffectedWorker()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var journal = new WorkerStageJournalFixture();
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        await journal.ConnectAsync(worker, "orders", "execution-1", timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        var assembly = typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location;
        await worker.LoadParsePackageAsync(packageId, "first", assembly, timeout.Token);
        await worker.InvokeStageAsync("augment", "execution-1", DateTimeOffset.UtcNow, "augment:configure", "test-context-augment",
            new Dictionary<string, string> { ["mode"] = "dispose-fail" }, new WorkerBatchEnvelope([]), [], timeout.Token, packageId, "first");
        await Assert.ThrowsAsync<WorkerPackageLoadException>(() => worker.LoadParsePackageAsync(packageId, "second", assembly, timeout.Token));
        Assert.False(worker.HasExited);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StopAsync(TimeSpan.FromSeconds(10), timeout.Token));
        Assert.True(worker.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task FailedActivationDisposesAllCreatedModulesAndTerminatesWorker()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-worker-cleanup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            const string packageId = "Service.WorkerTestHost";
            var assembly = Path.Combine(root, packageId + ".dll");
            File.Copy(typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, assembly);
            await File.WriteAllTextAsync(Path.Combine(root, "activation-cleanup-test"), "enabled");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var journal = new WorkerStageJournalFixture();
            await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
            await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
            await journal.ConnectAsync(worker, "orders", "execution-1", timeout.Token);
            await worker.LoadParsePackageAsync(packageId, "first", assembly, timeout.Token);
            await Assert.ThrowsAnyAsync<IOException>(() => worker.InvokeStageAsync("augment", "execution-1", DateTimeOffset.UtcNow,
                "augment:failure", "test-context-augment", new Dictionary<string, string>(), new WorkerBatchEnvelope([]), [],
                timeout.Token, packageId, "first"));
            Assert.True(worker.HasExited);
            Assert.True(File.Exists(Path.Combine(root, "DuplicateCleanupTestAugment.disposed")));
            Assert.True(File.Exists(Path.Combine(root, "FirstCleanupTestAugment.disposed")));
            Assert.True(File.Exists(Path.Combine(root, "SecondCleanupTestAugment.disposed")));
            await independent.PingAsync(timeout.Token);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FailedDisposalDuringStopIsReported()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var journal = new WorkerStageJournalFixture();
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        await journal.ConnectAsync(worker, "orders", "execution-1", timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        await worker.LoadParsePackageAsync(packageId, "first", typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location, timeout.Token);
        await worker.InvokeStageAsync("augment", "execution-1", DateTimeOffset.UtcNow, "augment:configure", "test-context-augment",
            new Dictionary<string, string> { ["mode"] = "dispose-fail" }, new WorkerBatchEnvelope([]), [], timeout.Token, packageId, "first");
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.StopAsync(TimeSpan.FromSeconds(10), timeout.Token));
        Assert.True(worker.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task PluginParseAugmentAndRenderStagesSupportChangingBatchCardinality()
    {
        var root = Path.Combine(Path.GetTempPath(), "mulse-worker-chain-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(AppContext.BaseDirectory, "plugin-fixtures", "Mulse.SamplePlugin", "net11.0");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(root, Path.GetFileName(file)));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var journal = new WorkerStageJournalFixture();
            await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
            await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
            await journal.ConnectAsync(worker, "orders", "execution-1", timeout.Token);
            const string packageId = "Mulse.SamplePlugin";
            const string generation = "generation-one";
            await worker.LoadParsePackageAsync(packageId, generation, Path.Combine(root, packageId + ".dll"), timeout.Token);
            var fetched = await worker.InvokeStageAsync("fetch", "execution-1", DateTimeOffset.UtcNow, "fetch:catalog",
                "sample-plugin-typed-fetch", new Dictionary<string, string>(), new WorkerBatchEnvelope([]), [], timeout.Token, packageId, generation);
            Assert.Equal(new[] { "sku-001.json", "sku-002.json", "sku-003.json" }, fetched.Envelope.Payloads.Select(payload => payload.Name));
            Assert.All(fetched.Envelope.Payloads, payload => Assert.Equal("sample-plugin-typed-fetch", payload.Metadata["fetchedBy"]));
            using (var json = System.Text.Json.JsonDocument.Parse(fetched.Payloads[0]))
                Assert.Equal("Widget", json.RootElement.GetProperty("name").GetString());
            var texts = new[] { "123|Widget|12.5", "  ", "456|Gadget|9.0" };
            var bytes = texts.Select(System.Text.Encoding.UTF8.GetBytes).ToArray();
            var metadata = new Dictionary<string, string> { ["source"] = "feed-a" };
            var envelope = new WorkerBatchEnvelope(bytes.Select((value, index) =>
                new WorkerPayloadDescriptor($"item-{index}.txt", "text/plain", value.Length, metadata)).ToArray());
            var streams = bytes.Select(value => new MemoryStream(value, writable: false)).ToArray();
            var startedAt = DateTimeOffset.UtcNow;
            try
            {
                var parsed = await worker.InvokeStageAsync("parse", "execution-1", startedAt, "parse:items",
                    "sample-plugin-typed-parse", new Dictionary<string, string>(), envelope, streams, timeout.Token, packageId, generation);
                Assert.Equal(2, parsed.Payloads.Count);
                Assert.Equal(new[] { "item-0.json", "item-2.json" }, parsed.Envelope.Payloads.Select(payload => payload.Name));
                Assert.All(parsed.Envelope.Payloads, payload => Assert.Equal("feed-a", payload.Metadata["source"]));
                var parsedStreams = parsed.Payloads.Select(value => new MemoryStream(value, writable: false)).ToArray();
                try
                {
                    var augmented = await worker.InvokeStageAsync("augment", "execution-1", startedAt, "augment:items",
                        "sample-plugin-augment", new Dictionary<string, string> { ["tag"] = "example" },
                        parsed.Envelope, parsedStreams, timeout.Token, packageId, generation, parsed.Context);
                    Assert.Equal(2, augmented.Payloads.Count);
                    using (var augmentedJson = System.Text.Json.JsonDocument.Parse(augmented.Payloads[0]))
                    {
                        Assert.Equal("orders", augmentedJson.RootElement.GetProperty("flowId").GetString());
                        Assert.Equal("execution-1", augmentedJson.RootElement.GetProperty("executionId").GetString());
                        Assert.Equal("example", augmentedJson.RootElement.GetProperty("settings").GetProperty("tag").GetString());
                    }
                    var augmentedStreams = augmented.Payloads.Select(value => new MemoryStream(value, writable: false)).ToArray();
                    try
                    {
                        var rendered = await worker.InvokeStageAsync("render", "execution-1", startedAt, "render:items",
                            "sample-text-batch-render", new Dictionary<string, string> { ["separator"] = "|" },
                            augmented.Envelope, augmentedStreams, timeout.Token, packageId, generation, augmented.Context);
                        var descriptor = Assert.Single(rendered.Envelope.Payloads);
                        Assert.Equal("item-0.plugin.batch.txt", descriptor.Name);
                        Assert.Equal("text/plain; charset=utf-8", descriptor.ContentType);
                        Assert.Equal("2", descriptor.Metadata["batch.count"]);
                        Assert.Equal("feed-a", descriptor.Metadata["source"]);
                        Assert.Equal("sample-plugin-augment", descriptor.Metadata["pluginTransform"]);
                        Assert.Equal(string.Join("|", augmented.Payloads.Select(System.Text.Encoding.UTF8.GetString)),
                            System.Text.Encoding.UTF8.GetString(Assert.Single(rendered.Payloads)));
                        await using var blank = new MemoryStream(bytes[1], writable: false);
                        var empty = await worker.InvokeStageAsync("parse", "execution-1", startedAt, "parse:empty",
                            "sample-plugin-typed-parse", new Dictionary<string, string>(),
                            new WorkerBatchEnvelope([envelope.Payloads[1]]), [blank], timeout.Token, packageId, generation);
                        Assert.Empty(empty.Envelope.Payloads);
                        Assert.Empty(empty.Payloads);
                        var emptyRendered = await worker.InvokeStageAsync("render", "execution-1", startedAt, "render:empty",
                            "sample-text-batch-render", new Dictionary<string, string>(), empty.Envelope, [], timeout.Token, packageId, generation);
                        Assert.Empty(emptyRendered.Envelope.Payloads);
                        Assert.Empty(emptyRendered.Payloads);
                        await independent.PingAsync(timeout.Token);
                    }
                    finally { foreach (var stream in augmentedStreams) await stream.DisposeAsync(); }
                }
                finally { foreach (var stream in parsedStreams) await stream.DisposeAsync(); }
            }
            finally { foreach (var stream in streams) await stream.DisposeAsync(); }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> InvokeSamplePluginParseAsync(WorkerProcess worker, string packageId, string generation,
        string inputText = "123|Widget|12.5")
    {
        var inputBytes = System.Text.Encoding.UTF8.GetBytes(inputText);
        var inputEnvelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("widget.txt", "text/plain", inputBytes.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        await using var output = new MemoryStream();
        await worker.InvokeParseStageAsync("execution-1", DateTimeOffset.UtcNow, "parse:sample", "sample-plugin-typed-parse",
            new Dictionary<string, string>(), inputEnvelope, [input], [output], default, packageId, generation);
        return System.Text.Encoding.UTF8.GetString(output.ToArray());
    }

    [Fact]
    public async Task HungAndExitingAugmentsDoNotStopAnIndependentWorker()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token);
        const string packageId = "Service.WorkerTestHost";
        const string generation = "fault-fixture";
        var assembly = typeof(Service.WorkerTestHost.ContextTestInstaller).Assembly.Location;
        var envelope = new WorkerBatchEnvelope([]);
        using var hungJournal = new WorkerStageJournalFixture();
        await using (var hung = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token))
        {
            await hungJournal.ConnectAsync(hung, "orders", "execution-1", timeout.Token);
            await hung.LoadParsePackageAsync(packageId, generation, assembly, timeout.Token);
            var signalName = "mulse-module-hang-" + Guid.NewGuid().ToString("N");
            await using var signal = new NamedPipeServerStream(signalName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            var call = hung.InvokeStageAsync("augment", "execution-1", DateTimeOffset.UtcNow, "augment:hang", "test-context-augment",
                new Dictionary<string, string> { ["mode"] = "hang", ["signal"] = signalName }, envelope, [], cancel.Token, packageId, generation);
            await signal.WaitForConnectionAsync(timeout.Token);
            var ready = new byte[1];
            await signal.ReadExactlyAsync(ready, timeout.Token);
            Assert.Equal(1, ready[0]);
            await independent.PingAsync(timeout.Token);
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            Assert.True(hung.HasExited);
            await independent.PingAsync(timeout.Token);
        }
        using var exitingJournal = new WorkerStageJournalFixture();
        await using (var exiting = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, timeout.Token))
        {
            await exitingJournal.ConnectAsync(exiting, "orders", "execution-2", timeout.Token);
            await exiting.LoadParsePackageAsync(packageId, generation, assembly, timeout.Token);
            await Assert.ThrowsAnyAsync<IOException>(() => exiting.InvokeStageAsync("augment", "execution-2", DateTimeOffset.UtcNow,
                "augment:exit", "test-context-augment", new Dictionary<string, string> { ["mode"] = "exit" }, envelope, [],
                timeout.Token, packageId, generation));
            Assert.True(exiting.HasExited);
            Assert.False(independent.HasExited);
            await independent.PingAsync(timeout.Token);
        }
    }

    [Fact]
    public async Task FailedModuleStageDoesNotAffectIndependentWorker()
    {
        using var journal = new WorkerStageJournalFixture();
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, default);
        await journal.ConnectAsync(worker, "orders", "execution-1", default);
        var invalidJson = System.Text.Encoding.UTF8.GetBytes("not-json");
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("invalid.json", "application/json", invalidJson.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(invalidJson, writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeParseStageAsync("execution-1", DateTimeOffset.UtcNow,
            "parse:invalid", "json-parse", new Dictionary<string, string>(), envelope, [input], [output], timeout.Token));

        Assert.Equal("Stage 'parse:invalid' rejected its input.", error.Message);
        Assert.False(worker.HasExited);
        await worker.PingAsync(timeout.Token);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task FailedBatchTransferTerminatesOnlyItsWorker()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, default);
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("short.bin", "application/octet-stream", 5, new Dictionary<string, string>())]);
        await using var shortInput = new MemoryStream([1, 2, 3], writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<EndOfStreamException>(() => worker.RoundTripBatchAsync(envelope, [shortInput], [output], timeout.Token));

        Assert.True(worker.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task CrashedWorkerDoesNotStopAnotherWorker()
    {
        await using var first = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        await using var second = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, default);
        using var process = Process.GetProcessById(first.ProcessId);
        process.Kill(entireProcessTree: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => first.PingAsync(timeout.Token));
        Assert.False(second.HasExited);
        await second.PingAsync(timeout.Token);
        await second.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
    }

    [Fact]
    public async Task CancelledShutdownTerminatesTheWorkerAndReportsCancellation()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, default);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.StopAsync(TimeSpan.FromSeconds(5), cancellation.Token));
        Assert.True(worker.HasExited);
    }

    [Fact]
    public async Task ExitConfirmationHasItsOwnDeadlineAndReportsUncertainty()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = WorkerProcessTerminator.ConfirmExitAsync(async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
        }, TimeSpan.FromMilliseconds(100));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var error = await Assert.ThrowsAsync<WorkerCleanupException>(() => result.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await WorkerProcessTerminator.ConfirmExitAsync(_ => Task.CompletedTask, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("hang-stop")]
    [InlineData("ack-stop-hang")]
    public async Task UnresponsiveWorkerIsKilledAfterStopDeadlineWithoutAffectingAnotherWorker(string flow)
    {
        var signalName = "mulse-worker-stop-test-" + Guid.NewGuid().ToString("N");
        await using var signal = new NamedPipeServerStream(signalName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var testWorker = typeof(Service.WorkerTestHost.Program).Assembly.Location;
        await using var stalled = await WorkerProcess.StartAsync(flow + ":" + signalName, DotnetHost, testWorker, StartupTimeout, default);
        await using var independent = await WorkerProcess.StartAsync("independent", DotnetHost, WorkerAssembly, StartupTimeout, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await stalled.PingAsync(timeout.Token);
        var stop = stalled.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        await signal.WaitForConnectionAsync(timeout.Token);
        var marker = new byte[1];
        await signal.ReadExactlyAsync(marker, timeout.Token);
        Assert.Equal(1, marker[0]);
        Assert.False(stop.IsCompleted);
        await independent.PingAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(timeout.Token));
        Assert.False(timeout.IsCancellationRequested);
        Assert.True(stalled.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
        await independent.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(independent.HasExited);
    }

    [Theory]
    [InlineData("control")]
    [InlineData("lifetime-closed")]
    [InlineData("lifetime-data")]
    public async Task WorkerExitsWhenControlOrLifetimeChannelFails(string failure)
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var token = new string('A', 64);
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            var hello = await Wire.ReadAsync(pipe, timeout.Token);
            Assert.Equal(token, hello.Token);
            Assert.Equal(process.Id, hello.ProcessId);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version, FlowId: "orders", Generation: "generation"), timeout.Token);
            Assert.Equal("ready", (await Wire.ReadAsync(pipe, timeout.Token)).Type);
            if (failure == "control") await pipe.DisposeAsync();
            else if (failure == "lifetime-closed") process.StandardInput.Close();
            else await process.StandardInput.WriteLineAsync("unexpected".AsMemory(), timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.HasExited);
            if (failure == "control") Assert.Equal(0, process.ExitCode);
            else Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }

    [Fact]
    public async Task RawStageRequestWithoutJournalIsRejectedBeforeBatchRead()
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.StandardInput.WriteLineAsync(new string('A', 64).AsMemory(), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            await Wire.ReadAsync(pipe, timeout.Token);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version, FlowId: "orders", Generation: "generation"), timeout.Token);
            Assert.Equal("ready", (await Wire.ReadAsync(pipe, timeout.Token)).Type);
            await Wire.WriteAsync(pipe, new("invoke-parse-stage", Wire.Version, FlowId: "orders", Generation: "generation",
                RequestId: "request", ExecutionId: "execution-1", Stage: "parse:test", StartedAt: DateTimeOffset.UtcNow,
                ModuleId: "json-parse", Settings: new Dictionary<string, string>(), Step: new WorkerStageStep(null, null, true)), timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerExitsAfterParentProcessIsKilledWithoutKillingItsTree(bool hungPlugin)
    {
        await using var independent = await WorkerProcess.StartAsync("independent", DotnetHost, WorkerAssembly, StartupTimeout, default);
        var signalName = "mulse-parent-loss-" + Guid.NewGuid().ToString("N");
        await using var signal = new NamedPipeServerStream(signalName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var parent = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        parent.StartInfo.ArgumentList.Add(typeof(Service.WorkerTestHost.Program).Assembly.Location);
        parent.StartInfo.ArgumentList.Add(DotnetHost);
        parent.StartInfo.ArgumentList.Add(WorkerAssembly);
        if (hungPlugin)
        {
            parent.StartInfo.ArgumentList.Add("hang-plugin");
            parent.StartInfo.ArgumentList.Add(signalName);
        }
        Assert.True(parent.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? worker = null;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.True(int.TryParse(line, out var workerId) && workerId > 0, "The test parent did not report a worker PID.");
            worker = Process.GetProcessById(workerId);
            Assert.False(parent.HasExited);
            Assert.False(worker.HasExited);
            if (hungPlugin)
            {
                await signal.WaitForConnectionAsync(timeout.Token);
                var ready = new byte[1];
                await signal.ReadExactlyAsync(ready, timeout.Token);
                Assert.Equal(1, ready[0]);
                await independent.PingAsync(timeout.Token);
            }
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync(timeout.Token);
            await worker.WaitForExitAsync(timeout.Token);
            Assert.True(worker.HasExited);
            Assert.False(independent.HasExited);
            await independent.PingAsync(timeout.Token);
        }
        finally
        {
            if (!parent.HasExited)
            {
                try { parent.Kill(entireProcessTree: worker is null); }
                catch (InvalidOperationException) when (parent.HasExited) { }
                await parent.WaitForExitAsync();
            }
            if (worker is not null)
            {
                try
                {
                    if (!worker.HasExited)
                    {
                        try { worker.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (worker.HasExited) { }
                        await worker.WaitForExitAsync();
                    }
                }
                finally { worker.Dispose(); }
            }
        }
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task WorkerRejectsIncompatibleProtocolVersion(int versionOffset)
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.StandardInput.WriteLineAsync(new string('A', 64).AsMemory(), timeout.Token);
            await pipe.WaitForConnectionAsync(timeout.Token);
            await Wire.ReadAsync(pipe, timeout.Token);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version + versionOffset, FlowId: "orders", Generation: "generation"), timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        }
    }

    [Fact]
    public void AuthenticationRejectsWrongCredentialProcessOrProtocol()
    {
        var hello = new WorkerMessage("hello", Wire.Version, Token: new string('A', 64), ProcessId: 123);
        WorkerProcess.ValidateHello(hello, 123, new string('A', 64));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Token = new string('B', 64) }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { ProcessId = 124 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Version = Wire.Version + 1 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Version = Wire.Version - 1 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Type = "ready" }, 123, new string('A', 64)));
    }

    [Fact]
    public async Task ProtocolRejectsOversizedAndTruncatedFrames()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, Wire.MaxFrameBytes + 1);
        await using var oversized = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(oversized, default));
        await using var truncated = new MemoryStream([0, 0, 0, 5, 1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(truncated, default));
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(output,
            new WorkerMessage("ping", Wire.Version, FlowId: new string('a', Wire.MaxFrameBytes)), default));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task ProtocolRejectsAmbiguousSettingsOnReadAndWrite()
    {
        var message = new WorkerMessage("invoke-parse-stage", Wire.Version,
            Settings: new Dictionary<string, string> { ["key"] = "one", ["KEY"] = "two" });
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(output, message, default));
        Assert.Equal(0, output.Length);
        var body = System.Text.Encoding.UTF8.GetBytes($"{{\"type\":\"invoke-parse-stage\",\"version\":{Wire.Version},\"settings\":{{\"key\":\"one\",\"KEY\":\"two\"}}}}");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await using var input = new MemoryStream();
        await input.WriteAsync(header);
        await input.WriteAsync(body);
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(input, default));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("retry")]
    [InlineData("settingsCaseInsensitive")]
    public async Task ProtocolRejectsMissingStepFields(string field)
    {
        var message = new WorkerMessage("invoke-fetch-stage", Wire.Version,
            Step: new WorkerStageStep("source", new WorkerReceiptRetry(null, 123, 2, null), true));
        var json = System.Text.Json.JsonSerializer.SerializeToNode(message, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        json["step"]!.AsObject().Remove(field);
        var body = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await using var input = new MemoryStream();
        await input.WriteAsync(header);
        await input.WriteAsync(body);
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(input, default));
    }

    [Fact]
    public async Task ProtocolBoundsStepNameAndHonorsSettingsComparer()
    {
        var settings = new Dictionary<string, string>(StringComparer.Ordinal) { ["key"] = "one", ["KEY"] = "two" };
        var message = new WorkerMessage("invoke-fetch-stage", Wire.Version, Settings: settings,
            Step: new WorkerStageStep(new string('n', 1024), new WorkerReceiptRetry(null, long.MinValue, 2, long.MaxValue), false));
        await using var output = new MemoryStream();
        await Wire.WriteAsync(output, message, default);
        output.Position = 0;
        var decoded = await Wire.ReadAsync(output, default);
        Assert.Equal(message.Step, decoded.Step);
        Assert.Equal("one", decoded.Settings!["key"]);
        Assert.Equal("two", decoded.Settings["KEY"]);
        foreach (var invalid in new[]
        {
            message with { Step = message.Step! with { Name = new string('n', 1025) } },
            message with { Step = message.Step! with { SettingsCaseInsensitive = true } }
        })
        {
            await using var destination = new MemoryStream();
            await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(destination, invalid, default));
            Assert.Equal(0, destination.Length);
        }
    }

    [Fact]
    public async Task ProtocolBoundsAndRoundTripsDeliveryFailures()
    {
        var failures = Enumerable.Repeat("", Wire.MaxDeliveryFailures - 1).Append(new string('x', Wire.MaxDeliveryFailureLength)).ToArray();
        var message = new WorkerMessage("stage-completed", Wire.Version, StageContext: new WorkerStageContext(DeliveryFailures: failures));
        await using var exact = new MemoryStream();
        await Wire.WriteAsync(exact, message, default);
        exact.Position = 0;
        Assert.Equal(failures, (await Wire.ReadAsync(exact, default)).StageContext!.DeliveryFailures);

        foreach (var invalid in new IReadOnlyList<string>[]
        {
            Enumerable.Repeat("failure", Wire.MaxDeliveryFailures + 1).ToArray(),
            [new string('x', Wire.MaxDeliveryFailureLength + 1)],
            [null!],
            Enumerable.Repeat(new string('x', Wire.MaxDeliveryFailureLength), 16).ToArray()
        })
        {
            var invalidMessage = message with { StageContext = new WorkerStageContext(DeliveryFailures: invalid) };
            await using var destination = new MemoryStream();
            await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(destination, invalidMessage, default));
            Assert.Equal(0, destination.Length);
        }

        var body = System.Text.Encoding.UTF8.GetBytes($"{{\"type\":\"stage-completed\",\"version\":{Wire.Version},\"stageContext\":{{\"deliveryFailures\":[null]}}}}");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await using var invalidInput = new MemoryStream();
        await invalidInput.WriteAsync(header);
        await invalidInput.WriteAsync(body);
        invalidInput.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(invalidInput, default));
    }

    [Fact]
    public async Task ProtocolEnforcesExactSerializedFrameLimitBeforeWriting()
    {
        var settings = Enumerable.Range(0, 16).ToDictionary(index => $"key-{index}", _ => new string('x', 4000));
        settings["padding"] = "";
        var message = new WorkerMessage("invoke-parse-stage", Wire.Version, Settings: settings);
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var baseline = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(message, options).Length;
        var padding = Wire.MaxFrameBytes - baseline;
        Assert.InRange(padding, 0, 4095);
        settings["padding"] = new string('x', padding);
        await using var exact = new MemoryStream();
        await Wire.WriteAsync(exact, message, default);
        Assert.Equal(Wire.MaxFrameBytes + sizeof(int), exact.Length);
        exact.Position = 0;
        Assert.Equal(settings, (await Wire.ReadAsync(exact, default)).Settings);
        settings["padding"] += "x";
        await using var oversized = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(oversized, message, default));
        Assert.Equal(0, oversized.Length);
    }
}
