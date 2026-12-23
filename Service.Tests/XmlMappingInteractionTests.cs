using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Mulse.Ui.Components.Shared;
using Mulse.Ui.Models;
using Mulse.Ui.Services;

namespace Service.Tests;

#pragma warning disable BL0006 // Inspect render-tree event handlers to exercise real Blazor interactions.
public sealed class XmlMappingInteractionTests
{
    [Fact]
    public async Task Views_PreserveTreeSelectionAndUnappliedSourceAcrossNavigation()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            TargetRoot = "Out", Fields = [new() { SourcePath = "/In/Value", TargetPath = "Value" }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            Assert.False(renderer.Hidden(root, "XML graphical mapping view"));
            Assert.True(renderer.Hidden(root, "XML mapping JSON source view"));
            Assert.True(renderer.Hidden(root, "XML test mapping view"));
            await renderer.DispatchAsync(root, "aria-label", "Select XML field /Out/Value", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Find source paths", "oninput", new ChangeEventArgs { Value = "Value" });
            await renderer.DispatchButtonAsync(root, "Source");
            Assert.True(renderer.Hidden(root, "XML graphical mapping view"));
            Assert.False(renderer.Hidden(root, "XML mapping JSON source view"));
            const string draft = "{invalid but preserved";
            await renderer.DispatchAsync(root, "aria-label", "XML mapping definition JSON", "oninput", new ChangeEventArgs { Value = draft });
            await renderer.DispatchButtonAsync(root, "Test");
            Assert.False(renderer.Hidden(root, "XML test mapping view"));
            await renderer.DispatchButtonAsync(root, "Design");
            Assert.Equal("Value", renderer.Value(root, "Find source paths"));
            Assert.True(renderer.HasButton(root, "Review removing selected XML connection"));
            await renderer.DispatchButtonAsync(root, "Source");
            Assert.Equal(draft, renderer.Value(root, "XML mapping definition JSON"));
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task Workspace_SourceReplacesAuthoritativeJsonOnlyAfterReviewAndUndoRestoresIt()
    {
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            TargetRoot = "Out", Fields = [new() { SourcePath = "/In/Value", TargetPath = "Value" }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var replacement = original.Replace("/In/Value", "/In/Other", StringComparison.Ordinal);
        var settings = new Dictionary<string, string> { ["mappingJson"] = original };
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountWorkspaceAsync(settings);
            Assert.False(renderer.Hidden(root, "XML graphical mapping view"));
            Assert.True(renderer.Hidden(root, "XML mapping JSON source view"));
            await renderer.DispatchButtonAsync(root, "Source");
            Assert.False(renderer.Hidden(root, "XML mapping JSON source view"));
            await renderer.DispatchAsync(root, "aria-label", "XML mapping definition JSON", "oninput", new ChangeEventArgs { Value = replacement });
            await renderer.DispatchAsync(root, "aria-label", "XML mapping definition JSON", "onchange", new ChangeEventArgs { Value = replacement });
            Assert.Equal(original, settings["mappingJson"]);
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Equal(replacement, settings["mappingJson"]);
            await renderer.DispatchButtonAsync(root, "Design");
            Assert.True(renderer.Hidden(root, "XML mapping JSON source view"));
            Assert.Equal("/In/Other", renderer.Value(root, "XML source path"));
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, settings["mappingJson"]);
        });
    }

    [Fact]
    public async Task SharedTree_RemovesExactSelectedConnectionOnlyAfterReviewAndSupportsUndo()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            TargetRoot = "Out", Fields = [new() { SourcePath = "/In/A", TargetPath = "A" }, new() { Constant = "fixed", TargetPath = "B" }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            Assert.False(renderer.HasButton(root, "Review removing selected XML connection"));
            await renderer.DispatchAsync(root, "aria-label", "Select XML field /Out/B", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Review removing selected XML connection");
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Review removing selected XML connection");
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var map = JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("A", Assert.Single(map.Fields).TargetPath);
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(renderer.Editor.Value).Transform("<In><A>value</A></In>", TestContext.Current.CancellationToken);
            Assert.Null(System.Xml.Linq.XDocument.Parse(output).Root!.Element("B"));
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
            output = new Mulse.CompatibilityPack.XmlMappingEngine(renderer.Editor.Value).Transform("<In><A>value</A></In>", TestContext.Current.CancellationToken);
            Assert.Equal("fixed", System.Xml.Linq.XDocument.Parse(output).Root!.Element("B")!.Value);
        });
    }

    [Fact]
    public async Task SharedTree_AddsConstantToSupportedTargetWithoutSourceAndCanUndo()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/><xs:element name="Repeated" type="xs:string" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { Version = 2, TargetRoot = "Out", TargetSchemas = [schema], ValidateSource = false, ValidateTarget = false }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            Assert.True(renderer.ButtonDisabled(root, "Add constant to selected target"));
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Repeated", "onclick", new MouseEventArgs());
            Assert.True(renderer.ButtonDisabled(root, "Add constant to selected target"));
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Number", "onclick", new MouseEventArgs());
            Assert.False(renderer.ButtonDisabled(root, "Add constant to selected target"));
            await renderer.DispatchButtonAsync(root, "Add constant to selected target");
            var added = renderer.Editor.Value;
            var map = JsonSerializer.Deserialize<XmlMappingViewModel>(added, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("Number", Assert.Single(map.Fields).TargetPath);
            Assert.Equal("", map.Fields[0].Constant);
            var emptyOutput = new Mulse.CompatibilityPack.XmlMappingEngine(renderer.Editor.Value).Transform("<In/>", TestContext.Current.CancellationToken);
            Assert.Equal("", System.Xml.Linq.XDocument.Parse(emptyOutput).Root!.Element("Number")!.Value);
            Assert.True(renderer.ButtonDisabled(root, "Add constant to selected target"));
            await renderer.DispatchAsync(root, "aria-label", "Selected XML constant text", "oninput", new ChangeEventArgs { Value = "hello" });
            Assert.Equal(added, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Repeated", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select XML field /Out/Number", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Selected XML constant text", "onchange", new ChangeEventArgs { Value = "hello" });
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(renderer.Editor.Value).Transform("<In/>", TestContext.Current.CancellationToken);
            Assert.Equal("hello", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Number")!.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(added, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_ReviewsExactRepeatAndConditionRemovalWithUndo()
    {
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { SourcePath = "/In/Row/Value", TargetPath = "Row/Value" }],
            Repeats = [new() { SourcePath = "/In/Row", TargetPath = "Row" }],
            RecordConditions = [new() { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "false" } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            await renderer.DispatchAsync(root, "aria-label", "Select XML record condition /Out/Row", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Review removing selected record condition");
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select XML repeat /Out/Row", "onclick", new MouseEventArgs());
            Assert.False(renderer.HasButton(root, "Confirm change"));
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select XML record condition /Out/Row", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Review removing selected record condition");
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Review removing selected record condition");
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var withoutCondition = renderer.Editor.Value;
            var map = JsonSerializer.Deserialize<XmlMappingViewModel>(withoutCondition, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Empty(map.RecordConditions);
            Assert.Single(map.Repeats);
            var input = "<In><Row><Value>A</Value></Row></In>";
            var before = new Mulse.CompatibilityPack.XmlMappingEngine(original).Transform(input, TestContext.Current.CancellationToken);
            var after = new Mulse.CompatibilityPack.XmlMappingEngine(withoutCondition).Transform(input, TestContext.Current.CancellationToken);
            Assert.Empty(System.Xml.Linq.XDocument.Parse(before).Root!.Elements("Row"));
            Assert.Equal("A", System.Xml.Linq.XDocument.Parse(after).Root!.Element("Row")!.Element("Value")!.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select XML repeat /Out/Row", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Review removing selected repeat");
            Assert.Equal(withoutCondition, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var withoutRepeat = JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Empty(withoutRepeat.Repeats);
            Assert.Single(withoutRepeat.Fields);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(withoutCondition, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_ExposesSchemaAndSampleCuesWithAccessibleDescriptions()
    {
        const string schema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string" minOccurs="0"/><xs:element name="Repeated" type="xs:string" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { Version = 2, TargetRoot = "Out", TargetSchemas = [schema], ValidateSource = false, ValidateTarget = false }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            var label = "Select target /Out/Number";
            Assert.Contains("Cardinality 0..1", renderer.Attribute(root, label, "title"));
            Assert.Contains("unmapped", renderer.Attribute(root, label, "title"));
            var descriptionId = Assert.IsType<string>(renderer.Attribute(root, label, "aria-describedby"));
            Assert.Contains("Cardinality 0..1", renderer.ContentById(root, descriptionId));
            Assert.Contains("Repeating record scope", renderer.Attribute(root, "Select target /Out/Repeated", "title"));
            await renderer.DispatchAsync(root, "aria-label", "Source sample XML for inferred hints", "oninput", new ChangeEventArgs { Value = "<In><Id>sample</Id></In>" });
            await renderer.DispatchButtonAsync(root, "Infer source hints");
            var sampleLabel = "Select source /In/Id";
            Assert.Contains("Inferred from a sample", renderer.Attribute(root, sampleLabel, "title"));
            Assert.Contains("Cardinality unknown", renderer.Attribute(root, sampleLabel, "title"));
            Assert.Contains("not validated by an XSD", renderer.ContentById(root, Assert.IsType<string>(renderer.Attribute(root, sampleLabel, "aria-describedby"))));
            Assert.Equal(original, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_ConnectsSchemaFieldsAndReviewsReplacementWithUndo()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Alternative" type="xs:string"/><xs:element name="Tags" type="xs:string" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { Version = 2, TargetRoot = "Out", SourceSchemas = [sourceSchema], TargetSchemas = [targetSchema], ValidateSource = false, ValidateTarget = false }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Tags", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Number", "onclick", new MouseEventArgs());
            Assert.True(renderer.ButtonDisabled(root, "Connect fields"));
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Id", "onclick", new MouseEventArgs());
            Assert.False(renderer.ButtonDisabled(root, "Connect fields"));
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Connect fields");
            var connected = renderer.Editor.Value;
            var mapping = JsonSerializer.Deserialize<XmlMappingViewModel>(connected, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("/In/Id", Assert.Single(mapping.Fields).SourcePath);
            Assert.Equal("Number", mapping.Fields[0].TargetPath);
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(connected).Transform("<In><Id>123</Id><Alternative>456</Alternative><Tags>A</Tags></In>", TestContext.Current.CancellationToken);
            Assert.Equal("123", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Number")!.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Alternative", "onclick", new MouseEventArgs());
            Assert.True(renderer.ButtonDisabled(root, "Connect fields"));
            await renderer.DispatchButtonAsync(root, "Review source replacement");
            Assert.Equal(connected, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var replaced = renderer.Editor.Value;
            var changed = JsonSerializer.Deserialize<XmlMappingViewModel>(replaced, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("/In/Alternative", Assert.Single(changed.Fields).SourcePath);
            var newOutput = new Mulse.CompatibilityPack.XmlMappingEngine(replaced).Transform("<In><Id>123</Id><Alternative>456</Alternative><Tags>A</Tags></In>", TestContext.Current.CancellationToken);
            Assert.Equal("456", System.Xml.Linq.XDocument.Parse(newOutput).Root!.Element("Number")!.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(connected, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_DragConnectsNestedFieldsAndRejectsOccupiedOrUnsupportedTargets()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Header"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Other" type="xs:string"/><xs:element name="Tags" type="xs:string" maxOccurs="unbounded"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Header"><xs:complexType><xs:sequence><xs:element name="Number" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { Version = 2, TargetRoot = "Out", SourceSchemas = [sourceSchema], TargetSchemas = [targetSchema], ValidateSource = false, ValidateTarget = false }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            async Task Drag(string source, string target)
            {
                await renderer.DispatchAsync(root, "aria-label", "Select source " + source, "ondragstart", new DragEventArgs());
                await renderer.DispatchAsync(root, "aria-label", "Select target " + target, "ondrop", new DragEventArgs());
            }
            await Drag("/In/Header/Tags", "/Out/Header/Number");
            Assert.Equal(original, renderer.Editor.Value);
            await Drag("/In/Header/Id", "/Out/Header/Number");
            var connected = renderer.Editor.Value;
            var map = JsonSerializer.Deserialize<XmlMappingViewModel>(connected, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("/In/Header/Id", Assert.Single(map.Fields).SourcePath);
            Assert.Equal("Header/Number", map.Fields[0].TargetPath);
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(connected).Transform("<In><Header><Id>123</Id></Header></In>", TestContext.Current.CancellationToken);
            Assert.Equal("123", System.Xml.Linq.XDocument.Parse(output).Root!.Element("Header")!.Element("Number")!.Value);
            await Drag("/In/Header/Other", "/Out/Header/Number");
            Assert.Equal(connected, renderer.Editor.Value);
            Assert.True(renderer.HasButton(root, "Review source replacement"));
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Header/Id", "ondragstart", new DragEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Header/Number", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Add constant to selected target");
            var constant = renderer.Editor.Value;
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Header/Number", "ondrop", new DragEventArgs());
            Assert.Equal(constant, renderer.Editor.Value);
            var constantMap = JsonSerializer.Deserialize<XmlMappingViewModel>(constant, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("", Assert.Single(constantMap.Fields).Constant);
        });
    }

    [Fact]
    public async Task SharedTree_ConnectsSchemaFieldsBeyondFirstPageAndUndoRestoresMap()
    {
        static string Schema(string root, string prefix) => "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema'><xs:element name='" + root + "'><xs:complexType><xs:sequence>"
            + string.Concat(Enumerable.Range(0, 1100).Select(index => $"<xs:element name='{prefix}{index:D4}' type='xs:string' minOccurs='0'/>"))
            + "</xs:sequence></xs:complexType></xs:element></xs:schema>";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", SourceSchemas = [Schema("In", "F")], TargetSchemas = [Schema("Out", "G")],
            ValidateSource = false, ValidateTarget = false
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            await renderer.DispatchAsync(root, "aria-label", "Find source paths", "oninput", new ChangeEventArgs { Value = "F1099" });
            await renderer.DispatchAsync(root, "aria-label", "Find target paths", "oninput", new ChangeEventArgs { Value = "G1099" });
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/F1099", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/G1099", "onclick", new MouseEventArgs());
            Assert.False(renderer.ButtonDisabled(root, "Connect fields"));
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Connect fields");
            var connected = renderer.Editor.Value;
            var mapping = JsonSerializer.Deserialize<XmlMappingViewModel>(connected, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal("/In/F1099", Assert.Single(mapping.Fields).SourcePath);
            Assert.Equal("G1099", mapping.Fields[0].TargetPath);
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(connected).Transform("<In><F1099>late</F1099></In>", TestContext.Current.CancellationToken);
            Assert.Equal("late", System.Xml.Linq.XDocument.Parse(output).Root!.Element("G1099")!.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_ReviewsRepeatAndConnectsFieldsWithinItsScope()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Row" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Value" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { Version = 2, TargetRoot = "Out", SourceSchemas = [sourceSchema], TargetSchemas = [targetSchema], ValidateSource = false, ValidateTarget = false }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Item", "ondragstart", new DragEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Row", "ondrop", new DragEventArgs());
            Assert.True(renderer.ButtonDisabled(root, "Connect fields"));
            Assert.True(renderer.HasButton(root, "Confirm change"));
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal(original, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Item", "ondragstart", new DragEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Row", "ondrop", new DragEventArgs());
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var repeatOnly = renderer.Editor.Value;
            await renderer.DispatchAsync(root, "aria-label", "Select source /In/Item/Value", "ondragstart", new DragEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Select target /Out/Row/Value", "ondrop", new DragEventArgs());
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(renderer.Editor.Value).Transform("<In><Item><Value>A</Value></Item><Item><Value>B</Value></Item></In>", TestContext.Current.CancellationToken);
            Assert.Equal(["A", "B"], System.Xml.Linq.XDocument.Parse(output).Root!.Elements("Row").Select(row => row.Element("Value")!.Value));
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(repeatOnly, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(original, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_DragCreatesNestedRepeatsWithoutChangingExistingFields()
    {
        const string sourceSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="In"><xs:complexType><xs:sequence><xs:element name="Title" type="xs:string"/><xs:element name="Order" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Item" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Name" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        const string targetSchema = """<xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema"><xs:element name="Out"><xs:complexType><xs:sequence><xs:element name="Title" type="xs:string"/><xs:element name="Invoice" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Id" type="xs:string"/><xs:element name="Line" maxOccurs="unbounded"><xs:complexType><xs:sequence><xs:element name="Name" type="xs:string"/></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:sequence></xs:complexType></xs:element></xs:schema>""";
        var original = JsonSerializer.Serialize(new XmlMappingViewModel { Version = 2, TargetRoot = "Out", SourceSchemas = [sourceSchema], TargetSchemas = [targetSchema], ValidateSource = false, ValidateTarget = false, Fields = [new() { SourcePath = "/In/Title", TargetPath = "Title" }] }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new SchemaRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(original);
            async Task Drag(string source, string target)
            {
                await renderer.DispatchAsync(root, "aria-label", "Select source " + source, "ondragstart", new DragEventArgs());
                await renderer.DispatchAsync(root, "aria-label", "Select target " + target, "ondrop", new DragEventArgs());
            }
            await Drag("/In/Order/Item", "/Out/Invoice/Line");
            Assert.Equal(original, renderer.Editor.Value);
            Assert.False(renderer.HasButton(root, "Confirm change"));
            await Drag("/In/Order", "/Out/Invoice");
            Assert.True(renderer.HasButton(root, "Confirm change"));
            await renderer.DispatchButtonAsync(root, "Confirm change");
            await Drag("/In/Order/Id", "/Out/Invoice/Id");
            var beforeNested = renderer.Editor.Value;
            await Drag("/In/Order/Item", "/Out/Invoice/Line");
            Assert.Equal(beforeNested, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Confirm change");
            await Drag("/In/Order/Item/Name", "/Out/Invoice/Line/Name");
            var output = new Mulse.CompatibilityPack.XmlMappingEngine(renderer.Editor.Value).Transform("<In><Title>Batch</Title><Order><Id>1</Id><Item><Name>A</Name></Item><Item><Name>B</Name></Item></Order><Order><Id>2</Id><Item><Name>C</Name></Item></Order></In>", TestContext.Current.CancellationToken);
            var result = System.Xml.Linq.XDocument.Parse(output).Root!;
            Assert.Equal("Batch", result.Element("Title")!.Value);
            var invoices = result.Elements("Invoice").ToArray();
            Assert.Equal(new[] { "1", "2" }, invoices.Select(invoice => invoice.Element("Id")!.Value));
            Assert.Equal(new[] { "A", "B" }, invoices[0].Elements("Line").Select(line => line.Element("Name")!.Value));
            Assert.Equal(new[] { "C" }, invoices[1].Elements("Line").Select(line => line.Element("Name")!.Value));
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(beforeNested, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task SharedTree_OpensExactXmlFieldRepeatAndConditionWithoutChangingSource()
    {
        var map = new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/Row/Value", TargetPath = "Row/Value" }],
            Repeats = [new() { SourcePath = "/In/Row", TargetPath = "Row" }],
            RecordConditions = [new() { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } }]
        };
        var json = JsonSerializer.Serialize(map, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "aria-label", "Collapse source /In", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Collapse target /Out", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Find source paths", "oninput", new ChangeEventArgs { Value = "Value" });
            await renderer.DispatchAsync(root, "aria-label", "Find target paths", "oninput", new ChangeEventArgs { Value = "no-match" });
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Select XML field /Out/Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("/In/Row/Value", renderer.Value(root, "XML source path"));
            Assert.Equal("", renderer.Value(root, "Find source paths") ?? "");
            Assert.Equal("", renderer.Value(root, "Find target paths") ?? "");
            await renderer.DispatchAsync(root, "aria-label", "Select XML repeat /Out/Row", "onclick", new MouseEventArgs());
            Assert.Equal("Row", renderer.Value(root, "XML repeat target path"));
            await renderer.DispatchAsync(root, "aria-label", "Select XML record condition /Out/Row", "onclick", new MouseEventArgs());
            Assert.Equal("Row", renderer.Value(root, "XML conditional record target path"));
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public void SharedTreeProjection_DoesNotTreatConditionInputsAsValueConnectionsOrMutateMap()
    {
        var map = new XmlMappingViewModel
        {
            TargetRoot = "t:Out",
            Fields = [new() { TargetPath = "t:Value", Expression = new() { Kind = "Source", SourcePath = "/s:In/s:Value" },
                Condition = new() { Kind = "Source", SourcePath = "/s:In/s:Flag" }, Operations = [new() { Kind = "Prefix", Argument = "x" }] }],
            Repeats = [new() { SourcePath = "/s:In/s:Row", TargetPath = "t:Rows" }],
            RecordConditions = [new() { TargetPath = "t:Rows", Condition = new() { Kind = "Source", SourcePath = "/s:In/s:Enabled" } }]
        };
        var before = JsonSerializer.Serialize(map);
        var connections = XmlTreeMappingProjection.Connections(map);
        Assert.Equal(3, connections.Count);
        Assert.Equal("/t:Out/t:Value", connections[0].TargetPath);
        Assert.Equal(["/s:In/s:Value"], connections[0].SourcePaths);
        Assert.Contains("Conditional field", connections[0].Description);
        Assert.Contains("1 operation", connections[0].Description);
        Assert.Equal(["/s:In/s:Row"], connections[1].SourcePaths);
        Assert.Empty(connections[2].SourcePaths);
        Assert.Equal(before, JsonSerializer.Serialize(map));
    }

    [Fact]
    public void SharedTreeProjection_JoinsAliasBranchesAndEndpointsWithoutChangingSavedPaths()
    {
        var map = new XmlMappingViewModel
        {
            TargetRoot = "t:Out", Namespaces = new() { ["s"] = "urn:source", ["t"] = "urn:target" },
            Fields = [new() { SourcePath = "/s:In/s:Row/s:Value", TargetPath = "t:Row/t:Value" }],
            Repeats = [new() { SourcePath = "/s:In/s:Row", TargetPath = "t:Row" }]
        };
        var sourceHints = XmlMappingGraph.InferTree("<a:In xmlns:a='urn:source'><a:Row><a:Value>A</a:Value></a:Row></a:In>", new Dictionary<string, string>(), out _)!;
        var targetHints = XmlMappingGraph.InferTree("<b:Out xmlns:b='urn:target'><b:Row><b:Value>A</b:Value></b:Row></b:Out>", new Dictionary<string, string>(), out _)!;
        var source = new XmlTreeMappingProjection.DisplayTree(XmlMappingGraph.Nodes(map, sourceHints, true, true), map.Namespaces);
        var target = new XmlTreeMappingProjection.DisplayTree(XmlMappingGraph.Nodes(map, targetHints, false, true), map.Namespaces);
        var before = JsonSerializer.Serialize(map);
        var connections = XmlTreeMappingProjection.DisplayConnections(map, source, target);
        Assert.Equal("/a:In/a:Row/a:Value", connections[0].SourcePaths.Single());
        Assert.Equal("/b:Out/b:Row/b:Value", connections[0].TargetPath);
        Assert.Equal("/a:In/a:Row", connections[1].SourcePaths.Single());
        Assert.Equal("/b:Out/b:Row", connections[1].TargetPath);
        Assert.Contains(source.Nodes, node => node.Path == connections[0].SourcePaths.Single() && node.Selection is not null);
        Assert.Contains(target.Nodes, node => node.Path == connections[0].TargetPath && node.Selection is not null);
        Assert.Equal("/b:Out/b:Row/t:New", target.Path("/t:Out/t:Row/t:New"));
        Assert.Equal(before, JsonSerializer.Serialize(map));
    }

    [Fact]
    public void SharedTreeProjection_PreservesAmbiguousNamespacePaths()
    {
        var map = new XmlMappingViewModel { Namespaces = new() { ["x"] = "urn:map" }, Fields = [new() { SourcePath = "/x:In/x:Value", TargetPath = "Value" }] };
        var tree = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["x"] = "urn:sample" },
            [new XmlSchemaRootViewModel("x:In", "/x:In", [new XmlSchemaFieldViewModel("/x:In/x:Value", "/In/Value", true, true, false, false, null)])]);
        var nodes = XmlMappingGraph.Nodes(map, tree, true);
        var display = new XmlTreeMappingProjection.DisplayTree(nodes, map.Namespaces);
        Assert.Equal(nodes.Select(node => node.Path), display.Nodes.Select(node => node.Path));
        Assert.Equal(2, display.Nodes.Count(node => node.Path == "/x:In/x:Value"));
        Assert.Equal("/x:In/x:Value", display.Path("/x:In/x:Value"));
    }

    [Fact]
    public void SharedTreeProjection_DoesNotAttachAbsentEndpointToDifferentNamespace()
    {
        var bindings = new Dictionary<string, string> { ["s"] = "urn:root", ["x"] = "urn:map" };
        var tree = new XmlSchemaTreeViewModel(new Dictionary<string, string> { ["a"] = "urn:root", ["x"] = "urn:sample" },
            [new XmlSchemaRootViewModel("a:In", "/a:In", [new XmlSchemaFieldViewModel("/a:In/x:Value", "/In/Value", true, true, false, false, null)])]);
        var map = new XmlMappingViewModel { Namespaces = new(bindings) };
        var display = new XmlTreeMappingProjection.DisplayTree(XmlMappingGraph.Nodes(map, tree, true), bindings);
        Assert.Equal("/s:In/x:Value", display.Path("/s:In/x:Value"));
        Assert.Equal("/a:In/x:Value", display.Path("/a:In/x:Value", tree.Namespaces));
        Assert.Equal("s:In/x:Value", display.Path("s:In/x:Value"));
        Assert.Equal("/s:In//x:Value", display.Path("/s:In//x:Value"));
        Assert.Equal("/s:In/", display.Path("/s:In/"));
    }

    [Fact]
    public async Task VisualOperationInput_UpdatesSharedDraftAndRequiresReviewForDestructiveChange()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Fields = [new() { SourcePath = "/In/Value", TargetPath = "Value", Operations = [new() { Kind = "Prefix", Argument = "old" }] }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 literal for Value", "oninput", new ChangeEventArgs { Value = "new" });
            Assert.Equal("new", renderer.Value(root, "XML operation literal argument"));
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 literal for Value", "onchange", new ChangeEventArgs { Value = "new" });
            Assert.Equal("new", renderer.SavedOperation().Argument);
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 for Value", "onchange", new ChangeEventArgs { Value = "UppercaseAscii" });
            Assert.Equal("Prefix", renderer.SavedOperation().Kind);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal("Prefix", renderer.Value(root, "Operation 1 for Value"));
            await renderer.DispatchAsync(root, "aria-label", "Operation 1 for Value", "onchange", new ChangeEventArgs { Value = "UppercaseAscii" });
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Equal("UppercaseAscii", renderer.SavedOperation().Kind);
            Assert.Null(renderer.SavedOperation().Argument);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal("Prefix", renderer.SavedOperation().Kind);
            Assert.Equal("new", renderer.SavedOperation().Argument);
        });
    }

    [Fact]
    public async Task VisualFormulaBuilders_ShareDraftsReviewAndUndo()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { TargetPath = "Value", Expression = XmlFormula.Starter() }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Visual literal formula argument", "oninput", new ChangeEventArgs { Value = "suffix" });
            Assert.Equal("suffix", renderer.Value(root, "Literal formula argument"));
            await renderer.DispatchButtonAsync(root, "Review visual literal argument");
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal("suffix", renderer.Value(root, "Visual literal formula argument"));
            await renderer.DispatchButtonAsync(root, "Review visual literal argument");
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Contains("suffix", renderer.Editor.Value);
            Assert.Equal(string.Empty, renderer.Value(root, "Visual literal formula argument"));
            await renderer.DispatchButtonAsync(root, "Review visual formula wrapper");
            Assert.True(renderer.HasButton(root, "Confirm change"));
            var beforeWrapper = renderer.Editor.Value;
            await renderer.DispatchAsync(root, "aria-label", "Visual formula wrapper function", "onchange", new ChangeEventArgs { Value = "StringLowerCase" });
            Assert.False(renderer.HasButton(root, "Confirm change"));
            Assert.Equal(beforeWrapper, renderer.Editor.Value);
            Assert.Equal("StringLowerCase", renderer.Value(root, "Formula wrapper function"));
            await renderer.DispatchButtonAsync(root, "Review visual formula wrapper");
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var field = JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0];
            Assert.Equal("StringLowerCase", field.Expression!.Function);
            Assert.Equal("suffix", field.Expression.Arguments[0].Arguments[^1].Constant);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task VisualFormulaArgument_ReorderRequiresConfirmationAndCanBeUndone()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { TargetPath = "Value", Expression = new() { Kind = "Function", Function = "StringConcat", Arguments = [new() { Kind = "Constant", Constant = "A" }, new() { Kind = "Constant", Constant = "B" }, new() { Kind = "Constant", Constant = "C" }] } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Review moving formula argument 1 down for Value", "onclick", new MouseEventArgs());
            Assert.Equal(json, renderer.Editor.Value);
            Assert.True(renderer.HasButton(root, "Confirm change"));
            await renderer.DispatchButtonAsync(root, "Confirm change");
            var changed = JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.Equal(new[] { "B", "A", "C" }, changed.Fields[0].Expression!.Arguments.Select(argument => argument.Constant));
            await renderer.DispatchAsync(root, "aria-label", "Review removing formula argument 3 for Value", "onclick", new MouseEventArgs());
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Equal(2, JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0].Expression!.Arguments.Count);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task VisualFormulaCondition_SharesDraftAndReviewsRemoval()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out", Fields = [new() { TargetPath = "Value", Expression = XmlFormula.Starter(), Condition = new() { Kind = "Constant", Constant = "true" } }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "class", "connection-title", "onclick", new MouseEventArgs());
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "oninput", new ChangeEventArgs { Value = "LogicalEq(" });
            Assert.Equal("LogicalEq(", renderer.Value(root, "XML mapping condition"));
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "onchange", new ChangeEventArgs { Value = "LogicalEq(" });
            Assert.Equal(json, renderer.Editor.Value);
            Assert.Equal("LogicalEq(", renderer.Value(root, "Visual XML mapping condition"));
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "oninput", new ChangeEventArgs { Value = "" });
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "onchange", new ChangeEventArgs { Value = "" });
            Assert.True(renderer.HasButton(root, "Confirm change"));
            Assert.Equal(json, renderer.Editor.Value);
            await renderer.DispatchButtonAsync(root, "Cancel change");
            Assert.Equal("'true'", renderer.Value(root, "Visual XML mapping condition"));
            await renderer.DispatchAsync(root, "aria-label", "Visual XML mapping condition", "onchange", new ChangeEventArgs { Value = "" });
            await renderer.DispatchButtonAsync(root, "Confirm change");
            Assert.Null(JsonSerializer.Deserialize<XmlMappingViewModel>(renderer.Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0].Condition);
            await renderer.DispatchButtonAsync(root, "Undo map edit");
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    [Fact]
    public async Task CanvasScopeNodes_OpenTheirExactRepeatRecordAndFieldWithoutChangingMap()
    {
        var json = JsonSerializer.Serialize(new XmlMappingViewModel
        {
            Version = 2, TargetRoot = "Out",
            Repeats = [new() { SourcePath = "/In/Item", TargetPath = "Row" }, new() { SourcePath = "/In/Other", TargetPath = "Other" }],
            RecordConditions = [new() { TargetPath = "Row", Condition = new() { Kind = "Constant", Constant = "true" } }, new() { TargetPath = "Other", Condition = new() { Kind = "Constant", Constant = "false" } }],
            Fields = [new() { TargetPath = "Row/Value", Expression = XmlFormula.Starter(), Condition = new() { Kind = "Constant", Constant = "true" } }, new() { SourcePath = "/In/Other/Value", TargetPath = "Other/Value" }]
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var http = new HttpClient(new NoRequests()) { BaseAddress = new Uri("http://localhost/") };
        await using var services = new ServiceCollection().AddLogging()
            .AddSingleton<IMulseApiClient>(new MulseApiClient(http)).AddSingleton<IJSRuntime>(new NoJs()).BuildServiceProvider();
        await using var renderer = new MappingRenderer(services);
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.MountAsync(json);
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas repeat Row for Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Row", renderer.Value(root, "XML repeat target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas repeat Other for Other/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Other", renderer.Value(root, "XML repeat target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas record condition Row for Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Row", renderer.Value(root, "XML conditional record target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas record condition Other for Other/Value", "onclick", new MouseEventArgs());
            Assert.Equal("Other", renderer.Value(root, "XML conditional record target path"));
            await renderer.DispatchAsync(root, "aria-label", "Edit canvas field condition for Row/Value", "onclick", new MouseEventArgs());
            Assert.Equal("'true'", renderer.Value(root, "Visual XML mapping condition"));
            Assert.Equal(json, renderer.Editor.Value);
        });
    }

    private sealed class MappingRenderer(IServiceProvider services) : Renderer(services, services.GetRequiredService<ILoggerFactory>())
    {
        public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();
        public XmlMappingEditor Editor { get; private set; } = null!;
        protected override void HandleException(Exception exception) => throw new InvalidOperationException("Mapping rendering failed.", exception);
        protected override Task UpdateDisplayAsync(in RenderBatch renderBatch) => Task.CompletedTask;
        public async Task<int> MountAsync(string json)
        {
            Editor = (XmlMappingEditor)InstantiateComponent(typeof(XmlMappingEditor));
            var root = AssignRootComponentId(Editor);
            await RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { [nameof(XmlMappingEditor.Value)] = json }));
            return root;
        }
        public async Task<int> MountWorkspaceAsync(Dictionary<string, string> settings)
        {
            var workspace = InstantiateComponent(typeof(XmlMapEditor));
            var root = AssignRootComponentId(workspace);
            await RenderRootComponentAsync(root, ParameterView.FromDictionary(new Dictionary<string, object?> { ["Module"] = "xml-mapping-render", ["Settings"] = settings }));
            return root;
        }
        public XmlStringOperationViewModel SavedOperation() => JsonSerializer.Deserialize<XmlMappingViewModel>(Editor.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Fields[0].Operations[0];
        public string? Value(int root, string ariaLabel) => Element(root, "aria-label", ariaLabel)
            .FirstOrDefault(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "value").AttributeValue?.ToString();
        public bool Hidden(int root, string ariaLabel) => Element(root, "aria-label", ariaLabel)
            .Any(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == "hidden" && frame.AttributeValue is true);
        public string? Attribute(int root, string label, string name) => Element(root, "aria-label", label)
            .FirstOrDefault(frame => frame.AttributeName == name).AttributeValue?.ToString();
        public string ContentById(int root, string id)
        {
            foreach (var component in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(component);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element) continue;
                    var contents = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (contents.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).Any(child => child.AttributeName == "id" && Equals(child.AttributeValue, id)))
                        return string.Concat(contents.Where(child => child.FrameType == RenderTreeFrameType.Text).Select(child => child.TextContent));
                }
            }
            throw new InvalidOperationException($"Description '{id}' not found.");
        }
        public Task DispatchAsync(int root, string attribute, string value, string eventName, EventArgs args)
            => DispatchEventAsync(Element(root, attribute, value).Single(frame => frame.FrameType == RenderTreeFrameType.Attribute && frame.AttributeName == eventName).AttributeEventHandlerId, null, args);
        public bool ButtonDisabled(int root, string text)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (children.Any(child => child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == text))
                        return children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).Any(child => child.AttributeName == "disabled" && child.AttributeValue is true);
                }
            }
            throw new InvalidOperationException($"Button '{text}' not found.");
        }
        public bool HasButton(int root, string text) => ComponentIds(root).Any(id =>
        {
            var frames = GetCurrentRenderTreeFrames(id);
            for (var index = 0; index < frames.Count; index++)
            {
                var frame = frames.Array[index];
                if (frame.FrameType == RenderTreeFrameType.Element && frame.ElementName == "button"
                    && frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).Any(child => child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == text)) return true;
            }
            return false;
        });
        public Task DispatchButtonAsync(int root, string text)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element || frame.ElementName != "button") continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    if (children.Any(child => child.FrameType == RenderTreeFrameType.Text && child.TextContent.Trim() == text))
                        return DispatchEventAsync(children.Single(child => child.FrameType == RenderTreeFrameType.Attribute && child.AttributeName == "onclick").AttributeEventHandlerId, null, new MouseEventArgs());
                }
            }
            throw new InvalidOperationException($"Button '{text}' not found.");
        }
        private RenderTreeFrame[] Element(int root, string attribute, string value)
        {
            foreach (var id in ComponentIds(root))
            {
                var frames = GetCurrentRenderTreeFrames(id);
                for (var index = 0; index < frames.Count; index++)
                {
                    var frame = frames.Array[index];
                    if (frame.FrameType != RenderTreeFrameType.Element) continue;
                    var children = frames.Array.Skip(index + 1).Take(frame.ElementSubtreeLength - 1).ToArray();
                    var attributes = children.TakeWhile(child => child.FrameType == RenderTreeFrameType.Attribute).ToArray();
                    if (attributes.Any(child => child.AttributeName == attribute && child.AttributeValue?.ToString() == value)) return attributes;
                }
            }
            throw new InvalidOperationException($"Element '{attribute}={value}' not found.");
        }
        private IEnumerable<int> ComponentIds(int root)
        {
            yield return root;
            var frames = GetCurrentRenderTreeFrames(root);
            for (var index = 0; index < frames.Count; index++)
                if (frames.Array[index].FrameType == RenderTreeFrameType.Component)
                    foreach (var id in ComponentIds(frames.Array[index].ComponentId)) yield return id;
        }
    }

    private sealed class NoRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => throw new InvalidOperationException("No API request is expected.");
    }
    private sealed class SchemaRequests : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/api/flow-designer/xml-mapping/schemas", request.RequestUri!.AbsolutePath);
            var body = await request.Content!.ReadFromJsonAsync<XmlSchemaAnalysisRequestViewModel>(cancellationToken);
            var tree = Service.Mapping.XmlSchemaInspector.Analyze(body!.Schemas, cancellationToken);
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(tree) };
        }
    }
#pragma warning disable BL0016 // This test double does not invoke JavaScript.
    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
            => identifier == "Blazor._internal.InputFile.init" ? ValueTask.FromResult(default(T)!) : throw new NotSupportedException(identifier);
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<T>(identifier, args);
    }
#pragma warning restore BL0016
}
#pragma warning restore BL0006
