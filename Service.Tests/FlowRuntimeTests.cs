using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Service.Tests;

public sealed class FlowRuntimeTests
{
    private static IntegrationBatch SinglePayloadBatch(string name = "payload-1", string content = "{}")
        => new([new IntegrationPayload(name, BinaryData.FromString(content), "application/json", new Dictionary<string, string>())]);

    private static (FlowRuntime Runtime, InMemoryFlowRetryStateStore RetryStore, InMemoryFlowOrchestrationStateStore OrchestrationStore) CreateRuntime(
        FakeExecutableModuleCatalog catalog, params PipelineDefinition[] pipelines)
    {
        var retryStore = new InMemoryFlowRetryStateStore();
        var orchestrationStore = new InMemoryFlowOrchestrationStateStore();
        var configResolver = new ConfigValueResolver(new FakeRuntimeConfigurationStore(new RuntimeMulseState()));
        var runtime = new FlowRuntime(
            new FakeFlowDefinitionService(pipelines),
            catalog,
            orchestrationStore,
            retryStore,
            configResolver,
            TimeProvider.System,
            NullLogger<FlowRuntime>.Instance);
        return (runtime, retryStore, orchestrationStore);
    }

    private static PipelineDefinition SingleSourceSingleRoutePipeline(
        string flowId = "flow-1",
        bool enabled = true,
        RetryPolicyDefinition? fetchRetry = null,
        string? atomicScope = null,
        ModuleStepDefinition? compensation = null)
        => new()
        {
            Id = flowId,
            Enabled = enabled,
            Fetches =
            [
                new FetchNodeDefinition
                {
                    Id = "primary-fetch",
                    Fetch = new ModuleStepDefinition { Module = "fake-fetch", Retry = fetchRetry }
                }
            ],
            Parses =
            [
                new ParseNodeDefinition
                {
                    Id = "primary",
                    Parse = new ModuleStepDefinition { Module = "fake-parse" },
                    FetchNodeIds = ["primary-fetch"]
                }
            ],
            Deliveries =
            [
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = [new DeliveryActionDefinition { Deliver = new ModuleStepDefinition { Module = "fake-deliver" }, Compensation = compensation }],
                    AtomicScope = atomicScope
                }
            ]
        };

    [Fact]
    public async Task ExecuteAsync_HappyPath_ReturnsCompletedAndDeliversPayload()
    {
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch()))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));

        var (runtime, retryStore, _) = CreateRuntime(catalog, SingleSourceSingleRoutePipeline());

        var result = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Equal(1, result.PayloadCount);
        Assert.Equal(["fake-deliver"], result.DeliverModules);
        Assert.Single(delivered);
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_StructuredXmlPassesThroughMappingAndDelivery()
    {
        const string xml = "<?xml version='1.0' encoding='iso-8859-1'?><r xmlns='urn:test' id='A'>caf\u00e9<x/>after</r>";
        var payload = new IntegrationPayload("input.xml", BinaryData.FromBytes(System.Text.Encoding.Latin1.GetBytes(xml)), "application/xml", new Dictionary<string, string> { ["correlationId"] = "kept" });
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", new IntegrationBatch([payload])))
            .AddParse(new Mulse.Modules.BuiltIn.Parse.StructuredXmlParseModule())
            .AddAugment(new Mulse.Modules.BuiltIn.Augment.ParsedDataMapAugmentModule())
            .AddRender(new Mulse.Modules.BuiltIn.Render.StructuredXmlRenderModule())
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));
        var pipeline = SingleSourceSingleRoutePipeline();
        pipeline.Parses[0] = new() { Id = "primary", Parse = new() { Module = "structured-xml-parse" }, FetchNodeIds = ["primary-fetch"] };
        pipeline.Augments.Add(new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = ParsedDataMappingTests.MapJson(new Mulse.Modules.Mapping.ParsedDataFieldMap { TargetPath = "/document" }) } });
        pipeline.Deliveries[0] = new() { Render = new() { Module = "structured-xml-render", Settings = new() { ["documentPath"] = "/document" } }, Delivers = [new() { Deliver = new() { Module = "fake-deliver" } }] };
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);
        var result = await runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        var output = Assert.Single(Assert.Single(delivered).Payloads);
        Assert.Equal("application/xml", output.ContentType);
        Assert.Equal("kept", output.Metadata["correlationId"]);
        Assert.True(System.Xml.Linq.XNode.DeepEquals(System.Xml.Linq.XDocument.Parse(xml), System.Xml.Linq.XDocument.Parse(output.GetText())));
    }

    [Fact]
    public async Task ExecuteAsync_MapsStructuredXmlToNestedXmlShapeWithTransformAndPreservesMetadata()
    {
        const string xml = "<Input xmlns='urn:input' id='42'><Group><Item code='A'><Value>Ada</Value></Item><Item code='B'><Value>Grace</Value></Item></Group><Group><Item code='C'><Value>Lin</Value></Item></Group></Input>";
        var payload = new IntegrationPayload("input.xml", BinaryData.FromString(xml), "application/xml", new Dictionary<string, string> { ["correlationId"] = "kept" });
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", new IntegrationBatch([payload])))
            .AddParse(new Mulse.Modules.BuiltIn.Parse.StructuredXmlParseModule())
            .AddTransform(new Mulse.Modules.BuiltIn.Transform.ConcatTransformModule())
            .AddAugment(new Mulse.Modules.BuiltIn.Augment.ParsedDataMapAugmentModule(ParsedDataMappingTests.TransformInvoker()))
            .AddRender(new Mulse.Modules.BuiltIn.Render.StructuredXmlShapeRenderModule())
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));
        var item = new Mulse.Modules.Mapping.ParsedDataFieldMap
        {
            Kind = "Array", SourcePath = "xml:/{urn:input}Item", TargetPath = "/items", Fields =
            [
                new() { SourcePath = "xml:/@code", TargetPath = "/code" },
                new()
                {
                    Kind = "Transform", TargetPath = "/label", TransformModule = "concat-transform",
                    TransformInputs =
                    [
                        new() { SourcePath = "xml:/{urn:input}Value/text()" },
                        new() { Kind = "Constant", ConstantJson = "\" mapped\"" }
                    ]
                }
            ]
        };
        var mapping = ParsedDataMappingTests.MapJson(
            new() { SourcePath = "xml:/{urn:input}Input/@id", TargetPath = "/id" },
            new()
            {
                Kind = "Array", SourcePath = "xml:/{urn:input}Input/{urn:input}Group", TargetPath = "/groups",
                Fields = [item]
            });
        const string shape = "{\"root\":{\"name\":\"{urn:output}Result\",\"attributes\":[{\"name\":\"id\",\"path\":\"/id\"}],\"children\":[{\"name\":\"{urn:output}Group\",\"path\":\"/groups\",\"repeat\":true,\"children\":[{\"name\":\"{urn:output}Item\",\"path\":\"/items\",\"repeat\":true,\"attributes\":[{\"name\":\"code\",\"path\":\"/code\"}],\"children\":[{\"name\":\"{urn:output}Label\",\"text\":{\"path\":\"/label\"}}]}]}]}}";
        var pipeline = SingleSourceSingleRoutePipeline();
        pipeline.Parses[0] = new() { Id = "primary", Parse = new() { Module = "structured-xml-parse" }, FetchNodeIds = ["primary-fetch"] };
        pipeline.Augments.Add(new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = mapping } });
        pipeline.Deliveries[0] = new() { Render = new() { Module = "structured-xml-shape-render", Settings = new() { ["shapeJson"] = shape } }, Delivers = [new() { Deliver = new() { Module = "fake-deliver" } }] };
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);

        var result = await runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken);

        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        var output = Assert.Single(Assert.Single(delivered).Payloads);
        Assert.Equal("application/xml", output.ContentType);
        Assert.Equal("kept", output.Metadata["correlationId"]);
        Assert.Equal("primary", output.Metadata["sourceId"]);
        Assert.Equal("structured-xml-parse", output.Metadata["parsedBy"]);
        Assert.Equal("parsed-data-map-augment", output.Metadata["mappedBy"]);
        Assert.Equal("structured-xml-shape-render", output.Metadata["renderedBy"]);
        var document = System.Xml.Linq.XDocument.Parse(output.GetText());
        System.Xml.Linq.XNamespace ns = "urn:output";
        Assert.Equal("42", document.Root!.Attribute("id")!.Value);
        var groups = document.Root.Elements(ns + "Group").ToArray();
        Assert.Equal(2, groups.Length);
        Assert.Equal(new[] { "A", "B" }, groups[0].Elements(ns + "Item").Select(element => element.Attribute("code")!.Value));
        Assert.Equal(new[] { "Ada mapped", "Grace mapped" }, groups[0].Elements(ns + "Item").Select(element => element.Element(ns + "Label")!.Value));
        Assert.Equal(new[] { "Lin mapped" }, groups[1].Elements(ns + "Item").Select(element => element.Element(ns + "Label")!.Value));
    }

    [Fact]
    public async Task ExecuteAsync_MapsJsonToExplicitNestedXmlShape()
    {
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch(content: "{\"id\":\"A\",\"lines\":[{\"sku\":\"X\",\"quantity\":2}]}")))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddAugment(new Mulse.Modules.BuiltIn.Augment.ParsedDataMapAugmentModule())
            .AddRender(new Mulse.Modules.BuiltIn.Render.StructuredXmlShapeRenderModule())
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));
        var pipeline = SingleSourceSingleRoutePipeline();
        var mapping = ParsedDataMappingTests.MapJson(
            new Mulse.Modules.Mapping.ParsedDataFieldMap { SourcePath = "/id", TargetPath = "/id" },
            new Mulse.Modules.Mapping.ParsedDataFieldMap { SourcePath = "/lines", TargetPath = "/lines" });
        pipeline.Augments.Add(new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = mapping } });
        pipeline.Deliveries[0] = new() { Render = new() { Module = "structured-xml-shape-render", Settings = new() { ["shapeJson"] = StructuredXmlShapeTests.InvoiceShape } }, Delivers = [new() { Deliver = new() { Module = "fake-deliver" } }] };
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);
        var result = await runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        var output = Assert.Single(Assert.Single(delivered).Payloads);
        Assert.Equal("application/xml", output.ContentType);
        Assert.Equal("primary", output.Metadata["sourceId"]);
        var document = System.Xml.Linq.XDocument.Load(output.Content.ToStream());
        System.Xml.Linq.XNamespace ns = "urn:invoice";
        Assert.Equal("A", document.Root!.Attribute("id")!.Value);
        var line = Assert.Single(document.Root.Elements(ns + "line"));
        Assert.Equal("X", line.Attribute("sku")!.Value);
        Assert.Equal("2", line.Element(ns + "quantity")!.Value);
        Assert.Equal(string.Empty, line.Element(ns + "note")!.Value);
    }

    [Fact]
    public async Task ExecuteAsync_StructuredSdkAugmentUsesExistingFlowContract()
    {
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch(content: "{\"id\":\"A-1\"}")))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddAugment(new StructuredSdkExample())
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));
        var pipeline = SingleSourceSingleRoutePipeline();
        pipeline.Augments.Add(new() { Module = "structured-sdk-example" });
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);
        var result = await runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        var output = Assert.Single(Assert.Single(delivered).Payloads);
        Assert.Equal("application/json", output.ContentType);
        Assert.Equal("{\"id\":\"A-1\",\"flow\":\"flow-1\"}", output.GetText());
        Assert.Equal("primary", output.Metadata["sourceId"]);
    }

    [Fact]
    public async Task ExecuteAsync_ConfiguredParsedValuesUseExecutionSnapshotAndDeliverLiteralText()
    {
        const string storedValue = "quoted \"text\" \\ path\n{{config:not-recursive}}";
        const string environmentValue = "environment {{secret:not-recursive}}";
        var environment = new MappingEnvironmentPolicy(["MULSE_TEST_ALLOWED"], _ => environmentValue);
        var state = new RuntimeMulseState { ConfigValues = { ["mapping-value"] = storedValue } };
        var catalog = new FakeExecutableModuleCatalog();
        var delivered = new List<IntegrationBatch>();
        catalog.AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch(content: "[{\"id\":1},{\"id\":2}]")))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered))
            .AddTransform(new Mulse.Modules.BuiltIn.Transform.StoredValueTransformModule());
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<IModuleCatalog>(catalog).BuildServiceProvider();
        catalog.AddAugment(new Mulse.Modules.BuiltIn.Augment.ParsedDataMapAugmentModule(new Service.Modules.ModuleInvoker(services)));
        var mapping = new Mulse.Modules.Mapping.ParsedDataMap { Fields = [new()
        {
            Kind = "Transform", TargetPath = "/value", TransformModule = "stored-value-transform", TransformSettings = new() { ["reference"] = "mapping-value" }
        }, new()
        {
            Kind = "Transform", TargetPath = "/environment", TransformModule = "stored-value-transform", TransformSettings = new() { ["reference"] = "MULSE_TEST_ALLOWED", ["source"] = "environment" }
        }] };
        var pipeline = SingleSourceSingleRoutePipeline();
        pipeline.Augments.Add(new() { Module = "parsed-data-map-augment", Settings = new() { ["mappingJson"] = System.Text.Json.JsonSerializer.Serialize(mapping, Mulse.Modules.Mapping.ParsedDataMapping.JsonOptions) } });
        var runtime = new FlowRuntime(new FakeFlowDefinitionService(pipeline), catalog, new InMemoryFlowOrchestrationStateStore(),
            new InMemoryFlowRetryStateStore(), new ConfigValueResolver(new FakeRuntimeConfigurationStore(state), environment), TimeProvider.System, NullLogger<FlowRuntime>.Instance);
        var result = await runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken);
        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        using var output = System.Text.Json.JsonDocument.Parse(Assert.Single(Assert.Single(delivered).Payloads).GetText());
        Assert.Equal(new[] { storedValue, storedValue }, output.RootElement.EnumerateArray().Select(item => item.GetProperty("value").GetString()).ToArray());
        Assert.Equal(new[] { environmentValue, environmentValue }, output.RootElement.EnumerateArray().Select(item => item.GetProperty("environment").GetString()).ToArray());
        state.ConfigValues["mapping-value"] = "";
        await runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken);
        using var updated = System.Text.Json.JsonDocument.Parse(Assert.Single(delivered[1].Payloads).GetText());
        Assert.Equal(new[] { "", "" }, updated.RootElement.EnumerateArray().Select(item => item.GetProperty("value").GetString()).ToArray());
        state.ConfigValues.Clear();
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", TestContext.Current.CancellationToken));
        Assert.Contains("mapping-value", exception.Message);
        Assert.Equal(2, delivered.Count);
    }

    [Fact]
    public async Task ExecuteAsync_DisabledFlow_ThrowsInvalidOperationException()
    {
        var catalog = new FakeExecutableModuleCatalog();
        var (runtime, _, _) = CreateRuntime(catalog, SingleSourceSingleRoutePipeline(enabled: false));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ExecuteAsync("flow-1", CancellationToken.None));
        Assert.Contains("disabled", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_FlowWithEmptySourceGraph_ThrowsInvalidOperationException()
    {
        var catalog = new FakeExecutableModuleCatalog();
        var pipeline = new PipelineDefinition { Id = "flow-1", Enabled = true };
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runtime.ExecuteAsync("flow-1", CancellationToken.None));
        Assert.Contains("does not define any fetch and parse nodes", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_DependentFetch_ReceivesUpstreamParseNodeOutputAsFetchInput()
    {
        IntegrationBatch? observedInput = null;
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("primary-fetch", SinglePayloadBatch("primary-payload")))
            .AddParse(DelegateModuleFactory.PassthroughParse("primary-parse"))
            .AddFetch(new DelegateFetchModule("lookup-fetch", (_, input, _, _) =>
            {
                observedInput = input;
                return Task.FromResult(SinglePayloadBatch("lookup-payload"));
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("lookup-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));

        var pipeline = new PipelineDefinition
        {
            Id = "flow-1",
            Enabled = true,
            // Declared out of dependency order on purpose: the combined topological sort must still run
            // primary-fetch -> primary -> lookup-fetch -> lookup.
            Fetches =
            [
                new FetchNodeDefinition
                {
                    Id = "lookup-fetch",
                    Fetch = new ModuleStepDefinition { Module = "lookup-fetch" },
                    InputParseIds = ["primary"]
                },
                new FetchNodeDefinition
                {
                    Id = "primary-fetch",
                    Fetch = new ModuleStepDefinition { Module = "primary-fetch" }
                }
            ],
            Parses =
            [
                new ParseNodeDefinition
                {
                    Id = "lookup",
                    Parse = new ModuleStepDefinition { Module = "lookup-parse" },
                    FetchNodeIds = ["lookup-fetch"]
                },
                new ParseNodeDefinition
                {
                    Id = "primary",
                    Parse = new ModuleStepDefinition { Module = "primary-parse" },
                    FetchNodeIds = ["primary-fetch"]
                }
            ],
            Deliveries =
            [
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = [new DeliveryActionDefinition { Deliver = new ModuleStepDefinition { Module = "fake-deliver" } }]
                }
            ]
        };

        var (runtime, _, _) = CreateRuntime(catalog, pipeline);
        var result = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.NotNull(observedInput);
        Assert.Single(observedInput!.Payloads);
        Assert.Equal("primary-payload", observedInput.Payloads[0].Name);
        Assert.Equal("primary", observedInput.Payloads[0].Metadata["sourceId"]);
        // Both parse nodes' payloads (2 total) should have reached the merged augment/delivery input, each tagged
        // with the id of the parse node that produced it.
        Assert.Equal(2, result.PayloadCount);
        var deliveredBatch = Assert.Single(delivered);
        Assert.Equal(
            ["primary-payload:primary", "lookup-payload:lookup"],
            deliveredBatch.Payloads.Select(static payload => $"{payload.Name}:{payload.Metadata["sourceId"]}"));
    }

    [Fact]
    public async Task ExecuteAsync_StageFailsWithRetryAllowed_ReturnsRetryingAndPersistsRetryState()
    {
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch(), failOnCall: call => call == 1))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver"));

        var retryPolicy = new RetryPolicyDefinition { MaxAttempts = 2, Delay = TimeSpan.FromMilliseconds(1) };
        var (runtime, retryStore, _) = CreateRuntime(catalog, SingleSourceSingleRoutePipeline(fetchRetry: retryPolicy));

        var result = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Retrying, result.Outcome);
        Assert.NotNull(result.NextAttemptAt);
        var pending = Assert.Single(retryStore.States);
        Assert.Equal("flow-1", pending.FlowId);
        Assert.Equal("fetch:primary-fetch", pending.StageId);
        Assert.Equal(1, pending.AttemptsMade);
    }

    [Fact]
    public async Task ResumeRetryAsync_AfterScheduledRetry_CompletesAndClearsRetryState()
    {
        var callCount = 0;
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(new DelegateFetchModule("fake-fetch", (_, input, _, _) =>
            {
                callCount++;
                if (callCount == 1)
                {
                    throw new InvalidOperationException("transient failure");
                }

                return Task.FromResult(SinglePayloadBatch());
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));

        var retryPolicy = new RetryPolicyDefinition { MaxAttempts = 2, Delay = TimeSpan.FromMilliseconds(1) };
        var (runtime, retryStore, _) = CreateRuntime(catalog, SingleSourceSingleRoutePipeline(fetchRetry: retryPolicy));

        var scheduled = await runtime.ExecuteAsync("flow-1", CancellationToken.None);
        Assert.Equal(FlowExecutionOutcome.Retrying, scheduled.Outcome);
        var pendingState = Assert.Single(retryStore.States);

        var resumed = await runtime.ResumeRetryAsync(pendingState, CancellationToken.None);

        Assert.NotNull(resumed);
        Assert.Equal(FlowExecutionOutcome.Completed, resumed!.Outcome);
        Assert.Single(delivered);
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_StageFailsWithNoRetriesAllowed_ThrowsAndLeavesNoRetryState()
    {
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch(), failOnCall: call => true))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver"));

        var (runtime, retryStore, _) = CreateRuntime(catalog, SingleSourceSingleRoutePipeline());

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", CancellationToken.None));
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_AtomicScopeDeliveryFailsPermanently_CompensatesEarlierCommittedDelivery()
    {
        var compensated = new List<IntegrationBatch>();
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch()))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver-ok", delivered))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver-fails", failOnCall: _ => true))
            .AddDeliver(DelegateModuleFactory.Deliver("compensate", compensated));

        var pipeline = new PipelineDefinition
        {
            Id = "flow-1",
            Enabled = true,
            Fetches = [new FetchNodeDefinition { Id = "primary-fetch", Fetch = new ModuleStepDefinition { Module = "fake-fetch" } }],
            Parses = [new ParseNodeDefinition { Id = "primary", Parse = new ModuleStepDefinition { Module = "fake-parse" }, FetchNodeIds = ["primary-fetch"] }],
            Deliveries =
            [
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers =
                    [
                        new DeliveryActionDefinition
                        {
                            Deliver = new ModuleStepDefinition { Module = "deliver-ok" },
                            Compensation = new ModuleStepDefinition { Module = "compensate" }
                        }
                    ],
                    AtomicScope = "scope-1"
                },
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = [new DeliveryActionDefinition { Deliver = new ModuleStepDefinition { Module = "deliver-fails" } }],
                    AtomicScope = "scope-1"
                }
            ]
        };

        var (runtime, retryStore, _) = CreateRuntime(catalog, pipeline);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", CancellationToken.None));

        Assert.Single(delivered);
        Assert.Single(compensated);
        Assert.Empty(retryStore.States);
    }

    private static PipelineDefinition FanOutPipeline(string? atomicScope, params DeliveryActionDefinition[] delivers)
        => new()
        {
            Id = "flow-1",
            Enabled = true,
            Fetches = [new FetchNodeDefinition { Id = "primary-fetch", Fetch = new ModuleStepDefinition { Module = "fake-fetch" } }],
            Parses = [new ParseNodeDefinition { Id = "primary", Parse = new ModuleStepDefinition { Module = "fake-parse" }, FetchNodeIds = ["primary-fetch"] }],
            Deliveries =
            [
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = delivers,
                    AtomicScope = atomicScope
                }
            ]
        };

    private static DeliveryActionDefinition DeliverAction(string module, string? compensation = null, RetryPolicyDefinition? retry = null)
        => new()
        {
            Deliver = new ModuleStepDefinition { Module = module, Retry = retry },
            Compensation = compensation is null ? null : new ModuleStepDefinition { Module = compensation }
        };

    [Fact]
    public async Task ExecuteAsync_RouteWithTwoDelivers_RendersOnceAndDeliversSameBatchToBoth()
    {
        var renderCalls = 0;
        var emailed = new List<IntegrationBatch>();
        var archived = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch("order.json", "{\"id\":1}")))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(new DelegateRenderModule("fake-render", (_, batch, _, _) =>
            {
                renderCalls++;
                return Task.FromResult(batch);
            }))
            .AddDeliver(DelegateModuleFactory.Deliver("email-deliver", emailed))
            .AddDeliver(DelegateModuleFactory.Deliver("archive-deliver", archived));

        var (runtime, retryStore, _) = CreateRuntime(catalog, FanOutPipeline(null, DeliverAction("email-deliver"), DeliverAction("archive-deliver")));

        var result = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Null(result.Detail);
        Assert.Equal(["email-deliver", "archive-deliver"], result.DeliverModules);
        Assert.Equal(1, renderCalls);
        var emailedBatch = Assert.Single(emailed);
        var archivedBatch = Assert.Single(archived);
        Assert.Equal("order.json", Assert.Single(emailedBatch.Payloads).Name);
        Assert.Equal(
            emailedBatch.Payloads.Select(static payload => (payload.Name, payload.Content.ToString())),
            archivedBatch.Payloads.Select(static payload => (payload.Name, payload.Content.ToString())));
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_IndependentDeliverFailsPermanently_StillRunsRemainingDeliversAndCompletes()
    {
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch()))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("sftp-deliver", failOnCall: _ => true))
            .AddDeliver(DelegateModuleFactory.Deliver("file-deliver", delivered));

        var (runtime, retryStore, _) = CreateRuntime(catalog, FanOutPipeline(null, DeliverAction("sftp-deliver"), DeliverAction("file-deliver")));

        var result = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        Assert.Single(delivered);
        Assert.NotNull(result.Detail);
        Assert.Contains("1 deliver action(s) failed", result.Detail);
        Assert.Contains("sftp-deliver", result.Detail);
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_AtomicScopeSecondDeliverInSameRouteFails_CompensatesFirstDeliverOfThatRoute()
    {
        var compensated = new List<IntegrationBatch>();
        var delivered = new List<IntegrationBatch>();
        var thirdDelivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch()))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver-ok", delivered))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver-fails", failOnCall: _ => true))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver-after", thirdDelivered))
            .AddDeliver(DelegateModuleFactory.Deliver("compensate", compensated));

        var pipeline = FanOutPipeline(
            "scope-1",
            DeliverAction("deliver-ok", compensation: "compensate"),
            DeliverAction("deliver-fails"),
            DeliverAction("deliver-after"));
        var (runtime, retryStore, _) = CreateRuntime(catalog, pipeline);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", CancellationToken.None));

        Assert.Single(delivered);
        Assert.Single(compensated);
        // The scope is considered failed once any of its deliver actions fails, so the route's remaining actions are skipped.
        Assert.Empty(thirdDelivered);
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_AtomicScopeRouteFails_UnrelatedRoutesStillRun()
    {
        var unrelatedDelivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch()))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("deliver-fails", failOnCall: _ => true))
            .AddDeliver(DelegateModuleFactory.Deliver("unrelated-deliver", unrelatedDelivered));

        var pipeline = new PipelineDefinition
        {
            Id = "flow-1",
            Enabled = true,
            Fetches = [new FetchNodeDefinition { Id = "primary-fetch", Fetch = new ModuleStepDefinition { Module = "fake-fetch" } }],
            Parses = [new ParseNodeDefinition { Id = "primary", Parse = new ModuleStepDefinition { Module = "fake-parse" }, FetchNodeIds = ["primary-fetch"] }],
            Deliveries =
            [
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = [DeliverAction("deliver-fails")],
                    AtomicScope = "scope-1"
                },
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = [DeliverAction("unrelated-deliver")]
                }
            ]
        };
        var (runtime, retryStore, _) = CreateRuntime(catalog, pipeline);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", CancellationToken.None));

        Assert.Single(unrelatedDelivered);
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ResumeRetryAsync_SecondDeliverOfRouteRetried_ResumesThatDeliverWithoutRerunningEarlierOnes()
    {
        var firstDelivered = new List<IntegrationBatch>();
        var secondDelivered = new List<IntegrationBatch>();
        var thirdDelivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(DelegateModuleFactory.Fetch("fake-fetch", SinglePayloadBatch()))
            .AddParse(DelegateModuleFactory.PassthroughParse("fake-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("first-deliver", firstDelivered))
            .AddDeliver(DelegateModuleFactory.Deliver("second-deliver", secondDelivered, failOnCall: call => call == 1))
            .AddDeliver(DelegateModuleFactory.Deliver("third-deliver", thirdDelivered));

        var retryPolicy = new RetryPolicyDefinition { MaxAttempts = 2, Delay = TimeSpan.FromMilliseconds(1) };
        var pipeline = FanOutPipeline(
            null,
            DeliverAction("first-deliver"),
            DeliverAction("second-deliver", retry: retryPolicy),
            DeliverAction("third-deliver"));
        var (runtime, retryStore, _) = CreateRuntime(catalog, pipeline);

        var scheduled = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Retrying, scheduled.Outcome);
        var pendingState = Assert.Single(retryStore.States);
        Assert.Equal("delivery:0:deliver:1", pendingState.StageId);
        Assert.Single(firstDelivered);
        Assert.Empty(secondDelivered);
        Assert.Empty(thirdDelivered);

        var resumed = await runtime.ResumeRetryAsync(pendingState, CancellationToken.None);

        Assert.NotNull(resumed);
        Assert.Equal(FlowExecutionOutcome.Completed, resumed!.Outcome);
        Assert.Single(firstDelivered);
        Assert.Single(secondDelivered);
        Assert.Single(thirdDelivered);
        Assert.Empty(retryStore.States);
    }

    private static PipelineDefinition ManyFetchesToOneParsePipeline(RetryPolicyDefinition? parseRetry = null)
        => new()
        {
            Id = "flow-1",
            Enabled = true,
            Fetches =
            [
                new FetchNodeDefinition { Id = "inbox-a", Fetch = new ModuleStepDefinition { Module = "fetch-a" } },
                new FetchNodeDefinition { Id = "inbox-b", Fetch = new ModuleStepDefinition { Module = "fetch-b" } },
                new FetchNodeDefinition { Id = "inbox-c", Fetch = new ModuleStepDefinition { Module = "fetch-c" } },
                new FetchNodeDefinition { Id = "customers-fetch", Fetch = new ModuleStepDefinition { Module = "fetch-customers" } }
            ],
            Parses =
            [
                new ParseNodeDefinition
                {
                    Id = "orders",
                    Parse = new ModuleStepDefinition { Module = "orders-parse", Retry = parseRetry },
                    FetchNodeIds = ["inbox-a", "inbox-b", "inbox-c"]
                },
                new ParseNodeDefinition
                {
                    Id = "customers",
                    Parse = new ModuleStepDefinition { Module = "customers-parse" },
                    FetchNodeIds = ["customers-fetch"]
                }
            ],
            Deliveries =
            [
                new DeliveryRouteDefinition
                {
                    Render = new ModuleStepDefinition { Module = "fake-render" },
                    Delivers = [new DeliveryActionDefinition { Deliver = new ModuleStepDefinition { Module = "fake-deliver" } }]
                }
            ]
        };

    private static DelegateFetchModule CountingFetch(string id, string payloadName, Dictionary<string, int> fetchCalls)
        => new(id, (_, _, _, _) =>
        {
            fetchCalls[id] = fetchCalls.GetValueOrDefault(id) + 1;
            return Task.FromResult(SinglePayloadBatch(payloadName));
        });

    [Fact]
    public async Task ExecuteAsync_SeveralFetchesFeedingOneParse_ParsesEachRawBatchAndTagsMergedOutputWithParseId()
    {
        var fetchCalls = new Dictionary<string, int>();
        var parsedBatches = new List<string[]>();
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(CountingFetch("fetch-a", "a.json", fetchCalls))
            .AddFetch(CountingFetch("fetch-b", "b.json", fetchCalls))
            .AddFetch(CountingFetch("fetch-c", "c.json", fetchCalls))
            .AddFetch(CountingFetch("fetch-customers", "customers.json", fetchCalls))
            .AddParse(new DelegateParseModule("orders-parse", (_, batch, _, _) =>
            {
                parsedBatches.Add([.. batch.Payloads.Select(static payload => payload.Name)]);
                return Task.FromResult(new IntegrationBatch([.. batch.Payloads.Select(static payload => payload with { Name = $"parsed-{payload.Name}" })]));
            }))
            .AddParse(DelegateModuleFactory.PassthroughParse("customers-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));

        var (runtime, retryStore, _) = CreateRuntime(catalog, ManyFetchesToOneParsePipeline());
        var result = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Completed, result.Outcome);
        // The shared parse module ran once per input fetch node, each call seeing only that fetch's raw batch.
        Assert.Equal([["a.json"], ["b.json"], ["c.json"]], parsedBatches);
        var deliveredBatch = Assert.Single(delivered);
        Assert.Equal(4, result.PayloadCount);
        Assert.Equal(
            ["parsed-a.json:orders", "parsed-b.json:orders", "parsed-c.json:orders", "customers.json:customers"],
            deliveredBatch.Payloads.Select(static payload => $"{payload.Name}:{payload.Metadata["sourceId"]}"));
        Assert.Equal(4, fetchCalls.Count);
        Assert.All(fetchCalls.Values, count => Assert.Equal(1, count));
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ResumeRetryAsync_ParseStageFailure_ResumesFromResolvedFetchesWithoutRefetching()
    {
        var fetchCalls = new Dictionary<string, int>();
        var delivered = new List<IntegrationBatch>();
        var catalog = new FakeExecutableModuleCatalog()
            .AddFetch(CountingFetch("fetch-a", "a.json", fetchCalls))
            .AddFetch(CountingFetch("fetch-b", "b.json", fetchCalls))
            .AddFetch(CountingFetch("fetch-c", "c.json", fetchCalls))
            .AddFetch(CountingFetch("fetch-customers", "customers.json", fetchCalls))
            .AddParse(DelegateModuleFactory.PassthroughParse("orders-parse", failOnCall: call => call == 1))
            .AddParse(DelegateModuleFactory.PassthroughParse("customers-parse"))
            .AddRender(DelegateModuleFactory.PassthroughRender("fake-render"))
            .AddDeliver(DelegateModuleFactory.Deliver("fake-deliver", delivered));

        var retryPolicy = new RetryPolicyDefinition { MaxAttempts = 2, Delay = TimeSpan.FromMilliseconds(1) };
        var (runtime, retryStore, _) = CreateRuntime(catalog, ManyFetchesToOneParsePipeline(parseRetry: retryPolicy));

        var scheduled = await runtime.ExecuteAsync("flow-1", CancellationToken.None);

        Assert.Equal(FlowExecutionOutcome.Retrying, scheduled.Outcome);
        var pending = Assert.Single(retryStore.States);
        Assert.Equal("parse:orders", pending.StageId);
        Assert.Equal(3, pending.InputPayloads.Count);
        Assert.Equal(3, pending.ResolvedFetchPayloads.Keys.Intersect(["inbox-a", "inbox-b", "inbox-c"]).Count());

        var resumed = await runtime.ResumeRetryAsync(pending, CancellationToken.None);

        Assert.NotNull(resumed);
        Assert.Equal(FlowExecutionOutcome.Completed, resumed!.Outcome);
        Assert.Equal(1, fetchCalls["fetch-a"]);
        Assert.Equal(1, fetchCalls["fetch-b"]);
        Assert.Equal(1, fetchCalls["fetch-c"]);
        var deliveredBatch = Assert.Single(delivered);
        Assert.Equal(3, deliveredBatch.Payloads.Count(static payload => payload.Metadata["sourceId"] == "orders"));
        Assert.Single(deliveredBatch.Payloads, static payload => payload.Metadata["sourceId"] == "customers");
        Assert.Empty(retryStore.States);
    }

    [Fact]
    public async Task ExecuteAsync_FetchAndParseSharingAnId_ThrowsInvalidOperationException()
    {
        var catalog = new FakeExecutableModuleCatalog();
        var pipeline = new PipelineDefinition
        {
            Id = "flow-1",
            Enabled = true,
            Fetches = [new FetchNodeDefinition { Id = "primary", Fetch = new ModuleStepDefinition { Module = "fake-fetch" } }],
            Parses = [new ParseNodeDefinition { Id = "primary", Parse = new ModuleStepDefinition { Module = "fake-parse" }, FetchNodeIds = ["primary"] }]
        };
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", CancellationToken.None));
        Assert.Contains("both a fetch node and a parse node", exception.Message);
    }

    [Fact]
    public async Task ExecuteAsync_CyclicSourceGraph_ThrowsInvalidOperationException()
    {
        var catalog = new FakeExecutableModuleCatalog();
        var pipeline = new PipelineDefinition
        {
            Id = "flow-1",
            Enabled = true,
            Fetches =
            [
                new FetchNodeDefinition { Id = "a-fetch", Fetch = new ModuleStepDefinition { Module = "fake-fetch" }, InputParseIds = ["b"] },
                new FetchNodeDefinition { Id = "b-fetch", Fetch = new ModuleStepDefinition { Module = "fake-fetch" }, InputParseIds = ["a"] }
            ],
            Parses =
            [
                new ParseNodeDefinition { Id = "a", Parse = new ModuleStepDefinition { Module = "fake-parse" }, FetchNodeIds = ["a-fetch"] },
                new ParseNodeDefinition { Id = "b", Parse = new ModuleStepDefinition { Module = "fake-parse" }, FetchNodeIds = ["b-fetch"] }
            ]
        };
        var (runtime, _, _) = CreateRuntime(catalog, pipeline);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync("flow-1", CancellationToken.None));
        Assert.Contains("cyclic source graph involving: a-fetch, b-fetch, a, b", exception.Message);
    }

    private sealed class StructuredSdkExample : Mulse.Modules.Sdk.StructuredAugmentModule
    {
        public override ModuleDescriptor Descriptor { get; } = new("structured-sdk-example", "Structured SDK example", ModuleKind.OrchestrationAugment, "Test module");

        protected override Task<System.Text.Json.Nodes.JsonNode?> TransformAsync(FlowExecutionContext context, System.Text.Json.Nodes.JsonNode? input,
            IntegrationPayload sourcePayload, ModuleStepDefinition step, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<System.Text.Json.Nodes.JsonNode?>(new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = input!["id"]!.GetValue<string>(),
                ["flow"] = context.FlowId
            });
        }
    }
}
