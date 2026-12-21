using System.Xml.Linq;
using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class XsltSampleStarterTests
{
    [Fact]
    public void ExpectedStructure_CreatesEditableEmptyElementsWithoutSampleValues()
    {
        const string sample = "<x:Invoice xmlns:x='urn:invoice'><x:Customer><x:Name>private example</x:Name></x:Customer><Total>123</Total></x:Invoice>";
        Assert.True(XsltSampleStarter.TryCreate(sample, out var stylesheet, out var output, out var repeats, out var error), error);
        Assert.Empty(repeats);
        Assert.DoesNotContain("private example", stylesheet, StringComparison.Ordinal);
        Assert.DoesNotContain("123", stylesheet, StringComparison.Ordinal);
        Assert.DoesNotContain("private example", output, StringComparison.Ordinal);
        Assert.True(XNode.DeepEquals(XDocument.Parse(output).Root, XDocument.Parse(XsltVisualProposalTests.Preview(stylesheet, "<Input/>")).Root));
        var analysis = XsltVisualProposalTests.Analyze(stylesheet);
        Assert.Equal("FullySupported", analysis.Classification);
        var result = XDocument.Parse(XsltVisualProposalTests.Preview(stylesheet, "<Input/>"));
        var ns = XNamespace.Get("urn:invoice");
        Assert.Equal(ns + "Invoice", result.Root!.Name);
        Assert.Equal("", result.Root.Element(ns + "Customer")!.Element(ns + "Name")!.Value);
        Assert.Equal("", result.Root.Element("Total")!.Value);
    }

    [Fact]
    public void RepeatedSamplesCreateOneEmptyUnionAndReportEachRepeatedPath()
    {
        const string sample = "<Out xmlns='urn:out'><Row><Group><First>secret1</First><Item>A</Item><Item>B</Item></Group></Row><Row><Group><Second>secret2</Second></Group></Row></Out>";
        Assert.True(XsltSampleStarter.TryCreate(sample, out var stylesheet, out var output, out var repeats, out var error), error);
        Assert.Equal(new[] { "/h1:Out/h1:Row", "/h1:Out/h1:Row/h1:Group/h1:Item" }, repeats);
        Assert.DoesNotContain("secret", stylesheet, StringComparison.Ordinal);
        Assert.DoesNotContain("for-each", stylesheet, StringComparison.Ordinal);
        var ns = XNamespace.Get("urn:out");
        var root = XDocument.Parse(XsltVisualProposalTests.Preview(stylesheet, "<Input/>")).Root!;
        var row = Assert.Single(root.Elements(ns + "Row"));
        var group = Assert.Single(row.Elements(ns + "Group"));
        Assert.Equal(new[] { ns + "First", ns + "Item", ns + "Second" }, group.Elements().Select(element => element.Name));
        Assert.All(group.Elements(), element => Assert.Equal("", element.Value));
        Assert.True(XNode.DeepEquals(root, XDocument.Parse(output).Root));
        Assert.Equal("FullySupported", XsltVisualProposalTests.Analyze(stylesheet).Classification);
    }

    [Fact]
    public void ExpectedStructureIncludesEmptyLiteralAttributesFromAllRepeatedRecords()
    {
        const string sample = "<Out xmlns:a='urn:attributes' id='sensitive'><Row><Child/></Row><Row a:code='secret'><Other/></Row></Out>";
        Assert.True(XsltSampleStarter.TryCreate(sample, out var stylesheet, out var output, out var repeats, out var error), error);
        Assert.Equal(new[] { "/Out/Row" }, repeats);
        Assert.DoesNotContain("sensitive", stylesheet, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", stylesheet, StringComparison.Ordinal);
        Assert.Equal("FullySupported", XsltVisualProposalTests.Analyze(stylesheet).Classification);
        foreach (var xml in new[] { output, XsltVisualProposalTests.Preview(stylesheet, "<Input/>") })
        {
            var root = XDocument.Parse(xml).Root!;
            Assert.Equal("", root.Attribute("id")!.Value);
            var row = Assert.Single(root.Elements("Row"));
            Assert.Equal("", row.Attribute(XName.Get("code", "urn:attributes"))!.Value);
            Assert.Equal(new[] { "Child", "Other" }, row.Elements().Select(element => element.Name.LocalName));
        }
    }

    [Theory]
    [InlineData("<Out xml:lang='en'/>", "unsupported")]
    [InlineData("<Out xmlns='relative'/>", "unsupported")]
    [InlineData("<x:Out xmlns:x='http://www.w3.org/1999/XSL/Transform'/>", "unsupported")]
    [InlineData("<!DOCTYPE Out [<!ENTITY x 'value'>]><Out>&x;</Out>", "not well formed")]
    [InlineData("<Out>", "not well formed")]
    public void InvalidOrAmbiguousSamplesAreRejected(string sample, string message)
    {
        Assert.False(XsltSampleStarter.TryCreate(sample, out var stylesheet, out var output, out var repeats, out var error));
        Assert.Equal("", stylesheet);
        Assert.Equal("", output);
        Assert.Empty(repeats);
        Assert.Contains(message, error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ElementLimitIsExact()
    {
        var sample = "<Out>" + string.Concat(Enumerable.Range(0, 127).Select(index => $"<E{index}/>")) + "</Out>";
        Assert.True(XsltSampleStarter.TryCreate(sample, out _, out _, out _, out var error), error);
        sample = sample.Replace("</Out>", "<Extra/></Out>", StringComparison.Ordinal);
        Assert.False(XsltSampleStarter.TryCreate(sample, out _, out _, out _, out error));
        Assert.Contains("128", error);
        var attributes = "<Out " + string.Join(" ", Enumerable.Range(0, 127).Select(index => $"a{index}='value'")) + "/>";
        Assert.True(XsltSampleStarter.TryCreate(attributes, out _, out _, out _, out error), error);
        attributes = attributes.Replace("/>", " extra='value'/>", StringComparison.Ordinal);
        Assert.False(XsltSampleStarter.TryCreate(attributes, out _, out _, out _, out error));
        Assert.Contains("128", error);
    }
}
