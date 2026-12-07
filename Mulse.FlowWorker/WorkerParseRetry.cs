using System.Text.Json;
using System.Text.Json.Serialization;
using Mulse.Modules.BuiltIn.Parse;
using Mulse.Modules.Execution;
using Mulse.Modules.Payloads;
using Mulse.WorkerProtocol;

namespace Mulse.FlowWorker;

internal static class WorkerParseRetry
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static async Task<int?> RunAsync(WorkerJournalClient journal, string flowId, string executionId, string stage, CancellationToken cancellationToken)
    {
        var json = await journal.ReadRetryAsync(stage, cancellationToken).ConfigureAwait(false);
        var retry = JsonSerializer.Deserialize<FlowRetryState>(json, Json)
            ?? throw new InvalidDataException("The worker continuation is empty.");
        var parse = WorkerParseRetryAdmission.Validate(retry);
        if (!retry.FlowId.Equals(flowId, StringComparison.OrdinalIgnoreCase)
            || !retry.ExecutionId.Equals(executionId, StringComparison.OrdinalIgnoreCase) || retry.StageId != stage)
            throw new InvalidDataException("The worker continuation does not match the assigned execution.");
        var context = FlowRetryContext.Restore(retry, flowId, []);
        var batches = parse.FetchNodeIds.Select(id => new IntegrationBatch(retry.ResolvedFetchPayloads
            .Single(pair => pair.Key.Equals(id, StringComparison.OrdinalIgnoreCase)).Value.Select(snapshot => snapshot.Restore()).ToArray())).ToArray();
        await journal.StageAsync(stage, "Started", null, false, cancellationToken).ConfigureAwait(false);
        var payloads = new List<FlowOrchestrationPayloadSnapshot>();
        try
        {
            var module = new JsonParseModule();
            foreach (var batch in batches)
            {
                var parsed = await module.ParseAsync(context, batch, parse.Parse, cancellationToken).ConfigureAwait(false);
                foreach (var payload in parsed.Payloads)
                {
                    var metadata = new Dictionary<string, string>(payload.Metadata, StringComparer.OrdinalIgnoreCase) { ["sourceId"] = parse.Id };
                    payloads.Add(FlowOrchestrationPayloadSnapshot.Capture(payload with { Metadata = metadata }));
                }
            }
        }
        catch (JsonException)
        {
            await journal.StageAsync(stage, "Failed", "Invalid input", false, cancellationToken).ConfigureAwait(false);
            await journal.FinishAsync("Held", "The resumed parse rejected its saved input; inspect the continuation.", cancellationToken).ConfigureAwait(false);
            return null;
        }
        var continuation = new FlowRetryState
        {
            FlowId = retry.FlowId, ExecutionId = retry.ExecutionId, PipelineSnapshot = retry.PipelineSnapshot,
            StageId = retry.StageId, AttemptsMade = retry.AttemptsMade, ReplaySafeStage = false,
            NextAttemptAt = retry.NextAttemptAt, LastError = retry.LastError, ExecutionStartedAt = retry.ExecutionStartedAt,
            InputPayloads = retry.InputPayloads, ResolvedFetchPayloads = retry.ResolvedFetchPayloads,
            ResolvedParsePayloads = new(StringComparer.OrdinalIgnoreCase) { [parse.Id] = payloads },
            PostAugmentPayloads = retry.PostAugmentPayloads, CommittedAtomicDeliveries = retry.CommittedAtomicDeliveries,
            FailedAtomicScopes = retry.FailedAtomicScopes, SourceReceipts = retry.SourceReceipts,
            DeliveryFailures = retry.DeliveryFailures, Responses = retry.Responses, CheckpointFlowId = retry.CheckpointFlowId,
            CheckpointCorrelationKey = retry.CheckpointCorrelationKey, SourceCompletion = retry.SourceCompletion,
            SourceReceiptIndex = retry.SourceReceiptIndex
        };
        await journal.UpsertRetryAsync(stage, JsonSerializer.Serialize(continuation, Json), cancellationToken).ConfigureAwait(false);
        await journal.StageAsync(stage, "Succeeded", null, false, cancellationToken).ConfigureAwait(false);
        await journal.FinishAsync("Retrying", "Parsed output saved for continuation.", cancellationToken).ConfigureAwait(false);
        return payloads.Count;
    }
}
