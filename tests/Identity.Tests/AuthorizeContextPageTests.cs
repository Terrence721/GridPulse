using System.Net;
using System.Text;
using Xunit;
using GridPulse.Identity;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Coverage tests for the arms on /Account/Login and /Account/Create that only run when
/// GetAuthorizationContextAsync(returnUrl) resolves non-null - the native-client LoadingPage
/// returns, the web-client Redirect(Input.ReturnUrl) returns, the remember-me expiration, and
/// the duplicate-username validation error. Each test posts the page's own ReturnUrl, taken
/// from the consent-test clients the factory registers, so the interaction context exists.
/// </summary>
public class AuthorizeContextPageTests
{
    private const string SessionAdministrator = "admin";
    private const string SessionAdministratorPassword = "IdentityAdmin!1";

    /// <summary>
    /// Native-client LoadingPage: when a native client's authorize request carries a returnUrl
    /// pointing to /connect/authorize, the login page posts back and the OnGet/OnPost
    /// exercise the native branch (LoadingPage returns 302 to /Redirect?RedirectUri=...).
    /// Reaches Login 127-132 and 80-81/84 via ConsentAuthorizeUrl with native client.
    /// </summary>
    [Fact]
    public async Task Login_NativeClientAuthorizeContext_LoadsLoadingPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // Step 1: GET login page with returnUrl for native client
        string nativeReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentNativeClientId,
            IdentityWebApplicationFactory.NativeRedirectUri);

        using var getPage = await client.GetAsync(
            $"/Account/Login?returnUrl={Uri.EscapeDataString(nativeReturnUrl)}",
            TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Step 2: Post login credentials with antiforgery token
        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var loginFields = new Dictionary<string, string>
        {
            ["Input.Username"] = SessionAdministrator,
            ["Input.Password"] = SessionAdministratorPassword,
            ["Input.RememberLogin"] = "false",
            ["Input.ReturnUrl"] = nativeReturnUrl,
            ["Input.Button"] = "login",
        };
        if (token != null) loginFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(loginFields);
        using var posted = await client.PostAsync("/Account/Login", form, TestContext.Current.CancellationToken);

        // Native client LoadingPage returns 302 pointing to /Redirect
        Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        Assert.NotNull(posted.Headers.Location);
        Assert.Contains("/Redirect", posted.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// DenyAuthorizationAsync + Redirect(Input.ReturnUrl ?? "~/") on Login (lines 69-87):
    /// with a context-bearing returnUrl and button:"cancel" the page redirects to the
    /// authorize url itself. That exact Location is what separates this arm from the
    /// no-context arm, which LoginAndSessionTests already pins at Redirect("~/"):
    /// the cancel branch only reaches Input.ReturnUrl when GetAuthorizationContextAsync
    /// returned non-null.
    /// </summary>
    [Fact]
    public async Task Login_CancelWithContext_RedirectsToTheAuthorizeReturnUrl()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        string webReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);

        using var getPage = await client.GetAsync(
            $"/Account/Login?returnUrl={Uri.EscapeDataString(webReturnUrl)}",
            TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var loginFields = new Dictionary<string, string>
        {
            ["Input.Username"] = SessionAdministrator,
            ["Input.Password"] = SessionAdministratorPassword,
            ["Input.RememberLogin"] = "false",
            ["Input.ReturnUrl"] = webReturnUrl,
            ["Input.Button"] = "cancel",
        };
        if (token != null) loginFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(loginFields);
        using var posted = await client.PostAsync("/Account/Login", form, TestContext.Current.CancellationToken);

        // The cancel arm ran with a live context, so the redirect carries the authorize url,
        // not the home page. Assert the Location contains the expected authorize URL prefix.
        Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        var location = posted.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.Contains(webReturnUrl, location, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The cancel branch's native arm (Login 80-84): a native client's context makes the
    /// cancel return through LoadingPage instead of Redirect, so the response is the 302 to
    /// /Redirect?RedirectUri=... rather than the authorize url. Pairs with the web-client
    /// cancel test above, which covers the Redirect(Input.ReturnUrl) side of the same if.
    /// </summary>
    [Fact]
    public async Task Login_CancelWithNativeContext_UsesLoadingPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        string nativeReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentNativeClientId,
            IdentityWebApplicationFactory.NativeRedirectUri);

        using var getPage = await client.GetAsync(
            $"/Account/Login?returnUrl={Uri.EscapeDataString(nativeReturnUrl)}",
            TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var loginFields = new Dictionary<string, string>
        {
            ["Input.Username"] = SessionAdministrator,
            ["Input.Password"] = SessionAdministratorPassword,
            ["Input.RememberLogin"] = "false",
            ["Input.ReturnUrl"] = nativeReturnUrl,
            ["Input.Button"] = "cancel",
        };
        if (token != null) loginFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(loginFields);
        using var posted = await client.PostAsync("/Account/Login", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        var location = posted.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.Contains("/Redirect", location, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RedirectUri", location, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// LoginOptions.AllowRememberLogin && Input.RememberLogin (Login 108-112): the branch is the
    /// only place the login cookie is given IsPersistent/ExpiresUtc, so the same post with the
    /// box unchecked is run as the control. Read back as an expires attribute on the idsrv
    /// cookie when remembered and no expires attribute when not. Asserting only that an idsrv
    /// cookie exists would pass with the branch deleted, because the session cookie is always
    /// issued on sign-in.
    /// </summary>
    [Fact]
    public async Task Login_RememberLoginWithAuthorizeContext_IssuesAPersistentAuthCookie_WhereTheUnrememberedPostDoesNot()
    {
        using var factory = new IdentityWebApplicationFactory();

        string webReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);

        using var remembered = await SignInAsync(factory, webReturnUrl, rememberLogin: true);
        using var unremembered = await SignInAsync(factory, webReturnUrl, rememberLogin: false);

        var rememberedCookie = AuthCookie(remembered);
        var unrememberedCookie = AuthCookie(unremembered);

        Assert.NotNull(rememberedCookie);
        Assert.NotNull(unrememberedCookie);

        Assert.Contains("expires", rememberedCookie!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("expires", unrememberedCookie!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Duplicate-username Create POST for Create 92-95 + 138:
    /// posting a duplicate username should add a ModelState error and re-present the form.
    /// </summary>
    [Fact]
    public async Task Create_PostDuplicateUsername_ReturnsFormWithError()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var getPage = await client.GetAsync("/Account/Create", TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var createFields = new Dictionary<string, string>
        {
            ["Input.Username"] = "admin", // duplicate user
            ["Input.Password"] = "Password123!",
            ["Input.Button"] = "create",
        };
        if (token != null) createFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(createFields);
        using var posted = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        var body = await posted.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(body.Contains("Invalid username"),
            "Duplicate username should add ModelState error 'Invalid username'");
    }

    /// <summary>
    /// Create with authorize context: native-client LoadingPage arms (Create 76-77/80 and 109-112/115),
    /// driven by returnUrl = ConsentAuthorizeUrl(ConsentNativeClientId, NativeRedirectUri).
    /// </summary>
    [Fact]
    public async Task Create_NativeClientAuthorizeContext_LoadsLoadingPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        string nativeReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentNativeClientId,
            IdentityWebApplicationFactory.NativeRedirectUri);

        using var getPage = await client.GetAsync(
            $"/Account/Create?returnUrl={Uri.EscapeDataString(nativeReturnUrl)}",
            TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var createFields = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser_native",
            ["Input.Password"] = "Password123!",
            ["Input.Button"] = "create",
            ["Input.ReturnUrl"] = nativeReturnUrl,
        };
        if (token != null) createFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(createFields);
        using var posted = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        // Native branch with authorize context should render LoadingPage (302 to /Redirect)
        Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        Assert.NotNull(posted.Headers.Location);
        Assert.Contains("/Redirect", posted.Headers.Location!.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// DenyAuthorizationAsync + Redirect(Input.ReturnUrl ?? "~/") on Create (lines 68-83):
    /// with a context-bearing returnUrl and button:"cancel" the page redirects to the
    /// authorize url itself. CreatePageTests already pins the no-context cancel arm at
    /// Redirect("~/"), so this asserts the arm only a live authorization context can take.
    /// </summary>
    [Fact]
    public async Task Create_CancelWithContext_RedirectsToTheAuthorizeReturnUrl()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        string webReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentWebClientId,
            IdentityWebApplicationFactory.ConsoleRedirectUri);

        using var getPage = await client.GetAsync(
            $"/Account/Create?returnUrl={Uri.EscapeDataString(webReturnUrl)}",
            TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var createFields = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser_cancel",
            ["Input.Password"] = "Password123!",
            ["Input.Button"] = "cancel",
            ["Input.ReturnUrl"] = webReturnUrl,
        };
        if (token != null) createFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(createFields);
        using var posted = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        var location = posted.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.Contains(webReturnUrl, location, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The cancel branch's native arm (Create 76-80): a native client's context makes the
    /// cancel return through LoadingPage instead of Redirect, yielding the 302 to
    /// /Redirect?RedirectUri=... for the same form post that the web-client test above
    /// answers with the authorize url.
    /// </summary>
    [Fact]
    public async Task Create_CancelWithNativeContext_UsesLoadingPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        string nativeReturnUrl = IdentityWebApplicationFactory.ConsentAuthorizeUrl(
            IdentityWebApplicationFactory.ConsentNativeClientId,
            IdentityWebApplicationFactory.NativeRedirectUri);

        using var getPage = await client.GetAsync(
            $"/Account/Create?returnUrl={Uri.EscapeDataString(nativeReturnUrl)}",
            TestContext.Current.CancellationToken);
        var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
        var createFields = new Dictionary<string, string>
        {
            ["Input.Username"] = "newuser_native_cancel",
            ["Input.Password"] = "Password123!",
            ["Input.Button"] = "cancel",
            ["Input.ReturnUrl"] = nativeReturnUrl,
        };
        if (token != null) createFields["__RequestVerificationToken"] = token;

        using var form = new FormUrlEncodedContent(createFields);
        using var posted = await client.PostAsync("/Account/Create", form, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, posted.StatusCode);
        var location = posted.Headers.Location?.ToString();
        Assert.NotNull(location);
        Assert.Contains("/Redirect", location, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("RedirectUri", location, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Posts /Account/Login the way the browser does (the page's own antiforgery token and its own
    /// ReturnUrl) and returns the response that carries the sign-in cookie, so a test can read the
    /// cookie attributes the handler's AuthenticationProperties produced.
    /// </summary>
    private static async Task<HttpResponseMessage> SignInAsync(
        IdentityWebApplicationFactory factory,
        string returnUrl,
        bool rememberLogin)
    {
        var client = factory.NewClient();
        try
        {
            using var getPage = await client.GetAsync(
                $"/Account/Login?returnUrl={Uri.EscapeDataString(returnUrl)}",
                TestContext.Current.CancellationToken);
            var pageHtml = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            var token = IdentityWebApplicationFactory.Form.Attribute(pageHtml, "__RequestVerificationToken", "value");
            var loginFields = new Dictionary<string, string>
            {
                ["Input.Username"] = SessionAdministrator,
                ["Input.Password"] = SessionAdministratorPassword,
                ["Input.RememberLogin"] = rememberLogin ? "true" : "false",
                ["Input.ReturnUrl"] = returnUrl,
                ["Input.Button"] = "login",
            };
            if (token != null) loginFields["__RequestVerificationToken"] = token;

            using var form = new FormUrlEncodedContent(loginFields);
            var posted = await client.PostAsync("/Account/Login", form, TestContext.Current.CancellationToken);

            // The client is only needed to send the request; the response carries what the test reads.
            client.Dispose();
            return posted;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The full Set-Cookie line for the idsrv authentication cookie, attributes included.
    ///
    /// Matched on the name exactly rather than by prefix: Duende also issues idsrv.session for
    /// the server-side session store, and that one is not the cookie SignInAsync(isuser, props)
    /// writes the expiration into.
    /// </summary>
    private static string? AuthCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookieHeaders))
        {
            return null;
        }

        foreach (var setCookie in setCookieHeaders)
        {
            var name = setCookie.Split('=', 2)[0];
            if (name == "idsrv")
            {
                return setCookie;
            }
        }

        return null;
    }
}