using GridPulse.Identity;
using Duende.IdentityServer;
using Duende.IdentityServer.EntityFramework.Stores;
using Duende.IdentityServer.EntityFramework.DbContexts;
using Duende.IdentityServer.EntityFramework.Storage;
using Duende.IdentityServer.Stores;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Threading.RateLimiting;
using IdentityModel;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace GridPulse.Identity;

internal static class HostingExtensions
{
    public static WebApplication ConfigureServices(this WebApplicationBuilder builder)
    {
        builder.Services.AddRazorPages();
        builder.AddValidatedOptions<IdentityRateLimitOptions>(IdentityRateLimitOptions.SectionName);

        var isBuilder = builder.Services.AddIdentityServer(options =>
            {
                options.Events.RaiseErrorEvents = true;
                options.Events.RaiseInformationEvents = true;
                options.Events.RaiseFailureEvents = true;
                options.Events.RaiseSuccessEvents = true;

                // see https://docs.duendesoftware.com/identityserver/v6/fundamentals/resources/
                options.EmitStaticAudienceClaim = true;
            });

        // The demo user store — and its committed passwords (DispatcherDemo!1,
        // IdentityAdmin!1, ConsoleAdminDemo!1, ...) — is a development
        // convenience, not a production identity source. Gate it on the same
        // IsDevelopment() check the self-registration page already uses, so a
        // non-development Identity never seeds demo credentials and must instead
        // be configured with a real user store.
        if (builder.Environment.IsDevelopment())
        {
            isBuilder.AddTestUsers(TestUsers.Users);
        }

        // in-memory, code config
        isBuilder.AddInMemoryIdentityResources(Config.IdentityResources);
        isBuilder.AddInMemoryApiScopes(Config.ApiScopes);
        isBuilder.AddInMemoryApiResources(Config.ApiResources);
        isBuilder.AddInMemoryClients(Config.Clients(builder.Configuration));

        // Duende's default idsrv cookie is SameSite=None, which requires
        // Secure - but this deployment runs over plain HTTP locally (like
        // every other service here), so browsers silently drop it, making
        // login appear to succeed server-side and then immediately look
        // unauthenticated on the very next request. Lax is correct here
        // since this slice's login is a standard top-level redirect, not a
        // cross-site iframe scenario (checksession/front-channel logout),
        // which is the only reason None exists in the default template.
        //
        // Production flips the posture: the cookie goes back to SameSite=None
        // + Secure so checksession and front-channel logout keep working when
        // the IdP and the SP sit on different registrable domains - and a
        // Secure cookie refuses to be set over plain HTTP at all, which is
        // the behavior you want on an HTTPS deployment.
        if (builder.Environment.IsProduction())
        {
            builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
                IdentityServerConstants.DefaultCookieAuthenticationScheme,
                static options =>
                {
                    options.Cookie.SameSite = SameSiteMode.None;
                    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                });
        }
        else
        {
            builder.Services.PostConfigure<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>(
                IdentityServerConstants.DefaultCookieAuthenticationScheme,
                static options => options.Cookie.SameSite = SameSiteMode.Lax);
        }

        // Server-side session tracking: lists every currently logged-in
        // user (across all connected clients) with the ability to revoke a
        // session. The store is configuration-driven:
        // - IdentitySessions:Store = "InMemory" (default) → Duende's in-memory store, no database needed.
        // - IdentitySessions:Store = "Postgres" → Entity Framework store backed by PostgreSQL.
        //
        // The Postgres branch calls AddOperationalDbContext (which registers
        // PersistedGrantDbContext implementing IPersistedGrantDbContext and
        // sets up DbContextOptions via OperationalStoreOptions.ConfigureDbContext),
        // registers OperationalStoreOptions singleton, and explicitly wires the
        // EF stores (ServerSideSessionStore, PersistedGrantStore, DeviceFlowStore,
        // PushedAuthorizationRequestStore, SigningKeyStore). Optional EnsureCreated
        // is invoked for quick local dev; migrations are expected for production.
        var sessionStore = builder.Configuration["IdentitySessions:Store"] ?? "InMemory";
        if (string.Equals(sessionStore, "Postgres", StringComparison.OrdinalIgnoreCase))
        {
            var connStr = builder.Configuration.GetConnectionString("IdentitySessions")
                ?? throw new InvalidOperationException("ConnectionStrings:IdentitySessions must be set when IdentitySessions:Store=Postgres");

            // AddOperationalDbContext registers PersistedGrantDbContext (implements IPersistedGrantDbContext)
            // and configures DbContextOptions via the ConfigureDbContext callback.
            // It's an extension method on IServiceCollection (not on IIdentityServerBuilder).
            builder.Services.AddOperationalDbContext(options =>
            {
                options.ConfigureDbContext = b => b.UseNpgsql(connStr);
                options.DefaultSchema = "identity";
            });

            // Explicitly wire the EF stores that AddOperationalDbContext does NOT register automatically.
            builder.Services.AddTransient<IServerSideSessionStore, ServerSideSessionStore>();
            builder.Services.AddTransient<IPersistedGrantStore, PersistedGrantStore>();
            builder.Services.AddTransient<IDeviceFlowStore, DeviceFlowStore>();
            builder.Services.AddTransient<IPushedAuthorizationRequestStore, PushedAuthorizationRequestStore>();
            builder.Services.AddTransient<ISigningKeyStore, SigningKeyStore>();

            // Use the EF ServerSideSessionStore (requires IPersistedGrantDbContext).
            isBuilder.AddServerSideSessions<ServerSideSessionStore>();

            // Quick dev-time EnsureCreated so the tables exist without migrations.
            // In production this would be replaced by EF migrations.
            using (var scope = builder.Services.BuildServiceProvider().CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<PersistedGrantDbContext>();
                db.Database.EnsureCreated();
            }
        }
        else
        {
            // Default: in-memory store, keeps Identity's "no database" scope intact.
            isBuilder.AddServerSideSessions();
        }

        builder.Services.AddAuthorization(options =>
            options.AddPolicy("admin", policy => policy.RequireClaim(JwtClaimTypes.Name, "admin")));
        builder.Services.Configure<RazorPagesOptions>(options =>
            options.Conventions.AuthorizeFolder("/ServerSideSessions", "admin"));

        builder.AddIdentityAuthRateLimiting();

        return builder.Build();
    }

    /// <summary>
    /// Path-gated rate limiting for the Identity auth surface. /connect/*, /Account/* and
    /// /ServerSideSessions/* are the paths that actually reach IdentityServer's auth logic,
    /// so the limiter is a GlobalLimiter that maps them onto per-client fixed-window budgets
    /// read from IdentityRateLimitOptions, and leaves every other path unlimited.
    ///
    /// The budget is chained with a per-client concurrency guard (MaxConcurrentPerClient) so a
    /// client that pipelines requests without waiting cannot hold the auth surface hostage.
    /// </summary>
    public static WebApplicationBuilder AddIdentityAuthRateLimiting(this WebApplicationBuilder builder)
    {
        builder.Services.AddRateLimiter();

        // The GlobalLimiter is built from the validated IdentityRateLimitOptions. It is
        // registered as an IConfigureOptions<RateLimiterOptions> that resolves that type
        // through DI, because AddRateLimiter's plain configure callback is not
        // provider-aware. The factory keeps the nested configurator resolvable while
        // injecting the validated options; fail-fast validation still runs at host start.
        builder.Services.AddSingleton<IConfigureOptions<RateLimiterOptions>>(
            sp => new AuthPathRateLimiterConfigurator(sp.GetRequiredService<IOptions<IdentityRateLimitOptions>>().Value));

        return builder;
    }

    /// <summary>
    /// Builds the GlobalLimiter's per-client limiter chain from the validated
    /// IdentityRateLimitOptions, and sets the 429 rejection code.
    /// </summary>
    private sealed class AuthPathRateLimiterConfigurator(IdentityRateLimitOptions rateLimit)
        : IConfigureOptions<RateLimiterOptions>
    {
        public void Configure(RateLimiterOptions limiterOptions)
        {
            limiterOptions.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiterOptions.GlobalLimiter = CreateAuthPathLimiter(
                rateLimit.ConnectPerWindow,
                rateLimit.AuthPagesPerWindow,
                TimeSpan.FromSeconds(rateLimit.WindowSeconds),
                rateLimit.MaxConcurrentPerClient);
        }
    }

    /// <summary>
    /// The per-client limiter the GlobalLimiter resolves to for every request: two
    /// PartitionedRateLimiters over the same request, chained so a request must hold a
    /// permit from both the volume budget and the concurrency guard.
    /// </summary>
    private static PartitionedRateLimiter<HttpContext> CreateAuthPathLimiter(int connectBudget, int authPagesBudget, TimeSpan window, int maxConcurrent)
    {
        var volume = PartitionedRateLimiter.Create<HttpContext, string>(
            context => VolumePartition(context, connectBudget, authPagesBudget, window));

        var concurrency = PartitionedRateLimiter.Create<HttpContext, string>(
            context => ConcurrencyPartition(context, maxConcurrent));

        return PartitionedRateLimiter.CreateChained<HttpContext>(volume, concurrency);
    }

    private static string ClientKey(HttpContext context) =>
        context.Connection.RemoteIpAddress?.ToString() ?? "anonymous";

    /// <summary>
    /// The fixed-window volume budget for the auth surface a request lands on. Each path
    /// surface gets its own per-client limiter (its own partition key), so the /connect
    /// and /Account budgets are independent, and every other path is unlimited.
    /// </summary>
    private static RateLimitPartition<string> VolumePartition(HttpContext context, int connectBudget, int authPagesBudget, TimeSpan window)
    {
        return AuthSurfaceOf(context.Request.Path) switch
        {
            AuthSurface.Connect => RateLimitPartition.GetFixedWindowLimiter(
                "connect/" + ClientKey(context),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = connectBudget, QueueLimit = 0, Window = window }),
            AuthSurface.AuthPages => RateLimitPartition.GetFixedWindowLimiter(
                "auth-pages/" + ClientKey(context),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = authPagesBudget, QueueLimit = 0, Window = window }),
            _ => RateLimitPartition.GetNoLimiter("unlimited"),
        };
    }

    /// <summary>
    /// The per-client in-flight ceiling on the auth surface. QueueLimit 0 means a client
    /// that pipelines past the ceiling is rejected immediately rather than queued.
    /// </summary>
    private static RateLimitPartition<string> ConcurrencyPartition(HttpContext context, int maxConcurrent)
    {
        if (AuthSurfaceOf(context.Request.Path) is AuthSurface.Unlimited)
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        return RateLimitPartition.GetConcurrencyLimiter(
            "concurrency/" + ClientKey(context),
            _ => new ConcurrencyLimiterOptions { PermitLimit = maxConcurrent, QueueLimit = 0 });
    }

    private enum AuthSurface
    {
        Unlimited,
        Connect,
        AuthPages,
    }

    /// <summary>Which rate-limit surface a path lands on.</summary>
    private static AuthSurface AuthSurfaceOf(Microsoft.AspNetCore.Http.PathString path)
    {
        if (path.StartsWithSegments("/connect"))
        {
            return AuthSurface.Connect;
        }

        if (path.StartsWithSegments("/Account") || path.StartsWithSegments("/ServerSideSessions"))
        {
            return AuthSurface.AuthPages;
        }

        return AuthSurface.Unlimited;
    }

    public static WebApplication ConfigurePipeline(this WebApplication app)
    {
        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        app.UseStaticFiles();
        app.UseRouting();
        // Before UseIdentityServer: /connect/* are not routed endpoints, so the limiter must sit
        // ahead of the Identity middleware that handles them.
        app.UseRateLimiter();
        app.UseIdentityServer();

        if (app.Environment.IsProduction())
        {
            app.UseHttpsRedirection();
            app.UseHsts();
        }

        app.UseAuthorization();

        app.MapRazorPages()
            .RequireAuthorization();

        return app;
    }
}