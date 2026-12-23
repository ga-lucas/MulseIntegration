using System.Globalization;
using System.Text.Json.Nodes;

namespace Mulse.Modules.BuiltIn.Transform;

public sealed class LogicalTransformModule : ITransformModule
{
    private static readonly IReadOnlyList<ModuleSettingOption> Operations =
    [
        new("and", "All values are true"),
        new("or", "Any value is true"),
        new("not", "Value is false"),
        new("gt", "Greater than"),
        new("gte", "Greater than or equal"),
        new("lt", "Less than"),
        new("lte", "Less than or equal"),
        new("eq", "Equal"),
        new("ne", "Not equal"),
        new("contains", "Text contains")
    ];

    public ModuleDescriptor Descriptor { get; } = new(
        "logical-transform",
        "Compare and test values",
        ModuleKind.Transform,
        "Choose AND/OR for 2 to 16 values, NOT for one, comparisons or text contains for 2. Truth means true or a number above zero; comparisons are numeric when both values are numeric, otherwise ordinal text.", 
        [new("operation", "Operation", "Choose the logical or comparison operation.", true, ModuleSettingInputKind.Select, "eq", Operations)]);

    public Task<JsonNode?> InvokeAsync(
        FlowExecutionContext context,
        IReadOnlyList<JsonNode?> inputs,
        ModuleStepDefinition step,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = ModuleSettingReader.GetOptional(step.Settings, "operation") ?? "eq";
        if (!Operations.Any(option => option.Value == operation))
            throw new ArgumentException($"Module '{Descriptor.Id}' has an unsupported operation '{operation}'.", "operation");

        bool result;
        switch (operation)
        {
            case "and":
                RequireLogicalArity(inputs);
                result = inputs.All(IsTrue);
                break;
            case "or":
                RequireLogicalArity(inputs);
                result = inputs.Any(IsTrue);
                break;
            case "not":
                TransformValues.RequireExactly(inputs, 1, Descriptor.Id);
                result = !IsTrue(inputs[0]);
                break;
            default:
                TransformValues.RequireExactly(inputs, 2, Descriptor.Id);
                var left = TransformValues.ToText(inputs[0]) ?? string.Empty;
                var right = TransformValues.ToText(inputs[1]) ?? string.Empty;
                result = operation == "contains"
                    ? left.Contains(right, StringComparison.Ordinal)
                    : Compare(left, right, operation);
                break;
        }

        return Task.FromResult<JsonNode?>(JsonValue.Create(result));
    }

    private static bool Compare(string left, string right, string operation)
    {
        if (TryNumber(left, out var leftNumber) && TryNumber(right, out var rightNumber))
            return operation switch
            {
                "gt" => leftNumber > rightNumber,
                "gte" => leftNumber >= rightNumber,
                "lt" => leftNumber < rightNumber,
                "lte" => leftNumber <= rightNumber,
                "eq" => leftNumber == rightNumber,
                "ne" => leftNumber != rightNumber,
                _ => throw new ArgumentOutOfRangeException(nameof(operation))
            };

        var comparison = string.CompareOrdinal(left, right);
        return operation switch
        {
            "gt" => comparison > 0,
            "gte" => comparison >= 0,
            "lt" => comparison < 0,
            "lte" => comparison <= 0,
            "eq" => comparison == 0,
            "ne" => comparison != 0,
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
    }

    private static bool IsTrue(JsonNode? value)
    {
        var text = TransformValues.ToText(value)?.Trim();
        if (string.Equals(text, bool.TrueString, StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(text, bool.FalseString, StringComparison.OrdinalIgnoreCase)) return false;
        return TryNumber(text, out var number) && number > 0;
    }

    private static void RequireLogicalArity(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireAtLeast(inputs, 2, "logical-transform");
        if (inputs.Count > 16)
            throw new ArgumentException("Module 'logical-transform' supports at most 16 inputs for AND/OR operations.", nameof(inputs));
    }

    private static bool TryNumber(string? value, out double number)
        => double.TryParse(value, NumberStyles.AllowThousands | NumberStyles.Float, CultureInfo.InvariantCulture, out number);
}
