using System.Threading.RateLimiting;
using Homepage.Web.Endpoints;
using Homepage.Web.Rendering;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Hosting;

namespace Homepage.Web;

public static class WebExtensions
{
    public static IServiceCollection AddHomepageWeb(this IServiceCollection services)
    {
        services.AddRazorComponents();
        services.AddHttpContextAccessor();
        services.AddSingleton<Homepage.Common.IAuditRequestInfo, AuditRequestInfo>();
        services.AddScoped<RenderContextFactory>();
        services.AddSingleton<PublicContent>();
        services.AddScoped<AdminFilter>();
        services.AddSingleton<SignInLimiter>();
        services.AddSingleton<FormGuard>();
        services.AddSingleton<SignInAudit>();
        services.AddSingleton<Turnstile>();
        services.AddSingleton<SubmitLimiter>();
        services.AddHttpClient(Turnstile.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddOutputCache(SiteEndpoints.AddPublicCachePolicy);
        services.AddAntiforgery(o =>
        {
            o.Cookie.Name = "hp_af";
            o.Cookie.Path = "/admin";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.HeaderName = "RequestVerificationToken";
        });
        // The admin cookie is scoped to /admin: public pages never see it, so they stay cacheable for everyone.
        services.AddAuthentication(AdminAuth.Scheme)
            .AddCookie(AdminAuth.Scheme, o =>
            {
                o.Cookie.Name = "hp_admin";
                o.Cookie.Path = "/admin";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.LoginPath = "/admin/login";
                o.AccessDeniedPath = "/admin/login";
                o.ExpireTimeSpan = TimeSpan.FromHours(8); // sliding; AdminFilter also ends sessions 12 h after sign-in
                o.SlidingExpiration = true;
            });
        services.AddAuthorization();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy("signin", ctx => RateLimitPartition.GetFixedWindowLimiter(
                SignInLimiter.Network(ctx.Connection.RemoteIpAddress), // IPv6 per /64
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("forms", ctx => RateLimitPartition.GetFixedWindowLimiter(
                SignInLimiter.Network(ctx.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("analytics", ctx => RateLimitPartition.GetFixedWindowLimiter(
                SignInLimiter.Network(ctx.Connection.RemoteIpAddress),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });
        return services;
    }

    public const string PublicCsp =
        "default-src 'self'; img-src 'self' data: https:; style-src 'self' 'unsafe-inline'; script-src 'self'; " +
        "frame-src https://www.youtube-nocookie.com https://player.vimeo.com; frame-ancestors 'none'; form-action 'self'; base-uri 'self'; object-src 'none'";

    // Alpine.js evaluates its expressions with Function(), hence 'unsafe-eval' in the admin only. No inline scripts or handlers.
    public const string AdminCsp =
        "default-src 'self'; script-src 'self' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
        "frame-ancestors 'self'; form-action 'self'; base-uri 'self'; object-src 'none'";

    /// <summary>With Turnstile on, its script and its frame come from Cloudflare.</summary>
    public static string WithTurnstile(string csp, bool on)
    {
        if (!on) return csp;
        csp = csp.Replace("script-src 'self'", "script-src 'self' " + Turnstile.Origin, StringComparison.Ordinal);
        return csp.Contains("frame-src ", StringComparison.Ordinal)
            ? csp.Replace("frame-src ", "frame-src " + Turnstile.Origin + " ", StringComparison.Ordinal)
            : csp.Replace("frame-ancestors", "frame-src " + Turnstile.Origin + "; frame-ancestors", StringComparison.Ordinal);
    }

    /// <summary>Security headers, output cache, auth and all endpoints. Call after UseForwardedHeaders.</summary>
    public static void UseHomepageWeb(this WebApplication app)
    {
        app.Use(async (ctx, next) =>
        {
            var h = ctx.Response.Headers;
            var isAdmin = ctx.Request.Path.StartsWithSegments("/admin");
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "strict-origin-when-cross-origin";
            h["X-Frame-Options"] = isAdmin ? "SAMEORIGIN" : "DENY";
            if (!h.ContainsKey("Content-Security-Policy"))
                h["Content-Security-Policy"] = WithTurnstile(isAdmin ? AdminCsp : PublicCsp, ctx.RequestServices.GetRequiredService<Turnstile>().Configured);
            // no-transform: proxies such as Cloudflare must not rewrite these. Cloudflare's email protection replaces
            // addresses with "[email protected]" links and decodes them with a script that runs once per page load,
            // so in the admin and in htmx fragments (swapped in later) the addresses would stay broken.
            // Added when the response starts: antiforgery replaces Cache-Control on pages with a form.
            if (isAdmin) h.CacheControl = "no-store";
            if (isAdmin || ctx.Request.Headers.ContainsKey("HX-Request"))
                ctx.Response.OnStarting(() =>
                {
                    var cc = ctx.Response.Headers.CacheControl.ToString();
                    if (!cc.Contains("no-transform", StringComparison.OrdinalIgnoreCase))
                        ctx.Response.Headers.CacheControl = cc.Length > 0 ? cc + ", no-transform" : "no-transform";
                    return Task.CompletedTask;
                });
            await next();
        });
        app.UseStaticFiles();
        // Routing after static files: the public catch-all route (/{**path}) must not claim files such as /_content/….
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();
        app.UseOutputCache();
        app.MapAdmin();
        app.MapAnalyticsCollection();
        app.MapForms();
        app.MapSite();
    }
}
