using System.Xml.Linq;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkScriptSelectionTests
{
    [Fact]
    public void ExplicitPrecedenceSelectsScriptAndPreservesOrderedAlternates()
    {
        var root = XElement.Parse("""
            <mapsource>
              <ScriptTypePrecedence><Xslt Enabled="Yes"/><CSharp Enabled="No"/><XsltCallTemplate Enabled="Yes"/></ScriptTypePrecedence>
              <Functoid><ScripterCode>
                <Script Language="CSharp">public string F() { return "x"; }</Script>
                <Script Language="XsltCallTemplate">template body</Script>
                <Script Language="Xslt">xslt body</Script>
              </ScripterCode></Functoid>
            </mapsource>
            """);

        var choice = Assert.IsType<BizTalkScriptChoice>(BizTalkScriptSelection.Choose(root.Element("Functoid")!, BizTalkScriptSelection.ReadPrecedence(root)));

        Assert.Equal("Xslt", choice.Language);
        Assert.Equal("xslt body", choice.Code);
        Assert.Equal(new[] { "XsltCallTemplate", "CSharp" }, choice.Alternates.Select(alternate => alternate.Language));
        Assert.True(choice.IsXslt);
    }

    [Fact]
    public void DisabledOnlyPrecedenceUsesDefaultAndKeepsUnknownLanguagesStable()
    {
        var root = XElement.Parse("""
            <mapsource>
              <ScriptTypePrecedence><Xslt Enabled="No"/></ScriptTypePrecedence>
              <Functoid><ScripterCode>
                <Script Language="Other1">first</Script>
                <Script Language="CSharp">public string F() { return "x"; }</Script>
                <Script Language="Other2">second</Script>
              </ScripterCode></Functoid>
            </mapsource>
            """);

        var choice = Assert.IsType<BizTalkScriptChoice>(BizTalkScriptSelection.Choose(root.Element("Functoid")!, BizTalkScriptSelection.ReadPrecedence(root)));

        Assert.Equal("CSharp", choice.Language);
        Assert.Equal(new[] { "Other1", "Other2" }, choice.Alternates.Select(alternate => alternate.Language));
        Assert.False(choice.IsXslt);
    }

    [Fact]
    public void EmptyAndMissingScriptsPreserveOriginalFailClosedInputs()
    {
        var precedence = BizTalkScriptSelection.ReadPrecedence(new XElement("mapsource"));
        Assert.Null(BizTalkScriptSelection.Choose(new XElement("Functoid"), precedence));
        var functoid = XElement.Parse("<Functoid><ScripterCode><Script Language='CSharp'>  </Script><Script Language='Xslt'></Script></ScripterCode></Functoid>", LoadOptions.PreserveWhitespace);

        var choice = Assert.IsType<BizTalkScriptChoice>(BizTalkScriptSelection.Choose(functoid, precedence));

        Assert.Equal("CSharp", choice.Language);
        Assert.Equal("  ", choice.Code);
        Assert.Empty(choice.Alternates);
    }
}
