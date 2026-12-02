using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Mulse.Modules.Orchestration;
using Mulse.Ui.Models;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Middleware;

namespace Service.Tests;

public sealed class OdxControlFlowApiTests
{
    [Fact]
    public async Task UiClientDownloadsOnlySelectedOrchestrationSource_WithoutApprovingOrCreatingFlows()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mulse-odx-download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var name in new[] { "First", "Second" })
                await File.WriteAllTextAsync(Path.Combine(directory, name + ".odx"), $$"""
                    // source wrapper
                    <?xml version="1.0"?>
                    <om:MetaModel xmlns:om="http://schemas.microsoft.com/BizTalk/2003/DesignerData">
                      <om:Element Type="Module" OID="module">
                        <om:Property Name="Name" Value="Example" />
                        <om:Element Type="ServiceDeclaration" OID="{{name}}">
                          <om:Property Name="Name" Value="{{name}}" />
                          <om:Element Type="ServiceBody"><om:Element Type="While" OID="loop-{{name}}">
                            <om:Property Name="Expression" Value="private-expression-{{name}}" />
                          </om:Element></om:Element>
                        </om:Element>
                      </om:Element>
                    </om:MetaModel>
                    // generated code must not execute
                    """, TestContext.Current.CancellationToken);
            var project = Path.Combine(directory, "Example.btproj");
            await File.WriteAllTextAsync(project, "<Project><ItemGroup><XLang Include='First.odx'/><XLang Include='Second.odx'/></ItemGroup></Project>", TestContext.Current.CancellationToken);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
            builder.WebHost.UseUrls("http://127.0.0.1:0"); builder.Logging.ClearProviders();
            builder.Services.AddProblemDetails(); builder.Services.AddExceptionHandler<ApiExceptionHandler>(); ApiTestValidation.Register(builder.Services);
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
            builder.Services.AddSingleton<IBizTalkImportService>(new BizTalkImportService());
            builder.Services.AddSingleton<IFlowDefinitionService>(_ => throw new InvalidOperationException("Source downloads must not create or execute flows."));
            await using var app = builder.Build(); app.UseExceptionHandler(); app.MapBizTalkMigrationEndpoints(); await app.StartAsync(TestContext.Current.CancellationToken);
            try
            {
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var http = new HttpClient { BaseAddress = new Uri(address) }; var client = new MulseApiClient(http);
                var analysis = await client.AnalyzeBizTalkSolutionAsync(new(project), TestContext.Current.CancellationToken);
                Assert.Equal(2, analysis.FlowCandidates.Count);
                foreach (var candidate in analysis.FlowCandidates)
                {
                    Assert.False(candidate.DraftFlow.Enabled);
                    Assert.NotNull(candidate.DraftFlow.Migration);
                    var name = candidate.DraftFlow.Migration.SourceOrchestration!;
                    var file = await client.DownloadBizTalkControlFlowAsync(new(project, candidate.SuggestedFlowId), TestContext.Current.CancellationToken);
                    Assert.EndsWith("-control-flow.json", file.FileName); Assert.StartsWith("application/json", file.ContentType);
                    var program = JsonSerializer.Deserialize<OdxProgram>(file.Content, JsonSerializerOptions.Web)!;
                    var service = Assert.Single(Assert.Single(program.Roots).Children);
                    Assert.Equal(name, service.Name); Assert.Equal(name, service.SourceId);
                    var loop = Assert.Single(Assert.Single(service.Children).Children);
                    Assert.Equal("private-expression-" + name, loop.Properties["Expression"]);
                    var inventory = Assert.Single(candidate.DraftFlow.Migration.Artifacts, a => a.Kind == "Orchestration").Orchestration!;
                    var shape = Assert.Single(inventory.Shapes, shape => shape.Id == loop.Id);
                    Assert.Equal(shape.SourceLine, loop.SourceLine); Assert.Equal(shape.ParentId, loop.ParentId);
                    Assert.DoesNotContain("Expression", shape.References.Keys);
                    Assert.DoesNotContain("private-expression-", JsonSerializer.Serialize(candidate.DraftFlow.Migration));
                    var translated = Assert.Single(candidate.ScaffoldedModules, artifact => artifact.ModuleId.StartsWith("odx-translated-", StringComparison.Ordinal) && artifact.FileName.EndsWith(".cs", StringComparison.Ordinal));
                    Assert.Contains("private-expression-" + name, translated.SourceCode);
                    Assert.DoesNotContain("private-expression-" + (name == "First" ? "Second" : "First"), translated.SourceCode);
                    var sourceFile = await client.DownloadBizTalkScaffoldedModuleAsync(translated.ModuleId, new(project, candidate.SuggestedFlowId), TestContext.Current.CancellationToken);
                    Assert.Equal(translated.FileName, sourceFile.FileName);
                    Assert.Equal(translated.SourceCode, System.Text.Encoding.UTF8.GetString(sourceFile.Content));
                    var zipFile = await client.DownloadBizTalkScaffoldedModulesAsync(new(project, candidate.SuggestedFlowId), TestContext.Current.CancellationToken);
                    using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(zipFile.Content));
                    Assert.Equal(candidate.ScaffoldedModules.Count, zip.Entries.Count);
                    Assert.Contains(zip.Entries, entry => entry.FullName == translated.FileName);
                    var report = Assert.Single(zip.Entries, entry => entry.FullName.EndsWith(".translation.json", StringComparison.Ordinal));
                    using var reportStream = report.Open();
                    using var reportJson = await JsonDocument.ParseAsync(reportStream, cancellationToken: TestContext.Current.CancellationToken);
                    Assert.NotEmpty(reportJson.RootElement.GetProperty("diagnostics").EnumerateArray());
                }
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.DownloadBizTalkControlFlowAsync(new(project, "not-a-candidate"), TestContext.Current.CancellationToken));
            }
            finally { await app.StopAsync(TestContext.Current.CancellationToken); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
