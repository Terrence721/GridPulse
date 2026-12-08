using System.Net;
using GridPulse.Identity.Tests;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Tests for the Server Side Sessions page (/ServerSideSessions/Index).
///
/// The page is gated by the "admin" policy (RequireClaim(JwtClaimTypes.Name, "admin")),
/// which matches the username "admin" (Identity Admin). Sessions are revoked via
/// a POST with a hidden SessionId field. Filter and pagination links exercise
/// the QuerySessions call with various bind-property parameters.
/// </summary>
public sealed class ServerSideSessionsTests
{
    private const string AdminUsername = "admin";
    private const string AdminPassword = "IdentityAdmin!1";

    [Fact]
    public async Task ServerSideSessions_Admin_IsGrantedThePage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client, AdminUsername, AdminPassword, rememberLogin: false);

        using var response = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ServerSideSessions_Admin_PostRevokeSession_RedirectsBack()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // Sign in as admin first
        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client, AdminUsername, AdminPassword, rememberLogin: false);

        // Get the page to harvest a session row and its antiforgery token
        var html = await client.GetStringAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);

        // Extract the antiforgery token
        var token = IdentityWebApplicationFactory.Form.Attribute(html, "__RequestVerificationToken", "value");
        Assert.NotNull(token!);

        // Find a session row with a SessionId (there should be at least one from the test setup)
        // Look for the hidden SessionId input in a form
        var sessionId = IdentityWebApplicationFactory.Form.Attribute(html, "SessionId", "value");
        Assert.NotNull(sessionId);

        // POST the revoke form
        var fields = new List<KeyValuePair<string, string>>
        {
            new("clientId", IdentityWebApplicationFactory.ConsentWebClientId), // not used but harmless
            new("SessionId", sessionId!),
            new("__RequestVerificationToken", token),
        };
        using var content = new FormUrlEncodedContent(fields);
        using var revokeResponse = await client.PostAsync("/ServerSideSessions/Index", content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Found, revokeResponse.StatusCode);
        // RedirectToPage drops the /Index segment, landing on /ServerSideSessions
        Assert.Equal("/ServerSideSessions", revokeResponse.Headers.Location!.ToString());
    }

    [Fact]
    public async Task ServerSideSessions_Anonymous_IsRedirectedToLogin()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // The /ServerSideSessions folder is authorized with the "admin" policy,
        // so an anonymous visit bounces to the login page before the page itself runs.
        var response = await client.GetAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Contains("/Account/Login", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task ServerSideSessions_Admin_FilterByDisplayName_QueriesSessions()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client, AdminUsername, AdminPassword, rememberLogin: false);

        // Query with a DisplayNameFilter
        var response = await client.GetAsync("/ServerSideSessions/Index?DisplayNameFilter=jordan", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        // The filter should affect what's rendered — at minimum the page should not crash
        Assert.Contains("User Sessions", text);
    }

    [Fact]
    public async Task ServerSideSessions_Admin_SeesPagingSummaryForItsOwnSession()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client, AdminUsername, AdminPassword, rememberLogin: false);

        var html = await client.GetStringAsync("/ServerSideSessions/Index", TestContext.Current.CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);

        // The sign-in above is the only session in this host's in-memory store, so the
        // query reports a single page and renders no Prev/Next anchors at all.
        Assert.Contains("Total Results: 1", text);
        Assert.Contains("Page 1 of 1", text);
        Assert.DoesNotContain(">Prev<", text);
        Assert.DoesNotContain(">Next<", text);
    }

    [Fact]
    public async Task ServerSideSessions_Admin_PrevAndTokenQueryParams_AreBound()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        await IdentityWebApplicationFactory.Login.SignInOnlyAsync(
            client, AdminUsername, AdminPassword, rememberLogin: false);

        // prev=true binds IndexModel.Prev (RequestPriorResults) and token binds
        // IndexModel.Token (ResultsToken). With no token to page back from the query
        // comes back empty, which the view renders as "No User Sessions".
        var response = await client.GetAsync("/ServerSideSessions/Index?prev=true&token=abc", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        Assert.Contains("User Sessions", text);
        Assert.Contains("No User Sessions", text);
    }
}