using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Configuration;

var builder = DistributedApplication.CreateBuilder(args);

var linuxService = builder.Configuration.GetValue("LocalDevelopment:LinuxService", false);
var externalKeycloak = builder.Configuration.GetValue("LocalAuth:UseExternalKeycloak", false);
if (linuxService && externalKeycloak)
    throw new InvalidOperationException("The Linux service profile requires the Aspire-managed Keycloak with its shared issuer hostname.");
var keycloakPort = builder.Configuration.GetValue("LocalAuth:Port", 8081);
var keycloakHost = linuxService ? "mulse-auth.test" : "localhost";
var keycloakUrl = $"http://{keycloakHost}:{keycloakPort}";
var authority = $"{keycloakUrl}/realms/mulse";
IResourceBuilder<IResource> authentication;

if (builder.Configuration.GetValue("LocalAuth:UseExternalKeycloak", false))
{
    authentication = builder.AddExternalService("keycloak", keycloakUrl)
        .WithHttpHealthCheck("/realms/mulse/.well-known/openid-configuration");
}
else
{
    var databasePassword = builder.AddParameter("keycloak-db-password", secret: true);
    var adminPassword = builder.AddParameter("keycloak-admin-password", secret: true);
    var adminUsername = builder.Configuration["LocalAuth:AdminUsername"] ?? "mulse-admin";
    var databaseVolume = builder.Configuration["LocalAuth:DatabaseVolume"] ?? "mulse-aspire-keycloak-db-data";

    var databaseUsername = builder.AddParameter("keycloak-db-username", "keycloak");
    var keycloakDb = builder.AddPostgres("keycloak-db", userName: databaseUsername, password: databasePassword)
        .WithImageTag("18.3")
        .WithEnvironment("POSTGRES_DB", "keycloak")
        .WithVolume(databaseVolume, "/var/lib/postgresql");

    var keycloak = builder.AddContainer("keycloak", "keycloak/keycloak", "26.6")
        .WithImageRegistry("quay.io")
        .WithArgs("start-dev")
        .WithEnvironment("KC_HOSTNAME", keycloakUrl)
        .WithEnvironment("KC_BOOTSTRAP_ADMIN_USERNAME", adminUsername)
        .WithEnvironment("KC_BOOTSTRAP_ADMIN_PASSWORD", adminPassword)
        .WithEnvironment("KC_DB", "postgres")
        .WithEnvironment("KC_DB_URL", "jdbc:postgresql://keycloak-db:5432/keycloak")
        .WithEnvironment("KC_DB_USERNAME", databaseUsername)
        .WithEnvironment("KC_DB_PASSWORD", databasePassword)
        .WithHttpEndpoint(port: keycloakPort, targetPort: linuxService ? keycloakPort : 8080, name: "http")
        .WithHttpHealthCheck("/realms/master/.well-known/openid-configuration")
        .WaitFor(keycloakDb);
    if (linuxService)
        keycloak.WithEnvironment("KC_HTTP_PORT", keycloakPort.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .WithContainerNetworkAlias(keycloakHost);
    authentication = keycloak;
}

IResourceBuilder<IResource> service;
EndpointReference serviceEndpoint;
if (linuxService)
{
    var container = builder.AddDockerfile("service", "..", "Service/Dockerfile")
        .WithBuildArg("BUILD_CONFIGURATION", "Debug")
        .WithHttpEndpoint(port: 5210, targetPort: 8080, name: "http")
        .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
        .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
        .WithEnvironment("Authentication__Authority", authority)
        .WithVolume(builder.Configuration["LocalDevelopment:ServiceDataVolume"] ?? "mulse-aspire-linux-service-data", "/app/Data")
        .WithHttpHealthCheck("/health")
        .WaitFor(authentication);
    service = container;
    serviceEndpoint = container.GetEndpoint("http");
}
else
{
    var project = builder.AddDotnetProject("service", "../Service/Service.csproj", options => options.LaunchProfileName = "Service")
        .WithEnvironment("Authentication__Authority", authority)
        .WaitFor(authentication);
    service = project;
    serviceEndpoint = project.GetEndpoint("http");
}

builder.AddDotnetProject("ui", "../Mulse.Ui/Mulse.Ui.csproj", options => options.LaunchProfileName = "https")
    .WithReference(serviceEndpoint)
    .WithEnvironment("Authentication__Authority", authority)
    .WithEnvironment("MulseApi__BaseUrl", serviceEndpoint)
    .WaitFor(service);

builder.Build().Run();
