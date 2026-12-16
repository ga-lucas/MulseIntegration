using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.FileProviders;
using Mulse.Ui.BrowserHarness;
using Mulse.Ui.Services;
using Service.Endpoints;
using Service.Flows;

await using var app = await BrowserHarnessHost.StartAsync(args);
await app.WaitForShutdownAsync();

public static class BrowserHarnessHost
{
    public static async Task<WebApplication> StartAsync(string[] args, string? environment = null, CancellationToken cancellationToken = default)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(BrowserHarnessHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = environment
        });
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddSingleton<IFlowDesignService, BrowserHarnessFlowDesignService>();
        builder.Services.AddSingleton<IDataProtectionProvider>(_ => new EphemeralDataProtectionProvider());
        builder.Services.AddScoped<IMulseApiClient>(services =>
        {
            var addresses = services.GetRequiredService<BrowserHarnessAddress>();
            return new MulseApiClient(new HttpClient { BaseAddress = addresses.BaseAddress });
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
}

internal sealed class BrowserHarnessAddress
{
    public Uri BaseAddress { get; set; } = new("http://127.0.0.1:5189");
}
