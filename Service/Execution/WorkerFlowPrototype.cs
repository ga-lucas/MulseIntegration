using Mulse.Modules.Execution;
using Mulse.Modules.Pipeline;
using Mulse.WorkerProtocol;

namespace Service.Execution;

internal sealed record WorkerPrototypePackage(string Id, string Generation);
internal sealed record WorkerPrototypePackages(WorkerPrototypePackage Fetch, WorkerPrototypePackage Render, WorkerPrototypePackage Delivery);
internal sealed record WorkerPrototypeResult(int ParsedPayloadCount, WorkerBatchEnvelope Rendered, IReadOnlyList<byte[]> RenderedPayloads);

// Diagnostic only: the caller owns the fenced worker session and must stop and reconcile it on every outcome.
internal static class WorkerFlowPrototype
{
    public static async Task<WorkerPrototypeResult> RunAsync(WorkerProcess worker, FlowExecutionContext context,
        PipelineDefinition pipeline, WorkerPrototypePackages packages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(pipeline);
        pipeline = Snapshot(pipeline);
        Validate(pipeline, context, packages);
        worker.RequireConnectedJournal(context.FlowId, context.ExecutionId);
        var initial = Mulse.FlowWorker.WorkerStageContextMapper.Capture(context);
        EnsureStateless(initial);
        var fetchId = pipeline.Fetches[0].Id;
        var parseId = pipeline.Parses[0].Id;
        var fetchStep = pipeline.Fetches[0].Fetch;
        var parseStep = pipeline.Parses[0].Parse;
        var renderStep = pipeline.Deliveries[0].Render;
        var deliveryStep = pipeline.Deliveries[0].Delivers[0].Deliver;
        Preflight("fetch", "fetch:" + fetchId, fetchStep, packages.Fetch);
        Preflight("parse", "parse:" + parseId, parseStep, null);
        Preflight("render", "delivery:0:render", renderStep, packages.Render);
        Preflight("deliver", "delivery:0:deliver:0", deliveryStep, packages.Delivery);
        cancellationToken.ThrowIfCancellationRequested();
        await worker.ClaimPrototypeExecutionAsync(pipeline, context, cancellationToken).ConfigureAwait(false);
        var fetched = await worker.InvokeStepAsync("fetch", context.ExecutionId, context.StartedAt, "fetch:" + fetchId,
            fetchStep, new WorkerBatchEnvelope([]), [], cancellationToken, packages.Fetch.Id, packages.Fetch.Generation).ConfigureAwait(false);
        EnsureStateless(fetched.Context);
        if (fetched.Payloads.Count == 0) return new(0, new WorkerBatchEnvelope([]), []);
        var parsed = await InvokeAsync("parse", "parse:" + parseId, parseStep, fetched.Envelope, fetched.Payloads,
            fetched.Context, null).ConfigureAwait(false);
        EnsureStateless(parsed.Context);
        var tagged = parsed.Envelope with
        {
            Payloads = parsed.Envelope.Payloads.Select(payload => payload with
            {
                Metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase) { ["sourceId"] = parseId }
            }).ToArray()
        };
        if (parsed.Payloads.Count == 0) return new(0, new WorkerBatchEnvelope([]), []);
        var rendered = await InvokeAsync("render", "delivery:0:render", renderStep, tagged, parsed.Payloads,
            parsed.Context, packages.Render).ConfigureAwait(false);
        EnsureStateless(rendered.Context);
        if (rendered.Payloads.Count != 0)
        {
            var streams = rendered.Payloads.Select(bytes => new MemoryStream(bytes, writable: false)).ToArray();
            try
            {
                var delivered = await worker.InvokeDeliveryStageAsync(context.ExecutionId, context.StartedAt, "delivery:0:deliver:0",
                    deliveryStep, rendered.Envelope, streams, cancellationToken, packages.Delivery.Id,
                    packages.Delivery.Generation, rendered.Context).ConfigureAwait(false);
                EnsureStateless(delivered);
            }
            finally { foreach (var stream in streams) stream.Dispose(); }
        }
        return new(parsed.Payloads.Count, rendered.Envelope, rendered.Payloads);

        void Preflight(string kind, string stage, ModuleStepDefinition step, WorkerPrototypePackage? package)
        {
            var message = new WorkerMessage("invoke-" + kind + "-stage", WorkerProtocol.Version, FlowId: context.FlowId,
                Generation: worker.Generation, RequestId: new string('0', 32), ExecutionId: context.ExecutionId,
                Stage: stage, StartedAt: context.StartedAt, ModuleId: step.Module, Settings: step.Settings,
                PackageId: package?.Id, PackageGeneration: package?.Generation, StageContext: initial,
                Step: WorkerProcess.CreateStageStep(step));
            WorkerProtocol.ValidateMessage(message);
        }

        async Task<(WorkerBatchEnvelope Envelope, IReadOnlyList<byte[]> Payloads, WorkerStageContext Context)> InvokeAsync(
            string kind, string stage, ModuleStepDefinition step, WorkerBatchEnvelope envelope, IReadOnlyList<byte[]> payloads,
            WorkerStageContext snapshot, WorkerPrototypePackage? package)
        {
            var streams = payloads.Select(bytes => new MemoryStream(bytes, writable: false)).ToArray();
            try
            {
                return await worker.InvokeStepAsync(kind, context.ExecutionId, context.StartedAt, stage, step, envelope,
                    streams, cancellationToken, package?.Id, package?.Generation, snapshot).ConfigureAwait(false);
            }
            finally { foreach (var stream in streams) stream.Dispose(); }
        }
    }

    public static async Task ContinueDeliveryAsync(WorkerProcess worker, string flowId, string executionId,
        WorkerPrototypePackages packages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(worker);
        ArgumentNullException.ThrowIfNull(packages);
        PipelineDefinition? pipeline = null;
        FlowExecutionContext? context = null;
        WorkerBatchEnvelope? envelope = null;
        ModuleStepDefinition? deliveryStep = null;
        byte[][]? payloads = null;
        var continuation = await worker.ClaimPrototypeContinuationAsync(flowId, executionId, saved =>
        {
            pipeline = saved.PipelineSnapshot ?? throw new NotSupportedException("The continuation requires a pinned pipeline.");
            context = new FlowExecutionContext(saved.FlowId, saved.ExecutionId, saved.ExecutionStartedAt);
            Validate(pipeline, context, packages, continuation: true);
            if (saved.ReplaySafeStage || saved.DeliverySettingsCaseInsensitive is null || saved.SourceCompletion is not null || saved.SourceReceiptIndex != 0
                || saved.SourceReceipts.Count != 0 || saved.DeliveryFailures.Count != 0 || saved.Responses.Count != 0
                || saved.CommittedAtomicDeliveries.Count != 0 || saved.FailedAtomicScopes.Count != 0
                || saved.CheckpointFlowId is not null || saved.CheckpointCorrelationKey is not null
                || saved.InputPayloads.Count is 0 or > WorkerBatchProtocol.MaxPayloadCount
                || saved.InputPayloads.Any(payload => payload.PreserveMetadataCase))
                throw new NotSupportedException("The worker continuation contains unsupported execution state.");
            var descriptors = new List<WorkerPayloadDescriptor>(saved.InputPayloads.Count);
            var contents = new List<byte[]>(saved.InputPayloads.Count);
            long total = 0;
            foreach (var payload in saved.InputPayloads)
            {
                if (payload.ContentBase64.Length > (WorkerPayloadTransfer.MaxPayloadBytes + 2) / 3 * 4)
                    throw new InvalidDataException("A continuation payload exceeds the worker limit.");
                var bytes = Convert.FromBase64String(payload.ContentBase64);
                total = checked(total + bytes.LongLength);
                if (total > WorkerBatchProtocol.MaxBatchBytes) throw new InvalidDataException("The continuation batch exceeds the worker limit.");
                descriptors.Add(new(payload.Name, payload.ContentType, bytes.LongLength, payload.Metadata, MetadataCaseInsensitive: true));
                contents.Add(bytes);
            }
            envelope = new WorkerBatchEnvelope(descriptors);
            WorkerBatchProtocol.ValidateEnvelope(envelope);
            payloads = contents.ToArray();
            var step = pipeline.Deliveries[0].Delivers[0].Deliver;
            deliveryStep = new ModuleStepDefinition { Module = step.Module, Name = step.Name, Retry = step.Retry,
                Settings = new Dictionary<string, string>(step.Settings, saved.DeliverySettingsCaseInsensitive.Value ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal) };
            WorkerProtocol.ValidateMessage(new WorkerMessage("invoke-deliver-stage", WorkerProtocol.Version,
                FlowId: context.FlowId, Generation: worker.Generation, RequestId: new string('0', 32),
                ExecutionId: context.ExecutionId, Stage: saved.StageId, StartedAt: context.StartedAt,
                ModuleId: deliveryStep.Module, Settings: deliveryStep.Settings, PackageId: packages.Delivery.Id,
                PackageGeneration: packages.Delivery.Generation, StageContext: Mulse.FlowWorker.WorkerStageContextMapper.Capture(context),
                Step: WorkerProcess.CreateStageStep(deliveryStep)));
        }, cancellationToken).ConfigureAwait(false);
        if (continuation.Succeeded)
            throw new FlowDurabilityException("The delivery already succeeded, but its final execution context is not durably recorded; continuation remains held.");
        var retry = continuation.Retry;
        var streams = payloads!.Select(bytes => new MemoryStream(bytes, writable: false)).ToArray();
        try
        {
            var result = await worker.InvokeDeliveryStageAsync(retry.ExecutionId, retry.ExecutionStartedAt, retry.StageId,
                deliveryStep!, envelope!, streams, cancellationToken,
                packages.Delivery.Id, packages.Delivery.Generation,
                Mulse.FlowWorker.WorkerStageContextMapper.Capture(context!)).ConfigureAwait(false);
            EnsureStateless(result);
        }
        finally { foreach (var stream in streams) stream.Dispose(); }
        await worker.CompletePrototypeContinuationAsync(retry, cancellationToken).ConfigureAwait(false);
    }

    private static void Validate(PipelineDefinition pipeline, FlowExecutionContext context, WorkerPrototypePackages packages, bool continuation = false)
    {
        ArgumentNullException.ThrowIfNull(pipeline);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(packages);
        if (!pipeline.Enabled || !pipeline.Id.Equals(context.FlowId, StringComparison.OrdinalIgnoreCase)
            || pipeline.Migration is not null || (!continuation && pipeline.Retry is not null) || pipeline.Fetches.Count != 1 || pipeline.Parses.Count != 1
            || pipeline.Augments.Count != 0 || pipeline.Deliveries.Count != 1)
            throw new NotSupportedException("The diagnostic worker prototype requires one enabled, non-migrated fetch/parse/delivery flow without augments or retries.");
        var fetch = pipeline.Fetches[0];
        var parse = pipeline.Parses[0];
        var route = pipeline.Deliveries[0];
        if (string.IsNullOrWhiteSpace(fetch.Id) || string.IsNullOrWhiteSpace(parse.Id)
            || fetch.Id.Equals(parse.Id, StringComparison.OrdinalIgnoreCase) || fetch.InputParseIds.Count != 0
            || parse.FetchNodeIds.Count != 1 || !parse.FetchNodeIds[0].Equals(fetch.Id, StringComparison.OrdinalIgnoreCase)
            || parse.Parse.Module != "json-parse" || route.Delivers.Count != 1 || route.AtomicScope is not null
            || route.Delivers[0].RequireConfirmation || route.Delivers[0].Compensation is not null)
            throw new NotSupportedException("The diagnostic worker prototype supports one root fetch, JSON parser, render and unconfirmed delivery only.");
        foreach (var step in new[] { fetch.Fetch, parse.Parse, route.Render, route.Delivers[0].Deliver })
        {
            if (string.IsNullOrWhiteSpace(step.Module) || (!continuation && step.Retry is not null)
                || step.Settings.Keys.Any(key => key.Equals("conditionJson", StringComparison.OrdinalIgnoreCase) || key.Equals("expectsResponse", StringComparison.OrdinalIgnoreCase)))
                throw new NotSupportedException("Conditions and response capture are not supported by the diagnostic worker prototype.");
            if (!continuation && !step.Settings.Comparer.Equals(StringComparer.OrdinalIgnoreCase))
                throw new NotSupportedException("The diagnostic worker prototype requires case-insensitive resolved stage settings.");
        }
        foreach (var package in new[] { packages.Fetch, packages.Render, packages.Delivery })
            if (package is null || string.IsNullOrWhiteSpace(package.Id) || string.IsNullOrWhiteSpace(package.Generation))
                throw new ArgumentException("Each prototype plugin stage requires a package ID and generation.", nameof(packages));
    }

    private static PipelineDefinition Snapshot(PipelineDefinition pipeline)
        => new()
        {
            Id = pipeline.Id, Name = pipeline.Name, Category = pipeline.Category, Enabled = pipeline.Enabled,
            Migration = pipeline.Migration, Retry = pipeline.Retry, Trigger = pipeline.Trigger,
            Fetches = pipeline.Fetches.Select(fetch => new FetchNodeDefinition
            {
                Id = fetch.Id, Fetch = Snapshot(fetch.Fetch), InputParseIds = fetch.InputParseIds.ToList()
            }).ToList(),
            Parses = pipeline.Parses.Select(parse => new ParseNodeDefinition
            {
                Id = parse.Id, Parse = Snapshot(parse.Parse), FetchNodeIds = parse.FetchNodeIds.ToList()
            }).ToList(),
            Augments = pipeline.Augments.Select(Snapshot).ToList(),
            Deliveries = pipeline.Deliveries.Select(route => new DeliveryRouteDefinition
            {
                Render = Snapshot(route.Render), AtomicScope = route.AtomicScope,
                Delivers = route.Delivers.Select(action => new DeliveryActionDefinition
                {
                    Deliver = Snapshot(action.Deliver), RequireConfirmation = action.RequireConfirmation,
                    Compensation = action.Compensation is null ? null : Snapshot(action.Compensation)
                }).ToArray()
            }).ToList()
        };

    private static ModuleStepDefinition Snapshot(ModuleStepDefinition step)
        => new() { Module = step.Module, Name = step.Name, Settings = new(step.Settings, step.Settings.Comparer), Retry = step.Retry };

    private static void EnsureStateless(WorkerStageContext context)
    {
        if (context.OrchestrationState is { Count: > 0 } || context.InstanceId is not null || context.SuspensionReason is not null
            || context.CheckpointFlowId is not null || context.DeliveryFailures is { Count: > 0 }
            || context.SourceReceipts is { Count: > 0 } || context.PendingSourceReceipts is { Count: > 0 })
            throw new NotSupportedException("The diagnostic worker prototype cannot continue after a stage changes durable execution context; inspect the execution before recovery.");
    }
}
