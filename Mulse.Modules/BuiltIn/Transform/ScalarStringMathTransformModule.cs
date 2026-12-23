using System.Globalization;
using System.Text.Json.Nodes;

namespace Mulse.Modules.BuiltIn.Transform;

public sealed class ScalarStringMathTransformModule : ITransformModule
{
    public const string ModuleId = "scalar-string-math-transform";
    private const NumberStyles Numeric = NumberStyles.AllowThousands | NumberStyles.Float;
    private static readonly IReadOnlyList<ModuleSettingOption> Operations =
    [
        new("string-left", "StringLeft — first characters"),
        new("string-right", "StringRight — last characters"),
        new("string-size", "StringSize — character count"),
        new("string-concat", "StringConcat — join text without a separator"),
        new("string-upper", "StringUpperCase — invariant uppercase"),
        new("string-lower", "StringLowerCase — invariant lowercase"),
        new("string-upper-ascii", "Uppercase ASCII only"),
        new("string-lower-ascii", "Lowercase ASCII only"),
        new("normalize-whitespace", "Normalize XML whitespace"),
        new("string-trim", "StringTrim — trim both ends"),
        new("string-trim-left", "StringTrimLeft — trim the start"),
        new("string-trim-right", "StringTrimRight — trim the end"),
        new("string-substring", "StringSubstring — zero-based slice"),
        new("string-contains", "StringContains — ordinal text search"),
        new("string-replace", "StringReplace — ordinal replacement"),
        new("math-int", "MathInt — round down"),
        new("math-abs", "MathAbs — absolute value"),
        new("math-divide", "MathDivide — divide with 15 significant digits"),
        new("math-add", "MathAdd — add with 15 significant digits"),
        new("math-subtract", "MathSubtract — subtract in order"),
        new("math-multiply", "MathMultiply — multiply in order")
    ];

    public ModuleDescriptor Descriptor { get; } = new(
        ModuleId,
        "String and math operations",
        ModuleKind.Transform,
        "Reusable scalar string and math operations for shared mapping and transform chains across supported formats. Semantics align with compatibility formula helpers, including argument limits, invariant culture, and 15-significant-digit math formatting. Select an operation, then connect its inputs in argument order.",
        [new("operation", "Operation", "Choose the formula operation. Inputs are consumed in the order shown by the selected operation.", true, ModuleSettingInputKind.Select, "string-left", Operations)]);

    public Task<JsonNode?> InvokeAsync(
        FlowExecutionContext context,
        IReadOnlyList<JsonNode?> inputs,
        ModuleStepDefinition step,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var operation = ModuleSettingReader.GetRequired(step.Settings, "operation", Descriptor.Id);
        var result = operation switch
        {
            "string-left" => StringLeft(inputs),
            "string-right" => StringRight(inputs),
            "string-size" => StringSize(inputs),
            "string-concat" => StringConcat(inputs),
            "string-upper" => StringCase(inputs, upper: true),
            "string-lower" => StringCase(inputs, upper: false),
            "string-upper-ascii" => AsciiCase(inputs, upper: true),
            "string-lower-ascii" => AsciiCase(inputs, upper: false),
            "normalize-whitespace" => NormalizeWhitespace(inputs),
            "string-trim" => Trim(inputs, left: true, right: true),
            "string-trim-left" => Trim(inputs, left: true, right: false),
            "string-trim-right" => Trim(inputs, left: false, right: true),
            "string-substring" => Substring(inputs),
            "string-contains" => Contains(inputs),
            "string-replace" => Replace(inputs),
            "math-int" => MathInt(inputs),
            "math-abs" => MathAbs(inputs),
            "math-divide" => MathDivide(inputs),
            "math-add" => MathFold(inputs, static (left, right) => left + right),
            "math-subtract" => MathFold(inputs, static (left, right) => left - right),
            "math-multiply" => MathFold(inputs, static (left, right) => left * right),
            _ => throw new ArgumentException($"Module '{Descriptor.Id}' has an unsupported operation '{operation}'.", "operation")
        };
        return Task.FromResult(result);
    }

    private static JsonNode StringLeft(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 2, ModuleId);
        var text = Text(inputs[0]);
        return TransformValues.CreateText(ParseNumber(inputs[1], out var count) && (int)count is var length && length > 0
            ? length <= text.Length ? text[..length] : text
            : string.Empty);
    }

    private static JsonNode StringRight(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 2, ModuleId);
        var text = Text(inputs[0]);
        return TransformValues.CreateText(ParseNumber(inputs[1], out var count) && (int)count is var length && length > 0
            ? length <= text.Length ? text[^length..] : text
            : string.Empty);
    }

    private static JsonNode StringSize(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        return TransformValues.CreateText(Format(Text(inputs[0]).Length));
    }

    private static JsonNode StringConcat(IReadOnlyList<JsonNode?> inputs)
    {
        RequireRange(inputs, 2, 32);
        return TransformValues.CreateText(string.Concat(inputs.Select(Text)));
    }

    private static JsonNode StringCase(IReadOnlyList<JsonNode?> inputs, bool upper)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        var text = Text(inputs[0]);
        return TransformValues.CreateText(upper ? text.ToUpper(CultureInfo.InvariantCulture) : text.ToLower(CultureInfo.InvariantCulture));
    }

    private static JsonNode AsciiCase(IReadOnlyList<JsonNode?> inputs, bool upper)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        var text = Text(inputs[0]);
        return TransformValues.CreateText(string.Create(text.Length, (text, upper), static (destination, state) =>
        {
            for (var index = 0; index < state.text.Length; index++)
            {
                var character = state.text[index];
                destination[index] = state.upper
                    ? character is >= 'a' and <= 'z' ? (char)(character - ('a' - 'A')) : character
                    : character is >= 'A' and <= 'Z' ? (char)(character + ('a' - 'A')) : character;
            }
        }));
    }

    private static JsonNode NormalizeWhitespace(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        var text = Text(inputs[0]);
        var result = new System.Text.StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var character in text)
        {
            if (character is ' ' or '\t' or '\r' or '\n')
            {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (pendingSpace) result.Append(' ');
            result.Append(character);
            pendingSpace = false;
        }
        return TransformValues.CreateText(result.ToString());
    }

    private static JsonNode Trim(IReadOnlyList<JsonNode?> inputs, bool left, bool right)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        var text = Text(inputs[0]);
        return TransformValues.CreateText(left && right ? text.Trim() : left ? text.TrimStart() : text.TrimEnd());
    }

    private static JsonNode Substring(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 3, ModuleId);
        var text = Text(inputs[0]);
        if (!ParseNumber(inputs[1], out var start) || !ParseNumber(inputs[2], out var length)
            || start < 0 || start > text.Length || length < 0)
            return TransformValues.CreateText(string.Empty);
        var offset = (int)start;
        return TransformValues.CreateText(text.Substring(offset, (int)Math.Min(length, text.Length - offset)));
    }

    private static JsonNode Contains(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 2, ModuleId);
        return JsonValue.Create(Text(inputs[0]).Contains(Text(inputs[1]), StringComparison.Ordinal));
    }

    private static JsonNode Replace(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 3, ModuleId);
        var text = Text(inputs[0]);
        var find = Text(inputs[1]);
        return TransformValues.CreateText(find.Length == 0 ? text : text.Replace(find, Text(inputs[2]), StringComparison.Ordinal));
    }

    private static JsonNode MathInt(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        if (!ParseNumber(inputs[0], out var number)) return TransformValues.CreateText(string.Empty);
        try
        {
            var integer = Convert.ToInt32(number, CultureInfo.InvariantCulture);
            if (integer > number) integer--;
            return TransformValues.CreateText(integer.ToString(CultureInfo.InvariantCulture));
        }
        catch (OverflowException)
        {
            return TransformValues.CreateText(string.Empty);
        }
    }

    private static JsonNode MathAbs(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 1, ModuleId);
        return TransformValues.CreateText(ParseNumber(inputs[0], out var number) ? Format(number < 0 ? -number : number) : string.Empty);
    }

    private static JsonNode MathDivide(IReadOnlyList<JsonNode?> inputs)
    {
        TransformValues.RequireExactly(inputs, 2, ModuleId);
        return TransformValues.CreateText(ParseNumber(inputs[0], out var left) && ParseNumber(inputs[1], out var right) && right != 0
            ? Format(left / right)
            : string.Empty);
    }

    private static JsonNode MathFold(IReadOnlyList<JsonNode?> inputs, Func<double, double, double> operation)
    {
        RequireRange(inputs, 2, 16);
        if (!ParseNumber(inputs[0], out var result)) return TransformValues.CreateText(string.Empty);
        foreach (var input in inputs.Skip(1))
        {
            if (!ParseNumber(input, out var value)) return TransformValues.CreateText(string.Empty);
            var formatted = Format(operation(result, value));
            if (!double.TryParse(formatted, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                return TransformValues.CreateText(string.Empty);
        }
        return TransformValues.CreateText(Format(result));
    }

    private static string Text(JsonNode? input) => TransformValues.ToText(input) ?? string.Empty;

    private static bool ParseNumber(JsonNode? input, out double value)
        => double.TryParse(Text(input), Numeric, CultureInfo.InvariantCulture, out value);

    private static string Format(double value) => value.ToString("G15", CultureInfo.InvariantCulture);

    private static void RequireRange(IReadOnlyList<JsonNode?> inputs, int minimum, int maximum)
    {
        if (inputs.Count < minimum || inputs.Count > maximum)
            throw new ArgumentException($"Module '{ModuleId}' requires between {minimum} and {maximum} inputs but received {inputs.Count}.", nameof(inputs));
    }
}
