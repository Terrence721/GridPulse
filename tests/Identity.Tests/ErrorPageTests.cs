using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;

namespace GridPulse.Identity.Tests;

/// <summary>
/// Tests for the Home Error Razor Page (/Home/Error/Index).
///
/// The Error page renders when an errorId is harvested from the identity server's
/// /connect/authorize error response. In Production, the message.ErrorDescription
/// is nullified; in Development it passes through.
/// </summary>
public sealed class ErrorPageTests
{
    [Fact]
    public async Task ErrorPage_WithDevelopmentErrorId_RendersError()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // Harvest an errorId from the authorize-url-without-pkce response, which
        // lands on the Error page with a real errorId in the Location.
        var response = await client.GetAsync(IdentityWebApplicationFactory.AuthorizeUrlWithoutPkce(), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.Contains("errorId=", location);

        // Follow the 302 to the Error page
        var errorResp = await client.GetAsync(IdentityWebApplicationFactory.Http.Absolute(location), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, errorResp.StatusCode);

        var html = await errorResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        Assert.Contains("Sorry, there was an error", text);
        // The authorize failure is "invalid_request"/"code challenge required", and
        // in Development the ErrorDescription is passed straight through.
        Assert.Contains("invalid_request", text);
        Assert.Contains("code challenge required", text);
    }

    [Fact]
    public async Task ErrorPage_WithProductionErrorId_NullsErrorDescription()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var prodFactory = factory.WithWebHostBuilder(b => b.UseEnvironment(Environments.Production));
        using var client = prodFactory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        // Harvest an errorId from a malformed authorize request (same shape as
        // the ConsentFlowTests.MalformedAuthorizeParameters_AllLandOnTheErrorPage test).
        var response = await client.GetAsync(IdentityWebApplicationFactory.AuthorizeUrl(scope: "nonsense-scope"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.Contains("errorId=", location);

        // Follow the 302 to the Error page in Production
        var errorResp = await client.GetAsync(IdentityWebApplicationFactory.Http.Absolute(location), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, errorResp.StatusCode);

        var html = await errorResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        // In Production, message.ErrorDescription is null, so only the Error title appears.
        Assert.Contains("Sorry, there was an error", text);
        Assert.DoesNotContain("ErrorDescription", text);
    }

    [Fact]
    public async Task ErrorPage_Anonymous_RendersAnonymously()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        // The Error page is [AllowAnonymous], so it should render without sign-in.
        // Use a harvested errorId from a real authorize flow.
        var response = await client.GetAsync(IdentityWebApplicationFactory.AuthorizeUrlWithoutPkce(), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.Contains("errorId=", location);

        var errorResp = await client.GetAsync(IdentityWebApplicationFactory.Http.Absolute(location), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, errorResp.StatusCode);

        var html = await errorResp.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var text = IdentityWebApplicationFactory.Html.Strip(html);
        Assert.Contains("Request Id:", text);
    }
}