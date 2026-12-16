using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Components.Forms;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Mapping;

namespace Service.Tests;

public sealed class MappingPrimingUiTests
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task XsltSchemaPrimerInspectsBothEndsWithoutAttachingOrChangingSource()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var primer = new MappingSchemaPrimer();
        Property(primer, "ApiClient").SetValue(primer, new MulseApiClient(http));
        const string source = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Input\" type=\"xs:string\"/></xs:schema>";
        const string target = "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:element name=\"Output\" type=\"xs:string\"/></xs:schema>";
        Field(primer, "_sourceSchema").SetValue(primer, source);
        Field(primer, "_targetSchema").SetValue(primer, target);

        await (Task)Invoke(primer, "AnalyzeAsync", true)!;
        await (Task)Invoke(primer, "AnalyzeAsync", false)!;

        var sourceTree = Assert.IsType<XmlSchemaTreeViewModel>(Field(primer, "_sourceTree").GetValue(primer));
        var targetTree = Assert.IsType<XmlSchemaTreeViewModel>(Field(primer, "_targetTree").GetValue(primer));
        Assert.Equal("Input", Assert.Single(sourceTree.Roots).Name);
        Assert.Equal("Output", Assert.Single(targetTree.Roots).Name);
        Assert.Equal(new[] { source, target }, handler.Schemas);
        Assert.Equal(source, Field(primer, "_sourceSchema").GetValue(primer));
        Assert.Equal(target, Field(primer, "_targetSchema").GetValue(primer));
        Assert.Null(Field(primer, "_error").GetValue(primer));
    }

    [Fact]
    public async Task JoinPreviewUsesConfiguredRuntimeAndTransientLeftRightFixtures()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new JoinMappingPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string>
        {
            ["leftSourceId"] = "left", ["rightSourceId"] = "right", ["joinKeysJson"] = "[]", ["mappingJson"] = "[]"
        });
        Property(preview, "LeftSourceId").SetValue(preview, "left");
        Property(preview, "RightSourceId").SetValue(preview, "right");
        Field(preview, "_leftSample").SetValue(preview, "{\"id\":1}");
        Field(preview, "_rightSample").SetValue(preview, "{\"id\":1}");

        await (Task)Invoke(preview, "PreviewAsync")!;

        var request = Assert.IsType<MappingRuntimePreviewRequestViewModel>(handler.RuntimeRequest);
        Assert.Equal("multi-source-join-map-augment", request.Backend);
        Assert.Equal("Synthetic", request.ExecutionMode);
        Assert.Equal("left", request.Inputs[0].Metadata["sourceId"]);
        Assert.Equal("right", request.Inputs[1].Metadata["sourceId"]);
        Assert.Equal("{\"id\":1}", request.Inputs[0].Content);
        Assert.NotNull(Field(preview, "_preview").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    [Fact]
    public async Task XmlPreviewSubmitsConfiguredPartsThroughOrderedRuntimePipeline()
    {
        var handler = new PrimingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };
        using var preview = new XmlMapPreview();
        Property(preview, "ApiClient").SetValue(preview, new MulseApiClient(http));
        Property(preview, "Module").SetValue(preview, "xml-mapping-render");
        Property(preview, "Settings").SetValue(preview, new Dictionary<string, string> { ["mappingJson"] = "{\"version\":1}" });
        Field(preview, "_useMultiInput").SetValue(preview, true);
        Field(preview, "_partsRootName").SetValue(preview, "Aggregate");
        Field(preview, "_partsRootNamespace").SetValue(preview, "urn:aggregate");
        Field(preview, "_partsOutputName").SetValue(preview, "ordered.xml");
        var parts = (System.Collections.IList)Field(preview, "_parts").GetValue(preview)!;
        Property(parts[0]!, "PartName").SetValue(parts[0], "FirstPart");
        Property(parts[0]!, "Content").SetValue(parts[0], "<First />");
        Property(parts[1]!, "PartName").SetValue(parts[1], "SecondPart");
        Property(parts[1]!, "Content").SetValue(parts[1], "<Second />");

        await (Task)Invoke(preview, "PreviewAsync")!;

        var request = Assert.IsType<MappingRuntimePreviewRequestViewModel>(handler.RuntimeRequest);
        Assert.Equal("render-pipeline", request.Backend);
        Assert.Equal("Synthetic", request.ExecutionMode);
        Assert.Equal(new[] { "<First />", "<Second />" }, request.Inputs.Select(input => input.Content));
        Assert.All(request.Inputs, input => Assert.Empty(input.Metadata));
        using var json = JsonDocument.Parse(request.Settings["stagesJson"]);
        var stages = json.RootElement.EnumerateArray().ToArray();
        Assert.Equal(new[] { "xml-parts-render", "xml-mapping-render" }, stages.Select(stage => stage.GetProperty("module").GetString()));
        var partsSettings = stages[0].GetProperty("settings");
        Assert.Equal("Aggregate", partsSettings.GetProperty("rootName").GetString());
        Assert.Equal("urn:aggregate", partsSettings.GetProperty("rootNamespace").GetString());
        Assert.Equal("FirstPart,SecondPart", partsSettings.GetProperty("partNames").GetString());
        Assert.Equal("ordered.xml", partsSettings.GetProperty("outputName").GetString());
        Assert.Equal("{\"version\":1}", stages[1].GetProperty("settings").GetProperty("mappingJson").GetString());
        Assert.NotNull(Field(preview, "_runtimePreview").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    [Fact]
    public async Task XmlPreviewRejectsOversizedSyntheticFixtureFiles()
    {
        using var preview = new XmlMapPreview();
        await (Task)Invoke(preview, "ReadTextFileAsync", FileArgs(new string('x', 1_000_001), "too-large.xml"), false)!;

        Assert.Contains("1,000,000 characters", Assert.IsType<string>(Field(preview, "_error").GetValue(preview)));
        Assert.Equal(string.Empty, Field(preview, "_sample").GetValue(preview));
        Assert.Null(Field(preview, "_sampleFileName").GetValue(preview));
    }

    [Fact]
    public async Task XmlPreviewLoadsBoundedSyntheticInputAndExpectedOutputFiles()
    {
        using var preview = new XmlMapPreview();
        await (Task)Invoke(preview, "ReadTextFileAsync", FileArgs("<Input />", "input.xml"), false)!;
        await (Task)Invoke(preview, "ReadTextFileAsync", FileArgs("<Output />", "expected.xml"), true)!;

        Assert.Equal("<Input />", Field(preview, "_sample").GetValue(preview));
        Assert.Equal("<Output />", Field(preview, "_expected").GetValue(preview));
        Assert.Equal("input.xml", Field(preview, "_sampleFileName").GetValue(preview));
        Assert.Equal("expected.xml", Field(preview, "_expectedFileName").GetValue(preview));
        Assert.Null(Field(preview, "_error").GetValue(preview));
    }

    private static InputFileChangeEventArgs FileArgs(string content, string name)
        => new([new MemoryBrowserFile(content, name)]);

    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static PropertyInfo Property(object target, string name) => target.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
    private static object? Invoke(object target, string name, params object?[] args) => target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private sealed class MemoryBrowserFile(string content, string name) : IBrowserFile
    {
        private readonly byte[] _content = System.Text.Encoding.UTF8.GetBytes(content);
        public string Name { get; } = name;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => _content.Length;
        public string ContentType => "application/xml";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
            => Size <= maxAllowedSize ? new MemoryStream(_content, writable: false) : throw new IOException("File exceeds the allowed size.");
    }

    private sealed class PrimingHandler : HttpMessageHandler
    {
        public List<string> Schemas { get; } = [];
        public MappingRuntimePreviewRequestViewModel? RuntimeRequest { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            object result;
            if (request.RequestUri!.AbsolutePath == "/api/flow-designer/xml-mapping/schemas")
            {
                var body = await request.Content!.ReadFromJsonAsync<XmlSchemaAnalysisRequestViewModel>(cancellationToken);
                Schemas.AddRange(body!.Schemas);
                result = XmlSchemaInspector.Analyze(body.Schemas, cancellationToken);
            }
            else if (request.RequestUri.AbsolutePath == "/api/flow-designer/maps/runtime-preview")
            {
                RuntimeRequest = await request.Content!.ReadFromJsonAsync<MappingRuntimePreviewRequestViewModel>(cancellationToken);
                result = new MappingRuntimePreviewResponseViewModel(1, RuntimeRequest!.Backend, "Synthetic", [],
                    new(2, 0, 1, 1, 0, 1, 0, "Left", "FanOut"), null);
            }
            else throw new InvalidOperationException("Unexpected API request: " + request.RequestUri);

            return new(HttpStatusCode.OK) { Content = JsonContent.Create(result, result.GetType(), options: Options) };
        }
    }
}
