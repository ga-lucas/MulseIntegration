using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.Modules;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Payloads;
using Mulse.Modules.Pipeline;
using Mulse.Ui.Models;
using Service.Flows;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class SharedBizTalkImportWorkflowTests
{
    [Theory]
    [InlineData("standalone", false, false, false, false, false, false, false, false, false)]
    [InlineData("pipeline", false, false, false, false, false, false, false, false, false)]
    [InlineData("dispatch", false, false, false, false, false, false, false, false, false)]
    [InlineData("native", false, false, false, false, false, false, false, false, false)]
    [InlineData("standalone", true, false, false, false, false, false, false, false, false)]
    [InlineData("standalone", true, true, false, false, false, false, false, false, false)]
    [InlineData("standalone", true, false, true, false, false, false, false, false, false)]
    [InlineData("standalone", true, false, true, true, false, false, false, false, false)]
    [InlineData("standalone", true, false, true, true, true, false, false, false, false)]
    [InlineData("standalone", false, false, true, false, true, false, false, false, false)]
    [InlineData("standalone", false, false, false, false, false, true, false, false, false)]
    [InlineData("standalone", false, false, false, false, false, false, true, false, false)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, false)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true)]
    [InlineData("standalone", false, false, false, false, true, false, true, true, false)]
    [InlineData("standalone", false, false, false, false, true, false, true, true, true)]
    [InlineData("standalone", false, false, false, true, false, false, true, true, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, false, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, false, false, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, false, false, false, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, false, false, false, false, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, false, false, false, true, false, true)]
    [InlineData("standalone", false, false, false, false, false, false, true, true, true, false, false, false, true, false, false, true)]
    [InlineData("standalone", true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, true)]
    [InlineData("standalone", true, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, true, true)]
    public async Task ReviewedImportCanBeUndoneSavedAndExecuted(string owner, bool nested, bool inferred, bool formula, bool mixedScope, bool script, bool firstOccurrence, bool singletonTarget, bool gate, bool rangedGate, bool countGate = false, bool cumulativeGate = false, bool indexGate = false, bool independentCount = false, bool scopedCount = false, bool scopedCumulative = false, bool scalarCount = false, bool pairedScalarCount = false, bool pairedScalarConcat = false)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-shared-import-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(directory);
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            const string source = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string target = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Result" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string map = """<mapsource><SrcTree RootNode_Name="In"/><TrgTree RootNode_Name="Out"/><Pages><Page Name="page"><Links><Link LinkID="1" LinkFrom="/*[local-name()='&lt;Schema&gt;']/*[local-name()='In']/*[local-name()='Value']" LinkTo="/*[local-name()='&lt;Schema&gt;']/*[local-name()='Out']/*[local-name()='Result']"/></Links></Page></Pages></mapsource>""";
            const string nestedSource = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Group" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence><xs:attribute name="id" type="xs:string"/></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string nestedTarget = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Block" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Extra" type="xs:string"/></xs:sequence><xs:attribute name="code" type="xs:string"/></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
            const string nestedMap = """<mapsource><SrcTree RootNode_Name="In"/><TrgTree RootNode_Name="Out"/><Pages><Page Name="page"><Links><Link LinkID="1" LinkFrom="/*[local-name()='&lt;Schema&gt;']/*[local-name()='In']/*[local-name()='Group']" LinkTo="/*[local-name()='&lt;Schema&gt;']/*[local-name()='Out']/*[local-name()='Block']"/><Link LinkID="2" LinkFrom="/*[local-name()='&lt;Schema&gt;']/*[local-name()='In']/*[local-name()='Group']/*[local-name()='Item']" LinkTo="/*[local-name()='&lt;Schema&gt;']/*[local-name()='Out']/*[local-name()='Block']/*[local-name()='Row']"/><Link LinkID="3" LinkFrom="/*[local-name()='&lt;Schema&gt;']/*[local-name()='In']/*[local-name()='Group']/*[local-name()='Item']/*[local-name()='Value']" LinkTo="/*[local-name()='&lt;Schema&gt;']/*[local-name()='Out']/*[local-name()='Block']/*[local-name()='Row']/*[local-name()='Value']"/><Link LinkID="4" LinkFrom="/*[local-name()='&lt;Schema&gt;']/*[local-name()='In']/*[local-name()='Group']/*[local-name()='Item']/@*[local-name()='id']" LinkTo="/*[local-name()='&lt;Schema&gt;']/*[local-name()='Out']/*[local-name()='Block']/*[local-name()='Row']/@*[local-name()='code']"/></Links></Page></Pages></mapsource>""";
            const string identity = """<xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:template match="@*|node()"><xsl:copy><xsl:apply-templates select="@*|node()"/></xsl:copy></xsl:template></xsl:stylesheet>""";
            var sample = rangedGate ? $"<In><Value>yes</Value><Item><Flag>no</Flag></Item><Item><Flag>yes</Flag>{(scopedCount ? "<Fee/>" : "")}</Item>{(independentCount ? "<Fee/>" : "")}</In>" : gate ? "<In><Value>yes</Value></In>" : singletonTarget ? "<In/>" : firstOccurrence ? "<In><Group><Item><Value>he<![CDATA[ll]]>o</Value></Item><Item><Value>later</Value></Item></Group></In>"
                : pairedScalarCount ? "<In><Group><Item id='a'><Value>hello</Value><Tag>a</Tag><Tag>b</Tag></Item><Item><Value>world</Value></Item></Group><Group/></In>"
                : mixedScope ? "<In><Header>H</Header><Group><Item id='a'><Value>hello</Value></Item><Item><Value>world</Value></Item></Group><Group/></In>"
                : nested ? "<In><Group><Item id='a'><Value>hello</Value></Item><Item><Value>world</Value></Item></Group><Group/></In>" : "<In><Value>hello</Value></In>";
            var expectedOutput = pairedScalarCount ? $"<Out><Block><Row code='a'><Value>{(pairedScalarConcat ? "ab" : "2")}</Value></Row><Row><Value>{(pairedScalarConcat ? "" : "0")}</Value></Row></Block><Block/></Out>" : gate ? "<Out><Header><Result>yes</Result></Header></Out>" : singletonTarget ? "<Out><Header/></Out>" : script && !nested ? "<Out><Result>HELLO!</Result></Out>"
                : script ? "<Out><Block><Row code='a'><Value>helloH</Value></Row><Row><Value>worldH</Value></Row></Block><Block/></Out>"
                : mixedScope ? "<Out><Block><Row code='a'><Value>hello!H</Value></Row><Row><Value>world!H</Value></Row></Block><Block/></Out>"
                : formula ? "<Out><Block><Row code='a'><Value>hello!</Value></Row><Row><Value>world!</Value></Row></Block><Block/></Out>"
                : nested ? "<Out><Block><Row code='a'><Value>hello</Value></Row><Row><Value>world</Value></Row></Block><Block/></Out>" : "<Out><Result>hello</Result></Out>";
            var originalMap = JsonSerializer.Serialize(new ParsedDataMap(), ParsedDataMapping.JsonOptions);
            var originalShape = "{\"root\":{\"name\":\"Before\"}}";
            var inner = new Dictionary<string, string> { ["mappingJson"] = originalMap, ["shapeJson"] = originalShape, ["marker"] = "preserve" };
            var module = owner switch { "pipeline" => "render-pipeline", "dispatch" => "render-dispatch", _ => "structured-xml-map-render" };
            var settings = owner switch
            {
                "pipeline" => new Dictionary<string, string> { ["stagesJson"] = JsonSerializer.Serialize(new[] { new { module = "structured-xml-map-render", settings = inner }, new { module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserve" } } }), ["outer"] = "preserve" },
                "dispatch" => new Dictionary<string, string> { ["casesJson"] = JsonSerializer.Serialize(new[] { new { value = "A", module = "structured-xml-map-render", settings = inner }, new { value = "B", module = "xslt-render", settings = new Dictionary<string, string> { ["xsltText"] = identity, ["sibling"] = "preserve" } } }), ["metadataKey"] = "route", ["outer"] = "preserve" },
                _ => inner
            };
            var nativeFlow = new NativeFlowEditorModel { Durable = true, Nodes =
            [new() { Id = "receive", Kind = "Receive", Channel = "input", MessageName = "input" },
             new() { Id = "selected-map", Kind = "Render", Module = "structured-xml-map-render", Settings = inner, InputMessages = ["input"], MessageName = "result" },
             new() { Id = "sibling", Kind = "Render", Module = "xslt-render", Settings = new() { ["xsltText"] = identity, ["sibling"] = "preserve" } }] };
            var flow = new PipelineDefinition
            {
                Id = "browser-shared-import", Enabled = false,
                Fetches = [new() { Id = "source", Fetch = new() { Module = "file-system-fetch" } }],
                Parses = [new() { Id = "parsed", FetchNodeIds = ["source"], Parse = new() { Module = "json-parse" } }],
                Augments = owner == "native" ? [new() { Module = "native-control-flow-augment", Settings = new() { ["flowJson"] = JsonSerializer.Serialize(nativeFlow, JsonSerializerOptions.Web), ["owner-setting"] = "preserve" } }] : [],
                Deliveries = [new() { Render = new() { Module = owner == "native" ? "json-render" : module, Settings = owner == "native" ? [] : settings }, Delivers = [new() { Deliver = new() { Module = "logging-deliver" } }] }]
            };
            await app.Services.GetRequiredService<IFlowDefinitionService>().CreateAsync(flow, token);
            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using (var context = await browser.NewContextAsync(new() { BaseURL = address }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/designer/browser-shared-import");
                await page.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
                if (owner == "dispatch") await page.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Structured XML mapping workspace", Exact = true });
                await editor.GetByText("Import a BizTalk grid map for review", new() { Exact = true }).ClickAsync();
                var importMap = nested ? nestedMap : map;
                if (singletonTarget)
                {
                    var document = XDocument.Parse(importMap);
                    document.Descendants("Link").Single().SetAttributeValue("LinkTo", "/*[local-name()='<Schema>']/*[local-name()='Out']/*[local-name()='Header']/*[local-name()='Result']");
                    if (gate)
                    {
                        var links = document.Descendants("Links").Single();
                        var gateInput = rangedGate ? "/*[local-name()='<Schema>']/*[local-name()='In']/*[local-name()='Item']" + (countGate ? "" : "/*[local-name()='Flag']") : "/*[local-name()='<Schema>']/*[local-name()='In']/*[local-name()='Value']";
                        var chainedGate = script || countGate || cumulativeGate || indexGate;
                        links.Add(new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", gateInput), new XAttribute("LinkTo", chainedGate ? "20" : "10")),
                            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "/*[local-name()='<Schema>']/*[local-name()='Out']/*[local-name()='Header']")));
                        if (chainedGate) links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", "10")));
                        if (mixedScope) links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "/*[local-name()='<Schema>']/*[local-name()='In']/*[local-name()='Value']"), new XAttribute("LinkTo", "10")));
                        var gateFunctoids = new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", countGate ? "311" : "315"),
                            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", chainedGate ? "4" : "2"), new XAttribute("linkIndex", "0")),
                                new XElement("Parameter", new XAttribute("Type", mixedScope ? "link" : "constant"), new XAttribute("Value", mixedScope ? "5" : countGate ? "0" : cumulativeGate ? "noyes" : indexGate ? "no" : "yes"), new XAttribute("linkIndex", "1")))));
                        if (countGate || cumulativeGate || indexGate)
                        {
                            var parameters = new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "0")));
                            if (indexGate) parameters.Add(new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "1")));
                            gateFunctoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", countGate ? "322" : cumulativeGate ? "328" : "323"), parameters));
                        }
                        if (script) gateFunctoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "260"),
                            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "0")),
                                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", ""), new XAttribute("linkIndex", "1"))),
                            new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string JoinValues(string a, string b) { return a + b; }"))));
                        if (independentCount || scopedCount || scopedCumulative)
                        {
                            links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkTo", "32");
                            var selectorPath = "/*[local-name()='<Schema>']/*[local-name()='In']" + (scopedCount || scopedCumulative ? "/*[local-name()='Item']" : "") + (scopedCumulative ? "/*[local-name()='Flag']" : "/*[local-name()='Fee']");
                            links.Add(new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", selectorPath), new XAttribute("LinkTo", "30")),
                                new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "30"), new XAttribute("LinkTo", "31")),
                                new XElement("Link", new XAttribute("LinkID", "8"), new XAttribute("LinkFrom", "31"), new XAttribute("LinkTo", "32")),
                                new XElement("Link", new XAttribute("LinkID", "9"), new XAttribute("LinkFrom", "32"), new XAttribute("LinkTo", "/*[local-name()='<Schema>']/*[local-name()='Out']/*[local-name()='Header']")));
                            gateFunctoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "30"), new XAttribute("Functoid-FID", scopedCumulative ? "328" : "322"), new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "6"), new XAttribute("linkIndex", "0")))),
                                new XElement("Functoid", new XAttribute("FunctoidID", "31"), new XAttribute("Functoid-FID", scopedCumulative ? "315" : "311"), new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "7"), new XAttribute("linkIndex", "0")), new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", scopedCumulative ? "yes" : "0"), new XAttribute("linkIndex", "1")))),
                                new XElement("Functoid", new XAttribute("FunctoidID", "32"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "3"), new XAttribute("linkIndex", "0")), new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "8"), new XAttribute("linkIndex", "1")))));
                        }
                        links.AddAfterSelf(gateFunctoids);
                    }
                    importMap = document.ToString();
                }
                if (firstOccurrence)
                {
                    var document = XDocument.Parse(importMap);
                    document.Descendants("Link").Single().SetAttributeValue("LinkFrom", "/*[local-name()='<Schema>']/*[local-name()='In']/*[local-name()='Group']/*[local-name()='Item']/*[local-name()='Value']");
                    importMap = document.ToString();
                }
                if (inferred)
                {
                    var document = XDocument.Parse(importMap);
                    document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").Remove();
                    importMap = document.ToString();
                }
                if (pairedScalarCount)
                {
                    var document = XDocument.Parse(importMap);
                    var links = document.Descendants("Links").Single();
                    var input = links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3");
                    var targetPath = input.Attribute("LinkTo")!.Value;
                    input.SetAttributeValue("LinkFrom", "/*[local-name()='<Schema>']/*[local-name()='In']/*[local-name()='Group']/*[local-name()='Item']/*[local-name()='Tag']");
                    input.SetAttributeValue("LinkTo", "10");
                    links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", targetPath)));
                    links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", pairedScalarConcat ? "328" : "322"),
                        new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "3"), new XAttribute("linkIndex", "0"))))));
                    importMap = document.ToString();
                }
                if (formula)
                {
                    var document = XDocument.Parse(importMap);
                    var links = document.Descendants("Links").Single();
                    var inputId = nested ? "3" : "1";
                    var input = links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == inputId);
                    var targetPath = input.Attribute("LinkTo")!.Value;
                    input.SetAttributeValue("LinkTo", script && !nested ? "20" : "10");
                    links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", targetPath)));
                    if (script && !nested)
                        links.Add(new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", "10")));
                    var parameters = new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", script && !nested ? "6" : inputId), new XAttribute("linkIndex", "0")));
                    if (!script || !nested) parameters.Add(new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "!"), new XAttribute("linkIndex", "1")));
                    if (mixedScope)
                    {
                        links.Add(new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "/*[local-name()='<Schema>']/*[local-name()='In']/*[local-name()='Header']"), new XAttribute("LinkTo", "10")));
                        parameters.Add(new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "6"), new XAttribute("linkIndex", script ? "1" : "2")));
                    }
                    var functoid = new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", script ? "260" : "107"), parameters);
                    if (script) functoid.Add(new XElement("ScripterCode", new XElement("Script", new XAttribute("Language", "CSharp"), "public string JoinValues(string a, string b) { return a + b; }")));
                    var functoids = new XElement("Functoids", functoid);
                    if (script && !nested)
                        functoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "110"),
                            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", inputId), new XAttribute("linkIndex", "0")))));
                    links.AddAfterSelf(functoids);
                    importMap = document.ToString();
                }
                if (!inferred && !formula && !script && !firstOccurrence && !singletonTarget && !pairedScalarCount)
                {
                    var document = XDocument.Parse(importMap);
                    document.Descendants("Links").Single().Add(new XElement("Link", new XAttribute("LinkID", "99"),
                        new XAttribute("LinkFrom", "/*[local-name()='<Schema>']/*[local-name()='In']"),
                        new XAttribute("LinkTo", "/*[local-name()='<Schema>']/*[local-name()='Out']")));
                    importMap = document.ToString();
                }
                await editor.GetByLabel("BizTalk map XML for shared import").FillAsync(importMap);
                var importSource = rangedGate ? source.Replace("<xs:element name=\"Value\" type=\"xs:string\"/>", "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\" minOccurs=\"0\" maxOccurs=\"unbounded\"><xs:complexType><xs:sequence><xs:element name=\"Flag\" type=\"xs:string\"/></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal)
                    : singletonTarget ? source.Replace("name=\"Value\" type=\"xs:string\"", "name=\"Value\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal)
                    : mixedScope ? nestedSource.Replace("<xs:element name=\"Group\"", "<xs:element name=\"Header\" type=\"xs:string\"/><xs:element name=\"Group\"", StringComparison.Ordinal) : nested || firstOccurrence ? nestedSource : source;
                var feeSchema = scalarCount
                    ? "<xs:element name=\"Fee\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\"/>"
                    : "<xs:element name=\"Fee\" minOccurs=\"0\" maxOccurs=\"unbounded\"><xs:complexType><xs:sequence/></xs:complexType></xs:element>";
                if (independentCount) importSource = importSource.Replace("</xs:sequence></xs:complexType></xs:element></xs:schema>", $"{feeSchema}</xs:sequence></xs:complexType></xs:element></xs:schema>", StringComparison.Ordinal);
                if (scopedCount) importSource = importSource.Replace("<xs:element name=\"Flag\" type=\"xs:string\"/>", $"<xs:element name=\"Flag\" type=\"xs:string\"/>{feeSchema}", StringComparison.Ordinal);
                if (pairedScalarCount) importSource = importSource.Replace("<xs:element name=\"Value\" type=\"xs:string\"/>", "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Tag\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\"/>", StringComparison.Ordinal);
                var importTarget = singletonTarget ? target.Replace("<xs:element name=\"Result\" type=\"xs:string\"/>", "<xs:element name=\"Header\" minOccurs=\"0\"><xs:complexType><xs:sequence><xs:element name=\"Result\" type=\"xs:string\"/></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal) : nested ? nestedTarget : target;
                await editor.GetByLabel("Shared import source XSD").FillAsync(importSource);
                await editor.GetByLabel("Shared import target XSD").FillAsync(importTarget);
                await editor.GetByRole(AriaRole.Button, new() { Name = "Create shared map proposal", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Proposed shared mapping JSON")).ToBeVisibleAsync();
                if (singletonTarget && !gate) await Expect(editor.GetByText("optional target record(s) with no record link are always created", new() { Exact = false })).ToBeVisibleAsync();
                if (gate) await Expect(editor.GetByText("target record(s) are written only when a logical functoid", new() { Exact = false })).ToBeVisibleAsync();
                if (rangedGate && !countGate && !cumulativeGate && !indexGate) await Expect(editor.GetByText("switched on by a functoid fed from a repeating source list", new() { Exact = false })).ToBeVisibleAsync();
                if (nested) await Expect(editor.GetByText("required target element(s) have no link", new() { Exact = false })).ToBeVisibleAsync();
                if (firstOccurrence) await Expect(editor.GetByText("only the first occurrence is mapped", new() { Exact = false })).ToBeVisibleAsync();
                if (inferred) await Expect(editor.GetByText("record link(s) were inferred", new() { Exact = false })).ToBeVisibleAsync();
                if (formula && (!script || !nested)) await Expect(editor.GetByText("Functoid formulas were converted", new() { Exact = false })).ToBeVisibleAsync();
                if (script) await Expect(editor.GetByText("Unimplemented scripting functions: JoinValues", new() { Exact = false })).ToBeVisibleAsync();
                async Task ApplyAsync()
                {
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Review replacing this map and shape", Exact = true }).ClickAsync();
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map replacement", Exact = true }).ClickAsync();
                }
                await ApplyAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Undo shared map import", Exact = true }).ClickAsync();
                await Expect(editor.GetByRole(AriaRole.Button, new() { Name = "Undo shared map import", Exact = true })).ToHaveCountAsync(0);
                await editor.GetByText("4. Test the complete XML map", new() { Exact = true }).ClickAsync();
                await editor.GetByLabel("Structured XML map sample input").FillAsync(sample);
                await editor.GetByLabel("Structured XML map expected output").FillAsync("<Before/>");
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Expected XML matches the output.", new() { Exact = true })).ToBeVisibleAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Create shared map proposal", Exact = true }).ClickAsync();
                await Expect(editor.GetByLabel("Proposed shared mapping JSON")).ToBeVisibleAsync();
                await ApplyAsync();
                await editor.GetByLabel("Structured XML map sample input").FillAsync(sample);
                await editor.GetByLabel("Structured XML map expected output").FillAsync(expectedOutput);
                if (formula || gate || pairedScalarCount) await editor.GetByLabel("I trust and allow configured transform plugins to execute for this preview").CheckAsync();
                if (script)
                {
                    await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                    await Expect(editor.Locator("p.status-banner.error").Filter(new() { HasText = "Unable to preview structured XML map" })).ToBeVisibleAsync();
                    await editor.GetByRole(AriaRole.Group, new() { Name = "Map representation" }).GetByRole(AriaRole.Button, new() { Name = "Design", Exact = true }).ClickAsync();
                    await editor.GetByText("Tree and connection settings", new() { Exact = true }).ClickAsync();
                    await editor.GetByText("Custom formula functions (1)", new() { Exact = true }).ClickAsync();
                    var body = editor.GetByLabel("Formula body for JoinValues");
                    await body.FillAsync("StringConcat($a, $b)");
                    await body.PressAsync("Tab");
                    await Expect(editor.Locator("p.status-banner.error").Filter(new() { HasText = "Unable to preview structured XML map" })).ToHaveCountAsync(0);
                }
                await editor.GetByRole(AriaRole.Button, new() { Name = "Preview complete XML map", Exact = true }).ClickAsync();
                await Expect(editor.GetByText("Expected XML matches the output.", new() { Exact = true })).ToBeVisibleAsync();
                var persisted = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
                var beforeSave = persisted.Deliveries[0].Render.Settings;
                if (owner == "native")
                {
                    var original = JsonSerializer.Deserialize<NativeFlowEditorModel>(persisted.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                    Assert.Equal(originalMap, original.Nodes.Single(node => node.Id == "selected-map").Settings["mappingJson"]);
                }
                else if (owner == "standalone") Assert.Equal(originalMap, beforeSave["mappingJson"]);
                else
                {
                    using var entries = JsonDocument.Parse(beforeSave[owner == "pipeline" ? "stagesJson" : "casesJson"]);
                    Assert.Equal(originalMap, entries.RootElement[0].GetProperty("settings").GetProperty("mappingJson").GetString());
                }
                await page.GetByRole(AriaRole.Button, new() { Name = "Save flow", Exact = true }).ClickAsync();
                await Expect(page.GetByText("Saved flow 'browser-shared-import'", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var savedFlow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var saved = savedFlow.Deliveries[0].Render.Settings;
            if (owner == "native")
            {
                Assert.Equal("preserve", savedFlow.Augments[0].Settings["owner-setting"]);
                var native = JsonSerializer.Deserialize<NativeFlowEditorModel>(savedFlow.Augments[0].Settings["flowJson"], JsonSerializerOptions.Web)!;
                Assert.Equal("preserve", native.Nodes.Single(node => node.Id == "sibling").Settings["sibling"]);
                saved = native.Nodes.Single(node => node.Id == "selected-map").Settings;
            }
            if (owner is "pipeline" or "dispatch")
            {
                Assert.Equal("preserve", saved["outer"]);
                using var entries = JsonDocument.Parse(saved[owner == "pipeline" ? "stagesJson" : "casesJson"]);
                Assert.Equal("preserve", entries.RootElement[1].GetProperty("settings").GetProperty("sibling").GetString());
                Assert.Equal("preserve", entries.RootElement[0].GetProperty("settings").GetProperty("marker").GetString());
                Assert.False(entries.RootElement[0].GetProperty("settings").TryGetProperty("sourceSchemasJson", out _));
            }
            else
            {
                Assert.Equal("preserve", saved["marker"]);
                Assert.False(saved.ContainsKey("sourceSchemasJson"));
            }
            if (firstOccurrence)
                Assert.True(Assert.Single(ParsedDataMapping.ReadMap(saved["mappingJson"]).Fields).FirstElementStringValue);
            var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString(sample), "application/xml", new Dictionary<string, string> { ["route"] = "A", ["marker"] = "retained" })]);
            var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "run", DateTimeOffset.UnixEpoch), batch, saved, token);
            var payload = Assert.Single(result.Payloads);
            Assert.Equal("retained", payload.Metadata["marker"]);
            Assert.True(XNode.DeepEquals(XDocument.Parse(expectedOutput).Root, XDocument.Parse(payload.GetText()).Root));
            if (gate)
            {
                var falseBatch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<In><Value>no</Value></In>"), "application/xml", new Dictionary<string, string>())]);
                var falseResult = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "run", DateTimeOffset.UnixEpoch), falseBatch, saved, token);
                Assert.True(XNode.DeepEquals(XDocument.Parse("<Out/>").Root, XDocument.Parse(Assert.Single(falseResult.Payloads).GetText()).Root));
                if (rangedGate && !countGate && !cumulativeGate && !indexGate)
                {
                    var duplicates = new IntegrationBatch([new("input.xml", BinaryData.FromString($"<In><Value>yes</Value><Item><Flag>yes</Flag>{(scopedCount ? "<Fee/>" : "")}</Item><Item><Flag>yes</Flag>{(scopedCount ? "<Fee/>" : "")}</Item>{(independentCount ? "<Fee/>" : "")}</In>"), "application/xml", new Dictionary<string, string>())]);
                    var error = await Assert.ThrowsAnyAsync<Exception>(() => app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module, new("flow", "run", DateTimeOffset.UnixEpoch), duplicates, saved, token));
                    Assert.Contains("more than one", error.ToString(), StringComparison.Ordinal);
                }
            }
            if (owner == "native")
            {
                var store = app.Services.GetRequiredService<IFlowOrchestrationStateStore>();
                var nativeInput = new IntegrationPayload("input.xml", BinaryData.FromString("<In><Value>hello</Value></In>"), "application/xml",
                    new Dictionary<string, string> { ["group"] = "import-group", ["messageId"] = "import-message", ["channel"] = "input", ["marker"] = "retained" });
                var nativeContext = new FlowExecutionContext(flow.Id, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
                var executor = new NativeControlFlowAugmentModule(new RejectingAugmentInvoker(), app.Services.GetRequiredService<IRenderModuleInvoker>(), store, app.Services.GetRequiredService<TimeProvider>());
                await executor.AugmentAsync(nativeContext, new IntegrationBatch([nativeInput]), savedFlow.Augments.Single(), token);
                Assert.Equal(FlowExecutionDisposition.Continue, nativeContext.Disposition);
                var correlation = NativeDurableExecutor.CorrelationKey("import-group");
                var checkpoint = await store.GetAsync(flow.Id, correlation, token);
                Assert.Equal("Completed", checkpoint?.Native?.State.Status);
                var mapped = Assert.Single(checkpoint!.Native!.State.Messages["result"]).Restore();
                Assert.Equal("hello", XDocument.Parse(mapped.GetText()).Root!.Element("Result")!.Value);
                Assert.Equal("retained", mapped.Metadata["marker"]);
                Assert.Equal("structured-xml-map-render", mapped.Metadata["mappedBy"]);
                await store.DeleteAsync(flow.Id, correlation, token);
            }
            address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = address });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/designer/browser-shared-import");
            await reopenedPage.GetByRole(AriaRole.Tab, new() { Name = "Mapping", Exact = true }).ClickAsync();
            if (owner == "dispatch") await reopenedPage.GetByRole(AriaRole.Button, new() { Name = "Edit map for choice A", Exact = true }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Structured XML mapping workspace", Exact = true });
            var reopenedMap = reopenedEditor.GetByRole(AriaRole.Region, new() { Name = "Parsed-data mapping editor", Exact = true });
            await Expect(reopenedMap.GetByRole(AriaRole.Button, new() { Name = nested ? "Select connection to /Block" : gate ? "Select connection to /Header" : singletonTarget ? "Select connection to /Header/Result" : "Select connection to /Result", Exact = true })).ToBeVisibleAsync();
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var path in new[] { database, database + "-wal", database + "-shm", database + ".owner.lock" })
                if (File.Exists(path)) File.Delete(path);
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private sealed class RejectingAugmentInvoker : IAugmentModuleInvoker
    {
        public Task<IntegrationBatch> AugmentAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new NotSupportedException($"Native import fixture unexpectedly invoked augment '{moduleId}'.");
    }
}
