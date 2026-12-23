using System.Globalization;
using System.Text.Json.Nodes;

namespace Mulse.Modules.BuiltIn.Transform;

public sealed class DateReformatTransformModule : ITransformModule
{
    public const string ModuleId = "date-reformat-transform";
    private static readonly CultureInfo InputCulture = CultureInfo.GetCultureInfo("en-US");

    public ModuleDescriptor Descriptor { get; } = new(
        ModuleId,
        "Reformat date",
        ModuleKind.Transform,
        "DateReformat(text, outputFormat, inputFormats): parses with en-US culture and optional pipe-separated .NET input formats, then formats with an invariant-culture .NET output format. Empty inputFormats allows common date text; invalid dates produce empty text.");

    public Task<JsonNode?> InvokeAsync(
        FlowExecutionContext context,
        IReadOnlyList<JsonNode?> inputs,
        ModuleStepDefinition step,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransformValues.RequireExactly(inputs, 3, Descriptor.Id);

        var text = TransformValues.ToText(inputs[0]);
        var outputFormat = TransformValues.ToText(inputs[1]) ?? string.Empty;
        var inputFormats = TransformValues.ToText(inputs[2]) ?? string.Empty;
        if (!TryParse(text, inputFormats, out var value))
            return Task.FromResult<JsonNode?>(TransformValues.CreateText(string.Empty));
        if (outputFormat.Length is 0 or > 64)
            throw new ArgumentException($"Module '{Descriptor.Id}' requires an output format of 1 to 64 characters.", "outputFormat");

        try
        {
            return Task.FromResult<JsonNode?>(TransformValues.CreateText(value.ToString(outputFormat, CultureInfo.InvariantCulture)));
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"Module '{Descriptor.Id}' has an invalid output format.", "outputFormat", exception);
        }
    }

    internal static bool TryParse(string? text, string inputFormats, out DateTime value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        return string.IsNullOrEmpty(inputFormats)
            ? DateTime.TryParse(text, InputCulture, DateTimeStyles.None, out value)
            : DateTime.TryParseExact(text, inputFormats.Split('|', StringSplitOptions.RemoveEmptyEntries), InputCulture, DateTimeStyles.None, out value);
    }
}

public sealed class DateValidTransformModule : ITransformModule
{
    public const string ModuleId = "date-valid-transform";

    public ModuleDescriptor Descriptor { get; } = new(
        ModuleId,
        "Check date",
        ModuleKind.Transform,
        "DateValid(text, inputFormats): returns true when text parses with en-US culture and optional pipe-separated .NET input formats. Empty inputFormats allows common date text.");

    public Task<JsonNode?> InvokeAsync(
        FlowExecutionContext context,
        IReadOnlyList<JsonNode?> inputs,
        ModuleStepDefinition step,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TransformValues.RequireExactly(inputs, 2, Descriptor.Id);
        var text = TransformValues.ToText(inputs[0]);
        var inputFormats = TransformValues.ToText(inputs[1]) ?? string.Empty;
        return Task.FromResult<JsonNode?>(JsonValue.Create(DateReformatTransformModule.TryParse(text, inputFormats, out _)));
    }
}
