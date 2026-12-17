using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.Extensions.Hosting;

// Opt-in gateway concerns (CORS, JWT-bearer auth), kept separate from
// AddServiceDefaults() - that one is called unconditionally by all 7
// backend services today, including ones that must never grow CORS/auth
// surface. A separate, explicitly-called extension gets real reuse for a
// future customer-dashboard BFF too, without touching the shared default
// path every other service depends on.
public static class GatewayExtensions
{
    public static TBuilder AddGatewayCors<TBuilder>(this TBuilder builder, string policyName, string[] allowedOrigins)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddCors(o => o.AddPolicy(policyName, p =>
            p.WithOrigins(allowedOrigins).AllowAnyHeader().AllowAnyMethod().AllowCredentials()));

        return builder;
    }

    public static TBuilder AddGatewayAuthentication<TBuilder>(this TBuilder builder, string audience)
        where TBuilder : IHostApplicationBuilder
    {
        var httpAuthority = builder.Configuration["services:identity:http:0"]
            ?? throw new InvalidOperationException("Identity endpoint not configured.");
        var httpsAuthority = builder.Configuration["services:identity:https:0"]
            ?? throw new InvalidOperationException("Identity HTTPS endpoint not configured.");

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Authority = httpAuthority;
                options.Audience = audience;
                options.RequireHttpsMetadata = false; // dev-only container network; revisit before any real deployment
                // A real browser login has to go through Identity's HTTPS
                // endpoint (the auth cookie needs Secure, per #31), so its
                // tokens carry `iss: https://...`, not the http:// authority
                // above - both identify the same Identity server, just
                // reached differently, so both are accepted here rather than
                // picking one and breaking whichever caller uses the other.
                options.TokenValidationParameters.ValidIssuers = [httpAuthority, httpsAuthority];
                options.Events = new JwtBearerEvents
                {
                    // SignalR's WebSocket/SSE transports can't set an
                    // Authorization header on the handshake - the JS client
                    // instead appends the token as ?access_token=..., which
                    // JwtBearer ignores by default. We explicitly accept it
                    // only for /hubs-scoped requests so the token does not
                    // leak into general-purpose access logs or Referer headers
                    // for non-SignalR paths.
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(accessToken) &&
                            context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                        {
                            context.Token = accessToken;
                        }
                        return Task.CompletedTask;
                    }
                };
            });

        builder.Services.AddAuthorization();

        return builder;
    }

    // The tolerant sibling of AddGatewayAuthentication for services that front their own
    // data endpoints (AccountCustomer, UsageAggregation) rather than proxy a browser:
    // when no Identity endpoint was injected - a standalone launch, a test host, or an
    // Aspire project wired without WithReference(identity) - it registers authentication
    // with no schemes instead of throwing. UseAuthentication() still builds (a zero-scheme
    // host authenticates to an empty principal), and RequireAuthorization() endpoints fail
    // closed with 401 instead of the host crashing at Build.
    public static TBuilder AddApiAuthentication<TBuilder>(this TBuilder builder, string audience)
        where TBuilder : IHostApplicationBuilder
    {
        var httpAuthority = builder.Configuration["services:identity:http:0"];
        var httpsAuthority = builder.Configuration["services:identity:https:0"];

        if (!string.IsNullOrEmpty(httpAuthority) || !string.IsNullOrEmpty(httpsAuthority))
        {
            // As with AddGatewayAuthentication, accept either identity endpoint as an issuer:
            // a token minted over the HTTPS endpoint carries the https:// issuer, so both
            // authorities are accepted rather than picking one and rejecting the other's.
            var authority = httpAuthority is not null ? httpAuthority : httpsAuthority;
            string[] issuers = [.. new[] { httpAuthority, httpsAuthority }.OfType<string>()];

            builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                .AddJwtBearer(options =>
                {
                    options.Authority = authority;
                    options.Audience = audience;
                    options.RequireHttpsMetadata = false; // dev-only container network; revisit before any real deployment
                    options.TokenValidationParameters.ValidIssuers = issuers;

                    // SignalR/WebSocket transports can't set an Authorization header on the handshake -
                    // the JS client instead appends the token as ?access_token=..., which JwtBearer ignores
                    // by default. We explicitly accept it only for /hubs-scoped requests so the token does
                    // not leak into general-purpose access logs or Referer headers for non-SignalR paths.
                    options.Events = new JwtBearerEvents
                    {
                        OnMessageReceived = context =>
                        {
                            var accessToken = context.Request.Query["access_token"];
                            if (!string.IsNullOrEmpty(accessToken) &&
                                context.HttpContext.Request.Path.StartsWithSegments("/hubs"))
                            {
                                context.Token = accessToken;
                            }
                            return Task.CompletedTask;
                        }
                    };
                });
        }
        else
        {
            builder.Services.AddAuthentication();
        }

        // Always add authorization so RequireAuthorization() endpoints work (get 401, not host crash)
        builder.Services.AddAuthorization();

        return builder;
    }
}
