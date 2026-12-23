using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using Service.Mapping;

namespace Service.Tests;

public sealed class NativeMapImportTests
{
    internal const string SourceXsd = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
          <xs:element name="Order"><xs:complexType><xs:sequence>
            <xs:element name="Id" type="xs:string" />
            <xs:element name="Optional" type="xs:string" minOccurs="0" />
            <xs:element name="Item" type="xs:string" minOccurs="0" maxOccurs="unbounded" />
          </xs:sequence><xs:attribute name="code" type="xs:string" use="required" /></xs:complexType></xs:element>
        </xs:schema>
        """;
    internal const string TargetXsd = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
          <xs:element name="Result"><xs:complexType><xs:sequence>
            <xs:element name="Number" type="xs:string" />
            <xs:element name="Text" type="xs:string" minOccurs="0" />
          </xs:sequence><xs:attribute name="code" type="xs:string" use="required" /></xs:complexType></xs:element>
        </xs:schema>
        """;
    internal static string Path(string path) => "/*[local-name()='<Schema>']" + string.Concat(path.Split('/').Select(segment =>
        segment.StartsWith('@') ? "/@*[local-name()='" + segment[1..] + "']" : "/*[local-name()='" + segment + "']"));
    internal static string Map(string source = "Order/Id", string target = "Result/Number", string extra = "") => new XElement("mapsource",
        new XElement("SrcTree", new XAttribute("RootNode_Name", "Order")), new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")),
        new XElement("Pages", new XElement("Page", new XElement("Links",
            new XElement("Link", new XAttribute("LinkFrom", Path("Order/@code")), new XAttribute("LinkTo", Path("Result/@code"))),
            new XElement("Link", new XAttribute("LinkFrom", Path(source)), new XAttribute("LinkTo", Path(target)))))),
        new XElement("TreeValues", new XElement("ConstantValues", new XElement("Value", new XAttribute("Query", Path("Result/Text")), new XAttribute("value", "<&>{'quoted'}")))))
        .ToString().Replace("</mapsource>", extra + "</mapsource>", StringComparison.Ordinal);

    [Fact]
    public void WrappedPartRecordLinkedToTheTargetRoot_IsTheSameAsARootToRootLinkOnlyWhenItIsRequiredAndNotRepeating()
    {
        string Source(string occurs) => $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:source" elementFormDefault="qualified">
              <xs:element name="Wrapper"><xs:complexType><xs:sequence>
                <xs:element name="Part" {occurs}><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string target = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:target">
              <xs:element name="Result"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var map = new XElement("mapsource", new XElement("SrcTree", new XAttribute("RootNode_Name", "Wrapper")), new XElement("TrgTree", new XAttribute("RootNode_Name", "Result")),
            new XElement("Pages", new XElement("Page", new XElement("Links",
                new XElement("Link", new XAttribute("LinkFrom", Path("Wrapper/Part")), new XAttribute("LinkTo", Path("Result"))),
                new XElement("Link", new XAttribute("LinkFrom", Path("Wrapper/Part/Id")), new XAttribute("LinkTo", Path("Result/Number"))))))).ToString();

        var conversion = BizTalkNativeMapConverter.Convert(map, [Source("")], [target], TestContext.Current.CancellationToken);
        var output = XDocument.Parse(new XmlMappingEngine(conversion.MappingJson).Transform("<Wrapper xmlns='urn:source'><Part><Id>42</Id></Part></Wrapper>", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("42", output.Root!.Element("Number")!.Value);

        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(map, [Source("minOccurs=\"0\"")], [target], TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(map, [Source("maxOccurs=\"unbounded\"")], [target], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void SchemaTrees_ResolveExpandedNamesAndInheritedCardinality()
    {
        var tree = XmlSchemaInspector.Analyze([SourceXsd], TestContext.Current.CancellationToken);
        var root = Assert.Single(tree.Roots);
        Assert.Equal("urn:source:Order", root.Name);
        Assert.Equal("/n1:Order/n1:Id", root.Fields.Single(field => field.LocalPath == "/Order/Id").Path);
        Assert.True(root.Fields.Single(field => field.LocalPath == "/Order/Item").Repeating);
        Assert.False(root.Fields.Single(field => field.LocalPath == "/Order/Optional").Required);
        Assert.True(root.Fields.Single(field => field.LocalPath == "/Order/@code").Required);
        var target = Assert.Single(XmlSchemaInspector.Analyze([TargetXsd], TestContext.Current.CancellationToken).Roots);
        Assert.Equal("/n1:Result/Number", target.Fields.Single(field => field.LocalPath == "/Result/Number").Path);
    }

    [Fact]
    public void CompleteScalarMap_ProducesEditableDefinitionAndRealRuntimeOutputInSchemaOrder()
    {
        var conversion = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken);
        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(conversion.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal("tn1:Result", definition.TargetRoot);
        Assert.Equal(3, definition.Fields.Count);
        Assert.Equal("/sn1:Order/@code", definition.Fields[0].SourcePath);
        Assert.Contains(conversion.Warnings, warning => warning.Contains("No deployed policy association", StringComparison.Ordinal));
        var output = XDocument.Parse(new XmlMappingEngine(conversion.MappingJson).Transform("<Order xmlns='urn:source' code='A&amp;B'><Id>42</Id><Item>x</Item></Order>", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(XName.Get("Result", "urn:target"), output.Root!.Name);
        Assert.Equal("A&B", output.Root.Attribute("code")!.Value);
        Assert.Equal(new[] { "Number", "Text" }, output.Root.Elements().Select(element => element.Name.LocalName));
        Assert.Equal("42", output.Root.Element("Number")!.Value);
        Assert.Equal("<&>{'quoted'}", output.Root.Element("Text")!.Value);
        Assert.Equal(new XmlMappingEngine(conversion.MappingJson).Xslt, conversion.Xslt);
    }

    [Fact]
    public async Task ScalarLegacyDefinitionConvertsToSharedMapAndShapeWithEquivalentOutput()
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], token);
        var shared = XmlMappingSharedConverter.Convert(native.MappingJson, [SourceXsd], [TargetXsd], token);
        const string xml = "<Order xmlns='urn:source' code='A&amp;B'><Id>42</Id><Item>x</Item></Order>";
        var legacyOutput = XDocument.Parse(new XmlMappingEngine(native.MappingJson).Transform(xml, cancellationToken: token));
        var source = StructuredXml.Parse(xml, token);
        var mappedRows = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, source.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var shape = StructuredXmlShape.Read(shared.ShapeJson);
        var sharedOutputTree = shape.Build(mappedRows[0], token);
        var sharedOutput = XDocument.Parse(StructuredXml.Render(sharedOutputTree, token));

        Assert.Equal(legacyOutput.Root!.Name, sharedOutput.Root!.Name);
        Assert.Equal(legacyOutput.Root.Attribute("code")!.Value, sharedOutput.Root.Attribute("code")!.Value);
        Assert.Equal(legacyOutput.Root.Elements().Select(element => (element.Name, element.Value)),
            sharedOutput.Root.Elements().Select(element => (element.Name, element.Value)));
        Assert.Contains("Review-only shared-engine proposal", Assert.Single(shared.Warnings));
    }

    [Fact]
    public async Task SharedConversionPreservesNestedAnySourceRecordConditionExactOneMatchSemantics()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:gate-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Id" type="xs:string" />
                <xs:element name="Setting" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Qty" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:gate-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Envelope" minOccurs="0"><xs:complexType><xs:sequence>
                  <xs:element name="Flag" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "ss:Order",
            TargetRoot = "tt:Result",
            Namespaces = new(StringComparer.Ordinal) { ["ss"] = "urn:gate-source", ["tt"] = "urn:gate-target" },
            SourceSchemas = [sourceXsd],
            TargetSchemas = [targetXsd],
            Fields = [new() { SourcePath = "/ss:Order/ss:Id", TargetPath = "tt:Envelope/tt:Flag/tt:Value" }],
            RecordConditions =
            [
                new()
                {
                    TargetPath = "tt:Envelope/tt:Flag",
                    AnySourcePath = "/ss:Order/ss:Setting",
                    Condition = new()
                    {
                        Kind = XmlValueExpressionKind.Function,
                        Function = XmlMappingFunction.LogicalGt,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Setting/ss:Qty" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "0" }]
                    }
                }
            ]
        };
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacyJson = JsonSerializer.Serialize(legacyMap, jsonOptions);
        var legacyEngine = new XmlMappingEngine(legacyJson);
        var shared = XmlMappingSharedConverter.Convert(legacyJson, [sourceXsd], [targetXsd], token);
        var shape = StructuredXmlShape.Read(shared.ShapeJson);

        async Task<XElement> RunShared(string settings)
        {
            var input = $"<Order xmlns='urn:gate-source'><Id>1</Id>{settings}</Order>";
            var parsed = StructuredXml.Parse(input, token);
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, parsed.ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            return XDocument.Parse(StructuredXml.Render(shape.Build(rows[0], token), token)).Root!;
        }

        foreach (var (settings, written) in new[]
        {
            ("", false),
            ("<Setting><Qty>0</Qty></Setting>", false),
            ("<Setting><Qty>0</Qty></Setting><Setting><Qty>5</Qty></Setting>", true)
        })
        {
            var input = $"<Order xmlns='urn:gate-source'><Id>1</Id>{settings}</Order>";
            var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token)).Root!;
            var actual = await RunShared(settings);
            var expectedEnvelope = expected.Element(XName.Get("Envelope", "urn:gate-target"));
            var actualEnvelope = actual.Element(XName.Get("Envelope", "urn:gate-target"));
            Assert.NotNull(expectedEnvelope);
            Assert.NotNull(actualEnvelope);
            Assert.Equal(written, expectedEnvelope.Element(XName.Get("Flag", "urn:gate-target")) is not null);
            Assert.Equal(expectedEnvelope.Element(XName.Get("Flag", "urn:gate-target"))?.Element(XName.Get("Value", "urn:gate-target"))?.Value,
                actualEnvelope.Element(XName.Get("Flag", "urn:gate-target"))?.Element(XName.Get("Value", "urn:gate-target"))?.Value);
        }

        const string multipleMatches = "<Setting><Qty>1</Qty></Setting><Setting><Qty>2</Qty></Setting>";
        var legacyFailure = Assert.ThrowsAny<Exception>(() => legacyEngine.Transform(
            $"<Order xmlns='urn:gate-source'><Id>1</Id>{multipleMatches}</Order>", cancellationToken: token));
        var sharedFailure = await Assert.ThrowsAnyAsync<Exception>(async () => await RunShared(multipleMatches));
        Assert.Contains("more than one", legacyFailure.ToString(), StringComparison.Ordinal);
        Assert.Contains("more than one", sharedFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedConversionPreservesAnySourceGateOnTopLevelRepeatedTarget()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:repeat-gate-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                <xs:element name="Setting" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Qty" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:repeat-gate-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "ss:Order",
            TargetRoot = "tt:Result",
            Namespaces = new(StringComparer.Ordinal) { ["ss"] = "urn:repeat-gate-source", ["tt"] = "urn:repeat-gate-target" },
            SourceSchemas = [sourceXsd],
            TargetSchemas = [targetXsd],
            Repeats = [new() { SourcePath = "/ss:Order/ss:Item", TargetPath = "tt:Row" }],
            Fields = [new() { SourcePath = "/ss:Order/ss:Item/ss:Id", TargetPath = "tt:Row/tt:Value" }],
            RecordConditions =
            [
                new()
                {
                    TargetPath = "tt:Row",
                    AnySourcePath = "/ss:Order/ss:Setting",
                    Condition = new()
                    {
                        Kind = XmlValueExpressionKind.Function,
                        Function = XmlMappingFunction.LogicalGt,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Setting/ss:Qty" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "0" }]
                    }
                }
            ]
        };
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacyJson = JsonSerializer.Serialize(legacyMap, jsonOptions);
        var legacyEngine = new XmlMappingEngine(legacyJson);
        var shared = XmlMappingSharedConverter.Convert(legacyJson, [sourceXsd], [targetXsd], token);
        var shape = StructuredXmlShape.Read(shared.ShapeJson);

        async Task<XElement> RunShared(string settings)
        {
            var input = $"<Order xmlns='urn:repeat-gate-source'><Item><Id>A</Id></Item><Item><Id>B</Id></Item>{settings}</Order>";
            var parsed = StructuredXml.Parse(input, token);
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, parsed.ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            return XDocument.Parse(StructuredXml.Render(shape.Build(rows[0], token), token)).Root!;
        }

        foreach (var (settings, expectedValues) in new[]
        {
            ("", Array.Empty<string>()),
            ("<Setting><Qty>0</Qty></Setting>", Array.Empty<string>()),
            ("<Setting><Qty>0</Qty></Setting><Setting><Qty>5</Qty></Setting>", new[] { "A", "B" })
        })
        {
            var input = $"<Order xmlns='urn:repeat-gate-source'><Item><Id>A</Id></Item><Item><Id>B</Id></Item>{settings}</Order>";
            var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token)).Root!;
            var actual = await RunShared(settings);
            Assert.Equal(expected.Element(XName.Get("Row", "urn:repeat-gate-target"))?.Elements(XName.Get("Value", "urn:repeat-gate-target")).Select(element => element.Value),
                actual.Element(XName.Get("Row", "urn:repeat-gate-target"))?.Elements(XName.Get("Value", "urn:repeat-gate-target")).Select(element => element.Value));
            Assert.Equal(expectedValues, actual.Elements(XName.Get("Row", "urn:repeat-gate-target")).Select(row => row.Element(XName.Get("Value", "urn:repeat-gate-target"))!.Value));
        }

        const string multipleMatches = "<Setting><Qty>1</Qty></Setting><Setting><Qty>2</Qty></Setting>";
        var failure = await Assert.ThrowsAnyAsync<Exception>(async () => await RunShared(multipleMatches));
        Assert.Contains("more than one", failure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedConversionPreservesNestedAnySourceGateWithinCurrentTargetRepeat()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:nested-gate-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Id" type="xs:string" />
                  <xs:element name="Setting" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Qty" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:nested-gate-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "ss:Order",
            TargetRoot = "tt:Result",
            Namespaces = new(StringComparer.Ordinal) { ["ss"] = "urn:nested-gate-source", ["tt"] = "urn:nested-gate-target" },
            SourceSchemas = [sourceXsd],
            TargetSchemas = [targetXsd],
            Repeats = [new() { SourcePath = "/ss:Order/ss:Item", TargetPath = "tt:Row" }],
            Fields = [new() { SourcePath = "/ss:Order/ss:Item/ss:Id", TargetPath = "tt:Row/tt:Value" }],
            RecordConditions =
            [
                new()
                {
                    TargetPath = "tt:Row",
                    AnySourcePath = "/ss:Order/ss:Item/ss:Setting",
                    Condition = new()
                    {
                        Kind = XmlValueExpressionKind.Function,
                        Function = XmlMappingFunction.LogicalGt,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Item/ss:Setting/ss:Qty" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "0" }]
                    }
                }
            ]
        };
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacyJson = JsonSerializer.Serialize(legacyMap, jsonOptions);
        var legacyEngine = new XmlMappingEngine(legacyJson);
        var shared = XmlMappingSharedConverter.Convert(legacyJson, [sourceXsd], [targetXsd], token);
        var shape = StructuredXmlShape.Read(shared.ShapeJson);

        async Task<XElement> RunShared(string items)
        {
            var parsed = StructuredXml.Parse($"<Order xmlns='urn:nested-gate-source'>{items}</Order>", token);
            var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, parsed.ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
            return XDocument.Parse(StructuredXml.Render(shape.Build(rows[0], token), token)).Root!;
        }

        var items = "<Item><Id>A</Id><Setting><Qty>0</Qty></Setting></Item><Item><Id>B</Id><Setting><Qty>5</Qty></Setting></Item>";
        var expected = XDocument.Parse(legacyEngine.Transform($"<Order xmlns='urn:nested-gate-source'>{items}</Order>", cancellationToken: token)).Root!;
        var actual = await RunShared(items);
        Assert.Equal(["B"], expected.Elements(XName.Get("Row", "urn:nested-gate-target")).Select(row => row.Element(XName.Get("Value", "urn:nested-gate-target"))!.Value));
        Assert.Equal(expected.Elements(XName.Get("Row", "urn:nested-gate-target")).Select(row => row.Element(XName.Get("Value", "urn:nested-gate-target"))!.Value),
            actual.Elements(XName.Get("Row", "urn:nested-gate-target")).Select(row => row.Element(XName.Get("Value", "urn:nested-gate-target"))!.Value));

        const string multipleMatches = "<Item><Id>C</Id><Setting><Qty>1</Qty></Setting><Setting><Qty>2</Qty></Setting></Item>";
        var legacyFailure = Assert.ThrowsAny<Exception>(() => legacyEngine.Transform($"<Order xmlns='urn:nested-gate-source'>{multipleMatches}</Order>", cancellationToken: token));
        var sharedFailure = await Assert.ThrowsAnyAsync<Exception>(async () => await RunShared(multipleMatches));
        Assert.Contains("more than one", legacyFailure.ToString(), StringComparison.Ordinal);
        Assert.Contains("more than one", sharedFailure.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedConversionPreservesNestedRecordConditionsInsideCurrentRepeat()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:nested-record-gate-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Id" type="xs:string" /><xs:element name="Active" type="xs:string" />
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:nested-record-gate-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Row" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Value" type="xs:string" /><xs:element name="Meta" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "ss:Order",
            TargetRoot = "tt:Result",
            Namespaces = new(StringComparer.Ordinal) { ["ss"] = "urn:nested-record-gate-source", ["tt"] = "urn:nested-record-gate-target" },
            SourceSchemas = [sourceXsd],
            TargetSchemas = [targetXsd],
            Repeats = [new() { SourcePath = "/ss:Order/ss:Item", TargetPath = "tt:Row" }],
            Fields =
            [
                new() { SourcePath = "/ss:Order/ss:Item/ss:Id", TargetPath = "tt:Row/tt:Value" },
                new() { SourcePath = "/ss:Order/ss:Item/ss:Active", TargetPath = "tt:Row/tt:Meta/tt:Value" }
            ],
            RecordConditions =
            [
                new()
                {
                    TargetPath = "tt:Row/tt:Meta",
                    Condition = new()
                    {
                        Kind = XmlValueExpressionKind.Function,
                        Function = XmlMappingFunction.LogicalEq,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Item/ss:Active" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "1" }]
                    }
                }
            ]
        };
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacyJson = JsonSerializer.Serialize(legacyMap, jsonOptions);
        var legacyEngine = new XmlMappingEngine(legacyJson);
        var shared = XmlMappingSharedConverter.Convert(legacyJson, [sourceXsd], [targetXsd], token);
        var input = "<Order xmlns='urn:nested-record-gate-source'><Item><Id>A</Id><Active>0</Active></Item><Item><Id>B</Id><Active>1</Active></Item></Order>";
        var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token)).Root!;
        var parsed = StructuredXml.Parse(input, token);
        var rows = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, parsed.ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray();
        var shape = StructuredXmlShape.Read(shared.ShapeJson);
        var actual = XDocument.Parse(StructuredXml.Render(shape.Build(rows[0], token), token)).Root!;
        var expectedRows = expected.Elements(XName.Get("Row", "urn:nested-record-gate-target")).ToArray();
        var actualRows = actual.Elements(XName.Get("Row", "urn:nested-record-gate-target")).ToArray();
        Assert.Equal(["A", "B"], expectedRows.Select(row => row.Element(XName.Get("Value", "urn:nested-record-gate-target"))!.Value));
        Assert.Equal(expectedRows.Select(row => row.Element(XName.Get("Meta", "urn:nested-record-gate-target"))?.Element(XName.Get("Value", "urn:nested-record-gate-target"))?.Value),
            actualRows.Select(row => row.Element(XName.Get("Meta", "urn:nested-record-gate-target"))?.Element(XName.Get("Value", "urn:nested-record-gate-target"))?.Value));
        Assert.Equal([null, "1"], actualRows.Select(row => row.Element(XName.Get("Meta", "urn:nested-record-gate-target"))?.Element(XName.Get("Value", "urn:nested-record-gate-target"))?.Value));
    }

    [Fact]
    public async Task SharedConversionPreservesOmitAndDefaultForMissingOptionalSources()
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], token);
        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(native.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var sourcePrefix = definition.Namespaces.Single(entry => entry.Value == "urn:source").Key;
        var targetPrefix = definition.Namespaces.Single(entry => entry.Value == "urn:target").Key;
        var cases = new[]
        {
            new XmlFieldMappingDefinition { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Optional", TargetPath = "Text", MissingValueBehavior = MissingXmlValueBehavior.Omit },
            new XmlFieldMappingDefinition { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Optional", TargetPath = "Text", MissingValueBehavior = MissingXmlValueBehavior.Default, DefaultValue = "fallback" }
        };
        foreach (var field in cases)
        {
            var legacyMap = JsonSerializer.Serialize(definition with { Fields = [field] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var shared = XmlMappingSharedConverter.Convert(legacyMap, [SourceXsd], [TargetXsd], token);
            var legacyEngine = new XmlMappingEngine(legacyMap);
            foreach (var suffix in new[] { "", "<Optional>present</Optional>" })
            {
                var input = $"<Order xmlns='urn:source' code='x'><Id>1</Id>{suffix}</Order>";
                var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token));
                var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
                    ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
                var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
                Assert.Equal(expected.Root!.Element(XName.Get("Text", "urn:target"))?.Value, actual.Root!.Element(XName.Get("Text", "urn:target"))?.Value);
            }
        }
    }

    [Fact]
    public async Task SharedConversionPreservesNestedRepeatsAndRecordGrouping()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:nested-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Batch" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Name" type="xs:string" /><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string" /><xs:element name="SubItem" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Inner" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Amount" type="xs:decimal" /></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element>
                </xs:sequence></xs:complexType></xs:element>
                <xs:element name="Audit" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Amount" type="xs:decimal" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:nested-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Batch" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Name" type="xs:string" minOccurs="0" /><xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Code" type="xs:string" minOccurs="0" /><xs:element name="Position" type="xs:string" minOccurs="0" /><xs:element name="ParentPosition" type="xs:string" minOccurs="0" /><xs:element name="ParentName" type="xs:string" minOccurs="0" /><xs:element name="ParentNameCount" type="xs:string" minOccurs="0" /><xs:element name="AuditCount" type="xs:string" minOccurs="0" /><xs:element name="AuditSum" type="xs:string" minOccurs="0" /><xs:element name="AuditIndexed" type="xs:string" minOccurs="0" /><xs:element name="Count" type="xs:string" minOccurs="0" /><xs:element name="Sum" type="xs:string" minOccurs="0" /><xs:element name="Indexed" type="xs:string" minOccurs="0" /><xs:element name="FilteredSum" type="xs:string" minOccurs="0" /><xs:element name="Empty" type="xs:string" minOccurs="0" /></xs:sequence></xs:complexType></xs:element>
                </xs:sequence></xs:complexType></xs:element>
                <xs:element name="BatchNames" type="xs:string" minOccurs="0" />
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "ss:Order",
            TargetRoot = "tt:Result",
            Namespaces = new(StringComparer.Ordinal) { ["ss"] = "urn:nested-source", ["tt"] = "urn:nested-target" },
            Repeats =
            [
                new() { SourcePath = "/ss:Order/ss:Batch/ss:Item", TargetPath = "tt:Batch/tt:Item" },
                new() { SourcePath = "/ss:Order/ss:Batch", TargetPath = "tt:Batch" }
            ],
            CustomFunctions =
            [
                new() { Name = "AppendMark", Parameters = [new() { Name = "value" }],
                    Body = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.StringConcat,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "value" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "!" }] } },
                new() { Name = "CountRecords", Parameters = [new() { Name = "records" }],
                    Body = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordCount,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "records" }] } },
                new() { Name = "RecordPositionOf", Parameters = [new() { Name = "record" }],
                    Body = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordPosition,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "record" }] } },
                new() { Name = "SumRecords", Parameters = [new() { Name = "records" }, new() { Name = "values" }],
                    Body = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.CumulativeSum,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "records" }, new() { Kind = XmlValueExpressionKind.Parameter, Name = "values" }] } },
                new() { Name = "SelectIndexed", Parameters = [new() { Name = "value" }, new() { Name = "level" }, new() { Name = "position" }],
                    Body = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.IndexValue,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "value" }, new() { Kind = XmlValueExpressionKind.Parameter, Name = "level" },
                            new() { Kind = XmlValueExpressionKind.Parameter, Name = "position" }] } }
            ],
            OutputContainers = ["tt:Batch/tt:Item/tt:Empty"],
            RecordConditions =
            [
                new() { TargetPath = "tt:Batch/tt:Item", Condition = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.LogicalEq,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Custom, Name = "RecordPositionOf",
                        Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item" }] },
                        new() { Kind = XmlValueExpressionKind.Constant, Constant = "2" }] } }
            ],
            Fields =
            [
                new() { SourcePath = "/ss:Order/ss:Batch/ss:Name", TargetPath = "tt:Batch/tt:Name", MissingValueBehavior = MissingXmlValueBehavior.Omit },
                new() { TargetPath = "tt:Batch/tt:Item/tt:Code", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "AppendMark",
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:Id" }] } },
                new()
                {
                    TargetPath = "tt:Batch/tt:Item/tt:Position",
                    Expression = new()
                    {
                        Kind = XmlValueExpressionKind.Function,
                        Function = XmlMappingFunction.RecordPosition,
                        Arguments =
                        [
                            new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item" }
                        ]
                    }
                },
                new() { TargetPath = "tt:Batch/tt:Item/tt:ParentPosition", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "RecordPositionOf",
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:ParentName", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.StringUpperCase, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Name" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:ParentNameCount", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.RecordCount, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Name" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:AuditCount", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "CountRecords",
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Audit" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:AuditSum", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "SumRecords",
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Audit" },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Audit/ss:Amount" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:AuditIndexed", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "SelectIndexed",
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Audit/ss:Amount" },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Audit" },
                        new() { Kind = XmlValueExpressionKind.Constant, Constant = "2" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:Count", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.RecordCount, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:Sum", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.CumulativeSum, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner" },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner/ss:Amount" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:Indexed", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.IndexValue, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner/ss:Amount" },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem" },
                        new() { Kind = XmlValueExpressionKind.Constant, Constant = "2" },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner" },
                        new() { Kind = XmlValueExpressionKind.Constant, Constant = "1" }] } },
                new() { TargetPath = "tt:Batch/tt:Item/tt:FilteredSum", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.CumulativeSum, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner" },
                        new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.LogicalEq, Arguments =
                            [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner/ss:Amount" },
                                new() { Kind = XmlValueExpressionKind.Constant, Constant = "5" }] },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item/ss:SubItem/ss:Inner/ss:Amount" }] } },
                new() { TargetPath = "tt:BatchNames", Expression = new() { Kind = XmlValueExpressionKind.Function,
                    Function = XmlMappingFunction.CumulativeConcat, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch" },
                        new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Name" }] } }
            ],
            ValidateSource = false,
            ValidateTarget = false
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string input = "<Order xmlns='urn:nested-source'><Batch><Name>first</Name><Item><Id>1</Id><SubItem><Inner><Amount>3</Amount></Inner></SubItem></Item><Item><Id>2</Id><SubItem><Inner><Amount>4</Amount></Inner><Inner><Amount>5</Amount></Inner></SubItem><SubItem><Inner><Amount>6</Amount></Inner></SubItem></Item></Batch><Batch><Name>second</Name></Batch><Audit><Amount>3</Amount></Audit><Audit><Amount>4</Amount></Audit></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(legacyMap).Transform(input, cancellationToken: token));
        var shared = XmlMappingSharedConverter.Convert(legacyMap, [sourceXsd], [targetXsd], token);
        var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
        var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
        Assert.True(XNode.DeepEquals(expected, actual));

        var nestedDefinition = JsonSerializer.Deserialize<XmlMappingDefinition>(legacyMap, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var selfCountJson = JsonSerializer.Serialize(nestedDefinition with { Fields = [new() { TargetPath = "tt:Batch/tt:Item/tt:Count",
            Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordCount,
                Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/ss:Order/ss:Batch/ss:Item" }] } }] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("RecordCount source", Assert.Throws<ArgumentException>(() =>
            XmlMappingSharedConverter.Convert(selfCountJson, [sourceXsd], [targetXsd], token)).Message);
    }

    [Fact]
    public async Task SharedConversionPreservesIndependentTopLevelRepeatsAndTargetOrder()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:multi-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                <xs:element name="Charge" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Amount" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:multi-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Charge" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                <xs:element name="Entry" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Code" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
                <xs:element name="Status" type="xs:string" minOccurs="0" />
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "ss:Order",
            TargetRoot = "tt:Result",
            Namespaces = new(StringComparer.Ordinal) { ["ss"] = "urn:multi-source", ["tt"] = "urn:multi-target" },
            Repeats =
            [
                new() { SourcePath = "/ss:Order/ss:Item", TargetPath = "tt:Entry" },
                new() { SourcePath = "/ss:Order/ss:Charge", TargetPath = "tt:Charge" }
            ],
            Fields =
            [
                new() { SourcePath = "/ss:Order/ss:Charge/ss:Amount", TargetPath = "tt:Charge/tt:Value", MissingValueBehavior = MissingXmlValueBehavior.Omit },
                new() { SourcePath = "/ss:Order/ss:Item/ss:Id", TargetPath = "tt:Entry/tt:Code", MissingValueBehavior = MissingXmlValueBehavior.Omit },
                new() { TargetPath = "tt:Status", Constant = "ready" }
            ],
            ValidateSource = false,
            ValidateTarget = false
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        const string input = "<Order xmlns='urn:multi-source'><Item><Id>one</Id></Item><Item><Id>two</Id></Item><Charge><Amount>3</Amount></Charge></Order>";
        var shared = XmlMappingSharedConverter.Convert(legacyMap, [sourceXsd], [targetXsd], token);
        var expected = XDocument.Parse(new XmlMappingEngine(legacyMap).Transform(input, cancellationToken: token));
        var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
            ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
        var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
        Assert.True(XNode.DeepEquals(expected, actual));
    }

    [Fact]
    public async Task SharedConversionPreservesExplicitEmptyOutputContainers()
    {
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:container-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Meta" minOccurs="0"><xs:complexType><xs:sequence>
                  <xs:element name="Value" type="xs:string" minOccurs="0" /><xs:element name="Empty" type="xs:string" minOccurs="0" />
                </xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var definition = new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "sn1:Order",
            TargetRoot = "tn1:Result",
            Namespaces = new(StringComparer.Ordinal) { ["sn1"] = "urn:source", ["tn1"] = "urn:container-target" },
            OutputContainers = ["tn1:Meta", "tn1:Meta/tn1:Empty"],
            Fields = [new() { TargetPath = "tn1:Meta/tn1:Value", Constant = "kept" }],
            ValidateSource = false,
            ValidateTarget = false
        };
        var legacyMap = JsonSerializer.Serialize(definition, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var shared = XmlMappingSharedConverter.Convert(legacyMap, [SourceXsd], [targetXsd], token);
        const string input = "<Order xmlns='urn:source' code='x'><Id>1</Id></Order>";
        var expected = XDocument.Parse(new XmlMappingEngine(legacyMap).Transform(input, cancellationToken: token));
        var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token))!.AsArray()[0];
        var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
        Assert.True(XNode.DeepEquals(expected, actual));

        var containersOnly = JsonSerializer.Serialize(definition with { Fields = [], OutputContainers = ["tn1:Meta/tn1:Empty"] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var emptyShared = XmlMappingSharedConverter.Convert(containersOnly, [SourceXsd], [targetXsd], token);
        var emptyMapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(emptyShared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token))!.AsArray()[0];
        var emptyActual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(emptyShared.ShapeJson).Build(emptyMapped, token), token));
        var emptyExpected = XDocument.Parse(new XmlMappingEngine(containersOnly).Transform(input, cancellationToken: token));
        Assert.True(XNode.DeepEquals(emptyExpected, emptyActual));
    }

    [Fact]
    public async Task SharedConversionPreservesSingleTopLevelRecordRepeat()
    {
        const string sourceXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:repeat-source" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Id" type="xs:string" /><xs:element name="Optional" type="xs:string" minOccurs="0" />
                </xs:sequence><xs:attribute name="kind" type="xs:string" /></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        const string targetXsd = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:repeat-target" elementFormDefault="qualified">
              <xs:element name="Result"><xs:complexType><xs:sequence>
                <xs:element name="Entry" minOccurs="0" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Code" type="xs:string" /><xs:element name="Note" type="xs:string" minOccurs="0" />
                  <xs:element name="Calculated" type="xs:string" minOccurs="0" />
                  <xs:element name="Extra" minOccurs="0"><xs:complexType><xs:sequence><xs:element name="Empty" type="xs:string" minOccurs="0" /></xs:sequence></xs:complexType></xs:element>
                </xs:sequence><xs:attribute name="category" type="xs:string" /></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var token = TestContext.Current.CancellationToken;
        var legacyMap = JsonSerializer.Serialize(new XmlMappingDefinition
        {
            Version = 2,
            SourceRoot = "sn1:Order",
            TargetRoot = "tn1:Result",
            Namespaces = new(StringComparer.Ordinal) { ["sn1"] = "urn:repeat-source", ["tn1"] = "urn:repeat-target" },
            Repeats = [new() { SourcePath = "/sn1:Order/sn1:Item", TargetPath = "tn1:Entry" }],
            RecordConditions = [new() { TargetPath = "tn1:Entry", Condition = new() { Kind = XmlValueExpressionKind.Function,
                Function = XmlMappingFunction.LogicalExistence, Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/sn1:Order/sn1:Item/sn1:Optional" }] } }],
            OutputContainers = ["tn1:Entry/tn1:Extra/tn1:Empty"],
            Fields =
            [
                new() { SourcePath = "/sn1:Order/sn1:Item/sn1:Id", TargetPath = "tn1:Entry/tn1:Code", MissingValueBehavior = MissingXmlValueBehavior.Omit },
                new() { SourcePath = "/sn1:Order/sn1:Item/sn1:Optional", TargetPath = "tn1:Entry/tn1:Note", MissingValueBehavior = MissingXmlValueBehavior.Omit },
                new() { SourcePath = "/sn1:Order/sn1:Item/@kind", TargetPath = "tn1:Entry/@category", MissingValueBehavior = MissingXmlValueBehavior.Omit },
                new() { TargetPath = "tn1:Entry/tn1:Calculated", Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.StringConcat,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/sn1:Order/sn1:Item/sn1:Id" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "!" }] },
                    Condition = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.LogicalEq,
                        Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/sn1:Order/sn1:Item/sn1:Id" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "1" }] } }
            ],
            ValidateSource = false,
            ValidateTarget = false
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var shared = XmlMappingSharedConverter.Convert(legacyMap, [sourceXsd], [targetXsd], token);
        var legacyEngine = new XmlMappingEngine(legacyMap);
        foreach (var items in new[] { "", "<Item kind='a'><Id>1</Id></Item><Item kind='b'><Id>2</Id><Optional>note</Optional></Item>" })
        {
            var input = $"<Order xmlns='urn:repeat-source'>{items}</Order>";
            var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token));
            var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
            var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
            Assert.True(XNode.DeepEquals(expected, actual));
            Assert.Equal(expected.Root!.Elements().Select(element => (element.Name, element.Value, Category: (string?)element.Attribute("category"))),
                actual.Root!.Elements().Select(element => (element.Name, element.Value, Category: (string?)element.Attribute("category"))));
        }

        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(legacyMap, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var crossRecord = JsonSerializer.Serialize(definition with { Fields = [new() { TargetPath = "tn1:Entry/tn1:Calculated",
            Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.StringConcat,
                Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/sn1:Order/sn1:Item/sn1:Id" },
                    new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/sn1:Order" }] } }] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("across multiple repeat scopes", Assert.Throws<ArgumentException>(() => XmlMappingSharedConverter.Convert(crossRecord, [sourceXsd], [targetXsd], token)).Message);
        var recordPosition = JsonSerializer.Serialize(definition with { Fields = [new() { TargetPath = "tn1:Entry/tn1:Calculated",
            Expression = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.RecordPosition,
                Arguments = [new() { Kind = XmlValueExpressionKind.Source, SourcePath = "/sn1:Order/sn1:Item" }] } }] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var positionedMap = XmlMappingSharedConverter.Convert(recordPosition, [sourceXsd], [targetXsd], token);
        Assert.Contains("RecordPosition", positionedMap.MappingJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SharedConversionPreservesLegacyStringOperationChains()
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], token);
        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(native.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var sourcePrefix = definition.Namespaces.Single(entry => entry.Value == "urn:source").Key;
        var operations = new Mulse.CompatibilityPack.Mapping.XmlStringOperation[][]
        {
            [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.NormalizeWhitespace }],
            [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.UppercaseAscii }],
            [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.LowercaseAscii }],
            [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Prefix, Argument = "<&>" }],
            [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Suffix, Argument = "<&>" }],
            [new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.NormalizeWhitespace },
                new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.UppercaseAscii },
                new() { Kind = Mulse.CompatibilityPack.Mapping.XmlStringOperationKind.Suffix, Argument = "!" }]
        };
        const string input = "<Order xmlns='urn:source' code='x'><Id>  abZ é ß \t x  </Id></Order>";
        foreach (var chain in operations)
        {
            var legacyMap = JsonSerializer.Serialize(definition with { Version = 2, Fields = [new()
                { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Id", TargetPath = "Text", MissingValueBehavior = MissingXmlValueBehavior.Omit, Operations = chain }] },
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var shared = XmlMappingSharedConverter.Convert(legacyMap, [SourceXsd], [TargetXsd], token);
            var expected = XDocument.Parse(new XmlMappingEngine(legacyMap).Transform(input, cancellationToken: token));
            var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
            var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
            Assert.Equal(expected.Root!.Element("Text")!.Value, actual.Root!.Element("Text")!.Value);
        }
    }

    [Fact]
    public async Task SharedConversionPreservesFormulaTreesCustomFunctionsAndOutputConditions()
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], token);
        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(native.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var sourcePrefix = definition.Namespaces.Single(entry => entry.Value == "urn:source").Key;
        var source = new XmlValueExpression { Kind = XmlValueExpressionKind.Source, SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Id" };
        var condition = new XmlValueExpression { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.LogicalEq,
            Arguments = [source, new() { Kind = XmlValueExpressionKind.Constant, Constant = "42" }] };
        var legacyMap = JsonSerializer.Serialize(definition with
        {
            Version = 2,
            Fields =
            [
                new() { TargetPath = "Text", Expression = new() { Kind = XmlValueExpressionKind.Custom, Name = "AppendMark", Arguments = [source] }, Condition = condition },
                new() { TargetPath = "Number", Expression = new() { Kind = XmlValueExpressionKind.Constant, Constant = "conditioned" }, Condition = condition }
            ],
            CustomFunctions = [new() { Name = "AppendMark", Description = "Append a visible marker", Parameters = [new() { Name = "value" }],
                Body = new() { Kind = XmlValueExpressionKind.Function, Function = XmlMappingFunction.StringConcat,
                    Arguments = [new() { Kind = XmlValueExpressionKind.Parameter, Name = "value" }, new() { Kind = XmlValueExpressionKind.Constant, Constant = "!" }] } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var shared = XmlMappingSharedConverter.Convert(legacyMap, [SourceXsd], [TargetXsd], token);
        var legacyEngine = new XmlMappingEngine(legacyMap);
        foreach (var value in new[] { "42", "1" })
        {
            var input = $"<Order xmlns='urn:source' code='x'><Id>{value}</Id></Order>";
            var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token));
            var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
                ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
            var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
            Assert.Equal(expected.Root!.Elements().Select(element => (element.Name, element.Value)),
                actual.Root!.Elements().Select(element => (element.Name, element.Value)));
        }
    }

    [Fact]
    public async Task SharedConversionPreservesFirstOccurrenceOverRepeatingScalarSources()
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], token);
        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(native.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var sourcePrefix = definition.Namespaces.Single(entry => entry.Value == "urn:source").Key;
        var policies = new[]
        {
            new XmlFieldMappingDefinition { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Item", TargetPath = "Text", FirstOccurrence = true, MissingValueBehavior = MissingXmlValueBehavior.Omit },
            new XmlFieldMappingDefinition { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Item", TargetPath = "Text", FirstOccurrence = true, MissingValueBehavior = MissingXmlValueBehavior.Default, DefaultValue = "fallback" }
        };
        foreach (var field in policies)
        {
            var legacyMap = JsonSerializer.Serialize(definition with { Fields = [field] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var shared = XmlMappingSharedConverter.Convert(legacyMap, [SourceXsd], [TargetXsd], token);
            var legacyEngine = new XmlMappingEngine(legacyMap);
            foreach (var suffix in new[] { "", "<Item>first</Item><Item>second</Item>" })
            {
                var input = $"<Order xmlns='urn:source' code='x'><Id>1</Id>{suffix}</Order>";
                var expected = XDocument.Parse(legacyEngine.Transform(input, cancellationToken: token));
                var mapped = JsonNode.Parse(await ParsedDataMapping.MapAsync(shared.MappingJson, StructuredXml.Parse(input, token).ToJsonString(), "Json", token,
                    ParsedDataMappingTests.TransformInvoker(), ParsedDataMappingTests.Context))!.AsArray()[0];
                var actual = XDocument.Parse(StructuredXml.Render(StructuredXmlShape.Read(shared.ShapeJson).Build(mapped, token), token));
                Assert.Equal(expected.Root!.Element("Text")?.Value, actual.Root!.Element("Text")?.Value);
            }
        }
    }

    [Fact]
    public void SharedConversionRejectsRepeatsAndFormulasWithoutProducingPartialArtifacts()
    {
        var token = TestContext.Current.CancellationToken;
        var native = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], token);
        var definition = JsonSerializer.Deserialize<XmlMappingDefinition>(native.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var sourcePrefix = definition.Namespaces.Single(entry => entry.Value == "urn:source").Key;
        var targetPrefix = definition.Namespaces.Single(entry => entry.Value == "urn:target").Key;
        var repeating = JsonSerializer.Serialize(definition with { Repeats =
            [new() { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Item", TargetPath = $"{targetPrefix}:Item" },
                new() { SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Item", TargetPath = $"{targetPrefix}:Other" }] },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Throws<ArgumentException>(() => XmlMappingSharedConverter.Convert(repeating, [SourceXsd], [TargetXsd], token));
        var formula = JsonSerializer.Serialize(definition with { Fields = [new() { TargetPath = "Number", Expression = new()
            { Kind = XmlValueExpressionKind.Source, SourcePath = $"/{sourcePrefix}:Order/{sourcePrefix}:Unknown" } }] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Contains("formula source", Assert.Throws<ArgumentException>(() => XmlMappingSharedConverter.Convert(formula, [SourceXsd], [TargetXsd], token)).Message);
    }

    [Fact]
    public void OptionalSourceToOptionalTarget_UsesVersion2PresenceCondition()
    {
        var document = XDocument.Parse(Map("Order/Optional", "Result/Text"));
        document.Descendants("ConstantValues").Single().Remove();
        document.Descendants("Links").Single().Add(new XElement("Link",
            new XAttribute("LinkFrom", Path("Order/Id")), new XAttribute("LinkTo", Path("Result/Number"))));
        var conversion = BizTalkNativeMapConverter.Convert(document.ToString(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken);
        var map = JsonSerializer.Deserialize<XmlMappingDefinition>(conversion.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(2, map.Version);
        Assert.Equal(MissingXmlValueBehavior.Omit, map.Fields.Single(field => field.TargetPath == "Text").MissingValueBehavior);
        var engine = new XmlMappingEngine(conversion.MappingJson);
        var missing = XDocument.Parse(engine.Transform("<Order xmlns='urn:source' code='x'><Id>1</Id></Order>", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Null(missing.Root!.Element("Text"));
        var present = XDocument.Parse(engine.Transform("<Order xmlns='urn:source' code='x'><Id>1</Id><Optional/></Order>", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("", present.Root!.Element("Text")!.Value);
    }

    [Theory]
    [InlineData("Order/Item")]
    [InlineData("Order")]
    [InlineData("Missing/Id")]
    public void UnsupportedSourceCardinalityOrStructure_RejectsWholeProposal(string source)
        => Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(Map(source), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));

    private static string WithPartWrapper(string map, string inputPart, string outputPart)
    {
        var document = XDocument.Parse(map);
        foreach (var attribute in document.Descendants().Attributes().Where(attribute => attribute.Name.LocalName is "LinkFrom" or "LinkTo" or "Query").ToArray())
            attribute.Value = attribute.Value
                .Replace("/*[local-name()='Order']", "/*[local-name()='Root']/*[local-name()='" + inputPart + "']/*[local-name()='Order']", StringComparison.Ordinal)
                .Replace("/*[local-name()='Result']", "/*[local-name()='Root']/*[local-name()='" + outputPart + "']/*[local-name()='Result']", StringComparison.Ordinal);
        return document.ToString();
    }

    [Fact]
    public void SinglePartWrapperPaths_ResolveLikePlainPaths()
    {
        var plain = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken);
        var wrapped = BizTalkNativeMapConverter.Convert(WithPartWrapper(Map(), "InputMessagePart_0", "OutputMessagePart_0"), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken);
        Assert.Equal(plain.MappingJson, wrapped.MappingJson);
    }

    [Fact]
    public void WrapperPathsForOtherParts_AreStillRefused()
        => Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(WithPartWrapper(Map(), "InputMessagePart_1", "OutputMessagePart_0"), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));

    [Fact]
    public void OptionalSourceToRequiredTarget_OmitsLikeBizTalkAndWarns()
    {
        var conversion = BizTalkNativeMapConverter.Convert(Map("Order/Optional"), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken);
        Assert.Contains(conversion.Warnings, warning => warning.Contains("optional source", StringComparison.Ordinal));
        var engine = new XmlMappingEngine(conversion.MappingJson);
        Assert.Null(XDocument.Parse(engine.Transform("<Order xmlns='urn:source' code='x'><Id>1</Id></Order>", cancellationToken: TestContext.Current.CancellationToken)).Root!.Element("Number"));
    }

    [Fact]
    public void RequiredSourceMissingAtRuntime_EmitsEmptyTargetLikeBizTalk_AndMapIsNotXsdValidated()
    {
        var conversion = BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken);
        var map = JsonSerializer.Deserialize<XmlMappingDefinition>(conversion.MappingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.False(map.ValidateSource);
        Assert.False(map.ValidateTarget);
        var engine = new XmlMappingEngine(conversion.MappingJson);
        var output = XDocument.Parse(engine.Transform("<Order xmlns='urn:source' code='x'/>", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("", output.Root!.Element("Number")!.Value);
    }

    [Theory]
    [InlineData("<Functoids><Functoid Functoid-FID='260'/></Functoids>")]
    [InlineData("<Script>not executed</Script>")]
    [InlineData("<FutureConstruct />")]
    public void UnknownOrExecutableConstructs_AreNotSilentlyDropped(string extra)
        => Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(Map(extra: extra), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));

    [Theory]
    [InlineData("CopyPIs", "Yes")]
    [InlineData("method", "text")]
    [InlineData("CustomXsltPath", "file:///not-read")]
    [InlineData("OmitXmlDeclaration", "No")]
    public void UnsupportedMapSettings_RejectProposal(string name, string value)
    {
        var document = XDocument.Parse(Map());
        document.Root!.SetAttributeValue(name, value);
        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(document.ToString(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));
    }

    [Fact]
    public void DuplicateMissingAndStructuredTargets_AreNotAccepted()
    {
        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(Map(target: "Result"), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));
        var document = XDocument.Parse(Map());
        document.Descendants("Links").Single().Add(new XElement(document.Descendants("Link").Last()));
        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(document.ToString(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));
        document = XDocument.Parse(Map());
        document.Descendants("Link").Last().Remove();
        Assert.Contains(BizTalkNativeMapConverter.Convert(document.ToString(), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken).Warnings, warning => warning.Contains("required target element(s) have no link", StringComparison.Ordinal));
    }

    [Fact]
    public void ImportedSchemas_AreResolvedOnlyFromSuppliedText()
    {
        const string wrapper = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:s="urn:source">
              <xs:import namespace="urn:source" schemaLocation="https://invalid.example/not-loaded.xsd" />
              <xs:element name="Wrapper"><xs:complexType><xs:sequence><xs:element ref="s:Order" /></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var tree = XmlSchemaInspector.Analyze([wrapper, SourceXsd], TestContext.Current.CancellationToken);
        Assert.Contains(tree.Roots, root => root.Fields.Any(field => field.LocalPath == "/Wrapper/Order/Id"));
        Assert.Contains("Supply the imported XSD", Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze([wrapper], TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void RecursiveChoiceAndWildcardSchemas_AreVisibleButNotAcceptedAsNativeTargetMaps()
    {
        const string schema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xs:complexType name="Node"><xs:sequence><xs:element name="Next" type="Node" minOccurs="0" /></xs:sequence></xs:complexType>
              <xs:element name="Result"><xs:complexType><xs:choice><xs:element name="Child" type="Node" /><xs:any namespace="##other" /></xs:choice></xs:complexType></xs:element>
            </xs:schema>
            """;
        var tree = XmlSchemaInspector.Analyze([schema], TestContext.Current.CancellationToken);
        Assert.Contains(tree.Roots.Single().Fields, field => field.UnsupportedReason?.Contains("Recursive", StringComparison.Ordinal) == true);
        Assert.Contains(tree.Roots.Single().Fields, field => field.UnsupportedReason?.Contains("Choice", StringComparison.Ordinal) == true);
        Assert.Contains(tree.Roots.Single().Fields, field => field.UnsupportedReason?.Contains("Wildcard", StringComparison.Ordinal) == true);
        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [schema], TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("<!DOCTYPE x SYSTEM 'file:///not-read'><x/>")]
    [InlineData("<broken>")]
    [InlineData("<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:include schemaLocation='file:///not-read'/></xs:schema>")]
    public void InvalidOrExternalSchemaInput_IsRejected(string text)
        => Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze([text], TestContext.Current.CancellationToken));

    [Theory]
    [InlineData(32)]
    [InlineData(33)]
    public void CompiledSchemaTree_DepthLimitIsExactly32Levels(int depth)
    {
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        var schema = new XElement(xs + "schema", new XAttribute(XNamespace.Xmlns + "xs", xs),
            new XElement(xs + "element", new XAttribute("name", "Root"), new XAttribute("type", "T0")));
        for (var index = 0; index < depth - 1; index++)
            schema.Add(new XElement(xs + "complexType", new XAttribute("name", "T" + index), new XElement(xs + "sequence",
                new XElement(xs + "element", new XAttribute("name", "Child"), new XAttribute("type", index == depth - 2 ? "xs:string" : "T" + (index + 1))))));
        if (depth == 32) Assert.Equal(32, XmlSchemaInspector.Analyze([schema.ToString()], TestContext.Current.CancellationToken).Roots.Single().Fields.Count);
        else Assert.Contains("32-level", Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze([schema.ToString()], TestContext.Current.CancellationToken)).Message);
    }

    [Fact]
    public void SchemaAndMapLimitsAndCancellation_AreEnforced()
    {
        Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze([], TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze(Enumerable.Repeat(SourceXsd, 17).ToArray(), TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze([new string('x', 1_000_001)], TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => XmlSchemaInspector.Analyze([string.Concat(Enumerable.Repeat("<x>", 70)) + string.Concat(Enumerable.Repeat("</x>", 70))], TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => BizTalkNativeMapConverter.Convert(new string('x', 1_000_001), [SourceXsd], [TargetXsd], TestContext.Current.CancellationToken));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => XmlSchemaInspector.Analyze([SourceXsd], cancelled.Token));
        Assert.Throws<OperationCanceledException>(() => BizTalkNativeMapConverter.Convert(Map(), [SourceXsd], [TargetXsd], cancelled.Token));
    }
}
