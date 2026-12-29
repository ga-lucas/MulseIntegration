using System.Text.Json;
using System.Xml.Linq;
using Mulse.CompatibilityPack;
using Mulse.Modules.Mapping;
using System.Reflection;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Service.BizTalkImport;
using Service.Models;

namespace Service.Tests;

public sealed class NativeMapChoiceDerivationTests : IDisposable
{
    private const string Assembly = "Acme.Partner";
    private const string Good = "Acme.Partner.Maps.OrderToResult, Acme.Partner, Version=1.0.0.0, Culture=neutral, PublicKeyToken=0123456789abcdef";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mulse-mapchoice-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task PolicyValues_AreMatchedByTypeAndAssemblyAndConvertedWithoutEmbeddedSchemas()
    {
        var project = WriteProject();
        var literals = Literals(Good, "Acme.Partner.Maps.OrderToResult,Acme.Partner", "Acme.Partner.Maps.OrderToResult, Other.Assembly, Version=1.0.0.0",
            "Acme.Partner.Maps.Missing, Acme.Partner", "Acme.Partner.Maps.Broken, Acme.Partner");

        var result = Derive(project, literals);
        var byValue = result.Report.ToDictionary(item => item.Value);

        Assert.Equal("Converted", byValue[Good].Status);
        Assert.Equal("Converted", byValue["Acme.Partner.Maps.OrderToResult,Acme.Partner"].Status);
        Assert.Equal("NoMatchingMap", byValue["Acme.Partner.Maps.OrderToResult, Other.Assembly, Version=1.0.0.0"].Status);
        Assert.Contains("Acme.Partner", byValue["Acme.Partner.Maps.OrderToResult, Other.Assembly, Version=1.0.0.0"].Detail);
        Assert.Equal("NoMatchingMap", byValue["Acme.Partner.Maps.Missing, Acme.Partner"].Status);
        Assert.Equal("ConversionFailed", byValue["Acme.Partner.Maps.Broken, Acme.Partner"].Status);
        Assert.Contains(byValue[Good].Warnings, warning => warning.Contains("Review proposal only", StringComparison.Ordinal));

        var cases = RenderDispatchDefinition.Read(result.CasesJson);
        Assert.Equal(new[] { Good, "Acme.Partner.Maps.OrderToResult,Acme.Partner" }.Order(StringComparer.Ordinal), cases.Select(entry => entry.Value).Order(StringComparer.Ordinal));
        var entry = cases.Single(candidate => candidate.Value == Good);
        Assert.Equal("structured-xml-map-render", entry.Module);
        Assert.False(entry.Settings.ContainsKey("sourceSchemasJson"));
        Assert.False(entry.Settings.ContainsKey("targetSchemasJson"));
        Assert.Equal("{urn:source}Order", entry.Settings["sourceRoot"]);
        var output = XDocument.Parse(await RunShared(entry, "<Order xmlns='urn:source' code='A'><Id>42</Id></Order>"));
        Assert.Equal("42", output.Root!.Element("Number")!.Value);
    }

    [Fact]
    public void ExplicitChoices_WinAndAreKeptByteForByte()
    {
        var project = WriteProject();
        var explicitJson = JsonSerializer.Serialize(new[] { new RenderDispatchCase { Value = Good, Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = "{}" } } },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var result = Derive(project, Literals(Good), explicitJson);

        Assert.Equal("ExplicitChoice", Assert.Single(result.Report).Status);
        Assert.Equal("{}", Assert.Single(RenderDispatchDefinition.Read(result.CasesJson)).Settings["mappingJson"]);
    }

    [Fact]
    public void SameClassInTwoMapFiles_IsAmbiguousAndGetsNoChoice()
    {
        var project = WriteProject();
        var other = Path.Combine(_directory, "Other");
        Directory.CreateDirectory(Path.Combine(other, "Maps"));
        File.WriteAllText(Path.Combine(other, "Other.btproj"), Project("Maps\\OrderToResult.btm", "OrderToResult"));
        File.Copy(Path.Combine(_directory, "Maps", "OrderToResult.btm"), Path.Combine(other, "Maps", "OrderToResult.btm"));

        var result = Derive(project, Literals(Good), projects: [project, Path.Combine(other, "Other.btproj")]);

        Assert.Equal("AmbiguousMap", Assert.Single(result.Report).Status);
        Assert.Empty(RenderDispatchDefinition.Read(result.CasesJson, allowEmpty: true));
    }

    [Fact]
    public async Task MapWithScriptingFunctoid_IsConvertedWithStubsAndFailsClosedAtRunTime()
    {
        var project = WriteProject();
        string P(string path) => System.Security.SecurityElement.Escape(NativeMapImportTests.Path(path));
        var map = WithReferences("<mapsource><SrcTree RootNode_Name=\"Order\" /><TrgTree RootNode_Name=\"Result\" /><Pages><Page Name=\"p\"><Links>"
            + $"<Link LinkID=\"1\" LinkFrom=\"{P("Order/@code")}\" LinkTo=\"{P("Result/@code")}\" />"
            + $"<Link LinkID=\"2\" LinkFrom=\"{P("Order/Id")}\" LinkTo=\"10\" /><Link LinkID=\"3\" LinkFrom=\"10\" LinkTo=\"{P("Result/Number")}\" />"
            + "</Links><Functoids><Functoid FunctoidID=\"10\" Functoid-FID=\"260\" X-Cell=\"1\" Y-Cell=\"1\"><Input-Parameters><Parameter Type=\"link\" Value=\"2\" Guid=\"g\" linkIndex=\"0\" /></Input-Parameters>"
            + "<ScripterCode><Script Language=\"CSharp\"><![CDATA[public string Tidy(string a) { return a.Trim(); }]]></Script></ScripterCode></Functoid></Functoids></Page></Pages></mapsource>");
        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), map);

        var result = Derive(project, Literals(Good));

        var item = result.Report.Single();
        Assert.True(item.Status == "ConvertedWithStubs", item.Status + ": " + item.Detail);
        Assert.Contains("Tidy", item.Detail, StringComparison.Ordinal);
        var entry = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson));
        var error = await Assert.ThrowsAsync<ArgumentException>(() => RunShared(entry, "<Order xmlns='urn:source' code='A'><Id>42</Id></Order>"));
        Assert.Contains("unimplemented stub", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ScriptedTargetRecord_DoesNotProduceAnIncompleteSharedChoice(bool useStoredValues)
    {
        var project = WriteProject();
        var target = NativeMapImportTests.TargetXsd.Replace("<xs:element name=\"Text\" type=\"xs:string\" minOccurs=\"0\" />",
            "<xs:element name=\"Row\" minOccurs=\"0\"><xs:complexType><xs:sequence><xs:element name=\"Value\" type=\"xs:string\" /></xs:sequence></xs:complexType></xs:element>", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_directory, "Schemas", "Result.xsd"), target);
        string P(string path) => System.Security.SecurityElement.Escape(NativeMapImportTests.Path(path));
        var map = WithReferences("<mapsource><SrcTree RootNode_Name=\"Order\" /><TrgTree RootNode_Name=\"Result\" /><Pages><Page Name=\"p\"><Links>"
            + $"<Link LinkID=\"1\" LinkFrom=\"{P("Order/Id")}\" LinkTo=\"{P("Result/Number")}\" />"
            + $"<Link LinkID=\"2\" LinkFrom=\"10\" LinkTo=\"{P("Result/Row")}\" />"
            + "</Links><Functoids><Functoid FunctoidID=\"10\" Functoid-FID=\"260\" X-Cell=\"1\" Y-Cell=\"1\"><Input-Parameters />"
            + "<ScripterCode><Script Language=\"Xslt\"><![CDATA[<Row><Value>test</Value></Row>]]></Script></ScripterCode></Functoid></Functoids></Page></Pages></mapsource>");
        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), map);
        var stored = new Dictionary<string, string> { ["unrelated"] = "keep" };
        var importError = Assert.Throws<ArgumentException>(() => Service.Mapping.BizTalkSharedMapConverter.Convert(map, [NativeMapImportTests.SourceXsd], [target], TestContext.Current.CancellationToken));
        Assert.Contains("target records that cannot be converted", importError.Message, StringComparison.Ordinal);

        var result = Derive(project, Literals(Good), stored: useStoredValues ? stored : null);

        var report = Assert.Single(result.Report);
        Assert.Equal("ConversionFailed", report.Status);
        Assert.Contains("target records that cannot be converted", report.Detail, StringComparison.Ordinal);
        Assert.Contains("Row", report.Detail, StringComparison.Ordinal);
        Assert.Contains("manual shared map", report.Detail, StringComparison.Ordinal);
        Assert.Empty(RenderDispatchDefinition.Read(result.CasesJson, allowEmpty: true));
        Assert.Equal("keep", Assert.Single(stored).Value);
    }

    [Fact]
    public async Task MultiInputMap_ResolvesEachPartSchemaByClassNameAndReportsTheAggregateInput()
    {
        var project = WriteProject();
        File.WriteAllText(Path.Combine(_directory, "Schemas", "Extra.xsd"), """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:extra" elementFormDefault="qualified">
              <xs:element name="Extra"><xs:complexType><xs:sequence><xs:element name="Val" type="xs:string" /></xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """);
        File.WriteAllText(project, File.ReadAllText(project).Replace("</ItemGroup>",
            "<Schema Include=\"Schemas\\Extra.xsd\"><Namespace>Acme.Partner.Schemas</Namespace><TypeName>Extra</TypeName></Schema></ItemGroup>", StringComparison.Ordinal));
        const string aggregate = "http://schemas.microsoft.com/BizTalk/2003/aggschema";
        string P(string path) => System.Security.SecurityElement.Escape(NativeMapImportTests.Path(path));
        var wrapper = $"""
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:a="urn:source" xmlns:b="urn:extra" targetNamespace="{aggregate}">
              <xs:import schemaLocation="Acme.Partner.Schemas.Order" namespace="urn:source" />
              <xs:import schemaLocation="Acme.Partner.Schemas.Extra" namespace="urn:extra" />
              <xs:element name="Root"><xs:complexType><xs:sequence>
                <xs:element name="InputMessagePart_0"><xs:complexType><xs:sequence><xs:element ref="a:Order" /></xs:sequence></xs:complexType></xs:element>
                <xs:element name="InputMessagePart_1"><xs:complexType><xs:sequence><xs:element ref="b:Extra" /></xs:sequence></xs:complexType></xs:element>
              </xs:sequence></xs:complexType></xs:element>
            </xs:schema>
            """;
        var map = "<mapsource><SrcTree RootNode_Name=\"Root\">" + wrapper + "</SrcTree><TrgTree RootNode_Name=\"Result\"><Reference Location=\"Acme.Partner.Schemas.Result\" /></TrgTree><Pages><Page Name=\"p\"><Links>"
            + $"<Link LinkID=\"1\" LinkFrom=\"{P("Root/InputMessagePart_0/Order/@code")}\" LinkTo=\"{P("Result/@code")}\" />"
            + $"<Link LinkID=\"2\" LinkFrom=\"{P("Root/InputMessagePart_1/Extra/Val")}\" LinkTo=\"{P("Result/Number")}\" />"
            + "</Links></Page></Pages></mapsource>";
        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), map);

        var result = Derive(project, Literals(Good));

        var item = result.Report.Single();
        Assert.True(item.Status == "Converted", item.Status + ": " + item.Detail);
        Assert.Contains(item.Warnings, warning => warning.Contains("xml-parts-render", StringComparison.Ordinal));
        var entry = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson));
        var output = XDocument.Parse(await RunShared(entry,
            $"<Root xmlns='{aggregate}'><InputMessagePart_0 xmlns=''><Order xmlns='urn:source' code='A'><Id>1</Id></Order></InputMessagePart_0><InputMessagePart_1 xmlns=''><Extra xmlns='urn:extra'><Val>V</Val></Extra></InputMessagePart_1></Root>"));
        Assert.Equal("V", output.Root!.Element("Number")!.Value);
        Assert.Equal("A", output.Root.Attribute("code")!.Value);

        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), map.Replace("Acme.Partner.Schemas.Extra", "Acme.Partner.Schemas.Absent", StringComparison.Ordinal));
        var unresolved = Derive(project, Literals(Good)).Report.Single();
        Assert.Equal("SchemaUnresolved", unresolved.Status);
        Assert.Contains("Acme.Partner.Schemas.Absent", unresolved.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void MapSchemaReferences_CanBeRelativeFilePathsToDeclaredSchemas()
    {
        var project = WriteProject();
        var map = File.ReadAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"))
            .Replace("Acme.Partner.Schemas.Order", @"..\Schemas\Order.xsd", StringComparison.Ordinal)
            .Replace("Acme.Partner.Schemas.Result", @".\..\Schemas\Result.xsd", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), map);

        var item = Derive(project, Literals(Good)).Report.Single();
        Assert.True(item.Status == "Converted", item.Status + ": " + item.Detail);

        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), map.Replace(@"..\Schemas\Order.xsd", @"..\Schemas\Undeclared.xsd", StringComparison.Ordinal));
        Assert.Equal("SchemaUnresolved", Derive(project, Literals(Good)).Report.Single().Status);
        var catalog = BizTalkSchemaSourceCatalog.Read([project]);
        Assert.Null(catalog.ResolveFileReference(Path.Combine(_directory, "Maps"), Path.Combine(_directory, "Schemas", "Order.xsd")));
        Assert.Null(catalog.ResolveFileReference(Path.Combine(_directory, "Maps"), "https://example.test/Order.xsd"));
        Assert.NotNull(catalog.ResolveFileReference(Path.Combine(_directory, "Maps"), "../Schemas/Order.xsd"));
    }

    [Fact]
    public void SchemaImports_CanNameADeclaredSchemaClass_AndUndeclaredOnesAreReported()
    {
        var project = WriteProject();
        File.WriteAllText(Path.Combine(_directory, "Schemas", "Part.xsd"), """
            <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:part" elementFormDefault="qualified">
              <xs:element name="Part" type="xs:string" />
            </xs:schema>
            """);
        File.WriteAllText(project, File.ReadAllText(project).Replace("</ItemGroup>",
            "<Schema Include=\"Schemas\\Part.xsd\"><Namespace>Acme.Partner.Schemas</Namespace><TypeName>Part</TypeName></Schema></ItemGroup>", StringComparison.Ordinal));
        var order = Path.Combine(_directory, "Schemas", "Order.xsd");
        var original = File.ReadAllText(order);
        File.WriteAllText(order, original.Replace("elementFormDefault=\"qualified\">", "elementFormDefault=\"qualified\"><xs:import namespace=\"urn:part\" schemaLocation=\"Acme.Partner.Schemas.Part\" />", StringComparison.Ordinal));
        var catalog = BizTalkSchemaSourceCatalog.Read([project]);
        Assert.Equal(2, catalog.ReadSchemaDocuments(order).Count);

        File.WriteAllText(order, original.Replace("elementFormDefault=\"qualified\">", "elementFormDefault=\"qualified\"><xs:import namespace=\"urn:part\" schemaLocation=\"Product.Schemas.Absent\" />", StringComparison.Ordinal));
        Assert.Contains("not declared by any analyzed project", Assert.Throws<NotSupportedException>(() => catalog.ReadSchemaDocuments(order)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ManyValues_StopAtTheRenderDispatchCaseCapAndReportTheRest()
    {
        var project = WriteProject();
        var values = Enumerable.Range(0, 130).Select(index => $"Acme.Partner.Maps.OrderToResult, Acme.Partner, Version=1.0.{index}.0").ToArray();

        var result = Derive(project, Literals(values), stored: new Dictionary<string, string>());

        Assert.Equal(128, result.Report.Count(item => item.Status == "Converted"));
        Assert.Equal(2, result.Report.Count(item => item.Status == "CapExceeded"));
        Assert.Equal(128, RenderDispatchDefinition.Read(result.CasesJson).Count);
    }

    [Fact]
    public async Task StoredMode_KeepsReferencesInTheCasesAndTheMapsInTheSink_SoManyMapsStaySmall()
    {
        var project = WriteProject();
        var values = Enumerable.Range(0, 128).Select(index => $"Acme.Partner.Maps.OrderToResult, Acme.Partner, Version=1.0.{index}.0").ToArray();
        var stored = new Dictionary<string, string>();

        var result = Derive(project, Literals(values), stored: stored);
        var inline = Derive(project, Literals(values));

        Assert.Equal(256, stored.Count);
        var cases = RenderDispatchDefinition.Read(result.CasesJson);
        Assert.Equal(128, cases.Count);
        Assert.All(cases, entry =>
        {
            var name = BizTalkNativeMapChoiceDeriver.StoredName(entry.Value);
            Assert.Equal("{{config:" + name + "-shared}}", entry.Settings["mappingJson"]);
            Assert.Equal("{{config:" + name + "-shared-shape}}", entry.Settings["shapeJson"]);
        });
        Assert.True(result.CasesJson.Length < inline.CasesJson.Length, "references must be smaller than the embedded maps");
        Assert.DoesNotContain("Number", result.CasesJson, StringComparison.Ordinal);
        Assert.Contains("Number", inline.CasesJson, StringComparison.Ordinal);
        var first = cases[0];
        var firstName = BizTalkNativeMapChoiceDeriver.StoredName(first.Value);
        var resolved = new RenderDispatchCase { Value = first.Value, Module = first.Module, Settings = new(first.Settings) { ["mappingJson"] = stored[firstName + "-shared"], ["shapeJson"] = stored[firstName + "-shared-shape"] } };
        Assert.Equal("42", XDocument.Parse(await RunShared(resolved, "<Order xmlns='urn:source' code='A'><Id>42</Id></Order>")).Root!.Element("Number")!.Value);
        Assert.All(result.Report.Where(item => item.Status == "Converted"), item => Assert.Contains("Stored as config value(s) 'biztalk-map.OrderToResult-", item.Detail, StringComparison.Ordinal));
        Assert.DoesNotContain(inline.Report, item => item.Detail.Contains("config value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StoredDerivedChoiceExecutesThroughDispatchAndDoesNotReuseLegacyValue()
    {
        var legacyName = BizTalkNativeMapChoiceDeriver.StoredName(Good);
        var stored = new Dictionary<string, string> { [legacyName] = "old legacy definition" };
        var result = Derive(WriteProject(), Literals(Good), stored: stored);
        Assert.Equal("old legacy definition", stored[legacyName]);
        var choice = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson));
        Assert.Equal("{{config:" + legacyName + "-shared}}", choice.Settings["mappingJson"]);
        Assert.Equal("{{config:" + legacyName + "-shared-shape}}", choice.Settings["shapeJson"]);
        var state = new RuntimeMulseState();
        foreach (var (key, value) in stored) state.ConfigValues[key] = value;
        var shared = new Mulse.Modules.BuiltIn.Render.StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker());
        var catalog = new FakeExecutableModuleCatalog().AddRender(new DelegateRenderModule(choice.Module,
            (context, batch, step, cancellation) => shared.RenderAsync(context, batch, step, cancellation)));
        using var services = new ServiceCollection().AddSingleton<Service.Modules.IModuleCatalog>(catalog)
            .AddSingleton<Service.Execution.IRuntimeConfigurationStore>(new FakeRuntimeConfigurationStore(state)).BuildServiceProvider();
        var dispatch = new Mulse.Modules.BuiltIn.Render.RenderDispatchModule(new Service.Modules.RenderModuleInvoker(services));
        var input = new IntegrationBatch([new IntegrationPayload("order.xml", BinaryData.FromString("<Order xmlns='urn:source' code='A'><Id>42</Id></Order>"), "application/xml", new Dictionary<string, string> { ["map"] = Good, ["keep"] = "original" })]);
        var output = Assert.Single((await dispatch.RenderAsync(new FlowExecutionContext("import", "run", DateTimeOffset.UtcNow), input,
            new ModuleStepDefinition { Settings = new() { ["metadataKey"] = "map", ["casesJson"] = result.CasesJson } }, TestContext.Current.CancellationToken)).Payloads);
        Assert.Equal("42", XDocument.Parse(output.GetText()).Root!.Element("Number")!.Value);
        Assert.Equal("original", output.Metadata["keep"]);
        Assert.Equal("structured-xml-map-render", output.Metadata["renderedBy"]);
    }

    [Fact]
    public void StoredMode_DoesNotStoreUnconvertedValues()
    {
        var stored = new Dictionary<string, string>();

        Derive(WriteProject(), Literals("Acme.Partner.Maps.Broken, Acme.Partner", "Acme.Partner.Maps.Missing, Acme.Partner"), stored: stored);

        Assert.Empty(stored);
    }

    [Fact]
    public void MapNameLiterals_OnlyIncludeNonEmptyMapNameStringsOfSelectedVersions()
    {
        var path = Path.Combine(_directory, "rules.xml");
        Directory.CreateDirectory(_directory);
        File.WriteAllText(path, Rules(("Billing", 1, 0, "MapName", "A.Map, Asm"), ("Billing", 1, 0, "HeaderMapName", "B.Map, Asm"), ("Billing", 1, 0, "MapName", ""),
            ("Billing", 1, 0, "GroupID", "Not.A.Map, Asm"), ("Billing", 2, 0, "MapName", "C.Map, Asm")));

        Assert.Equal(["A.Map, Asm", "B.Map, Asm", "C.Map, Asm"], BizTalkRulePolicyAnalyzer.ReadMapNameLiterals(path, null, TestContext.Current.CancellationToken).Select(item => item.Value));
        var selected = BizTalkRulePolicyAnalyzer.ReadMapNameLiterals(path, new Dictionary<string, string> { ["Billing"] = "2.0" }, TestContext.Current.CancellationToken);
        Assert.Equal("C.Map, Asm", Assert.Single(selected).Value);
        Assert.Equal("Billing", selected[0].Policy);
    }

    [Fact]
    public async Task ImportService_ReportsDerivationAndRequiresNativeGenerationAndRuleExports()
    {
        var project = WriteProject();
        var rules = Path.Combine(_directory, "rules.xml");
        File.WriteAllText(rules, Rules(("Billing", 1, 0, "MapName", Good), ("Billing", 1, 0, "MapName", "Acme.Partner.Maps.Missing, Acme.Partner")));
        var service = new BizTalkImportService();

        var response = await service.AnalyzeAsync(new AnalyzeBizTalkSolutionRequest
        {
            SourcePath = project, AdditionalRulePaths = [rules], GenerateNativeFlow = true, DeriveNativeMapChoices = true
        }, TestContext.Current.CancellationToken);

        Assert.Equal(["Converted", "NoMatchingMap"], response.DerivedMapChoices.OrderBy(item => item.Status, StringComparer.Ordinal).Select(item => item.Status));
        Assert.Single(RenderDispatchDefinition.Read(response.EffectiveMapChoicesJson!));
        Assert.Contains(response.Warnings, warning => warning.Contains("1 of 2 map-name values", StringComparison.Ordinal));
        await Assert.ThrowsAsync<ArgumentException>(() => service.AnalyzeAsync(new AnalyzeBizTalkSolutionRequest
        { SourcePath = project, AdditionalRulePaths = [rules], DeriveNativeMapChoices = true }, TestContext.Current.CancellationToken));
        var without = await service.AnalyzeAsync(new AnalyzeBizTalkSolutionRequest { SourcePath = project, AdditionalRulePaths = [rules], GenerateNativeFlow = true }, TestContext.Current.CancellationToken);
        Assert.Empty(without.DerivedMapChoices);
        Assert.Null(without.EffectiveMapChoicesJson);
    }

    [Fact]
    public async Task Ui_ShowsDerivedChoicesAndSendsTheFlagOnlyWhenNativeGenerationAndRuleExportsAreSelected()
    {
        await using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        await using var renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        var html = await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<BizTalkDerivedMapChoices>(ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            ["Choices"] = new[]
            {
                new BizTalkDerivedMapChoiceViewModel("A.Map, Asm", "Converted", "A.btm", "ok", ["Billing 1.0"], ["Review proposal only"]),
                new BizTalkDerivedMapChoiceViewModel("B.Map, Asm", "NoMatchingMap", null, "No btproj Map matches", ["Billing 1.0"], [])
            },
            ["CanUse"] = true,
            ["OnUseAsExplicit"] = EventCallback.Factory.Create(new object(), () => { })
        }))).ToHtmlString());
        Assert.Contains("1 of 2 converted", html);
        Assert.Contains("NoMatchingMap", html);
        Assert.Contains("Copy converted choices", html);

        var designer = new Mulse.Ui.Components.Pages.Designer();
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var current = designer.GetType().GetMethod("CurrentBizTalkAnalysisRequest", flags)!;
        void SetField(string name, object value) => designer.GetType().GetField(name, flags)!.SetValue(designer, value);
        AnalyzeBizTalkSolutionRequestViewModel Request() => (AnalyzeBizTalkSolutionRequestViewModel)current.Invoke(designer, null)!;

        SetField("_generateNativeBizTalkFlow", true);
        SetField("_additionalRulePaths", "rules.xml");
        Assert.True(Request().DeriveNativeMapChoices);
        SetField("_additionalRulePaths", "");
        Assert.True(Request().DeriveNativeMapChoices);
        SetField("_deriveNativeMapChoices", false);
        Assert.False(Request().DeriveNativeMapChoices);
        SetField("_deriveNativeMapChoices", true);
        SetField("_generateNativeBizTalkFlow", false);
        Assert.False(Request().DeriveNativeMapChoices);
    }

    private const string PlainStylesheet = """
        <?xml version="1.0" encoding="utf-16"?>
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:s="urn:source">
          <xsl:output method="xml" indent="no" />
          <xsl:template match="/s:Order"><Result><Number><xsl:value-of select="s:Id" /></Number></Result></xsl:template>
        </xsl:stylesheet>
        """;

    private const string ScriptStylesheet = """
        <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:msxsl="urn:schemas-microsoft-com:xslt" xmlns:userCSharp="http://schemas.microsoft.com/BizTalk/2003/userCSharp" xmlns:s="urn:source" exclude-result-prefixes="msxsl userCSharp">
          <xsl:template match="/s:Order"><Result><Number><xsl:value-of select="userCSharp:Tidy(string(s:Id))" /></Number></Result></xsl:template>
          <msxsl:script language="C#" implements-prefix="userCSharp"><![CDATA[public string Tidy(string a) { return a.Trim(); }]]></msxsl:script>
        </xsl:stylesheet>
        """;

    private DerivedMapChoices DeriveCustomXslt(string? stylesheet, string customElement = "<CustomXSLT XsltPath=\".\\Custom.xsl\" ExtObjXmlPath=\"\" />")
    {
        var project = WriteProject();
        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), "<mapsource>" + customElement + "<Pages><Page Name=\"p\"><Links /></Page></Pages></mapsource>");
        if (stylesheet is not null) File.WriteAllText(Path.Combine(_directory, "Maps", "Custom.xsl"), stylesheet, System.Text.Encoding.Unicode);
        return Derive(project, Literals(Good));
    }

    private static Task<IntegrationBatch> RunXslt(RenderDispatchCase entry, string input = "<Order xmlns='urn:source'><Id> 42 </Id></Order>")
        => new XsltRenderModule().RenderAsync(new FlowExecutionContext("custom", "run", DateTimeOffset.UtcNow),
            new IntegrationBatch([new IntegrationPayload("in.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string>())]),
            new ModuleStepDefinition { Module = entry.Module, Settings = entry.Settings }, default);

    private static async Task<string> RunShared(RenderDispatchCase entry, string input)
    {
        var renderer = new Mulse.Modules.BuiltIn.Render.StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker());
        var output = await renderer.RenderAsync(new FlowExecutionContext("shared", "run", DateTimeOffset.UtcNow),
            new IntegrationBatch([new IntegrationPayload("in.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string>())]),
            new ModuleStepDefinition { Module = entry.Module, Settings = entry.Settings }, TestContext.Current.CancellationToken);
        return Assert.Single(output.Payloads).GetText();
    }

    [Fact]
    public async Task CustomXsltMap_IsImportedAsAnEditableInlineXsltChoiceThatRuns()
    {
        var result = DeriveCustomXslt(PlainStylesheet);

        var item = result.Report.Single();
        Assert.True(item.Status == "Converted", item.Status + ": " + item.Detail);
        Assert.Contains(item.Warnings, warning => warning.Contains("grid and links are ignored", StringComparison.Ordinal));
        var entry = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson));
        Assert.Equal("xslt-render", entry.Module);
        Assert.False(entry.Settings.ContainsKey("xsltPath"));
        Assert.DoesNotContain("utf-16", entry.Settings["xsltText"], StringComparison.OrdinalIgnoreCase);
        var output = Assert.Single((await RunXslt(entry)).Payloads).GetText();
        Assert.Equal("42", XDocument.Parse(output).Root!.Element("Number")!.Value.Trim());
    }

    [Fact]
    public async Task CustomXsltMapWithScriptBlocks_IsConvertedWithStubsAndFailsClosedAtRunTime()
    {
        var result = DeriveCustomXslt(ScriptStylesheet);

        var item = result.Report.Single();
        Assert.True(item.Status == "ConvertedWithStubs", item.Status + ": " + item.Detail);
        Assert.Contains("Tidy", item.Detail, StringComparison.Ordinal);
        var entry = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunXslt(entry));
        Assert.Contains("msxsl:script", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing", "was not found")]
    [InlineData("extobj", "ExtObjXmlPath")]
    [InlineData("noPath", "no XsltPath")]
    [InlineData("notXslt", "not an xsl:stylesheet")]
    [InlineData("v2", "not XSLT 1.0")]
    [InlineData("broken", "not well-formed")]
    public void UnusableCustomXslt_IsReportedAsConversionFailedWithoutAChoice(string problem, string expected)
    {
        var stylesheet = problem switch
        {
            "notXslt" => "<root />",
            "v2" => PlainStylesheet.Replace("<xsl:stylesheet version=\"1.0\"", "<xsl:stylesheet version=\"2.0\"", StringComparison.Ordinal),
            "broken" => "<xsl:stylesheet",
            "missing" => null,
            _ => PlainStylesheet
        };
        var element = problem switch
        {
            "extobj" => "<CustomXSLT XsltPath=\"Custom.xsl\" ExtObjXmlPath=\"Ext.xml\" />",
            "noPath" => "<CustomXSLT ExtObjXmlPath=\"\" />",
            _ => "<CustomXSLT XsltPath=\"Custom.xsl\" ExtObjXmlPath=\"\" />"
        };

        var result = DeriveCustomXslt(stylesheet, element);

        var item = result.Report.Single();
        Assert.Equal("ConversionFailed", item.Status);
        Assert.Contains(expected, item.Detail, StringComparison.Ordinal);
        Assert.Empty(RenderDispatchDefinition.Read(result.CasesJson, allowEmpty: true));
    }

    [Fact]
    public async Task XsltRender_RequiresExactlyOneOfPathOrText()
    {
        foreach (var settings in new Dictionary<string, string>[] { new(), new() { ["xsltPath"] = "a.xsl", ["xsltText"] = PlainStylesheet } })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => RunXslt(new RenderDispatchCase { Value = "x", Module = "xslt-render", Settings = settings }));
            Assert.Contains("exactly one", error.Message, StringComparison.Ordinal);
        }
    }

    private const string FlatTargetXsd = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:b="http://schemas.microsoft.com/BizTalk/2003" targetNamespace="urn:target">
          <xs:annotation><xs:appinfo><b:schemaInfo standard="Flat File" root_reference="Result" default_pad_char=" " pad_char_type="char" /></xs:appinfo></xs:annotation>
          <xs:element name="Result"><xs:annotation><xs:appinfo><b:recordInfo structure="delimited" child_delimiter_type="char" child_delimiter="," child_order="infix" sequence_number="1" preserve_delimiter_for_empty_data="true" /></xs:appinfo></xs:annotation>
            <xs:complexType><xs:sequence>
              <xs:element name="Number" type="xs:string"><xs:annotation><xs:appinfo><b:fieldInfo sequence_number="2" justification="left" /></xs:appinfo></xs:annotation></xs:element>
              <xs:element name="Text" type="xs:string" minOccurs="0"><xs:annotation><xs:appinfo><b:fieldInfo sequence_number="3" justification="left" /></xs:appinfo></xs:annotation></xs:element>
            </xs:sequence>
            <xs:attribute name="code" type="xs:string" use="required"><xs:annotation><xs:appinfo><b:fieldInfo sequence_number="1" justification="left" /></xs:appinfo></xs:annotation></xs:attribute></xs:complexType></xs:element>
        </xs:schema>
        """;

    private string WriteFlatTargetProject(string targetXsd)
    {
        var project = WriteProject();
        File.WriteAllText(Path.Combine(_directory, "Schemas", "Result.xsd"), targetXsd);
        return project;
    }

    [Fact]
    public async Task AMapWritingAFlatFileSchemaAddsAFlatFileRenderChoiceKeyedByMessageTypeThatRendersTheMapOutput()
    {
        var result = Derive(WriteFlatTargetProject(FlatTargetXsd), Literals(Good));

        var flat = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson), entry => entry.Module == "flat-file-schema-render");
        Assert.Equal("urn:target#Result", flat.Value);
        Assert.Contains(result.Report, item => item.Value == "urn:target#Result" && item.Status == "Converted");
        var map = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson), entry => entry.Module == "structured-xml-map-render");
        var mapped = await RunShared(map, "<Order xmlns='urn:source' code='A'><Id>42</Id></Order>");
        Assert.Equal("A,42,<&>{'quoted'}", FlatFileSchema.Compile([flat.Settings["schemaText"]]).Render(mapped));
    }

    [Fact]
    public void TheFlatFileSchemaIsStoredAsAConfigValueWhenAStoreIsSupplied()
    {
        var stored = new Dictionary<string, string>();

        var result = Derive(WriteFlatTargetProject(FlatTargetXsd), Literals(Good), stored: stored);

        var flat = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson), entry => entry.Module == "flat-file-schema-render");
        var name = BizTalkNativeMapChoiceDeriver.FlatFileStoredName("urn:target#Result");
        Assert.Equal("{{config:" + name + "}}", flat.Settings["schemaText"]);
        Assert.StartsWith("biztalk-flatfile.Result-", name, StringComparison.Ordinal);
        Assert.Equal("urn:target#Result", FlatFileSchema.Compile([stored[name]]).MessageType);
    }

    [Fact]
    public void AFlatFileSchemaTheRendererCannotReproduceGetsNoChoiceAndAReportedReason()
    {
        var unsupported = FlatTargetXsd.Replace("child_order=\"infix\"", "child_order=\"infix\" escape_char=\"\\\"", StringComparison.Ordinal);

        var result = Derive(WriteFlatTargetProject(unsupported), Literals(Good));

        Assert.DoesNotContain(RenderDispatchDefinition.Read(result.CasesJson), entry => entry.Module == "flat-file-schema-render");
        Assert.Contains(result.Report.Single(item => item.Value == Good).Warnings, warning => warning.Contains("cannot reproduce", StringComparison.Ordinal));
    }

    private static readonly string Hl7TargetXsd = NativeMapImportTests.TargetXsd.Replace("</xs:schema>",
        "<xs:complexType name=\"PID\"><xs:sequence><xs:element name=\"PID_1_SetId\" type=\"xs:string\" minOccurs=\"0\" /></xs:sequence></xs:complexType></xs:schema>", StringComparison.Ordinal);

    [Fact]
    public void AMapWritingAnHl7SchemaAddsOneHl7RendererChoiceForTheMultipartWrapper()
    {
        var stored = new Dictionary<string, string>();

        var result = Derive(WriteFlatTargetProject(Hl7TargetXsd), Literals(Good), stored: stored);

        var hl7 = Assert.Single(RenderDispatchDefinition.Read(result.CasesJson), entry => entry.Module == "hl7-schema-render");
        Assert.Equal("HL7Multipart", hl7.Value);
        Assert.Equal("{{config:biztalk-hl7.schemas}}", hl7.Settings["schemaText"]);
        Assert.Contains(result.Report, item => item.Value == "HL7Multipart" && item.Status == "Converted");
        Assert.Contains("name=\"PID\"", Assert.Single(System.Text.Json.JsonSerializer.Deserialize<string[]>(stored["biztalk-hl7.schemas"])!), StringComparison.Ordinal);
    }

    [Fact]
    public void AnExplicitHl7ChoiceIsKeptAndANonHl7TargetAddsNone()
    {
        var explicitJson = "[{\"value\":\"HL7Multipart\",\"module\":\"hl7-schema-render\",\"settings\":{\"schemaText\":\"mine\"}}]";

        var kept = Derive(WriteFlatTargetProject(Hl7TargetXsd), Literals(Good), explicitJson);
        var none = Derive(WriteFlatTargetProject(NativeMapImportTests.TargetXsd), Literals(Good));

        Assert.Contains(kept.Report, item => item.Value == "HL7Multipart" && item.Status == "ExplicitChoice");
        Assert.DoesNotContain(RenderDispatchDefinition.Read(none.CasesJson), entry => entry.Module == "hl7-schema-render");
        Assert.DoesNotContain(none.Report, item => item.Value == "HL7Multipart");
    }

    [Fact]
    public void Hl7SchemaEvidenceNeedsASegmentAndAMessageElementAndDetectsConflicts()
    {
        Assert.True(BizTalkHl7SchemaEvidence.IsMessageSchema([Hl7TargetXsd]));
        Assert.False(BizTalkHl7SchemaEvidence.IsMessageSchema([NativeMapImportTests.TargetXsd]));
        Assert.False(BizTalkHl7SchemaEvidence.IsMessageSchema(["not xml"]));
        var different = Hl7TargetXsd.Replace("PID_1_SetId", "PID_1_Other", StringComparison.Ordinal);
        Assert.True(BizTalkHl7SchemaEvidence.Conflicts([Hl7TargetXsd, different]));
        Assert.False(BizTalkHl7SchemaEvidence.Conflicts([Hl7TargetXsd, Hl7TargetXsd]));
    }

    private DerivedMapChoices Derive(string project, IReadOnlyList<PolicyMapNameLiteral> literals, string? explicitJson = null, string[]? projects = null, IDictionary<string, string>? stored = null)
    {
        var paths = projects ?? [project];
        return BizTalkNativeMapChoiceDeriver.Derive(paths, literals, BizTalkSchemaSourceCatalog.Read(paths), explicitJson, default, stored);
    }

    private static PolicyMapNameLiteral[] Literals(params string[] values) => values.Select(value => new PolicyMapNameLiteral("Billing", "1.0", "MapName", value)).ToArray();

    private static string Project(string mapInclude, string mapType) => $"""
        <Project><PropertyGroup><AssemblyName>{Assembly}</AssemblyName><RootNamespace>{Assembly}</RootNamespace></PropertyGroup>
        <ItemGroup>
          <Schema Include="Schemas\Order.xsd"><Namespace>Acme.Partner.Schemas</Namespace><TypeName>Order</TypeName></Schema>
          <Schema Include="Schemas\Result.xsd"><Namespace>Acme.Partner.Schemas</Namespace><TypeName>Result</TypeName></Schema>
          <Map Include="{mapInclude}"><Namespace>Acme.Partner.Maps</Namespace><TypeName>{mapType}</TypeName></Map>
        </ItemGroup></Project>
        """;

    private string WriteProject()
    {
        Directory.CreateDirectory(Path.Combine(_directory, "Schemas"));
        Directory.CreateDirectory(Path.Combine(_directory, "Maps"));
        File.WriteAllText(Path.Combine(_directory, "Schemas", "Order.xsd"), NativeMapImportTests.SourceXsd);
        File.WriteAllText(Path.Combine(_directory, "Schemas", "Result.xsd"), NativeMapImportTests.TargetXsd);
        File.WriteAllText(Path.Combine(_directory, "Maps", "OrderToResult.btm"), WithReferences(NativeMapImportTests.Map()));
        File.WriteAllText(Path.Combine(_directory, "Maps", "Broken.btm"), WithReferences(NativeMapImportTests.Map(extra: "<Functoids />")));
        var project = Path.Combine(_directory, "Partner.btproj");
        File.WriteAllText(project, Project("Maps\\OrderToResult.btm", "OrderToResult").Replace("</ItemGroup>",
            "<Map Include=\"Maps\\Broken.btm\"><Namespace>Acme.Partner.Maps</Namespace><TypeName>Broken</TypeName></Map></ItemGroup>", StringComparison.Ordinal));
        return project;
    }

    private static string WithReferences(string map) => map
        .Replace("<SrcTree RootNode_Name=\"Order\" />", "<SrcTree RootNode_Name=\"Order\"><Reference Location=\"Acme.Partner.Schemas.Order\" /></SrcTree>", StringComparison.Ordinal)
        .Replace("<TrgTree RootNode_Name=\"Result\" />", "<TrgTree RootNode_Name=\"Result\"><Reference Location=\"Acme.Partner.Schemas.Result\" /></TrgTree>", StringComparison.Ordinal);

    private static string Rules(params (string Policy, int Major, int Minor, string Field, string Value)[] setters)
    {
        XNamespace brl = "http://schemas.microsoft.com/businessruleslanguage/2002";
        return new XElement(brl + "brl", setters.GroupBy(setter => (setter.Policy, setter.Major, setter.Minor)).Select(group => new XElement(brl + "ruleset", new XAttribute("name", group.Key.Policy),
            new XElement(brl + "version", new XAttribute("major", group.Key.Major), new XAttribute("minor", group.Key.Minor)),
            group.Select(setter => new XElement(brl + "rule", new XAttribute("name", "r"), new XAttribute("priority", 0), new XAttribute("active", "true"),
                new XElement(brl + "then", new XElement(brl + "function", new XElement(brl + "xmldocumentmember", new XAttribute("xmldocumentref", "xml_1"),
                    new XAttribute("type", "string"), new XAttribute("sideeffects", "true"),
                    new XElement(brl + "field", $"*[local-name()='{setter.Field}' and namespace-uri()='']"),
                    new XElement(brl + "argument", new XElement(brl + "constant", new XElement(brl + "string", setter.Value))))))))))).ToString();
    }

    private static readonly XNamespace Design = "http://schemas.microsoft.com/BizTalk/2003/DesignerData";
    private static XElement Prop(string key, string value) => new(Design + "Property", new XAttribute("Name", key), new XAttribute("Value", value));
    private static XElement Shape(string kind, string name, params object[] children) => new(Design + "Element", new XAttribute("Type", kind), Prop("Name", name), children);
    private static XElement PartRef(string link, string message, string? part = null)
        => new(Design + "Element", new XAttribute("Type", "MessagePartRef"), new XAttribute("ParentLink", link), Prop("MessageRef", message), part is null ? null : Prop("PartRef", part), Prop("Name", "ref-" + message));

    private async Task<(BizTalkSolutionAnalysisResponse Response, BizTalkFlowCandidateResponse Candidate)> ImportTransformShape(string className, bool derive = true, string? part = null, bool twoInputs = false)
    {
        var project = WriteProject();
        File.WriteAllText(project, File.ReadAllText(project).Replace("</ItemGroup>", "<XLang Include=\"Flow.odx\" /></ItemGroup>", StringComparison.Ordinal));
        var inputs = twoInputs ? new object[] { PartRef("Transform_InputMessagePartRef", "request", part), PartRef("Transform_InputMessagePartRef", "extra") }
            : [PartRef("Transform_InputMessagePartRef", "request", part)];
        var source = new XElement(Design + "MetaModel", Shape("ServiceDeclaration", "Service",
            Shape("MessageDeclaration", "request"), Shape("MessageDeclaration", "extra"), Shape("MessageDeclaration", "result"),
            Shape("ServiceBody", "Body",
                Shape("Receive", "input", Prop("MessageName", "request"), Prop("PortName", "input")),
                Shape("Construct", "Build result",
                    Shape("Transform", "Apply map", Prop("ClassName", className), inputs, PartRef("Transform_OutputMessagePartRef", "result")),
                    Shape("MessageRef", "resultRef", Prop("Ref", "result"))))));
        File.WriteAllText(Path.Combine(_directory, "Flow.odx"), "<?xml version='1.0'?>" + source);
        var response = await new BizTalkImportService().AnalyzeAsync(new AnalyzeBizTalkSolutionRequest { SourcePath = project, GenerateNativeFlow = true, DeriveNativeMapChoices = derive }, TestContext.Current.CancellationToken);
        return (response, Assert.Single(response.FlowCandidates));
    }

    private static Mulse.Modules.ControlFlow.NativeFlowDefinition Definition(BizTalkFlowCandidateResponse candidate)
        => Mulse.Modules.ControlFlow.NativeFlowDefinition.Read(candidate.DraftFlow.Augments.Single().Settings["flowJson"], allowBlocked: true);

    [Fact]
    public async Task StaticTransformShape_BecomesARenderDispatchStepOverTheSharedChoiceTable()
    {
        var (response, candidate) = await ImportTransformShape("Acme.Partner.Maps.OrderToResult");
        var definition = Definition(candidate);
        Assert.DoesNotContain(definition.AllNodes(), node => node.Kind == Mulse.Modules.ControlFlow.NativeFlowNodeKind.Blocked && node.Name.Contains("Apply map", StringComparison.Ordinal));
        var step = Assert.Single(definition.AllNodes(), node => node.Kind == Mulse.Modules.ControlFlow.NativeFlowNodeKind.Render);
        Assert.Equal("render-dispatch", step.Module);
        Assert.Equal(["request"], step.InputMessages);
        Assert.Equal("result", step.MessageName);
        Assert.Equal("Acme.Partner.Maps.OrderToResult", step.SelectionExpression!.Literal!.Value);
        Assert.Contains(RenderDispatchDefinition.Read(definition.RenderChoicesJson!), choice => choice.Value == "Acme.Partner.Maps.OrderToResult");
        Assert.Contains(response.DerivedMapChoices, item => item.Value == "Acme.Partner.Maps.OrderToResult" && item.Status == "Converted");
        Assert.Contains(candidate.DraftFlow.Warnings, warning => warning.Contains("static Transform shape", StringComparison.Ordinal));
        Assert.False(candidate.DraftFlow.Enabled);
    }

    [Theory]
    [InlineData("-shared")]
    [InlineData("-shared-shape")]
    public async Task ImportedSharedChoice_PersistsReopensAndExecutesWithoutOverwritingExistingValue(string existingSuffix)
    {
        var token = TestContext.Current.CancellationToken;
        const string mapName = "Acme.Partner.Maps.OrderToResult";
        var (_, candidate) = await ImportTransformShape(mapName);
        var baseName = BizTalkNativeMapChoiceDeriver.StoredName(mapName);
        var mapKey = baseName + "-shared";
        var shapeKey = baseName + "-shared-shape";
        Assert.Equal(2, candidate.StoredConfigValues.Count);
        var existingKey = baseName + existingSuffix;
        var existingValue = candidate.StoredConfigValues[existingKey] + " ";
        var path = Path.Combine(_directory, "state.json");
        RuntimeConfigurationStore Store() => new(Microsoft.Extensions.Options.Options.Create(new MulseOptions { RuntimeStatePath = path }),
            new FakeHostEnvironment(), Mulse.Modules.Security.NoOpRuntimeStatePayloadProtector.Instance);
        var store = Store();
        await store.SetConfigValueAsync(existingKey, existingValue, token);
        await store.SetConfigValueAsync("unrelated", "keep", token);
        var pipeline = Service.Flows.FlowMappings.MapPipeline(candidate.DraftFlow);
        var descriptors = pipeline.Fetches.Select(fetch => (fetch.Fetch.Module, ModuleKind.Fetch))
            .Concat(pipeline.Parses.Select(parse => (parse.Parse.Module, ModuleKind.Parse)))
            .Concat(pipeline.Augments.Select(augment => (augment.Module, ModuleKind.OrchestrationAugment)))
            .Concat(new[] { ("render-dispatch", ModuleKind.Render), ("structured-xml-map-render", ModuleKind.Render) })
            .Distinct().ToArray();
        var definitions = new Service.Flows.FlowDefinitionService(store, FakeModuleCatalog.WithModules(descriptors));
        await definitions.CreateImportedAtomicallyAsync(pipeline, candidate.StoredConfigValues, token);

        var reopened = Store();
        var state = reopened.GetState();
        Assert.Equal(existingValue, state.ConfigValues[existingKey]);
        Assert.Equal("keep", state.ConfigValues["unrelated"]);
        Assert.Equal(candidate.StoredConfigValues[existingSuffix == "-shared" ? shapeKey : mapKey],
            state.ConfigValues[existingSuffix == "-shared" ? shapeKey : mapKey]);
        var saved = Assert.Single(state.Pipelines);
        Assert.False(saved.Enabled);
        var native = Mulse.Modules.ControlFlow.NativeFlowDefinition.Read(saved.Augments.Single().Settings["flowJson"], allowBlocked: true);
        var selected = Assert.Single(RenderDispatchDefinition.Read(native.RenderChoicesJson!), choice => choice.Value == mapName);
        Assert.Equal("{{config:" + mapKey + "}}", selected.Settings["mappingJson"]);
        Assert.Equal("{{config:" + shapeKey + "}}", selected.Settings["shapeJson"]);
        var shared = new Mulse.Modules.BuiltIn.Render.StructuredXmlMapRenderModule(ParsedDataMappingTests.TransformInvoker());
        var catalog = new FakeExecutableModuleCatalog().AddRender(new DelegateRenderModule(selected.Module,
            (context, batch, step, cancellation) => shared.RenderAsync(context, batch, step, cancellation)));
        using var services = new ServiceCollection().AddSingleton<Service.Modules.IModuleCatalog>(catalog)
            .AddSingleton<Service.Execution.IRuntimeConfigurationStore>(reopened).BuildServiceProvider();
        var dispatch = new Mulse.Modules.BuiltIn.Render.RenderDispatchModule(new Service.Modules.RenderModuleInvoker(services));
        var input = new IntegrationBatch([new IntegrationPayload("order.xml", BinaryData.FromString("<Order xmlns='urn:source' code='A'><Id>42</Id></Order>"),
            "application/xml", new Dictionary<string, string> { ["map"] = mapName, ["keep"] = "original" })]);
        var result = await dispatch.RenderAsync(new FlowExecutionContext("import", "run", DateTimeOffset.UtcNow), input,
            new ModuleStepDefinition { Settings = new() { ["metadataKey"] = "map", ["casesJson"] = native.RenderChoicesJson! } }, token);
        var output = Assert.Single(result.Payloads);
        Assert.Equal("42", XDocument.Parse(output.GetText()).Root!.Element("Number")!.Value);
        Assert.Equal("original", output.Metadata["keep"]);
        Assert.Equal("structured-xml-map-render", output.Metadata["renderedBy"]);
    }

    [Fact]
    public async Task StaticTransformShape_PassesEveryInputInSourceOrder()
    {
        var (_, candidate) = await ImportTransformShape("Acme.Partner.Maps.OrderToResult", twoInputs: true);
        var step = Assert.Single(Definition(candidate).AllNodes(), node => node.Kind == Mulse.Modules.ControlFlow.NativeFlowNodeKind.Render);
        Assert.Equal(["request", "extra"], step.InputMessages);
    }

    [Fact]
    public async Task StaticTransformShape_StaysBlockedWithoutDerivedChoices()
    {
        var (_, candidate) = await ImportTransformShape("Acme.Partner.Maps.OrderToResult", derive: false);
        var blocked = Assert.Single(Definition(candidate).AllNodes(), node => node.Kind == Mulse.Modules.ControlFlow.NativeFlowNodeKind.Blocked && node.Name == "Apply map");
        Assert.Contains("no native renderer choice", blocked.BlockReason, StringComparison.Ordinal);
        Assert.Contains("Derive native map choices", blocked.BlockReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StaticTransformShape_WithAMapThatIsNotInTheImportStaysBlockedAndIsReported()
    {
        var (response, candidate) = await ImportTransformShape("Acme.Partner.Maps.NotThere");
        Assert.Contains(Definition(candidate).AllNodes(), node => node.Kind == Mulse.Modules.ControlFlow.NativeFlowNodeKind.Blocked && node.BlockReason.Contains("no native renderer choice", StringComparison.Ordinal));
        Assert.Contains(response.DerivedMapChoices, item => item.Value == "Acme.Partner.Maps.NotThere" && item.Status == "NoMatchingMap");
    }

    [Fact]
    public async Task StaticTransformShape_WithAMessagePartInputStaysBlocked()
    {
        var (_, candidate) = await ImportTransformShape("Acme.Partner.Maps.OrderToResult", part: "BodyPart");
        var blocked = Assert.Single(Definition(candidate).AllNodes(), node => node.Kind == Mulse.Modules.ControlFlow.NativeFlowNodeKind.Blocked && node.Name == "Apply map");
        Assert.Contains("part-level", blocked.BlockReason, StringComparison.Ordinal);
    }
    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true); }
}
