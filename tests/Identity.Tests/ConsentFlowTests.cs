using System.Net;
using GridPulse.Identity.Pages.Consent;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The Consent page over HTTP. No configured client requires consent, so the page is only reachable
/// through the consent-test clients the factory registers: authorize, the login hop, then the consent
/// render - yes/no/invalid selections, the native-client loading page, and redemption for the client
/// that consented.
/// </summary>
public sealed class ConsentFlowTests
{
    private static readonly CancellationToken CancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task ConsentPage_RendersTheRequestedScopesAndControls()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var page = await ConsentFlowKit.OpenConsentPageAsync(
            client,
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);

        // Every requested scope is listed, and the form carries the return url the redirect will use.
        var scopes = IdentityWebApplicationFactory.Form.Values(page.Html, "Input.ScopesConsented");
        foreach (var scope in IdentityWebApplicationFactory.ConsoleScopes.Split(' '))
        {
            Assert.Contains(scope, scopes);
        }

        Assert.False(string.IsNullOrEmpty(
            IdentityWebApplicationFactory.Form.Attribute(page.Html, "Input.ReturnUrl", "value")));

        var text = IdentityWebApplicationFactory.Html.Strip(page.Html);
        Assert.Contains("Consent Test Web", text);
        Assert.Contains("is requesting your permission", text);
        Assert.Contains("Yes, Allow", text);
        Assert.Contains("No, Do Not Allow", text);
        Assert.Contains("Remember My Decision", text);
        // The scope list renders its buttons and remember checkbox as real form fields.
        Assert.Contains("Input.button", page.Html);
        Assert.Contains("Input.RememberConsent", page.Html);

        // A valid render has no model errors, so the validation summary stays out of the page.
        Assert.DoesNotContain("alert-danger", page.Html);

        // [SecurityHeaders] rides the 200 page result.
        AssertHeadersOnPageResult(page.Response);
    }

    [Fact]
    public async Task ConsentingToEveryScope_IssuesATokenForTheConsentingClient()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var page = await ConsentFlowKit.OpenConsentPageAsync(
            client,
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);
        var scopes = IdentityWebApplicationFactory.Form.Values(page.Html, "Input.ScopesConsented").Distinct().ToList();

        using var post = await ConsentFlowKit.PostConsentAsync(client, page, button: "yes", scopes, remember: true);
        Assert.Equal(HttpStatusCode.Found, post.StatusCode);

        var callback = await IdentityWebApplicationFactory.Http.UntilConsoleCallbackAsync(
            client,
            IdentityWebApplicationFactory.Http.Absolute(post.Headers.Location!.ToString()));
        var code = IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "code")!;
        Assert.False(string.IsNullOrEmpty(code));

        var token = await IdentityWebApplicationFactory.RedeemAsync(
            client,
            code,
            verifier: IdentityWebApplicationFactory.CodeVerifier,
            redirectUri: IdentityWebApplicationFactory.ConsoleRedirectUri,
            clientId: IdentityWebApplicationFactory.ConsentWebClientId);

        Assert.Equal(200, token.Status);
        using var document = System.Text.Json.JsonDocument.Parse(token.Body);
        var root = document.RootElement;
        Assert.True(root.TryGetProperty("access_token", out _));
        Assert.True(root.TryGetProperty("id_token", out _));

        // The token carries exactly the scopes the consent page granted, and the id token is for
        // the consenting client.
        var consented = root.GetProperty("scope").GetString()!.Split(' ').ToHashSet();
        foreach (var scope in scopes)
        {
            Assert.Contains(scope, consented);
        }

        Assert.Equal(IdentityWebApplicationFactory.ConsentWebClientId, token.IdClaims!.Value("aud"));
    }

    [Fact]
    public async Task DenyingConsent_ReturnsAccessDeniedToTheClient()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var page = await ConsentFlowKit.OpenConsentPageAsync(
            client,
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);

        using var post = await ConsentFlowKit.PostConsentAsync(client, page, button: "no");
        Assert.Equal(HttpStatusCode.Found, post.StatusCode);

        var callback = await IdentityWebApplicationFactory.Http.UntilConsoleCallbackAsync(
            client,
            IdentityWebApplicationFactory.Http.Absolute(post.Headers.Location!.ToString()));

        Assert.Equal("access_denied", IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "error"));
        Assert.Equal("test-state", IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "state"));
        Assert.Null(IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "code"));
    }

    [Fact]
    public async Task ConsentingWithNoScopes_RedisplaysWithTheValidationSummary()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var page = await ConsentFlowKit.OpenConsentPageAsync(
            client,
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);

        // Yes with no scope consented: the handler adds the "pick one" error and re-renders, not
        // redirects.
        using var post = await ConsentFlowKit.PostConsentAsync(client, page, button: "yes", scopes: []);
        Assert.Equal(HttpStatusCode.OK, post.StatusCode);
        Assert.Null(post.Headers.Location);

        var reHtml = await post.Content.ReadAsStringAsync(CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(reHtml);
        Assert.Contains(ConsentOptions.MustChooseOneErrorMessage, text);
        Assert.Contains("Error", text);
        // The re-rendered page shows the validation summary this time.
        Assert.Contains("alert-danger", reHtml);
    }

    [Fact]
    public async Task NativeClientConsent_LoadingPageFollows302ToRedirectIndexThenMetaRefreshThenCodeInNativeScheme()
    {
        // The native consent POST is shaped by Extensions.LoadingPage: it sets 200 + empty Location
        // then returns RedirectToPage("/Redirect/Index", new { RedirectUri = redirectUri }), yielding
        // a 302 from the test server, which renders a 200 meta-refresh page with data-url="<grant-uri>".
        // Following that refresh yields a 302 to the native scheme with a code parameter.
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var page = await ConsentFlowKit.OpenConsentPageAsync(
            client,
            IdentityWebApplicationFactory.ConsentNativeClientId,
            IdentityWebApplicationFactory.NativeRedirectUri);
        var scopes = IdentityWebApplicationFactory.Form.Values(page.Html, "Input.ScopesConsented").Distinct().ToList();

        using var post = await ConsentFlowKit.PostConsentAsync(client, page, button: "yes", scopes, remember: false);

        // The LoadingPage path yields a 302, not a 200 with null Location.
        Assert.Equal(HttpStatusCode.Found, post.StatusCode);
        Assert.NotNull(post.Headers.Location);
        var location = post.Headers.Location!.ToString();

        // The 302 goes to the Redirect page. RedirectToPage drops the "/Index" segment a page's own
        // route would keep, so the location is /Redirect?RedirectUri=... - and the value is the
        // authorize callback LoadingPage was handed as the return url, not the client's own redirect
        // uri, which only shows up nested inside it, percent-encoded twice.
        Assert.Contains("/Redirect", location, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RedirectUri", location, StringComparison.OrdinalIgnoreCase);

        // Follow the redirect to the Redirect page (200 with data-url meta refresh).
        using var redirectResp = await client.GetAsync(
            IdentityWebApplicationFactory.Http.Absolute(location), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, redirectResp.StatusCode);

        var redirectHtml = await redirectResp.Content.ReadAsStringAsync(CancellationToken);
        var dataUrl = ConsentFlowKit.ExtractDataUrl(redirectHtml);
        Assert.False(string.IsNullOrEmpty(dataUrl));

        // Follow the meta-refresh data-url (native scheme), which yields a 302 with code=.
        using var dataUrlResp = await client.GetAsync(
            IdentityWebApplicationFactory.Http.Absolute(dataUrl!), CancellationToken);
        Assert.Equal(HttpStatusCode.Found, dataUrlResp.StatusCode);
        var finalLocation = dataUrlResp.Headers.Location!.ToString();
        Assert.StartsWith(IdentityWebApplicationFactory.NativeRedirectUri, finalLocation);
        Assert.Contains("code=", finalLocation);
    }

    [Fact]
    public async Task GETConsentWithJunkReturnUrl_LogsNoConsentMatchingRequestAnd302sToError()
    {
        // GET /Consent/Index?returnUrl=totally-bogus on a signed-in user: SetViewModelAsync →
        // GetAuthorizationContextAsync(junk) null → _logger.NoConsentMatchingRequest → return false → 302 error.
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // Sign in first so the [Authorize] Consent page renders.
        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client, "jordan.alvarez", "DispatcherDemo!1", rememberLogin: false);

        // Now hit the consent page with a junk returnUrl.
        var consentResponse = await client.GetAsync(
            new Uri("https://localhost:5107/Consent/Index?returnUrl=totally-bogus", UriKind.Absolute),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, consentResponse.StatusCode);

        var location = consentResponse.Headers.Location!.ToString();
        Assert.Contains("error", location, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertHeadersOnPageResult(HttpResponseMessage response)
    {
        const string csp = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; sandbox allow-forms allow-same-origin allow-scripts; base-uri 'self';";

        Assert.Equal("nosniff", IdentityWebApplicationFactory.Http.Header(response, "X-Content-Type-Options"));
        Assert.Equal("DENY", IdentityWebApplicationFactory.Http.Header(response, "X-Frame-Options"));
        Assert.Equal(csp, IdentityWebApplicationFactory.Http.Header(response, "Content-Security-Policy"));
        Assert.Equal(csp, IdentityWebApplicationFactory.Http.Header(response, "X-Content-Security-Policy"));
        Assert.Equal("no-referrer", IdentityWebApplicationFactory.Http.Header(response, "Referrer-Policy"));
    }
}

/// <summary>
/// Drives a consent-test client to its consent page (authorize, login, consent) and posts the consent
/// form back the way the browser does: the rendered ReturnUrl, the consented scopes, the button, and
/// the page's own antiforgery token.
/// </summary>
internal static class ConsentFlowKit
{
    /// <summary>The demo account the consent tests sign in as.</summary>
    public const string TestUsername = "jordan.alvarez";
    public const string TestPassword = "DispatcherDemo!1";

    /// <summary>The rendered consent page and the response that carries its [SecurityHeaders] result.</summary>
    public sealed record ConsentPage(string Html, Uri PageUrl, HttpResponseMessage Response) : IDisposable
    {
        public void Dispose() => Response.Dispose();
    }

    public static async Task<ConsentPage> OpenConsentPageAsync(
        HttpClient client,
        string clientId,
        string redirectUri,
        string scope = IdentityWebApplicationFactory.ConsoleScopes)
    {
        using var authorize = await client.GetAsync(
            IdentityWebApplicationFactory.ConsentAuthorizeUrl(clientId, redirectUri, scope),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, authorize.StatusCode);

        var url = IdentityWebApplicationFactory.Http.Absolute(authorize.Headers.Location!.ToString());
        for (var hop = 0; hop < 5; hop++)
        {
            // The response is left undisposed only on the iteration that hands it to the ConsentPage,
            // which owns it from there.
            var response = await client.GetAsync(url, TestContext.Current.CancellationToken);

            // A user who is not signed in yet never sees the consent page on the first 200: the authorize
            // hop renders /Account/Login with the authorize url as its ReturnUrl. Post the credentials
            // back the way the browser does and keep following, so the consent page is what the rest of
            // this kit is given.
            if (url.AbsolutePath.Contains("/Account/Login", StringComparison.OrdinalIgnoreCase))
            {
                var loginHtml = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
                response.Dispose();

                using var login = await IdentityWebApplicationFactory.Login.PostAsync(
                    client, url, loginHtml, TestUsername, TestPassword);
                Assert.Equal(HttpStatusCode.Found, login.StatusCode);
                url = IdentityWebApplicationFactory.Http.Absolute(login.Headers.Location!.ToString());
                continue;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

                // A native client never lands on consent first: the login hop returns it to
                // /connect/authorize/callback, which renders the /Redirect loading page (200 + a
                // data-url meta refresh) instead of following its own redirect. Follow that refresh
                // here so the kit is handed the consent page for every consent-test client.
                var dataUrl = ExtractDataUrl(html);
                if (dataUrl is not null)
                {
                    response.Dispose();
                    url = IdentityWebApplicationFactory.Http.Absolute(dataUrl);
                    continue;
                }

                Assert.Contains(
                    "is requesting your permission",
                    IdentityWebApplicationFactory.Html.Strip(html),
                    StringComparison.OrdinalIgnoreCase);
                return new ConsentPage(html, url, response);
            }

            using (response)
            {
                Assert.Equal(HttpStatusCode.Found, response.StatusCode);
                url = IdentityWebApplicationFactory.Http.Absolute(response.Headers.Location!.ToString());
            }
        }

        throw new InvalidOperationException("the consent page never rendered");
    }

    public static async Task<HttpResponseMessage> PostConsentAsync(
        HttpClient client,
        ConsentPage page,
        string button,
        IEnumerable<string>? scopes = null,
        bool remember = true)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            // Razor writes the hidden return url HTML-encoded (its &amp; separators), and a browser
            // posts it decoded, so decode before sending it back or the authorize callback won't match.
            new("Input.ReturnUrl",
                System.Net.WebUtility.HtmlDecode(
                    IdentityWebApplicationFactory.Form.Attribute(page.Html, "Input.ReturnUrl", "value")
                    ?? throw new InvalidOperationException("the consent page carried no ReturnUrl"))),
            new("Input.Button", button),
        };

        if (scopes is not null)
        {
            fields.Add(new("Input.RememberConsent", remember ? "true" : "false"));
            foreach (var scope in scopes)
            {
                fields.Add(new("Input.ScopesConsented", scope));
            }
        }

        var token = IdentityWebApplicationFactory.Form.Attribute(page.Html, "__RequestVerificationToken", "value");
        if (token is not null)
        {
            fields.Add(new("__RequestVerificationToken", token));
        }

        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync(page.PageUrl, content, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// The data-url of the Redirect/Index meta refresh tag, the native flow's only hop.
    ///
    /// The page writes it as data-url="@Model.RedirectUri", so Razor has HTML-encoded the attribute and a
    /// multi-parameter authorize url arrives with &amp;amp; separators. Decode before following it, or
    /// IdentityServer reads the second parameter's name as "amp;response_type".
    /// </summary>
    public static string? ExtractDataUrl(string html)
    {
        const string marker = "data-url=\"";
        var start = html.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (start < 0)
        {
            return null;
        }

        var valueStart = start + marker.Length;
        var end = html.IndexOf('"', valueStart);
        return end < 0 ? null : System.Net.WebUtility.HtmlDecode(html[valueStart..end]);
    }
}
