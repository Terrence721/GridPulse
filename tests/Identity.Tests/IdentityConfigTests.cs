using Duende.IdentityServer.Models;
using Microsoft.Extensions.Configuration;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Config.cs's static resource and client definitions, read off the returned objects rather than inferred
/// from the source: the claim wiring that keeps the gateway's RequireRole() from 403ing every dispatcher,
/// the audience the gateway's JWT bearer config validates, and the guard that keeps a deployment without
/// the smoke-test secret from starting at all.
/// </summary>
public sealed class IdentityConfigTests
{
    private const string ProbeSecret = "probe-secret";

    private const string M2MProbeSecret = "m2m-probe-secret";

    [Fact]
    public void Clients_SecretMissing_ThrowsNamingTheConfigurationKey()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => Config.Clients(new ConfigurationBuilder().Build()));

        Assert.Equal("SmokeTestClient:Secret must be set (the grid-ops-console-smoke-test client's secret).", ex.Message);
    }

    [Fact]
    public void Clients_SecretConfigured_ReturnsTheConsoleCustomerAndSmokeClients()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SmokeTestClient:Secret"] = ProbeSecret })
            .Build();

        var clients = Config.Clients(configuration).ToList();
        Assert.Equal(3, clients.Count);
    }

    // M2MClient:Secret is optional: a configuration without it keeps exactly today's three-client
    // set (the test hosts and standalone launches depend on that), so this pins the "absent" branch.
    [Fact]
    public void Clients_M2MSecretMissing_OmitsTheM2MClient()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SmokeTestClient:Secret"] = ProbeSecret })
            .Build();

        var clients = Config.Clients(configuration).ToList();
        Assert.Equal(3, clients.Count);
        Assert.DoesNotContain(clients, c => c.ClientId == "grid-ops-m2m");
    }

    [Fact]
    public void Clients_BothSecretsConfigured_ReturnsTheM2MClientAsTheFourth()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmokeTestClient:Secret"] = ProbeSecret,
                ["M2MClient:Secret"] = M2MProbeSecret,
            })
            .Build();

        var clients = Config.Clients(configuration).ToList();
        Assert.Equal(4, clients.Count);
        Assert.Contains(clients, c => c.ClientId == "grid-ops-m2m");
    }

    [Fact]
    public void M2MClient_IsClientCredentialsHashingTheConfiguredSecret()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmokeTestClient:Secret"] = ProbeSecret,
                ["M2MClient:Secret"] = M2MProbeSecret,
            })
            .Build();

        var client = Assert.Single(Config.Clients(configuration), c => c.ClientId == "grid-ops-m2m");

        Assert.Equal(["client_credentials"], client.AllowedGrantTypes.ToArray());
        Assert.Equal(["grid-ops-api"], client.AllowedScopes.ToArray());

        var stored = Assert.Single(client.ClientSecrets);
        Assert.Equal(M2MProbeSecret.Sha256(), stored.Value);
    }

    [Fact]
    public void ConsoleClient_IsPkceCodeGrantWithTheConsoleCorsAndScopes()
    {
        var client = Config.Clients(ConfigurationWithSecret()).Single(c => c.ClientId == "grid-ops-console");

        // GrantTypes.Code is the literal RFC 6749 grant-type set { authorization_code }; assert the
        // content, not the tautology of comparing the property to itself.
        Assert.Equal(["authorization_code"], client.AllowedGrantTypes.ToArray());
        Assert.True(client.RequirePkce);
        Assert.False(client.RequireClientSecret);
        Assert.True(client.AllowOfflineAccess);
        Assert.Empty(client.ClientSecrets);

        // Absent ConsoleClient:Origin, the committed localhost:5107 pair is the default — this is
        // what test hosts and standalone launches (no env keys set) rely on.
        Assert.Equal(["http://localhost:5107/callback"], client.RedirectUris.ToArray());
        Assert.Equal(["http://localhost:5107/"], client.PostLogoutRedirectUris.ToArray());
        Assert.Equal(["http://localhost:5107"], client.AllowedCorsOrigins.ToArray());

        // The scope list the console asks for (ConsoleFlowTests.ConsoleScopes) has to stay legal for this
        // client: "roles" is where the role claim comes from for the ID token. OrderBy puts
        // "grid-ops-api" first.
        Assert.Equal(
            ["grid-ops-api", "offline_access", "openid", "profile", "roles"],
            client.AllowedScopes.OrderBy(s => s).ToArray());

        Assert.Equal(3600, client.AccessTokenLifetime);
    }

    [Fact]
    public void ConsoleClient_OriginConfigured_OverridesTheDefaultLocalhostPair()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmokeTestClient:Secret"] = ProbeSecret,
                ["ConsoleClient:Origin"] = "https://console.example.com/",
            })
            .Build();

        var client = Config.Clients(configuration).Single(c => c.ClientId == "grid-ops-console");

        // The trailing slash the operator (or Aspire's params file) might carry must not leak
        // into the composed URIs: "…/callback", "…/", never "…//callback" or "…//" doubling.
        Assert.Equal(["https://console.example.com/callback"], client.RedirectUris.ToArray());
        Assert.Equal(["https://console.example.com/"], client.PostLogoutRedirectUris.ToArray());
        Assert.Equal(["https://console.example.com"], client.AllowedCorsOrigins.ToArray());
    }

    [Fact]
    public void CustomerClient_IsPkceCodeGrantWithTheCustomerCorsAndScopes()
    {
        var client = Config.Clients(ConfigurationWithSecret()).Single(c => c.ClientId == "customer-billing-console");

        Assert.Equal(["authorization_code"], client.AllowedGrantTypes.ToArray());
        Assert.True(client.RequirePkce);
        Assert.False(client.RequireClientSecret);
        Assert.True(client.AllowOfflineAccess);
        Assert.Empty(client.ClientSecrets);

        // Absent CustomerClient:Origin, the committed localhost:5109 default is what test hosts
        // and standalone launches rely on.
        Assert.Equal(["http://localhost:5109/callback"], client.RedirectUris.ToArray());
        Assert.Equal(["http://localhost:5109/"], client.PostLogoutRedirectUris.ToArray());
        Assert.Equal(["http://localhost:5109"], client.AllowedCorsOrigins.ToArray());

        Assert.Equal(
            ["billing-api", "offline_access", "openid", "profile", "roles"],
            client.AllowedScopes.OrderBy(s => s).ToArray());

        Assert.Equal(3600, client.AccessTokenLifetime);
    }

    [Fact]
    public void CustomerClient_OriginConfigured_OverridesTheDefaultLocalhostPair()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmokeTestClient:Secret"] = ProbeSecret,
                ["CustomerClient:Origin"] = "https://billing.example.com/",
            })
            .Build();

        var client = Config.Clients(configuration).Single(c => c.ClientId == "customer-billing-console");

        Assert.Equal(["https://billing.example.com/callback"], client.RedirectUris.ToArray());
        Assert.Equal(["https://billing.example.com/"], client.PostLogoutRedirectUris.ToArray());
        Assert.Equal(["https://billing.example.com"], client.AllowedCorsOrigins.ToArray());
    }

    [Fact]
    public void ApiScope_BillingApi_ExposesTheRoleClaimOnAccessTokens()
    {
        var scope = Assert.Single(Config.ApiScopes, s => s.Name == "billing-api");
        Assert.Contains("role", scope.UserClaims);
    }

    [Fact]
    public void ApiResource_BillingApi_SetsTheAudienceTheCustomerGatewayValidates()
    {
        var resource = Assert.Single(Config.ApiResources, r => r.Name == "billing-api");
        Assert.Contains("billing-api", resource.Scopes);
    }

    [Fact]
    public void SmokeClient_IsClientCredentialsHashingTheConfiguredSecret()
    {
        var client = Config.Clients(ConfigurationWithSecret()).Single(c => c.ClientId == "grid-ops-console-smoke-test");

        // GrantTypes.ClientCredentials is the literal { client_credentials }.
        Assert.Equal(["client_credentials"], client.AllowedGrantTypes.ToArray());
        Assert.Equal(["grid-ops-api"], client.AllowedScopes.ToArray());

        // The secret is stored as a hash derived from the configured value, not as the plaintext the
        // configuration carries: Config.Clients hashes the configured value before wrapping it, so the
        // stored hash must equal the same hash computed here.
        var stored = Assert.Single(client.ClientSecrets);
        Assert.Equal(ProbeSecret.Sha256(), stored.Value);
    }

    [Fact]
    public void IdentityResources_CarryTheRolesClaimThatFeedsTheRoleClaims()
    {
        var resources = Config.IdentityResources.ToList();

        Assert.Contains(resources, r => r.Name == "openid");
        Assert.Contains(resources, r => r.Name == "profile");

        // The "roles" resource maps to the "role" claim: without this, the ID token carried no roles
        // claim and RequireRole("dispatcher") had nothing to match.
        var roles = Assert.Single(resources, r => r.Name == "roles");
        Assert.Equal(["role"], roles.UserClaims.ToArray());
    }

    [Fact]
    public void ApiScope_GridOpsApi_ExposesTheRoleClaimOnAccessTokens()
    {
        var scope = Assert.Single(Config.ApiScopes, s => s.Name == "grid-ops-api");

        // Access tokens are governed by the ApiScope's UserClaims, not by the "roles" IdentityResource
        // (those flow into the ID token only). This is the line that keeps the gateway's RequireRole()
        // from rejecting every dispatcher.
        Assert.Contains("role", scope.UserClaims);
    }

    [Fact]
    public void ApiResource_GridOpsApi_SetsTheAudienceTheGatewayValidates()
    {
        var resource = Assert.Single(Config.ApiResources, r => r.Name == "grid-ops-api");

        // Without this resource Duende would stamp every access token with the "{issuer}/resources"
        // audience instead, and the gateway's audience check would never pass.
        Assert.Contains("grid-ops-api", resource.Scopes);
    }

    private static IConfiguration ConfigurationWithSecret() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SmokeTestClient:Secret"] = ProbeSecret })
            .Build();
}
