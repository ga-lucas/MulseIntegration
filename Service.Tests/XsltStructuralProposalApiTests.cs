using System.Net;
using System.Net.Http.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.CompatibilityPack;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Mapping;
using Service.Middleware;
using Service.Models;

namespace Service.Tests;

public sealed class XsltStructuralProposalApiTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string Source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Item/><Item/></Result></xsl:template></xsl:stylesheet>";
    private const string Schema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Item' type='xs:string' minOccurs='0'/><xs:element name='Added' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";

    [Fact]
    public void RepeatHandles_BindOperationOwnerRevisionSourceAndPath()
    {
        var provider = new EphemeralDataProtectionProvider();
        var service = new XsltStructuralProposal(provider);
        var analysis = service.Analyze(new(Source, "draft/a", 5, SourcePath: "/Input/Item", StaticRootRepeatOnly: true), Token);
        var target = Assert.Single(analysis.Parents, item => item.Path == "/Result/Item[2]");
        var request = new XsltStructuralRepeatRequest(Source, "draft/a", 5, analysis.AnalysisId, target.Handle, "/Input/Item");
        var proposed = XDocument.Parse(service.Repeat(request, Token).ProposedXslt);
        Assert.Single(proposed.Descendants(XName.Get("for-each", "http://www.w3.org/1999/XSL/Transform")));
        foreach (var stale in new[]
        {
            request with { Owner = "draft/b" }, request with { Revision = 6 }, request with { Xslt = Source + " " },
            request with { AnalysisId = Guid.NewGuid() }, request with { SourcePath = "/Input/Other" },
            request with { ElementHandle = "forged" }
        })
            Assert.Throws<ArgumentException>(() => service.Repeat(stale, Token));
        Assert.Throws<ArgumentException>(() => service.Analyze(new(Source, "draft/a", 5, Schema, SourcePath: "/Input/Item", StaticRootRepeatOnly: true), Token));
        Assert.Throws<ArgumentException>(() => service.Analyze(new(Source, "draft/a", 5, SourcePath: "/Input/@Item", StaticRootRepeatOnly: true), Token));
        var ordinary = service.Analyze(new(Source, "draft/a", 5), Token);
        var ordinaryTarget = ordinary.Parents.First(item => item.Name == "Item");
        Assert.Throws<ArgumentException>(() => service.Repeat(request with { AnalysisId = ordinary.AnalysisId, ElementHandle = ordinaryTarget.Handle }, Token));
        Assert.Throws<ArgumentException>(() => service.Append(new(Source, "draft/a", 5, analysis.AnalysisId, target.Handle, "Added"), Token));
        Assert.Throws<ArgumentException>(() => new XsltStructuralProposal(new EphemeralDataProtectionProvider()).Repeat(request, Token));
        var protector = provider.CreateProtector("Mulse.Xslt.StructuralParent.v1").ToTimeLimitedDataProtector();
        var expired = protector.Protect(protector.Unprotect(target.Handle), DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Throws<ArgumentException>(() => service.Repeat(request with { ElementHandle = expired }, Token));
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => service.Repeat(request, cancelled.Token));
    }

    [Fact]
    public void RepeatHandles_BindEmptyLiteralAttributeToExactSource()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><Row code=''><Value/></Row></Result></xsl:template></xsl:stylesheet>";
        var service = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var analysis = service.Analyze(new(source, "owner", 1, SourcePath: "/Input/Item", StaticRootRepeatOnly: true), Token);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        var request = new XsltStructuralRepeatRequest(source, "owner", 1, analysis.AnalysisId, row.Handle, "/Input/Item");
        var result = XDocument.Parse(service.Repeat(request, Token).ProposedXslt);
        Assert.Equal("", result.Descendants("Row").Single().Attribute("code")!.Value);
        Assert.Throws<ArgumentException>(() => service.Repeat(request with { Xslt = source.Replace("code=''", "code='changed'", StringComparison.Ordinal) }, Token));
    }

    [Fact]
    public void RepeatHandles_BindNamespaceDeclarationsAndRejectInvalidBindings()
    {
        var service = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var bindings = new Dictionary<string, string> { ["src1"] = "urn:input" };
        var analysis = service.Analyze(new(Source, "owner", 1, SourcePath: "/src1:Input/src1:Item", StaticRootRepeatOnly: true, RepeatNamespaces: bindings), Token);
        var target = analysis.Parents.First(item => item.Name == "Item");
        var request = new XsltStructuralRepeatRequest(Source, "owner", 1, analysis.AnalysisId, target.Handle, "/src1:Input/src1:Item", bindings);
        Assert.Contains("exclude-result-prefixes=\"src1\"", service.Repeat(request, Token).ProposedXslt);
        Assert.Throws<ArgumentException>(() => service.Repeat(request with { RepeatNamespaces = new Dictionary<string, string> { ["src1"] = "urn:other" } }, Token));
        Assert.Throws<ArgumentException>(() => service.Repeat(request with { RepeatNamespaces = null }, Token));
        Assert.Throws<ArgumentException>(() => service.Analyze(new(Source, "owner", 1, SourcePath: "/src1:Input", StaticRootRepeatOnly: true, RepeatNamespaces: new Dictionary<string, string> { ["unused"] = "urn:input" }), Token));
        Assert.Throws<ArgumentException>(() => service.Analyze(new(Source, "owner", 1, RepeatNamespaces: bindings), Token));
    }

    [Fact]
    public void NestedRepeatHandles_BindRelativePathAndRejectAbsoluteLoopEscape()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><xsl:for-each select='/Input/Group'><Group><Row/></Group></xsl:for-each></Result></xsl:template></xsl:stylesheet>";
        var service = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var analysis = service.Analyze(new(source, "owner", 1, SourcePath: "Item", StaticRootRepeatOnly: true), Token);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        var request = new XsltStructuralRepeatRequest(source, "owner", 1, analysis.AnalysisId, row.Handle, "Item");
        var result = XDocument.Parse(service.Repeat(request, Token).ProposedXslt);
        Assert.Equal("Item", (string?)result.Descendants("Row").Single().Parent!.Attribute("select"));
        Assert.Throws<ArgumentException>(() => service.Repeat(request with { SourcePath = "Other" }, Token));
        var absolute = service.Analyze(new(source, "owner", 1, SourcePath: "/Input/Group/Item", StaticRootRepeatOnly: true), Token);
        var absoluteRow = Assert.Single(absolute.Parents, item => item.Name == "Row");
        Assert.Throws<ArgumentException>(() => service.Repeat(new(source, "owner", 1, absolute.AnalysisId, absoluteRow.Handle, "/Input/Group/Item"), Token));
    }

    [Fact]
    public void NestedAppendHandles_RejectSchemaChangesAndStaleOwners()
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><xsl:for-each select='/Input/Item'><Row/></xsl:for-each></Result></xsl:template></xsl:stylesheet>";
        var service = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var analysis = service.Analyze(new(source, "owner", 1, StaticRootOnly: true), Token);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        var request = new XsltStructuralAppendRequest(source, "owner", 1, analysis.AnalysisId, row.Handle, "Added", StaticRootOnly: true);
        var proposal = XDocument.Parse(service.Append(request, Token).ProposedXslt);
        Assert.Single(proposal.Descendants("Row").Single().Elements("Added"));
        Assert.Throws<ArgumentException>(() => service.Append(request with { Owner = "other" }, Token));
        Assert.Throws<ArgumentException>(() => service.Append(request with { TargetSchema = Schema }, Token));
        var schemaAnalysis = service.Analyze(new(source, "owner", 1, Schema, StaticRootOnly: true), Token);
        Assert.DoesNotContain(schemaAnalysis.Parents, item => item.Name == "Row");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\n ")]
    [InlineData("Text & <literal> é")]
    public async Task AppendLiteral_PreservesExactTextInsideRepeatAndRejectsInvalidInput(string literal)
    {
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:output omit-xml-declaration='yes'/><xsl:template match='/'><Result><xsl:for-each select='/Input/Item'><Row/></xsl:for-each></Result></xsl:template></xsl:stylesheet>";
        var service = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var analysis = service.Analyze(new(source, "owner", 1, StaticRootOnly: true), Token);
        var row = Assert.Single(analysis.Parents, item => item.Name == "Row");
        var request = new XsltStructuralAppendRequest(source, "owner", 1, analysis.AnalysisId, row.Handle, "Value", StaticRootOnly: true, LiteralText: literal);
        var proposal = service.Append(request, Token).ProposedXslt;
        var batch = new IntegrationBatch([new("input.xml", BinaryData.FromString("<Input><Item/><Item/></Input>"), "application/xml", new Dictionary<string, string>())]);
        var output = await new XsltRenderModule().RenderAsync(new("test", "literal-output", DateTimeOffset.UtcNow), batch,
            new() { Module = "xslt-render", Settings = new() { ["xsltText"] = proposal } }, Token);
        var rows = XDocument.Parse(Assert.Single(output.Payloads).GetText(), LoadOptions.PreserveWhitespace).Root!.Elements("Row");
        Assert.Equal(new[] { literal, literal }, rows.Select(item => item.Element("Value")!.Value));
        Assert.Throws<ArgumentException>(() => service.Append(request with { LiteralText = "invalid\0text" }, Token));
        Assert.Throws<ArgumentException>(() => service.Append(request with { LiteralText = "line\rbreak" }, Token));
        Assert.Throws<ArgumentException>(() => service.Append(request with { LiteralText = new string('x', 65_537) }, Token));
        Assert.Throws<ArgumentException>(() => service.Append(request with { Revision = 2 }, Token));
    }

    [Fact]
    public void ConnectionAnalysis_OnlyReturnsExactExpandedSchemaPathAndKeepsDuplicatesDistinct()
    {
        const string inputSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string targetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:out' elementFormDefault='qualified'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Group'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/><xs:element name='Other' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>";
        const string source = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:o='urn:out' xmlns:q='urn:other'><xsl:template match='/'><o:Result><o:Group><o:Value/><o:Other/><q:Value/><o:Value/></o:Group></o:Result></xsl:template></xsl:stylesheet>";
        var target = XmlSchemaInspector.Analyze([targetSchema], Token).Roots.Single().Fields.Single(field => field.LocalPath == "/Result/Group/Value");
        var service = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var request = new XsltStructuralAnalysisRequest(source, "owner", 1, targetSchema, StaticRootConnectOnly: true,
            SourceSchema: inputSchema, SourcePath: "/Input/Value", TargetPath: target.Path);

        var result = service.Analyze(request, Token);

        Assert.Equal(2, result.Parents.Count);
        Assert.All(result.Parents, item => Assert.Equal("{urn:out}Value", item.Name));
        Assert.NotEqual(result.Parents[0].Handle, result.Parents[1].Handle);
        Assert.NotEqual(result.Parents[0].NodeIndex, result.Parents[1].NodeIndex);
        var onlyOther = XmlSchemaInspector.Analyze([targetSchema], Token).Roots.Single().Fields.Single(field => field.LocalPath == "/Result/Group/Other");
        Assert.Equal("{urn:out}Other", Assert.Single(service.Analyze(request with { TargetPath = onlyOther.Path }, Token).Parents).Name);
        Assert.Throws<ArgumentException>(() => service.Analyze(request with { SourceSchema = inputSchema.Replace("xs:string", "xs:int", StringComparison.Ordinal) }, Token));
        Assert.Throws<ArgumentException>(() => service.Analyze(request with { TargetPath = "/missing:Result/missing:Value" }, Token));
        Assert.Equal(source, XsltVisualProposalTests.Analyze(source).ProposedXslt);
    }

    [Fact]
    public async Task HttpProposal_UsesExactAnalysisOwnerRevisionSourceAndSchema()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<IFlowDesignService>(_ => throw new InvalidOperationException("Structural proposals do not create or analyze flows."));
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        ApiTestValidation.Register(builder.Services);
        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.MapDesignerEndpoints();
        await app.StartAsync(Token);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            const string analyzeUrl = "/api/flow-designer/xslt/structure/analyze";
            const string appendUrl = "/api/flow-designer/xslt/structure/append";
            using var analyzed = await http.PostAsJsonAsync(analyzeUrl, new XsltStructuralAnalysisRequest(Source, "draft/a", 5), Token);
            Assert.True(analyzed.StatusCode == HttpStatusCode.OK, await analyzed.Content.ReadAsStringAsync(Token));
            Assert.True(analyzed.Headers.CacheControl?.NoStore);
            var analysis = Assert.IsType<XsltStructuralAnalysisResponse>(await analyzed.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var parents = analysis.Parents.Where(parent => parent.Name == "Item").ToArray();
            Assert.Equal(2, parents.Length);
            Assert.NotEqual(parents[0].Handle, parents[1].Handle);
            Assert.NotEqual(parents[0].NodeIndex, parents[1].NodeIndex);
            var request = new XsltStructuralAppendRequest(Source, "draft/a", 5, analysis.AnalysisId, parents[1].Handle, "Added");
            using var proposed = await http.PostAsJsonAsync(appendUrl, request, Token);
            Assert.Equal(HttpStatusCode.OK, proposed.StatusCode);
            Assert.True(proposed.Headers.CacheControl?.NoStore);
            var result = Assert.IsType<XsltStructuralAppendResponse>(await proposed.Content.ReadFromJsonAsync<XsltStructuralAppendResponse>(Token));
            var items = XDocument.Parse(result.ProposedXslt).Descendants("Item").ToArray();
            Assert.Empty(items[0].Elements());
            Assert.Single(items[1].Elements("Added"));
            Assert.Equal(Source, XsltVisualProposalTests.Analyze(Source).ProposedXslt);
            var client = new MulseApiClient(http);
            var typedAnalysis = await client.AnalyzeXsltStructureAsync(new(Source, "draft/a", 5), Token);
            var typedParent = Assert.Single(typedAnalysis.Parents, item => item.Name == "Result");
            var typedRequest = new XsltStructuralAppendRequestViewModel(Source, "draft/a", 5, typedAnalysis.AnalysisId, typedParent.Handle, "Added", LiteralText: "literal & text");
            var typedProposal = await client.ProposeXsltAppendAsync(typedRequest, Token);
            Assert.Equal("literal & text", XDocument.Parse(typedProposal.ProposedXslt).Descendants("Result").Single().Element("Added")!.Value);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ProposeXsltAppendAsync(typedRequest with { Revision = 6 }, Token));

            using var otherResponse = await http.PostAsJsonAsync(analyzeUrl, new XsltStructuralAnalysisRequest(Source, "draft/a", 5), Token);
            var other = Assert.IsType<XsltStructuralAnalysisResponse>(await otherResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            foreach (var stale in new[]
            {
                request with { Xslt = Source + " " }, request with { Owner = "draft/b" }, request with { Revision = 6 },
                request with { AnalysisId = other.AnalysisId }, request with { TargetSchema = Schema },
                request with { ParentHandle = "invalid" }, request with { ParentHandle = new string('x', 4097) },
                request with { ParentHandle = parents[1].Handle[..20] + (parents[1].Handle[20] == 'A' ? "B" : "A") + parents[1].Handle[21..] }
            })
            {
                using var rejected = await http.PostAsJsonAsync(appendUrl, stale, Token);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.DoesNotContain("proposedXslt", await rejected.Content.ReadAsStringAsync(Token), StringComparison.OrdinalIgnoreCase);
            }

            var schemaSource = Source.Replace("<Item/><Item/>", "<Item/>", StringComparison.Ordinal);
            using var schemaResponse = await http.PostAsJsonAsync(analyzeUrl, new XsltStructuralAnalysisRequest(schemaSource, "draft/a", 5, Schema), Token);
            var schemaAnalysis = Assert.IsType<XsltStructuralAnalysisResponse>(await schemaResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var root = Assert.Single(schemaAnalysis.Parents, parent => parent.Name == "Result");
            var schemaRequest = new XsltStructuralAppendRequest(schemaSource, "draft/a", 5, schemaAnalysis.AnalysisId, root.Handle, "Added", Schema);
            using var schemaProposal = await http.PostAsJsonAsync(appendUrl, schemaRequest, Token);
            Assert.Equal(HttpStatusCode.OK, schemaProposal.StatusCode);
            using var changedSchema = await http.PostAsJsonAsync(appendUrl, schemaRequest with { TargetSchema = Schema + " " }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, changedSchema.StatusCode);
            using var removedSchema = await http.PostAsJsonAsync(appendUrl, schemaRequest with { TargetSchema = null }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, removedSchema.StatusCode);

            using var boundedResponse = await http.PostAsJsonAsync(analyzeUrl, new XsltStructuralAnalysisRequest(Source, "draft/a", 5, StaticRootOnly: true), Token);
            var bounded = Assert.IsType<XsltStructuralAnalysisResponse>(await boundedResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var boundedRoot = Assert.Single(bounded.Parents, parent => parent.Name == "Result");
            var boundedRequest = new XsltStructuralAppendRequest(Source, "draft/a", 5, bounded.AnalysisId, boundedRoot.Handle, "Added", StaticRootOnly: true);
            using var boundedProposal = await http.PostAsJsonAsync(appendUrl, boundedRequest, Token);
            Assert.Equal(HttpStatusCode.OK, boundedProposal.StatusCode);
            using var changedMode = await http.PostAsJsonAsync(appendUrl, boundedRequest with { StaticRootOnly = false }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, changedMode.StatusCode);
            using var addedSchema = await http.PostAsJsonAsync(appendUrl, boundedRequest with { TargetSchema = Schema }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, addedSchema.StatusCode);
            Assert.Contains(bounded.Parents, parent => parent.Path == "/Result/Item[1]");
            Assert.Contains(bounded.Parents, parent => parent.Path == "/Result/Item[2]");

            const string removeUrl = "/api/flow-designer/xslt/structure/remove";
            using var removalAnalysisResponse = await http.PostAsJsonAsync(analyzeUrl,
                new XsltStructuralAnalysisRequest(Source, "draft/a", 5, StaticRootRemovalOnly: true), Token);
            var removalAnalysis = Assert.IsType<XsltStructuralAnalysisResponse>(await removalAnalysisResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var removalTarget = removalAnalysis.Parents.First(parent => parent.Name == "Item");
            var removalRequest = new XsltStructuralRemoveRequest(Source, "draft/a", 5, removalAnalysis.AnalysisId, removalTarget.Handle);
            using var removalResponse = await http.PostAsJsonAsync(removeUrl, removalRequest, Token);
            Assert.Equal(HttpStatusCode.OK, removalResponse.StatusCode);
            Assert.True(removalResponse.Headers.CacheControl?.NoStore);
            var removal = Assert.IsType<XsltStructuralAppendResponse>(await removalResponse.Content.ReadFromJsonAsync<XsltStructuralAppendResponse>(Token));
            Assert.Single(XDocument.Parse(removal.ProposedXslt).Descendants("Item"));
            using var wrongMode = await http.PostAsJsonAsync(appendUrl, new XsltStructuralAppendRequest(Source, "draft/a", 5,
                removalAnalysis.AnalysisId, removalTarget.Handle, "Added", StaticRootRemovalOnly: true), Token);
            Assert.Equal(HttpStatusCode.BadRequest, wrongMode.StatusCode);
            using var wrongOwner = await http.PostAsJsonAsync(removeUrl, removalRequest with { Owner = "draft/other" }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, wrongOwner.StatusCode);
            var typedRemovalAnalysis = await client.AnalyzeXsltStructureAsync(new(Source, "draft/a", 5, StaticRootRemovalOnly: true), Token);
            var typedTarget = typedRemovalAnalysis.Parents.First(parent => parent.Name == "Item");
            var typedRemoval = await client.ProposeXsltRemoveAsync(new(Source, "draft/a", 5, typedRemovalAnalysis.AnalysisId, typedTarget.Handle), Token);
            Assert.Single(XDocument.Parse(typedRemoval.ProposedXslt).Descendants("Item"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ProposeXsltRemoveAsync(
                new(Source, "draft/a", 6, typedRemovalAnalysis.AnalysisId, typedTarget.Handle), Token));

            const string connectionSourceSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:input' xmlns:i='urn:input' elementFormDefault='qualified'><xs:element name='Input'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
            const string connectionTargetSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Value' type='xs:string'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
            const string connectionSource = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:i='urn:input'><xsl:template match='/'><Result><Value/></Result></xsl:template></xsl:stylesheet>";
            var sourcePath = Service.Mapping.XmlSchemaInspector.Analyze([connectionSourceSchema], Token).Roots.Single().Fields.Single(field => field.LocalPath == "/Input/Value").Path;
            var targetPath = Service.Mapping.XmlSchemaInspector.Analyze([connectionTargetSchema], Token).Roots.Single().Fields.Single(field => field.LocalPath == "/Result/Value").Path;
            using var connectionAnalysisResponse = await http.PostAsJsonAsync(analyzeUrl, new XsltStructuralAnalysisRequest(connectionSource, "draft/a", 9,
                connectionTargetSchema, StaticRootConnectOnly: true, SourceSchema: connectionSourceSchema, SourcePath: sourcePath, TargetPath: targetPath), Token);
            var connectionAnalysis = Assert.IsType<XsltStructuralAnalysisResponse>(await connectionAnalysisResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var connectionTarget = Assert.Single(connectionAnalysis.Parents, parent => parent.Name == "Value");
            var connectionRequest = new XsltStructuralConnectRequest(connectionSource, "draft/a", 9, connectionAnalysis.AnalysisId,
                connectionTarget.Handle, connectionSourceSchema, sourcePath, connectionTargetSchema, targetPath);
            const string connectUrl = "/api/flow-designer/xslt/structure/connect";
            using var connectionResponse = await http.PostAsJsonAsync(connectUrl, connectionRequest, Token);
            Assert.Equal(HttpStatusCode.OK, connectionResponse.StatusCode);
            Assert.True(connectionResponse.Headers.CacheControl?.NoStore);
            var connection = Assert.IsType<XsltStructuralAppendResponse>(await connectionResponse.Content.ReadFromJsonAsync<XsltStructuralAppendResponse>(Token));
            Assert.Contains("/i:Input/i:Value", connection.ProposedXslt);
            using var changedConnectionSchema = await http.PostAsJsonAsync(connectUrl, connectionRequest with { SourceSchema = connectionSourceSchema + " " }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, changedConnectionSchema.StatusCode);
            using var changedConnectionPath = await http.PostAsJsonAsync(connectUrl, connectionRequest with { SourcePath = "/Input/Other" }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, changedConnectionPath.StatusCode);
            var typedConnection = await client.ProposeXsltConnectAsync(new(connectionSource, "draft/a", 9, connectionAnalysis.AnalysisId,
                connectionTarget.Handle, connectionSourceSchema, sourcePath, connectionTargetSchema, targetPath), Token);
            Assert.Contains("/i:Input/i:Value", typedConnection.ProposedXslt);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.ProposeXsltConnectAsync(
                new(connectionSource, "draft/a", 10, connectionAnalysis.AnalysisId, connectionTarget.Handle,
                    connectionSourceSchema, sourcePath, connectionTargetSchema, targetPath), Token));

            const string reorderSource = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'><Result><A/><B/></Result></xsl:template></xsl:stylesheet>";
            const string reorderSchema = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='A' type='xs:string' minOccurs='0'/><xs:element name='B' type='xs:string' minOccurs='0'/></xs:sequence></xs:complexType></xs:element></xs:schema>";
            using var reorderAnalysisResponse = await http.PostAsJsonAsync(analyzeUrl,
                new XsltStructuralAnalysisRequest(reorderSource, "draft/a", 14, StaticRootReorderOnly: true), Token);
            var reorderAnalysis = Assert.IsType<XsltStructuralAnalysisResponse>(await reorderAnalysisResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var reorderA = Assert.Single(reorderAnalysis.Parents, item => item.Name == "A");
            var reorderB = Assert.Single(reorderAnalysis.Parents, item => item.Name == "B");
            const string reorderUrl = "/api/flow-designer/xslt/structure/reorder";
            var reorderRequest = new XsltStructuralReorderRequest(reorderSource, "draft/a", 14, reorderAnalysis.AnalysisId, reorderB.Handle, reorderA.Handle);
            using var reorderResponse = await http.PostAsJsonAsync(reorderUrl, reorderRequest, Token);
            Assert.Equal(HttpStatusCode.OK, reorderResponse.StatusCode);
            Assert.True(reorderResponse.Headers.CacheControl?.NoStore);
            var reordered = Assert.IsType<XsltStructuralAppendResponse>(await reorderResponse.Content.ReadFromJsonAsync<XsltStructuralAppendResponse>(Token));
            Assert.Equal(new[] { "B", "A" }, XDocument.Parse(reordered.ProposedXslt).Descendants("Result").Single().Elements().Select(item => item.Name.LocalName));
            using var alteredSchema = await http.PostAsJsonAsync(reorderUrl, reorderRequest with { TargetSchema = reorderSchema + " " }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, alteredSchema.StatusCode);
            using var mismatchedHandles = await http.PostAsJsonAsync(reorderUrl, reorderRequest with { AdjacentHandle = parents[0].Handle }, Token);
            Assert.Equal(HttpStatusCode.BadRequest, mismatchedHandles.StatusCode);
            var typedReorderAnalysis = await client.AnalyzeXsltStructureAsync(new(reorderSource, "draft/a", 14, StaticRootReorderOnly: true), Token);
            var typedA = Assert.Single(typedReorderAnalysis.Parents, item => item.Name == "A");
            var typedB = Assert.Single(typedReorderAnalysis.Parents, item => item.Name == "B");
            var typedReorder = await client.ProposeXsltReorderAsync(new(reorderSource, "draft/a", 14, typedReorderAnalysis.AnalysisId, typedB.Handle, typedA.Handle), Token);
            Assert.Equal(new[] { "B", "A" }, XDocument.Parse(typedReorder.ProposedXslt).Descendants("Result").Single().Elements().Select(item => item.Name.LocalName));

            using var repeatAnalysisResponse = await http.PostAsJsonAsync(analyzeUrl,
                new XsltStructuralAnalysisRequest(Source, "draft/a", 15, SourcePath: "/Input/Item", StaticRootRepeatOnly: true), Token);
            Assert.Equal(HttpStatusCode.OK, repeatAnalysisResponse.StatusCode);
            var repeatAnalysis = Assert.IsType<XsltStructuralAnalysisResponse>(await repeatAnalysisResponse.Content.ReadFromJsonAsync<XsltStructuralAnalysisResponse>(Token));
            var repeatTarget = Assert.Single(repeatAnalysis.Parents, item => item.Path == "/Result/Item[2]");
            var repeatRequest = new XsltStructuralRepeatRequest(Source, "draft/a", 15, repeatAnalysis.AnalysisId, repeatTarget.Handle, "/Input/Item");
            const string repeatUrl = "/api/flow-designer/xslt/structure/repeat";
            using var repeatResponse = await http.PostAsJsonAsync(repeatUrl, repeatRequest, Token);
            Assert.Equal(HttpStatusCode.OK, repeatResponse.StatusCode);
            Assert.True(repeatResponse.Headers.CacheControl?.NoStore);
            var repeat = Assert.IsType<XsltStructuralAppendResponse>(await repeatResponse.Content.ReadFromJsonAsync<XsltStructuralAppendResponse>(Token));
            Assert.Single(XDocument.Parse(repeat.ProposedXslt).Descendants(XName.Get("for-each", "http://www.w3.org/1999/XSL/Transform")));
            foreach (var stale in new[] { repeatRequest with { SourcePath = "/Input/Other" }, repeatRequest with { Revision = 16 }, repeatRequest with { ElementHandle = "forged" } })
            {
                using var rejected = await http.PostAsJsonAsync(repeatUrl, stale, Token);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.DoesNotContain("proposedXslt", await rejected.Content.ReadAsStringAsync(Token), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally { await app.StopAsync(Token); }
    }

    [Fact]
    public void Handles_CannotBeUsedWithDifferentProtectionKeysAndCancellationPropagates()
    {
        var provider = new EphemeralDataProtectionProvider();
        var first = new XsltStructuralProposal(provider);
        var second = new XsltStructuralProposal(new EphemeralDataProtectionProvider());
        var analysis = first.Analyze(new(Source, "draft/a", 1), Token);
        var parent = Assert.Single(analysis.Parents, item => item.Name == "Result");
        var request = new XsltStructuralAppendRequest(Source, "draft/a", 1, analysis.AnalysisId, parent.Handle, "Added");
        Assert.Throws<ArgumentException>(() => second.Append(request, Token));
        var protector = provider.CreateProtector("Mulse.Xslt.StructuralParent.v1").ToTimeLimitedDataProtector();
        var expired = protector.Protect(protector.Unprotect(parent.Handle), DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Throws<ArgumentException>(() => first.Append(request with { ParentHandle = expired }, Token));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => first.Append(request, cancellation.Token));
        Assert.Throws<OperationCanceledException>(() => first.Analyze(new(Source, "draft/a", 1), cancellation.Token));
    }
}
