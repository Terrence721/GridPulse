using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Options;

namespace GridPulse.Identity.Tests;

/// <summary>
/// The path-gated GlobalLimiter in HostingExtensions.cs, read off a host that tightens the
/// IdentityRateLimit budgets so the 429 shows up in a handful of requests. Only the auth
/// surface is limited - /connect/*, /Account/* and /ServerSideSessions/* - so the health
/// endpoint and static files must keep returning their normal statuses no matter how hard
/// they are hammered, and that is what the unlimited test pins.
///
/// Every host here tightens both budgets and stretches the window to the maximum (3600s) so
/// the fixed window cannot replenish while the test runs.
/// </summary>
public sealed class RateLimitingTests
{
    private static WebApplicationFactory<Program> TightBudgetHost()
    {
        // WithWebHostBuilder returns a newly-configured WebApplicationFactory instance.
        // We MUST return that modified instance, not the original, so the UseSetting
        // registrations land on the host that CreateClient() will use.
        //
        // The app binds its budgets from the IdentityRateLimit config section
        // (AddValidatedOptions -> Configure<IdentityRateLimitOptions>(Configuration.GetSection)),
        // which the test host leaves empty, so every budget sits at its class default. UseSetting
        // feeds that same section in-memory - scoped to this host instance, not process-wide env
        // vars - so the section binder picks up the tight values: both budgets to 2 and the window
        // stretched to its maximum (3600s) so the fixed window cannot replenish while the test runs,
        // and three same-client requests already exceed the per-window budget.
        var factory = new IdentityWebApplicationFactory();
        return factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting(IdentityRateLimitOptions.SectionName + ":ConnectPerWindow", "2");
            builder.UseSetting(IdentityRateLimitOptions.SectionName + ":AuthPagesPerWindow", "2");
            builder.UseSetting(IdentityRateLimitOptions.SectionName + ":WindowSeconds", "3600");
        });
    }

    private static HttpClient NewClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    [Fact]
    public async Task ConnectEndpoints_ThirdRequestPerClientWindow_Is429()
    {
        using var factory = TightBudgetHost();
        using var client = NewClient(factory);

        // The first two fit inside the tightened ConnectPerWindow budget of 2 and reach the
        // endpoint: GET is the wrong method for /connect/token, so both are 400 invalid_request
        // (the status PipelineAndEndpointsTests pins). The third no longer has a permit.
        using var first = await client.GetAsync("/connect/token", TestContext.Current.CancellationToken);
        using var second = await client.GetAsync("/connect/token", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, second.StatusCode);

        using var third = await client.GetAsync("/connect/token", TestContext.Current.CancellationToken);
        var thirdBody = await third.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        // No OnRejected handler is configured, so the 429 body is the middleware's empty one -
        // the request never reaches the Identity endpoint that would produce a JSON error.
        Assert.Equal(string.Empty, thirdBody);
    }

    [Fact]
    public async Task AuthPages_ThirdRequestPerClientWindow_Is429()
    {
        using var factory = TightBudgetHost();
        using var client = NewClient(factory);

        using var first = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        using var second = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, first.StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, second.StatusCode);

        using var third = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        using var fourth = await client.GetAsync("/Account/Login", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, fourth.StatusCode);
    }

    [Fact]
    public async Task UnlimitedPaths_AreNotCountedAgainstTheBudgets()
    {
        using var factory = TightBudgetHost();
        using var client = NewClient(factory);

        // Five requests to each unlimited path: if the limiter ever stops gating on path, the
        // health check or the static file starts 429ing after the first two requests, and this
        // is the assertion that catches it.
        for (var i = 0; i < 5; i++)
        {
            using var health = await client.GetAsync("/health", TestContext.Current.CancellationToken);
            var body = await health.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            Assert.Equal("Healthy", body);

            using var css = await client.GetAsync("/css/site.css", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, css.StatusCode);
        }
    }
}
