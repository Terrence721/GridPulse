using System.Net;
using System.Text.Json;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The console's PKCE authorization-code flow, end to end: anonymous authorize, the login hop, the
/// redirect back to the console's registered callback, code redemption, the token bodies and claim
/// sets they carry, userinfo per scope, the discovery document and JWKS, the smoke client's
/// client_credentials surface, the CORS preflight, and the authorize-parameter rejections. Every
/// value asserted here was read off a built host in the flow probe, not inferred from the source.
/// </summary>
public sealed class ConsoleFlowTests
{
    private static readonly CancellationToken CancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task AnonSignin_ThroughTheConsoleAuthorize_ReachesTheRegisteredCallback()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var authorize = await client.GetAsync(IdentityWebApplicationFactory.AuthorizeUrl(), CancellationToken);

        // Unauthenticated, the authorize hop bounces to the login page with the callback round-trip as ReturnUrl.
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);
        Assert.Contains("/Account/Login", authorize.Headers.Location!.ToString());

        var callback = await IdentityWebApplicationFactory.Http.UntilConsoleCallbackAsync(
            client,
            await IdentityWebApplicationFactory.SignInAndAuthorizeAsync(client, "jordan.alvarez", "DispatcherDemo!1"));

        Assert.True(IdentityWebApplicationFactory.Http.ReachedConsoleCallback(callback.ToString()));

        var keys = IdentityWebApplicationFactory.Http.QueryKeys(callback.ToString());
        foreach (var expected in new[] { "code", "scope", "state", "session_state", "iss" })
        {
            Assert.Contains(expected, keys);
        }

        Assert.False(string.IsNullOrEmpty(IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "code")));
        Assert.Equal(IdentityWebApplicationFactory.ConsoleScopes, IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "scope"));
        Assert.Equal("test-state", IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "state"));
        Assert.Equal("http://localhost", IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "iss"));
    }

    [Fact]
    public async Task CodeRedemption_ReturnsTheDocumentedTokenBody()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();
        var code = await SignInAndRedeemCodeAsync(client);

        var token = await IdentityWebApplicationFactory.RedeemAsync(client, code);

        Assert.Equal(200, token.Status);
        using var document = JsonDocument.Parse(token.Body);
        var root = document.RootElement;

        // The full-scope console exchange now returns refresh_token because
        // offline_access was added to the client's AllowedScopes.
        Assert.True(root.TryGetProperty("id_token", out _));
        Assert.True(root.TryGetProperty("access_token", out _));
        Assert.True(root.TryGetProperty("expires_in", out _));
        Assert.True(root.TryGetProperty("token_type", out _));
        Assert.True(root.TryGetProperty("scope", out _));
        Assert.True(root.TryGetProperty("refresh_token", out _), "refresh_token should be present when offline_access is granted");

        Assert.Equal(3600, root.GetProperty("expires_in").GetInt32());
        Assert.Equal("Bearer", root.GetProperty("token_type").GetString());
        Assert.Equal(IdentityWebApplicationFactory.ConsoleScopes, root.GetProperty("scope").GetString());

        Assert.False(string.IsNullOrEmpty(token.AccessToken));
        Assert.False(string.IsNullOrEmpty(token.IdToken));
    }

    [Fact]
    public async Task TheTokens_CarryTheClaimsTheFlowEstablished()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();
        var code = await SignInAndRedeemCodeAsync(client);

        var token = await IdentityWebApplicationFactory.RedeemAsync(client, code);
        using var document = JsonDocument.Parse(token.Body);
        var root = document.RootElement;
        var access = token.AccessClaims!;
        var id = token.IdClaims!;

        // The access token: a client token for the API resource, stamped with the session it came from.
        Assert.Equal("RS256", token.AccessHeader!.Value("alg"));
        Assert.Equal("at+jwt", token.AccessHeader.Value("typ"));
        Assert.Equal("http://localhost", access.Value("iss"));
        Assert.Equal(new[] { "grid-ops-api", "http://localhost/resources" }, access.Values("aud"));
        // offline_access was added to the console client's AllowedScopes; the token now
        // carries it in scope and a refresh_token claim.
        Assert.Equal(new[] { "openid", "profile", "roles", "grid-ops-api", "offline_access" }, access.Values("scope"));
        Assert.Equal(new[] { "pwd" }, access.Values("amr"));
        Assert.Equal("grid-ops-console", access.Value("client_id"));
        Assert.Equal("1", access.Value("sub"));
        Assert.Equal("dispatcher", access.Value("role"));
        Assert.Equal("local", access.Value("idp"));
        Assert.True(access.Has("jti"));
        Assert.True(access.Has("sid"));
        // The access token from an Authorization Code + offline_access grant also carries
        // a refresh_token claim at the top level (not just in the JWT).
        Assert.True(root.TryGetProperty("refresh_token", out _));

        // The id token: aud is the console client itself, and the nonce round-trips.
        Assert.Equal("RS256", token.IdHeader!.Value("alg"));
        Assert.Equal("JWT", token.IdHeader.Value("typ"));
        Assert.Equal("http://localhost", id.Value("iss"));
        Assert.Equal("grid-ops-console", id.Value("aud"));
        Assert.Equal("test-nonce", id.Value("nonce"));
        Assert.Equal("1", id.Value("sub"));
        Assert.Equal(new[] { "pwd" }, id.Values("amr"));
        Assert.True(id.Has("at_hash"));
        Assert.True(id.Has("sid"));
    }

    [Fact]
    public async Task RedeemingTheSameCodeAgain_IsInvalidGrant()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();
        var code = await SignInAndRedeemCodeAsync(client);

        var first = await IdentityWebApplicationFactory.RedeemAsync(client, code);
        Assert.Equal(200, first.Status);

        var second = await IdentityWebApplicationFactory.RedeemAsync(client, code);
        Assert.Equal(400, second.Status);
        Assert.Equal("invalid_grant", second.Error);
    }

    [Fact]
    public async Task RefreshToken_CanBeUsedOnlyOnce()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();
        var code = await SignInAndRedeemCodeAsync(client);
        var token = await IdentityWebApplicationFactory.RedeemAsync(client, code);
        Assert.Equal(200, token.Status);
        using var document = JsonDocument.Parse(token.Body);
        var refreshToken = document.RootElement.GetProperty("refresh_token").GetString()!;
        Assert.False(string.IsNullOrEmpty(refreshToken));

        var request = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "grid-ops-console",
            ["refresh_token"] = refreshToken,
        };
        var refreshed = await IdentityWebApplicationFactory.TokenAsync(client, request);
        Assert.Equal(200, refreshed.Status);
        using var refreshedDocument = JsonDocument.Parse(refreshed.Body);
        Assert.False(string.IsNullOrEmpty(refreshedDocument.RootElement.GetProperty("refresh_token").GetString()));

        var reused = await IdentityWebApplicationFactory.TokenAsync(client, request);
        Assert.Equal(400, reused.Status);
        Assert.Equal("invalid_grant", reused.Error);
    }

    [Fact]
    public async Task RedemptionWithTheWrongPkceVerifier_IsInvalidGrant()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();
        var code = await SignInAndRedeemCodeAsync(client);

        var token = await IdentityWebApplicationFactory.RedeemAsync(
            client, code, verifier: "gridpulse-test-wrong-verifier-0000000000000000");

        Assert.Equal(400, token.Status);
        Assert.Equal("invalid_grant", token.Error);
    }

    [Fact]
    public async Task Userinfo_WithTheFullConsoleScope_ServesTheProfilePlusTheRole()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();
        var code = await SignInAndRedeemCodeAsync(client);
        var token = await IdentityWebApplicationFactory.RedeemAsync(client, code);

        var body = await UserinfoAsync(client, token.AccessToken!);
        using var document = JsonDocument.Parse(body);
        var profile = document.RootElement;

        Assert.Equal("Jordan Alvarez", profile.GetProperty("name").GetString());
        Assert.Equal("Jordan", profile.GetProperty("given_name").GetString());
        Assert.Equal("Alvarez", profile.GetProperty("family_name").GetString());
        // The roles scope is what makes the role claim leave the endpoint.
        Assert.Equal("dispatcher", profile.GetProperty("role").GetString());
        Assert.Equal("1", profile.GetProperty("sub").GetString());
    }

    [Fact]
    public async Task Userinfo_WithoutTheRolesScope_OmitsTheRoleClaim()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var callback = await IdentityWebApplicationFactory.Http.UntilConsoleCallbackAsync(
            client,
            await IdentityWebApplicationFactory.SignInAndAuthorizeAsync(client, "jordan.alvarez", "DispatcherDemo!1", scope: "openid profile"));
        var token = await IdentityWebApplicationFactory.RedeemAsync(client, IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "code")!);

        // A narrower scope narrows the token too: one audience, two scope entries, no role anywhere.
        var access = token.AccessClaims!;
        Assert.Equal(new[] { "http://localhost/resources" }, access.Values("aud"));
        Assert.Equal(new[] { "openid", "profile" }, access.Values("scope"));
        Assert.False(access.Has("role"));

        var body = await UserinfoAsync(client, token.AccessToken!);
        using var document = JsonDocument.Parse(body);
        var profile = document.RootElement;

        Assert.Equal("Jordan Alvarez", profile.GetProperty("name").GetString());
        Assert.Equal("1", profile.GetProperty("sub").GetString());
        Assert.False(profile.TryGetProperty("role", out _));
    }

    [Fact]
    public async Task TheDiscoveryDocument_PublishesTheConfiguredEndpoints()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/.well-known/openid-configuration", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var discovery = document.RootElement;

        Assert.Equal("http://localhost", discovery.GetProperty("issuer").GetString());
        Assert.Equal("http://localhost/.well-known/openid-configuration/jwks", discovery.GetProperty("jwks_uri").GetString());
        Assert.Equal("http://localhost/connect/authorize", discovery.GetProperty("authorization_endpoint").GetString());
        Assert.Equal("http://localhost/connect/token", discovery.GetProperty("token_endpoint").GetString());
        Assert.Equal("http://localhost/connect/userinfo", discovery.GetProperty("userinfo_endpoint").GetString());
        Assert.Equal("http://localhost/connect/endsession", discovery.GetProperty("end_session_endpoint").GetString());
        Assert.Equal("http://localhost/connect/checksession", discovery.GetProperty("check_session_iframe").GetString());
        Assert.Equal("http://localhost/connect/revocation", discovery.GetProperty("revocation_endpoint").GetString());
        Assert.Equal("http://localhost/connect/introspect", discovery.GetProperty("introspection_endpoint").GetString());

        var scopes = discovery.GetProperty("scopes_supported");
        Assert.Equal(6, scopes.GetArrayLength());
        Assert.True(scopes.EnumerateArray().All(e => new[]
        {
            "openid", "profile", "roles", "grid-ops-api", "billing-api", "offline_access",
        }.Contains(e.GetString())));

        Assert.True(JointlyContains(discovery.GetProperty("grant_types_supported"), "authorization_code", "client_credentials", "refresh_token"));
        Assert.True(JointlyContains(discovery.GetProperty("code_challenge_methods_supported"), "plain", "S256"));
        Assert.True(JointlyContains(discovery.GetProperty("token_endpoint_auth_methods_supported"), "client_secret_basic", "client_secret_post"));
        Assert.True(JointlyContains(discovery.GetProperty("id_token_signing_alg_values_supported"), "RS256"));

        Assert.False(discovery.GetProperty("require_pushed_authorization_requests").GetBoolean());
    }

    [Fact]
    public async Task TheJwks_ServesTheKeyThatSignedTheToken()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var code = await SignInAndRedeemCodeAsync(client);
        var token = await IdentityWebApplicationFactory.RedeemAsync(client, code);

        using var response = await client.GetAsync("/.well-known/openid-configuration/jwks", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        var keys = document.RootElement.GetProperty("keys");

        // Dev mode mints an RSA signing key per host and persists them under keys/, so a host that has
        // started several times carries more than one; the one that signed the token must be in the set.
        var key = keys.EnumerateArray().Single(k => k.GetProperty("kid").GetString() == token.AccessHeader!.Value("kid"));
        Assert.Equal("RSA", key.GetProperty("kty").GetString());
        Assert.Equal("sig", key.GetProperty("use").GetString());
        Assert.Equal("RS256", key.GetProperty("alg").GetString());
        Assert.True(key.TryGetProperty("e", out _));
        Assert.True(key.TryGetProperty("n", out _));
    }

    [Fact]
    public async Task SmokeClientCredentials_IssuesAnApiScopedToken()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var token = await IdentityWebApplicationFactory.SmokeTokenAsync(client);

        Assert.Equal(200, token.Status);
        Assert.Null(token.IdToken);

        using var document = JsonDocument.Parse(token.Body);
        var root = document.RootElement;
        Assert.True(root.TryGetProperty("access_token", out _));
        Assert.True(root.TryGetProperty("expires_in", out _));
        Assert.True(root.TryGetProperty("token_type", out _));
        Assert.True(root.TryGetProperty("scope", out _));
        Assert.False(root.TryGetProperty("id_token", out _));
        Assert.Equal(3600, root.GetProperty("expires_in").GetInt32());
        Assert.Equal("Bearer", root.GetProperty("token_type").GetString());
        Assert.Equal("grid-ops-api", root.GetProperty("scope").GetString());

        // A client token: the client's identity, the API audience, no subject of its own.
        var access = token.AccessClaims!;
        Assert.Equal("grid-ops-console-smoke-test", access.Value("client_id"));
        Assert.Equal(new[] { "grid-ops-api" }, access.Values("scope"));
        Assert.Equal(new[] { "grid-ops-api", "http://localhost/resources" }, access.Values("aud"));
        Assert.False(access.Has("sub"));
        Assert.True(access.Has("jti"));
    }

    [Fact]
    public async Task SmokeClientCredentials_TheFailureMatrix()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // A scope the client is not allowed.
        var badScope = await IdentityWebApplicationFactory.SmokeTokenAsync(client, scope: "offline_access");
        Assert.Equal(400, badScope.Status);
        Assert.Equal("invalid_scope", badScope.Error);

        // A secret that is not the smoke client's.
        var badSecret = await IdentityWebApplicationFactory.SmokeTokenAsync(client, secret: "definitely-wrong-secret");
        Assert.Equal(400, badSecret.Status);
        Assert.Equal("invalid_client", badSecret.Error);

        // No secret at all.
        var noSecret = await IdentityWebApplicationFactory.TokenAsync(client, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "grid-ops-console-smoke-test",
            ["scope"] = "grid-ops-api",
        });
        Assert.Equal(400, noSecret.Status);
        Assert.Equal("invalid_client", noSecret.Error);

        // An empty scope still issues the client's one allowed scope.
        var emptyScope = await IdentityWebApplicationFactory.SmokeTokenAsync(client, scope: "");
        Assert.Equal(200, emptyScope.Status);
        using var document = JsonDocument.Parse(emptyScope.Body);
        Assert.Equal("grid-ops-api", document.RootElement.GetProperty("scope").GetString());
    }

    [Fact]
    public async Task Userinfo_WithAClientCredentialsToken_IsForbidden()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var token = await IdentityWebApplicationFactory.SmokeTokenAsync(client);
        Assert.Equal(200, token.Status);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.AccessToken!);
        using var response = await client.SendAsync(request, CancellationToken);

        // The token carries no subject, so there is no profile to serve: a straight 403, not a redirect.
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TheConsoleOriginPreflight_IsGrantedForPost()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var request = new HttpRequestMessage(HttpMethod.Options, "/connect/token");
        request.Headers.Add("Origin", "http://localhost:5107");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        using var response = await client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("http://localhost:5107", IdentityWebApplicationFactory.Http.Header(response, "Access-Control-Allow-Origin"));
        Assert.Equal("POST", IdentityWebApplicationFactory.Http.Header(response, "Access-Control-Allow-Methods"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Access-Control-Allow-Headers"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Access-Control-Max-Age"));
    }

    [Fact]
    public async Task AnUnregisteredOriginPreflight_IsRejectedWithoutCorsHeaders()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var request = new HttpRequestMessage(HttpMethod.Options, "/connect/token");
        request.Headers.Add("Origin", "http://evil.example.test");
        request.Headers.Add("Access-Control-Request-Method", "POST");
        using var response = await client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Access-Control-Allow-Origin"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Access-Control-Allow-Methods"));
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task AuthorizeUrlWithoutPkce_IsRejectedToTheErrorPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // The console client requires PKCE, so a request that ignores it never reaches login.
        using var response = await client.GetAsync(IdentityWebApplicationFactory.AuthorizeUrlWithoutPkce(), CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith("http://localhost/home/error", location);
        Assert.Contains("errorId=", location);
        Assert.Equal(0, response.Content.Headers.ContentLength ?? 0);
    }

    [Fact]
    public async Task MalformedAuthorizeParameters_AllLandOnTheErrorPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var urls = new[]
        {
            // A scope outside the configured set.
            IdentityWebApplicationFactory.AuthorizeUrl(scope: "nonsense-scope"),
            // A redirect_uri the console client never registered.
            "/connect/authorize?client_id=grid-ops-console&response_type=code&redirect_uri="
                + Uri.EscapeDataString("http://localhost:5107/other")
                + "&scope=openid&state=test-state&nonce=test-nonce"
                + "&code_challenge=" + IdentityWebApplicationFactory.PkceHelper.Challenge(IdentityWebApplicationFactory.CodeVerifier)
                + "&code_challenge_method=S256",
        };

        foreach (var url in urls)
        {
            using var response = await client.GetAsync(url, CancellationToken);
            var location = response.Headers.Location!.ToString();

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.StartsWith("http://localhost/home/error", location);
            Assert.Contains("errorId=", location);
        }
    }

    private static async Task<string> SignInAndRedeemCodeAsync(HttpClient client)
    {
        var callback = await IdentityWebApplicationFactory.Http.UntilConsoleCallbackAsync(
            client,
            await IdentityWebApplicationFactory.SignInAndAuthorizeAsync(client, "jordan.alvarez", "DispatcherDemo!1"));
        return IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "code")!;
    }

    private static async Task<string> UserinfoAsync(HttpClient client, string accessToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/connect/userinfo");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", accessToken);
        using var response = await client.SendAsync(request, CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync(CancellationToken);
    }

    private static bool JointlyContains(JsonElement array, params string[] expected)
    {
        foreach (var value in expected)
        {
            if (!array.EnumerateArray().Any(e => e.GetString() == value))
            {
                return false;
            }
        }

        return true;
    }
}
