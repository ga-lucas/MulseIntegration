using System.Text.Json;
using System.Text.RegularExpressions;
using Mulse.Modules.Mapping;

namespace Mulse.Modules.Orchestration;

internal sealed record OdxStaticTransformBinding(OdxActivity Activity, IReadOnlyList<int> DeclarationIds, int OutputReferenceId);

internal static partial class OdxStaticTransformBindings
{
    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Identifier();

    public static OdxStaticTransformBinding Bind(OdxNode node, OdxNode construct, OdxNode service,
        IReadOnlyList<OdxNode> allNodes, IReadOnlyList<RenderDispatchCase> choices, IRenderModuleInvoker invoker)
    {
        if (node.ShapeType != "Transform" || construct.ShapeType != "Construct" || node.ParentId != construct.Id
            || node.ParentLink != "" || construct.Children.Count != 2 || construct.Children.Count(child => child.ShapeType == "Transform") != 1)
            throw new NotSupportedException("A static ODX transform requires a construct containing exactly one transform and its output reference, with no unsupported transform relationship.");
        if (node.Properties.Keys.Any(key => key is not ("Name" or "ClassName"))
            || construct.Properties.Keys.Any(key => key is not "Name"))
            throw new NotSupportedException("Static ODX transform or construct contains unrecognized semantics.");
        var identity = node.Properties.GetValueOrDefault("ClassName", "");
        if (string.IsNullOrWhiteSpace(identity) || identity != identity.Trim())
            throw new NotSupportedException("A static ODX transform requires an exact map class identity.");
        var choice = RenderDispatchDefinition.Read(JsonSerializer.Serialize(choices, new JsonSerializerOptions(JsonSerializerDefaults.Web)))
            .SingleOrDefault(item => string.Equals(item.Value, identity, StringComparison.Ordinal))
            ?? throw new NotSupportedException($"Static ODX transform {node.Id} has no exact configured map choice for '{identity}'.");
        var inputs = new List<string>();
        var outputs = new List<string>();
        foreach (var child in node.Children)
        {
            if (child.ShapeType != "MessagePartRef" || child.Children.Count != 0
                || child.ParentLink is not ("Transform_InputMessagePartRef" or "Transform_OutputMessagePartRef")
                || child.Properties.Keys.Any(key => key is not ("Name" or "MessageRef" or "PartRef"))
                || !string.IsNullOrWhiteSpace(child.Properties.GetValueOrDefault("PartRef")))
                throw new NotSupportedException("A static ODX transform supports only whole-message input and output references without additional semantics.");
            var name = child.Properties.GetValueOrDefault("MessageRef", "");
            if (!Identifier().IsMatch(name)) throw new NotSupportedException("Static ODX transform message names must be exact identifiers.");
            (child.ParentLink == "Transform_InputMessagePartRef" ? inputs : outputs).Add(name);
        }
        if (inputs.Count is < 1 or > 32 || outputs.Count != 1 || inputs.Distinct(StringComparer.Ordinal).Count() != inputs.Count
            || inputs.Contains(outputs[0], StringComparer.Ordinal))
            throw new NotSupportedException("A static ODX transform needs 1-32 distinct inputs and one separate output.");
        var output = outputs[0];
        var reference = construct.Children.SingleOrDefault(child => child.ShapeType == "MessageRef");
        if (reference is null || reference.ParentLink != "" || reference.Children.Count != 0 || reference.Properties.GetValueOrDefault("Ref") != output
            || reference.Properties.Keys.Any(key => key is not ("Name" or "Ref")))
            throw new NotSupportedException("A static ODX transform must match the construct's exact whole-message output reference.");
        var declarationIds = new List<int>();
        foreach (var name in inputs.Append(output))
        {
            var declarations = allNodes.Where(item => item.ShapeType is "MessageDeclaration" or "VariableDeclaration")
                .Where(item => item.Name == name).ToArray();
            if (declarations.Length != 1 || declarations[0].ShapeType != "MessageDeclaration" || declarations[0].ParentId != service.Id
                || declarations[0].Children.Count != 0 || declarations[0].Properties.Keys.Any(key => key is not ("Name" or "Type" or "InitialValue" or "ParamDirection"))
                || !string.IsNullOrEmpty(declarations[0].Properties.GetValueOrDefault("InitialValue"))
                || declarations[0].Properties.GetValueOrDefault("ParamDirection", "In") != "In")
                throw new NotSupportedException($"Static ODX transform message '{name}' requires one uninitialized service-level message declaration without unsupported semantics.");
            declarationIds.Add(declarations[0].Id);
        }
        return new(async (_, frame, token) =>
        {
            token.ThrowIfCancellationRequested();
            var messages = inputs.Select(name => frame.Messages.TryGetValue(name, out var message) && message.Count == 1
                ? message : throw new InvalidOperationException($"Static ODX transform requires exactly one initialized payload for '{name}'.")).ToArray();
            var rendered = await invoker.RenderAsync(choice.Module, frame.Context,
                new IntegrationBatch(messages.SelectMany(message => message.Payloads).ToArray()), choice.Settings, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (rendered.Count != 1) throw new InvalidOperationException("Static ODX transform renderer must return exactly one whole output message.");
            frame.Messages[output] = rendered;
            frame.Variables.Remove(output);
        }, declarationIds, reference.Id);
    }
}
