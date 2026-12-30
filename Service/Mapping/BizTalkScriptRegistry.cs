using System.Globalization;
using Mulse.Modules.Mapping;

namespace Service.Mapping;

internal sealed class BizTalkScriptRegistry
{
    private readonly Dictionary<string, ScriptStub> stubsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<int, ScriptStub> scriptsByFunctoid = [];

    public IEnumerable<ScriptStub> Stubs => stubsByKey.Values;
    public int Count => stubsByKey.Count;
    public bool ContainsFunctoid(int id) => scriptsByFunctoid.ContainsKey(id);

    public string Register(int id, BizTalkScriptChoice? script, IReadOnlyList<string> inputNotes, bool isRecord)
    {
        if (script is null || string.IsNullOrWhiteSpace(script.Code))
            throw new ArgumentException($"Functoid {id} is a scripting functoid without any code. No partial native map was produced.");
        var code = script.Code;
        var signature = script.IsXslt ? null : BizTalkScriptStub.Parse(BizTalkScriptStub.Strip(code));
        var baseName = script.IsXslt
            ? script.Language == "XsltCallTemplate" && BizTalkXsltStub.Template(code) is { } template ? "Template_" + Sanitize(template) : null
            : signature?.Name;
        if (baseName is null || !ParsedDataFormulaCatalog.IsIdentifier(baseName) || baseName.Length > 56
            || ParsedDataMapping.IsBuiltInFormulaFunction(baseName))
            baseName = $"{(script.IsXslt ? "Xslt" : "Script")}_{id.ToString(CultureInfo.InvariantCulture)}";
        var key = $"{baseName}\0{inputNotes.Count}\0{isRecord}\0{script.Language}\0{code}";
        if (!stubsByKey.TryGetValue(key, out var stub))
        {
            var name = baseName;
            for (var suffix = 2; stubsByKey.Values.Any(existing => existing.Name == name)
                || ParsedDataMapping.IsBuiltInFormulaFunction(name); suffix++)
                name = $"{baseName}_{suffix}";
            var declared = script.IsXslt ? BizTalkXsltStub.Parameters(code).ToArray() : signature?.Parameters?.Select(parameter => parameter.Name).ToArray();
            var names = declared is not null && declared.Length == inputNotes.Count && declared.All(ParsedDataFormulaCatalog.IsIdentifier) && declared.Distinct(StringComparer.Ordinal).Count() == declared.Length
                ? declared
                : Enumerable.Range(1, inputNotes.Count).Select(index => $"param{index}").ToArray();
            stub = new ScriptStub(name, script, signature, names, isRecord);
            stubsByKey[key] = stub;
        }
        stub.Uses.Add((id, inputNotes.ToArray()));
        scriptsByFunctoid[id] = stub;
        return stub.Name;
    }

    private static string Sanitize(string text) => new(text.Select(character => char.IsAsciiLetterOrDigit(character) ? character : '_').ToArray());

    internal sealed class ScriptStub(string name, BizTalkScriptChoice script, BizTalkScriptSignature? signature, IReadOnlyList<string> parameterNames, bool isRecord)
    {
        public string Name { get; } = name;
        public BizTalkScriptChoice Script { get; } = script;
        public bool IsRecord { get; } = isRecord;
        public BizTalkScriptSignature? Signature { get; } = signature;
        public IReadOnlyList<string> ParameterNames { get; } = parameterNames;
        public List<(int FunctoidId, string[] Inputs)> Uses { get; } = [];
    }
}
