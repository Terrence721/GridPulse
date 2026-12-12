using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace GridPulse.UsageAggregation.Tests;

/// <summary>
/// Stands in for the JwtBearer handler so the endpoint authorization policies
/// can be exercised without a real Identity server issuing tokens.
///
/// Test-only convention: the bearer value names the role the request carries
/// ("Bearer dispatcher" -> dispatcher). A request with no bearer value fails
/// authentication, so the anonymous case still reaches 401 rather than silently
/// getting an identity.
///
/// Registered under its own scheme name - AddApiAuthentication() already
/// registered a handler named "Bearer", and duplicate scheme names throw.
/// </summary>
internal sealed class TestAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(AuthenticateResult.Fail("No bearer token supplied."));
        }

        var role = header["Bearer ".Length..].Trim();
        if (role.Length == 0)
        {
            return Task.FromResult(AuthenticateResult.Fail("Bearer token carried no role."));
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, $"Test {role}"),
            new(ClaimTypes.Role, role)
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}
