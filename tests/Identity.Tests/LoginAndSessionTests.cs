using System.Net;
using GridPulse.Identity;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The interactive half of Identity: the login form, the two branches a submit can take, the sign-out round
/// trip, and the Razor pages the pipeline gates behind authentication or behind the "admin" policy. Every
/// status here was read back off a built host, including the two that read backwards at first glance:
/// /diagnostics is 302 while anonymous because MapRazorPages().RequireAuthorization() gates it before the
/// handler runs, and 404 once signed in because the handler returns NotFoundResult.
/// </summary>
public sealed class LoginAndSessionTests
{
    private const string Dispatcher = "jordan.alvarez";
    private const string DispatcherPassword = "DispatcherDemo!1";

    /// <summary>
    /// The only identity that clears the "admin" policy. That account's own name claim is "Identity Admin",
    /// so the claim that clears RequireClaim(name, "admin") is the one the sign-in handler put in the cookie
    /// - the username - not anything TestUsers.cs declared. Which is why casey.brennan, whose role claim is
    /// "admin", does not pass it either.
    /// </summary>
    private const string SessionAdministrator = "admin";
    private const string SessionAdministratorPassword = "IdentityAdmin!1";

    private const string ConsoleAdministrator = "casey.brennan";
    private const string ConsoleAdministratorPassword = "ConsoleAdminDemo!1";

    // ---------------------------------------------------------------- login form

    [Fact]
    public async Task Login_GetServesTheFormAnonymously()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);

        // The field names the page model binds, and the antiforgery token the post has to carry.
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "Input.Username", "name"));
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "Input.Password", "name"));
        Assert.NotNull(IdentityWebApplicationFactory.Form.Attribute(html, "__RequestVerificationToken", "value"));
    }

    [Fact]
    public async Task Login_ValidCredentialsWithoutReturnUrl_SignsInAndGoesHome()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, Dispatcher, DispatcherPassword);

        // The cookie was issued by the default IdentityServer scheme: a page behind
        // MapRazorPages().RequireAuthorization() now serves instead of redirecting.
        using var grants = await client.GetAsync("/Grants/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, grants.StatusCode);
    }

    [Fact]
    public async Task Login_WrongPassword_RendersTheFormAgainWithTheCredentialsErrorAndNoCookie()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await IdentityWebApplicationFactory.Login.PageAsync(client);
        using var response = await IdentityWebApplicationFactory.Login.PostAsync(
            client, new Uri("/Account/Login", UriKind.Relative), page, Dispatcher, "not-the-password");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(response.Headers.Location);

        var text = IdentityWebApplicationFactory.Html.Strip(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("Invalid username or password", text, StringComparison.OrdinalIgnoreCase);

        // Reaching the form again is not a sign-in: no cookie was issued, so the gated page still redirects.
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Set-Cookie"));
        using var grants = await client.GetAsync("/Grants/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, grants.StatusCode);
    }

    [Fact]
    public async Task Login_CancelButton_SkipsCredentialValidationAndGoesHomeUnauthenticated()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await IdentityWebApplicationFactory.Login.PageAsync(client);

        // Input.Button is the branch selector: anything but "login" returns before ValidateCredentials,
        // so the correct password in the form is not what makes this one redirect.
        using var response = await IdentityWebApplicationFactory.Login.PostAsync(
            client, new Uri("/Account/Login", UriKind.Relative), page, Dispatcher, DispatcherPassword, button: "cancel");

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/", response.Headers.Location?.ToString());
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "Set-Cookie"));

        using var grants = await client.GetAsync("/Grants/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, grants.StatusCode);
    }

    [Fact]
    public async Task Login_ReturnUrlPointingOffBox_IsRejectedAndDoesNotEchoTheTarget()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        var page = await IdentityWebApplicationFactory.Login.PageAsync(client);
        using var response = await IdentityWebApplicationFactory.Login.PostAsync(
            client, new Uri("/Account/Login", UriKind.Relative), page, Dispatcher, DispatcherPassword,
            returnUrl: "http://evil.example.test/land");

        // The page model throws ArgumentException("invalid return URL") instead of redirecting off-box;
        // Development turns that into the developer exception page. Either way there is no Location.
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Null(response.Headers.Location);

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("evil.example.test", body, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- sign out

    [Fact]
    public async Task Logout_WhileSignedIn_ShowsThePromptThenSignsOutToTheLoggedOutPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, Dispatcher, DispatcherPassword);

        using var prompt = await client.GetAsync("/Account/Logout", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, prompt.StatusCode);
        Assert.Null(prompt.Headers.Location);

        using var signOut = await IdentityWebApplicationFactory.Login.SignOutAsync(client);
        Assert.Equal(HttpStatusCode.Found, signOut.StatusCode);
        Assert.Equal("/Account/Logout/LoggedOut", signOut.Headers.Location?.ToString());

        var resume = IdentityWebApplicationFactory.Http.Absolute(signOut.Headers.Location!.ToString());
        using var loggedOut = await client.GetAsync(resume, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, loggedOut.StatusCode);

        // The sign-out cleared the session: the gated page redirects again.
        using var grants = await client.GetAsync("/Grants/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, grants.StatusCode);
    }

    [Fact]
    public async Task Logout_FormPostedWithoutItsAntiforgeryToken_IsRejected()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, Dispatcher, DispatcherPassword);
        await client.GetAsync("/Account/Logout", TestContext.Current.CancellationToken);

        using var response = await client.PostAsync("/Account/Logout", new FormUrlEncodedContent([]), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Logout_Anonymous_SkipsThePromptAndRedirectsToTheLoggedOutPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/Account/Logout", TestContext.Current.CancellationToken);
        var location = response.Headers.Location?.ToString();

        // With nobody to prompt, OnGet falls through to OnPost, which redirects to the logged-out page.
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.NotNull(location);

        using var loggedOut = await client.GetAsync(
            IdentityWebApplicationFactory.Http.Absolute(location), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, loggedOut.StatusCode);
    }

    [Fact]
    public async Task EndSession_RedirectsAnonymousUsersToTheLogoutPage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/connect/endsession", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(
            "/Account/Logout",
            IdentityWebApplicationFactory.Http.Absolute(response.Headers.Location!.ToString()).AbsolutePath);
    }

    // ---------------------------------------------------------------- page gating

    [Theory]
    [InlineData("/Grants/Index")]
    [InlineData("/ServerSideSessions/Index")]
    [InlineData("/diagnostics")]
    public async Task RazorPages_Anonymous_RedirectToLoginCarryingTheRequestedPath(string path)
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
        var location = IdentityWebApplicationFactory.Http.Absolute(response.Headers.Location!.ToString());

        // MapRazorPages().RequireAuthorization(): the handler never runs, and the default scheme's
        // login page is sent as a redirect (no WWW-Authenticate on the wire).
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/Account/Login", location.AbsolutePath);
        Assert.Equal(path, IdentityWebApplicationFactory.Http.QueryValue(location.ToString(), "ReturnUrl"));
        Assert.False(IdentityWebApplicationFactory.Http.HasHeader(response, "WWW-Authenticate"));
    }

    [Fact]
    public async Task ServerSideSessions_Dispatcher_IsSentToAccessDeniedByTheAdminPolicy()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // jordan.alvarez is authenticated (so /Grants/Index serves) but its cookie name is not "admin".
        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, Dispatcher, DispatcherPassword);
        using var grants = await client.GetAsync("/Grants/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, grants.StatusCode);

        using var response = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);
        var location = IdentityWebApplicationFactory.Http.Absolute(response.Headers.Location!.ToString());

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("/Account/AccessDenied", location.AbsolutePath);
        Assert.Equal("/ServerSideSessions/Index", IdentityWebApplicationFactory.Http.QueryValue(location.ToString(), "ReturnUrl"));
    }

    [Fact]
    public async Task ServerSideSessions_CookieNameAdmin_IsGrantedThePage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, SessionAdministrator, SessionAdministratorPassword);

        using var response = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ServerSideSessions_RoleClaimAdmin_IsStillDeniedBecauseThePolicyReadsTheCookieName()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // casey.brennan carries role=admin, which the tokens release; the policy reads JwtClaimTypes.Name
        // off the login cookie, where the value is the username. This is the distinction TestUsers.cs
        // documents, asserted from the wire rather than from the policy's name.
        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, ConsoleAdministrator, ConsoleAdministratorPassword);

        using var response = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(
            "/Account/AccessDenied",
            IdentityWebApplicationFactory.Http.Absolute(response.Headers.Location!.ToString()).AbsolutePath);
    }

    [Fact]
    public async Task ServerSideSessions_AfterSignOut_IsRedirectedToLoginRatherThanAccessDenied()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, Dispatcher, DispatcherPassword);
        using var whileSignedIn = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);
        Assert.Equal(
            "/Account/AccessDenied",
            IdentityWebApplicationFactory.Http.Absolute(whileSignedIn.Headers.Location!.ToString()).AbsolutePath);

        using var signOut = await IdentityWebApplicationFactory.Login.SignOutAsync(client);
        Assert.Equal(HttpStatusCode.Found, signOut.StatusCode);

        using var afterSignOut = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);

        // Anonymous now, so both requirements are unmet and the answer is the login page, not the refusal.
        Assert.Equal(HttpStatusCode.Found, afterSignOut.StatusCode);
        Assert.Equal(
            "/Account/Login",
            IdentityWebApplicationFactory.Http.Absolute(afterSignOut.Headers.Location!.ToString()).AbsolutePath);
    }

    [Fact]
    public async Task Diagnostics_WhileSignedIn_IsNotFoundBecauseTheHandlerIsDisabled()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(client, SessionAdministrator, SessionAdministratorPassword);

        foreach (var path in new[] { "/diagnostics", "/Diagnostics/Index" })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task HomeAndErrorPages_AreReachableAnonymously()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // Index and Home/Error are [AllowAnonymous], so the gate on MapRazorPages() is per page, not global.
        using var home = await client.GetAsync("/", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);

        using var error = await client.GetAsync("/home/error", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, error.StatusCode);
    }

    [Fact]
    public void TestUsers_CarryThePersonasTheSignInTestsUse()
    {
        // The credential pairs above are the ones the flows sign in with. Pinning them here means a changed
        // demo password fails as this assertion rather than as an unexplained redirect in a flow test.
        Assert.Contains(TestUsers.Users, u => u.SubjectId == "1" && u.Username == Dispatcher && u.Password == DispatcherPassword);
        Assert.Contains(TestUsers.Users, u => u.Username == ConsoleAdministrator && u.Password == ConsoleAdministratorPassword);

        var sessionAdministrator = Assert.Single(TestUsers.Users, u => u.SubjectId == "5");
        Assert.Equal(SessionAdministrator, sessionAdministrator.Username);
        Assert.Equal(SessionAdministratorPassword, sessionAdministrator.Password);

        // Its declared name claim is "Identity Admin", not "admin" - yet it is the only account that clears
        // RequireClaim(name, "admin"). The claim that clears it is the one the sign-in handler put in the
        // cookie, whose value is the username.
        Assert.DoesNotContain(sessionAdministrator.Claims, c => c.Type == "name" && c.Value == "admin");
        Assert.Contains(sessionAdministrator.Claims, c => c.Value == "Identity Admin");
        Assert.DoesNotContain(sessionAdministrator.Claims, c => c.Type == "role");
    }
}
