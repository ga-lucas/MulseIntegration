using System.Text.Json;
using Mulse.Modules;

namespace Service.Flows;

public sealed class FlowDefinitionService(IRuntimeConfigurationStore runtimeConfigurationStore, IModuleCatalog moduleCatalog, MappingEnvironmentPolicy? mappingEnvironment = null) : IFlowDefinitionService
{
    private const string ConditionJsonSetting = "conditionJson";

    public IReadOnlyList<PipelineDefinition> GetAll()
    {
        return runtimeConfigurationStore.GetState().Pipelines
            .OrderBy(static flow => flow.Id, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public PipelineDefinition GetById(string flowId)
    {
        return GetAll().FirstOrDefault(flow => string.Equals(flow.Id, flowId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"No configured flow with id '{flowId}' was found.");
    }

    public async Task<PipelineDefinition> CreateAsync(PipelineDefinition pipeline, CancellationToken cancellationToken)
    {
        ValidatePipeline(pipeline, allowExisting: false);
        using var moduleUsage = moduleCatalog.PinFlowModules(pipeline);
        await runtimeConfigurationStore.UpsertFlowAsync(pipeline, cancellationToken).ConfigureAwait(false);
        return GetById(pipeline.Id);
    }

    public async Task<PipelineDefinition> CreateImportedAtomicallyAsync(PipelineDefinition pipeline, IReadOnlyDictionary<string, string> configValues, CancellationToken cancellationToken)
    {
        pipeline = FlowMappings.CopyPipeline(pipeline, pipeline.Id, false, pipeline.Category, pipeline.Migration);
        var snapshot = runtimeConfigurationStore.GetState();
        var effectiveConfig = new Dictionary<string, string>(snapshot.ConfigValues, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in configValues) effectiveConfig.TryAdd(pair.Key, pair.Value);
        ValidatePipeline(pipeline, allowExisting: false, effectiveConfig);
        using var moduleUsage = moduleCatalog.PinFlowModules(pipeline, effectiveConfig);
        if (!await runtimeConfigurationStore.TryCreateImportedFlowAsync(new(pipeline, snapshot.ConfigValues, configValues), cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"Flow '{pipeline.Id}' or the configuration changed during import. Analyze and try again.");
        return pipeline;
    }

    public async Task<PipelineDefinition> UpdateAsync(string flowId, PipelineDefinition pipeline, CancellationToken cancellationToken)
    {
        if (!string.Equals(flowId, pipeline.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The flow id in the route must match the payload.", nameof(flowId));
        }

        var existing = GetById(flowId);
        if (existing.Migration is not null)
        {
            if (pipeline.Migration is not null && JsonSerializer.Serialize(pipeline.Migration) != JsonSerializer.Serialize(existing.Migration))
                throw new InvalidOperationException($"Flow '{flowId}' migration provenance cannot be replaced through a flow update. Preserve the saved report or omit it; editing a report cannot approve execution.");
            pipeline = FlowMappings.CopyPipeline(pipeline, pipeline.Id, pipeline.Enabled, pipeline.Category, existing.Migration);
        }
        ValidatePipeline(pipeline, allowExisting: true);
        using var moduleUsage = moduleCatalog.PinFlowModules(pipeline);
        await runtimeConfigurationStore.UpsertFlowAsync(pipeline, cancellationToken).ConfigureAwait(false);
        return GetById(flowId);
    }

    public async Task<PipelineDefinition> ReplaceImportedAsync(string flowId, PipelineDefinition pipeline, CancellationToken cancellationToken)
    {
        if (!string.Equals(flowId, pipeline.Id, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The flow id in the route must match the payload.", nameof(flowId));
        }

        var existing = GetById(flowId);
        if (existing.Migration is null || pipeline.Migration is null)
            throw new InvalidOperationException($"Flow '{flowId}' was not created by an import, so it has no import to replace.");
        pipeline = FlowMappings.CopyPipeline(pipeline, pipeline.Id, false, pipeline.Category, pipeline.Migration);
        ValidatePipeline(pipeline, allowExisting: true);
        using var moduleUsage = moduleCatalog.PinFlowModules(pipeline);
        await runtimeConfigurationStore.UpsertFlowAsync(pipeline, cancellationToken).ConfigureAwait(false);
        return GetById(flowId);
    }

    public async Task<PipelineDefinition> ReplaceImportedAtomicallyAsync(ImportedFlowUpdate update, CancellationToken cancellationToken)
    {
        var pipeline = update.ReplacementFlow;
        if (!string.Equals(update.ExpectedFlow.Id, pipeline.Id, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The imported flow identifiers must match.", nameof(update));
        if (update.ExpectedFlow.Migration is null || pipeline.Migration is null)
            throw new InvalidOperationException($"Flow '{pipeline.Id}' was not created by an import, so it has no import to replace.");
        pipeline = FlowMappings.CopyPipeline(pipeline, pipeline.Id, false, pipeline.Category, pipeline.Migration);
        var snapshot = runtimeConfigurationStore.GetState().ConfigValues;
        var effectiveConfig = new Dictionary<string, string>(snapshot, StringComparer.OrdinalIgnoreCase);
        foreach (var item in update.ConfigValues)
            if (item.Replacement is not null) effectiveConfig[item.Name] = item.Replacement;
        ValidatePipeline(pipeline, allowExisting: true, effectiveConfig);
        using var moduleUsage = moduleCatalog.PinFlowModules(pipeline, effectiveConfig);
        if (!await runtimeConfigurationStore.TryApplyImportedFlowUpdateAsync(update with { ReplacementFlow = pipeline, ExpectedConfigSnapshot = snapshot }, cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException($"Flow '{pipeline.Id}' or its import configuration changed during the update. Request a fresh update plan.");
        return pipeline;
    }

    public Task<PipelineDefinition> DuplicateAsync(string flowId, string newFlowId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newFlowId))
        {
            throw new ArgumentException("A new flow ID is required.", nameof(newFlowId));
        }

        var existing = GetById(flowId);
        var snapshot = JsonSerializer.SerializeToElement(existing).Deserialize<PipelineDefinition>()
            ?? throw new InvalidOperationException($"Unable to copy flow '{flowId}'.");
        return CreateAsync(FlowMappings.CopyPipeline(snapshot, newFlowId.Trim(), false, snapshot.Category), cancellationToken);
    }

    public async Task DeleteAsync(string flowId, CancellationToken cancellationToken)
    {
        _ = GetById(flowId);
        await runtimeConfigurationStore.DeleteFlowAsync(flowId, cancellationToken).ConfigureAwait(false);
    }

    private void ValidatePipeline(PipelineDefinition pipeline, bool allowExisting, IReadOnlyDictionary<string, string>? configValues = null)
    {
        if (string.IsNullOrWhiteSpace(pipeline.Id))
        {
            throw new ArgumentException("Flow id is required.", nameof(pipeline));
        }

        var existingFlow = GetAll().FirstOrDefault(flow => string.Equals(flow.Id, pipeline.Id, StringComparison.OrdinalIgnoreCase));
        if (!allowExisting && existingFlow is not null)
        {
            throw new InvalidOperationException($"Flow '{pipeline.Id}' already exists.");
        }

        if (pipeline.Fetches.Count == 0 || pipeline.Parses.Count == 0)
        {
            throw new ArgumentException($"Flow '{pipeline.Id}' must define at least one fetch node and one parse node.", nameof(pipeline));
        }

        if (pipeline.Deliveries.Count == 0 && !pipeline.Augments.Any(step => step.Module.Equals(Mulse.Modules.ControlFlow.NativeFlowDefinition.ModuleId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Flow '{pipeline.Id}' must define at least one delivery route, or a native control-flow block with internal delivery/reply behavior.", nameof(pipeline));
        }

        if (pipeline.Enabled)
            FlowMigrationReadiness.EnsureReady(pipeline);

        var available = moduleCatalog.GetAll();
        var availableModules = available.Select(static entry => entry.Descriptor).ToArray();

        ValidateSourceGraph(pipeline);
        if (pipeline.Routing is not null) DeliveryRouting.Validate(pipeline.Routing, DeliveryRouting.ReadConditions(pipeline));
        DurableBatchSafety.Validate(pipeline);
        if (pipeline.Enabled && pipeline.Augments.Any(step => step.Module.Equals("durable-batch-augment", StringComparison.OrdinalIgnoreCase)))
            DurableBatchSafety.ValidateResolvedSchedule(new ConfigValueResolver(runtimeConfigurationStore, mappingEnvironment).Resolve(pipeline));
        FlowModuleDependencies.EnsureAvailable(pipeline, available, configValues ?? runtimeConfigurationStore.GetState().ConfigValues);
        if (pipeline.Enabled && pipeline.Augments.Any(step => step.Module.Equals(Mulse.Modules.ControlFlow.NativeFlowDefinition.ModuleId, StringComparison.OrdinalIgnoreCase)))
            DurableBatchSafety.Validate(new ConfigValueResolver(runtimeConfigurationStore, mappingEnvironment).Resolve(pipeline));
        if (existingFlow is not null)
            DurableBatchSafety.EnsureUnchanged(existingFlow, pipeline, runtimeConfigurationStore.GetState().OrchestrationCheckpoints);

        foreach (var fetch in pipeline.Fetches)
        {
            ValidateModuleReference(fetch.Fetch.Module, ModuleKind.Fetch, availableModules, pipeline.Id);
            ValidateConditions(fetch.Fetch, pipeline.Id);
        }

        foreach (var parse in pipeline.Parses)
        {
            ValidateModuleReference(parse.Parse.Module, ModuleKind.Parse, availableModules, pipeline.Id);
            ValidateConditions(parse.Parse, pipeline.Id);
        }

        foreach (var augment in pipeline.Augments)
        {
            ValidateModuleReference(augment.Module, ModuleKind.OrchestrationAugment, availableModules, pipeline.Id);
            ValidateConditions(augment, pipeline.Id);
            if (string.Equals(augment.Module, "parsed-data-map-augment", StringComparison.OrdinalIgnoreCase))
            {
                var sourceId = augment.Settings.GetValueOrDefault("sourceId");
                if (!string.IsNullOrWhiteSpace(sourceId) && !pipeline.Parses.Any(parse => string.Equals(parse.Id, sourceId, StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException($"Flow '{pipeline.Id}' parsed-data map references missing source '{sourceId}'.");
            }
        }

        for (var routeIndex = 0; routeIndex < pipeline.Deliveries.Count; routeIndex++)
        {
            var delivery = pipeline.Deliveries[routeIndex];
            if (delivery.Delivers.Count == 0)
            {
                throw new ArgumentException($"Flow '{pipeline.Id}' delivery route {routeIndex} must define at least one deliver action.", nameof(pipeline));
            }

            ValidateModuleReference(delivery.Render.Module, ModuleKind.Render, availableModules, pipeline.Id);
            ValidateConditions(delivery.Render, pipeline.Id);
            foreach (var action in delivery.Delivers)
            {
                ValidateModuleReference(action.Deliver.Module, ModuleKind.Deliver, availableModules, pipeline.Id);
                if (action.RequireConfirmation && !available.Any(entry => entry.Descriptor.Kind == ModuleKind.Deliver
                    && entry.Descriptor.Id.Equals(action.Deliver.Module, StringComparison.OrdinalIgnoreCase) && entry.SupportsConfirmation))
                    throw new ArgumentException($"Flow '{pipeline.Id}' requires confirmed delivery, but module '{action.Deliver.Module}' does not currently support it.");
                ValidateConditions(action.Deliver, pipeline.Id);
            }
        }
    }

    /// <summary>
    /// Verifies that a flow's source graph is usable: every fetch/parse node names a module, and the combined
    /// fetch/parse graph passes the same structural rules the runtime enforces (see
    /// <see cref="FlowRuntime.OrderSourceGraph"/>): ids present and unique across both node lists, parse nodes list
    /// at least one fetch node, every fetch node is parsed, references resolve, and the graph is acyclic. Failures
    /// are raised as <see cref="ArgumentException"/> so the API surfaces them as 400 Bad Request (see
    /// ApiExceptionHandler).
    /// </summary>
    private static void ValidateSourceGraph(PipelineDefinition pipeline)
    {
        foreach (var fetch in pipeline.Fetches)
        {
            if (string.IsNullOrWhiteSpace(fetch.Fetch.Module))
            {
                throw new ArgumentException($"Flow '{pipeline.Id}' fetch node '{fetch.Id}' must define a fetch module.", nameof(pipeline));
            }
        }

        foreach (var parse in pipeline.Parses)
        {
            if (string.IsNullOrWhiteSpace(parse.Parse.Module))
            {
                throw new ArgumentException($"Flow '{pipeline.Id}' parse node '{parse.Id}' must define a parse module.", nameof(pipeline));
            }
        }

        _ = FlowRuntime.OrderSourceGraph(pipeline, message => new ArgumentException(message, nameof(pipeline)));
    }

    private static void ValidateModuleReference(string moduleId, ModuleKind kind, IReadOnlyCollection<ModuleDescriptor> descriptors, string flowId)
    {
        if (!descriptors.Any(descriptor => descriptor.Kind == kind && string.Equals(descriptor.Id, moduleId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Flow '{flowId}' references unknown {kind} module '{moduleId}'.");
        }
    }

    private static void ValidateConditions(ModuleStepDefinition step, string flowId)
    {
        if (step.Settings.TryGetValue(ConditionJsonSetting, out var conditionJson) && !string.IsNullOrWhiteSpace(conditionJson))
        {
            _ = DecisionRuntime.ParseConditions(conditionJson, $"{flowId}:{step.Module}");
        }
    }
}
