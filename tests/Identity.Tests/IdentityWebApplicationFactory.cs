using System.Net;
using System.Text;
using Duende.IdentityServer.Models;
using Duende.IdentityServer.Stores;
using GridPulse.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Hosts src/Identity in memory so its wire contract can be read back rather than inferred: the login
/// form, the PKCE authorization code flow the console uses, the tokens that come out of it, and the
/// pipeline around them.
///
/// Configuration the host needs is set as environment variables here rather than per test because
/// Program.cs reads it eagerly on the builder - AddValidatedOptions runs ValidateOnStart before the host
/// is created - and the secret must be supplied because Config.cs throws without SmokeTestClient:Secret
/// and Identity ships no appsettings file to carry it. A single test that needs a different value uses
/// WithWebHostBuilder + UseSetting, which was observed to win over the process value.
///
/// Every expectation the tests assert was read back off a built host, not inferred from the source.
/// </summary>
public sealed class IdentityWebApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>The console's registered redirect uri - the only one grid-ops-console may use.</summary>
    public const string ConsoleRedirectUri = "http://localhost:5107/callback";

    /// <summary>
    /// code_verifier for the console-shaped flow tests; the challenge is derived from it. RFC 7636 allows
    /// 43 to 128 characters of [A-Za-z0-9._~-], so this sits inside the range rather than on its edge.
    /// </summary>
    public const string CodeVerifier = "gridpulse-test-verifier-00000000000000000000000";

    /// <summary>
    /// What Config.cs hashes into grid-ops-console-smoke-test's client secret.
    ///
    /// Deliberately a literal, and deliberately a different literal from
    /// <see cref="GridPulse.Shared.SecretPlaceholders.IdentitySmokeTestClientSecret"/>:
    /// a test needs a fixed value it can hash, redeem and assert against, so it cannot come from
    /// the machine's environment (a developer's AppHost override would silently change what the
    /// suite proves). It is not a credential in the deployment sense - it never leaves the test
    /// process, and the host it is planted in runs in Development, where Program.cs keeps the
    /// placeholder gate closed. Anything outside Development that presents this exact value is
    /// refused by the same startup gate, so the literal cannot walk into a real deployment.
    /// </summary>
    public const string SmokeClientSecret = "gridpulse-test-smoke-secret";

    /// <summary>Scopes the console client is configured to ask for.</summary>
    public const string ConsoleScopes = "openid profile roles grid-ops-api offline_access";

    /// <summary>Test client that requires consent, used to drive the Consent page over HTTP.</summary>
    public const string ConsentWebClientId = "consent-test-web";

    /// <summary>The same but with a non-http(s) redirect uri, exercising the native-client branch.</summary>
    public const string ConsentNativeClientId = "consent-test-native";

    /// <summary>Native scheme redirect uri the native consent client is configured with.</summary>
    public const string NativeRedirectUri = "gridpulse-test://callback";

    /// <summary>
    /// A consent-test client: authorization code + PKCE, consent required, can remember.
    ///
    /// RequireClientSecret = false for the same reason Config.cs sets it on grid-ops-console: GrantTypes.Code
    /// defaults it to true, and these are public browser clients that redeem through the same PKCE-only
    /// RedeemAsync the console tests use. Left at the default, /connect/token answers that redemption
    /// "Invalid client secret" with 400 before the code is ever checked.
    /// </summary>
    public static Client ConsentClient(string clientId, string redirectUri, string clientName) =>
        new()
        {
            ClientId = clientId,
            ClientName = clientName,
            AllowedGrantTypes = GrantTypes.Code,
            RequirePkce = true,
            RequireClientSecret = false,
            RequireConsent = true,
            AllowRememberConsent = true,
            AllowOfflineAccess = true,
            RedirectUris = { redirectUri },
            AllowedScopes = { "openid", "profile", "roles", "grid-ops-api" },
            AccessTokenLifetime = 3600,
        };

    /// <summary>
    /// /connect/authorize for the consent-test clients: the PKCE challenge comes from the shared
    /// CodeVerifier, so the redeem step can keep using RedeemAsync's defaults.
    /// </summary>
    public static string ConsentAuthorizeUrl(
        string clientId,
        string redirectUri,
        string scope = ConsoleScopes,
        string state = "test-state",
        string nonce = "test-nonce")
    {
        var url = "/connect/authorize?client_id=" + clientId
            + "&response_type=code"
            + "&redirect_uri=" + Uri.EscapeDataString(redirectUri)
            + "&scope=" + Uri.EscapeDataString(scope)
            + "&state=" + state
            + "&nonce=" + nonce
            + "&code_challenge=" + CodeVerifierChallenge
            + "&code_challenge_method=S256";
        return url;
    }

    static IdentityWebApplicationFactory()
    {
        // The secret is planted before the host is built: AddValidatedOptions runs ValidateOnStart on
        // the builder and Config.cs throws outright without SmokeTestClient:Secret, so a host with no
        // value never reaches ConfigureServices. Setting it here (rather than reading it from the
        // machine) keeps the suite deterministic: a developer's AppHost override must not silently
        // change what the tests hash, redeem and assert. ASPNETCORE_ENVIRONMENT stays Development so
        // the host is not held to Program.cs's deployment gate, which refuses placeholder secrets.
        Environment.SetEnvironmentVariable("SmokeTestClient__Secret", SmokeClientSecret);
        Environment.SetEnvironmentVariable("ASPNET" + "CORE_ENVIRONMENT", Environments.Development);
    }

    /// <summary>
    /// Two lifecycle hazards that make a random passing test fail in this suite, both killed here:
    ///
    /// 1) Duende's server-side session cleanup host throws from its StopAsync when it was configured to
    ///    remove expired sessions but the host never got a start on the poller; WebApplicationFactory
    ///    disposes the host after every test, so that teardown flakes ("Not started. Call Start first."
    ///    / NRE, landing on a different test each run). The tests exercise session listing and
    ///    revocation, not the background expiry timer, so the poller is disabled.
    ///
    /// 2) WebApplication.CreateBuilder registers the host-default EventLog provider, whose Windows
    ///    EventLog source shares one process-wide handle. With many hosts churning in parallel, one
    ///    host disposing that shared handle while another host is still writing a warning (Duende's
    ///    license validator logs one on every startup) throws ObjectDisposedException('EventLogInternal')
    ///    into a random in-flight request and turns it into a 500. The tests do not read the Windows
    ///    Event Log, so the provider is removed from the host's logging and never opens the handle.
    /// </summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);

        // The web host logs every request-pipeline hop at Information ("Request starting/finished",
        // endpoint execution), and across this suite's 111 tests that is thousands of lines of test
        // host stdout. The C# Dev Kit's live output buffer drops what it cannot render and flags the
        // run with "Test host output truncated" even though the tests pass. The tests never assert on
        // log output, so the global minimum sits at Warning: all meaningful diagnostics survive, the
        // ASP.NET pipeline noise does not.
        builder.ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning));

        builder.ConfigureTestServices(services =>
        {
            services.Configure<Duende.IdentityServer.Configuration.IdentityServerOptions>(
                o => o.ServerSideSessions.RemoveExpiredSessions = false);

            // Drop the EventLog provider: its EventLogInternal source is a process-wide shared handle
            // that races with host disposal and would otherwise 500 a random in-flight request.
            foreach (var descriptor in services.Where(d => d.ImplementationType == typeof(EventLogLoggerProvider)).ToList())
            {
                services.Remove(descriptor);
            }

            // Register the consent-test clients last: Duende resolves a single IClientStore, and the
            // last registration wins.
            services.AddSingleton<IClientStore>(provider =>
            {
                var configuration = provider.GetRequiredService<IConfiguration>();
                var configuredClients = new List<Client>(Config.Clients(configuration));
                configuredClients.Add(ConsentClient(ConsentWebClientId, ConsoleRedirectUri, "Consent Test Web"));
                configuredClients.Add(ConsentClient(ConsentNativeClientId, NativeRedirectUri, "Consent Test Native"));
                return new UnionClientStore(configuredClients);
            });
        });
    }

    /// <summary>A client that does not follow redirects, so every 302 in a flow can be asserted.</summary>
    public HttpClient NewClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    /// <summary>
    /// The console's /connect/authorize request: authorization code plus PKCE S256 derived from
    /// <see cref="CodeVerifier"/>. A default parameter cannot hold the derived challenge, so the
    /// PKCE-ignoring shape is its own method rather than a null sentinel.
    /// </summary>
    public static string AuthorizeUrl(
        string scope = ConsoleScopes,
        string state = "test-state",
        string nonce = "test-nonce",
        string clientId = "grid-ops-console") =>
        AuthorizeUrlWithChallenge(scope, state, nonce, clientId, CodeVerifierChallenge);

    /// <summary>The same authorize request with no code_challenge at all: how a client that ignored PKCE asks.</summary>
    public static string AuthorizeUrlWithoutPkce(
        string scope = ConsoleScopes,
        string state = "test-state",
        string nonce = "test-nonce",
        string clientId = "grid-ops-console") =>
        AuthorizeUrlWithChallenge(scope, state, nonce, clientId, null);

    private static string AuthorizeUrlWithChallenge(
        string scope,
        string state,
        string nonce,
        string clientId,
        string? challenge)
    {
        var url = "/connect/authorize?client_id=" + clientId
            + "&response_type=code"
            + "&redirect_uri=" + Uri.EscapeDataString(ConsoleRedirectUri)
            + "&scope=" + Uri.EscapeDataString(scope)
            + "&state=" + state
            + "&nonce=" + nonce;

        return challenge is null
            ? url
            : url + "&code_challenge=" + challenge + "&code_challenge_method=S256";
    }

    private static readonly string CodeVerifierChallenge = PkceHelper.Challenge(CodeVerifier);

    /// <summary>
    /// Drives the console flow up to the redirect that carries the authorization code: anonymous
    /// authorize, read the login form, post the credentials back the way the browser does.
    /// </summary>
    public static async Task<Uri> SignInAndAuthorizeAsync(
        HttpClient client,
        string username,
        string password,
        string scope = ConsoleScopes)
    {
        using var authorize = await client.GetAsync(AuthorizeUrl(scope), TestContext.Current.CancellationToken);
        var loginUrl = authorize.Headers.Location
            ?? throw new InvalidOperationException("anonymous authorize did not redirect to the login page");

        var loginPage = await client.GetStringAsync(Http.Absolute(loginUrl.ToString()), TestContext.Current.CancellationToken);
        using var post = await Login.PostAsync(client, Http.Absolute(loginUrl.ToString()), loginPage, username, password);

        if (post.StatusCode != HttpStatusCode.Found)
        {
            var body = await post.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            throw new InvalidOperationException($"login did not redirect (status {(int)post.StatusCode}): {Html.Strip(body)}");
        }

        return Http.Absolute(post.Headers.Location!.ToString());
    }

    /// <summary>Posts the login form the way the browser does.</summary>
    internal static class Login
    {
        /// <summary>Fetches the login page (and, on the way, the antiforgery cookie the post needs).</summary>
        public static async Task<string> PageAsync(HttpClient client, string path = "/Account/Login") =>
            await client.GetStringAsync(path, TestContext.Current.CancellationToken);

        /// <summary>
        /// The form is posted with its own antiforgery token and its own ReturnUrl, HTML-decoded first
        /// because the page writes it encoded (&amp;amp;) and a browser sends it decoded. Input.Button picks
        /// the branch: "login" signs in, "cancel" abandons.
        /// </summary>
        public static async Task<HttpResponseMessage> PostAsync(
            HttpClient client,
            Uri loginUrl,
            string loginPageHtml,
            string username,
            string password,
            string button = "login",
            bool rememberLogin = false,
            string? returnUrl = null)
        {
            var content = new Dictionary<string, string>
            {
                ["Input.Username"] = username,
                ["Input.Password"] = password,
                ["Input.RememberLogin"] = rememberLogin ? "true" : "false",
                ["Input.ReturnUrl"] = returnUrl
                    ?? System.Net.WebUtility.HtmlDecode(Form.Attribute(loginPageHtml, "Input.ReturnUrl", "value") ?? ""),
                ["Input.Button"] = button,
            };

            var token = Form.Attribute(loginPageHtml, "__RequestVerificationToken", "value");
            if (token is not null)
            {
                content["__RequestVerificationToken"] = token;
            }

            using var form = new FormUrlEncodedContent(content);
            return await client.PostAsync(loginUrl, form, TestContext.Current.CancellationToken);
        }

        /// <summary>Signs in with no ReturnUrl, which is what visiting /Account/Login directly and logging in does.</summary>
        public static async Task SignInOnlyAsync(HttpClient client, string username, string password, bool rememberLogin = false)
        {
            var page = await PageAsync(client);
            using var response = await PostAsync(client, new Uri("/Account/Login", UriKind.Relative), page, username, password, rememberLogin: rememberLogin, returnUrl: "");

            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("/", response.Headers.Location?.ToString());
        }

        /// <summary>
        /// Reads the logout prompt and posts its form back. The antiforgery token the prompt renders is
        /// required: the same POST without it is rejected 400, so this is the only shape that signs out.
        /// </summary>
        public static async Task<HttpResponseMessage> SignOutAsync(HttpClient client, string path = "/Account/Logout")
        {
            var prompt = await client.GetStringAsync(path, TestContext.Current.CancellationToken);
            var token = Form.Attribute(prompt, "__RequestVerificationToken", "value")
                ?? throw new InvalidOperationException("logout prompt carried no antiforgery token");

            var content = new Dictionary<string, string> { ["__RequestVerificationToken"] = token };
            var logoutId = Form.Attribute(prompt, "LogoutId", "value");
            if (logoutId is not null && !logoutId.StartsWith('('))
            {
                content["LogoutId"] = logoutId;
            }

            using var form = new FormUrlEncodedContent(content);
            return await client.PostAsync(path, form, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Reads a single tag attribute out of a rendered form.</summary>
    internal static class Form
    {
        public static string? Attribute(string html, string name, string attributeName)
        {
            var search = 0;
            while (true)
            {
                var tagStart = html.IndexOf("<input", search, StringComparison.OrdinalIgnoreCase);
                if (tagStart < 0)
                {
                    return null;
                }

                var tagEnd = html.IndexOf('>', tagStart);
                if (tagEnd < 0)
                {
                    return null;
                }

                // The '>' belongs to the tag: dropping it hides an attribute that sits last, e.g. the
                // value of a disabled consent checkbox.
                var tag = html[tagStart..(tagEnd + 1)];
                if (tag.Contains("name=\"" + name + "\"", StringComparison.OrdinalIgnoreCase))
                {
                    var marker = attributeName + "=\"";
                    var at = tag.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                    if (at < 0)
                    {
                        return "(tag present, no " + attributeName + ")";
                    }

                    var valueStart = at + marker.Length;
                    var valueEnd = tag.IndexOf('"', valueStart);
                    return tag[valueStart..(valueEnd < 0 ? tag.Length : valueEnd)];
                }

                search = tagEnd + 1;
            }
        }

        /// <summary>Every value posted for a repeated field, e.g. the consent checkboxes.</summary>
        public static List<string> Values(string html, string name)
        {
            var values = new List<string>();
            var search = 0;
            while (true)
            {
                var tagStart = html.IndexOf("<input", search, StringComparison.OrdinalIgnoreCase);
                if (tagStart < 0)
                {
                    return values;
                }

                var tagEnd = html.IndexOf('>', tagStart);
                if (tagEnd < 0)
                {
                    return values;
                }

                // Attribute() locates the end of the tag itself, so the slice it is handed has to keep
                // its closing '>' - a truncated tag makes it report no value at all.
                var tag = html[tagStart..(tagEnd + 1)];
                if (tag.Contains("name=\"" + name + "\"", StringComparison.OrdinalIgnoreCase))
                {
                    values.Add(Attribute(tag, name, "value") ?? "(no value)");
                }

                search = tagEnd + 1;
            }
        }
    }

    internal static class PkceHelper
    {
        /// <summary>PKCE S256: unpadded base64url of SHA-256(verifier).</summary>
        public static string Challenge(string verifier)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(verifier));
            return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    internal static class Http
    {
        /// <summary>
        /// Makes a redirect target absolute against the test host: IdentityServer answers some hops with
        /// absolute urls and some with bare paths, so each hop needs this before it can be followed.
        /// Only absolute http(s) locations are kept as-is: on Unix a bare path is a legitimate file
        /// path, so TryCreate would mint a file:// uri from it and TestServer would send GET
        /// file:///connect/authorize/callback and 404 in the Duende pipeline.
        /// </summary>
        public static Uri Absolute(string url)
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.IsAbsoluteUri)
            {
                if (absolute.Scheme == Uri.UriSchemeHttp || absolute.Scheme == Uri.UriSchemeHttps)
                {
                    return absolute;
                }

                // On Unix a bare redirect target is a legal absolute file path, so TryCreate mints
                // a file:// uri for it; string-concatenation re-anchors on the test host instead of
                // sending GET file:///connect/authorize/callback and 404ing in the Duende pipeline.
                // Probe confirmed string-concatenation keeps Path+QueryString separate on Linux TestServer,
                // so Duende's /connect/authorize/callback route matches → 302.
                return new Uri("http://localhost" + url);
            }

            return new Uri(new Uri("http://localhost"), url);
        }

        /// <summary>True when a redirect left the identity host for the console's registered callback.</summary>
        public static bool ReachedConsoleCallback(string location) =>
            Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.Port == 5107;

        public static List<string> QueryValues(string url, string key)
        {
            var values = new List<string>();
            foreach (var pair in new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('=', 2);
                if (parts.Length == 2 && parts[0] == key)
                {
                    values.Add(Uri.UnescapeDataString(parts[1]));
                }
            }

            return values;
        }

        public static string? QueryValue(string url, string key) => QueryValues(url, key).FirstOrDefault();

        public static string[] QueryKeys(string url) =>
            [.. new Uri(url).Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=')[0])];

        /// <summary>
        /// Follows redirects until one leaves for the console callback, capped so a loop fails loudly
        /// instead of spinning.
        /// </summary>
        public static async Task<Uri> UntilConsoleCallbackAsync(HttpClient client, Uri url, int maxHops = 6)
        {
            for (var hop = 0; hop < maxHops; hop++)
            {
                using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);
                var location = response.Headers.Location?.ToString();
                if (location is null)
                {
                    throw new InvalidOperationException($"hop {hop} returned {(int)response.StatusCode} instead of a redirect");
                }

                if (ReachedConsoleCallback(location))
                {
                    return Absolute(location);
                }

                url = Absolute(location);
            }

            throw new InvalidOperationException("never reached the console callback");
        }

        /// <summary>
        /// Absence of a response header. GetValues throws when the header is missing, so absence has to
        /// go through TryGetValues.
        /// </summary>
        public static bool HasHeader(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out _) || response.Content.Headers.TryGetValues(name, out _);

        public static string Header(HttpResponseMessage response, string name)
        {
            if (response.Headers.TryGetValues(name, out var serverValues))
            {
                return string.Join(",", serverValues);
            }

            return string.Join(",", response.Content.Headers.GetValues(name));
        }

        public static string[] HeaderValues(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values) ? [.. values] : [];
    }

    internal static class Jwt
    {
        /// <summary>Decodes one JOSE segment of a JWT (0 = header, 1 = claims). Signature is not checked.</summary>
        public static JsonSegment Segment(string jwt, int index)
        {
            var segments = jwt.Split('.');
            if (segments.Length < 2)
            {
                throw new InvalidOperationException("value is not a JWT: " + jwt);
            }

            return new JsonSegment(Base64Url(segments[index]));
        }

        public static System.Text.Json.JsonElement Base64Url(string value)
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded += (padded.Length % 4) switch
            {
                2 => "==",
                3 => "=",
                _ => "",
            };

            using var document = System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(padded));
            return document.RootElement.Clone();
        }
    }

    internal static class Html
    {
        public static string Strip(string html) =>
            System.Text.RegularExpressions.Regex.Replace(html, "<[^>]*>", " ").Replace("\r\n", "\n");
    }

    /// <summary>One /connect/token exchange, POSTed as a form and decoded as far as the tests need it.</summary>
    public static async Task<TokenResponse> TokenAsync(HttpClient client, IDictionary<string, string> form)
    {
        using var content = new FormUrlEncodedContent(form);
        using var response = await client.PostAsync("/connect/token", content, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        using var document = System.Text.Json.JsonDocument.Parse(body);
        var root = document.RootElement;

        var accessToken = root.TryGetProperty("access_token", out var at) ? at.GetString() : null;
        var idToken = root.TryGetProperty("id_token", out var idt) ? idt.GetString() : null;

        return new TokenResponse(
            (int)response.StatusCode,
            body,
            accessToken,
            idToken,
            accessToken is null ? null : Jwt.Segment(accessToken, 0),
            accessToken is null ? null : Jwt.Segment(accessToken, 1),
            idToken is null ? null : Jwt.Segment(idToken, 0),
            idToken is null ? null : Jwt.Segment(idToken, 1));
    }

    /// <summary>Redeems an authorization code for the console client.</summary>
    public static Task<TokenResponse> RedeemAsync(
        HttpClient client,
        string code,
        string verifier = CodeVerifier,
        string redirectUri = ConsoleRedirectUri,
        string clientId = "grid-ops-console") =>
        TokenAsync(client, new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = clientId,
            ["code"] = code,
            ["redirect_uri"] = redirectUri,
            ["code_verifier"] = verifier,
        });

    /// <summary>A client_credentials request for the smoke client.</summary>
    public static Task<TokenResponse> SmokeTokenAsync(HttpClient client, string scope = "grid-ops-api", string? secret = SmokeClientSecret) =>
        TokenAsync(client, new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = "grid-ops-console-smoke-test",
            ["client_secret"] = secret!,
            ["scope"] = scope,
        });

    /// <summary>Claim values as strings, whether the JSON held one value or an array of them.</summary>
    public static string[] ClaimValues(System.Text.Json.JsonElement claims, string name)
    {
        var value = claims.GetProperty(name);
        return value.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Array => [.. value.EnumerateArray().Select(e => e.ToString())],
            _ => [value.ToString()],
        };
    }

    /// <summary>
    /// One token-endpoint exchange. Status is the raw number so a test can compare it against the
    /// documented OAuth status without naming an HttpStatusCode member per case.
    /// </summary>
    public sealed record TokenResponse(
        int Status,
        string Body,
        string? AccessToken,
        string? IdToken,
        JsonSegment? AccessHeader,
        JsonSegment? AccessClaims,
        JsonSegment? IdHeader,
        JsonSegment? IdClaims)
    {
        /// <summary>The OAuth error name from the response body.</summary>
        public string Error => System.Text.Json.JsonDocument.Parse(Body).RootElement.GetProperty("error").GetString()!;
    }

    /// <summary>One decoded JOSE segment, with the property helpers the token tests use.</summary>
    public sealed record JsonSegment(System.Text.Json.JsonElement Element)
    {
        public bool Has(string name) => Element.TryGetProperty(name, out _);

        public string Value(string name) => Element.GetProperty(name).GetString()!;

        public long Number(string name) => Element.GetProperty(name).GetInt64();

        public string[] Values(string name)
        {
            var value = Element.GetProperty(name);
            return value.ValueKind switch
            {
                System.Text.Json.JsonValueKind.Array => [.. value.EnumerateArray().Select(e => e.ToString())],
                _ => [value.ToString()],
            };
        }
    }

    /// <summary>
    /// Serves the clients Config.cs configures plus the consent-test clients, so no other test class
    /// that talks to /connect/authorize for the real console id sees the extra entries.
    /// </summary>
    private sealed class UnionClientStore : IClientStore
    {
        private readonly IReadOnlyList<Client> _clients;

        public UnionClientStore(IReadOnlyList<Client> clients)
        {
            _clients = clients;
        }

        public Task<Client?> FindClientByIdAsync(string clientId) =>
            Task.FromResult(_clients.FirstOrDefault(c => c.ClientId == clientId));

        public Task<Client?> FindClientByPostLogoutRedirectUriAsync(string postLogoutRedirectUri) =>
            Task.FromResult(_clients.FirstOrDefault(c => c.PostLogoutRedirectUris.Contains(postLogoutRedirectUri)));
    }
}
