using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Mulse.Ui.Services;

namespace Service.Tests;

public sealed class OidcRejectedSignInTests
{
    [Theory]
    [InlineData("text/html", "text/html")]
    [InlineData("application/json", "application/problem+json")]
    public async Task RejectedPushedAuthorizationReturnsSanitizedFailureAndRecovers(string accept, string contentType)
    {
        var handler = new PushedAuthorizationHandler();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAuthentication(options =>
        {
            options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
        }).AddCookie().AddOpenIdConnect(options =>
        {
            options.ClientId = "mulse-ui";
            options.ClientSecret = "test-secret";
            options.ResponseType = "code";
            options.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = "https://identity.example.test",
                AuthorizationEndpoint = "https://identity.example.test/auth",
                TokenEndpoint = "https://identity.example.test/token",
                PushedAuthorizationRequestEndpoint = "https://identity.example.test/par"
            };
            options.Backchannel = new HttpClient(handler);
            OidcSession.Configure(options);
        });
        builder.Services.AddAuthorization();
        await using var app = builder.Build();
        app.UseIdentityProviderUnavailablePage();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/", () => "Protected workspace").RequireAuthorization();
        await app.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address) };
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Accept.ParseAdd(accept);
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
            Assert.Equal(contentType, response.Content.Headers.ContentType!.MediaType);
            Assert.Contains("Sign-in", body);
            Assert.Contains("rejected an authentication request", body);
            Assert.DoesNotContain("test-secret", body);
            Assert.DoesNotContain("provider-sensitive-detail", body);
            Assert.False(response.Headers.Contains("Retry-After"));
            handler.Reject = false;
            using var retry = await client.GetAsync("/", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, retry.StatusCode);
            Assert.Equal("identity.example.test", retry.Headers.Location!.Host);
            Assert.Equal(2, handler.Calls);
        }
        finally { await app.StopAsync(TestContext.Current.CancellationToken); }
    }

    private sealed class PushedAuthorizationHandler : HttpMessageHandler
    {
        public bool Reject { get; set; } = true;
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Reject
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = "invalid_request", error_description = "provider-sensitive-detail" }) }
                : new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(new { request_uri = "urn:ietf:params:oauth:request_uri:example", expires_in = 60 }) });
        }
    }
}
