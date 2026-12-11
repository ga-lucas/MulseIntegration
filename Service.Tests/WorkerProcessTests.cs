using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Mulse.WorkerProtocol;
using Wire = Mulse.WorkerProtocol.WorkerProtocol;

namespace Service.Tests;

public sealed class WorkerProcessTests
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static string WorkerAssembly => Environment.GetEnvironmentVariable("MULSE_TEST_WORKER_ASSEMBLY")
        ?? typeof(Mulse.FlowWorker.Program).Assembly.Location;
    private static string WorkerExecutable => Environment.GetEnvironmentVariable("MULSE_TEST_WORKER_EXECUTABLE")
        ?? Path.Combine(Path.GetDirectoryName(WorkerAssembly)!, OperatingSystem.IsWindows() ? "Mulse.FlowWorker.exe" : "Mulse.FlowWorker");
    private static string DotnetHost => Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
        OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));

    [Fact]
    public async Task AppHostWorkerRespondsAndStopsIndependently()
    {
        Assert.True(File.Exists(WorkerExecutable), $"Worker executable was not found: {WorkerExecutable}");
        await using var worker = await WorkerProcess.StartAsync("apphost-orders", WorkerExecutable, null, StartupTimeout, TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await worker.PingAsync(timeout.Token);
        await worker.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(worker.HasExited);
    }

    [Fact]
    public async Task SeparateWorkersRespondAndStopIndependently()
    {
        await using var first = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var second = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        Assert.NotEqual(first.ProcessId, second.ProcessId);
        Assert.NotEqual(first.Generation, second.Generation);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await first.PingAsync(timeout.Token);
        await second.PingAsync(timeout.Token);
        await first.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(first.HasExited);
        Assert.False(second.HasExited);
        await second.PingAsync(timeout.Token);
        await second.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(second.HasExited);
    }

    [Fact]
    public async Task RealWorkerEchoesBatchPayloadAndMetadata()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var payloadBytes = new byte[10 * 1024 * 1024];
        RandomNumberGenerator.Fill(payloadBytes);
        var metadata = new Dictionary<string, string> { ["sourceId"] = "feed-a", ["correlation"] = "batch-1" };
        var receipt = new Dictionary<string, string> { ["cursor"] = "42" };
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("records.bin", "application/octet-stream", payloadBytes.Length, metadata)], receipt);
        await using var input = new MemoryStream(payloadBytes, writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await worker.RoundTripBatchAsync(envelope, [input], [output], timeout.Token);

        Assert.Equal(payloadBytes, output.ToArray());
        Assert.False(worker.HasExited);
        await worker.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task RealWorkerExecutesJsonParseModuleWithExecutionIdentity()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var inputBytes = System.Text.Encoding.UTF8.GetBytes("{\"status\":\"ready\"}");
        var inputEnvelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("record.txt", "text/plain", inputBytes.Length,
                new Dictionary<string, string> { ["sourceId"] = "feed-a" })]);
        await using var input = new MemoryStream(inputBytes, writable: false);
        await using var output = new MemoryStream();
        var startedAt = DateTimeOffset.Parse("2026-11-27T14:00:00Z");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var parsedEnvelope = await worker.InvokeParseStageAsync("execution-1", startedAt, "parse:records", "json-parse",
            new Dictionary<string, string>(), inputEnvelope, [input], [output], timeout.Token);

        var result = Assert.Single(parsedEnvelope.Payloads);
        Assert.Equal("record.json", result.Name);
        Assert.Equal("application/json", result.ContentType);
        Assert.Equal("{\"status\":\"ready\"}", System.Text.Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal("feed-a", result.Metadata["sourceId"]);
        Assert.Equal("json-parse", result.Metadata["parsedBy"]);
        Assert.Equal("Json", result.Metadata["parsedFormat"]);
        await worker.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task SupervisorStartsAndRoutesJsonParseThroughRealWorker()
    {
        var options = new WorkerSupervisorOptions(2, 8, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-1", DateTimeOffset.Parse("2026-11-27T14:00:00Z"));
        var input = new IntegrationBatch([new IntegrationPayload("record.txt", BinaryData.FromString("{\"status\":\"ready\"}"),
            "text/plain", new Dictionary<string, string> { ["sourceId"] = "feed-a" })]);

        var parsed = await supervisor.ParseAsync(context, "parse:records", new ModuleStepDefinition { Module = "json-parse" },
            input, TestContext.Current.CancellationToken);

        var payload = Assert.Single(parsed.Payloads);
        Assert.Equal("record.json", payload.Name);
        Assert.Equal("{\"status\":\"ready\"}", payload.Content.ToString());
        Assert.Equal("feed-a", payload.Metadata["sourceId"]);
        Assert.Equal("json-parse", payload.Metadata["parsedBy"]);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Theory]
    [InlineData("xml-xsd-parse", "<Order><Id>7</Id></Order>", "", "xmlRootElement", "Order")]
    [InlineData("xml-envelope-debatch-parse", "<Envelope><Body><Order>7</Order></Body></Envelope>", "//*[local-name()='Body']", "debatchCount", "1")]
    public async Task RealWorkerRunsCompatibilityParseModules(string module, string inputText, string selector, string metadataKey, string metadataValue)
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var step = new ModuleStepDefinition { Module = module };
        if (selector.Length > 0) step.Settings["bodyXPath"] = selector;
        var parsed = await supervisor.ParseAsync(new("orders", "execution-compat-parse", DateTimeOffset.UtcNow), $"parse:{module}", step,
            new IntegrationBatch([new IntegrationPayload("message.xml", BinaryData.FromString(inputText), "application/xml", new Dictionary<string, string>())]),
            TestContext.Current.CancellationToken);

        var payload = Assert.Single(parsed.Payloads);
        Assert.Equal(metadataValue, payload.Metadata[metadataKey]);
        Assert.Equal(module, payload.Metadata["parsedBy"]);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task RealWorkerRunsCompatibilityRenderModules()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-compat-render", DateTimeOffset.UtcNow);
        var invocation = 0;
        async Task<IntegrationPayload> Render(string module, string input, Dictionary<string, string>? settings = null)
        {
            var batch = new IntegrationBatch([new IntegrationPayload("message.xml", BinaryData.FromString(input), "application/xml", new Dictionary<string, string>())]);
            var rendered = await supervisor.RenderAsync(context, $"delivery:{invocation++}:render",
                new ModuleStepDefinition { Module = module, Settings = settings ?? new() }, batch, TestContext.Current.CancellationToken);
            return Assert.Single(rendered.Payloads);
        }

        var noNamespaces = await Render("xml-remove-namespaces-render", "<n:Order xmlns:n='urn:orders'><n:Id>7</n:Id></n:Order>");
        Assert.Equal("<Order><Id>7</Id></Order>", noNamespaces.Content.ToString());

        var flatFile = await Render("flat-file-schema-render", FlatFileSchemaRenderTests.Xml("<Title>T</Title><Line><Name>Ada</Name><Qty>1</Qty><Note>n</Note></Line>"),
            new() { ["schemaText"] = FlatFileSchemaRenderTests.DelimitedSchema() });
        Assert.Equal("T\r\nAda,1,n\r\n", flatFile.Content.ToString());

        var selected = await Render("xml-child-select", "<Envelope><Header/><Body><Order>7</Order></Body></Envelope>", new() { ["partNumber"] = "2" });
        Assert.Equal("<Body><Order>7</Order></Body>", selected.Content.ToString());
        Assert.Empty(selected.Metadata);

        var xslt = "<xsl:stylesheet version='1.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'><xsl:template match='/'>"
            + "<Result><xsl:value-of select='/Order/Id'/></Result></xsl:template></xsl:stylesheet>";
        var transformed = await Render("xslt-render", "<Order><Id>7</Id></Order>", new() { ["xsltText"] = xslt });
        Assert.Contains("<Result>7</Result>", transformed.Content.ToString(), StringComparison.Ordinal);
        Assert.Equal("xslt-render", transformed.Metadata["renderedBy"]);

        var mapped = await Render("xml-mapping-render", XmlMappingTests.Sample, new() { ["mappingJson"] = XmlMappingTests.Json() });
        var mappedXml = System.Xml.Linq.XDocument.Parse(mapped.Content.ToString());
        Assert.Equal("42", mappedXml.Descendants().Single(element => element.Name.LocalName == "Number").Value);
        Assert.Equal("xml-mapping-render", mapped.Metadata["renderedBy"]);

        var soap = await Render("soap-envelope-render", "<Order><Id>7</Id></Order>");
        Assert.Contains("<Envelope", soap.Content.ToString(), StringComparison.Ordinal);
        Assert.Equal("Soap", soap.Metadata["renderedFormat"]);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task RealWorkerContainsCompatibilityModuleFailureAndRemainsReady()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-module-failure", DateTimeOffset.UtcNow);
        var input = new IntegrationBatch([new IntegrationPayload("message.xml", BinaryData.FromString("<Order />"), "application/xml", new Dictionary<string, string>())]);
        var missingStylesheet = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.xslt");

        await Assert.ThrowsAsync<WorkerStageException>(() => supervisor.RenderAsync(context, "delivery:0:render",
            new ModuleStepDefinition { Module = "xslt-render", Settings = new() { ["xsltPath"] = missingStylesheet } }, input,
            TestContext.Current.CancellationToken));

        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
        var rendered = await supervisor.RenderAsync(context, "delivery:0:render",
            new ModuleStepDefinition { Module = "xml-render" }, input, TestContext.Current.CancellationToken);
        Assert.Equal("<Order />", Assert.Single(rendered.Payloads).Content.ToString());
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task RealWorkerRendersCombinedJsonBatchWithDifferentOutputCount()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-render", DateTimeOffset.UtcNow);
        var input = new IntegrationBatch([
            new IntegrationPayload("one.json", BinaryData.FromString("{\"id\":1}"), "application/json", new Dictionary<string, string>()),
            new IntegrationPayload("two.json", BinaryData.FromString("{\"id\":2}"), "application/json", new Dictionary<string, string>())]);

        var rendered = await supervisor.RenderAsync(context, "delivery:0:render",
            new ModuleStepDefinition { Module = "json-render", Settings = new() { ["combinePayloads"] = "true" } },
            input, TestContext.Current.CancellationToken);

        var payload = Assert.Single(rendered.Payloads);
        Assert.Equal("combined.json", payload.Name);
        Assert.Equal("[{\"id\":1},{\"id\":2}]", payload.Content.ToString());
        Assert.Equal("json-render", payload.Metadata["renderedBy"]);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task RealWorkerParsesFlatFileThroughSupervisor()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-flat-parse", DateTimeOffset.UtcNow);
        var input = new IntegrationBatch([new IntegrationPayload("orders.csv", BinaryData.FromString("id,name\n1,Ada"),
            "text/csv", new Dictionary<string, string> { ["sourceId"] = "feed-a" })]);

        var parsed = await supervisor.ParseAsync(context, "parse:orders", new ModuleStepDefinition { Module = "flat-file-parse" },
            input, TestContext.Current.CancellationToken);

        var payload = Assert.Single(parsed.Payloads);
        Assert.Equal("orders.json", payload.Name);
        Assert.Equal("application/json", payload.ContentType);
        Assert.Equal("Ada", System.Text.Json.Nodes.JsonNode.Parse(payload.Content.ToString())!["records"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("feed-a", payload.Metadata["sourceId"]);
        Assert.Equal("flat-file-parse", payload.Metadata["parsedBy"]);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task RealWorkerRendersFlatFileThroughSupervisor()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-flat-render", DateTimeOffset.UtcNow);
        var input = new IntegrationBatch([new IntegrationPayload("orders.json", BinaryData.FromString("{\"records\":[{\"id\":1,\"name\":\"Ada\"}]}"),
            "application/json", new Dictionary<string, string> { ["sourceId"] = "feed-a" })]);

        var rendered = await supervisor.RenderAsync(context, "delivery:0:render", new ModuleStepDefinition { Module = "flat-file-render" },
            input, TestContext.Current.CancellationToken);

        var payload = Assert.Single(rendered.Payloads);
        Assert.Equal("orders.csv", payload.Name);
        Assert.Equal("text/csv", payload.ContentType);
        Assert.Equal("id,name" + Environment.NewLine + "1,Ada", payload.Content.ToString());
        Assert.Equal("feed-a", payload.Metadata["sourceId"]);
        Assert.Equal("flat-file-render", payload.Metadata["renderedBy"]);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task RealWorkerRendersXmlPartsFromMultipleInputs()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-xml-parts", DateTimeOffset.UtcNow);
        var input = new IntegrationBatch([
            new IntegrationPayload("one.xml", BinaryData.FromString("<Order><Id>1</Id></Order>"), "application/xml", new Dictionary<string, string>()),
            new IntegrationPayload("two.xml", BinaryData.FromString("<Order><Id>2</Id></Order>"), "application/xml", new Dictionary<string, string>())]);
        var step = new ModuleStepDefinition
        {
            Module = "xml-parts-render",
            Settings = new() { ["rootName"] = "Batch", ["partNames"] = "First,Second", ["outputName"] = "orders.xml" }
        };

        var rendered = await supervisor.RenderAsync(context, "delivery:0:render", step, input, TestContext.Current.CancellationToken);

        var payload = Assert.Single(rendered.Payloads);
        Assert.Equal("orders.xml", payload.Name);
        Assert.Equal("<Batch><First><Order><Id>1</Id></Order></First><Second><Order><Id>2</Id></Order></Second></Batch>", payload.Content.ToString());
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task FlatFileParserConfigurationFailureDoesNotPoisonTheFlowWorker()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-flat-file-config", DateTimeOffset.UtcNow);
        var input = new IntegrationBatch([new IntegrationPayload("orders.csv", BinaryData.FromString("id,name\n1,Ada"),
            "text/csv", new Dictionary<string, string>())]);
        var invalidStep = new ModuleStepDefinition { Module = "flat-file-parse", Settings = new() { ["delimiter"] = "unknown" } };

        var error = await Assert.ThrowsAsync<WorkerStageException>(() => supervisor.ParseAsync(context, "parse:orders", invalidStep,
            input, TestContext.Current.CancellationToken));

        Assert.Contains("failed in the worker", error.Message, StringComparison.Ordinal);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);

        var parsed = await supervisor.ParseAsync(context, "parse:orders", new ModuleStepDefinition { Module = "flat-file-parse" },
            input, TestContext.Current.CancellationToken);

        Assert.Contains("Ada", Assert.Single(parsed.Payloads).Content.ToString(), StringComparison.Ordinal);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task InvalidXmlStageDoesNotPoisonTheFlowWorker()
    {
        var options = new WorkerSupervisorOptions(1, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flowId, cancellationToken) => await WorkerProcess.StartAsync(flowId, DotnetHost, WorkerAssembly, StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext("orders", "execution-xml", DateTimeOffset.UtcNow);
        var invalid = new IntegrationBatch([new IntegrationPayload("bad.xml", BinaryData.FromString("<root>"),
            "application/xml", new Dictionary<string, string>())]);
        var error = await Assert.ThrowsAsync<WorkerStageException>(() => supervisor.RenderAsync(context, "delivery:0:render",
            new ModuleStepDefinition { Module = "xml-render" }, invalid, TestContext.Current.CancellationToken));

        Assert.Contains("xml-render", error.Message, StringComparison.Ordinal);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);

        var valid = new IntegrationBatch([new IntegrationPayload("good.json", BinaryData.FromString("{\"ok\":true}"),
            "application/json", new Dictionary<string, string>())]);
        var rendered = await supervisor.RenderAsync(context, "delivery:0:render",
            new ModuleStepDefinition { Module = "xml-render" }, valid, TestContext.Current.CancellationToken);

        Assert.StartsWith("<Integration>", Assert.Single(rendered.Payloads).Content.ToString(), StringComparison.Ordinal);
        Assert.Equal("Ready", Assert.Single(supervisor.GetStatuses()).State);
    }

    [Fact]
    public async Task StuckStageTimesOutAndDoesNotAffectAnIndependentFlowWorker()
    {
        var dotnet = DotnetHost;
        var testAssembly = typeof(Service.WorkerTestHost.Program).Assembly.Location;
        var workerAssembly = typeof(Mulse.FlowWorker.Program).Assembly.Location;
        var signalName = "mulse-worker-stage-test-" + Guid.NewGuid().ToString("N");
        var flowId = "hang-stage:" + signalName;
        await using var signal = new NamedPipeServerStream(signalName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var options = new WorkerSupervisorOptions(2, 4, StartupTimeout, TimeSpan.FromHours(1), TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10))
            { StageTimeout = TimeSpan.FromMilliseconds(250) };
        await using var supervisor = new WorkerSupervisor(options, TimeProvider.System, NullLogger<WorkerSupervisor>.Instance,
            async (flow, cancellationToken) => await WorkerProcess.StartAsync(flow, dotnet, flow == flowId ? testAssembly : workerAssembly,
                StartupTimeout, cancellationToken).ConfigureAwait(false));
        var context = new FlowExecutionContext(flowId, "execution-hung-stage", DateTimeOffset.UtcNow);
        var batch = new IntegrationBatch([new IntegrationPayload("input.json", BinaryData.FromString("{}"),
            "application/json", new Dictionary<string, string>())]);
        await supervisor.EnsureStartedAsync("invoices", TestContext.Current.CancellationToken);
        using var outerTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var invocation = supervisor.ParseAsync(context, "parse:primary", new ModuleStepDefinition { Module = "json-parse" }, batch, outerTimeout.Token);
        await signal.WaitForConnectionAsync(outerTimeout.Token);
        var marker = new byte[1];
        await signal.ReadExactlyAsync(marker, outerTimeout.Token);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => invocation.WaitAsync(outerTimeout.Token));

        Assert.Contains("parse:primary", error.Message, StringComparison.Ordinal);
        Assert.Equal("Backoff", supervisor.GetStatuses().Single(status => status.FlowId == flowId).State);
        Assert.Equal("Ready", supervisor.GetStatuses().Single(status => status.FlowId == "invoices").State);
    }

    [Fact]
    public async Task FailedModuleStageDoesNotAffectIndependentWorker()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var invalidJson = System.Text.Encoding.UTF8.GetBytes("not-json");
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("invalid.json", "application/json", invalidJson.Length, new Dictionary<string, string>())]);
        await using var input = new MemoryStream(invalidJson, writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var error = await Assert.ThrowsAsync<WorkerStageException>(() => worker.InvokeParseStageAsync("execution-1", DateTimeOffset.UtcNow,
            "parse:invalid", "json-parse", new Dictionary<string, string>(), envelope, [input], [output], timeout.Token));

        Assert.Equal("Stage 'parse:invalid' rejected its input.", error.Message);
        Assert.False(worker.HasExited);
        await worker.PingAsync(timeout.Token);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task FailedBatchTransferTerminatesOnlyItsWorker()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var independent = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        var envelope = new WorkerBatchEnvelope(
            [new WorkerPayloadDescriptor("short.bin", "application/octet-stream", 5, new Dictionary<string, string>())]);
        await using var shortInput = new MemoryStream([1, 2, 3], writable: false);
        await using var output = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<EndOfStreamException>(() => worker.RoundTripBatchAsync(envelope, [shortInput], [output], timeout.Token));

        Assert.True(worker.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
    }

    [Fact]
    public async Task CrashedWorkerDoesNotStopAnotherWorker()
    {
        await using var first = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        await using var second = await WorkerProcess.StartAsync("invoices", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var process = Process.GetProcessById(first.ProcessId);
        process.Kill(entireProcessTree: true);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await process.WaitForExitAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<IOException>(() => first.PingAsync(timeout.Token));
        Assert.False(second.HasExited);
        await second.PingAsync(timeout.Token);
        await second.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
    }

    [Fact]
    public async Task CancelledShutdownTerminatesTheWorkerAndReportsCancellation()
    {
        await using var worker = await WorkerProcess.StartAsync("orders", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.StopAsync(TimeSpan.FromSeconds(5), cancellation.Token));
        Assert.True(worker.HasExited);
    }

    [Fact]
    public async Task ExitConfirmationHasItsOwnDeadlineAndReportsUncertainty()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = WorkerProcessTerminator.ConfirmExitAsync(async token =>
        {
            started.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
            finally { cancelled.TrySetResult(); }
        }, TimeSpan.FromMilliseconds(100));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<WorkerCleanupException>(() => result.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await WorkerProcessTerminator.ConfirmExitAsync(_ => Task.CompletedTask, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("hang-stop")]
    [InlineData("ack-stop-hang")]
    public async Task UnresponsiveWorkerIsKilledAfterStopDeadlineWithoutAffectingAnotherWorker(string flow)
    {
        var signalName = "mulse-worker-stop-test-" + Guid.NewGuid().ToString("N");
        await using var signal = new NamedPipeServerStream(signalName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var testWorker = typeof(Service.WorkerTestHost.Program).Assembly.Location;
        await using var stalled = await WorkerProcess.StartAsync(flow + ":" + signalName, DotnetHost, testWorker, StartupTimeout, TestContext.Current.CancellationToken);
        await using var independent = await WorkerProcess.StartAsync("independent", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await stalled.PingAsync(timeout.Token);
        var stop = stalled.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        await signal.WaitForConnectionAsync(timeout.Token);
        var marker = new byte[1];
        await signal.ReadExactlyAsync(marker, timeout.Token);
        Assert.Equal(1, marker[0]);
        Assert.False(stop.IsCompleted);
        await independent.PingAsync(timeout.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(timeout.Token));
        Assert.False(timeout.IsCancellationRequested);
        Assert.True(stalled.HasExited);
        Assert.False(independent.HasExited);
        await independent.PingAsync(timeout.Token);
        await independent.StopAsync(TimeSpan.FromSeconds(5), timeout.Token);
        Assert.True(independent.HasExited);
    }

    [Theory]
    [InlineData("invoke-parse-stage")]
    [InlineData("invoke-render-stage")]
    [InlineData("resume-parse-retry")]
    public async Task WorkerRejectsMismatchedJournalExecutionOnRawControlChannel(string operation)
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        var journalName = "mulse-journal-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using var journal = new NamedPipeServerStream(journalName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var token = new string('A', 64);
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await pipe.WaitForConnectionAsync(timeout.Token);
            var hello = await Wire.ReadAsync(pipe, timeout.Token);
            WorkerProcess.ValidateHello(hello, process.Id, token);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version, FlowId: "orders", Generation: "generation"), timeout.Token);
            Assert.Equal("ready", (await Wire.ReadAsync(pipe, timeout.Token)).Type);
            await Wire.WriteAsync(pipe, new("journal-connect", Wire.Version, Token: token, Generation: "generation", RequestId: "connect",
                JournalPipe: journalName, ExecutionId: "assigned"), timeout.Token);
            await journal.WaitForConnectionAsync(timeout.Token);
            var journalHello = await WorkerJournalProtocol.ReadAsync(journal, timeout.Token);
            Assert.Equal(new WorkerJournalMessage("hello", WorkerJournalProtocol.Version, 0, token, "orders", "assigned", "generation"), journalHello);
            await WorkerJournalProtocol.WriteAsync(journal, new("ready", WorkerJournalProtocol.Version, 0), timeout.Token);
            Assert.Equal("journal-connected", (await Wire.ReadAsync(pipe, timeout.Token)).Type);
            await Wire.WriteAsync(pipe, new(operation, Wire.Version, FlowId: "orders", Generation: "generation", RequestId: "mismatch",
                ExecutionId: "other", Stage: "parse:records", StartedAt: DateTimeOffset.UtcNow,
                ModuleId: operation == "invoke-render-stage" ? "json-render" : "json-parse"), timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
            Assert.Equal(0, await journal.ReadAsync(new byte[1], timeout.Token));
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task WorkerExitsWhenControlConnectionCloses()
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var token = new string('A', 64);
            await process.StandardInput.WriteLineAsync(token.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await pipe.WaitForConnectionAsync(timeout.Token);
            var hello = await Wire.ReadAsync(pipe, timeout.Token);
            Assert.Equal(token, hello.Token);
            Assert.Equal(process.Id, hello.ProcessId);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version, FlowId: "orders", Generation: "generation"), timeout.Token);
            Assert.Equal("ready", (await Wire.ReadAsync(pipe, timeout.Token)).Type);
            await pipe.DisposeAsync();
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.HasExited);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public async Task WorkerExitsAfterParentProcessIsKilledWithoutKillingItsTree()
    {
        await using var independent = await WorkerProcess.StartAsync("independent", DotnetHost, WorkerAssembly, StartupTimeout, TestContext.Current.CancellationToken);
        using var parent = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            }
        };
        parent.StartInfo.ArgumentList.Add(typeof(Service.WorkerTestHost.Program).Assembly.Location);
        parent.StartInfo.ArgumentList.Add(DotnetHost);
        parent.StartInfo.ArgumentList.Add(WorkerAssembly);
        Assert.True(parent.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Process? worker = null;
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.True(int.TryParse(line, out var workerId) && workerId > 0, "The test parent did not report a worker PID.");
            worker = Process.GetProcessById(workerId);
            Assert.False(parent.HasExited);
            Assert.False(worker.HasExited);
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync(timeout.Token);
            await worker.WaitForExitAsync(timeout.Token);
            Assert.True(worker.HasExited);
            Assert.False(independent.HasExited);
            await independent.PingAsync(timeout.Token);
        }
        finally
        {
            if (!parent.HasExited)
            {
                try { parent.Kill(entireProcessTree: worker is null); }
                catch (InvalidOperationException) when (parent.HasExited) { }
                await parent.WaitForExitAsync(TestContext.Current.CancellationToken);
            }
            if (worker is not null)
            {
                try
                {
                    if (!worker.HasExited)
                    {
                        try { worker.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) when (worker.HasExited) { }
                        await worker.WaitForExitAsync(TestContext.Current.CancellationToken);
                    }
                }
                finally { worker.Dispose(); }
            }
        }
    }

    [Fact]
    public async Task WorkerRejectsIncompatibleProtocolVersion()
    {
        var name = "mulse-worker-test-" + Guid.NewGuid().ToString("N");
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(DotnetHost) { UseShellExecute = false, RedirectStandardInput = true }
        };
        process.StartInfo.ArgumentList.Add(WorkerAssembly);
        process.StartInfo.ArgumentList.Add(name);
        Assert.True(process.Start());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.StandardInput.WriteLineAsync(new string('A', 64).AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await pipe.WaitForConnectionAsync(timeout.Token);
            await Wire.ReadAsync(pipe, timeout.Token);
            await Wire.WriteAsync(pipe, new("initialize", Wire.Version + 1, FlowId: "orders", Generation: "generation"), timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.NotEqual(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(TestContext.Current.CancellationToken); }
        }
    }

    [Fact]
    public void AuthenticationRejectsWrongCredentialProcessOrProtocol()
    {
        var hello = new WorkerMessage("hello", Wire.Version, Token: new string('A', 64), ProcessId: 123);
        WorkerProcess.ValidateHello(hello, 123, new string('A', 64));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Token = new string('B', 64) }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { ProcessId = 124 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Version = Wire.Version + 1 }, 123, new string('A', 64)));
        Assert.Throws<InvalidDataException>(() => WorkerProcess.ValidateHello(hello with { Type = "ready" }, 123, new string('A', 64)));
    }

    [Fact]
    public async Task ProtocolRejectsOversizedAndTruncatedFrames()
    {
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, Wire.MaxFrameBytes + 1);
        await using var oversized = new MemoryStream(header);
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.ReadAsync(oversized, TestContext.Current.CancellationToken));
        await using var truncated = new MemoryStream([0, 0, 0, 5, 1, 2]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Wire.ReadAsync(truncated, TestContext.Current.CancellationToken));
        await using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => Wire.WriteAsync(output, new WorkerMessage("ping", Wire.Version, FlowId: new string('a', Wire.MaxFrameBytes)), TestContext.Current.CancellationToken));
        Assert.Equal(0, output.Length);
    }
}
