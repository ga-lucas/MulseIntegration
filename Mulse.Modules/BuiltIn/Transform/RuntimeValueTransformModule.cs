using System.Globalization;
using System.Text.Json.Nodes;

namespace Mulse.Modules.BuiltIn.Transform;

public sealed class RuntimeValueTransformModule(TimeProvider timeProvider) : ITransformModule
{
    public RuntimeValueTransformModule() : this(TimeProvider.System) { }

    private static readonly IReadOnlyList<ModuleSettingDescriptor> Settings =
    [
        new("value", "Runtime value", "One of utc-date, utc-time, utc-date-time, flow-id, execution-id, execution-start-utc or new-guid.", true, ModuleSettingInputKind.Text)
    ];

    public ModuleDescriptor Descriptor { get; } = new(
        "runtime-value-transform", "Runtime value", ModuleKind.Transform,
        "Produces one explicitly selected runtime value; does not read environment variables, configuration or secrets.", Settings);

    public Task<JsonNode?> InvokeAsync(FlowExecutionContext context, IReadOnlyList<JsonNode?> inputs, ModuleStepDefinition step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransformValues.RequireExactly(inputs, 0, Descriptor.Id);
        var name = ModuleSettingReader.GetRequired(step.Settings, "value", Descriptor.Id);
        var value = name switch
        {
            "utc-date" => timeProvider.GetUtcNow().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "utc-time" => timeProvider.GetUtcNow().ToString("HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            "utc-date-time" => timeProvider.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
            "flow-id" => context.FlowId,
            "execution-id" => context.ExecutionId,
            "execution-start-utc" => context.StartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            "new-guid" => Guid.NewGuid().ToString("D"),
            _ => throw new ArgumentException($"Module '{Descriptor.Id}' has an unsupported runtime value '{name}'.", nameof(step))
        };
        return Task.FromResult<JsonNode?>(JsonValue.Create(value));
    }
}
