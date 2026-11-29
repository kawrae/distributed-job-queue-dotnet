using System.Threading.RateLimiting;
using JobProcessing.Core;
using Microsoft.AspNetCore.RateLimiting;

public static class DemoProtection
{
    public static bool Enabled(IConfiguration configuration) => configuration.GetValue("Demo:Enabled", true);
    public static bool AllowedType(string type) =>
        type.Equals("echo", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("csv-export", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("demo-failure", StringComparison.OrdinalIgnoreCase);

    public static void AddDemoProtection(this WebApplicationBuilder builder)
    {
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = JobLimits.RequestBytes);
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, token) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsync("Demo request limit reached. Try again in one minute.", token);
            };
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!Enabled(builder.Configuration) ||
                    !(context.Request.Path.StartsWithSegments("/jobs") || context.Request.Path.StartsWithSegments("/workers")))
                    return RateLimitPartition.GetNoLimiter("unlimited");
                var write = !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method);
                // Shared per API process, so spoofed IP headers cannot bypass the budget.
                return RateLimitPartition.GetFixedWindowLimiter(write ? "writes" : "reads", _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = write ? 30 : 300,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
        });
    }
}
