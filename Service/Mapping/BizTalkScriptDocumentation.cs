using System.Text;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

internal sealed record BizTalkScriptParameterDocumentation(string Name, string Description);
internal sealed record BizTalkScriptFunctionDocumentation(string Name, string Description,
    IReadOnlyList<BizTalkScriptParameterDocumentation> Parameters, string OriginalSource,
    string OriginalSourceLanguage, IReadOnlyList<string> Usages);

internal static class BizTalkScriptDocumentation
{
    public static IReadOnlyList<BizTalkScriptFunctionDocumentation> Build(BizTalkScriptRegistry registry, string mapName,
        IReadOnlyDictionary<int, List<string>> targetsByFunctoid, IReadOnlyDictionary<string, List<string>> recordNotes)
    {
        if (registry.Count > ParsedDataFormulaCatalog.MaxCustomFunctions)
            throw new ArgumentException($"The map has {registry.Count} distinct scripting functoids; at most {ParsedDataFormulaCatalog.MaxCustomFunctions} can be imported as stubs. No partial native map was produced.");
        return registry.Stubs.Select(stub =>
        {
            var script = stub.Script;
            var stripped = script.IsXslt ? script.Code : BizTalkScriptStub.Strip(script.Code);
            var text = new StringBuilder();
            if (script.IsXslt)
            {
                text.AppendLine($"Imported BizTalk scripting functoid (FID 260, {script.Language}) from map '{mapName}'. The original XSLT is kept below for reference and is never run.");
                text.AppendLine(stub.IsRecord
                    ? "This functoid builds a whole target record, not one value, so it cannot be written as a formula and nothing was converted for it. Rebuild the record from native field mappings plus a record link in the mapping designer, then delete this stub. The map fails closed while the stub exists."
                    : "This functoid writes its output into one target field. Implement the function as a formula that returns the text value the XSLT computes (the field mapping writes the element itself), or replace the call.");
                if (BizTalkXsltStub.Template(script.Code) is { } templateName) text.AppendLine($"Named template: {templateName}");
            }
            else
            {
                text.AppendLine($"Imported BizTalk scripting functoid (FID 260) from map '{mapName}'. The original C# is kept below for reference and is never run: implement this function as a formula (Body) to use the map.");
                if (stub.Signature is { } signature)
                {
                    text.AppendLine($"Original signature: {signature.Display}");
                    text.AppendLine($"Returns: {signature.ReturnType}");
                    if (signature.PublicMethods > 1) text.AppendLine($"Note: the script declares {signature.PublicMethods} public methods; the first was described.");
                }
                else text.AppendLine("The method signature could not be read from the script.");
            }
            var first = stub.Uses[0];
            for (var index = 0; index < stub.ParameterNames.Count; index++)
                text.AppendLine($"Input {index + 1} ({stub.ParameterNames[index]}{(stub.Signature?.Parameters is { } declared && declared.Count == stub.ParameterNames.Count ? ": " + declared[index].Type : string.Empty)}) - first use: {first.Inputs[index]}");
            var hints = script.IsXslt ? BizTalkXsltStub.Describe(script.Language, stripped) : BizTalkScriptStub.Hints(stripped);
            if (hints.Count > 0) text.AppendLine("Detected behavior: " + string.Join("; ", hints) + ".");
            foreach (var path in stub.Uses.SelectMany(use => targetsByFunctoid.TryGetValue(use.FunctoidId, out var fed) ? (IEnumerable<string>)fed : Array.Empty<string>()).Distinct(StringComparer.Ordinal))
                if (recordNotes.TryGetValue(path, out var notes))
                    foreach (var note in notes) text.AppendLine($"Target record {path}: {note}.");
            if (script.Alternates.Count > 0)
                text.AppendLine($"Note: this functoid also holds {string.Join(", ", script.Alternates.Select(alternate => alternate.Language))} script text. BizTalk keeps one script per language and the map file does not name the active one; the {script.Language} script was chosen from the map's script precedence (one compiled example agrees). The others are appended to the original source below.");
            var usages = stub.Uses.Take(ParsedDataFormulaCatalog.MaxUsages).Select(use =>
                BizTalkScriptStub.Clip($"Map '{mapName}', functoid {use.FunctoidId}: inputs ({string.Join("; ", use.Inputs)})"
                    + (targetsByFunctoid.TryGetValue(use.FunctoidId, out var targets) && targets.Count > 0 ? " -> feeds " + string.Join(", ", targets) : string.Empty),
                    ParsedDataFormulaCatalog.MaxUsageLength)).ToArray();
            var original = script.Code.Trim();
            foreach (var alternate in script.Alternates)
                original += $"\n\n----- alternate {alternate.Language} script (not chosen) -----\n{alternate.Code.Trim()}";
            var parameters = stub.ParameterNames.Select((name, index) => new BizTalkScriptParameterDocumentation(name,
                BizTalkScriptStub.Clip(stub.Signature?.Parameters is { } declared && declared.Count == stub.ParameterNames.Count ? declared[index].Type : "unknown type", ParsedDataFormulaCatalog.MaxDescriptionLength))).ToArray();
            return new BizTalkScriptFunctionDocumentation(stub.Name,
                BizTalkScriptStub.Clip(text.ToString().TrimEnd(), ParsedDataFormulaCatalog.MaxDescriptionLength), parameters,
                BizTalkScriptStub.Clip(original, ParsedDataFormulaCatalog.MaxOriginalSourceLength), script.Language, usages);
        }).ToArray();
    }
}
