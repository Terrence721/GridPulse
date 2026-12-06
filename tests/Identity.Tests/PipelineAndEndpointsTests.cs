using System.Net;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The pipeline around the IdentityServer endpoints: the static files UseStaticFiles serves, the health
/// endpoints MapDefaultEndpoints adds, and what the /connect/* surface does when probed with the wrong
/// method, no credentials, or a path that was never mapped. Every status here was read off a built host.
/// </summary>
public sealed class PipelineAndEndpointsTests
{
    [Fact]
    public async Task StaticFiles_SiteCssAndFavicon_AreServed()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var css = await client.GetAsync("/css/site.css", TestContext.Current.CancellationToken);
        var cssBody = await css.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        Assert.Equal("text/css", css.Content.Headers.ContentType?.MediaType);
        // The file that carries the console's palette override - if UseStaticFiles ever stops running,
        // this is the first assertion to fail, not the content one.
        Assert.Contains("GridPulse", cssBody, StringComparison.OrdinalIgnoreCase);

        using var icon = await client.GetAsync("/favicon.ico", TestContext.Current.CancellationToken);
        var iconBody = await icon.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.Equal("image/x-icon", icon.Content.Headers.ContentType?.MediaType);
        Assert.True(iconBody.Length > 0);
    }

    [Fact]
    public async Task DefaultEndpoints_HealthAndAlive_BothReportHealthy()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        foreach (var path in new[] { "/health", "/alive" })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("Healthy", body);
        }
    }

    [Fact]
    public async Task APathThatWasNeverMapped_IsNotFoundWithAnEmptyBody()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        foreach (var path in new[] { "/nope", "/connect/logout", "/healthz" })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal(string.Empty, body);
        }
    }

    [Fact]
    public async Task ConnectToken_OnTheWrongMethod_IsBadRequestWithAnInvalidRequestError()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/connect/token", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = System.Text.Json.JsonDocument.Parse(body);
        Assert.Equal("invalid_request", document.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ConnectUserinfo_WithoutABearerToken_IsUnauthorized()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/connect/userinfo", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task CheckSession_ServesTheIframePage()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        using var response = await client.GetAsync("/connect/checksession", TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Check Session IFrame", IdentityWebApplicationFactory.Html.Strip(body), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RevocationAndIntrospect_RejectTheWrongMethod()
    {
        using var factory = new IdentityWebApplicationFactory();
        using var client = factory.NewClient();

        foreach (var path in new[] { "/connect/revocation", "/connect/introspect" })
        {
            using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        }
    }
}
