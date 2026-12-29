using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Mulse.CompatibilityPack;
using Mulse.Modules.Abstractions;
using Mulse.Modules.BuiltIn.Augment;
using Mulse.Modules.ControlFlow;
using Mulse.Modules.Execution;
using Mulse.Modules.Mapping;
using Mulse.Modules.Payloads;
using Service.BizTalkImport;
using Service.Execution;
using Service.Flows;
using Service.Models;
using static Microsoft.Playwright.Assertions;

namespace Mulse.Ui.BrowserTests;

public sealed class ImportedMapWorkflowTests
{
    [Fact]
    public async Task BizTalkImport_SharedMapCanBeEditedAndReopenedWithoutChangingNativeFlow()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Directory.GetCurrentDirectory(), "mulse-import-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        IPlaywright? playwright = null;
        IBrowser? browser = null;
        try
        {
            var project = WriteFixture(directory);
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var analysis = await app.Services.GetRequiredService<IBizTalkImportService>().AnalyzeAsync(new AnalyzeBizTalkSolutionRequest
            {
                SourcePath = project, GenerateNativeFlow = true, DeriveNativeMapChoices = true
            }, token);
            var candidate = Assert.Single(analysis.FlowCandidates);
            using var client = new HttpClient { BaseAddress = Address(app) };
            using var response = await client.PostAsJsonAsync("/api/biztalk-import/flows", new CreateImportedBizTalkFlowRequest
            {
                SourcePath = project, GenerateNativeFlow = true, DeriveNativeMapChoices = true,
                SuggestedFlowId = candidate.SuggestedFlowId, NewFlowId = "imported-map-browser"
            }, token);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var flow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById("imported-map-browser");
            Assert.False(flow.Enabled);
            var flowJson = flow.Augments.Single().Settings["flowJson"];
            var definition = NativeFlowDefinition.Read(flowJson, allowBlocked: true);
            var statement = Assert.Single(definition.AllNodes(), node => node.Kind == NativeFlowNodeKind.Render);
            Assert.Equal(new[] { "request" }, statement.InputMessages);
            Assert.Equal("result", statement.MessageName);
            var choice = Assert.Single(RenderDispatchDefinition.Read(definition.RenderChoicesJson!), item => item.Value == "Acme.Partner.Maps.OrderToResult");
            Assert.Equal("structured-xml-map-render", choice.Module);
            var referenceToken = choice.Settings["mappingJson"];
            Assert.StartsWith("{{config:biztalk-map.", referenceToken);
            var reference = referenceToken[9..^2];
            var shapeToken = choice.Settings["shapeJson"];
            Assert.StartsWith("{{config:biztalk-map.", shapeToken);
            var shapeReference = shapeToken[9..^2];
            Assert.NotEqual(reference, shapeReference);
            var store = app.Services.GetRequiredService<IRuntimeConfigurationStore>();
            var originalMap = Assert.IsType<string>(store.TryGetConfigValue(reference));
            var original = Assert.IsType<string>(store.TryGetConfigValue(shapeReference));
            await store.DeleteConfigValueAsync(reference, token);
            using var duplicate = await client.PostAsJsonAsync("/api/biztalk-import/flows", new CreateImportedBizTalkFlowRequest
            {
                SourcePath = project, GenerateNativeFlow = true, DeriveNativeMapChoices = true,
                SuggestedFlowId = candidate.SuggestedFlowId, NewFlowId = flow.Id
            }, token);
            Assert.False(duplicate.IsSuccessStatusCode);
            Assert.Null(store.TryGetConfigValue(reference));
            await store.SetConfigValueAsync(reference, originalMap, token);

            playwright = await Playwright.CreateAsync();
            browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
            await using (var context = await browser.NewContextAsync(new() { BaseURL = Address(app).ToString() }))
            {
                var page = await context.NewPageAsync();
                await page.GotoAsync("/config-values");
                await page.GetByRole(AriaRole.Row).Filter(new() { HasText = shapeReference }).GetByRole(AriaRole.Button, new() { Name = "Edit XML shape visually" }).ClickAsync();
                var editor = page.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
                await editor.GetByText("Output settings", new() { Exact = true }).ClickAsync();
                var root = editor.GetByLabel("XML shape element name");
                await Expect(root).ToHaveValueAsync("{urn:target}Result");
                await root.FillAsync("{urn:target}Invoice");
                Assert.Equal(original, store.TryGetConfigValue(shapeReference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Validate and apply shape" }).ClickAsync();
                Assert.Equal(original, store.TryGetConfigValue(shapeReference));
                await editor.GetByRole(AriaRole.Button, new() { Name = "Review shared map save" }).ClickAsync();
                await editor.GetByRole(AriaRole.Button, new() { Name = "Confirm shared map save" }).ClickAsync();
                await Expect(page.GetByText("Saved shared map", new() { Exact = false })).ToBeVisibleAsync();
            }
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var reopenedStore = app.Services.GetRequiredService<IRuntimeConfigurationStore>();
            var saved = Assert.IsType<string>(reopenedStore.TryGetConfigValue(shapeReference));
            Assert.NotEqual(original, saved);
            Assert.Equal(originalMap, reopenedStore.TryGetConfigValue(reference));
            Assert.Equal(flowJson, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments.Single().Settings["flowJson"]);
            var output = await RenderAsync(app, choice.Module, choice.Settings, "<Order xmlns='urn:source' code='A'><Id>42</Id></Order>", token);
            Assert.Equal(XName.Get("Invoice", "urn:target"), output.Root!.Name);
            Assert.Equal("42", output.Root.Element("Number")!.Value);

            var savedFlow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            var nativeExecutor = new NativeControlFlowAugmentModule(new RejectingAugmentInvoker(), app.Services.GetRequiredService<IRenderModuleInvoker>(),
                app.Services.GetRequiredService<IFlowOrchestrationStateStore>(), app.Services.GetRequiredService<TimeProvider>());
            var input = new IntegrationPayload("Order.xml", BinaryData.FromString("<Order xmlns='urn:source' code='A'><Id>42</Id></Order>"), "application/xml",
                new Dictionary<string, string> { ["group"] = "browser-map-group", ["messageId"] = "browser-map-message", ["channel"] = "input" });
            var nativeContext = new FlowExecutionContext(flow.Id, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            var nativeResult = await nativeExecutor.AugmentAsync(nativeContext, new IntegrationBatch([input]), savedFlow.Augments.Single(), token);
            Assert.Equal(FlowExecutionDisposition.Continue, nativeContext.Disposition);
            Assert.Equal(input.GetText(), Assert.Single(nativeResult.Payloads).GetText());
            var orchestrationStore = app.Services.GetRequiredService<IFlowOrchestrationStateStore>();
            var correlationKey = NativeDurableExecutor.CorrelationKey("browser-map-group");
            var checkpoint = await orchestrationStore.GetAsync(flow.Id, correlationKey, token);
            Assert.Equal("Completed", checkpoint?.Native?.State.Status);
            var nativePayload = Assert.Single(checkpoint!.Native!.State.Messages["result"]).Restore();
            var nativeOutput = XDocument.Parse(nativePayload.GetText());
            Assert.Equal(XName.Get("Invoice", "urn:target"), nativeOutput.Root!.Name);
            Assert.Equal("A", nativeOutput.Root.Attribute("code")!.Value);
            Assert.Equal("42", nativeOutput.Root.Element("Number")!.Value);
            Assert.Equal("application/xml", nativePayload.ContentType);
            Assert.Equal("browser-map-group", nativePayload.Metadata["group"]);
            Assert.Equal("browser-map-message", nativePayload.Metadata["messageId"]);
            Assert.Equal("input", nativePayload.Metadata["channel"]);
            Assert.Equal("structured-xml-map-render", nativePayload.Metadata["renderedBy"]);
            Assert.Equal("structured-xml-map-render", nativePayload.Metadata["mappedBy"]);
            Assert.Equal("Xml", nativePayload.Metadata["renderedFormat"]);
            await orchestrationStore.DeleteAsync(flow.Id, correlationKey, token);

            using var reimportClient = new HttpClient { BaseAddress = Address(app) };
            using var reimport = await reimportClient.PostAsJsonAsync("/api/biztalk-import/flows", new CreateImportedBizTalkFlowRequest
            {
                SourcePath = project, GenerateNativeFlow = true, DeriveNativeMapChoices = true,
                SuggestedFlowId = candidate.SuggestedFlowId, NewFlowId = "imported-map-copy"
            }, token);
            Assert.Equal(HttpStatusCode.Created, reimport.StatusCode);
            Assert.Equal(saved, app.Services.GetRequiredService<IRuntimeConfigurationStore>().TryGetConfigValue(shapeReference));
            var copy = app.Services.GetRequiredService<IFlowDefinitionService>().GetById("imported-map-copy");
            Assert.False(copy.Enabled);
            var copyDefinition = NativeFlowDefinition.Read(copy.Augments.Single().Settings["flowJson"], allowBlocked: true);
            var copyChoice = Assert.Single(RenderDispatchDefinition.Read(copyDefinition.RenderChoicesJson!), item => item.Value == choice.Value);
            Assert.Equal(referenceToken, copyChoice.Settings["mappingJson"]);
            Assert.Equal(shapeToken, copyChoice.Settings["shapeJson"]);
            await using var reopened = await browser.NewContextAsync(new() { BaseURL = Address(app).ToString() });
            var reopenedPage = await reopened.NewPageAsync();
            await reopenedPage.GotoAsync("/config-values");
            await reopenedPage.GetByRole(AriaRole.Row).Filter(new() { HasText = shapeReference }).GetByRole(AriaRole.Button, new() { Name = "Edit XML shape visually" }).ClickAsync();
            var reopenedEditor = reopenedPage.GetByRole(AriaRole.Region, new() { Name = "Stored map editor" });
            await reopenedEditor.GetByText("Output settings", new() { Exact = true }).ClickAsync();
            await Expect(reopenedEditor.GetByLabel("XML shape element name")).ToHaveValueAsync("{urn:target}Invoice");
            var sourcePath = Path.Combine(directory, "Order.xsd");
            var mapPath = Path.Combine(directory, "OrderToResult.btm");
            await File.WriteAllTextAsync(sourcePath, (await File.ReadAllTextAsync(sourcePath, token)).Replace("name='Id'", "name='Alternate'", StringComparison.Ordinal), token);
            var targetPath = Path.Combine(directory, "Result.xsd");
            await File.WriteAllTextAsync(targetPath, (await File.ReadAllTextAsync(targetPath, token)).Replace("name='Result'", "name='Receipt'", StringComparison.Ordinal), token);
            var changedMap = (await File.ReadAllTextAsync(mapPath, token))
                .Replace("local-name()='Id'", "local-name()='Alternate'", StringComparison.Ordinal)
                .Replace("local-name()='Result'", "local-name()='Receipt'", StringComparison.Ordinal)
                .Replace("RootNode_Name=\"Result\"", "RootNode_Name=\"Receipt\"", StringComparison.Ordinal);
            await File.WriteAllTextAsync(mapPath, changedMap, token);
            var import = new CreateImportedBizTalkFlowRequest
            {
                SourcePath = project, GenerateNativeFlow = true, DeriveNativeMapChoices = true, SuggestedFlowId = candidate.SuggestedFlowId
            };
            using var planResponse = await reimportClient.PostAsJsonAsync($"/api/biztalk-import/flows/{flow.Id}/update-plan", import, token);
            planResponse.EnsureSuccessStatusCode();
            var plan = await planResponse.Content.ReadFromJsonAsync<BizTalkUpdatePlan>(token);
            Assert.NotNull(plan);
            var piece = Assert.Single(plan.Pieces, item => item.Key == "config:" + shapeReference);
            Assert.Equal(BizTalkUpdatePieceState.Conflict, piece.State);
            var mapPiece = Assert.Single(plan.Pieces, item => item.Key == "config:" + reference);
            Assert.Equal(BizTalkUpdatePieceState.UpdateInPlace, mapPiece.State);
            Assert.False(string.IsNullOrWhiteSpace(plan.ReviewToken));
            var update = new UpdateImportedBizTalkFlowRequest { Import = import, ReplacePieces = [piece.Key, mapPiece.Key], ReviewToken = plan.ReviewToken };
            var currentStore = app.Services.GetRequiredService<IRuntimeConfigurationStore>();
            using var invalidResponse = await reimportClient.PostAsJsonAsync($"/api/biztalk-import/flows/{flow.Id}/update", update with { ReviewToken = "invalid" }, token);
            Assert.False(invalidResponse.IsSuccessStatusCode);
            Assert.Equal(saved, currentStore.TryGetConfigValue(shapeReference));
            await currentStore.SetConfigValueAsync(shapeReference, "changed since review", token);
            using var staleResponse = await reimportClient.PostAsJsonAsync($"/api/biztalk-import/flows/{flow.Id}/update", update, token);
            Assert.False(staleResponse.IsSuccessStatusCode);
            Assert.Equal("changed since review", currentStore.TryGetConfigValue(shapeReference));
            Assert.Equal(flowJson, app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Augments.Single().Settings["flowJson"]);
            await currentStore.SetConfigValueAsync(shapeReference, saved, token);
            using var revertedResponse = await reimportClient.PostAsJsonAsync($"/api/biztalk-import/flows/{flow.Id}/update", update, token);
            Assert.False(revertedResponse.IsSuccessStatusCode);
            Assert.Equal(saved, currentStore.TryGetConfigValue(shapeReference));
            using var refreshedPlanResponse = await reimportClient.PostAsJsonAsync($"/api/biztalk-import/flows/{flow.Id}/update-plan", import, token);
            refreshedPlanResponse.EnsureSuccessStatusCode();
            var refreshedPlan = await refreshedPlanResponse.Content.ReadFromJsonAsync<BizTalkUpdatePlan>(token);
            Assert.NotNull(refreshedPlan);
            using var updateResponse = await reimportClient.PostAsJsonAsync($"/api/biztalk-import/flows/{flow.Id}/update", update with { ReviewToken = refreshedPlan.ReviewToken }, token);
            updateResponse.EnsureSuccessStatusCode();
            var updatedMap = Assert.IsType<string>(app.Services.GetRequiredService<IRuntimeConfigurationStore>().TryGetConfigValue(reference));
            Assert.NotEqual(originalMap, updatedMap);
            var updatedShape = Assert.IsType<string>(app.Services.GetRequiredService<IRuntimeConfigurationStore>().TryGetConfigValue(shapeReference));
            Assert.NotEqual(saved, updatedShape);
            var updatedOutput = await RenderAsync(app, choice.Module, choice.Settings, "<Order xmlns='urn:source' code='A'><Alternate>99</Alternate></Order>", token);
            Assert.Equal(XName.Get("Receipt", "urn:target"), updatedOutput.Root!.Name);
            Assert.Equal("A", updatedOutput.Root.Attribute("code")!.Value);
            Assert.Equal("99", updatedOutput.Root.Element("Number")!.Value);
            Assert.False(app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id).Enabled);
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            Assert.Equal(updatedMap, app.Services.GetRequiredService<IRuntimeConfigurationStore>().TryGetConfigValue(reference));
            Assert.Equal(updatedShape, app.Services.GetRequiredService<IRuntimeConfigurationStore>().TryGetConfigValue(shapeReference));
            var updatedFlow = app.Services.GetRequiredService<IFlowDefinitionService>().GetById(flow.Id);
            Assert.False(updatedFlow.Enabled);
            Assert.NotEqual(flow.Migration!.Origin!.ImportedUtc, updatedFlow.Migration!.Origin!.ImportedUtc);
        }
        finally
        {
            if (browser is not null) await browser.DisposeAsync();
            playwright?.Dispose();
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var name in new[] { "Partner.btproj", "Order.xsd", "Result.xsd", "OrderToResult.btm", "Flow.odx", "workspace.db", "workspace.db-wal", "workspace.db-shm", "workspace.db.owner.lock" })
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path)) File.Delete(path);
            }
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    [Fact]
    public async Task ConditionalConfigEndpoint_RejectsInvalidAndStaleWritesAndPersistsSuccess()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "mulse-config-browser-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var database = Path.Combine(directory, "workspace.db");
        var keyVariable = "MULSE_BROWSER_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyVariable, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        WebApplication? app = null;
        try
        {
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var store = app.Services.GetRequiredService<IRuntimeConfigurationStore>();
            await store.SetConfigValueAsync("biztalk-map.test", "original", token);
            using var client = new HttpClient { BaseAddress = Address(app) };
            const string url = "/api/config-values/biztalk-map.test/if-unchanged";
            using var missing = await client.PutAsJsonAsync("/api/config-values/missing/if-unchanged", new { expected = "original", value = "new" }, token);
            Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
            using var invalid = await client.PutAsJsonAsync(url, new { expected = (string?)null, value = "new" }, token);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            using var oversized = await client.PutAsJsonAsync(url, new { expected = "original", value = new string('x', 1_000_001) }, token);
            Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
            using var success = await client.PutAsJsonAsync(url, new { expected = "original", value = "saved" }, token);
            Assert.Equal(HttpStatusCode.NoContent, success.StatusCode);
            using var stale = await client.PutAsJsonAsync(url, new { expected = "original", value = "stale" }, token);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal("saved", store.TryGetConfigValue("biztalk-map.test"));
            const string revisionUrl = "/api/config-values/biztalk-map.test/if-revision";
            var revision = store.GetState().ConfigRevisions["biztalk-map.test"];
            using var invalidRevision = await client.PutAsJsonAsync(revisionUrl, new { expectedRevision = Guid.Empty, value = "draft" }, token);
            Assert.Equal(HttpStatusCode.BadRequest, invalidRevision.StatusCode);
            using var missingRevision = await client.PutAsJsonAsync("/api/config-values/missing/if-revision", new { expectedRevision = revision, value = "draft" }, token);
            Assert.Equal(HttpStatusCode.Conflict, missingRevision.StatusCode);
            await store.SetConfigValueAsync("biztalk-map.test", "changed", token);
            await store.SetConfigValueAsync("biztalk-map.test", "saved", token);
            using var reverted = await client.PutAsJsonAsync(revisionUrl, new { expectedRevision = revision, value = "draft" }, token);
            Assert.Equal(HttpStatusCode.Conflict, reverted.StatusCode);
            var current = store.GetState().ConfigRevisions["biztalk-map.test"];
            using var revisionSuccess = await client.PutAsJsonAsync(revisionUrl, new { expectedRevision = current, value = "final" }, token);
            Assert.Equal(HttpStatusCode.OK, revisionSuccess.StatusCode);
            var committed = await revisionSuccess.Content.ReadFromJsonAsync<ConfigValueRevisionResponse>(token);
            Assert.NotNull(committed);
            Assert.Equal(store.GetState().ConfigRevisions["biztalk-map.test"], committed.Revision);
            await BrowserHarnessHost.StopAsync(app, token);
            app = null;
            app = await BrowserHarnessHost.StartAsync(["--urls", "http://127.0.0.1:0"], "Development", token, database, keyVariable);
            var reloaded = app.Services.GetRequiredService<IRuntimeConfigurationStore>();
            Assert.Equal("final", reloaded.TryGetConfigValue("biztalk-map.test"));
            Assert.Equal(committed.Revision, reloaded.GetState().ConfigRevisions["biztalk-map.test"]);
        }
        finally
        {
            if (app is not null) await BrowserHarnessHost.StopAsync(app, token);
            Environment.SetEnvironmentVariable(keyVariable, null);
            foreach (var name in new[] { "workspace.db", "workspace.db-wal", "workspace.db-shm", "workspace.db.owner.lock" })
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path)) File.Delete(path);
            }
            if (Directory.Exists(directory)) Directory.Delete(directory);
        }
    }

    private static async Task<XDocument> RenderAsync(WebApplication app, string module, IReadOnlyDictionary<string, string> settings, string xml, CancellationToken token)
    {
        var input = new IntegrationBatch([new IntegrationPayload("Order.xml", BinaryData.FromString(xml), "application/xml", new Dictionary<string, string>())]);
        var result = await app.Services.GetRequiredService<IRenderModuleInvoker>().RenderAsync(module,
            new FlowExecutionContext("browser-map", Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow), input, settings, token);
        return XDocument.Parse(Assert.Single(result.Payloads).GetText());
    }

    private sealed class RejectingAugmentInvoker : IAugmentModuleInvoker
    {
        public Task<IntegrationBatch> AugmentAsync(string moduleId, FlowExecutionContext context, IntegrationBatch batch,
            IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
            => throw new NotSupportedException($"Imported map fixture unexpectedly invoked augment '{moduleId}'.");
    }

    private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

    private static string WriteFixture(string directory)
    {
        const string source = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:source' elementFormDefault='qualified'><xs:element name='Order'><xs:complexType><xs:sequence><xs:element name='Id' type='xs:string'/></xs:sequence><xs:attribute name='code' type='xs:string' use='required'/></xs:complexType></xs:element></xs:schema>";
        const string target = "<xs:schema xmlns:xs='http://www.w3.org/2001/XMLSchema' targetNamespace='urn:target'><xs:element name='Result'><xs:complexType><xs:sequence><xs:element name='Number' type='xs:string'/></xs:sequence><xs:attribute name='code' type='xs:string' use='required'/></xs:complexType></xs:element></xs:schema>";
        const string project = "<Project><PropertyGroup><AssemblyName>Acme.Partner</AssemblyName><RootNamespace>Acme.Partner</RootNamespace></PropertyGroup><ItemGroup><Schema Include='Order.xsd'><Namespace>Acme.Partner.Schemas</Namespace><TypeName>Order</TypeName></Schema><Schema Include='Result.xsd'><Namespace>Acme.Partner.Schemas</Namespace><TypeName>Result</TypeName></Schema><Map Include='OrderToResult.btm'><Namespace>Acme.Partner.Maps</Namespace><TypeName>OrderToResult</TypeName></Map><XLang Include='Flow.odx'/></ItemGroup></Project>";
        static string MapPath(string parent, string child) => $"/*[local-name()='<Schema>']/*[local-name()='{parent}']/{child}";
        var map = new XElement("mapsource",
            new XElement("SrcTree", new XAttribute("RootNode_Name", "Order"), new XElement("Reference", new XAttribute("Location", "Acme.Partner.Schemas.Order"))),
            new XElement("TrgTree", new XAttribute("RootNode_Name", "Result"), new XElement("Reference", new XAttribute("Location", "Acme.Partner.Schemas.Result"))),
            new XElement("Pages", new XElement("Page", new XElement("Links",
                new XElement("Link", new XAttribute("LinkFrom", MapPath("Order", "@*[local-name()='code']")), new XAttribute("LinkTo", MapPath("Result", "@*[local-name()='code']"))),
                new XElement("Link", new XAttribute("LinkFrom", MapPath("Order", "*[local-name()='Id']")), new XAttribute("LinkTo", MapPath("Result", "*[local-name()='Number']")))))));
        XNamespace design = "http://schemas.microsoft.com/BizTalk/2003/DesignerData";
        XElement Prop(string name, string value) => new(design + "Property", new XAttribute("Name", name), new XAttribute("Value", value));
        XElement Shape(string type, string name, params object[] children) => new(design + "Element", new XAttribute("Type", type), Prop("Name", name), children);
        XElement Part(string link, string message) => new(design + "Element", new XAttribute("Type", "MessagePartRef"), new XAttribute("ParentLink", link), Prop("MessageRef", message), Prop("Name", "ref-" + message));
        var odx = new XElement(design + "MetaModel", Shape("ServiceDeclaration", "Service",
            Shape("MessageDeclaration", "request"), Shape("MessageDeclaration", "result"),
            Shape("ServiceBody", "Body", Shape("Receive", "input", Prop("MessageName", "request"), Prop("PortName", "input")),
                Shape("Construct", "Build result", Shape("Transform", "Apply map", Prop("ClassName", "Acme.Partner.Maps.OrderToResult"),
                    Part("Transform_InputMessagePartRef", "request"), Part("Transform_OutputMessagePartRef", "result")),
                    Shape("MessageRef", "resultRef", Prop("Ref", "result"))))));
        File.WriteAllText(Path.Combine(directory, "Order.xsd"), source);
        File.WriteAllText(Path.Combine(directory, "Result.xsd"), target);
        File.WriteAllText(Path.Combine(directory, "OrderToResult.btm"), map.ToString());
        File.WriteAllText(Path.Combine(directory, "Flow.odx"), "<?xml version='1.0'?>" + odx);
        var path = Path.Combine(directory, "Partner.btproj");
        File.WriteAllText(path, project);
        return path;
    }
}
