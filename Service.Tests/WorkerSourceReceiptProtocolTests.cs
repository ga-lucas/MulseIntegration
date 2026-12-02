using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mulse.Modules.Execution;
using Mulse.Modules.Pipeline;
using Mulse.WorkerProtocol;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerSourceReceiptProtocolTests
{
    private static WorkerSourceReceipt Receipt(string id = "receipt") => new(id, "fetch", "file-source", null,
        new Dictionary<string, string> { ["path"] = "input" }, true,
        new WorkerReceiptRetry(null, 123, 2, null), new Dictionary<string, string> { ["files"] = "identity" }, false);

    [Fact]
    public async Task ReceiptRoundTripPreservesPolicyComparersOrderAndPendingDuplicates()
    {
        var first = Receipt("active");
        var message = new WorkerMessage("stage-completed", Wire.Version, StageContext: new WorkerStageContext(
            SourceReceipts: [first], PendingSourceReceipts: [Receipt("pending"), Receipt("pending")]));
        await using var stream = new MemoryStream();
        await Wire.WriteAsync(stream, message, default);
        stream.Position = 0;
        var snapshot = (await Wire.ReadAsync(stream, default)).StageContext!;
        var context = Mulse.FlowWorker.WorkerStageContextMapper.Create("flow", "execution", DateTimeOffset.UnixEpoch, snapshot);
        var receipt = Assert.Single(context.SourceReceipts);
        Assert.Equal("active", receipt.Id);
        Assert.Equal("fetch", receipt.FetchNodeId);
        Assert.Equal("file-source", receipt.Step.Module);
        Assert.Null(receipt.Step.Name);
        Assert.Equal("input", receipt.Step.Settings["PATH"]);
        Assert.Null(receipt.Step.Retry!.MaxAttempts);
        Assert.Equal(TimeSpan.FromTicks(123), receipt.Step.Retry.Delay);
        Assert.Equal(RetryBackoffKind.Exponential, receipt.Step.Retry.Backoff);
        Assert.Null(receipt.Step.Retry.MaxDelay);
        Assert.Equal("identity", receipt.Data["files"]);
        Assert.False(receipt.Data.ContainsKey("FILES"));
        Assert.Equal(new[] { "pending", "pending" }, context.PendingSourceReceipts.Select(value => value.Id));
        var reencoded = Mulse.FlowWorker.WorkerStageContextMapper.Capture(context);
        Assert.True(reencoded.SourceReceipts![0].SettingsCaseInsensitive);
        Assert.False(reencoded.SourceReceipts[0].DataCaseInsensitive);
        Assert.Equal(first.Retry, reencoded.SourceReceipts[0].Retry);
        Assert.Equal(2, reencoded.PendingSourceReceipts!.Count);
    }

    [Fact]
    public async Task ReceiptLimitsApplyToBothListsAndDictionaries()
    {
        var receipts = Enumerable.Range(0, Wire.MaxSourceReceipts).Select(index => Receipt($"id-{index}")).ToArray();
        var entries = Enumerable.Range(0, Wire.MaxReceiptEntries).ToDictionary(index => $"key-{index}", _ => "value");
        var largeIdentity = Receipt(new string('i', 1024)) with
        {
            FetchNodeId = new string('n', 256), Module = new string('m', 256), Name = new string('s', 1024),
            Settings = entries, Data = new Dictionary<string, string> { [new string('k', 256)] = new string('v', 4096) }, Retry = null
        };
        var cases = new[]
        {
            new WorkerStageContext(PendingSourceReceipts: receipts),
            new WorkerStageContext(SourceReceipts: [largeIdentity]),
            new WorkerStageContext(PendingSourceReceipts: [largeIdentity with { Settings = new Dictionary<string, string>(), Data = entries }])
        };
        foreach (var context in cases)
        {
            await using var stream = new MemoryStream();
            await Wire.WriteAsync(stream, new WorkerMessage("stage-completed", Wire.Version, StageContext: context), default);
            stream.Position = 0;
            Assert.NotNull((await Wire.ReadAsync(stream, default)).StageContext);
        }
        var tooMany = receipts.Append(Receipt("extra")).ToArray();
        var invalidReceipts = new[]
        {
            largeIdentity with { Id = new string('i', 1025) },
            largeIdentity with { FetchNodeId = new string('n', 257) },
            largeIdentity with { Module = new string('m', 257) },
            largeIdentity with { Name = new string('s', 1025) },
            largeIdentity with { Settings = new Dictionary<string, string> { [new string('k', 257)] = "v" } },
            largeIdentity with { Settings = null! },
            largeIdentity with { Settings = Enumerable.Range(0, Wire.MaxReceiptEntries + 1).ToDictionary(index => $"key-{index}", _ => "v") }
        };
        Assert.Throws<InvalidDataException>(() => Wire.ValidateMessage(new WorkerMessage("stage-completed", Wire.Version,
            StageContext: new WorkerStageContext(PendingSourceReceipts: tooMany))));
        foreach (var receipt in invalidReceipts)
            Assert.Throws<InvalidDataException>(() => Wire.ValidateMessage(new WorkerMessage("stage-completed", Wire.Version,
                StageContext: new WorkerStageContext(PendingSourceReceipts: [receipt]))));
    }

    [Fact]
    public async Task InvalidReceiptsFailBeforeWritingAndValidBoundarySucceeds()
    {
        var first = Receipt();
        var atLimit = Enumerable.Range(0, Wire.MaxSourceReceipts).Select(index => Receipt($"id-{index}")).ToArray();
        var valid = new WorkerMessage("stage-completed", Wire.Version, StageContext: new WorkerStageContext(SourceReceipts: atLimit));
        await using var output = new MemoryStream();
        await Wire.WriteAsync(output, valid, default);
        output.Position = 0;
        Assert.Equal(Wire.MaxSourceReceipts, (await Wire.ReadAsync(output, default)).StageContext!.SourceReceipts!.Count);

        var ambiguous = new Dictionary<string, string> { ["key"] = "a", ["KEY"] = "b" };
        var invalid = new WorkerStageContext[]
        {
            new(SourceReceipts: [first, first]),
            new(SourceReceipts: Enumerable.Range(0, Wire.MaxSourceReceipts + 1).Select(index => Receipt($"id-{index}")).ToArray()),
            new(PendingSourceReceipts: [null!]),
            new(SourceReceipts: [first with { Id = "" }]),
            new(SourceReceipts: [first with { Data = null! }]),
            new(SourceReceipts: [first with { Settings = ambiguous, SettingsCaseInsensitive = true }]),
            new(SourceReceipts: [first with { Data = ambiguous, DataCaseInsensitive = true }]),
            new(SourceReceipts: [first with { Data = new Dictionary<string, string> { ["data"] = new string('x', 4097) } }]),
            new(SourceReceipts: [first with { Data = Enumerable.Range(0, Wire.MaxReceiptEntries + 1).ToDictionary(index => $"key-{index}", _ => "value") }]),
            new(SourceReceipts: [first with { Data = Enumerable.Range(0, 16).ToDictionary(index => $"key-{index}", _ => new string('x', 4096)) }])
        };
        foreach (var context in invalid)
        {
            await using var destination = new MemoryStream();
            await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(destination,
                new WorkerMessage("stage-completed", Wire.Version, StageContext: context), default));
            Assert.Equal(0, destination.Length);
        }
        var caseSensitive = first with { Settings = ambiguous, SettingsCaseInsensitive = false };
        Wire.ValidateMessage(new WorkerMessage("stage-completed", Wire.Version,
            StageContext: new WorkerStageContext(SourceReceipts: [caseSensitive])));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("retry")]
    [InlineData("settingsCaseInsensitive")]
    [InlineData("dataCaseInsensitive")]
    public async Task MissingReceiptFieldsAreRejectedOnRead(string field)
    {
        var message = new WorkerMessage("stage-completed", Wire.Version,
            StageContext: new WorkerStageContext(SourceReceipts: [Receipt()]));
        var json = JsonSerializer.SerializeToNode(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        json["stageContext"]!["sourceReceipts"]![0]!.AsObject().Remove(field);
        var payload = JsonSerializer.SerializeToUtf8Bytes(json);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await using var input = new MemoryStream();
        await input.WriteAsync(header);
        await input.WriteAsync(payload);
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(input, default));
    }

    [Theory]
    [InlineData("maxAttempts")]
    [InlineData("delayTicks")]
    [InlineData("backoff")]
    [InlineData("maxDelayTicks")]
    public async Task MissingRetryFieldsAreRejectedOnRead(string field)
    {
        var message = new WorkerMessage("stage-completed", Wire.Version,
            StageContext: new WorkerStageContext(SourceReceipts: [Receipt()]));
        var json = JsonSerializer.SerializeToNode(message, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        json["stageContext"]!["sourceReceipts"]![0]!["retry"]!.AsObject().Remove(field);
        var payload = JsonSerializer.SerializeToUtf8Bytes(json);
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await using var input = new MemoryStream();
        await input.WriteAsync(header);
        await input.WriteAsync(payload);
        input.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(input, default));
    }

    [Fact]
    public void UnsupportedComparersAndInvalidCountsAreRejectedByMapper()
    {
        var context = new FlowExecutionContext("flow", "execution", DateTimeOffset.UnixEpoch);
        context.RegisterSourceReceipt(new("receipt", "fetch", new ModuleStepDefinition { Module = "source" },
            new Dictionary<string, string>(StringComparer.InvariantCultureIgnoreCase)));
        Assert.Throws<NotSupportedException>(() => Mulse.FlowWorker.WorkerStageContextMapper.Capture(context));
        var oversized = new FlowExecutionContext("flow", "execution", DateTimeOffset.UnixEpoch)
        {
            PendingSourceReceipts = Enumerable.Range(0, Wire.MaxSourceReceipts + 1)
                .Select(index => new FetchProcessingReceipt($"id-{index}", "fetch", new() { Module = "source" }, new())).ToArray()
        };
        Assert.Throws<InvalidDataException>(() => Mulse.FlowWorker.WorkerStageContextMapper.Capture(oversized));
    }
}
