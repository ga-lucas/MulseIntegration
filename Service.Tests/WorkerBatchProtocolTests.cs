using System.IO.Pipes;
using System.Security.Cryptography;
using Mulse.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerBatchProtocolTests
{
    [Fact]
    public async Task EnvelopeAndTenMiBPayloadRoundTripOverNamedPipe()
    {
        var payloadBytes = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        var metadata = new Dictionary<string, string> { ["sourceId"] = "feed-a", ["correlation"] = "batch-1" };
        var receipt = new Dictionary<string, string> { ["cursor"] = "42" };
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("records.bin", "application/octet-stream", payloadBytes.Length, metadata)], receipt);
        var name = "mulse-batch-test-" + Guid.NewGuid().ToString("N");
        await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var accept = server.WaitForConnectionAsync(timeout.Token);
        await client.ConnectAsync(timeout.Token);
        await accept;

        var incomingEnvelope = WorkerBatchProtocol.ReadEnvelopeAsync(server, timeout.Token);
        await WorkerBatchProtocol.WriteEnvelopeAsync(client, envelope, timeout.Token);
        var received = await incomingEnvelope;
        Assert.Single(received.Payloads);
        Assert.Equal("records.bin", received.Payloads[0].Name);
        Assert.Equal("application/octet-stream", received.Payloads[0].ContentType);
        Assert.Equal(payloadBytes.Length, received.Payloads[0].Length);
        Assert.Equal(metadata, received.Payloads[0].Metadata);
        Assert.Equal(receipt, received.SourceReceipt);

        await using var source = new MemoryStream(payloadBytes, writable: false);
        var incomingPayload = new MemoryStream();
        var read = WorkerBatchProtocol.ReadPayloadsAsync(server, [incomingPayload], received, timeout.Token);
        await WorkerBatchProtocol.WritePayloadsAsync(client, [source], envelope, timeout.Token);
        await read;
        Assert.Equal(payloadBytes, incomingPayload.ToArray());
    }

    [Fact]
    public async Task EnvelopeRejectsInvalidMetadataAndPayloadBudgets()
    {
        await using var output = new MemoryStream();
        var tooManyMetadata = Enumerable.Range(0, WorkerBatchProtocol.MaxMetadataEntries + 1)
            .ToDictionary(index => $"key-{index}", _ => "value");
        var invalid = new WorkerBatchEnvelope([new WorkerPayloadDescriptor("input", "text/plain", 0, tooManyMetadata)]);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerBatchProtocol.WriteEnvelopeAsync(output, invalid, TestContext.Current.CancellationToken));
        Assert.Equal(0, output.Length);

        var oversizeBatch = new WorkerBatchEnvelope(
        [
            new WorkerPayloadDescriptor("first", "application/octet-stream", WorkerPayloadTransfer.MaxPayloadBytes, new Dictionary<string, string>()),
            new WorkerPayloadDescriptor("second", "application/octet-stream", 1, new Dictionary<string, string>())
        ]);
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerBatchProtocol.WriteEnvelopeAsync(output, oversizeBatch, TestContext.Current.CancellationToken));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public async Task DescriptorLengthMismatchIsRejectedBeforePayloadIsWritten()
    {
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("input", "text/plain", 5, new Dictionary<string, string>())]);
        await using var encoded = new MemoryStream();
        await using var shortPayload = new MemoryStream([1, 2, 3]);
        await WorkerPayloadTransfer.WriteAsync(encoded, shortPayload, shortPayload.Length, TestContext.Current.CancellationToken);
        encoded.Position = 0;
        await using var destination = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => WorkerBatchProtocol.ReadPayloadsAsync(encoded, [destination], envelope, TestContext.Current.CancellationToken));
        Assert.Equal(0, destination.Length);
    }
}
