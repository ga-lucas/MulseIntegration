using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.CompatibilityPack.Mapping;
using Mulse.Modules;
using Mulse.Modules.BuiltIn.Render;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class BizTalkDirectScalarConversionTests
{
    private const string SourceSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Id" type="xs:string"/><xs:element name="Value" type="xs:string"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private const string RepeatedSourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified"><xs:element name="Order"><xs:complexType><xs:sequence><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Amount" type="xs:string" minOccurs="0"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
    private const string NestedRepeatedSourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified"><xs:element name="Order"><xs:complexType><xs:sequence><xs:element name="Group" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Amount" type="xs:string" minOccurs="0"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
    private const string TargetSchema = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="First" type="xs:string"/><xs:element name="Second" type="xs:string"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;
    private static XElement Link(string from, string to, string id) => new("Link", new XAttribute("LinkID", id),
        new XAttribute("LinkFrom", NativeMapImportTests.Path(from)), new XAttribute("LinkTo", NativeMapImportTests.Path(to)));
    private static XDocument Map() => new(new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "Order")),
        new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")), new XElement("Pages", new XElement("Page", new XAttribute("Name", "page"),
            new XElement("Links", Link("Order/Value", "Result/Second", "2"), Link("Order/Id", "Result/First", "1"))))));

    private static bool IsDirect(string map, string[] sources, string[] targets)
    {
        var type = typeof(BizTalkSharedMapConverter).Assembly.GetType("Service.Mapping.BizTalkDirectScalarMapConverter", throwOnError: true)!;
        var method = type.GetMethod("TryConvert", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [map, sources, targets, TestContext.Current.CancellationToken, null];
        var accepted = (bool)method.Invoke(null, args)!;
        Assert.Equal(accepted, args[4] is BizTalkSharedMapConversion);
        return accepted;
    }

    private static async Task<XElement> RunShared(SharedXmlMappingConversion conversion, string xml, CancellationToken token)
    {
        var source = StructuredXml.Parse(xml, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(conversion.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        return XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(conversion.ShapeJson).Build(rows[0], token), token)).Root!;
    }

    private static XDocument FormulaMap()
    {
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements().Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Second"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "107"),
                new XElement("Input-Parameters", Parameter("link", "3", 2), Parameter("constant", "-", 1), Parameter("link", "2", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "110"),
                new XElement("Input-Parameters", Parameter("link", "1", 0)))));
        return document;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RootToRootLinkWithScalarOrFormulaMapsMatchesLegacy(bool formula)
    {
        var token = TestContext.Current.CancellationToken;
        var document = formula ? FormulaMap() : Map();
        document.Descendants("Links").Single().Add(Link("Order", "Result", "99"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var prior = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(prior, direct.Shared with { Warnings = prior.Warnings });
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>a</Id><Value>b</Value></Order>", "<Order xmlns='urn:source'/>" })
        {
            var actual = await RunShared(direct.Shared, input, token);
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            Assert.True(MappingOutputComparison.Compare(actual.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        var link = document.Descendants("Link").Single(element => (string?)element.Attribute("LinkID") == "99");
        link.SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result/First"));
        Assert.False(IsDirect(document.ToString(), [SourceSchema], [TargetSchema]));
        link.SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Id"));
        link.SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result"));
        Assert.False(IsDirect(document.ToString(), [SourceSchema], [TargetSchema]));
    }

    [Fact]
    public void RootLinkWithoutOtherAssignmentsPreservesLegacyRejection()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order", "Result", "1"));
        var map = document.ToString();
        var native = Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false));
        Assert.False(IsDirect(map, [SourceSchema], [TargetSchema]));
        var shared = Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token));
        Assert.Equal(native.Message, shared.Message);
    }

    [Fact]
    public async Task RootLinkAndRequiredFixedOutputMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("name=\"First\" type=\"xs:string\"", "name=\"First\" type=\"xs:string\" fixed=\"literal\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order", "Result", "1"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, direct.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, direct.Warnings);
        const string input = "<Order xmlns='urn:source'/>";
        var actual = await RunShared(direct.Shared, input, token);
        var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
        Assert.True(MappingOutputComparison.Compare(actual.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        Assert.Equal("literal", actual.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredWrapperToRootLinkMatchesLegacy(bool nested)
    {
        var token = TestContext.Current.CancellationToken;
        var part = nested ? "<xs:element name='Outer'><xs:complexType><xs:sequence>" : "";
        var end = nested ? "</xs:sequence></xs:complexType></xs:element>" : "";
        var source = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>{part}
                <xs:element name="Part"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/></xs:sequence></xs:complexType></xs:element>
              {end}</xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var prefix = nested ? "Order/Outer/Part" : "Order/Part";
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link(prefix, "Result", "1"), Link(prefix + "/Id", "Result/First", "2"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var partXml = nested ? "<Outer><Part><Id>A</Id></Part></Outer>" : "<Part><Id>A</Id></Part>";
        foreach (var input in new[] { $"<Order xmlns='urn:source'>{partXml}</Order>", "<Order xmlns='urn:source'/>" })
        {
            var mapped = await RunShared(actual.Shared, input, token);
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            Assert.True(MappingOutputComparison.Compare(mapped.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        foreach (var occurrence in new[] { "minOccurs='0'", "maxOccurs='unbounded'" })
        {
            var unsupported = source.Replace("name=\"Part\"", $"name=\"Part\" {occurrence}", StringComparison.Ordinal);
            Assert.False(IsDirect(map, [unsupported], [TargetSchema]));
            Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(map, [unsupported], [TargetSchema], token, embedSchemas: false));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task NestedSingletonTargetLinksPreserveLegacyOutputAndWarnings(bool optionalRecord, bool attribute)
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var target = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified" attributeFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Header"{(optionalRecord ? " minOccurs=\"0\"" : "")}><xs:complexType><xs:sequence>
                  <xs:element name="First" type="xs:string"/><xs:element name="Unused" type="xs:string"/>
                </xs:sequence><xs:attribute name="code" type="xs:string" use="required"/></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Id", attribute ? "Result/Header/@code" : "Result/Header/First", "1"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>abc</Id></Order>", "<Order xmlns='urn:source'><Id/></Order>", "<Order xmlns='urn:source'/>" })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            static void AssertEquivalent(XElement expected, XElement actual)
            {
                Assert.Equal(expected.Name, actual.Name);
                Assert.Equal(expected.Attributes().Where(item => !item.IsNamespaceDeclaration).Select(item => (item.Name, item.Value)),
                    actual.Attributes().Where(item => !item.IsNamespaceDeclaration).Select(item => (item.Name, item.Value)));
                Assert.Equal(expected.Nodes().OfType<XText>().Select(item => item.Value), actual.Nodes().OfType<XText>().Select(item => item.Value));
                var expectedChildren = expected.Elements().ToArray();
                var actualChildren = actual.Elements().ToArray();
                Assert.Equal(expectedChildren.Length, actualChildren.Length);
                for (var index = 0; index < expectedChildren.Length; index++) AssertEquivalent(expectedChildren[index], actualChildren[index]);
            }
            AssertEquivalent(expected, output);
        }
    }

    [Fact]
    public async Task NestedSingletonTargetsCombineFormulaConstantAndSeparateBranches()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Header" minOccurs="0"><xs:complexType><xs:sequence>
                  <xs:element name="Inner" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element>
                  <xs:element name="Fixed" type="xs:string"/>
                </xs:sequence></xs:complexType></xs:element>
                <xs:element name="Other" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header/Inner/Value"))),
            Link("Order/Value", "Result/Other/Value", "3"));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "110"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path("Result/Header/Fixed")), new XAttribute("value", "fixed")))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>abc</Id><Value>x</Value></Order>", "<Order xmlns='urn:source'/>" })
        {
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSingletonTargetEmitsFixedValuesOnlyInsideProducedRecords(bool attribute)
    {
        var token = TestContext.Current.CancellationToken;
        var fixedField = attribute ? "<xs:attribute name='code' type='xs:string' use='required' fixed='F'/>" : "";
        var fixedElement = attribute ? "" : "<xs:element name='Fixed' type='xs:string' fixed='F'/>";
        var target = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified" attributeFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Header" minOccurs="0"><xs:complexType><xs:sequence>
                  <xs:element name="Value" type="xs:string"/>{fixedElement}
                </xs:sequence>{fixedField}</xs:complexType></xs:element>
                <xs:element name="Unused" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Fixed" type="xs:string" fixed="skip"/></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Id", "Result/Header/Value", "1"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>value</Id></Order>", "<Order xmlns='urn:source'/>" })
        {
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches);
        }
        var conflict = XDocument.Parse(map);
        conflict.Descendants("Links").Single().Add(Link("Order/Value", attribute ? "Result/Header/@code" : "Result/Header/Fixed", "2"));
        Assert.False(IsDirect(conflict.ToString(), [SourceSchema], [target]));
        var optionalFixed = attribute ? target.Replace("use='required'", "use='optional'", StringComparison.Ordinal)
            : target.Replace("name='Fixed' type='xs:string' fixed='F'", "name='Fixed' type='xs:string' minOccurs='0' fixed='F'", StringComparison.Ordinal);
        Assert.False(IsDirect(map, [SourceSchema], [optionalFixed]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedSingletonTargetSupportsFirstOccurrenceAndConditionalValue(bool conditional)
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        var source = conditional ? SourceSchema : RepeatedSourceSchema;
        if (conditional)
        {
            links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "10")),
                new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header/Value"))));
            links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "374"),
                new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0")),
                    new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "yes"), new XAttribute("linkIndex", "1"))))));
        }
        else links.Add(Link("Order/Item/Amount", "Result/Header/Value", "1"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        var samples = conditional ? new[] { "<Order xmlns='urn:source'><Id>true</Id></Order>", "<Order xmlns='urn:source'><Id>false</Id></Order>" }
            : new[] { "<Order xmlns='urn:source'><Item><Amount>a<![CDATA[b]]></Amount></Item><Item><Amount>later</Amount></Item></Order>", "<Order xmlns='urn:source'/>" };
        foreach (var input in samples)
        {
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task LogicalGateForSingletonTargetMatchesLegacy(bool required, bool nested, bool attribute)
    {
        var token = TestContext.Current.CancellationToken;
        var field = attribute ? "<xs:attribute name=\"Value\" type=\"xs:string\"/>" : "<xs:sequence><xs:element name=\"Value\" type=\"xs:string\"/></xs:sequence>";
        var target = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified" attributeFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Header"{(required ? "" : " minOccurs=\"0\"")}><xs:complexType><xs:sequence>
                  <xs:element name="Box" minOccurs="0"><xs:complexType>{field}</xs:complexType></xs:element>
                  <xs:element name="Fixed" type="xs:string" fixed="fixed"/>
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", attribute ? "Result/Header/Box/@Value" : "Result/Header/Box/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path(nested ? "Result/Header/Box" : "Result/Header"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "yes"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>yes</Id><Value>v</Value></Order>", "<Order xmlns='urn:source'><Id>no</Id></Order>", "<Order xmlns='urn:source'/>" })
        {
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
    }

    [Fact]
    public async Task NestedSingletonGatesMatchLegacyForEveryConditionCombination()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Outer" minOccurs="0"><xs:complexType><xs:sequence>
                  <xs:element name="Inner" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element>
                  <xs:element name="Fixed" type="xs:string" fixed="fixed"/>
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Outer/Inner/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Outer"))),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Outer/Inner"))));
        XElement Equal(string id, string input) => new("Functoid", new XAttribute("FunctoidID", id), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", input), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "yes"), new XAttribute("linkIndex", "1"))));
        links.AddAfterSelf(new XElement("Functoids", Equal("10", "2"), Equal("11", "4")));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var id in new[] { "yes", "no" })
        foreach (var value in new[] { "yes", "no" })
        {
            var input = $"<Order xmlns='urn:source'><Id>{id}</Id><Value>{value}</Value></Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove();
        Assert.False(IsDirect(document.ToString(), [SourceSchema], [target]));
    }

    [Fact]
    public async Task IndependentSingletonGatesPreserveSchemaOrderAndWarnings()
    {
        var token = TestContext.Current.CancellationToken;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="A" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element>
                <xs:element name="B" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/A/Value", "1"), Link("Order/Id", "Result/B/Value", "2"),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/B"))),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/A"))));
        XElement Equal(string id, string input) => new("Functoid", new XAttribute("FunctoidID", id), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", input), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "yes"), new XAttribute("linkIndex", "1"))));
        links.AddAfterSelf(new XElement("Functoids", Equal("10", "5"), Equal("11", "3")));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>yes</Id><Value>yes</Value></Order>", "<Order xmlns='urn:source'><Id>yes</Id><Value>no</Value></Order>", "<Order xmlns='urn:source'/>" })
        {
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
    }

    [Theory]
    [InlineData("element")]
    [InlineData("attribute")]
    [InlineData("nested")]
    [InlineData("singleton")]
    public async Task RepeatingSourceGateMatchesLegacyAndRejectsMultipleMatches(string kind)
    {
        var token = TestContext.Current.CancellationToken;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        if (kind == "attribute")
            source = source.Replace("elementFormDefault=\"qualified\"", "elementFormDefault=\"qualified\" attributeFormDefault=\"qualified\"", StringComparison.Ordinal)
                .Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType>", "</xs:sequence><xs:attribute name=\"code\" type=\"xs:string\"/></xs:complexType></xs:element></xs:sequence></xs:complexType>", StringComparison.Ordinal);
        if (kind == "nested")
            source = source.Replace("<xs:element name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/>", "<xs:element name=\"Details\" minOccurs=\"0\"><xs:complexType><xs:sequence><xs:element name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal);
        if (kind == "singleton")
        {
            var schema = XDocument.Parse(source);
            XNamespace xs = "http://www.w3.org/2001/XMLSchema";
            var item = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Item");
            item.ReplaceWith(new XElement(xs + "element", new XAttribute("name", "Group"), new XAttribute("minOccurs", "0"),
                new XElement(xs + "complexType", new XElement(xs + "sequence", new XElement(item)))));
            source = schema.ToString();
        }
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/><xs:element name="Other" type="xs:string" minOccurs="0"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        var sourcePath = kind == "attribute" ? "Order/Item/@code" : kind == "nested" ? "Order/Item/Details/Amount" : kind == "singleton" ? "Order/Group/Item/Amount" : "Order/Item/Amount";
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path(sourcePath)), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "315"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "0")),
                new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "yes"), new XAttribute("linkIndex", "1"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        string Item(string value) => kind switch { "attribute" => $"<Item xmlns:s='urn:source' s:code='{value}'/>", "nested" => $"<Item><Details><Amount>{value}</Amount></Details></Item>", _ => $"<Item><Amount>{value}</Amount></Item>" };
        string Wrap(string items) => kind == "singleton" && items.Length > 0 ? $"<Group>{items}</Group>" : items;
        foreach (var items in new[] { "", Item("no"), Item("no") + Item("yes"), "<Item/>" })
        {
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{Wrap(items)}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
        var duplicates = $"<Order xmlns='urn:source'><Value>v</Value>{Wrap(Item("yes") + Item("yes"))}</Order>";
        Assert.Contains("more than one", Assert.ThrowsAny<Exception>(() => new XmlMappingEngine(native.MappingJson).Transform(duplicates, cancellationToken: token)).ToString(), StringComparison.Ordinal);
        Assert.Contains("more than one", (await Assert.ThrowsAnyAsync<Exception>(() => RunShared(actual.Shared, duplicates, token))).ToString(), StringComparison.Ordinal);
        var mixed = XDocument.Parse(map);
        var mixedLinks = mixed.Descendants("Links").Single();
        mixedLinks.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header/Other"))));
        mixed.Descendants("Functoids").Single().Add(new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "110"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")))));
        var mixedMap = mixed.ToString();
        Assert.True(IsDirect(mixedMap, [source], [target]));
        var mixedNative = BizTalkNativeMapConverter.Convert(mixedMap, [source], [target], token, embedSchemas: false);
        var mixedActual = BizTalkSharedMapConverter.Convert(mixedMap, [source], [target], token);
        Assert.Equal(mixedNative.Warnings, mixedActual.Warnings);
        var mixedInput = $"<Order xmlns='urn:source'><Value>v</Value>{Wrap(Item("yes"))}</Order>";
        var mixedExpected = new XmlMappingEngine(mixedNative.MappingJson).Transform(mixedInput, cancellationToken: token);
        var mixedOutput = (await RunShared(mixedActual.Shared, mixedInput, token)).ToString(SaveOptions.DisableFormatting);
        Assert.True(MappingOutputComparison.Compare(mixedOutput, "XML", mixedExpected, "XML", token).Matches);
        if (kind == "singleton")
        {
            var repeatedAncestor = XDocument.Parse(source);
            XNamespace xs = "http://www.w3.org/2001/XMLSchema";
            repeatedAncestor.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Group").SetAttributeValue("maxOccurs", "unbounded");
            Assert.False(IsDirect(map, [repeatedAncestor.ToString()], [target]));
        }
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result/Header/Other"));
        Assert.False(IsDirect(document.ToString(), [source], [target]));
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3").SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result/Header"));
        links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "10")));
        var parameter = document.Descendants("Parameter").Single(element => (string?)element.Attribute("linkIndex") == "1");
        parameter.SetAttributeValue("Type", "link");
        parameter.SetAttributeValue("Value", "4");
        var rootComparison = document.ToString();
        Assert.True(IsDirect(rootComparison, [source], [target]));
        var comparisonNative = BizTalkNativeMapConverter.Convert(rootComparison, [source], [target], token, embedSchemas: false);
        var comparisonActual = BizTalkSharedMapConverter.Convert(rootComparison, [source], [target], token);
        Assert.Equal(comparisonNative.Warnings, comparisonActual.Warnings);
        foreach (var items in new[] { "", Item("v"), Item("no"), Item("no") + Item("v"), "<Item/>" })
        {
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{Wrap(items)}</Order>";
            var expected = new XmlMappingEngine(comparisonNative.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(comparisonActual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
        var multiple = $"<Order xmlns='urn:source'><Value>v</Value>{Wrap(Item("v") + Item("v"))}</Order>";
        Assert.Contains("more than one", (await Assert.ThrowsAnyAsync<Exception>(() => RunShared(comparisonActual.Shared, multiple, token))).ToString(), StringComparison.Ordinal);
        var unrelated = XDocument.Parse(source);
        XNamespace schemaNs = "http://www.w3.org/2001/XMLSchema";
        var itemSchema = unrelated.Descendants(schemaNs + "element").Single(element => (string?)element.Attribute("name") == "Item");
        var other = new XElement(itemSchema);
        other.SetAttributeValue("name", "OtherItem");
        itemSchema.AddAfterSelf(other);
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkFrom", NativeMapImportTests.Path(sourcePath.Replace("/Item/", "/OtherItem/", StringComparison.Ordinal)));
        Assert.False(IsDirect(document.ToString(), [unrelated.ToString()], [target]));
    }

    [Fact]
    public async Task RepeatingGateCanCheckExistenceOfRootField()
    {
        var token = TestContext.Current.CancellationToken;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Value\" type=\"xs:string\" minOccurs=\"0\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string" minOccurs="0"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "12"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", "yes", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "701"), new XElement("Input-Parameters", Parameter("link", "3", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "12"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("link", "5", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var input in new[] { "<Order xmlns='urn:source'><Item><Amount>yes</Amount></Item></Order>", "<Order xmlns='urn:source'><Value/><Item><Amount>yes</Amount></Item></Order>", "<Order xmlns='urn:source'><Value>v</Value><Item><Amount>no</Amount></Item></Order>" })
        {
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task RangedGateCountsElementsWithinEachCandidateRecord(bool singletonParent, bool scalarTag, bool concatenate)
    {
        var token = TestContext.Current.CancellationToken;
        var tagSchema = scalarTag
            ? "<xs:element name=\"Tag\" type=\"xs:string\" minOccurs=\"0\" maxOccurs=\"unbounded\"/>"
            : "<xs:element name=\"Tag\" minOccurs=\"0\" maxOccurs=\"unbounded\"><xs:complexType><xs:sequence><xs:element name=\"Name\" type=\"xs:string\"/></xs:sequence></xs:complexType></xs:element>";
        var childSchema = singletonParent ? $"<xs:element name=\"Container\" minOccurs=\"0\"><xs:complexType><xs:sequence>{tagSchema}</xs:sequence></xs:complexType></xs:element>" : tagSchema;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal)
            .Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence>", $"{childSchema}</xs:sequence></xs:complexType></xs:element></xs:sequence>", StringComparison.Ordinal);
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path(singletonParent ? "Order/Item/Container/Tag" : "Order/Item/Tag")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "12"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "13"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", "yes", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", concatenate ? "328" : "322"), new XElement("Input-Parameters", Parameter("link", "3", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "12"), new XAttribute("Functoid-FID", concatenate ? "315" : "311"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", concatenate ? "ab" : "1", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "13"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("link", "6", 1)))));
        var map = document.ToString();
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        Assert.True(IsDirect(map, [source], [target]));
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        string Item(string? amount, params string[] tags)
        {
            var children = string.Concat(tags.Select(tag => scalarTag ? $"<Tag>{tag}</Tag>" : $"<Tag><Name>{tag}</Name></Tag>"));
            if (singletonParent && tags.Length > 0) children = $"<Container>{children}</Container>";
            return $"<Item>{(amount is null ? "" : $"<Amount>{amount}</Amount>")}{children}</Item>";
        }
        foreach (var (items, emits) in new[]
        {
            (Item("yes", "a", "b"), true),
            (Item("yes", "a") + Item("no", "a", "b"), false),
            (Item("no", "a", "b") + Item("yes", "a", "b"), true),
            (Item("yes"), false),
            (Item(null, "a", "b"), false),
            ("", false)
        })
        {
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{items}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(emits, output.Element(XName.Get("Header", "urn:target")) is not null);
            Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        var duplicates = $"<Order xmlns='urn:source'><Value>v</Value>{Item("yes", "a", "b")}{Item("yes", "a", "b")}</Order>";
        Assert.Contains("more than one", Assert.ThrowsAny<Exception>(() => new XmlMappingEngine(native.MappingJson).Transform(duplicates, cancellationToken: token)).ToString(), StringComparison.Ordinal);
        Assert.Contains("more than one", (await Assert.ThrowsAnyAsync<Exception>(() => RunShared(actual.Shared, duplicates, token))).ToString(), StringComparison.Ordinal);
        var selector = links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3");
        selector.SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Item"));
        Assert.False(IsDirect(document.ToString(), [source], [target]));
        if (!scalarTag)
        {
            selector.SetAttributeValue("LinkFrom", NativeMapImportTests.Path(singletonParent ? "Order/Item/Container/Tag/Name" : "Order/Item/Tag/Name"));
            Assert.False(IsDirect(document.ToString(), [source], [target]));
            document.Descendants("Functoid").Single(functoid => (string?)functoid.Attribute("FunctoidID") == "11").SetAttributeValue("Functoid-FID", "324");
            Assert.False(IsDirect(document.ToString(), [source], [target]));
        }
        else
        {
            selector.SetAttributeValue("LinkFrom", NativeMapImportTests.Path(singletonParent ? "Order/Item/Container/Tag" : "Order/Item/Tag"));
            document.Descendants("Functoid").Single(functoid => (string?)functoid.Attribute("FunctoidID") == "11").SetAttributeValue("Functoid-FID", "110");
            Assert.False(IsDirect(document.ToString(), [source], [target]));
        }
    }

    [Theory]
    [InlineData(324, false)]
    [InlineData(324, true)]
    [InlineData(325, false)]
    [InlineData(325, true)]
    [InlineData(326, false)]
    [InlineData(326, true)]
    [InlineData(327, false)]
    [InlineData(327, true)]
    [InlineData(328, false)]
    [InlineData(328, true)]
    public async Task RangedGateUsesCumulativeValueFromCurrentCandidate(int fid, bool singletonParent)
    {
        var token = TestContext.Current.CancellationToken;
        const string scoreSchema = "<xs:element name=\"Score\" type=\"xs:string\" minOccurs=\"0\"/>";
        var childSchema = singletonParent ? $"<xs:element name=\"Container\" minOccurs=\"0\"><xs:complexType><xs:sequence>{scoreSchema}</xs:sequence></xs:complexType></xs:element>" : scoreSchema;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal)
            .Replace("<xs:element name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/>", $"<xs:element name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/>{childSchema}", StringComparison.Ordinal);
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path(singletonParent ? "Order/Item/Container/Score" : "Order/Item/Score")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "12"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "13"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", "yes", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", fid), new XElement("Input-Parameters", Parameter("link", "3", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "12"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", "5", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "13"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("link", "6", 1)))));
        var map = document.ToString();
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        Assert.True(IsDirect(map, [source], [target]));
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        string Item(string? amount, string? score)
        {
            var child = score is null ? "" : $"<Score>{score}</Score>";
            if (singletonParent && score is not null) child = $"<Container>{child}</Container>";
            return $"<Item>{(amount is null ? "" : $"<Amount>{amount}</Amount>")}{child}</Item>";
        }
        foreach (var (items, emits) in new[]
        {
            (Item("yes", "5"), true),
            (Item("yes", "1") + Item("no", "5"), false),
            (Item("no", "1") + Item("yes", "5"), true),
            (Item("yes", null), false),
            (Item(null, "5"), false),
            ("", false)
        })
        {
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{items}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(emits, output.Element(XName.Get("Header", "urn:target")) is not null);
            Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        var duplicates = $"<Order xmlns='urn:source'><Value>v</Value>{Item("yes", "5")}{Item("yes", "5")}</Order>";
        Assert.Contains("more than one", Assert.ThrowsAny<Exception>(() => new XmlMappingEngine(native.MappingJson).Transform(duplicates, cancellationToken: token)).ToString(), StringComparison.Ordinal);
        Assert.Contains("more than one", (await Assert.ThrowsAnyAsync<Exception>(() => RunShared(actual.Shared, duplicates, token))).ToString(), StringComparison.Ordinal);
        var invalid = $"<Order xmlns='urn:source'><Value>v</Value>{Item("yes", "invalid")}</Order>";
        var expectedInvalid = new XmlMappingEngine(native.MappingJson).Transform(invalid, cancellationToken: token);
        var outputInvalid = await RunShared(actual.Shared, invalid, token);
        Assert.True(MappingOutputComparison.Compare(outputInvalid.ToString(SaveOptions.DisableFormatting), "XML", expectedInvalid, "XML", token).Matches);
    }

    [Theory]
    [InlineData(322, "2")]
    [InlineData(323, "2")]
    [InlineData(324, "5")]
    public async Task RangedGateCanUseIndependentRootSelector(int fid, string selectorValue)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = XDocument.Parse(RepeatedSourceSchema);
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var item = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Item");
        var fee = new XElement(item);
        fee.SetAttributeValue("name", "Fee");
        item.AddBeforeSelf(new XElement(xs + "element", new XAttribute("name", "Value"), new XAttribute("type", "xs:string")));
        item.AddAfterSelf(fee);
        var source = schema.ToString();
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path(fid == 322 ? "Order/Fee" : "Order/Fee/Amount")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "12"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "13"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        var selectorParameters = new XElement("Input-Parameters", Parameter("link", "3", 0));
        if (fid == 323) selectorParameters.Add(Parameter("constant", "1", 1));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", "yes", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", fid), selectorParameters),
            new XElement("Functoid", new XAttribute("FunctoidID", "12"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", selectorValue, 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "13"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("link", "6", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string fees = "<Fee><Amount>2</Amount></Fee><Fee><Amount>3</Amount></Fee>";
        foreach (var (items, suffix, emits) in new[]
        {
            ("<Item><Amount>yes</Amount></Item>", fees, true),
            ("<Item><Amount>no</Amount></Item>", fees, false),
            ("<Item><Amount>yes</Amount></Item>", "", false),
            ("", fees, false)
        })
        {
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{items}{suffix}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(emits, output.Element(XName.Get("Header", "urn:target")) is not null);
            Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        var duplicates = $"<Order xmlns='urn:source'><Value>v</Value><Item><Amount>yes</Amount></Item><Item><Amount>yes</Amount></Item>{fees}</Order>";
        Assert.Contains("more than one", Assert.ThrowsAny<Exception>(() => new XmlMappingEngine(native.MappingJson).Transform(duplicates, cancellationToken: token)).ToString(), StringComparison.Ordinal);
        Assert.Contains("more than one", (await Assert.ThrowsAnyAsync<Exception>(() => RunShared(actual.Shared, duplicates, token))).ToString(), StringComparison.Ordinal);
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "3")
            .SetAttributeValue("LinkFrom", NativeMapImportTests.Path(fid == 322 ? "Order/Item" : "Order/Item/Amount"));
        Assert.Equal(fid == 324, IsDirect(document.ToString(), [source], [target]));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task RecordCountCanDriveSingletonRecordGate(bool singletonAncestor, bool scalarItem, bool cumulative)
    {
        var token = TestContext.Current.CancellationToken;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        if (scalarItem)
        {
            var schema = XDocument.Parse(source);
            XNamespace xs = "http://www.w3.org/2001/XMLSchema";
            var item = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Item");
            item.RemoveNodes();
            item.SetAttributeValue("type", "xs:string");
            source = schema.ToString();
        }
        if (singletonAncestor)
        {
            var schema = XDocument.Parse(source);
            XNamespace xs = "http://www.w3.org/2001/XMLSchema";
            var item = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Item");
            item.ReplaceWith(new XElement(xs + "element", new XAttribute("name", "Group"), new XAttribute("minOccurs", "0"),
                new XElement(xs + "complexType", new XElement(xs + "sequence", new XElement(item)))));
            source = schema.ToString();
        }
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path(singletonAncestor ? "Order/Group/Item" : "Order/Item")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", cumulative ? "324" : "322"), new XElement("Input-Parameters", Parameter("link", "2", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "311"), new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", "0", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var items in scalarItem ? new[] { "", "<Item>2</Item>", "<Item>2</Item><Item>3</Item>" } : new[] { "", "<Item/>", "<Item/><Item/>" })
        {
            var group = singletonAncestor && items.Length > 0 ? $"<Group>{items}</Group>" : items;
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{group}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var result = await RunShared(actual.Shared, input, token);
            Assert.Equal(items.Length > 0, result.Element(XName.Get("Header", "urn:target")) is not null);
            var output = result.ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }

        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "13");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "12"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "13"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        document.Descendants("Functoids").Single().Add(
            new XElement("Functoid", new XAttribute("FunctoidID", "12"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", "yes", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "13"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("link", "6", 1))));
        map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var (value, items) in new[] { ("yes", ""), ("yes", "<Item/>"), ("no", "<Item/><Item/>") })
        {
            var group = singletonAncestor && items.Length > 0 ? $"<Group>{items}</Group>" : items;
            var input = $"<Order xmlns='urn:source'><Value>{value}</Value>{group}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = (await RunShared(actual.Shared, input, token)).ToString(SaveOptions.DisableFormatting);
            Assert.True(MappingOutputComparison.Compare(output, "XML", expected, "XML", token).Matches, $"Expected {expected}; got {output}");
        }
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "5")
            .SetAttributeValue("LinkFrom", NativeMapImportTests.Path(singletonAncestor ? scalarItem ? "Order/Group/Item" : "Order/Group/Item/Amount" : scalarItem ? "Order/Item" : "Order/Item/Amount"));
        Assert.False(IsDirect(document.ToString(), [source], [target]));
        if (!scalarItem)
        {
            links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "5")
                .SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Value"));
            links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "2")
                .SetAttributeValue("LinkFrom", NativeMapImportTests.Path(singletonAncestor ? "Order/Group/Item/Amount" : "Order/Item/Amount"));
            Assert.False(IsDirect(document.ToString(), [source], [target]));
        }
    }

    [Theory]
    [InlineData(324, "6", false)]
    [InlineData(325, "3", false)]
    [InlineData(326, "2", false)]
    [InlineData(327, "4", false)]
    [InlineData(328, "24", false)]
    [InlineData(324, "6", true)]
    [InlineData(325, "3", true)]
    [InlineData(326, "2", true)]
    [InlineData(327, "4", true)]
    [InlineData(328, "24", true)]
    public async Task CumulativeFunctoidCanDriveSingletonRecordGate(int fid, string expectedAggregate, bool nested)
    {
        var token = TestContext.Current.CancellationToken;
        var source = (nested ? NestedRepeatedSourceSchema : RepeatedSourceSchema).Replace(nested ? "<xs:element name=\"Group\"" : "<xs:element name=\"Item\"", nested ? "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Group\"" : "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var amountPath = nested ? "Order/Group/Item/Amount" : "Order/Item/Amount";
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path(amountPath)), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid), new XElement("Input-Parameters", Parameter("link", "2", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", expectedAggregate, 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var (items, producesHeader) in new[]
        {
            ("<Item><Amount>2</Amount></Item><Item/><Item><Amount>4</Amount></Item>", true),
            ("<Item><Amount>1</Amount></Item>", false),
            ("", false),
            ("<Item><Amount>invalid</Amount></Item>", false)
        })
        {
            var wrapped = nested && items.Length > 0 ? $"<Group>{items}</Group>" : items;
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{wrapped}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(producesHeader, output.Element(XName.Get("Header", "urn:target")) is not null);
            Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "13");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "12")),
            new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "12"), new XAttribute("LinkTo", "13")),
            new XElement("Link", new XAttribute("LinkID", "7"), new XAttribute("LinkFrom", "13"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        document.Descendants("Functoids").Single().Add(
            new XElement("Functoid", new XAttribute("FunctoidID", "12"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "5", 0), Parameter("constant", "yes", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "13"), new XAttribute("Functoid-FID", "321"), new XElement("Input-Parameters", Parameter("link", "4", 0), Parameter("link", "6", 1))));
        map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var value in new[] { "yes", "no" })
        {
            var items = "<Item><Amount>2</Amount></Item><Item><Amount>4</Amount></Item>";
            var wrapped = nested ? $"<Group>{items}</Group>" : items;
            var input = $"<Order xmlns='urn:source'><Value>{value}</Value>{wrapped}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(value == "yes", output.Element(XName.Get("Header", "urn:target")) is not null);
            Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "5").SetAttributeValue("LinkFrom", NativeMapImportTests.Path(amountPath));
        Assert.Equal(!nested, IsDirect(document.ToString(), [source], [target]));
    }

    [Theory]
    [InlineData("1", true, false)]
    [InlineData("2", false, false)]
    [InlineData("0", false, false)]
    [InlineData("invalid", false, false)]
    [InlineData("1", true, true)]
    [InlineData("2", false, true)]
    [InlineData("0", false, true)]
    [InlineData("invalid", false, true)]
    public async Task ConstantIndexCanDriveSingletonRecordGate(string index, bool emits, bool nested)
    {
        var token = TestContext.Current.CancellationToken;
        var source = (nested ? NestedRepeatedSourceSchema : RepeatedSourceSchema).Replace(nested ? "<xs:element name=\"Group\"" : "<xs:element name=\"Item\"", nested ? "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Group\"" : "<xs:element name=\"Value\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Header" minOccurs="0">
                <xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType>
              </xs:element></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link("Order/Value", "Result/Header/Value", "1"),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path(nested ? "Order/Group/Item/Amount" : "Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/Header"))));
        XElement Parameter(string type, string value, int position) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", position));
        var indexParameters = new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", index, 1));
        if (nested) indexParameters.Add(Parameter("constant", "1", 2));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"), indexParameters),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "315"), new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", "yes", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var items in new[] { "<Item><Amount>yes</Amount></Item><Item><Amount>no</Amount></Item>", "" })
        {
            var wrapped = nested && items.Length > 0 ? $"<Group>{items}</Group>" : items;
            var input = $"<Order xmlns='urn:source'><Value>v</Value>{wrapped}</Order>";
            var expected = new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token);
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(emits && items.Length > 0, output.Element(XName.Get("Header", "urn:target")) is not null);
            Assert.True(MappingOutputComparison.Compare(output.ToString(SaveOptions.DisableFormatting), "XML", expected, "XML", token).Matches);
        }
        var indexParameter = document.Descendants("Functoid").Single(element => (string?)element.Attribute("FunctoidID") == "10")
            .Descendants("Parameter").Single(element => (string?)element.Attribute("linkIndex") == "1");
        indexParameter.SetAttributeValue("Type", "link");
        indexParameter.SetAttributeValue("Value", "5");
        links.Add(new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "10")));
        Assert.False(IsDirect(document.ToString(), [source], [target]));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>ab</Id><Value>x</Value></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id>ab</Id></Order>")]
    [InlineData("<Order xmlns='urn:source'/>")]
    public async Task NestedFunctoidGraphMatchesLegacyArtifactsWarningsAndOutput(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = FormulaMap().ToString();
        string[] sources = [SourceSchema];
        string[] targets = [TargetSchema];
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Equal(native.PendingFunctions, actual.PendingFunctions);
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Name, output.Name);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>x</Id><Value>v</Value></Order>", "1")]
    [InlineData("<Order xmlns='urn:source'><Value>v</Value></Order>", "0")]
    public async Task FlatRecordCountMatchesLegacyForPresentAndMissingValue(string input, string count)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "322"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(count, output.Element(XName.Get("First", "urn:target"))!.Value);
    }

    [Theory]
    [InlineData(322, true, "3", "0")]
    [InlineData(324, false, "6", "0")]
    [InlineData(325, false, "3", "")]
    [InlineData(326, false, "2", "")]
    [InlineData(327, false, "4", "")]
    [InlineData(328, false, "24", "")]
    public async Task RepeatedSourceAggregatesToFlatTarget(int fid, bool record, string expectedValue, string emptyValue)
    {
        var source = RepeatedSourceSchema;
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path(record ? "Order/Item" : "Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var (input, value) in new[]
        {
            ("<Order xmlns='urn:source'><Item><Amount>2</Amount></Item><Item/><Item><Amount>4</Amount></Item></Order>", expectedValue),
            ("<Order xmlns='urn:source'/>", emptyValue)
        })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
            Assert.Equal(value, output.Element(XName.Get("First", "urn:target"))?.Value);
        }
    }

    [Fact]
    public async Task RepeatedSourceAggregateInsideFormulaMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "324"), new XElement("Input-Parameters", Parameter("link", "1", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "118"), new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", "1", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [RepeatedSourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [RepeatedSourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Item><Amount>2</Amount></Item><Item><Amount>4</Amount></Item></Order>";
        var output = await RunShared(actual.Shared, input, token);
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal("7", output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Title>Report</Title><Item><Amount>2</Amount></Item><Item><Amount>4</Amount></Item><Fee><Amount>7</Amount></Fee></Order>", "13", "Report")]
    [InlineData("<Order xmlns='urn:source'/>", "0", null)]
    public async Task IndependentSourceRepeatsAndRootLinksMatchLegacy(string input, string total, string? title)
    {
        var token = TestContext.Current.CancellationToken;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Title\" type=\"xs:string\" minOccurs=\"0\"/><xs:element name=\"Item\"", StringComparison.Ordinal)
            .Replace("</xs:sequence></xs:complexType></xs:element></xs:sequence>", "</xs:sequence></xs:complexType></xs:element><xs:element name=\"Fee\" minOccurs=\"0\" maxOccurs=\"unbounded\"><xs:complexType><xs:sequence><xs:element name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence></xs:complexType></xs:element></xs:sequence>", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Fee/Amount")), new XAttribute("LinkTo", "11")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "11"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "5"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))),
            Link("Order/Title", "Result/Second", "6"));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "324"), new XElement("Input-Parameters", Parameter("link", "1", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "11"), new XAttribute("Functoid-FID", "324"), new XElement("Input-Parameters", Parameter("link", "2", 0))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "118"), new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("link", "4", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var output = await RunShared(actual.Shared, input, token);
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(total, output.Element(XName.Get("First", "urn:target"))?.Value);
        Assert.Equal(title, output.Element(XName.Get("Second", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData(324, "9", "0")]
    [InlineData(325, "3", "")]
    [InlineData(326, "2", "")]
    [InlineData(327, "4", "")]
    [InlineData(328, "243", "")]
    public async Task NestedSourceRepeatsAggregateToFlatTarget(int fid, string total, string empty)
    {
        var source = NestedRepeatedSourceSchema;
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var (input, value) in new[]
        {
            ("<Order xmlns='urn:source'><Group><Item><Amount>2</Amount></Item><Item><Amount>4</Amount></Item></Group><Group/><Group><Item><Amount>3</Amount></Item></Group></Order>", total),
            ("<Order xmlns='urn:source'/>", empty)
        })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
            Assert.Equal(value, output.Element(XName.Get("First", "urn:target"))?.Value);
        }
    }

    [Theory]
    [InlineData("1", "1", "A")]
    [InlineData("1", "2", "B")]
    [InlineData("2", "1", "C")]
    [InlineData("3", "1", "")]
    [InlineData("0", "1", "")]
    [InlineData("1", "2.5", "")]
    [InlineData("invalid", "1", "")]
    public async Task ConstantIndexesOverNestedRepeatsMatchLegacy(string outer, string inner, string selected)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"),
            new XElement("Input-Parameters", Parameter("link", "1", 0), Parameter("constant", outer, 1), Parameter("constant", inner, 2)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [NestedRepeatedSourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [NestedRepeatedSourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [NestedRepeatedSourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [NestedRepeatedSourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Group><Item><Amount>A</Amount></Item><Item><Amount>B</Amount></Item></Group><Group><Item><Amount>C</Amount></Item></Group></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(selected, output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData("1", "2", "B")]
    [InlineData("2", "1", "C")]
    [InlineData("2", "2", "")]
    public async Task IndexSkipsSingletonBetweenRepeatingLevels(string outer, string inner, string selected)
    {
        var token = TestContext.Current.CancellationToken;
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var schema = XDocument.Parse(NestedRepeatedSourceSchema);
        var item = schema.Descendants(xs + "element").Single(element => (string?)element.Attribute("name") == "Item");
        item.ReplaceWith(new XElement(xs + "element", new XAttribute("name", "Container"), new XAttribute("minOccurs", "0"),
            new XElement(xs + "complexType", new XElement(xs + "sequence", new XElement(item)))));
        var source = schema.ToString();
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Container/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        XElement Parameter(string type, string value, int position) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", position));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"),
            new XElement("Input-Parameters", Parameter("link", "1", 0), Parameter("constant", outer, 1), Parameter("constant", inner, 2)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Group><Container><Item><Amount>A</Amount></Item><Item><Amount>B</Amount></Item></Container></Group><Group><Container><Item><Amount>C</Amount></Item></Container></Group></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(selected, output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Fact]
    public async Task IndexFeedingAnotherFormulaMatchesLegacy()
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"), new XElement("Input-Parameters", Parameter("link", "1", 0), Parameter("constant", "1", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "110"), new XElement("Input-Parameters", Parameter("link", "2", 0)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [RepeatedSourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [RepeatedSourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Item><Amount>abc</Amount></Item><Item><Amount>xyz</Amount></Item></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal("ABC", output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData("true", "value")]
    [InlineData("false", null)]
    [InlineData("", null)]
    public async Task ConstantIndexInValueMappingConditionMatchesLegacy(string value, string? selected)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"), new XElement("Input-Parameters", Parameter("link", "1", 0), Parameter("constant", "1", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "374"), new XElement("Input-Parameters", Parameter("link", "2", 0), Parameter("constant", "value", 1)))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [RepeatedSourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [RepeatedSourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = $"<Order xmlns='urn:source'>{(value.Length == 0 ? "" : $"<Item><Amount>{value}</Amount></Item>")}</Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(selected, output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Fact]
    public void DynamicIndexInConditionPreservesNativeRefusal()
    {
        var token = TestContext.Current.CancellationToken;
        var source = RepeatedSourceSchema.Replace("<xs:element name=\"Item\"", "<xs:element name=\"Position\" type=\"xs:string\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Position")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", "20")),
            new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        links.AddAfterSelf(new XElement("Functoids",
            new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"), new XElement("Input-Parameters", Parameter("link", "1", 0), Parameter("link", "2", 1))),
            new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "374"), new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", "value", 1)))));
        var map = document.ToString();
        Assert.False(IsDirect(map, [source], [TargetSchema]));
        var nativeError = Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false));
        var actualError = Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token));
        Assert.Equal(nativeError.Message, actualError.Message);
        Assert.Contains("computed index", nativeError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task DynamicRootIndexOrIncorrectArityMatchesValidatedPipeline(bool dynamicIndex, bool computed)
    {
        var source = NestedRepeatedSourceSchema.Replace("<xs:element name=\"Group\"", "<xs:element name=\"Position\" type=\"xs:string\"/><xs:element name=\"Group\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        if (dynamicIndex) links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Position")), new XAttribute("LinkTo", computed ? "20" : "10")));
        if (computed) links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", "10")));
        XElement Parameter(string type, string value, int index) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", index));
        var parameters = new XElement("Input-Parameters", Parameter("link", "1", 0), dynamicIndex ? Parameter("link", computed ? "4" : "3", 1) : Parameter("constant", "1", 1));
        if (dynamicIndex) parameters.Add(Parameter("constant", "1", 2));
        var functoids = new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"), parameters));
        if (computed) functoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "118"),
            new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", "1", 1))));
        links.AddAfterSelf(functoids);
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.Equal(dynamicIndex, IsDirect(map, [source], [TargetSchema]));
        BizTalkSharedMapConversion? actual = null;
        SharedXmlMappingConversion? previous = null;
        NativeMapConversion? native = null;
        var previousError = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token));
        if (dynamicIndex) Assert.Null(previousError); else Assert.NotNull(previousError);
        Assert.Equal(previousError?.GetType(), actualError?.GetType());
        if (previousError is not null) Assert.Equal(previousError.Message, actualError!.Message);
        else
        {
            Assert.Equal(previous, actual!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(native!.Warnings, actual.Warnings);
            var cases = computed ? new[] { ("1", "B"), ("2", ""), ("bad", "") } : new[] { ("1", "A"), ("2", "B"), ("3", ""), ("bad", "") };
            foreach (var (position, expectedValue) in cases)
            {
                var input = $"<Order xmlns='urn:source'><Position>{position}</Position><Group><Item><Amount>A</Amount></Item></Group><Group><Item><Amount>B</Amount></Item></Group></Order>";
                var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
                var output = await RunShared(actual.Shared, input, token);
                Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
                Assert.Equal(expectedValue, output.Element(XName.Get("First", "urn:target"))?.Value);
            }
        }
    }

    [Theory]
    [InlineData("Order/Group/Item", "3")]
    [InlineData("Order/Group/Item/Amount", "2")]
    [InlineData("Order/Group/Item/@code", "2")]
    public async Task NestedRecordCountWithoutEnclosingLoopMatchesLegacyEngine(string sourcePath, string populatedCount)
    {
        var source = NestedRepeatedSourceSchema.Replace("elementFormDefault=\"qualified\"", "elementFormDefault=\"qualified\" attributeFormDefault=\"qualified\"", StringComparison.Ordinal)
            .Replace("name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence>", "name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence><xs:attribute name=\"code\" type=\"xs:string\"/>", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path(sourcePath)), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "322"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        var legacy = new XmlMappingEngine(JsonSerializer.Serialize(new XmlMappingDefinition
        {
            Version = 2, TargetRoot = "t:Result", Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
            Fields = [new() { TargetPath = "t:First", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordCount,
                Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/" + string.Join("/", sourcePath.Split('/').Select(segment => segment.StartsWith('@') ? "@s:" + segment[1..] : "s:" + segment)) }] } }]
        }));
        foreach (var (input, count) in new[]
        {
            ("<Order xmlns='urn:source' xmlns:s='urn:source'><Group><Item s:code='a'><Amount>2</Amount></Item><Item/></Group><Group/><Group><Item s:code='b'><Amount>3</Amount></Item></Group></Order>", populatedCount),
            ("<Order xmlns='urn:source'><Group/><Group/></Order>", "0"),
            ("<Order xmlns='urn:source'/>", "0")
        })
        {
            var expected = XDocument.Parse(legacy.Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(expected.Element(XName.Get("First", "urn:target"))?.Value, output.Element(XName.Get("First", "urn:target"))?.Value);
            Assert.Equal(count, output.Element(XName.Get("First", "urn:target"))?.Value);
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task NestedNonrepeatingSourceMatchesLegacyArtifactsAndOutput(bool required, bool formula, bool attribute)
    {
        var token = TestContext.Current.CancellationToken;
        var source = NestedRepeatedSourceSchema.Replace(" minOccurs=\"0\" maxOccurs=\"unbounded\"", required ? "" : " minOccurs=\"0\"", StringComparison.Ordinal)
            .Replace("elementFormDefault=\"qualified\"", "elementFormDefault=\"qualified\" attributeFormDefault=\"qualified\"", StringComparison.Ordinal)
            .Replace("name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence>", "name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence><xs:attribute name=\"code\" type=\"xs:string\"/>", StringComparison.Ordinal);
        if (required) source = source.Replace("name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"", "name=\"Amount\" type=\"xs:string\"", StringComparison.Ordinal)
            .Replace("name=\"code\" type=\"xs:string\"", "name=\"code\" type=\"xs:string\" use=\"required\"", StringComparison.Ordinal);
        var sourcePath = attribute ? "Order/Group/Item/@code" : "Order/Group/Item/Amount";
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        if (formula)
        {
            links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path(sourcePath)), new XAttribute("LinkTo", "10")),
                new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
            links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "110"),
                new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        }
        else links.Add(Link(sourcePath, "Result/First", "1"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.DoesNotContain(actual.Warnings, warning => warning.Contains("only the first occurrence", StringComparison.Ordinal));
        foreach (var input in new[]
        {
            "<Order xmlns='urn:source' xmlns:s='urn:source'><Group><Item s:code='abc'><Amount>ab<![CDATA[c]]></Amount></Item></Group></Order>",
            "<Order xmlns='urn:source' xmlns:s='urn:source'><Group><Item s:code=''><Amount/></Item></Group></Order>",
            "<Order xmlns='urn:source'><Group/></Order>",
            "<Order xmlns='urn:source'/>"
        })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task RepeatedScalarLinksUseFirstOccurrenceWithoutLegacyIntermediate(bool required, bool attribute)
    {
        var token = TestContext.Current.CancellationToken;
        var source = NestedRepeatedSourceSchema.Replace("elementFormDefault=\"qualified\"", "elementFormDefault=\"qualified\" attributeFormDefault=\"qualified\"", StringComparison.Ordinal)
            .Replace("name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence>", "name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"/></xs:sequence><xs:attribute name=\"code\" type=\"xs:string\"/>", StringComparison.Ordinal);
        if (required)
            source = source.Replace("minOccurs=\"0\" maxOccurs=\"unbounded\"", "minOccurs=\"1\" maxOccurs=\"unbounded\"", StringComparison.Ordinal)
                .Replace("name=\"Amount\" type=\"xs:string\" minOccurs=\"0\"", "name=\"Amount\" type=\"xs:string\"", StringComparison.Ordinal)
                .Replace("name=\"code\" type=\"xs:string\"", "name=\"code\" type=\"xs:string\" use=\"required\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(Link(attribute ? "Order/Group/Item/@code" : "Order/Group/Item/Amount", "Result/First", "1"));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("only the first occurrence is mapped", StringComparison.Ordinal));
        foreach (var input in new[]
        {
            "<Order xmlns='urn:source' xmlns:s='urn:source'><Group><Item/><Item s:code='a'><Amount>one</Amount></Item></Group><Group><Item s:code='b'><Amount>two</Amount></Item></Group></Order>",
            "<Order xmlns='urn:source' xmlns:s='urn:source'><Group><Item s:code=''><Amount/></Item><Item s:code='b'><Amount>two</Amount></Item></Group></Order>",
            "<Order xmlns='urn:source'><Group><Item><Amount>a<![CDATA[b]]>c</Amount></Item><Item><Amount>later</Amount></Item></Group></Order>",
            "<Order xmlns='urn:source'><Group/></Order>",
            "<Order xmlns='urn:source'/>"
        })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        }
    }

    [Theory]
    [InlineData(110)]
    public void RepeatedScalarUnderSingletonAncestorUsesValidatedFallback(int fid)
    {
        var source = NestedRepeatedSourceSchema.Replace("name=\"Group\" minOccurs=\"0\" maxOccurs=\"unbounded\"", "name=\"Group\" minOccurs=\"0\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        var parameters = new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0")));
        if (fid == 323) parameters.Add(new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "1")));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid), parameters)));
        Assert.False(IsDirect(document.ToString(), [source], [TargetSchema]));
    }

    [Theory]
    [InlineData("Group", "1", "A")]
    [InlineData("Group", "2", "B")]
    [InlineData("Group", "3", "")]
    [InlineData("Group", "invalid", "")]
    [InlineData("Item", "1", "A")]
    [InlineData("Item", "2", "C")]
    [InlineData("Item", "3", "")]
    public async Task IndexUsesOnlyRepeatingLevelsWithSingletonAncestors(string singleton, string index, string selected)
    {
        var token = TestContext.Current.CancellationToken;
        var source = NestedRepeatedSourceSchema.Replace($"name=\"{singleton}\" minOccurs=\"0\" maxOccurs=\"unbounded\"", $"name=\"{singleton}\" minOccurs=\"0\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        var parameters = new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0")),
            new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", index), new XAttribute("linkIndex", "1")));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"), parameters)));
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = singleton == "Group"
            ? "<Order xmlns='urn:source'><Group><Item><Amount>A</Amount></Item><Item><Amount>B</Amount></Item></Group></Order>"
            : "<Order xmlns='urn:source'><Group><Item><Amount>A</Amount></Item></Group><Group><Item><Amount>C</Amount></Item></Group></Order>";
        foreach (var sample in new[] { input, "<Order xmlns='urn:source'/>" })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(sample, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, sample, token);
            Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
            Assert.Equal(sample == input ? selected : "", output.Element(XName.Get("First", "urn:target"))?.Value);
        }
        parameters.Add(new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "2")));
        Assert.False(IsDirect(document.ToString(), [source], [TargetSchema]));
    }

    [Theory]
    [InlineData(false, "2", "B")]
    [InlineData(false, "0", "")]
    [InlineData(true, "2", "B")]
    [InlineData(true, "0", "")]
    public async Task IndexCanReadPositionFromNestedSingleton(bool computed, string index, string selected)
    {
        var token = TestContext.Current.CancellationToken;
        var source = NestedRepeatedSourceSchema.Replace("name=\"Group\" minOccurs=\"0\" maxOccurs=\"unbounded\"", "name=\"Group\" minOccurs=\"0\"", StringComparison.Ordinal)
            .Replace("<xs:element name=\"Item\"", "<xs:element name=\"Position\" type=\"xs:string\" minOccurs=\"0\"/><xs:element name=\"Item\"", StringComparison.Ordinal);
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Group/Position")), new XAttribute("LinkTo", computed ? "20" : "10")));
        if (computed) links.Add(new XElement("Link", new XAttribute("LinkID", "4"), new XAttribute("LinkFrom", "20"), new XAttribute("LinkTo", "10")));
        XElement Parameter(string type, string value, int position) => new("Parameter", new XAttribute("Type", type), new XAttribute("Value", value), new XAttribute("linkIndex", position));
        var functoids = new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", "323"),
            new XElement("Input-Parameters", Parameter("link", "1", 0), Parameter("link", computed ? "4" : "3", 1))));
        if (computed) functoids.Add(new XElement("Functoid", new XAttribute("FunctoidID", "20"), new XAttribute("Functoid-FID", "118"),
            new XElement("Input-Parameters", Parameter("link", "3", 0), Parameter("constant", "0", 1))));
        links.AddAfterSelf(functoids);
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [source], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = $"<Order xmlns='urn:source'><Group><Position>{index}</Position><Item><Amount>A</Amount></Item><Item><Amount>B</Amount></Item></Group></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(selected, output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData(110)]
    public void RepeatedScalarOutsideAggregateScopePreservesNativeRefusal(int fid)
    {
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Item/Amount")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.False(IsDirect(map, [RepeatedSourceSchema], [TargetSchema]));
        var nativeError = Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token, embedSchemas: false));
        var sharedError = Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [RepeatedSourceSchema], [TargetSchema], token));
        Assert.Equal(nativeError.Message, sharedError.Message);
    }

    [Theory]
    [InlineData(324, "12", "0")]
    [InlineData(325, "12", "")]
    [InlineData(326, "12", "")]
    [InlineData(327, "12", "")]
    [InlineData(328, "12", "")]
    public async Task FlatCumulativeFunctionsMatchLegacyForPresentAndMissingValue(int fid, string present, string missing)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        foreach (var (input, value) in new[]
        {
            ("<Order xmlns='urn:source'><Id>12</Id><Value>v</Value></Order>", present),
            ("<Order xmlns='urn:source'><Value>v</Value></Order>", missing)
        })
        {
            var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            var output = await RunShared(actual.Shared, input, token);
            Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
            Assert.Equal(value, output.Element(XName.Get("First", "urn:target"))!.Value);
        }
    }

    [Theory]
    [InlineData(374, "true", "value")]
    [InlineData(374, "false", "value")]
    [InlineData(375, "true", "")]
    [InlineData(375, "True", "value")]
    [InlineData(375, "1", "value")]
    public async Task ValueMappingDirectlyPreservesConditionAndMissingValue(int fid, string condition, string value)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements().Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "1"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "2"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Value")), new XAttribute("LinkTo", "10")),
            new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "1")),
                new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0"))))));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var xml = $"<Order xmlns='urn:source'><Id>{condition}</Id>{(value.Length == 0 ? "" : $"<Value>{value}</Value>")}</Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(xml, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, xml, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(condition == "true" ? value : null, output.Element(XName.Get("First", "urn:target"))?.Value);
    }

    [Theory]
    [InlineData(102, true, "1234", "12")]
    [InlineData(103, false, "ABC", "abc")]
    [InlineData(104, true, "1234", "34")]
    [InlineData(105, false, "1234", "4")]
    [InlineData(108, false, "  x", "x")]
    [InlineData(109, false, "x  ", "x")]
    [InlineData(111, false, "-5", "5")]
    [InlineData(112, false, "12.75", "12")]
    [InlineData(118, true, "12", "14")]
    [InlineData(119, true, "12", "10")]
    [InlineData(120, true, "12", "24")]
    [InlineData(121, true, "12", "6")]
    [InlineData(311, true, "12", "true")]
    [InlineData(312, true, "2", "true")]
    [InlineData(313, true, "1", "true")]
    [InlineData(314, true, "2", "true")]
    [InlineData(315, true, "2", "true")]
    [InlineData(316, true, "3", "true")]
    [InlineData(320, true, "true", "true")]
    [InlineData(321, true, "true", "true")]
    [InlineData(701, false, "text", "true")]
    [InlineData(705, false, "false", "true")]
    public async Task SupportedScalarFunctoidsMatchLegacyExecution(int fid, bool binary, string input, string expectedValue)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").SetAttributeValue("LinkTo", "10");
        links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        var parameters = new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "1"), new XAttribute("linkIndex", "0")));
        if (binary) parameters.Add(new XElement("Parameter", new XAttribute("Type", "constant"), new XAttribute("Value", "2"), new XAttribute("linkIndex", "1")));
        links.AddAfterSelf(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid), parameters)));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var xml = $"<Order xmlns='urn:source'><Id>{input}</Id><Value>v</Value></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(xml, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, xml, token);
        Assert.Equal(expectedValue, output.Element(XName.Get("First", "urn:target"))!.Value);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
    }

    [Theory]
    [InlineData(123, false)]
    [InlineData(123, true)]
    [InlineData(125, false)]
    [InlineData(125, true)]
    public async Task CurrentDateFunctoidsWithoutInputsConvertDirectly(int fid, bool includeEmptySection)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "1").Remove();
        links.Add(new XElement("Link", new XAttribute("LinkID", "3"), new XAttribute("LinkFrom", "10"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        var functoid = new XElement("Functoid", new XAttribute("FunctoidID", "10"), new XAttribute("Functoid-FID", fid));
        if (includeEmptySection) functoid.Add(new XElement("Input-Parameters"));
        links.AddAfterSelf(new XElement("Functoids", functoid));
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var output = await RunShared(actual.Shared, "<Order xmlns='urn:source'><Value>v</Value></Order>", token);
        Assert.Matches(fid == 123 ? @"^\d{4}-\d{2}-\d{2}$" : @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}", output.Element(XName.Get("First", "urn:target"))!.Value);
    }

    [Fact]
    public void ComputedCumulativeInputUsesValidatedFallback()
    {
        var token = TestContext.Current.CancellationToken;
        var document = FormulaMap();
        var links = document.Descendants("Links").Single();
        links.Elements("Link").Single(link => (string?)link.Attribute("LinkID") == "4").SetAttributeValue("LinkTo", "30");
        links.Add(new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", "30"), new XAttribute("LinkTo", NativeMapImportTests.Path("Result/First"))));
        document.Descendants("Functoids").Single().Add(new XElement("Functoid", new XAttribute("FunctoidID", "30"), new XAttribute("Functoid-FID", "324"),
            new XElement("Input-Parameters", new XElement("Parameter", new XAttribute("Type", "link"), new XAttribute("Value", "4"), new XAttribute("linkIndex", "0")))));
        var map = document.ToString();
        Assert.False(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("duplicate-index")]
    [InlineData("missing-link")]
    [InlineData("unused-input")]
    [InlineData("duplicate-id")]
    [InlineData("unknown-fid")]
    [InlineData("disconnected")]
    [InlineData("duplicate-target")]
    public void AmbiguousFunctoidGraphsAreNotHandledDirectly(string variant)
    {
        var document = FormulaMap();
        var links = document.Descendants("Links").Single();
        var concat = document.Descendants("Functoid").Single(f => (string?)f.Attribute("FunctoidID") == "10");
        switch (variant)
        {
            case "cycle": links.Elements("Link").Single(l => (string?)l.Attribute("LinkID") == "1").SetAttributeValue("LinkFrom", "10"); break;
            case "duplicate-index": concat.Descendants("Parameter").First().SetAttributeValue("linkIndex", "0"); break;
            case "missing-link": concat.Descendants("Parameter").First().SetAttributeValue("Value", "99"); break;
            case "unused-input": links.Add(new XElement("Link", new XAttribute("LinkID", "6"), new XAttribute("LinkFrom", NativeMapImportTests.Path("Order/Id")), new XAttribute("LinkTo", "10"))); break;
            case "duplicate-id": concat.AddAfterSelf(new XElement(concat)); break;
            case "unknown-fid": concat.SetAttributeValue("Functoid-FID", "260"); break;
            case "disconnected": links.Elements("Link").Single(l => (string?)l.Attribute("LinkID") == "2").Remove(); break;
            case "duplicate-target": links.Elements("Link").Single(l => (string?)l.Attribute("LinkID") == "5").SetAttributeValue("LinkTo", NativeMapImportTests.Path("Result/First")); break;
        }
        Assert.False(IsDirect(document.ToString(), [SourceSchema], [TargetSchema]));
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>1&amp;2</Id><Value>&lt;x&gt;</Value></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id>1</Id></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id/><Value/></Order>")]
    public async Task DirectSliceMatchesLegacyArtifactsWarningsAndRuntimeOutput(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        string[] sources = [SourceSchema];
        string[] targets = [TargetSchema];
        Assert.True(IsDirect(map, sources, targets));
        var legacy = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(legacy.MappingJson, sources, targets, token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, direct.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, direct.Shared.Warnings);
        Assert.Equal(legacy.Warnings, direct.Warnings);
        Assert.Equal(legacy.PendingFunctions, direct.PendingFunctions);
        var expected = XDocument.Parse(new XmlMappingEngine(legacy.MappingJson).Transform(input, cancellationToken: token));
        var actual = await RunShared(direct.Shared, input, token);
        Assert.Equal(expected.Root!.Name, actual.Name);
        Assert.Equal(expected.Root.Elements().Select(element => (element.Name, element.Value)), actual.Elements().Select(element => (element.Name, element.Value)));
    }

    [Theory]
    [InlineData("fixed")]
    [InlineData("")]
    [InlineData("a &amp; b")]
    public async Task RequiredFixedTargetValuesConvertDirectly(string fixedValue)
    {
        var token = TestContext.Current.CancellationToken;
        var target = TargetSchema.Replace("<xs:element name=\"Second\" type=\"xs:string\"/>", $"<xs:element name=\"Second\" type=\"xs:string\" fixed=\"{fixedValue}\"/>", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").Remove();
        var map = document.ToString();
        Assert.True(IsDirect(map, [SourceSchema], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains(actual.Warnings, warning => warning.Contains("fixed schema value", StringComparison.Ordinal));
        const string input = "<Order xmlns='urn:source'><Id>A</Id></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(System.Net.WebUtility.HtmlDecode(fixedValue), output.Element(XName.Get("Second", "urn:target"))!.Value);
    }

    [Fact]
    public void RequiredFixedWarningPrecedesOtherImportWarnings()
    {
        var token = TestContext.Current.CancellationToken;
        var source = SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var target = TargetSchema.Replace("name=\"Second\" type=\"xs:string\"", "name=\"Second\" type=\"xs:string\" fixed=\"F\"", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").Remove();
        var map = document.ToString();
        Assert.True(IsDirect(map, [source], [target]));
        var native = BizTalkNativeMapConverter.Convert(map, [source], [target], token, embedSchemas: false);
        var actual = BizTalkSharedMapConverter.Convert(map, [source], [target], token);
        Assert.Equal(native.Warnings, actual.Warnings);
        Assert.Contains("fixed schema value", actual.Warnings[1], StringComparison.Ordinal);
        Assert.True(actual.Warnings.Count > 2);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("fixed")]
    public void SourceSchemaValueConstraintsUseValidatedFallback(string constraint)
    {
        var source = SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", $"name=\"Id\" type=\"xs:string\" {constraint}=\"F\"", StringComparison.Ordinal);
        Assert.False(IsDirect(Map().ToString(), [source], [TargetSchema]));
    }

    [Theory]
    [InlineData("optional")]
    [InlineData("default")]
    [InlineData("conflicting-link")]
    [InlineData("conflicting-constant")]
    public void UnsupportedFixedTargetsUseValidatedFallback(string variant)
    {
        var token = TestContext.Current.CancellationToken;
        var constraint = variant switch { "optional" => "fixed=\"F\" minOccurs=\"0\"", "default" => "default=\"F\"", _ => "fixed=\"F\"" };
        var target = TargetSchema.Replace("name=\"Second\" type=\"xs:string\"", $"name=\"Second\" type=\"xs:string\" {constraint}", StringComparison.Ordinal);
        var document = Map();
        if (variant != "conflicting-link") document.Descendants("Link").Single(link => (string?)link.Attribute("LinkID") == "2").Remove();
        if (variant == "conflicting-constant")
            document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path("Result/Second")), new XAttribute("value", "F")))));
        var map = document.ToString();
        Assert.False(IsDirect(map, [SourceSchema], [target]));
        var previousError = Record.Exception(() =>
        {
            var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [target], token, embedSchemas: false);
            _ = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [target], token, allowStubs: true);
        });
        var actualError = Record.Exception(() => BizTalkSharedMapConverter.Convert(map, [SourceSchema], [target], token));
        Assert.NotNull(previousError);
        Assert.Equal(previousError.GetType(), actualError?.GetType());
        Assert.Equal(previousError.Message, actualError!.Message);
    }

    [Theory]
    [InlineData(9, false)]
    [InlineData(32, false)]
    [InlineData(33, false)]
    [InlineData(64, false)]
    [InlineData(65, false)]
    [InlineData(9, true)]
    [InlineData(32, true)]
    [InlineData(33, true)]
    [InlineData(64, true)]
    [InlineData(65, true)]
    public async Task LargerFlatMapsRespectBoundAndMatchPreviousConversion(int count, bool constants)
    {
        var token = TestContext.Current.CancellationToken;
        string Schema(string root, string ns) => $"<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='{ns}' elementFormDefault='qualified'><xs:element name='{root}'><xs:complexType><xs:sequence>{string.Concat(Enumerable.Range(0, count).Select(i => $"<xs:element name='F{i}' type='xs:string'/>"))}</xs:sequence></xs:complexType></xs:element></xs:schema>";
        string[] sources = [Schema("Order", "urn:source")];
        string[] targets = [Schema("Result", "urn:target")];
        var document = Map();
        var links = document.Descendants("Links").Single();
        links.RemoveNodes();
        foreach (var i in Enumerable.Range(0, count).Reverse().Where(i => !constants || i == 0))
            links.Add(Link($"Order/F{i}", $"Result/F{i}", (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (constants)
            document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues", Enumerable.Range(1, count - 1).Select(i =>
                new XElement("Value", new XAttribute("Query", NativeMapImportTests.Path($"Result/F{i}")), new XAttribute("value", $"v{i}"))))));
        var map = document.ToString();
        Assert.Equal(count <= 64, IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = $"<Order xmlns='urn:source'>{string.Concat(Enumerable.Range(0, count).Select(i => $"<F{i}>v{i}</F{i}>"))}</Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
        var output = await RunShared(actual.Shared, input, token);
        Assert.Equal(expected.Elements().Select(element => (element.Name, element.Value)), output.Elements().Select(element => (element.Name, element.Value)));
        Assert.Equal(count, output.Elements().Count());
    }

    [Fact]
    public async Task HttpNamespaceFlatSliceMatchesPreviousArtifactsAndOutput()
    {
        var token = TestContext.Current.CancellationToken;
        string[] sources = [SourceSchema.Replace("urn:source", "https://example.test/a~b/source", StringComparison.Ordinal)];
        string[] targets = [TargetSchema.Replace("urn:target", "https://example.test/a~b/target", StringComparison.Ordinal)];
        var map = Map().ToString();
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        var input = "<Order xmlns='https://example.test/a~b/source'><Id>1</Id><Value>2</Value></Order>";
        Assert.True(XNode.DeepEquals(await RunShared(previous, input, token), await RunShared(actual.Shared, input, token)));
    }

    [Fact]
    public async Task DirectSliceExecutesThroughRendererAndRejectsAnInvalidRootWithoutABatch()
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var converted = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token).Shared;
        var renderer = new StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker());
        var step = new ModuleStepDefinition { Module = StructuredXmlMapRenderModule.ModuleId, Settings = new()
        {
            ["mappingJson"] = converted.MappingJson, ["shapeJson"] = converted.ShapeJson,
            ["sourceRoot"] = converted.SourceRoot!, ["sourceSchemasJson"] = converted.SourceSchemasJson,
            ["targetSchemasJson"] = converted.TargetSchemasJson, ["validateSource"] = converted.ValidateSource.ToString(),
            ["validateTarget"] = converted.ValidateTarget.ToString()
        } };
        IntegrationPayload Payload(string name, string xml) => new(name, BinaryData.FromString(xml), "application/xml", new Dictionary<string, string> { ["correlation"] = "test" });
        var valid = Payload("one.xml", "<Order xmlns='urn:source'><Id>1</Id><Value>2</Value></Order>");
        var output = await renderer.RenderAsync(ParsedDataMappingTests.Context, new IntegrationBatch([valid]), step, token);
        var item = Assert.Single(output.Payloads);
        Assert.Equal("test", item.Metadata["correlation"]);
        Assert.Equal(StructuredXmlMapRenderModule.ModuleId, item.Metadata["mappedBy"]);
        Assert.Equal("1", XDocument.Parse(item.GetText()).Root!.Element(XName.Get("First", "urn:target"))!.Value);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => renderer.RenderAsync(ParsedDataMappingTests.Context,
            new IntegrationBatch([valid, Payload("bad.xml", "<Unexpected/>")]), step, token));
        Assert.Contains("Source root", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<Order xmlns='urn:source'><Id>first</Id><Id>second</Id><Value>v</Value></Order>")]
    [InlineData("<Order xmlns='urn:source' xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance'><Id xsi:nil='true'/><Value>v</Value></Order>")]
    [InlineData("<Order xmlns='urn:source'><Id><Nested>x</Nested></Id><Value>v</Value></Order>")]
    public async Task InvalidScalarInputPreservesPreviousSharedRuntimeBehavior(string input)
    {
        var token = TestContext.Current.CancellationToken;
        var map = Map().ToString();
        string[] sources = [SourceSchema];
        string[] targets = [TargetSchema];
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var oldShared = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token).Shared;
        Assert.Throws<ArgumentException>(() => new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token));
        XElement? oldOutput = null;
        XElement? directOutput = null;
        var oldError = await Record.ExceptionAsync(async () => oldOutput = await RunShared(oldShared, input, token));
        var directError = await Record.ExceptionAsync(async () => directOutput = await RunShared(direct, input, token));
        // Existing shared conversion does not enforce the legacy engine's scalar input guards.
        Assert.Null(oldError);
        Assert.Null(directError);
        Assert.True(XNode.DeepEquals(oldOutput, directOutput));
    }

    [Fact]
    public async Task UnqualifiedSchemasAndReusedSourceRemainEquivalent()
    {
        var source = SourceSchema.Replace(" targetNamespace=\"urn:source\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var target = TargetSchema.Replace(" targetNamespace=\"urn:target\" elementFormDefault=\"qualified\"", "", StringComparison.Ordinal);
        var document = Map();
        document.Descendants("Link").First().SetAttributeValue("LinkFrom", NativeMapImportTests.Path("Order/Id"));
        var map = document.ToString();
        string[] sources = [source];
        string[] targets = [target];
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var shared = BizTalkSharedMapConverter.Convert(map, sources, targets, token).Shared;
        var expected = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform("<Order><Id>x</Id><Value>y</Value></Order>", cancellationToken: token));
        var actual = await RunShared(shared, "<Order><Id>x</Id><Value>y</Value></Order>", token);
        Assert.True(XNode.DeepEquals(expected.Root, actual));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public async Task InertMetadataAndSchemaReferencesMatchThePreviousConversion(string version)
    {
        var document = Map();
        document.Root!.SetAttributeValue("Version", version);
        document.Root.SetAttributeValue("Name", "Map name");
        document.Root.SetAttributeValue("BizTalkServerMapperTool_Version", "3.0");
        document.Root.SetAttributeValue("XRange", "100");
        document.Root.SetAttributeValue("YRange", "200");
        document.Root.Element("SrcTree")!.Add(new XElement("Reference", new XAttribute("Location", "unused-source.xsd")));
        document.Root.Element("TrgTree")!.Add(new XElement("Reference", new XAttribute("Location", "unused-target.xsd")));
        document.Descendants("Link").First().SetAttributeValue("Label", "visual label");
        var map = document.ToString();
        var token = TestContext.Current.CancellationToken;
        Assert.True(IsDirect(map, [SourceSchema], [TargetSchema]));
        var native = BizTalkNativeMapConverter.Convert(map, [SourceSchema], [TargetSchema], token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceSchema], [TargetSchema], token, allowStubs: true);
        var actual = BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], token);
        Assert.Equal(previous, actual.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, actual.Shared.Warnings);
        Assert.Equal(native.Warnings, actual.Warnings);
        const string input = "<Order xmlns='urn:source'><Id>1</Id><Value>2</Value></Order>";
        Assert.True(XNode.DeepEquals(await RunShared(previous, input, token), await RunShared(actual.Shared, input, token)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task UnmappedTargetsUseDirectConversionWithMatchingWarningsAndOutput(bool required, bool attribute)
    {
        var token = TestContext.Current.CancellationToken;
        var extra = attribute
            ? $"</xs:sequence><xs:attribute name='Extra' type='xs:string' use='{(required ? "required" : "optional")}'/></xs:complexType>"
            : $"<xs:element name='Extra' type='xs:string' minOccurs='{(required ? "1" : "0")}'/></xs:sequence></xs:complexType>";
        var target = TargetSchema.Replace("</xs:sequence></xs:complexType>", extra, StringComparison.Ordinal);
        var source = SourceSchema.Replace("name=\"Id\" type=\"xs:string\"", "name=\"Id\" type=\"xs:string\" minOccurs=\"0\"", StringComparison.Ordinal);
        var map = Map().ToString();
        string[] sources = [source];
        string[] targets = [target];
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, direct.Shared with { Warnings = previous.Warnings });
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        Assert.Equal(required, direct.Warnings.Any(warning => warning.Contains("required target element(s) have no link", StringComparison.Ordinal)));
        Assert.Contains(direct.Warnings, warning => warning.Contains("feed a required target from an optional source", StringComparison.Ordinal));
        foreach (var input in new[] { "<Order xmlns='urn:source'><Id>1</Id><Value>2</Value></Order>", "<Order xmlns='urn:source'><Value>2</Value></Order>" })
        {
            var oldOutput = await RunShared(previous, input, token);
            var output = await RunShared(direct.Shared, input, token);
            var legacyOutput = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(input, cancellationToken: token)).Root!;
            Assert.True(XNode.DeepEquals(oldOutput, output));
            Assert.True(XNode.DeepEquals(legacyOutput, output));
            Assert.Null(output.Element(XName.Get("Extra", "urn:target")));
            Assert.Null(output.Attribute("Extra"));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MultiplePagesAndEmptyFunctoidCollectionsMatchValidatedConversion(bool splitPages, bool emptyFunctoids)
    {
        var token = TestContext.Current.CancellationToken;
        var document = Map();
        var firstPage = document.Descendants("Page").Single();
        if (splitPages)
        {
            var link = firstPage.Element("Links")!.Elements("Link").Last();
            link.Remove();
            firstPage.Parent!.Add(new XElement("Page", new XAttribute("Name", "second"), new XElement("Links", link)));
        }
        if (emptyFunctoids)
            foreach (var page in document.Descendants("Page")) page.AddFirst(new XElement("Functoids"));
        var map = document.ToString();
        string[] sources = [SourceSchema];
        string[] targets = [TargetSchema];
        Assert.True(IsDirect(map, sources, targets));
        var native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
        var previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        var direct = BizTalkSharedMapConverter.Convert(map, sources, targets, token);
        Assert.Equal(previous, direct.Shared with { Warnings = previous.Warnings });
        Assert.Equal(previous.Warnings, direct.Shared.Warnings);
        Assert.Equal(native.Warnings, direct.Warnings);
        Assert.Equal(native.PendingFunctions, direct.PendingFunctions);
        var input = "<Order xmlns='urn:source'><Id>1</Id><Value>&lt;&amp;</Value></Order>";
        Assert.True(XNode.DeepEquals(await RunShared(previous, input, token), await RunShared(direct.Shared, input, token)));
    }

    [Theory]
    [InlineData("repeating")]
    [InlineData("duplicate-id")]
    [InlineData("missing-id")]
    [InlineData("populated-functoid")]
    [InlineData("cross-page-duplicate-id")]
    [InlineData("functoid-attributes")]
    [InlineData("constant")]
    [InlineData("wide-schema")]
    [InlineData("namespace-outside-slice")]
    [InlineData("reserved-xslt-namespace")]
    [InlineData("reserved-xml-namespace")]
    [InlineData("reserved-xmlns-namespace")]
    public void UnsupportedButPotentiallyValidInputsUseTheOriginalValidatedPipeline(string variant)
    {
        var document = Map();
        var source = SourceSchema;
        var target = TargetSchema;
        switch (variant)
        {
            case "repeating": source = source.Replace("name=\"Value\" type=\"xs:string\"", "name=\"Value\" type=\"xs:string\" maxOccurs=\"unbounded\"", StringComparison.Ordinal); break;
            case "duplicate-id": document.Descendants("Link").First().SetAttributeValue("LinkID", "1"); break;
            case "missing-id": document.Descendants("Link").First().Attribute("LinkID")!.Remove(); break;
            case "populated-functoid": document.Descendants("Page").Single().Add(new XElement("Functoids", new XElement("Functoid", new XAttribute("FunctoidID", "5"), new XAttribute("Functoid-FID", "107")))); break;
            case "cross-page-duplicate-id":
                var page = document.Descendants("Page").Single();
                var link = page.Descendants("Link").Last();
                link.Remove();
                link.SetAttributeValue("LinkID", (string?)page.Descendants("Link").Single().Attribute("LinkID"));
                page.Parent!.Add(new XElement("Page", new XElement("Links", link)));
                break;
            case "functoid-attributes": document.Descendants("Page").Single().Add(new XElement("Functoids", new XAttribute("future", "x"))); break;
            case "constant": document.Root!.Add(new XElement("TreeValues", new XElement("ConstantValues"))); break;
            case "wide-schema": source = source.Replace("</xs:sequence>", string.Concat(Enumerable.Range(0, 63).Select(i => $"<xs:element name='Extra{i}' type='xs:string'/>")) + "</xs:sequence>", StringComparison.Ordinal); break;
            case "namespace-outside-slice": source = source.Replace("urn:source", "ftp://example.test/source", StringComparison.Ordinal); break;
            case "reserved-xslt-namespace": source = source.Replace("urn:source", "http://www.w3.org/1999/XSL/Transform", StringComparison.Ordinal); break;
            case "reserved-xml-namespace": source = source.Replace("urn:source", "http://www.w3.org/XML/1998/namespace", StringComparison.Ordinal); break;
            case "reserved-xmlns-namespace": source = source.Replace("urn:source", "http://www.w3.org/2000/xmlns/", StringComparison.Ordinal); break;
        }
        var map = document.ToString();
        string[] sources = [source];
        string[] targets = [target];
        Assert.False(IsDirect(map, sources, targets));
        var token = TestContext.Current.CancellationToken;
        NativeMapConversion? native = null;
        SharedXmlMappingConversion? previous = null;
        BizTalkSharedMapConversion? current = null;
        var legacy = Record.Exception(() =>
        {
            native = BizTalkNativeMapConverter.Convert(map, sources, targets, token, embedSchemas: false);
            previous = XmlMappingSharedConverter.Convert(native.MappingJson, sources, targets, token, allowStubs: true);
        });
        var actual = Record.Exception(() => current = BizTalkSharedMapConverter.Convert(map, sources, targets, token));
        Assert.Equal(legacy?.GetType(), actual?.GetType());
        if (legacy is not null) Assert.Equal(legacy.Message, actual!.Message);
        else
        {
            Assert.Equal(previous, current!.Shared with { Warnings = previous!.Warnings });
            Assert.Equal(previous!.Warnings, current.Shared.Warnings);
            Assert.Equal(native!.Warnings, current.Warnings);
            Assert.Equal(native.PendingFunctions, current.PendingFunctions);
        }
    }

    [Theory]
    [InlineData("duplicate-target")]
    [InlineData("unknown-setting")]
    [InlineData("unknown-element")]
    [InlineData("ambiguous-root")]
    [InlineData("unsupported-xpath")]
    [InlineData("unsupported-version")]
    [InlineData("reference-setting")]
    public void InvalidInputsNeverEnterDirectSliceOrProduceAProposal(string variant)
    {
        var document = Map();
        string[] sources = [SourceSchema];
        var links = document.Descendants("Link").ToArray();
        switch (variant)
        {
            case "duplicate-target": links[0].SetAttributeValue("LinkTo", (string?)links[1].Attribute("LinkTo")); break;
            case "unknown-setting": document.Root!.SetAttributeValue("CopyPIs", "Yes"); break;
            case "unknown-element": document.Root!.Add(new XElement("FutureConstruct")); break;
            case "ambiguous-root": sources = [SourceSchema, SourceSchema.Replace("urn:source", "urn:other", StringComparison.Ordinal)]; break;
            case "unsupported-xpath": links[0].SetAttributeValue("LinkFrom", "/*"); break;
            case "unsupported-version": document.Root!.SetAttributeValue("Version", "3"); break;
            case "reference-setting": document.Root!.Element("SrcTree")!.Add(new XElement("Reference", new XAttribute("unknown", "x"))); break;
        }
        var map = document.ToString();
        Assert.False(IsDirect(map, sources, [TargetSchema]));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, sources, [TargetSchema], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DtdAndCancellationNeverProduceADirectProposal()
    {
        var map = "<!DOCTYPE mapsource [<!ENTITY x 'unsafe'>]>" + Map();
        Assert.False(IsDirect(map, [SourceSchema], [TargetSchema]));
        Assert.Throws<ArgumentException>(() => BizTalkSharedMapConverter.Convert(map, [SourceSchema], [TargetSchema], TestContext.Current.CancellationToken));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => BizTalkSharedMapConverter.Convert(Map().ToString(), [SourceSchema], [TargetSchema], cts.Token));
    }
}
