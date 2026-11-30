using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobProcessing.Core;
using JobProcessing.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

public sealed class AdminAuthenticationTests : IAsyncLifetime
{
    private readonly string schema = "auth_test_" + Guid.NewGuid().ToString("N");
    private const string Password = "test-only long passphrase 918!";
    private NpgsqlDataSource database = null!;
    private WebApplication app = null!;
    private HttpClient client = null!;
    private HttpClientHandler handler = null!;
    private string csrf = "";

    public async Task InitializeAsync()
    {
        var settings = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("QUEUE_TEST_POSTGRES")) { SearchPath = schema };
        database = NpgsqlDataSource.Create(settings.ConnectionString);
        await using (var command = database.CreateCommand($"CREATE SCHEMA {schema}")) await command.ExecuteNonQueryAsync();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["ConnectionStrings:Postgres"] = settings.ConnectionString;
        builder.Configuration["Admin:Username"] = "operator";
        builder.Configuration["Admin:Password"] = Password;
        builder.AddDemoProtection();
        builder.AddAdminAuthentication();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var store = new PostgresJobStore(database);
        await store.InitializeAsync(CancellationToken.None);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IJobStore>(store);
        app = builder.Build();
        await app.InitializeAdminAsync(true);
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.UseApiSecurity();
        app.MapAdminEndpoints();
        app.MapJobEndpoints();
        await app.StartAsync();
        handler = new HttpClientHandler { AllowAutoRedirect = false };
        client = new HttpClient(handler) { BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        await RefreshToken();
    }

    private async Task RefreshToken()
    {
        var session = await client.GetFromJsonAsync<JsonElement>("/auth/session");
        csrf = session.GetProperty("csrfToken").GetString()!;
    }

    private async Task<HttpResponseMessage> Post(string path, object body, bool token = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
        if (token) request.Headers.Add("X-CSRF-Token", csrf);
        return await client.SendAsync(request);
    }

    private async Task Login()
    {
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/auth/login", new { username = "operator", password = Password })).StatusCode);
        await RefreshToken();
    }

    public async Task DisposeAsync()
    {
        client?.Dispose();
        if (app is not null) await app.DisposeAsync();
        await using var drop = database.CreateCommand($"DROP SCHEMA {schema} CASCADE");
        await drop.ExecuteNonQueryAsync();
        await database.DisposeAsync();
    }

    [PostgresFact]
    public async Task AnonymousCannotManageJobsInSharedDemo()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.DeleteAsync("/jobs/finished")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post($"/jobs/{Guid.NewGuid()}/retry", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/password", new { })).StatusCode);
    }

    [PostgresFact]
    public async Task PrivateModeRequiresAdminForEveryQueueRoute()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Demo:Enabled"] = "false";
        builder.Configuration["ConnectionStrings:Postgres"] = app.Configuration["ConnectionStrings:Postgres"];
        builder.AddDemoProtection();
        builder.AddAdminAuthentication();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        var store = new PostgresJobStore(database);
        builder.Services.AddSingleton(store);
        builder.Services.AddSingleton<IJobStore>(store);
        await using var host = builder.Build();
        host.UseRouting();
        host.UseAuthentication();
        host.UseAuthorization();
        host.UseRateLimiter();
        host.UseApiSecurity();
        host.MapAdminEndpoints();
        host.MapJobEndpoints();
        await host.StartAsync();
        using var browser = new HttpClient { BaseAddress = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
        foreach (var path in new[] { "/jobs", "/workers", $"/jobs/{Guid.NewGuid()}", $"/jobs/{Guid.NewGuid()}/result" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.PostAsJsonAsync("/jobs", new { type = "echo", payload = new { } })).StatusCode);
        var session = await browser.GetFromJsonAsync<JsonElement>("/auth/session");
        browser.DefaultRequestHeaders.Add("X-CSRF-Token", session.GetProperty("csrfToken").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await browser.PostAsJsonAsync("/auth/login", new { username = "operator", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/jobs")).StatusCode);
    }

    [PostgresFact]
    public async Task OperatorRecoveryRevokesSessionsAndChangesPassword()
    {
        await Login();
        app.Configuration["Admin:Password"] = "recovered passphrase 237!";
        await app.InitializeAdminAsync(false, resetPassword: true);
        var session = await client.GetFromJsonAsync<JsonElement>("/auth/session");
        Assert.False(session.GetProperty("isAdmin").GetBoolean());
        await RefreshToken();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/login", new { username = "operator", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/auth/login", new { username = "operator", password = "recovered passphrase 237!" })).StatusCode);
    }

    [PostgresFact]
    public async Task LoginAndAdminMutationsRequireCsrfAndLogoutRevokesCopiedCookie()
    {
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/auth/login", new { username = "operator", password = Password }, false)).StatusCode);
        await Login();
        var cookie = handler.CookieContainer.GetCookieHeader(client.BaseAddress!);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.DeleteAsync("/jobs/finished")).StatusCode);
        using var delete = new HttpRequestMessage(HttpMethod.Delete, "/jobs/finished");
        delete.Headers.Add("X-CSRF-Token", csrf);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(delete)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/auth/logout", new { }, false)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/auth/logout", new { })).StatusCode);
        using var copied = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = client.BaseAddress };
        copied.DefaultRequestHeaders.Add("Cookie", cookie);
        var session = await copied.GetFromJsonAsync<JsonElement>("/auth/session");
        Assert.False(session.GetProperty("isAdmin").GetBoolean());
    }

    [PostgresFact]
    public async Task WrongPasswordsLockAccountAndCredentialsAreHashed()
    {
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/login", new { username = "operator", password = "incorrect" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/login", new { username = "operator", password = Password })).StatusCode);
        await using var scope = app.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var user = (await users.FindByNameAsync("operator"))!;
        Assert.True(await users.IsLockedOutAsync(user));
        Assert.NotEqual(Password, user.PasswordHash);
        Assert.True(await users.CheckPasswordAsync(user, Password));
    }

    [PostgresFact]
    public async Task PasswordChangeRevokesSessionAndOldPassword()
    {
        await Login();
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/auth/password", new { currentPassword = Password, newPassword = "replacement long passphrase 52!" })).StatusCode);
        await RefreshToken();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/login", new { username = "operator", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Post("/auth/login", new { username = "operator", password = "replacement long passphrase 52!" })).StatusCode);
    }

    [PostgresFact]
    public async Task ProvisioningDoesNotOverwriteAccountAndLoginIsRateLimited()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.InitializeAdminAsync(true));
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/auth/login", new { username = "missing", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Post("/auth/login", new { username = "missing", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Post("/register", new { })).StatusCode);
    }
}
