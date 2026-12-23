using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Mulse.Ui.BrowserHarness;
using Mulse.Ui.Services;
using Service;
using Service.Endpoints;
using Service.Flows;
using System.Text.Json.Serialization;

await using var app = await BrowserHarnessHost.StartAsync(args);
await app.WaitForShutdownAsync();

public static class BrowserHarnessHost
{
    public static async Task<WebApplication> StartAsync(string[] args, string? environment = null, CancellationToken cancellationToken = default,
        string? databasePath = null, string? keyEnvironmentVariable = null, Func<HttpMessageHandler>? httpHandlerFactory = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(BrowserHarnessHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = environment
        });
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        if (databasePath is null)
            builder.Services.AddSingleton<IFlowDesignService, BrowserHarnessFlowDesignService>();
        else
        {
            if (!Path.IsPathFullyQualified(databasePath) || string.IsNullOrWhiteSpace(keyEnvironmentVariable))
                throw new ArgumentException("Persistent browser tests require an absolute database path and a dedicated encryption-key environment variable.");
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Persistence:Provider"] = "Sqlite",
                ["Persistence:ApplyMigrations"] = "true",
                ["ConnectionStrings:Mulse"] = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString(),
                ["Mulse:RuntimeStatePath"] = Path.Combine(Path.GetDirectoryName(databasePath)!, "unused-legacy-state.json"),
                ["Mulse:Encryption:KeyEnvironmentVariable"] = keyEnvironmentVariable
            });
            builder.Services.AddMulsePlatform(builder.Configuration, builder.Environment.ContentRootPath);
            builder.Services.RemoveAll<IHostedService>();
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        }
        builder.Services.AddSingleton<IDataProtectionProvider>(_ => new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IMulseApiClient>(services =>
        {
            var addresses = services.GetRequiredService<BrowserHarnessAddress>();
            var client = httpHandlerFactory is null ? new HttpClient() : new HttpClient(httpHandlerFactory());
            client.BaseAddress = addresses.BaseAddress;
            return new MulseApiClient(client);
        });
        builder.Services.AddSingleton<BrowserHarnessAddress>();

        var repositoryRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (repositoryRoot is not null && !File.Exists(Path.Combine(repositoryRoot.FullName, "Mulse.slnx")))
            repositoryRoot = repositoryRoot.Parent;
        if (repositoryRoot is null) throw new InvalidOperationException("The browser harness could not locate the repository root.");
        var outputDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var configuration = outputDirectory.Parent?.Name ?? throw new InvalidOperationException("The browser harness could not determine the build configuration.");
        var scopedStyles = Path.Combine(repositoryRoot.FullName, "Mulse.Ui", "obj", configuration, outputDirectory.Name, "scopedcss", "bundle", "Mulse.Ui.styles.css");
        if (!File.Exists(scopedStyles)) throw new InvalidOperationException("The generated Mulse.Ui scoped styles are missing; build the UI project before running browser tests.");

        var app = builder.Build();
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = new PhysicalFileProvider(Path.Combine(repositoryRoot.FullName, "Mulse.Ui", "wwwroot"))
        });
        app.UseAntiforgery();
        app.MapDesignerEndpoints();
        if (databasePath is not null)
        {
            app.MapNativeNamedRenderPreviewEndpoints();
            app.MapModuleEndpoints();
            app.MapFlowEndpoints();
            app.MapConfigValueEndpoints();
            app.MapEncryptionEndpoints();
            app.MapBizTalkMigrationEndpoints();
        }
        app.MapGet("/harness-ui.styles.css", () => Results.File(scopedStyles, "text/css"));
        app.MapStaticAssets();
        app.MapRazorComponents<BrowserApp>().AddInteractiveServerRenderMode();
        try
        {
            await app.StartAsync(cancellationToken);
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            app.Services.GetRequiredService<BrowserHarnessAddress>().BaseAddress = new Uri(address);
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public static async Task StopAsync(WebApplication app, CancellationToken cancellationToken)
    {
        try { await app.StopAsync(cancellationToken); }
        finally { await app.DisposeAsync(); }
    }
}

internal sealed class BrowserHarnessAddress
{
    public Uri BaseAddress { get; set; } = new("http://127.0.0.1:5189");
}
