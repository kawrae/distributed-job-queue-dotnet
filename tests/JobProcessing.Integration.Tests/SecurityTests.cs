using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class SecurityTests
{
    [Fact]
    public async Task ProductionCookiesAreSecureHttpOnlyAndTimeLimited()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.AddAdminAuthentication();
        await using var app = builder.Build();
        var cookies = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
            .Get(Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme);
        Assert.True(cookies.Cookie.HttpOnly);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, cookies.Cookie.SecurePolicy);
        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.Strict, cookies.Cookie.SameSite);
        Assert.StartsWith("__Host-", cookies.Cookie.Name);
        Assert.Equal(TimeSpan.FromMinutes(30), cookies.ExpireTimeSpan);
        Assert.False(cookies.SlidingExpiration);
    }

    [Fact]
    public async Task PrivateModeRedirectsDashboardAndSetsHeaders()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Demo:Enabled"] = "false";
        await using var app = builder.Build();
        app.UseApiSecurity();
        app.MapGet("/", () => "private data");
        await app.StartAsync();
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/login.html", response.Headers.Location!.OriginalString);
        Assert.Contains("frame-ancestors 'none'", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task ProductionRejectsPlainHttpAuthentication()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddAdminAuthentication();
        await using var app = builder.Build();
        app.UseForwardedHeaders();
        app.UseApiSecurity();
        app.MapGet("/auth/session", () => "should not be served");
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/auth/session")).StatusCode);
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/auth/session")).StatusCode);
    }
}
