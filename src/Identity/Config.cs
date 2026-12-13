using Duende.IdentityServer.Models;
using Microsoft.Extensions.Configuration;

namespace GridPulse.Identity;

public static class Config
{
    // The console's browser origin, single-valued on purpose: the three URIs the client
    // needs are always the same origin with different paths, so one key can't drift out of
    // sync with another. Trimming a trailing slash keeps "https://console.example.com/" from
    // producing "https://console.example.com//callback".
    private static string ConsoleOrigin(IConfiguration configuration) =>
        (configuration["ConsoleClient:Origin"] ?? "http://localhost:5107").TrimEnd('/');

    public static IEnumerable<IdentityResource> IdentityResources =>
    [
        new IdentityResources.OpenId(),
        new IdentityResources.Profile(),
        new("roles", "Dispatcher/Admin role", ["role"]),
    ];

    public static IEnumerable<ApiScope> ApiScopes =>
        [
            new("grid-ops-api", "Grid Operations Console API")
            {
                // Access-token claims are governed by the ApiScope/ApiResource's own
                // UserClaims, not by IdentityResources - those only flow into the ID
                // token/userinfo response. Without this, the real access token sent
                // to the gateway carried no "role" claim at all despite the "roles"
                // IdentityResource - confirmed live, RequireRole() correctly found
                // nothing to match and rejected every dispatcher request with 403.
                UserClaims = { "role" }
            },
        ];

    // Without an explicit ApiResource, Duende falls back to a single
    // static "{issuer}/resources" audience claim on every token
    // (confirmed live: a real token's aud was "http://localhost:5105/
    // resources", not "grid-ops-api") - the gateway's JWT bearer config
    // expects the audience to literally be "grid-ops-api", so this
    // resource has to exist for that check to ever pass.
    public static IEnumerable<ApiResource> ApiResources =>
        [
            new("grid-ops-api", "Grid Operations Console API")
            {
                Scopes = { "grid-ops-api" }
            }
        ];

    public static IEnumerable<Client> Clients(IConfiguration configuration)
    {
        var clients = new List<Client>
        {
            // The Grid Operations console SPA - Authorization Code + PKCE, no
            // secret since a browser app can't keep one confidential.
            new()
            {
                ClientId = "grid-ops-console",
                ClientName = "Grid Operations Console",

                AllowedGrantTypes = GrantTypes.Code,
                RequirePkce = true,
                RequireClientSecret = false,
                AllowOfflineAccess = true,

                // The console's browser origin is configuration, not a literal: AppHost
                // injects ConsoleClient:Origin from its own console-origin parameter, so a
                // deployment that serves the console from a different host/port doesn't have
                // to patch this file. Absent the key, the committed localhost:5107 pair keeps
                // today's behavior exactly (test hosts and standalone launches rely on it).
                RedirectUris = { ConsoleOrigin(configuration) + "/callback" },
                PostLogoutRedirectUris = { ConsoleOrigin(configuration) + "/" },
                AllowedCorsOrigins = { ConsoleOrigin(configuration) },

                AllowedScopes = { "openid", "profile", "roles", "grid-ops-api", "offline_access" },
                AccessTokenLifetime = 3600,
                // Enable refresh-token-based silent renew. SlidingRefreshTokenLifetime
                // extends the refresh token's validity as long as it's used within the
                // window; absolute expiration still applies after SlidingRefreshTokenLifetime
                // without use. AbsoluteRefreshTokenLifetime is the hard ceiling.
                RefreshTokenUsage = TokenUsage.OneTimeOnly,
                AbsoluteRefreshTokenLifetime = 2592000, // 30 days
                SlidingRefreshTokenLifetime = 2592000, // 30 days (same as absolute for 30-day window)
            },

            // Machine-to-machine client used only by the automated Aspire
            // smoke test to get a real token without simulating an
            // interactive browser login.
            new()
            {
                ClientId = "grid-ops-console-smoke-test",
                ClientName = "Grid Operations Console Smoke Test",

                AllowedGrantTypes = GrantTypes.ClientCredentials,
                ClientSecrets = { new Secret((configuration["SmokeTestClient:Secret"]
                    ?? throw new InvalidOperationException("SmokeTestClient:Secret must be set (the grid-ops-console-smoke-test client's secret).")).Sha256()) },

                AllowedScopes = { "grid-ops-api" },
            },
        };

        // The machine-to-machine client MeterSimulator and GridOperations use for their
        // account-customer calls. Unlike the smoke client above it is optional: a deployment
        // that never wires M2MClient:Secret keeps exactly today's client set (the test hosts
        // and standalone launches rely on that), so this entry is appended only when the key
        // is present rather than thrown on when it is missing.
        var m2mSecret = configuration["M2MClient:Secret"];
        if (!string.IsNullOrEmpty(m2mSecret))
        {
            clients.Add(new Client
            {
                ClientId = "grid-ops-m2m",
                ClientName = "Grid Ops M2M",

                AllowedGrantTypes = GrantTypes.ClientCredentials,
                ClientSecrets = { new Secret(m2mSecret.Sha256()) },

                AllowedScopes = { "grid-ops-api" },
            });
        }

        return clients;
    }
}
