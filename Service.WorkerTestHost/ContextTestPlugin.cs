using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;

namespace Service.WorkerTestHost;

public sealed class ContextTestInstaller : IModuleInstaller
{
    public void Install(IModuleRegistryBuilder builder)
    {
        builder.AddFetch<ContextTestFetch>();
        builder.AddFetch<OutcomeTestFetch>();
        builder.AddFetch<StatefulRootTestFetch>();
        builder.AddParse<DeliveryFailureTestParser>();
        builder.AddDeliver<WorkerMarkerDeliver>();
        builder.AddDeliver<WorkerResponseDeliver>();
        builder.AddOrchestrationAugment<ContextTestAugment>();
        if (File.Exists(Path.Combine(Path.GetDirectoryName(typeof(ContextTestInstaller).Assembly.Location)!, "activation-cleanup-test")))
        {
            builder.AddOrchestrationAugment<FirstCleanupTestAugment>();
            builder.AddOrchestrationAugment<SecondCleanupTestAugment>();
            builder.AddOrchestrationAugment<DuplicateCleanupTestAugment>();
        }
    }
}

public sealed class ContextTestFetch : IFetchModule
{
    public ModuleDescriptor Descriptor { get; } = new("test-context-fetch", "Context test fetch", ModuleKind.Fetch, "Tests worker fetch stages.");

    public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = step.Settings.GetValueOrDefault("mode");
        if (mode is "tracked" or "tracked-fail")
        {
            TrackedTestWork.Start(context, step.Settings["signal"]);
            if (mode == "tracked-fail") throw new InvalidOperationException("Fetch failed while registered work was running.");
            return Task.FromResult(IntegrationBatch.Empty);
        }
        if (mode == "marker")
        {
            File.WriteAllText(step.Settings["marker"], "invoked");
            return Task.FromResult(IntegrationBatch.Empty);
        }
        if (mode == "fail") throw new InvalidOperationException("Fetch failed.");
        if (mode == "step-exact" && (step.Name != "Orders source" || step.Retry is not { MaxAttempts: null, Backoff: RetryBackoffKind.Exponential }
            || step.Retry.Delay != TimeSpan.FromTicks(1234567) || step.Retry.MaxDelay != TimeSpan.FromTicks(7654321)
            || step.Settings["Key"] != "first" || step.Settings["KEY"] != "second" || step.Settings.ContainsKey("key")))
            throw new InvalidOperationException("Fetch step details were not restored.");
        if (mode == "step-null" && (step.Name is not null || step.Retry is not null || step.Settings["VALUE"] != "case-insensitive"))
            throw new InvalidOperationException("Default fetch step details were not restored.");
        if (mode == "step-alternate" && (step.Name != "" || step.Retry is not { MaxAttempts: 3, Backoff: RetryBackoffKind.Linear, MaxDelay: null }
            || step.Retry.Delay != TimeSpan.Zero || step.Settings["VALUE"] != "case-insensitive"))
            throw new InvalidOperationException("Alternate fetch step details were not restored.");
        if (input.Payloads.Count != 1 || input.Payloads[0].Metadata["sourceId"] != "upstream")
            throw new InvalidOperationException("Fetch input was not restored.");
        context.RecordDeliveryFailure("fetch context");
        return Task.FromResult(new IntegrationBatch([new("fetched.txt", input.Payloads[0].Content, "text/plain",
            new Dictionary<string, string> { ["flow"] = context.FlowId, ["execution"] = context.ExecutionId })])
            { SourceReceipt = new Dictionary<string, string> { ["cursor"] = "42" } });
    }
}

public sealed class StatefulRootTestFetch : IFetchModule
{
    public ModuleDescriptor Descriptor { get; } = new("test-stateful-root-fetch", "Stateful root test fetch", ModuleKind.Fetch, "Tests unsupported prototype state.");

    public async Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = step.Settings.GetValueOrDefault("mode");
        if (mode == "empty") return IntegrationBatch.Empty;
        if (mode == "wait")
        {
            await using var signal = new System.IO.Pipes.NamedPipeClientStream(".", step.Settings["signal"],
                System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
            await signal.ConnectAsync(cancellationToken);
            await signal.WriteAsync(new byte[] { 1 }, cancellationToken);
            var response = new byte[1];
            await signal.ReadExactlyAsync(response, cancellationToken);
            if (response[0] != 1) throw new InvalidDataException("Invalid test synchronization response.");
        }
        else context.RecordDeliveryFailure("state requiring handling");
        return new IntegrationBatch([new("input.json", BinaryData.FromString("{}"), "application/json", new Dictionary<string, string>())]);
    }
}

public sealed class OutcomeTestFetch : IFetchOutcomeModule
{
    public ModuleDescriptor Descriptor { get; } = new("test-outcome-fetch", "Outcome test fetch", ModuleKind.Fetch, "Tests unsupported fetch outcomes.");

    public Task<IntegrationBatch> FetchAsync(FlowExecutionContext context, IntegrationBatch input, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        File.WriteAllText(step.Settings["marker"], "invoked");
        return Task.FromResult(IntegrationBatch.Empty);
    }

    public Task OnProcessingCompletedAsync(FlowExecutionContext context, FetchProcessingReceipt receipt, FetchProcessingOutcome outcome, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Unsupported callback was invoked.");
}

public sealed class DeliveryFailureTestParser : IParseModule
{
    public ModuleDescriptor Descriptor { get; } = new("test-delivery-failure-parse", "Delivery failure test parser",
        ModuleKind.Parse, "Tests worker delivery failure propagation.");

    public Task<IntegrationBatch> ParseAsync(FlowExecutionContext context, IntegrationBatch batch,
        ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (step.Settings.GetValueOrDefault("mode") == "receipt")
            context.RegisterSourceReceipt(new("parser-receipt", "parser-node", new() { Module = "source" }, new()));
        else context.RecordDeliveryFailure("parser failure");
        return Task.FromResult(batch);
    }
}

public sealed class WorkerMarkerDeliver : IDeliverModule
{
    public ModuleDescriptor Descriptor { get; } = new("test-worker-marker-deliver", "Worker marker deliver",
        ModuleKind.Deliver, "Writes a marker for worker delivery integration tests.");

    public Task DeliverAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (step.Settings.GetValueOrDefault("mode") == "verify-case"
            && (step.Settings["MARKER"] != step.Settings["marker"] || batch.Payloads[0].Metadata["SOURCEID"] != "records"))
            throw new InvalidOperationException("Continuation comparer semantics were not restored.");
        if (step.Settings.GetValueOrDefault("mode") == "verify-ordinal"
            && (step.Settings.ContainsKey("MARKER") || batch.Payloads[0].Metadata["SOURCEID"] != "records"))
            throw new InvalidOperationException("Continuation comparer semantics were not restored.");
        File.AppendAllText(step.Settings["marker"], $"{context.FlowId}|{context.ExecutionId}|{batch.Count}{Environment.NewLine}");
        if (step.Settings.GetValueOrDefault("mode") == "tracked")
            TrackedTestWork.Start(context, step.Settings["signal"]);
        if (step.Settings.GetValueOrDefault("mode") == "fail-after-write")
            throw new IOException("Synthetic failure after the destination effect.");
        return Task.CompletedTask;
    }
}

internal static class TrackedTestWork
{
    public static void Start(FlowExecutionContext context, string signalName)
    {
        var effect = context.Work.RegisterExternalEffect();
        _ = Task.Run(async () =>
        {
            using (effect)
            {
                await using var signal = new System.IO.Pipes.NamedPipeClientStream(".", signalName,
                    System.IO.Pipes.PipeDirection.InOut, System.IO.Pipes.PipeOptions.Asynchronous);
                await signal.ConnectAsync();
                await signal.WriteAsync(new byte[] { 1 });
                var result = new byte[1];
                await signal.ReadExactlyAsync(result);
                if (result[0] == 1) effect.ConfirmExternalEffectSettled();
                else effect.MarkUncertain();
            }
        });
    }
}

public sealed class WorkerResponseDeliver : IRequestResponseDeliverModule
{
    public ModuleDescriptor Descriptor { get; } = new("test-worker-response-deliver", "Worker response deliver",
        ModuleKind.Deliver, "Verifies unsupported response delivery is rejected before invocation.");

    public Task DeliverAsync(FlowExecutionContext context, IntegrationBatch batch, ModuleStepDefinition step,
        CancellationToken cancellationToken) => throw new InvalidOperationException("The unsupported deliver was invoked.");

    public Task<IntegrationBatch> DeliverAndCaptureResponseAsync(FlowExecutionContext context, IntegrationBatch batch,
        ModuleStepDefinition step, CancellationToken cancellationToken)
        => throw new InvalidOperationException("The unsupported response deliver was invoked.");
}

public sealed class ContextTestAugment : IOrchestrationAugmentModule, IDisposable
{
    private bool _failDispose;
    public ModuleDescriptor Descriptor { get; } = new("test-context-augment", "Context test augment",
        ModuleKind.OrchestrationAugment, "Tests worker stage context transfer.");

    public async Task<IntegrationBatch> AugmentAsync(FlowExecutionContext context, IntegrationBatch batch,
        ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = step.Settings.GetValueOrDefault("mode", "write");
        if (mode == "write")
        {
            var state = new Dictionary<string, string>(context.OrchestrationState, StringComparer.OrdinalIgnoreCase)
            {
                ["stage"] = "augmented"
            };
            context.ReplaceOrchestrationState(state);
            context.SetOrchestrationInstance("instance-1", "correlation-1", "bookmark-1", true);
            context.MarkCheckpointForCompletion(context.FlowId, "checkpoint-1");
            context.Suspend("waiting");
        }
        else if (mode == "verify")
        {
            if (context.OrchestrationState.GetValueOrDefault("stage") != "augmented"
                || context.OrchestrationState.GetValueOrDefault("initial") != "present"
                || context.OrchestrationInstanceId != "instance-1" || context.OrchestrationCorrelationKey != "correlation-1"
                || context.OrchestrationBookmark != "bookmark-1" || !context.IsResumedOrchestration
                || context.Disposition != FlowExecutionDisposition.Suspended || context.SuspensionReason != "waiting"
                || context.PendingCheckpointCompletion != (context.FlowId, "checkpoint-1"))
                throw new InvalidOperationException("The previous stage context was not restored.");
        }
        else if (mode == "unsupported")
        {
            context.CaptureResponse(batch);
        }
        else if (mode == "oversized")
        {
            context.ReplaceOrchestrationState(Enumerable.Range(0, 20)
                .ToDictionary(index => $"key-{index}", _ => new string('x', 4096)));
        }
        else if (mode == "delivery-write")
        {
            context.RecordDeliveryFailure("new failure");
            context.RecordDeliveryFailure("new failure");
        }
        else if (mode == "delivery-verify")
        {
            if (!context.DeliveryFailures.SequenceEqual(["prior failure", "new failure", "new failure"]))
                throw new InvalidOperationException("Delivery failures were not preserved.");
        }
        else if (mode == "delivery-noop") return batch;
        else if (mode == "delivery-oversized")
        {
            context.RecordDeliveryFailure(new string('x', 4097));
        }
        else if (mode == "delivery-exact")
        {
            for (var index = 0; index < 127; index++) context.RecordDeliveryFailure("");
            context.RecordDeliveryFailure(new string('x', 4096));
        }
        else if (mode == "delivery-too-many")
        {
            for (var index = 0; index < 129; index++) context.RecordDeliveryFailure("failure");
        }
        else if (mode == "delivery-frame-oversized")
        {
            for (var index = 0; index < 16; index++) context.RecordDeliveryFailure(new string('x', 4096));
        }
        else if (mode == "receipt-write")
        {
            if (context.SourceReceipts.Count != 1 || context.PendingSourceReceipts.Count != 1
                || context.SourceReceipts[0].Data["FILES"] != "active"
                || context.PendingSourceReceipts[0].Data["files"] != "pending"
                || context.SourceReceipts[0].Step.Settings["PATH"] != "source-path"
                || context.SourceReceipts[0].Step.Retry?.Backoff != RetryBackoffKind.Exponential)
                throw new InvalidOperationException("Receipt context was not restored.");
            context.SourceReceipts[0].Data["files"] = "changed";
            context.PendingSourceReceipts[0].Data["files"] = "pending-changed";
            context.RegisterSourceReceipt(new("active", "ignored", new() { Module = "ignored" }, new()));
            context.RegisterSourceReceipt(new("added", "source-2", new() { Module = "source" }, new() { ["id"] = "new" }));
        }
        else if (mode == "receipt-verify")
        {
            if (context.SourceReceipts.Count != 2 || context.SourceReceipts[0].Data["FILES"] != "changed"
                || context.SourceReceipts[1].Id != "added" || context.PendingSourceReceipts.Count != 1
                || context.PendingSourceReceipts[0].Data["files"] != "pending-changed")
                throw new InvalidOperationException("Receipt context was not preserved.");
        }
        else if (mode == "receipt-oversized")
        {
            context.RegisterSourceReceipt(new("large", "source", new() { Module = "source" }, new() { ["files"] = new string('x', 4097) }));
        }
        else if (mode == "receipt-comparer")
        {
            context.RegisterSourceReceipt(new("custom", "source", new() { Module = "source" }, new(StringComparer.InvariantCultureIgnoreCase)));
        }
        else if (mode == "receipt-too-many")
        {
            for (var index = 0; index < 129; index++)
                context.RegisterSourceReceipt(new($"receipt-{index}", "source", new() { Module = "source" }, new()));
        }
        else if (mode is "hang" or "block" or "wait")
        {
            await using var signal = new System.IO.Pipes.NamedPipeClientStream(".", step.Settings["signal"],
                mode == "wait" ? System.IO.Pipes.PipeDirection.InOut : System.IO.Pipes.PipeDirection.Out,
                System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
            await signal.ConnectAsync(cancellationToken);
            await signal.WriteAsync(new byte[] { 1 }, cancellationToken);
            if (mode == "block") Thread.Sleep(Timeout.Infinite);
            else if (mode == "hang") await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            else await signal.ReadExactlyAsync(new byte[1], cancellationToken);
        }
        else if (mode == "exit") Environment.Exit(73);
        else if (mode == "dispose-fail") _failDispose = true;
        else throw new InvalidOperationException("Unexpected test mode.");
        return batch;
    }

    public void Dispose()
    {
        if (_failDispose) throw new InvalidOperationException("Test plugin disposal failed.");
    }
}

public abstract class CleanupTestAugment(string id) : IOrchestrationAugmentModule, IDisposable
{
    public ModuleDescriptor Descriptor { get; } = new(id, id, ModuleKind.OrchestrationAugment, "Tests failed activation cleanup.");
    public Task<IntegrationBatch> AugmentAsync(FlowExecutionContext context, IntegrationBatch batch,
        ModuleStepDefinition step, CancellationToken cancellationToken) => Task.FromResult(batch);
    public void Dispose()
    {
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(GetType().Assembly.Location)!, GetType().Name + ".disposed"), "disposed");
        throw new InvalidOperationException("Test plugin disposal failed.");
    }
}

public sealed class FirstCleanupTestAugment() : CleanupTestAugment("cleanup-first");
public sealed class SecondCleanupTestAugment() : CleanupTestAugment("cleanup-second");
public sealed class DuplicateCleanupTestAugment() : CleanupTestAugment("cleanup-first");
