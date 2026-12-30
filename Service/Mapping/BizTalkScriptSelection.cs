using System.Xml.Linq;

namespace Service.Mapping;

internal sealed record BizTalkScriptChoice(string Language, string Code, IReadOnlyList<(string Language, string Code)> Alternates)
{
    public bool IsXslt => Language is "Xslt" or "XsltCallTemplate";
}

internal static class BizTalkScriptSelection
{
    private static readonly string[] DefaultPrecedence = ["CSharp", "ExternalAssembly", "VbNet", "JScript", "XsltCallTemplate", "Xslt"];

    public static IReadOnlyList<string> ReadPrecedence(XElement root)
    {
        var precedence = root.Descendants("ScriptTypePrecedence").Elements()
            .Where(entry => (string?)entry.Attribute("Enabled") != "No")
            .Select(entry => entry.Name.LocalName).ToArray();
        return precedence.Length == 0 ? DefaultPrecedence : precedence;
    }

    // Script source is retained for documentation only; selection does not execute it.
    public static BizTalkScriptChoice? Choose(XElement functoid, IReadOnlyList<string> precedence)
    {
        var scripts = functoid.Elements("ScripterCode").Elements("Script")
            .Select(script => (Language: (string?)script.Attribute("Language") ?? string.Empty, Code: script.Value)).ToArray();
        if (scripts.Length == 0) return null;
        var real = scripts.Where(script => !string.IsNullOrWhiteSpace(script.Code) && !BizTalkXsltStub.IsSample(script.Code)).ToArray();
        if (real.Length == 0) real = scripts[..1];
        int Rank(string language) => precedence.ToList().IndexOf(language) is var found && found >= 0 ? found : int.MaxValue;
        var ordered = real.Select((script, index) => (script, index)).OrderBy(entry => Rank(entry.script.Language)).ThenBy(entry => entry.index).Select(entry => entry.script).ToArray();
        return new(ordered[0].Language, ordered[0].Code, ordered[1..]);
    }
}
