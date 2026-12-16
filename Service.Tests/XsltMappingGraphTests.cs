using Mulse.Ui.Models;

namespace Service.Tests;

public sealed class XsltMappingGraphTests
{
    [Fact]
    public void SameLineFields_BindToExactNodesNotLabelsOrSourceLine()
    {
        var analysis = Analyze("<Out category='demo'><A><xsl:value-of select='/In/A'/></A><B><xsl:value-of select='/In/A'/></B><Note>text</Note></Out>");
        var nodes = XsltMappingGraph.Build(analysis);
        var values = nodes.Where(node => node.Label == "xsl:value-of").ToArray();
        Assert.Equal(2, values.Length);
        Assert.Equal(values[0].Line, values[1].Line);
        Assert.NotEqual(values[0].Index, values[1].Index);
        Assert.NotEqual(values[0].Fields[0].Id, values[1].Fields[0].Id);
        Assert.Equal("Output A", nodes[values[0].ParentIndex!.Value].Label);
        Assert.Equal("Output B", nodes[values[1].ParentIndex!.Value].Label);
        Assert.Equal("demo", Assert.Single(nodes.Single(node => node.Label == "Output Out").Fields).Value);
        Assert.Equal("text", Assert.Single(nodes.Single(node => node.Label == "Output Note").Fields).Value);
        Assert.Equal(analysis.Fields.OrderBy(field => field.Id), nodes.SelectMany(node => node.Fields).OrderBy(field => field.Id));
    }

    [Fact]
    public void NamespacedRelativePaths_RetainTheirOwnRepeatAndConditionalAncestors()
    {
        var analysis = Analyze("<Out xmlns:o='urn:out'><xsl:for-each select='/s:In/s:Item'><xsl:choose><xsl:when test=\"s:Enabled = 'yes'\"><o:Row><xsl:value-of select='s:Value'/></o:Row></xsl:when><xsl:otherwise><o:Skipped/></xsl:otherwise></xsl:choose></xsl:for-each><xsl:for-each select='/s:In/s:Other'><xsl:if test='s:Enabled'><o:Other><xsl:value-of select='s:Value'/></o:Other></xsl:if></xsl:for-each></Out>");
        var nodes = XsltMappingGraph.Build(analysis);
        var values = nodes.Where(node => node.Label == "xsl:value-of").ToArray();
        var first = XsltMappingGraph.Ancestors(nodes, values[0].Index).Select(index => nodes[index]).ToArray();
        var second = XsltMappingGraph.Ancestors(nodes, values[1].Index).Select(index => nodes[index]).ToArray();
        Assert.Contains(first, node => node.Label == "Output {urn:out}Row");
        Assert.Contains(first, node => node.Label == "xsl:when" && node.Fields[0].Value == "s:Enabled = 'yes'");
        Assert.Contains(first, node => node.Label == "xsl:choose");
        Assert.Contains(first, node => node.Label == "xsl:for-each" && node.Fields[0].Value == "/s:In/s:Item");
        Assert.DoesNotContain(first, node => node.Label == "xsl:otherwise" || node.Fields.Any(field => field.Value == "/s:In/s:Other"));
        Assert.Contains(second, node => node.Label == "xsl:if");
        Assert.Contains(second, node => node.Label == "xsl:for-each" && node.Fields[0].Value == "/s:In/s:Other");
        Assert.DoesNotContain(second, node => node.Label == "xsl:when" || node.Fields.Any(field => field.Value == "/s:In/s:Item"));
    }

    [Fact]
    public void Layout_ReservesEveryValueRowAndKeepsDeepNodesInsideCanvas()
    {
        var attributes = string.Join(" ", Enumerable.Range(0, 40).Select(index => $"a{index}='value{index}'"));
        var nested = string.Concat(Enumerable.Repeat("<Nested>", 30)) + "<Leaf>value</Leaf>" + string.Concat(Enumerable.Repeat("</Nested>", 30));
        var nodes = XsltMappingGraph.Build(Analyze($"<Out {attributes}>{nested}</Out>"));
        foreach (var node in nodes)
        {
            Assert.True(node.Height >= Math.Max(72, node.Fields.Count * 72));
            Assert.InRange(node.X + 350, 0, XsltMappingGraph.Width);
            if (node.Index > 0) Assert.True(node.Y >= nodes[node.Index - 1].Y + nodes[node.Index - 1].Height + 20);
            if (node.ParentIndex is { } parent) Assert.True(parent < node.Index && nodes[parent].Depth < node.Depth);
        }
        Assert.Equal(40, nodes.Single(node => node.Label == "Output Out").Fields.Count);
        Assert.Contains(nodes, node => node.Depth > 8);
    }

    [Fact]
    public void UnsupportedSource_HasStructureButNoEditableGraphicalFields()
    {
        var analysis = Analyze("<Out><xsl:variable name='secret' select='/s:In'/><Value><xsl:value-of select='/s:In/s:Value'/></Value></Out>");
        Assert.NotEqual("FullySupported", analysis.Classification);
        var nodes = XsltMappingGraph.Build(analysis);
        Assert.Contains(nodes, node => node.Label == "xsl:variable");
        Assert.All(nodes, node => Assert.Empty(node.Fields));

        var partialResponse = analysis with
        {
            Fields = [new("0", "Source value path", "/s:In/s:Value", 1, 3)]
        };
        Assert.All(XsltMappingGraph.Build(partialResponse), node => Assert.Empty(node.Fields));
    }

    [Fact]
    public void Focus_PreservesSourceIndicesAncestorsAndExactBranchWhileCompactingRows()
    {
        var nodes = XsltMappingGraph.Build(Analyze("<Out><Before>before</Before><xsl:for-each select='/s:In/s:Item'><xsl:choose><xsl:when test='s:Enabled'><Row><xsl:value-of select='s:Value'/></Row></xsl:when><xsl:otherwise><Skipped>skip</Skipped></xsl:otherwise></xsl:choose></xsl:for-each><After>after</After></Out>"));
        var when = nodes.Single(node => node.Label == "xsl:when");
        var focused = XsltMappingGraph.Focus(nodes, when.Index);
        Assert.Equal(new[] { "xsl:stylesheet", "xsl:template", "Output Out", "xsl:for-each", "xsl:choose", "xsl:when", "Output Row", "xsl:value-of" }, focused.Select(node => node.Label));
        Assert.True(focused.Count < nodes.Count);
        Assert.Equal(56, focused[0].Y);
        for (var index = 0; index < focused.Count; index++)
        {
            var node = focused[index];
            var original = nodes[node.Index];
            Assert.Equal(original with { Y = node.Y }, node);
            Assert.Same(original.Fields, node.Fields);
            if (index > 0) Assert.Equal(focused[index - 1].Y + focused[index - 1].Height + 20, node.Y);
            if (node.ParentIndex is { } parent) Assert.Contains(focused, candidate => candidate.Index == parent);
        }
        Assert.True(focused.Single(node => node.Index == when.Index).Y < when.Y);
        Assert.Contains(nodes, node => node.Label == "Output After");
        Assert.DoesNotContain(focused, node => node.Label == "Output Before" || node.Label == "xsl:otherwise" || node.Label == "Output After");
        var leaf = nodes.Single(node => node.Label == "xsl:value-of");
        Assert.Equal(XsltMappingGraph.Ancestors(nodes, leaf.Index).Order(), XsltMappingGraph.Focus(nodes, leaf.Index).Select(node => node.Index));
        Assert.Same(nodes, XsltMappingGraph.Focus(nodes, null));
        Assert.Equal(nodes.Select(node => node.Index), XsltMappingGraph.Focus(nodes, 0).Select(node => node.Index));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(999)]
    public void Focus_RejectsInvalidSourceNodeIndices(int index)
    {
        var nodes = XsltMappingGraph.Build(Analyze("<Out/>"));
        Assert.Throws<ArgumentOutOfRangeException>(() => XsltMappingGraph.Focus(nodes, index));
    }

    [Fact]
    public void SharedTrees_ResolveTemplateAndNestedRepeatContextsWithoutDrawingControlInputs()
    {
        var analysis = Analyze("<Out><xsl:for-each select='s:Item'><xsl:if test='s:Enabled'><Row><xsl:for-each select='s:Detail'><Value><xsl:value-of select='s:Value'/></Value></xsl:for-each><Id><xsl:value-of select='@id'/></Id></Row></xsl:if></xsl:for-each></Out>", "/s:In");
        var original = System.Text.Json.JsonSerializer.Serialize(analysis);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        var value = Assert.Single(tree.Connections.Where(connection => connection.TargetPath == "/Out/Row/Value"));
        Assert.Equal(["/{urn:source}In/{urn:source}Item/{urn:source}Detail/{urn:source}Value"], value.SourcePaths);
        Assert.Contains("for-each s:Item", value.Description);
        Assert.Contains("if s:Enabled", value.Description);
        Assert.Contains("for-each s:Detail", value.Description);
        Assert.Equal(["/{urn:source}In/{urn:source}Item/@id"], Assert.Single(tree.Connections.Where(connection => connection.TargetPath == "/Out/Row/Id")).SourcePaths);
        Assert.All(tree.Connections.Where(connection => connection.Kind is "Condition" or "Repeat context"), connection =>
        {
            Assert.Empty(connection.SourcePaths);
            Assert.Contains("control only", connection.Description);
        });
        Assert.Equal(analysis.Fields.Select(field => field.Id), tree.Fields.Select(field => field.Id));
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(analysis));
    }

    [Fact]
    public void SharedTrees_KeepDuplicateBranchFieldsDistinctAndEscapeNamespaceNames()
    {
        var analysis = Analyze("<o:Out xmlns:o='https://example.test/out~v1' xmlns:a='https://example.test/attr' a:code='fixed'><xsl:choose><xsl:when test='s:Enabled'><o:Value><xsl:value-of select='/s:In/s:A'/></o:Value></xsl:when><xsl:otherwise><o:Value><xsl:value-of select='/s:In/s:B'/></o:Value></xsl:otherwise></xsl:choose><o:Empty/></o:Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        const string root = "/{https:~1~1example.test~1out~0v1}Out";
        var branches = tree.Connections.Where(connection => connection.TargetPath == root + "/{https:~1~1example.test~1out~0v1}Value").ToArray();
        Assert.Equal(2, branches.Length);
        Assert.NotEqual(branches[0].AccessibleLabel, branches[1].AccessibleLabel);
        Assert.Equal(["/{urn:source}In/{urn:source}A"], branches[0].SourcePaths);
        Assert.Equal(["/{urn:source}In/{urn:source}B"], branches[1].SourcePaths);
        Assert.Contains("when s:Enabled", branches[0].Description);
        Assert.Contains("otherwise", branches[1].Description);
        Assert.Contains(root + "/@{https:~1~1example.test~1attr}code", tree.OutputPaths);
        Assert.Contains(root + "/{https:~1~1example.test~1out~0v1}Empty", tree.OutputPaths);
        Assert.Empty(Assert.Single(tree.Connections.Where(connection => connection.TargetPath == root + "/@{https:~1~1example.test~1attr}code")).SourcePaths);
        Assert.Empty(Assert.Single(tree.Connections.Where(connection => connection.TargetPath == root + "/{https:~1~1example.test~1out~0v1}Empty")).SourcePaths);
    }

    [Fact]
    public void SharedTrees_ReprojectRepeatDraftsAndSuppressUnresolvedPathsInsteadOfInventingLinks()
    {
        var analysis = Analyze("<Out><xsl:for-each select='s:Item'><Relative><xsl:value-of select='s:Value'/></Relative><Absolute><xsl:value-of select='/s:In/s:Fixed'/></Absolute><Self><xsl:value-of select='.'/></Self></xsl:for-each></Out>", "/s:In");
        var repeat = analysis.Fields.Single(field => field.Label == "Repeat source path");
        var values = new Dictionary<string, string> { [repeat.Id] = "s:Other" };
        var changed = XsltTreeMappingProjection.Build(analysis, values);
        Assert.Equal(["/{urn:source}In/{urn:source}Other/{urn:source}Value"], Assert.Single(changed.Connections.Where(connection => connection.TargetPath == "/Out/Relative")).SourcePaths);
        Assert.Equal(["/{urn:source}In/{urn:source}Other"], Assert.Single(changed.Connections.Where(connection => connection.TargetPath == "/Out/Self")).SourcePaths);
        foreach (var invalid in new[] { "//s:Item", "missing:Item", "s:Item[1]" })
        {
            values[repeat.Id] = invalid;
            var unresolved = XsltTreeMappingProjection.Build(analysis, values);
            var relative = Assert.Single(unresolved.Connections.Where(connection => connection.TargetPath == "/Out/Relative"));
            Assert.Empty(relative.SourcePaths);
            Assert.Contains("unresolved draft path/context", relative.Description);
            Assert.Equal(["/{urn:source}In/{urn:source}Fixed"], Assert.Single(unresolved.Connections.Where(connection => connection.TargetPath == "/Out/Absolute")).SourcePaths);
        }
        Assert.Equal("s:Item", repeat.Value);
        Assert.Equal("s:Item[1]", values[repeat.Id]);
    }

    [Fact]
    public void SharedTrees_UnsupportedSourceNeverProducesPartialConnections()
    {
        var analysis = Analyze("<Out><xsl:variable name='x' select='/s:In'/><Value><xsl:value-of select='/s:In/s:Value'/></Value></Out>");
        var partialAnalysis = analysis with
        {
            Fields = [new("0", "Source value path", "/s:In/s:Value", 1, 4)]
        };
        var tree = XsltTreeMappingProjection.Build(partialAnalysis, new Dictionary<string, string>());
        Assert.Empty(tree.OutputPaths);
        Assert.Empty(tree.Connections);
        Assert.Empty(tree.Fields);
    }

    private static XsltVisualProposalResponseViewModel Analyze(string body, string match = "/")
    {
        var result = XsltVisualProposalTests.Analyze("<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:source'><xsl:template match='" + match + "'>" + body + "</xsl:template></xsl:stylesheet>");
        return new(result.Classification, result.Diagnostics,
            result.Outline.Select(node => new XsltVisualOutlineViewModel(node.Depth, node.Label, node.Line)).ToArray(),
            result.Fields.Select(field => new XsltVisualFieldViewModel(field.Id, field.Label, field.Value, field.Line, field.NodeIndex)).ToArray(), result.ProposedXslt);
    }
}
