using System.Globalization;
using System.Xml.Linq;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

// Bounded scalar script graphs; unproven constructs use the validated importer.
internal static class BizTalkDirectScriptGraph
{
    private sealed record Resolved(ParsedDataFormulaExpression Expression, ParsedDataFormulaExpression? Condition, int Nodes, int Depth, IReadOnlyList<int> Children);

    internal static bool TryResolve(XElement root, XElement[] links, IReadOnlyList<XElement> functoids,
        Func<string, int, (string Path, string Note)?> source, Func<string, (string Note, bool Record)?> target,
        CancellationToken cancellationToken, out XElement[] directLinks,
        out IReadOnlyDictionary<string, BizTalkDirectFormulaGraph.FormulaTarget> targets,
        out IReadOnlyList<ParsedDataFormulaFunction> functions, out IReadOnlyList<string> pending, out int[] usedFids, out int[] valueMappingFids,
        Func<string, IReadOnlyList<string>?>? indexLevels = null)
    {
        directLinks = links;
        targets = new Dictionary<string, BizTalkDirectFormulaGraph.FormulaTarget>();
        functions = [];
        pending = [];
        usedFids = [];
        valueMappingFids = [];
        if (functoids.Count is < 1 or > 64) return false;
        var definitions = new Dictionary<string, (int Id, int Fid, XElement Element, XElement[] Parameters)>(StringComparer.Ordinal);
        foreach (var functoid in functoids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Element(functoid, "Functoid", "FunctoidID", "Functoid-FID", "X-Cell", "Y-Cell", "Label", "Comments", "Functoid-Name")
                || !int.TryParse((string?)functoid.Attribute("FunctoidID"), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || id.ToString(CultureInfo.InvariantCulture) != (string?)functoid.Attribute("FunctoidID")
                || !int.TryParse((string?)functoid.Attribute("Functoid-FID"), NumberStyles.None, CultureInfo.InvariantCulture, out var fid)
                || fid.ToString(CultureInfo.InvariantCulture) != (string?)functoid.Attribute("Functoid-FID")
                || (fid is not (260 or 374 or 375) && !BizTalkDirectFormulaGraph.TryGetMixedGraphFunction(fid, out _))) return false;
            var sections = functoid.Elements().ToArray();
            if (sections.Count(item => item.Name == "Input-Parameters") > 1) return false;
            var inputs = sections.SingleOrDefault(item => item.Name == "Input-Parameters");
            if (inputs is not null && !Element(inputs, "Input-Parameters")) return false;
            if (fid == 260)
            {
                if (inputs is null || sections.Length != 2 || sections.Count(item => item.Name == "ScripterCode") != 1) return false;
                var scriptSection = sections.Single(item => item.Name == "ScripterCode");
                if (!Element(scriptSection, "ScripterCode")) return false;
                var scripts = scriptSection.Elements().ToArray();
                if (scripts.Length == 0 || scripts.Any(script => script.Name != "Script" || script.HasElements
                    || script.Attributes().Count() != 1 || (string?)script.Attribute("Language") is not ("CSharp" or "Xslt" or "XsltCallTemplate"))) return false;
            }
            else if (sections.Length != (inputs is null ? 0 : 1)) return false;
            var parameters = (inputs?.Elements() ?? []).Select(parameter => (Element: parameter,
                Index: int.TryParse((string?)parameter.Attribute("linkIndex"), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : -1))
                .OrderBy(item => item.Index).ToArray();
            if (fid == 260 ? parameters.Length > 16 : fid is 374 or 375 ? parameters.Length != 2
                : !BizTalkDirectFormulaGraph.TryGetMixedGraphFunction(fid, out var function) || parameters.Length < function.Min || parameters.Length > function.Max) return false;
            if (parameters.Any(item => !Element(item.Element, "Parameter", "Type", "Value", "Guid", "linkIndex") || item.Element.HasElements)
                || !parameters.Select(item => item.Index).SequenceEqual(Enumerable.Range(0, parameters.Length))
                || !definitions.TryAdd(id.ToString(CultureInfo.InvariantCulture), (id, fid, functoid, parameters.Select(item => item.Element).ToArray()))) return false;
        }
        var registry = new BizTalkScriptRegistry();
        var targetsByFunctoid = new Dictionary<int, List<string>>();
        var resolvedTargets = new Dictionary<string, BizTalkDirectFormulaGraph.FormulaTarget>(StringComparer.Ordinal);
        var used = new HashSet<XElement>();
        var cache = new Dictionary<string, Resolved>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var precedence = BizTalkScriptSelection.ReadPrecedence(root);
        var outputs = links.Where(link => (string?)link.Attribute("LinkFrom") is { } from && definitions.ContainsKey(from)
            && (string?)link.Attribute("LinkTo") is { } to && !definitions.ContainsKey(to)).ToArray();
        if (outputs.Any(output => target((string)output.Attribute("LinkTo")!) is null)) return false;
        foreach (var output in outputs.OrderBy(output => target((string)output.Attribute("LinkTo")!)!.Value.Record))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = (string)output.Attribute("LinkFrom")!;
            var to = (string)output.Attribute("LinkTo")!;
            var note = target(to)!.Value.Note;
            if (Resolve(from) is not { } resolved
                || !resolvedTargets.TryAdd(to, new(Clone(resolved.Expression), resolved.Condition is null ? null : Clone(resolved.Condition)))) return false;
            used.Add(output);
            var seen = new HashSet<int>();
            var stack = new Stack<string>([from]);
            while (stack.TryPop(out var current))
            {
                var id = definitions[current].Id;
                if (!seen.Add(id)) continue;
                var targetNotes = targetsByFunctoid.TryGetValue(id, out var existing) ? existing : targetsByFunctoid[id] = [];
                if (!targetNotes.Contains(note)) targetNotes.Add(note);
                foreach (var child in cache[current].Children) stack.Push(child.ToString(CultureInfo.InvariantCulture));
            }
        }
        if (cache.Count != definitions.Count || links.Any(link =>
            (definitions.ContainsKey((string?)link.Attribute("LinkFrom") ?? "") || definitions.ContainsKey((string?)link.Attribute("LinkTo") ?? "")) && !used.Contains(link))) return false;
        var documentation = BizTalkScriptDocumentation.Build(registry, (string?)root.Attribute("Name") ?? "unnamed map",
            targetsByFunctoid, new Dictionary<string, List<string>>());
        functions = documentation.Select(function => new ParsedDataFormulaFunction
        {
            Name = function.Name,
            Description = function.Description,
            Parameters = function.Parameters.Select(parameter => new ParsedDataFormulaParameter { Name = parameter.Name, Description = parameter.Description }).ToList(),
            OriginalSource = function.OriginalSource,
            OriginalSourceLanguage = function.OriginalSourceLanguage,
            Usages = function.Usages.ToList()
        }).ToArray();
        targets = resolvedTargets;
        pending = registry.Stubs.Select(stub => stub.Name).ToArray();
        usedFids = definitions.Values.Where(definition => definition.Fid is not (260 or 374 or 375)).Select(definition => definition.Fid).Distinct().Order().ToArray();
        valueMappingFids = definitions.Values.Where(definition => definition.Fid is 374 or 375).Select(definition => definition.Fid).Distinct().Order().ToArray();
        directLinks = links.Where(link => !used.Contains(link)).ToArray();
        return true;

        Resolved? Resolve(string id)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cache.TryGetValue(id, out var known)) return known;
            if (!active.Add(id)) return null;
            try
            {
                var definition = definitions[id];
                var arguments = new List<ParsedDataFormulaExpression>();
                var notes = new List<string>();
                var children = new List<int>();
                var inputs = new HashSet<XElement>();
                var nodes = 1;
                var depth = 1;
                for (var index = 0; index < definition.Parameters.Length; index++)
                {
                    var parameter = definition.Parameters[index];
                    var value = (string?)parameter.Attribute("Value");
                    if (value is null || (definition.Fid == 323 && index == 0 && (string?)parameter.Attribute("Type") != "link")) return null;
                    if ((string?)parameter.Attribute("Type") == "constant")
                    {
                        if (definition.Fid is 322 or 474 or >= 324 and <= 328) return null;
                        notes.Add($"constant \"{BizTalkScriptStub.Clip(value, 60)}\"");
                        arguments.Add(new() { Kind = "Constant", Constant = value });
                        nodes++;
                        depth = Math.Max(depth, 2);
                    }
                    else if ((string?)parameter.Attribute("Type") == "link")
                    {
                        var matches = links.Where(link => (string?)link.Attribute("LinkID") == value && (string?)link.Attribute("LinkTo") == id).ToArray();
                        if (matches.Length != 1 || !inputs.Add(matches[0]) || (string?)matches[0].Attribute("LinkFrom") is not { } from) return null;
                        used.Add(matches[0]);
                        if (definitions.TryGetValue(from, out var childDefinition))
                        {
                            if (definition.Fid is 322 or 474 or >= 324 and <= 328 || definition.Fid == 323 && index == 0) return null;
                            var child = Resolve(from);
                            if (child is null || child.Condition is not null) return null;
                            children.Add(childDefinition.Id);
                            notes.Add($"result of functoid {childDefinition.Id} (FID {childDefinition.Fid})");
                            arguments.Add(Clone(child.Expression));
                            nodes += child.Nodes;
                            depth = Math.Max(depth, child.Depth + 1);
                        }
                        else
                        {
                            if (source(from, definition.Fid) is not { } field) return null;
                            notes.Add("source " + field.Note);
                            arguments.Add(new() { Kind = "Source", SourcePath = field.Path });
                            nodes++;
                            depth = Math.Max(depth, 2);
                        }
                    }
                    else return null;
                    if (nodes > 64 || depth > 8) return null;
                }
                if (links.Count(link => (string?)link.Attribute("LinkTo") == id) != inputs.Count) return null;
                if (definition.Fid == 323 && !BizTalkDirectFormulaGraph.TryExpandIndex(arguments, ref nodes, out arguments, indexLevels)) return null;
                ParsedDataFormulaExpression expression;
                ParsedDataFormulaExpression? condition = null;
                if (definition.Fid == 260)
                {
                    var name = registry.Register(definition.Id, BizTalkScriptSelection.Choose(definition.Element, precedence), notes, false);
                    expression = new() { Kind = "Custom", Name = name, Arguments = arguments };
                }
                else if (definition.Fid is 374 or 375)
                {
                    condition = arguments[0];
                    expression = arguments[1];
                }
                else
                {
                    if (!BizTalkDirectFormulaGraph.TryGetMixedGraphFunction(definition.Fid, out var function)) return null;
                    expression = new() { Kind = "Function", Function = function.Name, Arguments = arguments };
                }
                return cache[id] = new(expression, condition, nodes, depth, children);
            }
            finally { active.Remove(id); }
        }
    }

    private static ParsedDataFormulaExpression Clone(ParsedDataFormulaExpression expression)
        => new() { Kind = expression.Kind, Name = expression.Name, Function = expression.Function, SourcePath = expression.SourcePath, Constant = expression.Constant,
            Arguments = expression.Arguments.Select(Clone).ToList() };

    private static bool Element(XElement element, string name, params string[] attributes)
        => element.Name == name && element.Attributes().All(attribute => attribute.Name.NamespaceName.Length == 0 && attributes.Contains(attribute.Name.LocalName, StringComparer.Ordinal))
            && element.Nodes().All(node => node is XElement || node is XText text && string.IsNullOrWhiteSpace(text.Value));
}
