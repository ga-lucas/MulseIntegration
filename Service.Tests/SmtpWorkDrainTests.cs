using System.Net;
using System.Net.Mail;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.CompatibilityPack;
using Mulse.Modules.Execution;

namespace Service.Tests;

public sealed class SmtpWorkDrainTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendRemainsActiveUntilSmtpResponseEvenWhenCancelled(bool cancel)
    {
        await using var relay = new SmtpRelay();
        var context = new FlowExecutionContext("mail", "execution", DateTimeOffset.UtcNow);
        using var cancellation = new CancellationTokenSource();
        var send = new SmtpEmailDeliverModule().DeliverAsync(context, Input(), Step(relay.Port), cancellation.Token);
        await relay.MessageReceived.WaitAsync(TimeSpan.FromSeconds(15));
        if (cancel)
        {
            cancellation.Cancel();
            Assert.NotSame(send, await Task.WhenAny(send, Task.Delay(250)));
        }
        var drain = context.Work.CloseAndDrainAsync();
        Assert.False(drain.IsCompleted);
        relay.Respond(accept: true);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => send.WaitAsync(TimeSpan.FromSeconds(15)));
        else await send.WaitAsync(TimeSpan.FromSeconds(15));
        await drain.WaitAsync(TimeSpan.FromSeconds(15));
        await relay.Completion.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task RefusedSmtpConnectionRemainsKnownNotSent()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var context = new FlowExecutionContext("mail", "execution", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<DeliveryNotSentException>(() => new SmtpEmailDeliverModule().DeliverAsync(context, Input(), Step(port), default));
        await context.Work.CloseAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task LateAuthenticationStatusIsNotProofThatTheMessageWasNeverSent()
    {
        await using var relay = new SmtpRelay();
        var context = new FlowExecutionContext("mail", "execution", DateTimeOffset.UtcNow);
        var send = new SmtpEmailDeliverModule().DeliverAsync(context, Input(), Step(relay.Port), default);
        await relay.MessageReceived.WaitAsync(TimeSpan.FromSeconds(15));
        relay.RejectAfterData();
        var error = await Assert.ThrowsAsync<SmtpException>(() => send.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(SmtpStatusCode.MustIssueStartTlsFirst, error.StatusCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => context.Work.CloseAndDrainAsync());
        await relay.Completion.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SmtpCancellationOrLostResponseHoldsExecutionAndLeavesIndependentFlowUsable(bool cancel)
    {
        await using var relay = new SmtpRelay();
        using var fixture = new WorkspacePersistenceTests.DatabaseFixture("Sqlite");
        var pair = fixture.Journal();
        var mail = new PipelineDefinition
        {
            Id = "mail", Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }],
            Deliveries = [new() { Render = new() { Module = "render" }, Delivers = [new() { Deliver = Step(relay.Port) }] }]
        };
        var independent = new PipelineDefinition
        {
            Id = "independent", Fetches = [new() { Id = "source", Fetch = new() { Module = "fetch" } }],
            Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "parse" } }]
        };
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fetch", (_, _, _, _) => Task.FromResult(Input())))
            .AddParse(DelegateModuleFactory.PassthroughParse("parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("render"))
            .AddDeliver(new SmtpEmailDeliverModule());
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(mail, independent), catalog,
            new FlowOrchestrationStateStore(pair.Store), new FlowRetryStateStore(pair.Store), new ConfigValueResolver(pair.Store),
            TimeProvider.System, NullLogger<FlowRuntime>.Instance, pair.Journal);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var execution = runtime.ExecuteAsync(mail.Id, cancellation.Token);
        await relay.MessageReceived.WaitAsync(timeout.Token);
        if (cancel)
        {
            cancellation.Cancel();
            Assert.NotSame(execution, await Task.WhenAny(execution, Task.Delay(250, timeout.Token)));
        }
        using (var before = fixture.Factory.CreateDbContext())
            Assert.Equal("InFlight", (await before.Deliveries.SingleAsync(timeout.Token)).State);
        Assert.Equal(FlowExecutionOutcome.Completed, (await runtime.ExecuteAsync(independent.Id, timeout.Token)).Outcome);
        relay.Respond(accept: cancel);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => execution.WaitAsync(timeout.Token));
        await relay.Completion.WaitAsync(timeout.Token);
        using var after = fixture.Factory.CreateDbContext();
        Assert.Equal("Unknown", (await after.Deliveries.SingleAsync(timeout.Token)).State);
        Assert.Equal(cancel ? "Held" : "OwnershipUncertain", (await after.Executions.SingleAsync(row => row.FlowId == mail.Id, timeout.Token)).State);
        await Assert.ThrowsAsync<FlowDurabilityException>(() => runtime.ExecuteAsync(mail.Id, timeout.Token));
    }

    private static IntegrationBatch Input() => new([new("message.txt", BinaryData.FromString("hello"), "text/plain", new Dictionary<string, string>())]);

    private static ModuleStepDefinition Step(int port) => new()
    {
        Module = "smtp-email-deliver",
        Settings = new() { ["host"] = "127.0.0.1", ["port"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["from"] = "sender@example.test", ["to"] = "recipient@example.test", ["attachPayload"] = "false" }
    };

    private sealed class SmtpRelay : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<string?> _response = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SmtpRelay()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Completion = RunAsync(_stop.Token);
        }

        public int Port { get; }
        public Task MessageReceived => _received.Task;
        public Task Completion { get; }
        public void Respond(bool accept) => _response.TrySetResult(accept ? "250 accepted" : null);
        public void RejectAfterData() => _response.TrySetResult("530 authentication required");

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken);
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            using var writer = new StreamWriter(stream, Encoding.ASCII, leaveOpen: true) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 localhost ready");
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 send message");
                    while ((line = await reader.ReadLineAsync(cancellationToken)) is not null && line != ".") { }
                    if (line is null) throw new IOException("SMTP client disconnected before completing the message.");
                    _received.TrySetResult();
                    var response = await _response.Task.WaitAsync(cancellationToken);
                    if (response is not null) await writer.WriteLineAsync(response);
                    return;
                }
                await writer.WriteLineAsync("250 ok");
            }
            throw new IOException("SMTP client disconnected before sending a message.");
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await Completion; }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
            _stop.Dispose();
        }
    }
}
