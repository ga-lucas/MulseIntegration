using System.Text.Json;
using Mulse.Modules.Mapping;
using Mulse.Ui.Models;
using Service.Mapping;

namespace Service.Tests;

public sealed class StructuredXmlSchemaHintsTests
{
    [Fact]
    public void SourceSchemaPathsUseRuntimeExpandedNamesAndExcludeUnsupportedWildcards()
    {
        const string schema = """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="http://example.test/a~b" xmlns="http://example.test/a~b" elementFormDefault="qualified">
              <xs:element name="Order"><xs:complexType><xs:sequence>
                <xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence>
                  <xs:element name="Id" type="xs:string"/>
                </xs:sequence><xs:attribute name="code" type="xs:string"/></xs:complexType></xs:element>
                <xs:any namespace="##other" minOccurs="0" processContents="lax"/>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var tree = XmlSchemaInspector.Analyze([schema], TestContext.Current.CancellationToken);
        var view = JsonSerializer.Deserialize<XmlSchemaTreeViewModel>(JsonSerializer.Serialize(tree))!;
        var paths = StructuredXmlSchemaHints.SourcePaths(view);
        const string item = "xml:/{http:~1~1example.test~1a~0b}Order/{http:~1~1example.test~1a~0b}Item";
        var id = item + "/{http:~1~1example.test~1a~0b}Id";
        Assert.Contains(item, paths);
        Assert.Contains(id, paths);
        Assert.Contains(id + "/text()", paths);
        Assert.Contains(item + "/@code", paths);
        Assert.DoesNotContain(paths, path => path.Contains('*'));
        const string orderName = "{http://example.test/a~b}Order";
        const string itemName = "{http://example.test/a~b}Item";
        Assert.Equal(new StructuredXmlTargetCandidate(orderName, "Root"), Assert.Single(StructuredXmlSchemaHints.TargetCandidates(view, [])));
        Assert.Equal(new StructuredXmlTargetCandidate(itemName, "Repeat"), Assert.Single(StructuredXmlSchemaHints.TargetCandidates(view, [orderName])));
        var children = StructuredXmlSchemaHints.TargetCandidates(view, [orderName, itemName]);
        Assert.Contains(new StructuredXmlTargetCandidate("{http://example.test/a~b}Id", "Text"), children);
        Assert.Contains(new StructuredXmlTargetCandidate("code", "Attribute"), children);
        var source = StructuredXml.Parse("<Order xmlns='http://example.test/a~b'><Item code='A'><Id>1</Id></Item></Order>", TestContext.Current.CancellationToken);
        Assert.True(StructuredXml.TryReadStructuredPath(source, id, out var value, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("1", StructuredXml.ElementStringValue(value!, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void UnknownPrefixesAreRejectedRatherThanProducingMisleadingPaths()
    {
        var field = new XmlSchemaFieldViewModel("/bad:Order", "/Order", false, true, false, false, null);
        var tree = new XmlSchemaTreeViewModel(new Dictionary<string, string>(), [new("Order", "/bad:Order", [field])]);
        Assert.Contains("unknown namespace prefix", Assert.Throws<ArgumentException>(() => StructuredXmlSchemaHints.SourcePaths(tree)).Message);
    }
}
