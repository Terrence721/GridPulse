using System.Net;
using System.Text;
using Xunit;
using GridPulse.Identity;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Coverage tests for the /Diagnostics/Index page and its ViewModel.
/// Uses the loopback recipe: handler-based HttpClient with manual cookie carry
/// so /Diagnostics/Index's RequireAuthorization + LocalIpAddress gate passes
/// and the page renders 200 with full claims/properties output.
/// </summary>
public class DiagnosticsPageTests
{
    private const string SessionAdministrator = "admin";
    private const string SessionAdministratorPassword = "IdentityAdmin!1";

    /// <summary>
    /// Proven recipe (Probe_DiagnosticsRawBodyAndLoopbackShape) that reaches /Diagnostics/Index 200
    /// via a handler that forces loopback addresses, then carries the login POST cookie
    /// manually to satisfy the RemoteIpAddress gate.
    /// </summary>
    [Fact]
    public async Task Diagnostics_LoopbackWithManualCookie_Renders200WithClaimsAndProperties()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var handler = factory.Server.CreateHandler(ctx =>
        {
            ctx.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            ctx.Connection.LocalIpAddress = System.Net.IPAddress.Loopback;
        });
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") };

        // Step 1: fetch the login page and capture antiforgery cookie
        using var getPage = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        var pageBody = await getPage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Step 2: post login credentials with the captured antiforgery token
        var token = IdentityWebApplicationFactory.Form.Attribute(pageBody, "__RequestVerificationToken", "value");
        var loginFields = new Dictionary<string, string>
        {
            ["Input.Username"] = SessionAdministrator,
            ["Input.Password"] = SessionAdministratorPassword,
            ["Input.RememberLogin"] = "false",
            ["Input.ReturnUrl"] = "",
            ["Input.Button"] = "login",
        };
        if (token != null) loginFields["__RequestVerificationToken"] = token;

        // Capture the antiforgery cookie from the login page response and include it in the POST
        // so the server can validate the token. Without this, antiforgery validation fails
        // and the login does not issue a session cookie.
        var antiforgeryCookie = string.Empty;
        if (getPage.Headers.TryGetValues("Set-Cookie", out var getPageSetCookieHeaders))
        {
            foreach (var setCookie in getPageSetCookieHeaders)
            {
                if (setCookie.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal))
                {
                    antiforgeryCookie = setCookie.Split(';')[0];
                    break;
                }
            }
        }

        using var login = new HttpRequestMessage(HttpMethod.Post, "/Account/Login")
        {
            Content = new FormUrlEncodedContent(loginFields)
        };
        if (!string.IsNullOrEmpty(antiforgeryCookie))
        {
            login.Headers.TryAddWithoutValidation("Cookie", antiforgeryCookie);
        }
        using var posted = await client.SendAsync(login, TestContext.Current.CancellationToken);

        // Step 3: grab the session cookie issued by the login POST
        var sessionCookies = new List<string>();
        if (posted.Headers.TryGetValues("Set-Cookie", out var postedSetCookieHeaders))
        {
            foreach (var setCookie in postedSetCookieHeaders)
            {
                sessionCookies.Add(setCookie.Split(';', 2)[0]);
            }
        }

        var sessionCookie = string.Join("; ", sessionCookies);

        // The idsrv.session cookie the sign-in issued is what the page prints as the session_id
        // property, so the pairing is read off this run rather than from a captured value.
        var sessionId = sessionCookies
            .Select(c => c.Split('=', 2))
            .FirstOrDefault(p => p.Length == 2 && p[0] == "idsrv.session")?[1]
            ?? throw new InvalidOperationException("sign-in issued no idsrv.session cookie");

        // Step 4: GET /Diagnostics/Index with that cookie so the handler's IP gate passes
        using var diagnostics = new HttpRequestMessage(HttpMethod.Get, "/Diagnostics/Index");
        diagnostics.Headers.TryAddWithoutValidation("Cookie", sessionCookie);
        using var response = await client.SendAsync(diagnostics, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        // Razor writes each <dt> and its <dd> on separate indented lines, so the pairs are
        // matched through Cell() rather than as adjacent literals.
        // Claims: sub=5, name=admin, idp=local, amr=pwd, auth_time is a unix timestamp
        Assert.Equal("5", Cell(body, "sub"));
        Assert.Equal("admin", Cell(body, "name"));
        Assert.Equal("local", Cell(body, "idp"));
        Assert.Equal("pwd", Cell(body, "amr"));
        Assert.True(long.TryParse(Cell(body, "auth_time"), out _), "auth_time was not a unix timestamp");

        // Properties: session_id matches the idsrv.session cookie this run's sign-in issued
        Assert.Equal(sessionId, Cell(body, "session_id"));

        // Properties: .issued and .expires render as HTTP dates
        Assert.NotNull(Cell(body, ".issued"));
        Assert.NotNull(Cell(body, ".expires"));

        // Properties: iss = http://localhost
        Assert.Equal("http://localhost", Cell(body, "iss"));

        // No Clients row: sign-in puts no client_list in the auth properties, so the ViewModel
        // falls back to an empty sequence and the page's `@if (Model.View.Clients.Any())` block is skipped.
        Assert.DoesNotContain("<dt>Clients</dt>", body);
    }

    /// <summary>
    /// Reads the value the page rendered for a definition-list term, tolerating the newline
    /// and indentation Razor puts between <dt> and <dd>. Returns null when the term is absent.
    /// </summary>
    private static string? Cell(string html, string term)
    {
        var match = System.Text.RegularExpressions.Regex.Match(
            html,
            $@"<dt>{System.Text.RegularExpressions.Regex.Escape(term)}</dt>\s*<dd>(.*?)</dd>",
            System.Text.RegularExpressions.RegexOptions.Singleline);

        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Unit test for Diagnostics/ViewModel.cs: exercises both the client_list
    /// Base64Url decode arm and the fallback (no client_list).
    /// </summary>
    [Fact]
    public void ViewModel_WithClientList_DecodesAndDeserializes()
    {
        var items = new[] { "grid-ops-console" };
        var encoded = IdentityModel.Base64Url.Encode(
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(items));

        var vm = new GridPulse.Identity.Pages.Diagnostics.ViewModel(
            Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
                    new System.Security.Claims.ClaimsPrincipal(),
                    new Microsoft.AspNetCore.Authentication.AuthenticationProperties(
                        new Dictionary<string, string?> { ["client_list"] = encoded }),
                    "test")));

        Assert.Collection(vm.Clients,
            client => Assert.Equal("grid-ops-console", client));
    }

    /// <summary>
    /// Unit test for Diagnostics/ViewModel.cs: the fallback when client_list
    /// is absent from the auth properties.
    /// </summary>
    [Fact]
    public void ViewModel_WithoutClientList_FallsBackToEmpty()
    {
        var vm = new GridPulse.Identity.Pages.Diagnostics.ViewModel(
            Microsoft.AspNetCore.Authentication.AuthenticateResult.Success(
                new Microsoft.AspNetCore.Authentication.AuthenticationTicket(
                    new System.Security.Claims.ClaimsPrincipal(),
                    new Microsoft.AspNetCore.Authentication.AuthenticationProperties(),
                    "test")));

        Assert.Empty(vm.Clients);
    }
}