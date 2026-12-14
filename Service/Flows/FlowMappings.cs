using Mulse.Modules;
using Service.Models;

namespace Service.Flows;

internal static class FlowMappings
{
    public static FlowResponse MapFlow(PipelineDefinition flow)
    {
        return new FlowResponse(
            flow.Id,
            flow.Enabled,
            flow.Trigger.Mode,
            flow.Trigger.Interval,
            flow.Trigger.RunOnStartup,
            flow.Fetches.Select(static fetch => fetch.Id).ToArray(),
            flow.Parses.Select(static parse => parse.Id).ToArray(),
            flow.Fetches.Select(static fetch => fetch.Fetch.Module).ToArray(),
            flow.Parses.Select(static parse => parse.Parse.Module).ToArray(),
            flow.Augments.Select(static step => step.Module).ToArray(),
            flow.Deliveries.Select(static route => route.Render.Module).ToArray(),
            flow.Deliveries.SelectMany(static route => route.Delivers.Select(static action => action.Deliver.Module)).ToArray(),
            flow.Fetches.Select(MapFetchNode).ToArray(),
            flow.Parses.Select(MapParseNode).ToArray(),
            flow.Augments.Select(MapStep).ToArray(),
            flow.Deliveries.Select(MapDelivery).ToArray(),
            MapRetry(flow.Retry),
            new FlowTriggerResponse(flow.Trigger.Mode, flow.Trigger.Interval, flow.Trigger.RunOnStartup),
            flow.Category,
            Name: flow.Name,
            Migration: flow.Migration,
            Routing: flow.Routing);
    }

    /// <summary>
    /// Maps either a <see cref="CreateFlowRequest"/> or <see cref="UpdateFlowRequest"/> (both implement
    /// <see cref="IFlowPipelineRequest"/> and are otherwise structurally identical) to a runtime
    /// <see cref="PipelineDefinition"/>.
    /// </summary>
    public static PipelineDefinition MapPipeline(IFlowPipelineRequest request)
    {
        return new PipelineDefinition
        {
            Id = request.Id,
            Name = string.IsNullOrWhiteSpace(request.Name) ? null : request.Name.Trim(),
            Category = NormalizeCategory(request.Category),
            Migration = request.Migration,
            Routing = request.Routing,
            Enabled = request.Enabled,
            Trigger = new PipelineTriggerOptions
            {
                Mode = request.Trigger.Mode,
                Interval = request.Trigger.Interval,
                RunOnStartup = request.Trigger.RunOnStartup
            },
            Fetches = request.Fetches.Select(MapFetchNode).ToList(),
            Parses = request.Parses.Select(MapParseNode).ToList(),
            Augments = request.Augments.Select(MapStep).ToList(),
            Deliveries = request.Deliveries.Select(MapDelivery).ToList(),
            Retry = MapRetry(request.Retry)
        };
    }

    /// <summary>
    /// Returns a copy of <paramref name="pipeline"/> with only <see cref="PipelineDefinition.Enabled"/>
    /// changed. Used by the dedicated enable/disable endpoint so callers can toggle a flow without
    /// resending its entire source/augment/delivery definition.
    /// </summary>
    public static PipelineDefinition WithEnabled(PipelineDefinition pipeline, bool enabled)
    {
        return CopyPipeline(pipeline, pipeline.Id, enabled, pipeline.Category);
    }

    public static PipelineDefinition CopyPipeline(PipelineDefinition pipeline, string id, bool enabled, string? category,
        Mulse.Modules.Pipeline.FlowMigrationReport? migration = null, List<ModuleStepDefinition>? augments = null)
    {
        return new PipelineDefinition
        {
            Id = id,
            Name = pipeline.Name,
            Category = NormalizeCategory(category),
            Migration = migration ?? pipeline.Migration,
            Enabled = enabled,
            Trigger = pipeline.Trigger,
            Fetches = pipeline.Fetches,
            Parses = pipeline.Parses,
            Augments = augments ?? pipeline.Augments,
            Deliveries = pipeline.Deliveries,
            Routing = pipeline.Routing,
            Retry = pipeline.Retry
        };
    }

    private static string? NormalizeCategory(string? category)
        => string.IsNullOrWhiteSpace(category) ? null : category.Trim();

    public static PipelineDefinition MapPipeline(BizTalkDraftFlowResponse draft)
    {
        return new PipelineDefinition
        {
            Id = draft.Id,
            Migration = draft.Migration,
            Enabled = draft.Enabled,
            Trigger = new PipelineTriggerOptions
            {
                Mode = draft.Trigger.Mode,
                Interval = draft.Trigger.Interval,
                RunOnStartup = draft.Trigger.RunOnStartup
            },
            Fetches = draft.Fetches.Select(MapFetchNode).ToList(),
            Parses = draft.Parses.Select(MapParseNode).ToList(),
            Augments = draft.Augments.Select(MapStep).ToList(),
            Deliveries = draft.Deliveries.Select(MapDelivery).ToList()
        };
    }

    private static FlowFetchNodeResponse MapFetchNode(FetchNodeDefinition fetch)
        => new(fetch.Id, MapStep(fetch.Fetch), fetch.InputParseIds.ToArray());

    private static FlowParseNodeResponse MapParseNode(ParseNodeDefinition parse)
        => new(parse.Id, MapStep(parse.Parse), parse.FetchNodeIds.ToArray());

    /// <summary>Maps an API fetch node request to its runtime definition. Shared with <see cref="FlowDesignService"/>.</summary>
    public static FetchNodeDefinition MapFetchNode(FlowFetchNodeRequest fetch)
    {
        return new FetchNodeDefinition
        {
            Id = fetch.Id,
            Fetch = MapStep(fetch.Fetch),
            InputParseIds = (fetch.InputParseIds ?? []).ToList()
        };
    }

    /// <summary>Maps an API parse node request to its runtime definition. Shared with <see cref="FlowDesignService"/>.</summary>
    public static ParseNodeDefinition MapParseNode(FlowParseNodeRequest parse)
    {
        return new ParseNodeDefinition
        {
            Id = parse.Id,
            Parse = MapStep(parse.Parse),
            FetchNodeIds = (parse.FetchNodeIds ?? []).ToList()
        };
    }

    private static FetchNodeDefinition MapFetchNode(BizTalkDraftFetchResponse fetch)
    {
        return new FetchNodeDefinition
        {
            Id = fetch.Id,
            Fetch = MapStep(fetch.Fetch),
            InputParseIds = fetch.InputParseIds.ToList()
        };
    }

    private static ParseNodeDefinition MapParseNode(BizTalkDraftParseResponse parse)
    {
        return new ParseNodeDefinition
        {
            Id = parse.Id,
            Parse = MapStep(parse.Parse),
            FetchNodeIds = parse.FetchNodeIds.ToList()
        };
    }

    private static DeliveryRouteResponse MapDelivery(DeliveryRouteDefinition route)
        => new(MapStep(route.Render), route.Delivers.Select(MapDeliveryAction).ToArray(), route.AtomicScope);

    private static DeliveryActionResponse MapDeliveryAction(DeliveryActionDefinition action)
        => new(MapStep(action.Deliver), action.Compensation is null ? null : MapStep(action.Compensation), action.RequireConfirmation);

    private static DeliveryRouteDefinition MapDelivery(DeliveryRouteRequest route)
    {
        return new DeliveryRouteDefinition
        {
            Render = MapStep(route.Render),
            Delivers = (route.Delivers ?? []).Select(MapDeliveryAction).ToList(),
            AtomicScope = route.AtomicScope
        };
    }

    private static DeliveryActionDefinition MapDeliveryAction(DeliveryActionRequest action)
    {
        return new DeliveryActionDefinition
        {
            Deliver = MapStep(action.Deliver),
            Compensation = action.Compensation is null ? null : MapStep(action.Compensation),
            RequireConfirmation = action.RequireConfirmation
        };
    }

    private static DeliveryRouteDefinition MapDelivery(BizTalkDraftDeliveryRouteResponse route)
    {
        return new DeliveryRouteDefinition
        {
            Render = MapStep(route.Render),
            Delivers = route.Delivers.Select(MapDeliveryAction).ToList(),
            AtomicScope = route.AtomicScope
        };
    }

    private static DeliveryActionDefinition MapDeliveryAction(BizTalkDraftDeliveryActionResponse action)
    {
        return new DeliveryActionDefinition
        {
            Deliver = MapStep(action.Deliver),
            Compensation = action.Compensation is null ? null : MapStep(action.Compensation),
            RequireConfirmation = action.RequireConfirmation
        };
    }

    private static ModuleStepResponse MapStep(ModuleStepDefinition step)
        => new(step.Module, new Dictionary<string, string>(step.Settings, StringComparer.OrdinalIgnoreCase), MapRetry(step.Retry), step.Name);

    private static ModuleStepDefinition MapStep(FlowStepRequest step)
    {
        return new ModuleStepDefinition
        {
            Module = step.Module,
            Name = step.Name,
            Settings = new Dictionary<string, string>(step.Settings, StringComparer.OrdinalIgnoreCase),
            Retry = MapRetry(step.Retry)
        };
    }

    private static ModuleStepDefinition MapStep(BizTalkDraftStepResponse step)
    {
        return new ModuleStepDefinition
        {
            Module = step.Module,
            Settings = new Dictionary<string, string>(step.Settings, StringComparer.OrdinalIgnoreCase),
            Retry = step.Retry
        };
    }

    private static RetryPolicyResponse? MapRetry(RetryPolicyDefinition? retry)
        => retry is null ? null : new RetryPolicyResponse(retry.MaxAttempts, retry.Delay.TotalSeconds, retry.Backoff, retry.MaxDelay?.TotalSeconds);

    private static RetryPolicyDefinition? MapRetry(RetryPolicyRequest? retry)
        => retry is null ? null : new RetryPolicyDefinition
        {
            MaxAttempts = retry.MaxAttempts,
            Delay = TimeSpan.FromSeconds(retry.DelaySeconds),
            Backoff = retry.Backoff,
            MaxDelay = retry.MaxDelaySeconds is { } maxDelaySeconds ? TimeSpan.FromSeconds(maxDelaySeconds) : null
        };
}
