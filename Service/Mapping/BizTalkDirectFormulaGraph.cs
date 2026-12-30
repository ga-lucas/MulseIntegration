using System.Globalization;
using System.Xml.Linq;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

// A deliberately bounded subset; an unrecognized or ambiguous graph stays with the validated importer.
internal static class BizTalkDirectFormulaGraph
{
    private static readonly IReadOnlyDictionary<int, (string Name, int Min, int Max)> Functions =
        new Dictionary<int, (string, int, int)>
        {
            [102] = ("StringLeft", 2, 2), [103] = ("StringLowerCase", 1, 1), [104] = ("StringRight", 2, 2),
            [105] = ("StringSize", 1, 1), [107] = ("StringConcat", 2, 32), [108] = ("StringTrimLeft", 1, 1),
            [109] = ("StringTrimRight", 1, 1), [110] = ("StringUpperCase", 1, 1), [111] = ("MathAbs", 1, 1),
            [112] = ("MathInt", 1, 1), [118] = ("MathAdd", 2, 16), [119] = ("MathSubtract", 2, 16),
            [120] = ("MathMultiply", 2, 16), [121] = ("MathDivide", 2, 2),
            [123] = ("DateCurrentDate", 0, 0), [125] = ("DateCurrentDateTime", 0, 0),
            [311] = ("LogicalGt", 2, 2), [312] = ("LogicalGte", 2, 2), [313] = ("LogicalLt", 2, 2),
            [314] = ("LogicalLte", 2, 2), [315] = ("LogicalEq", 2, 2), [316] = ("LogicalNe", 2, 2),
            [320] = ("LogicalOr", 2, 16), [321] = ("LogicalAnd", 2, 16), [322] = ("RecordCount", 1, 1),
            [323] = ("IndexValue", 2, 8), [324] = ("CumulativeSum", 1, 1), [325] = ("CumulativeAverage", 1, 1), [326] = ("CumulativeMin", 1, 1),
            [327] = ("CumulativeMax", 1, 1), [328] = ("CumulativeConcat", 1, 1), [474] = ("RecordPosition", 1, 1),
            [701] = ("LogicalExistence", 1, 1), [705] = ("LogicalNot", 1, 1)
        };

    internal static int[] Unverified(IEnumerable<int> fids)
        => fids.Where(fid => fid is not (102 or 104 or 105 or 107 or 110 or 111 or 112 or 121 or 123 or 125 or 311 or 315 or 316 or 321 or 474 or 701)).Order().ToArray();

    internal static bool TryGetMixedGraphFunction(int fid, out (string Name, int Min, int Max) function)
    {
        function = default;
        return Functions.TryGetValue(fid, out function);
    }

    internal sealed record FormulaTarget(ParsedDataFormulaExpression Expression, ParsedDataFormulaExpression? Condition);

    internal static bool TryResolve(XElement[] links, IReadOnlyList<XElement> functoids,
        Func<string, int, string?> sourcePath, CancellationToken cancellationToken,
        out XElement[] directLinks, out IReadOnlyDictionary<string, FormulaTarget> targets,
        out int[] usedFids, out int[] valueMappingFids, Func<string, IReadOnlyList<string>?>? indexLevels = null)
    {
        directLinks = links;
        targets = new Dictionary<string, FormulaTarget>();
        usedFids = [];
        valueMappingFids = [];
        if (functoids.Count is < 1 or > 64) return false;
        var definitions = new Dictionary<string, (int Fid, XElement[] Parameters)>(StringComparer.Ordinal);
        foreach (var element in functoids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Element(element, "Functoid", "FunctoidID", "Functoid-FID", "X-Cell", "Y-Cell", "Label", "Comments", "Functoid-Name")
                || element.Elements().Count() > 1) return false;
            var id = (string?)element.Attribute("FunctoidID");
            var fidText = (string?)element.Attribute("Functoid-FID");
            if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || number.ToString(CultureInfo.InvariantCulture) != id
                || !int.TryParse(fidText, NumberStyles.None, CultureInfo.InvariantCulture, out var fid)
                || fid.ToString(CultureInfo.InvariantCulture) != fidText || (!Functions.ContainsKey(fid) && fid is not (374 or 375))) return false;
            var input = element.Elements().SingleOrDefault();
            if (input is not null && (!Element(input, "Input-Parameters") || input.Attributes().Any())) return false;
            var parameters = input?.Elements().ToArray() ?? [];
            if (parameters.Any(parameter => !Element(parameter, "Parameter", "Type", "Value", "Guid", "linkIndex") || parameter.HasElements)
                || !definitions.TryAdd(id, (fid, parameters))) return false;
        }
        var byLink = links.ToDictionary(link => (string)link.Attribute("LinkID")!, StringComparer.Ordinal);
        var consumed = new HashSet<XElement>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var active = new HashSet<string>(StringComparer.Ordinal);
        var fids = new HashSet<int>();
        var valueMappings = new HashSet<int>();
        var resolvedTargets = new Dictionary<string, FormulaTarget>(StringComparer.Ordinal);
        var outputCount = 0;
        foreach (var link in links)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = (string)link.Attribute("LinkFrom")!;
            var to = (string)link.Attribute("LinkTo")!;
            if (!definitions.ContainsKey(from) || definitions.ContainsKey(to)) continue;
            var nodes = 0;
            var formula = Resolve(from, 1, ref nodes);
            if (formula is null || !resolvedTargets.TryAdd(to, formula)) return false;
            consumed.Add(link);
            outputCount++;
        }
        if (outputCount == 0 || visited.Count != definitions.Count) return false;
        foreach (var link in links)
        {
            var from = (string)link.Attribute("LinkFrom")!;
            var to = (string)link.Attribute("LinkTo")!;
            if ((definitions.ContainsKey(from) || definitions.ContainsKey(to)) && !consumed.Contains(link)) return false;
        }
        directLinks = links.Where(link => !consumed.Contains(link)).ToArray();
        targets = resolvedTargets;
        usedFids = fids.Order().ToArray();
        valueMappingFids = valueMappings.Order().ToArray();
        return true;

        FormulaTarget? Resolve(string id, int depth, ref int nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > 8 || ++nodes > 64 || !active.Add(id)) return null;
            try
            {
                var (fid, parameters) = definitions[id];
                var valueMapping = fid is 374 or 375;
                var definition = valueMapping ? (Name: string.Empty, Min: 2, Max: 2) : Functions[fid];
                if (parameters.Length < definition.Min || parameters.Length > definition.Max) return null;
                var indexed = parameters.Select(parameter => (Element: parameter,
                    Index: int.TryParse((string?)parameter.Attribute("linkIndex"), NumberStyles.None, CultureInfo.InvariantCulture, out var index) ? index : -1))
                    .OrderBy(item => item.Index).ToArray();
                if (!indexed.Select(item => item.Index).SequenceEqual(Enumerable.Range(0, indexed.Length))) return null;
                var args = new List<ParsedDataFormulaExpression>();
                var inputLinks = new HashSet<XElement>();
                foreach (var (parameter, index) in indexed)
                {
                    var value = (string?)parameter.Attribute("Value");
                    if (value is null || (fid == 323 && index == 0 && (string?)parameter.Attribute("Type") != "link")) return null;
                    if ((string?)parameter.Attribute("Type") == "constant")
                    {
                        if (fid is 322 or 474 or >= 324 and <= 328 || ++nodes > 64 || depth + 1 > 8) return null;
                        args.Add(new() { Kind = "Constant", Constant = value });
                    }
                    else if ((string?)parameter.Attribute("Type") == "link")
                    {
                        if (!byLink.TryGetValue(value, out var input) || (string?)input.Attribute("LinkTo") != id || !inputLinks.Add(input)) return null;
                        consumed.Add(input);
                        var from = (string)input.Attribute("LinkFrom")!;
                        if (definitions.ContainsKey(from))
                        {
                            if (fid is 322 or 474 or >= 324 and <= 328 || (fid == 323 && index == 0)) return null;
                            var child = Resolve(from, depth + 1, ref nodes);
                            if (child is null || child.Condition is not null) return null;
                            args.Add(child.Expression);
                        }
                        else
                        {
                            var path = sourcePath(from, fid);
                            if (path is null || ++nodes > 64 || depth + 1 > 8) return null;
                            args.Add(new() { Kind = "Source", SourcePath = path });
                        }
                    }
                    else return null;
                }
                if (links.Count(link => (string?)link.Attribute("LinkTo") == id) != inputLinks.Count) return null;
                if (fid == 323 && !TryExpandIndex(args, ref nodes, out args, indexLevels)) return null;
                visited.Add(id);
                if (valueMapping)
                {
                    valueMappings.Add(fid);
                    return new(args[1], args[0]);
                }
                fids.Add(fid);
                return new(new() { Kind = "Function", Function = definition.Name, Arguments = args }, null);
            }
            finally { active.Remove(id); }
        }
    }

    internal static bool TryExpandIndex(List<ParsedDataFormulaExpression> arguments, ref int nodes, out List<ParsedDataFormulaExpression> expanded,
        Func<string, IReadOnlyList<string>?>? indexLevels = null)
    {
        expanded = [];
        var path = arguments[0].SourcePath;
        if (path is null || !path.StartsWith("xml:/", StringComparison.Ordinal)) return false;
        var segments = path[5..].Split('/');
        var levels = indexLevels is null
            ? Enumerable.Range(0, Math.Max(segments.Length - 2, 0)).Select(level => "xml:/" + string.Join("/", segments.Take(level + 2))).ToArray()
            : indexLevels(path);
        if (levels is null || levels.Count < 1 || levels.Count != arguments.Count - 1 || (nodes += levels.Count) > 64) return false;
        expanded.Add(arguments[0]);
        for (var level = 0; level < levels.Count; level++)
        {
            var index = arguments[level + 1];
            if (!RootIndex(index)) return false;
            expanded.Add(new() { Kind = "Source", SourcePath = levels[level] });
            expanded.Add(index);
        }
        return true;

        bool RootIndex(ParsedDataFormulaExpression expression)
        {
            if (expression.Kind == "Source")
                return expression.SourcePath is { } source && source.StartsWith("xml:/", StringComparison.Ordinal)
                    && (indexLevels is null ? source[5..].Split('/').Length == 2 : indexLevels(source) is { Count: 0 });
            if (expression.Kind == "Constant") return true;
            return expression.Kind == "Function" && expression.Function is not ("RecordCount" or "RecordPosition" or "IndexValue")
                && expression.Function?.StartsWith("Cumulative", StringComparison.Ordinal) != true && expression.Arguments.All(RootIndex);
        }
    }

    private static bool Element(XElement element, string name, params string[] attributes)
        => element.Name == name && element.Attributes().All(attribute => attribute.Name.NamespaceName.Length == 0 && attributes.Contains(attribute.Name.LocalName, StringComparer.Ordinal))
            && element.Nodes().All(node => node is XElement || node is XText text && string.IsNullOrWhiteSpace(text.Value));
}
