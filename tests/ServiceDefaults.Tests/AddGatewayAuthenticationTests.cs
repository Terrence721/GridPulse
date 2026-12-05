using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// AddGatewayAuthentication resolves the two Identity endpoints from configuration, and a missing
/// one is a startup error rather than a service that accepts unauthenticated traffic - both
/// endpoints are required, so the "not configured" messages are the contract. With both present,
/// the readback covers the authority, audience and the http+https issuer pair (see #31: the auth
/// cookie is Secure, so browser-issued tokens carry the https issuer).
/// </summary>
public sealed class AddGatewayAuthenticationTests
{
    private const string HttpAuthority = "http://127.0.0.1:5010";
    private const string HttpsAuthority = "https://127.0.0.1:5011";

    [Fact]
    public void AddGatewayAuthentication_WithoutHttpEndpoint_Throws()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["services:identity:https:0"] = HttpsAuthority;

        var exception = Assert.Throws<InvalidOperationException>(() => builder.AddGatewayAuthentication("gridpulse"));
        Assert.Equal("Identity endpoint not configured.", exception.Message);
    }

    [Fact]
    public void AddGatewayAuthentication_WithoutHttpsEndpoint_Throws()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["services:identity:http:0"] = HttpAuthority;

        var exception = Assert.Throws<InvalidOperationException>(() => builder.AddGatewayAuthentication("gridpulse"));
        Assert.Equal("Identity HTTPS endpoint not configured.", exception.Message);
    }

    [Fact]
    public void AddGatewayAuthentication_ConfiguresJwtBearerWithBothIssuers()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["services:identity:http:0"] = HttpAuthority;
        builder.Configuration["services:identity:https:0"] = HttpsAuthority;
        builder.AddGatewayAuthentication("gridpulse");
        using var host = builder.Build();

        var jwt = host.Services
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.Equal(HttpAuthority, jwt.Authority);
        Assert.Equal("gridpulse", jwt.Audience);
        // Dev-only container network; revisit before any real deployment.
        Assert.False(jwt.RequireHttpsMetadata);
        Assert.Equal([HttpAuthority, HttpsAuthority], jwt.TokenValidationParameters.ValidIssuers);
    }

    [Fact]
    public void AddGatewayAuthentication_MakesBearerTheDefaultScheme()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["services:identity:http:0"] = HttpAuthority;
        builder.Configuration["services:identity:https:0"] = HttpsAuthority;
        builder.AddGatewayAuthentication("gridpulse");
        using var host = builder.Build();

        var authentication = host.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.Equal(JwtBearerDefaults.AuthenticationScheme, authentication.DefaultScheme);
    }

    [Fact]
    public void AddGatewayAuthentication_DefaultsToDenyAnonymous()
    {
        var builder = TestBuilders.NewApplicationBuilder();
        builder.Configuration["services:identity:http:0"] = HttpAuthority;
        builder.Configuration["services:identity:https:0"] = HttpsAuthority;
        builder.AddGatewayAuthentication("gridpulse");
        using var host = builder.Build();

        var authorization = host.Services.GetRequiredService<IOptions<AuthorizationOptions>>().Value;

        // No fallback policy is set: unauthenticated requests reach anonymous endpoints, and
        // [Authorize] endpoints reject them. A fallback here would deny everything by default.
        Assert.Null(authorization.FallbackPolicy);
        var defaultPolicy = authorization.DefaultPolicy;
        Assert.NotNull(defaultPolicy);
        Assert.Contains(defaultPolicy.Requirements, requirement => requirement is DenyAnonymousAuthorizationRequirement);
    }
}