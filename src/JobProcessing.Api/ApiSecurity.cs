using Microsoft.AspNetCore.Antiforgery;

public static class ApiSecurity
{
    public static void UseApiSecurity(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'self'; style-src 'self'; font-src 'self'; img-src 'self' data:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            context.Response.Headers.XFrameOptions = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
            context.Response.Headers.CacheControl = "no-store";
            if (!app.Environment.IsDevelopment() && context.Request.IsHttps)
                context.Response.Headers.StrictTransportSecurity = "max-age=31536000";
            if (!app.Environment.IsDevelopment() && context.Request.Path.StartsWithSegments("/auth") && !context.Request.IsHttps)
            {
                context.Response.StatusCode = 400;
                await context.Response.WriteAsync("Admin authentication requires HTTPS.");
                return;
            }
            if (!DemoProtection.Enabled(app.Configuration) && context.User.Identity?.IsAuthenticated != true &&
                context.Request.Path.Value is "/" or "/index.html" or "/tasks.html")
            {
                context.Response.Redirect("/login.html");
                return;
            }
            // Validate login/logout and every mutation carrying a browser session.
            var unsafeMethod = !HttpMethods.IsGet(context.Request.Method) &&
                !HttpMethods.IsHead(context.Request.Method) && !HttpMethods.IsOptions(context.Request.Method);
            if (unsafeMethod && (context.Request.Path.StartsWithSegments("/auth") || context.User.Identity?.IsAuthenticated == true))
            {
                try { await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context); }
                catch (AntiforgeryValidationException)
                {
                    context.Response.StatusCode = 400;
                    await context.Response.WriteAsync("The security token expired or is missing. Refresh and try again.");
                    return;
                }
            }
            await next(context);
        });
    }
}
