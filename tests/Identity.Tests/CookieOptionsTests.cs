using Duende.IdentityServer;
using Microsoft.AspNetCore.Authentication.Cookies;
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
    }
}
