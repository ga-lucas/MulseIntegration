using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mulse.Modules.Sdk;

/// <summary>A normal hot-loadable transform accepting one structured value (a record or nested value).</summary>
public abstract class TypedTransformModule<TIn, TOut> : ITransformModule, IModuleDataContractProvider
{
    protected virtual JsonSerializerOptions SerializerOptions { get; } = new(JsonSerializerDefaults.Web);
    public abstract ModuleDescriptor Descriptor { get; }

    public ModuleDataContract DescribeDataContract()
        => ModuleDataContracts.Describe(typeof(TIn), typeof(TOut), SerializerOptions);

    /// <summary>Returning null follows ITransformModule semantics: the caller omits the target value.</summary>
    protected abstract Task<TOut?> TransformAsync(FlowExecutionContext context, TIn input,
        ModuleStepDefinition step, CancellationToken cancellationToken);

    public async Task<JsonNode?> InvokeAsync(FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs,
        ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ModuleDataContracts.ValidateBinding(this, step);
        if (inputs.Count != 1 || inputs[0] is not { } source)
            throw new InvalidOperationException($"Module '{Descriptor.Id}' requires exactly one non-null structured input value shaped like {typeof(TIn).Name}.");
        if (source.ToJsonString().Length > Mapping.ParsedDataMapping.MaxCharacters)
            throw new InvalidOperationException($"Module '{Descriptor.Id}' input exceeds the structured mapping character limit.");
        TIn input;
        try
        {
            input = source.Deserialize<TIn>(SerializerOptions)
                ?? throw new InvalidOperationException($"Module '{Descriptor.Id}' requires a non-null {typeof(TIn).Name} input.");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"Module '{Descriptor.Id}' requires input shaped like {typeof(TIn).Name}: {ex.Message}", ex);
        }
        var output = await TransformAsync(context, input, step, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (output is null) return null;
        var result = JsonSerializer.SerializeToNode(output, SerializerOptions);
        if (result is not null && result.ToJsonString().Length > Mapping.ParsedDataMapping.MaxOutputCharacters)
            throw new InvalidOperationException($"Module '{Descriptor.Id}' output exceeds the structured mapping character limit.");
        return result;
    }
}
