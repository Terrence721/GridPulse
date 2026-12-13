using Duende.IdentityServer;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The cookie SameSite override in HostingExtensions.cs, read off the named cookie option the host
/// actually binds. Duende's default auth cookie is SameSite=None, which only works over HTTPS: on this
/// deployment's plain-HTTP login the browser would drop the cookie, so login "succeeds" server-side and
/// then looks unauthenticated on the very next request. Lax is the correct value for this slice's
/// top-level redirect login - which is the only reason None exists in the default template.
/// </summary>
public sealed class CookieOptionsTests
{
    [Fact]
    public void TheDuendeAuthCookie_IsConfiguredSameSiteLax()
    {
        using var factory = new IdentityWebApplicationFactory();
        var monitor = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        var cookie = monitor.Get(IdentityServerConstants.DefaultCookieAuthenticationScheme).Cookie;

        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.Lax, cookie.SameSite);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest, cookie.SecurePolicy);
    }

    /// <summary>
    /// The same posture check on a host whose environment is Production: the HTTPS posture the
    /// deployment actually runs under. The cookie must flip to SameSite=None so cross-site
    /// checksession/front-channel logout keep working, and Secure so the browser refuses to
    /// carry it over plain HTTP at all.
    /// </summary>
    [Fact]
    public void TheDuendeAuthCookie_InProduction_IsSecureSameSiteNone()
    {
        // UseEnvironment sets the "environment" config key, which wins over the factory's process-level
        // ASPNETCORE_ENVIRONMENT=Development. The factory's smoke secret is its own value, not the
        // committed placeholder, so Program.cs's production gate still passes.
        using var factory = new IdentityWebApplicationFactory()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Production"));
        var monitor = factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>();
        var cookie = monitor.Get(IdentityServerConstants.DefaultCookieAuthenticationScheme).Cookie;

        Assert.Equal(Microsoft.AspNetCore.Http.SameSiteMode.None, cookie.SameSite);
        Assert.Equal(Microsoft.AspNetCore.Http.CookieSecurePolicy.Always, cookie.SecurePolicy);
    }
}
