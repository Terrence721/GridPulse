using System.Net;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The two utility pages the consent flow bounces around: /Redirect/Index (the meta-refresh trampoline
/// native clients follow) and /Grants/Index (list and revoke the user's app permissions).
/// </summary>
public sealed class GrantsAndRedirectTests
{
    private static readonly CancellationToken CancellationToken = TestContext.Current.CancellationToken;

    [Fact]
    public async Task RedirectPage_RendersALocalTargetAsAMetaRefresh()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // No sign-in required, and / is a local url the page will happily refresh into.
        using var response = await client.GetAsync("/Redirect/Index?redirectUri=/", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync(CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        Assert.Contains("You are now being returned to the application", text);
        Assert.Contains("you may close this tab", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("/", ConsentFlowKit.ExtractDataUrl(html));

        // Redirect/Index carries no [SecurityHeaders] and the refresh target is the only link on it,
        // so none of the headers ride this 200.
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "X-Frame-Options"));
    }

    [Fact]
    public async Task RedirectPage_RejectsAnExternalTargetWithNoSecurityHeaders()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync(
            "/Redirect/Index?redirectUri=" + Uri.EscapeDataString("https://example.com/x"),
            CancellationToken);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        // RedirectToPage("/Home/Error/Index") emits the conventional path (/Home/Error), so assert on
        // the page it lands on rather than the exact string the result writes.
        Assert.Contains("error", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);

        // The 302 is a RedirectToPageResult, not the PageResult [SecurityHeaders] acts on.
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "X-Frame-Options"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Content-Security-Policy"));
    }

    [Fact]
    public async Task RedirectPage_WithNoTargetAtAll_GoestoTheErrorPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/Redirect/Index", CancellationToken);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Contains("error", response.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GrantsPage_ListsAConsentedClientAndRevokesIt()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client,
            "jordan.alvarez",
            "DispatcherDemo!1");

        // Consenting and redeeming the code is what records the user grant the page lists.
        using var page = await ConsentFlowKit.OpenConsentPageAsync(
            client,
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);
        var scopes = IdentityWebApplicationFactory.Form.Values(page.Html, "Input.ScopesConsented").Distinct().ToList();

        using var post = await ConsentFlowKit.PostConsentAsync(
            client,
            page,
            button: "yes",
            scopes: scopes);
        Assert.Equal(HttpStatusCode.Found, post.StatusCode);

        var callback = await IdentityWebApplicationFactory.Http.UntilConsoleCallbackAsync(
            client,
            IdentityWebApplicationFactory.Http.Absolute(post.Headers.Location!.ToString()));
        var code = IdentityWebApplicationFactory.Http.QueryValue(callback.ToString(), "code")
            ?? throw new InvalidOperationException("no authorization code at the callback");

        var token = await IdentityWebApplicationFactory.RedeemAsync(
            client,
            code,
            verifier: IdentityWebApplicationFactory.CodeVerifier,
            redirectUri: IdentityWebApplicationFactory.ConsoleRedirectUri,
            clientId: IdentityWebApplicationFactory.ConsentWebClientId);
        Assert.Equal(200, token.Status);

        using var grants = await client.GetAsync("/Grants/Index", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, grants.StatusCode);

        const string csp = "default-src 'self'; object-src 'none'; frame-ancestors 'none'; sandbox allow-forms allow-same-origin allow-scripts; base-uri 'self';";
        Assert.Equal("nosniff", IdentityWebApplicationFactory.Http.Header(grants, "X-Content-Type-Options"));
        Assert.Equal("DENY", IdentityWebApplicationFactory.Http.Header(grants, "X-Frame-Options"));
        Assert.Equal(csp, IdentityWebApplicationFactory.Http.Header(grants, "Content-Security-Policy"));
        Assert.Equal(csp, IdentityWebApplicationFactory.Http.Header(grants, "X-Content-Security-Policy"));
        Assert.Equal("no-referrer", IdentityWebApplicationFactory.Http.Header(grants, "Referrer-Policy"));

        var html = await grants.Content.ReadAsStringAsync(CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        Assert.Contains("Client Application Permissions", text);
        Assert.Contains("Consent Test Web", text);
        Assert.Contains("Revoke Access", text);
        Assert.Contains("Created:", text);
        Assert.DoesNotContain("You have not given access to any applications", text);

        // The revoke form is the card's own: a hidden clientId and the page's antiforgery token.
        Assert.Equal(
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.Form.Attribute(html, "clientId", "value"));

        using var revoke = await RevokeGrantsAsync(client, html, IdentityWebApplicationFactory.ConsentWebClientId);
        Assert.Equal(HttpStatusCode.Found, revoke.StatusCode);
        // RedirectToPage("/Grants/Index") writes the page's route without the "/Index" segment, so the
        // revoke lands on /Grants - the same shape the two Redirect 302s above assert on.
        Assert.Equal("/Grants", revoke.Headers.Location!.ToString());
        // Again a RedirectToPageResult: no [SecurityHeaders] on the redirect.
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(revoke, "X-Frame-Options"));

        using var after = await client.GetAsync("/Grants/Index", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        var afterHtml = await after.Content.ReadAsStringAsync(CancellationToken);
        Assert.Contains("You have not given access to any applications", IdentityWebApplicationFactory.Html.Strip(afterHtml));
    }

    private static async Task<HttpResponseMessage> RevokeGrantsAsync(HttpClient client, string pageHtml, string clientId)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("clientId", clientId),
        };

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        if (token is not null)
        {
            fields.Add(new("__RequestVerificationToken", token));
        }

        using var content = new FormUrlEncodedContent(fields);
        return await client.PostAsync("/Grants/Index", content, CancellationToken);
    }
}
