using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using Mulse.CompatibilityPack;
using Mulse.Hl7;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Mapping;
using Mulse.Modules.Orchestration;

namespace Service.Tests;

public sealed class MappingSchemaAdapterAuthorityTests
{
    private static IntegrationBatch Payload(string content, string contentType = "application/xml") =>
        new([new("input", BinaryData.FromString(content), contentType, new Dictionary<string, string>())]);

    [Fact]
    public void NativeTypedFactsEnforceExpandedPathAndScalarTypeButDoNotValidateTheWholeDocument()
    {
        var fact = new NativeMessageFact
        {
            Kind = NativeMessageFactKind.XmlInt32,
            Steps = [new() { Name = "Order", Namespace = "urn:source" }, new() { Name = "Id", Namespace = "urn:source" }]
        };
        var input = "<Order xmlns='urn:source'><Id>12</Id><Unexpected>anything</Unexpected></Order>";
        Assert.Equal("12", fact.Read(Payload(input)).Value);
        Assert.Throws<ArgumentException>(() => fact.Read(Payload(input.Replace(">12<", ">not-int<", StringComparison.Ordinal))));
        Assert.Throws<InvalidOperationException>(() => fact.Read(Payload(input.Replace("urn:source", "urn:wrong", StringComparison.Ordinal))));
        Assert.Throws<InvalidOperationException>(() => fact.Read(Payload(input.Replace("<Id>12</Id>", "<Id>12</Id><Id>13</Id>", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task NativeRenderNode_UsesOnlyTheConfiguredXmlMapSchema()
    {
        var catalog = new FakeExecutableModuleCatalog().AddRender(new XmlMappingRenderModule());
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var module = new NativeControlFlowAugmentModule(new Service.Modules.AugmentModuleInvoker(services),
            new Service.Modules.RenderModuleInvoker(services));
        var map = new XmlMappingDefinition
        {
            Version = 2,
            TargetRoot = "Result",
            Fields = [new() { TargetPath = "Value", Constant = "ok" }]
        };
        ModuleStepDefinition Step(XmlMappingDefinition definition) => new()
        {
            Module = NativeFlowDefinition.ModuleId,
            Settings = new()
            {
                ["flowJson"] = JsonSerializer.Serialize(new NativeFlowDefinition
                {
                    Nodes = [new() { Kind = NativeFlowNodeKind.Render, Module = "xml-mapping-render",
                        Settings = new() { ["mappingJson"] = XmlMappingTests.Json(definition) } }]
                }, JsonSerializerOptions.Web)
            }
        };
        var context = new FlowExecutionContext("native", "schema", DateTimeOffset.UtcNow);
        var strict = map with { SourceSchemas = [NativeMapImportTests.SourceXsd] };
        var sample = await module.AugmentAsync(context, Payload("<Order xmlns='urn:source' code='x'><Id>12</Id></Order>"),
            Step(strict), TestContext.Current.CancellationToken);
        Assert.Equal("ok", XDocument.Parse(Assert.Single(sample.Payloads).GetText()).Root!.Element("Value")!.Value);

        var differentInput = Payload("<Wrong><Extra /></Wrong>");
        var withoutSchema = await module.AugmentAsync(context, differentInput, Step(map), TestContext.Current.CancellationToken);
        Assert.Equal("ok", XDocument.Parse(Assert.Single(withoutSchema.Payloads).GetText()).Root!.Element("Value")!.Value);
        var disabled = await module.AugmentAsync(context, differentInput, Step(strict with { ValidateSource = false }), TestContext.Current.CancellationToken);
        Assert.Equal("ok", XDocument.Parse(Assert.Single(disabled.Payloads).GetText()).Root!.Element("Value")!.Value);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => module.AugmentAsync(context, differentInput,
            Step(strict), TestContext.Current.CancellationToken));
        Assert.Contains("Source XSD validation failed", error.Message);
    }

    [Fact]
    public async Task OdxDynamicMultiInputDispatch_UsesOnlyTheSelectedMapsSchemas()
    {
        var catalog = new FakeExecutableModuleCatalog().AddRender(new XmlMappingRenderModule());
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var invoker = new Service.Modules.RenderModuleInvoker(services);
        var map = new XmlMappingDefinition
        {
            Version = 2,
            TargetRoot = "Result",
            Fields = [new() { TargetPath = "Value", Constant = "ok" }]
        };
        var strict = map with { SourceSchemas = [NativeMapImportTests.SourceXsd] };
        var node = new OdxNode(1, null, 1, "map", "MessageAssignment", "", new Dictionary<string, string>
        {
            ["Expression"] = "t = System.Type.GetType(policy.MapName); transform (output) = t(first, second);"
        }, []);
        var binding = OdxMessageBindings.BindDynamicTransform(node,
        [
            new RenderDispatchCase { Value = "strict", Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = XmlMappingTests.Json(strict) } },
            new RenderDispatchCase { Value = "loose", Module = "xml-mapping-render", Settings = new() { ["mappingJson"] = XmlMappingTests.Json(map) } }
        ], invoker);
        var frame = new OdxExecutionFrame(new(1, []), new("odx", "dynamic-schema", DateTimeOffset.UtcNow), IntegrationBatch.Empty, new());
        frame.Variables["policy"] = new JsonObject { ["MapName"] = "strict" };
        frame.Messages["first"] = new([Payload("<Order xmlns='urn:source' code='a'><Id>1</Id></Order>").Payloads[0] with { Name = "first.xml" }]);
        frame.Messages["second"] = new([Payload("<Order xmlns='urn:source' code='b'><Id>2</Id></Order>").Payloads[0] with { Name = "second.xml" }]);
        await binding.Activity(node, frame, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "first.xml", "second.xml" }, frame.Messages["output"].Payloads.Select(payload => payload.Name));

        frame.Messages["second"] = new([Payload("<Different><Extra /></Different>").Payloads[0] with { Name = "second.xml" }]);
        frame.Variables["policy"]!["MapName"] = "loose";
        await binding.Activity(node, frame, TestContext.Current.CancellationToken);
        var looseOutput = frame.Messages["output"];
        Assert.Equal(new[] { "first.xml", "second.xml" }, looseOutput.Payloads.Select(payload => payload.Name));
        Assert.All(looseOutput.Payloads, payload => Assert.Equal("ok", XDocument.Parse(payload.GetText()).Root!.Element("Value")!.Value));

        frame.Variables["policy"]!["MapName"] = "strict";
        var error = await Assert.ThrowsAsync<ArgumentException>(() => binding.Activity(node, frame, TestContext.Current.CancellationToken));
        Assert.Contains("Source XSD validation failed", error.Message);
        Assert.Same(looseOutput, frame.Messages["output"]);
    }

    [Fact]
    public async Task OdxPipeline_UsesTheSelectedXmlMapsOwnSchemaValidation()
    {
        var catalog = new FakeExecutableModuleCatalog().AddRender(new XmlMappingRenderModule());
        using var services = new ServiceCollection().AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        var invoker = new Service.Modules.RenderModuleInvoker(services);
        var map = new XmlMappingDefinition
        {
            Version = 2,
            TargetRoot = "Result",
            Fields = [new() { TargetPath = "Value", Constant = "ok" }]
        };
        var frame = new OdxExecutionFrame(new(1, []), new("odx", "schema", DateTimeOffset.UtcNow), IntegrationBatch.Empty, new());
        frame.Messages["input"] = Payload("<Wrong />");
        var node = new OdxNode(1, null, 1, "map", "MessageAssignment", "", new Dictionary<string, string>(), []);
        var unrestricted = OdxMessageBindings.BindPipeline("input", "output",
            [new("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json(map) })], invoker);
        await unrestricted.Activity(node, frame, TestContext.Current.CancellationToken);
        Assert.Equal("ok", XDocument.Parse(Assert.Single(frame.Messages["output"].Payloads).GetText()).Root!.Element("Value")!.Value);

        var validated = OdxMessageBindings.BindPipeline("input", "validated",
            [new("xml-mapping-render", new Dictionary<string, string> { ["mappingJson"] = XmlMappingTests.Json(map with { SourceSchemas = [NativeMapImportTests.SourceXsd] }) })], invoker);
        var error = await Assert.ThrowsAsync<ArgumentException>(() => validated.Activity(node, frame, TestContext.Current.CancellationToken));
        Assert.Contains("Source XSD validation failed", error.Message);
        Assert.False(frame.Messages.ContainsKey("validated"));
    }

    [Fact]
    public async Task Hl7SchemaAdaptersRequireExplicitSchemaText()
    {
        var context = new FlowExecutionContext("hl7", "missing-schema", DateTimeOffset.UtcNow);
        var batch = Payload("MSH|^~\\&|APP||||||DFT^P03\r", "text/hl7-v2");
        var step = new ModuleStepDefinition { Settings = new() };
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await new Hl7SchemaParseModule().ParseAsync(context, batch, step, TestContext.Current.CancellationToken);
        });
        await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await new Hl7SchemaRenderModule().RenderAsync(context, batch, step, TestContext.Current.CancellationToken);
        });
    }

    [Fact]
    public async Task Hl7SchemaParserUsesSchemaShapeNotFullXsdValidation()
    {
        var documents = JsonSerializer.Deserialize<string[]>(Hl7SchemaRenderTests.SchemaText)!;
        for (var index = 0; index < documents.Length; index++)
            documents[index] = documents[index].Replace("name=\"PID_5_Name\" type=\"xs:string\" minOccurs=\"0\"",
                "name=\"PID_5_Name\" type=\"xs:int\" minOccurs=\"1\" maxOccurs=\"2\"", StringComparison.Ordinal);
        var settings = new Dictionary<string, string> { ["schemaText"] = JsonSerializer.Serialize(documents) };
        var parser = new Hl7SchemaParseModule();
        var step = new ModuleStepDefinition { Module = parser.Descriptor.Id, Settings = settings };
        var context = new FlowExecutionContext("hl7", "schema", DateTimeOffset.UtcNow);
        var result = await parser.ParseAsync(context,
            Payload("MSH|^~\\&|APP||||||DFT^P03\rPID|||||a~b~c\r", "text/hl7-v2"), step, TestContext.Current.CancellationToken);
        var xml = XDocument.Parse(Assert.Single(result.Payloads).GetText());
        Assert.Equal(new[] { "a", "b", "c" }, xml.Descendants("PID_5_Name").Select(e => e.Value));

        var absent = await parser.ParseAsync(context, Payload("MSH|^~\\&|APP||||||DFT^P03\rPID|1\r", "text/hl7-v2"),
            step, TestContext.Current.CancellationToken);
        Assert.Empty(XDocument.Parse(Assert.Single(absent.Payloads).GetText()).Descendants("PID_5_Name"));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await parser.ParseAsync(context, Payload("MSH|^~\\&|APP||||||DFT^P03\rPID|1~2\r", "text/hl7-v2"),
                step, TestContext.Current.CancellationToken);
        });
        Assert.Contains("repeats", error.Message);
    }

    [Fact]
    public async Task Hl7RendererUsesLocalNameFallbackAndDoesNotEnforceScalarTypeOrFieldRepetition()
    {
        var documents = JsonSerializer.Deserialize<string[]>(Hl7SchemaRenderTests.SchemaText)!;
        for (var index = 0; index < documents.Length; index++)
            documents[index] = documents[index].Replace("name=\"HD.0_Namespace\" type=\"xs:string\"",
                "name=\"HD.0_Namespace\" type=\"xs:int\"", StringComparison.Ordinal);
        var renderer = new Hl7SchemaRenderModule();
        var settings = new Dictionary<string, string> { ["schemaText"] = JsonSerializer.Serialize(documents) };
        var xml = "<MSH_X xmlns='urn:other'><MSH xmlns='urn:child'><MSH.3_SendingApp><HD.0_Namespace>abc</HD.0_Namespace></MSH.3_SendingApp><MSH.3_SendingApp><HD.0_Namespace>def</HD.0_Namespace></MSH.3_SendingApp></MSH></MSH_X>";
        var result = await renderer.RenderAsync(new("hl7", "render", DateTimeOffset.UtcNow), Payload(xml),
            new() { Module = renderer.Descriptor.Id, Settings = settings }, TestContext.Current.CancellationToken);
        Assert.Contains("abc~def", Assert.Single(result.Payloads).GetText());
    }
}
