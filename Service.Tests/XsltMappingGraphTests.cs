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
        var value = Assert.Single(tree.Connections, connection => connection.TargetPath == "/Out/Row/Value");
        Assert.Equal(["/{urn:source}In/{urn:source}Item/{urn:source}Detail/{urn:source}Value"], value.SourcePaths);
        Assert.Contains("for-each s:Item", value.Description);
        Assert.Contains("if s:Enabled", value.Description);
        Assert.Contains("for-each s:Detail", value.Description);
        Assert.Equal(["/{urn:source}In/{urn:source}Item/@id"], Assert.Single(tree.Connections, connection => connection.TargetPath == "/Out/Row/Id").SourcePaths);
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
        Assert.Empty(Assert.Single(tree.Connections, connection => connection.TargetPath == root + "/@{https:~1~1example.test~1attr}code").SourcePaths);
        Assert.Empty(Assert.Single(tree.Connections, connection => connection.TargetPath == root + "/{https:~1~1example.test~1out~0v1}Empty").SourcePaths);
    }

    [Fact]
    public void SharedTrees_ReprojectRepeatDraftsAndSuppressUnresolvedPathsInsteadOfInventingLinks()
    {
        var analysis = Analyze("<Out><xsl:for-each select='s:Item'><Relative><xsl:value-of select='s:Value'/></Relative><Absolute><xsl:value-of select='/s:In/s:Fixed'/></Absolute><Self><xsl:value-of select='.'/></Self></xsl:for-each></Out>", "/s:In");
        var repeat = analysis.Fields.Single(field => field.Label == "Repeat source path");
        var values = new Dictionary<string, string> { [repeat.Id] = "s:Other" };
        var changed = XsltTreeMappingProjection.Build(analysis, values);
        Assert.Equal(["/{urn:source}In/{urn:source}Other/{urn:source}Value"], Assert.Single(changed.Connections, connection => connection.TargetPath == "/Out/Relative").SourcePaths);
        Assert.Equal(["/{urn:source}In/{urn:source}Other"], Assert.Single(changed.Connections, connection => connection.TargetPath == "/Out/Self").SourcePaths);
        foreach (var invalid in new[] { "//s:Item", "missing:Item", "s:Item[1]" })
        {
            values[repeat.Id] = invalid;
            var unresolved = XsltTreeMappingProjection.Build(analysis, values);
            var relative = Assert.Single(unresolved.Connections, connection => connection.TargetPath == "/Out/Relative");
            Assert.Empty(relative.SourcePaths);
            Assert.Contains("unresolved draft path/context", relative.Description);
            Assert.Equal(["/{urn:source}In/{urn:source}Fixed"], Assert.Single(unresolved.Connections, connection => connection.TargetPath == "/Out/Absolute").SourcePaths);
        }
        Assert.Equal("s:Item", repeat.Value);
        Assert.Equal("s:Item[1]", values[repeat.Id]);
    }

    [Fact]
    public void StaticRepeat_UsesObservedRepeatAndUniqueEmptyOutputWithoutEnablingComplexFieldLinks()
    {
        var sample = XmlMappingGraph.InferTree("<In xmlns='urn:source'><Item><Value>A</Value></Item><Item><Value>B</Value></Item></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out><Empty/><Nested><Value/></Nested><Duplicate/><Duplicate/><Occupied>text</Occupied><WithAttr code='x'/><WithEmptyAttr code=''><Value/></WithEmptyAttr><Blocked xmlns:s='urn:other'><Empty/></Blocked></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        const string source = "/{urn:source}In/{urn:source}Item";
        Assert.Contains(source, tree.SourceHints!);
        var repeat = tree.StaticRepeat(analysis, source, "/Out/Empty");
        Assert.NotNull(repeat);
        Assert.Equal("/s:In/s:Item", repeat.Value.SourcePath);
        Assert.NotNull(tree.StaticRepeat(analysis, source, "/Out/Nested"));
        Assert.Null(tree.StaticRepeat(analysis, source, "/Out/Duplicate"));
        Assert.Null(tree.StaticRepeat(analysis, source, "/Out/Occupied"));
        Assert.Null(tree.StaticRepeat(analysis, source, "/Out/WithAttr"));
        Assert.NotNull(tree.StaticRepeat(analysis, source, "/Out/WithEmptyAttr"));
        Assert.Null(tree.StaticRepeat(analysis, source, "/Out/Blocked/Empty"));
        Assert.Null(tree.StaticRepeat(analysis, source + "/{urn:source}Value", "/Out/Empty"));
        Assert.Null(tree.StaticConnection(analysis, source, "/Out/Empty"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaticRepeat_OffersEachObservedNestedRepeatWithoutEnablingComplexFieldLinks(bool useSchema)
    {
        const string xml = "<In><Group><Item><Value>A</Value></Item><Item><Value>B</Value></Item></Group><Group><Item><Value>C</Value></Item></Group></In>";
        const string xsd = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='In'><xs:complexType><xs:sequence><xs:element name='Group' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Item' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var inspected = Service.Mapping.XmlSchemaInspector.Analyze([xsd], TestContext.Current.CancellationToken);
        var schema = System.Text.Json.JsonSerializer.Deserialize<XmlSchemaTreeViewModel>(System.Text.Json.JsonSerializer.Serialize(inspected))!;
        var sample = XmlMappingGraph.InferTree(xml, new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out><Row/></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), useSchema ? schema : null, useSchema ? null : sample);
        foreach (var (source, count) in new[] { ("/In/Group", 2), ("/In/Group/Item", 3) })
        {
            Assert.Contains(source, tree.SourceHints!);
            var repeat = tree.StaticRepeat(analysis, source, "/Out/Row");
            Assert.NotNull(repeat);
            Assert.Null(tree.StaticConnection(analysis, source, "/Out/Row"));
            var structural = Service.Mapping.XsltStructuralInsertion.Analyze(analysis.ProposedXslt!, TestContext.Current.CancellationToken, staticRootRepeatOnly: true);
            var target = Assert.Single(structural.Parents, item => item.Path == "/Out/Row");
            var proposal = structural.RepeatStaticEmptyElement(analysis.ProposedXslt!, target.Handle, repeat.Value.SourcePath, TestContext.Current.CancellationToken);
            var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, xml));
            Assert.Equal(count, output.Root!.Elements("Row").Count());
        }
        Assert.Null(tree.StaticConnection(analysis, "/In/Group/Item/Value", "/Out/Row"));
    }

    [Fact]
    public void StaticRepeat_IntroducesOnlyGloballyFreshSourceNamespaces()
    {
        var sample = XmlMappingGraph.InferTree("<In xmlns='urn:fresh'><Item/><Item/></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out xmlns:src1='urn:other'><Empty/></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        var repeat = tree.StaticRepeat(analysis, "/{urn:fresh}In/{urn:fresh}Item", "/Out/Empty");
        Assert.NotNull(repeat);
        Assert.Equal("/src2:In/src2:Item", repeat.Value.SourcePath);
        Assert.Equal("urn:fresh", Assert.Single(repeat.Value.Namespaces).Value);
        var conflicting = Analyze("<Out><Empty xmlns:r='urn:fresh'/></Out>");
        var conflictingTree = XsltTreeMappingProjection.Build(conflicting, new Dictionary<string, string>(), sampleTree: sample);
        Assert.Null(conflictingTree.StaticRepeat(conflicting, "/{urn:fresh}In/{urn:fresh}Item", "/Out/Empty"));
    }

    [Fact]
    public void AppendNameSuggestions_UseExactParentAndExistingNamespaceBindings()
    {
        var analysis = Analyze("<o:Out xmlns:o='urn:out'><o:Group/><Other/></o:Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        var fields = new[]
        {
            new XmlSchemaFieldViewModel("/p:Out/p:Group/p:Value", "", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:Out/p:Group/p:Duplicate", "", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:Out/p:Group/p:Duplicate", "", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:Out/p:Group/p:Repeated", "", true, true, true, false, null, SelfRepeating: true),
            new XmlSchemaFieldViewModel("/p:Out/p:Group/q:Unbound", "", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:Out/p:Group/@code", "", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:Out/p:Other/p:WrongParent", "", true, true, false, false, null)
        };
        var schema = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["p"] = "urn:out", ["q"] = "urn:other" }, [new("Out", "/p:Out", fields)]);
        var parent = tree.UniqueOutputNode(analysis, "/{urn:out}Out/{urn:out}Group");
        Assert.NotNull(parent);
        Assert.Equal(new[] { "o:Value" }, XsltTreeMappingProjection.AppendNameSuggestions(analysis, parent.Value, schema));
        Assert.Empty(XsltTreeMappingProjection.AppendNameSuggestions(analysis, parent.Value, null));
        Assert.Empty(XsltTreeMappingProjection.AppendNameSuggestions(analysis, -1, schema));
        var defaultAnalysis = Analyze("<Out xmlns='urn:out'><Group/></Out>");
        var defaultTree = XsltTreeMappingProjection.Build(defaultAnalysis, new Dictionary<string, string>());
        var defaultParent = defaultTree.UniqueOutputNode(defaultAnalysis, "/{urn:out}Out/{urn:out}Group");
        Assert.NotNull(defaultParent);
        Assert.Equal(new[] { "Value" }, XsltTreeMappingProjection.AppendNameSuggestions(defaultAnalysis, defaultParent.Value, schema));
    }

    [Fact]
    public void StaticRepeat_UsesRelativePathOnlyWithinMatchingRepeatContext()
    {
        const string xml = "<In xmlns='urn:source'><Group><Item><Value>A</Value></Item><Item><Value>B</Value></Item></Group><Group><Item><Value>C</Value></Item></Group><Other><Item/><Item/></Other></In>";
        var sample = XmlMappingGraph.InferTree(xml, new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out><xsl:for-each select='/s:In/s:Group'><Group><Row><Value/></Row><xsl:if test='s:Enabled'><Conditional/></xsl:if></Group></xsl:for-each><Outside/></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        const string group = "/{urn:source}In/{urn:source}Group";
        var nested = tree.StaticRepeat(analysis, group + "/{urn:source}Item", "/Out/Group/Row");
        Assert.NotNull(nested);
        Assert.Equal("s:Item", nested.Value.SourcePath);
        Assert.Null(tree.StaticRepeat(analysis, group, "/Out/Group/Row"));
        Assert.Null(tree.StaticRepeat(analysis, "/{urn:source}In/{urn:source}Other/{urn:source}Item", "/Out/Group/Row"));
        Assert.Null(tree.StaticRepeat(analysis, group + "/{urn:source}Item", "/Out/Group/Conditional"));
        Assert.Equal("/s:In/s:Group/s:Item", tree.StaticRepeat(analysis, group + "/{urn:source}Item", "/Out/Outside")!.Value.SourcePath);
    }

    [Fact]
    public void StaticConnection_RequiresExistingSourceAndUniqueStaticEmptyTarget()
    {
        var analysis = Analyze("<Out><Existing><xsl:value-of select='/In/Value'/></Existing><Empty/><Duplicate/><Duplicate/><xsl:if test='/In/Flag'><Conditional/></xsl:if><Namespaced><xsl:value-of select='/s:In/s:Value'/></Namespaced></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        var connection = tree.StaticConnection(analysis, "/In/Value", "/Out/Empty");
        Assert.NotNull(connection);
        Assert.Equal(Assert.Single(tree.Fields, field => field.CanConnect && tree.Connections[tree.Fields.ToList().IndexOf(field)].TargetPath == "/Out/Empty").Id, connection.Id);
        Assert.Equal("/In/Value", connection.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, "/In/Other", "/Out/Empty"));
        Assert.Equal("/s:In/s:Value", tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Value", "/Out/Empty")!.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, "/In/Value", "/Out/Duplicate"));
        Assert.Equal("/In/Value", tree.StaticConnection(analysis, "/In/Value", "/Out/Conditional")!.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, "/In/Value", "/Out/Existing"));
    }

    [Fact]
    public void StaticConnection_ConnectsEmptyAttributeWithinRepeatAndProjectsResult()
    {
        var analysis = Analyze("<Out><xsl:for-each select='/In/Item'><Row code='' other='fixed'><Value/></Row></xsl:for-each></Out>");
        var sample = XmlMappingGraph.InferTree("<In><Item><Name>A</Name></Item><Item><Name>B</Name></Item></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        var connection = tree.StaticConnection(analysis, "/In/Item/Name", "/Out/Row/@code");
        Assert.NotNull(connection);
        Assert.Equal("Name", connection.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, "/In/Item/Name", "/Out/Row/@other"));
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var reopened = AnalyzeOutput(proposal);
        var projected = XsltTreeMappingProjection.Build(reopened, new Dictionary<string, string>(), sampleTree: sample);
        Assert.Contains(projected.Connections, item => item.Kind == "Field" && item.TargetPath == "/Out/Row/@code" && item.SourcePaths.Contains("/In/Item/Name"));
        Assert.Equal(new[] { "A", "B" }, System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In><Item><Name>A</Name></Item><Item><Name>B</Name></Item></In>")).Root!.Elements("Row").Select(row => (string?)row.Attribute("code")));
        var ambiguous = Analyze("<Out><Row code=''/><Row code=''/></Out>");
        Assert.Null(XsltTreeMappingProjection.Build(ambiguous, new Dictionary<string, string>(), sampleTree: sample).StaticConnection(ambiguous, "/In/Item/Name", "/Out/Row/@code"));
    }

    [Fact]
    public void StaticConnection_WithinNestedRepeatUsesCurrentItemAndRejectsOtherScopes()
    {
        var analysis = Analyze("<Out><xsl:for-each select='/s:In/s:Group'><Group><xsl:for-each select='s:Item'><Row><Existing><xsl:value-of select='s:Name'/></Existing><Value/><Code/><Self/><xsl:if test='@active'><Conditional/></xsl:if></Row></xsl:for-each></Group></xsl:for-each><Outside><xsl:value-of select='/s:In/s:Other'/></Outside></Out>");
        var sample = XmlMappingGraph.InferTree("<In xmlns='urn:source'><Group><Item code='x'><Name>A</Name></Item><Item code='y'><Name>B</Name></Item></Group><Other>outside</Other></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        const string item = "/{urn:source}In/{urn:source}Group/{urn:source}Item";
        var connection = tree.StaticConnection(analysis, item + "/{urn:source}Name", "/Out/Group/Row/Value");
        Assert.NotNull(connection);
        Assert.Equal("s:Name", connection.SourcePath);
        Assert.Equal("@code", tree.StaticConnection(analysis, item + "/@code", "/Out/Group/Row/Code")!.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Other", "/Out/Group/Row/Value"));
        Assert.Equal("s:Name", tree.StaticConnection(analysis, item + "/{urn:source}Name", "/Out/Group/Row/Conditional")!.SourcePath);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In xmlns='urn:source'><Group><Item><Name>A</Name></Item><Item><Name>B</Name></Item><Item/></Group></In>"));
        Assert.Equal(new[] { "A", "B", "" }, output.Root!.Element("Group")!.Elements("Row").Select(row => row.Element("Value")!.Value));
    }

    [Fact]
    public void StaticConnection_PreservesRepeatAndConditionalBranchSemantics()
    {
        var analysis = Analyze("<Out><xsl:for-each select='/In/Item'><xsl:choose><xsl:when test=\"@enabled = 'yes'\"><Row><Existing><xsl:value-of select='Name'/></Existing><Value/></Row></xsl:when><xsl:otherwise><Skipped/></xsl:otherwise></xsl:choose></xsl:for-each></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        var connection = tree.StaticConnection(analysis, "/In/Item/Name", "/Out/Row/Value");
        Assert.NotNull(connection);
        Assert.Equal("Name", connection.SourcePath);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In><Item enabled='yes'><Name>A</Name></Item><Item enabled='no'><Name>B</Name></Item><Item enabled='yes'/></In>"));
        Assert.Equal(new[] { "Row", "Skipped", "Row" }, output.Root!.Elements().Select(element => element.Name.LocalName));
        Assert.Equal(new[] { "A", "" }, output.Root.Elements("Row").Select(row => row.Element("Value")!.Value));
        var ambiguous = Analyze("<Out><xsl:choose><xsl:when test='/In/Flag'><Row><Value/></Row></xsl:when><xsl:otherwise><Row><Value/></Row></xsl:otherwise></xsl:choose><Existing><xsl:value-of select='/In/Name'/></Existing></Out>");
        Assert.Null(XsltTreeMappingProjection.Build(ambiguous, new Dictionary<string, string>()).StaticConnection(ambiguous, "/In/Name", "/Out/Row/Value"));
    }

    [Fact]
    public void StaticConnection_ElementMatchingTemplateResolvesNestedRepeatContext()
    {
        var analysis = Analyze("<Out><xsl:for-each select='s:Item'><Row><Existing><xsl:value-of select='s:Name'/></Existing><Value/></Row></xsl:for-each></Out>", "/s:In");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        var connection = tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Item/{urn:source}Name", "/Out/Row/Value");
        Assert.NotNull(connection);
        Assert.Equal("s:Name", connection.SourcePath);
        var xslt = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(xslt, "<In xmlns='urn:source'><Item><Name>A</Name></Item><Item><Name>B</Name></Item></In>"));
        Assert.Equal(new[] { "A", "B" }, output.Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
    }

    [Fact]
    public void StaticConnection_WithinRepeatSupportsSelfAndRejectsAmbiguousOutputs()
    {
        var analysis = Analyze("<Out><xsl:for-each select='/s:In/s:Item'><Existing><xsl:value-of select='.'/></Existing><Self/><Duplicate/><Duplicate/></xsl:for-each></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        const string item = "/{urn:source}In/{urn:source}Item";
        Assert.Equal(".", tree.StaticConnection(analysis, item, "/Out/Self")!.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, item, "/Out/Duplicate"));
        Assert.Null(tree.StaticConnection(analysis, item + "Extra", "/Out/Self"));
    }

    [Fact]
    public void StaticConnection_WithinRepeatDeclaresOnlyRelativePathNamespaces()
    {
        var analysis = Analyze("<Out><xsl:for-each select='/s:In/s:Item'><Value/><Existing><xsl:value-of select='s:Name'/></Existing></xsl:for-each></Out>");
        var sample = XmlMappingGraph.InferTree("<In xmlns='urn:source' xmlns:a='urn:other'><Item><a:Name>value</a:Name></Item></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        var connection = tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Item/{urn:other}Name", "/Out/Value");
        Assert.NotNull(connection);
        Assert.Equal("src1:Name", connection.SourcePath);
        Assert.Equal("urn:other", Assert.Single(connection.Namespaces!).Value);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("value", System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In xmlns='urn:source' xmlns:a='urn:other'><Item><a:Name>value</a:Name></Item></In>")).Root!.Element("Value")!.Value);
    }

    [Fact]
    public void StaticConnection_SchemaFieldsRequireTheirDeepestRepeatedAncestor()
    {
        const string xsd = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='In'><xs:complexType><xs:sequence><xs:element name='Group' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Item' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/><xs:element name='Many' type='xs:string' maxOccurs='unbounded'/></xs:sequence><xs:attribute name='code' type='xs:string'/></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var inspected = Service.Mapping.XmlSchemaInspector.Analyze([xsd], TestContext.Current.CancellationToken);
        var schema = System.Text.Json.JsonSerializer.Deserialize<XmlSchemaTreeViewModel>(System.Text.Json.JsonSerializer.Serialize(inspected))!;
        var analysis = Analyze("<Out><Root/><xsl:for-each select='/In/Group'><Group><TooShallow/><xsl:for-each select='Item'><Row><Value/><Code/></Row></xsl:for-each></Group></xsl:for-each></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), schema);
        const string value = "/In/Group/Item/Value";
        Assert.Contains(value, tree.SourceHints!);
        Assert.Contains("/In/Group/Item/Many", tree.SourceHints!);
        Assert.Null(tree.StaticConnection(analysis, "/In/Group/Item/Many", "/Out/Group/Row/Value"));
        Assert.Null(tree.StaticConnection(analysis, value, "/Out/Root"));
        Assert.Null(tree.StaticConnection(analysis, value, "/Out/Group/TooShallow"));
        Assert.Equal("Value", tree.StaticConnection(analysis, value, "/Out/Group/Row/Value")!.SourcePath);
        Assert.Equal("@code", tree.StaticConnection(analysis, "/In/Group/Item/@code", "/Out/Group/Row/Code")!.SourcePath);
        var proposal = tree.StaticConnection(analysis, value, "/Out/Group/Row/Value")!;
        var xslt = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(proposal.Id, proposal.SourcePath, proposal.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(xslt, "<In><Group><Item><Value>one</Value></Item><Item><Value>two</Value></Item></Group></In>"));
        Assert.Equal(new[] { "one", "two" }, output.Root!.Element("Group")!.Elements("Row").Select(row => row.Element("Value")!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaticConnection_RepetitionInEitherHintRestrictsDescendants(bool repetitionInSchema)
    {
        const string xsd = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='In'><xs:complexType><xs:sequence><xs:element name='Item' maxOccurs='unbounded'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence><xs:attribute name='code' type='xs:string'/></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var inspected = Service.Mapping.XmlSchemaInspector.Analyze([xsd], TestContext.Current.CancellationToken);
        var repeatingSchema = System.Text.Json.JsonSerializer.Deserialize<XmlSchemaTreeViewModel>(System.Text.Json.JsonSerializer.Serialize(inspected))!;
        var nonRepeatingSchema = new XmlSchemaTreeViewModel(new Dictionary<string, string>(),
            [new("In", "/In", [new("/In/Item/Value", "/In/Item/Value", true, true, false, false, null),
                new("/In/Item/@code", "/In/Item/@code", true, true, false, false, null)])]);
        var xml = repetitionInSchema ? "<In><Item code='a'><Value>A</Value></Item></In>"
            : "<In><Item code='a'><Value>A</Value></Item><Item code='b'><Value>B</Value></Item></In>";
        var sample = XmlMappingGraph.InferTree(xml, new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out><Root/><xsl:for-each select='/In/Item'><Row><Value/><Code/></Row></xsl:for-each></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), repetitionInSchema ? repeatingSchema : nonRepeatingSchema, sample);
        foreach (var source in new[] { "/In/Item/Value", "/In/Item/@code" })
        {
            Assert.Contains(source, tree.SourceHints!);
            Assert.Null(tree.StaticConnection(analysis, source, "/Out/Root"));
            Assert.NotNull(tree.StaticConnection(analysis, source, source.EndsWith("@code", StringComparison.Ordinal) ? "/Out/Row/Code" : "/Out/Row/Value"));
        }
        var connection = tree.StaticConnection(analysis, "/In/Item/Value", "/Out/Row/Value")!;
        Assert.Equal("Value", connection.SourcePath);
        var xslt = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(xslt, "<In><Item><Value>A</Value></Item><Item><Value>B</Value></Item><Item/></In>"));
        Assert.Equal(new[] { "A", "B", "" }, output.Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
    }

    [Fact]
    public void StaticConnection_SampleDescendantsRequireDeepestObservedRepeat()
    {
        var sample = XmlMappingGraph.InferTree("<In xmlns='urn:source'><Group><Item code='a'><Value>A</Value></Item><Item code='b'><Value>B</Value></Item></Group><Group/></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out><Root/><xsl:for-each select='/s:In/s:Group'><Group><TooShallow/><xsl:for-each select='s:Item'><Row><Value/><Code/></Row></xsl:for-each></Group></xsl:for-each></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: sample);
        const string item = "/{urn:source}In/{urn:source}Group/{urn:source}Item";
        foreach (var source in new[] { item + "/{urn:source}Value", item + "/@code" })
        {
            Assert.Contains(source, tree.SourceHints!);
            Assert.Null(tree.StaticConnection(analysis, source, "/Out/Root"));
            Assert.Null(tree.StaticConnection(analysis, source, "/Out/Group/TooShallow"));
            Assert.NotNull(tree.StaticConnection(analysis, source, source.EndsWith("@code", StringComparison.Ordinal) ? "/Out/Group/Row/Code" : "/Out/Group/Row/Value"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StaticConnection_RepeatedScalarRequiresItsOwnLoop(bool useSchema)
    {
        const string xml = "<In><Item>A</Item><Item>B</Item></In>";
        const string xsd = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='In'><xs:complexType><xs:sequence><xs:element name='Item' type='xs:string' maxOccurs='unbounded'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        var inspected = Service.Mapping.XmlSchemaInspector.Analyze([xsd], TestContext.Current.CancellationToken);
        var schema = System.Text.Json.JsonSerializer.Deserialize<XmlSchemaTreeViewModel>(System.Text.Json.JsonSerializer.Serialize(inspected))!;
        var sample = XmlMappingGraph.InferTree(xml, new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var analysis = Analyze("<Out><Root/><xsl:for-each select='/In/Item'><Row/></xsl:for-each></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), useSchema ? schema : null, useSchema ? null : sample);
        Assert.Contains("/In/Item", tree.SourceHints!);
        Assert.Null(tree.StaticConnection(analysis, "/In/Item", "/Out/Root"));
        var connection = tree.StaticConnection(analysis, "/In/Item", "/Out/Row");
        Assert.NotNull(connection);
        Assert.Equal(".", connection.SourcePath);
        var xslt = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(xslt, xml));
        Assert.Equal(new[] { "A", "B" }, output.Root!.Elements("Row").Select(row => row.Value));
    }

    [Fact]
    public void StaticConnection_AmbiguousRepeatedAncestorDoesNotSupplyHints()
    {
        var analysis = Analyze("<Out><xsl:for-each select='/In/Item'><Value/></xsl:for-each></Out>");
        var repeated = new XmlSchemaFieldViewModel("/In/Item", "/In/Item", false, true, true, false, null, SelfRepeating: true);
        var value = new XmlSchemaFieldViewModel("/In/Item/Value", "/In/Item/Value", true, true, true, false, null);
        var schema = new XmlSchemaTreeViewModel(new Dictionary<string, string>(), [new("In", "/In", [repeated, repeated, value])]);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), schema);
        Assert.DoesNotContain("/In/Item/Value", tree.SourceHints!);
        Assert.Null(tree.StaticConnection(analysis, "/In/Item/Value", "/Out/Value"));
    }

    [Fact]
    public void StaticConnection_UsesOnlyUniqueSupportedInspectedSourceFields()
    {
        var analysis = Analyze("<Out><Empty/><Blocked xmlns:s='urn:other'/><Duplicate/><Duplicate/><xsl:if test='/In/Flag'><Conditional/></xsl:if></Out>");
        var fields = new[]
        {
            new XmlSchemaFieldViewModel("/p:In/p:Value", "/In/Value", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:In/@p:code", "/In/@code", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:In/p:Repeated", "/In/Repeated", true, true, true, false, null),
            new XmlSchemaFieldViewModel("/p:In/p:Duplicate", "/In/Duplicate", true, true, false, false, null),
            new XmlSchemaFieldViewModel("/p:In/p:Duplicate", "/In/Duplicate", false, true, false, false, "ambiguous"),
            new XmlSchemaFieldViewModel("/unknown:In/Value", "/In/Value", true, true, false, false, null)
        };
        var schema = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["p"] = "urn:source" },
            [new("Input", "/p:In", fields)]);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), schema);
        Assert.Equal(["/{urn:source}In/{urn:source}Value", "/{urn:source}In/@{urn:source}code"], tree.SourceHints);
        var connection = tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Value", "/Out/Empty");
        Assert.NotNull(connection);
        Assert.Equal("/s:In/s:Value", connection.SourcePath);
        Assert.Null(tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Repeated", "/Out/Empty"));
        Assert.Null(tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Duplicate", "/Out/Empty"));
        var blocked = tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Value", "/Out/Blocked");
        Assert.NotNull(blocked);
        Assert.Equal("/src1:In/src1:Value", blocked.SourcePath);
        Assert.Equal("urn:source", blocked.Namespaces!["src1"]);
        Assert.Null(tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Value", "/Out/Duplicate"));
        Assert.NotNull(tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Value", "/Out/Conditional"));
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath)), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("mapped", System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In xmlns='urn:source'><Value>mapped</Value></In>")).Root!.Element("Empty")!.Value);
    }

    [Fact]
    public void StaticConnection_SampleHintsExpandNamespacesAndMergeWithSchema()
    {
        var analysis = Analyze("<Out><Empty/></Out>");
        var sample = XmlMappingGraph.InferTree("<In xmlns='urn:source' xmlns:a='urn:attribute' a:code='x'><Value>one</Value><Repeated/><Repeated/></In>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        Assert.NotNull(sample);
        var schema = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["p"] = "urn:source" },
            [new("Input", "/p:In", [new("/p:In/p:Value", "/In/Value", true, true, false, false, null)])]);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), schema, sample);
        Assert.Single(tree.SourceHints!, path => path == "/{urn:source}In/{urn:source}Value");
        Assert.Contains("/{urn:source}In/@{urn:attribute}code", tree.SourceHints!);
        Assert.Contains("/{urn:source}In/{urn:source}Repeated", tree.SourceHints!);
        Assert.Null(tree.StaticConnection(analysis, "/{urn:source}In/{urn:source}Repeated", "/Out/Empty"));
        var connection = tree.StaticConnection(analysis, "/{urn:source}In/@{urn:attribute}code", "/Out/Empty");
        Assert.NotNull(connection);
        Assert.Equal("urn:attribute", connection.Namespaces!["src1"]);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("x", System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In xmlns='urn:source' xmlns:a='urn:attribute' a:code='x'/>")).Root!.Element("Empty")!.Value);
    }

    [Fact]
    public void StaticConnection_SampleScalarRootIsAvailableButComplexRootIsNot()
    {
        var analysis = Analyze("<Out><Empty/></Out>");
        var scalar = XmlMappingGraph.InferTree("<Value xmlns='urn:source' code='x'>text</Value>", new Dictionary<string, string>(), out var error);
        Assert.Null(error);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: scalar);
        Assert.NotNull(tree.StaticConnection(analysis, "/{urn:source}Value", "/Out/Empty"));
        var complex = XmlMappingGraph.InferTree("<Value xmlns='urn:source'><Child/></Value>", new Dictionary<string, string>(), out error);
        Assert.Null(error);
        tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), sampleTree: complex);
        Assert.DoesNotContain("/{urn:source}Value", tree.SourceHints!);
    }

    [Fact]
    public void StaticConnection_ResolvesTargetPrefixesAndAvoidsShadowedBindings()
    {
        var analysis = Analyze("<Out><Existing><xsl:value-of select='/s:In/s:Value'/></Existing><Blocked xmlns:s='urn:other'/><Allowed xmlns:s='urn:other' xmlns:a='urn:source'/></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        const string source = "/{urn:source}In/{urn:source}Value";
        var blocked = tree.StaticConnection(analysis, source, "/Out/Blocked");
        Assert.NotNull(blocked);
        Assert.Equal("/src1:In/src1:Value", blocked.SourcePath);
        Assert.Equal("urn:source", blocked.Namespaces!["src1"]);
        var blockedProposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(blocked.Id, blocked.SourcePath, blocked.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        Assert.Equal("mapped", System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(blockedProposal, "<In xmlns='urn:source'><Value>mapped</Value></In>")).Root!.Element("Blocked")!.Value);
        var connection = tree.StaticConnection(analysis, source, "/Out/Allowed");
        Assert.NotNull(connection);
        Assert.Equal("/a:In/a:Value", connection.SourcePath);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<In xmlns='urn:source'><Value>mapped</Value></In>"));
        Assert.Equal("mapped", output.Root!.Element("Allowed")!.Value);
    }

    [Fact]
    public void StaticConnection_RestoresEscapedNamespaceUrisAndAttributePaths()
    {
        var analysis = Analyze("<Out xmlns:p='https://example.test/a~b'><Existing><xsl:value-of select='/p:In/@p:code'/></Existing><Empty/></Out>");
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>());
        var connection = tree.StaticConnection(analysis, "/{https:~1~1example.test~1a~0b}In/@{https:~1~1example.test~1a~0b}code", "/Out/Empty");
        Assert.NotNull(connection);
        Assert.Equal("/p:In/@p:code", connection.SourcePath);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = System.Xml.Linq.XDocument.Parse(XsltVisualProposalTests.Preview(proposal, "<p:In xmlns:p='https://example.test/a~b' p:code='ABC'/>"));
        Assert.Equal("ABC", output.Root!.Element("Empty")!.Value);
    }

    [Fact]
    public void StaticConnection_GeneratesDistinctLocalPrefixesForEscapedNamespaceUris()
    {
        var analysis = Analyze("<Out xmlns:src1='urn:occupied'><Empty/></Out>");
        var schema = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["n"] = "https://example.test/a~b", ["a"] = "urn:attribute" },
            [new("Input", "/n:In", [new("/n:In/@a:code", "/In/@code", true, true, false, false, null)])]);
        var tree = XsltTreeMappingProjection.Build(analysis, new Dictionary<string, string>(), schema);
        var connection = tree.StaticConnection(analysis, "/{https:~1~1example.test~1a~0b}In/@{urn:attribute}code", "/Out/Empty");
        Assert.NotNull(connection);
        Assert.Equal("/src2:In/@src3:code", connection.SourcePath);
        Assert.Equal("https://example.test/a~b", connection.Namespaces!["src2"]);
        Assert.Equal("urn:attribute", connection.Namespaces["src3"]);
        var proposal = Service.Mapping.XsltVisualProposal.Analyze(new(analysis.ProposedXslt!, Connection: new(connection.Id, connection.SourcePath, connection.Namespaces)), TestContext.Current.CancellationToken).ProposedXslt!;
        var output = XsltVisualProposalTests.Preview(proposal, "<In xmlns='https://example.test/a~b' xmlns:a='urn:attribute' a:code='ABC'/>");
        Assert.Equal("ABC", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Empty")!.Value);
        Assert.DoesNotContain("urn:attribute", output, StringComparison.Ordinal);
        Assert.DoesNotContain("https://example.test/a~b", output, StringComparison.Ordinal);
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
        => AnalyzeOutput("<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:s='urn:source'><xsl:template match='" + match + "'>" + body + "</xsl:template></xsl:stylesheet>");

    private static XsltVisualProposalResponseViewModel AnalyzeOutput(string source)
    {
        var result = XsltVisualProposalTests.Analyze(source);
        return new(result.Classification, result.Diagnostics,
            result.Outline.Select(node => new XsltVisualOutlineViewModel(node.Depth, node.Label, node.Line)).ToArray(),
            result.Fields.Select(field => new XsltVisualFieldViewModel(field.Id, field.Label, field.Value, field.Line, field.NodeIndex, field.CanConnect, field.Transform)).ToArray(), result.ProposedXslt);
    }
}
