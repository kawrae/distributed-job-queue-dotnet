using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

public static class AdminAuthentication
{
    public const string AdminPolicy = "Admin";

    public static void AddAdminAuthentication(this WebApplicationBuilder builder)
    {
        builder.Services.AddDbContext<AdminDbContext>(options => options.UseNpgsql(
            builder.Configuration.GetConnectionString("Postgres"),
            postgres => postgres.MigrationsHistoryTable("__AdminMigrationsHistory")));
        builder.Services.AddIdentity<IdentityUser, IdentityRole>(options =>
        {
            options.Password.RequiredLength = 14;
            options.Password.RequireDigit = false;
            options.Password.RequireLowercase = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireNonAlphanumeric = false;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        }).AddEntityFrameworkStores<AdminDbContext>().AddDefaultTokenProviders();
        builder.Services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.Name = builder.Environment.IsDevelopment() ? "Dispatch.Admin" : "__Host-Dispatch.Admin";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.SlidingExpiration = false;
            options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        });
        builder.Services.Configure<SecurityStampValidatorOptions>(options => options.ValidationInterval = TimeSpan.Zero);
        builder.Services.AddAuthorization(options => options.AddPolicy(AdminPolicy, policy => policy.RequireRole("Admin")));
        builder.Services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-Token";
            options.Cookie.Name = builder.Environment.IsDevelopment() ? "Dispatch.Csrf" : "__Host-Dispatch.Csrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        });
        var protection = builder.Services.AddDataProtection().SetApplicationName("Dispatch.JobQueue");
        if (builder.Configuration["Security:KeyPath"] is { Length: > 0 } keyPath)
            protection.PersistKeysToFileSystem(new DirectoryInfo(keyPath));
        builder.Services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedProto;
            options.KnownProxies.Clear();
            options.KnownIPNetworks.Clear();
            foreach (var proxy in builder.Configuration.GetSection("Security:TrustedProxies").Get<string[]>() ?? [])
                options.KnownProxies.Add(IPAddress.Parse(proxy));
            // An empty allowlist trusts all proxies; this sentinel trusts none.
            if (options.KnownProxies.Count == 0) options.KnownProxies.Add(IPAddress.None);
        });
        builder.Services.AddRateLimiter(options => options.AddPolicy("admin-login", _ =>
            RateLimitPartition.GetFixedWindowLimiter("admin-login", _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
            })));
    }

    public static async Task InitializeAdminAsync(this WebApplication app, bool createAdmin, bool resetPassword = false)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        await database.Database.MigrateAsync();
        if (!createAdmin && !resetPassword) return;
        var username = app.Configuration["Admin:Username"];
        var password = app.Configuration["Admin:Password"];
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password) || password.Length is < 14 or > 128)
            throw new InvalidOperationException("Supply Admin__Username and Admin__Password (14–128 characters) to the admin provisioning command.");
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        await using var transaction = await database.Database.BeginTransactionAsync();
        await database.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(742918632)");
        static void Check(IdentityResult result)
        {
            if (!result.Succeeded) throw new InvalidOperationException(string.Join("; ", result.Errors.Select(error => error.Description)));
        }
        var existing = await users.FindByNameAsync(username);
        if (resetPassword)
        {
            if (existing is null || !await users.IsInRoleAsync(existing, "Admin"))
                throw new InvalidOperationException("The admin account does not exist.");
            var token = await users.GeneratePasswordResetTokenAsync(existing);
            Check(await users.ResetPasswordAsync(existing, token, password));
            Check(await users.SetLockoutEndDateAsync(existing, null));
            Check(await users.ResetAccessFailedCountAsync(existing));
            await transaction.CommitAsync();
            app.Logger.LogInformation("Admin password reset; existing sessions revoked.");
            return;
        }
        if (existing is not null)
            throw new InvalidOperationException("This account already exists. Provisioning never overwrites an existing password.");
        if (!await roles.RoleExistsAsync("Admin")) Check(await roles.CreateAsync(new IdentityRole("Admin")));
        var user = new IdentityUser(username) { LockoutEnabled = true };
        Check(await users.CreateAsync(user, password));
        Check(await users.AddToRoleAsync(user, "Admin"));
        await transaction.CommitAsync();
        app.Logger.LogInformation("Admin account provisioned. Remove the provisioning password from the environment.");
    }

    public static void MapAdminEndpoints(this WebApplication app)
    {
        app.MapGet("/auth/session", (HttpContext context, IAntiforgery antiforgery) => Results.Ok(new
        {
            isAdmin = context.User.IsInRole("Admin"),
            username = context.User.IsInRole("Admin") ? context.User.Identity!.Name : null,
            csrfToken = antiforgery.GetAndStoreTokens(context).RequestToken
        })).AllowAnonymous();

        app.MapPost("/auth/login", async Task<IResult> (LoginRequest request, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users) =>
        {
            if (string.IsNullOrWhiteSpace(request.Username) || request.Username.Length > 256 ||
                string.IsNullOrEmpty(request.Password) || request.Password.Length > 128)
                return Results.Unauthorized();
            var user = await users.FindByNameAsync(request.Username);
            if (user is null || !await users.IsInRoleAsync(user, "Admin")) return Results.Unauthorized();
            var result = await signIn.PasswordSignInAsync(user, request.Password, isPersistent: false, lockoutOnFailure: true);
            return result.Succeeded ? Results.NoContent() : Results.Unauthorized();
        }).RequireRateLimiting("admin-login").AllowAnonymous();

        app.MapPost("/auth/logout", async Task<IResult> (HttpContext context, SignInManager<IdentityUser> signIn, UserManager<IdentityUser> users) =>
        {
            var user = await users.GetUserAsync(context.User);
            if (user is not null && !(await users.UpdateSecurityStampAsync(user)).Succeeded)
                return Results.Problem("Could not revoke the session. Try again.");
            await signIn.SignOutAsync();
            return Results.NoContent();
        }).RequireAuthorization(AdminPolicy);

        app.MapPost("/auth/password", async Task<IResult> (PasswordChangeRequest request, HttpContext context, UserManager<IdentityUser> users, SignInManager<IdentityUser> signIn) =>
        {
            if (string.IsNullOrEmpty(request.CurrentPassword) || request.CurrentPassword.Length > 128 ||
                string.IsNullOrEmpty(request.NewPassword) || request.NewPassword.Length is < 14 or > 128)
                return Results.BadRequest("Use a new passphrase of 14–128 characters.");
            var user = await users.GetUserAsync(context.User);
            if (user is null) return Results.Unauthorized();
            var result = await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword);
            if (!result.Succeeded) return Results.BadRequest("Password change failed. Check the current password and use a new passphrase of 14–128 characters.");
            await signIn.SignOutAsync();
            return Results.NoContent();
        }).RequireAuthorization(AdminPolicy).RequireRateLimiting("admin-login");
    }

    public sealed record LoginRequest(string Username, string Password);
    public sealed record PasswordChangeRequest(string CurrentPassword, string NewPassword);
}
