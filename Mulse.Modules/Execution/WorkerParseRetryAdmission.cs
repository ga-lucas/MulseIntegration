namespace Mulse.Modules.Execution;

/// <summary>Defines the currently supported, side-effect-free worker retry slice.</summary>
public static class WorkerParseRetryAdmission
{
    public static ParseNodeDefinition Validate(FlowRetryState retry)
    {
        ArgumentNullException.ThrowIfNull(retry);
        var flow = retry.PipelineSnapshot;
        if (flow is null || string.IsNullOrWhiteSpace(retry.FlowId) || string.IsNullOrWhiteSpace(retry.ExecutionId)
            || !retry.FlowId.Equals(flow.Id, StringComparison.OrdinalIgnoreCase)
            || retry.SourceCompletion is not null || retry.SourceReceipts.Count != 0 || retry.Responses.Count != 0
            || retry.DeliveryFailures.Count != 0 || retry.CommittedAtomicDeliveries.Count != 0 || retry.FailedAtomicScopes.Count != 0
            || retry.CheckpointFlowId is not null || retry.CheckpointCorrelationKey is not null
            || retry.PostAugmentPayloads is not null || retry.ResolvedParsePayloads.Count != 0
            || flow.Parses.Count != 1)
            throw new NotSupportedException("This worker supports only a single-parse processing retry without source outcomes or orchestration state.");
        var parse = flow.Parses[0];
        if (string.IsNullOrWhiteSpace(parse.Id) || retry.StageId != "parse:" + parse.Id
            || !parse.Parse.Module.Equals("json-parse", StringComparison.OrdinalIgnoreCase)
            || parse.Parse.Settings.Keys.Any(key => key.Equals("conditionJson", StringComparison.OrdinalIgnoreCase))
            || parse.FetchNodeIds.Count == 0 || parse.FetchNodeIds.Any(string.IsNullOrWhiteSpace)
            || parse.FetchNodeIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != parse.FetchNodeIds.Count
            || flow.Fetches.Count != parse.FetchNodeIds.Count
            || flow.Fetches.Select(fetch => fetch.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != flow.Fetches.Count
            || flow.Fetches.Any(fetch => fetch.Id.Equals(parse.Id, StringComparison.OrdinalIgnoreCase)
                || fetch.InputParseIds.Count != 0 || !parse.FetchNodeIds.Contains(fetch.Id, StringComparer.OrdinalIgnoreCase))
            || retry.ResolvedFetchPayloads.Count != parse.FetchNodeIds.Count
            || parse.FetchNodeIds.Any(id => !retry.ResolvedFetchPayloads.Keys.Contains(id, StringComparer.OrdinalIgnoreCase)))
            throw new NotSupportedException("The worker requires a single unconditional JSON parse with all fetch inputs already saved.");
        return parse;
    }
}
