using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace GridPulse.ServiceDefaults.Tests;

/// <summary>
/// MapDefaultEndpoints is only wired up in Development, and the wire contract is what the
/// orchestrator's health probes depend on: /health reports every registered check, /alive reports
/// only the tagged-liveness subset, both are plain text, and neither exists outside Development.
/// Exercised over a real TestServer rather than by inspecting endpoint data sources.
/// </summary>
public sealed class MapDefaultEndpointsTests
{
    [Fact]
    public async Task MapDefaultEndpoints_Development_MapsHealthAndAliveAsHealthyText()
    {
        await using var app = await StartAsync(Environments.Development);

        await AssertHealthyAsync(app, "/health");
        await AssertHealthyAsync(app, "/alive");
    }

    [Fact]
    public async Task MapDefaultEndpoints_Development_DoesNotMapLookalikePaths()
    {
        await using var app = await StartAsync(Environments.Development);

        // Prefix matching is exact-segment: a probe against /healthz or a stray /nope must not be
        // answered with 200, or a typo'd probe path would look like a healthy service.
        foreach (var path in new[] { "/healthz", "/nope", "/" })
        {
            using var response = await app.GetTestClient().GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    [Fact]
    public async Task MapDefaultEndpoints_Production_MapsNoHealthEndpoints()
    {
        await using var app = await StartAsync(Environments.Production);

        foreach (var path in new[] { "/health", "/alive" })
        {
            using var response = await app.GetTestClient().GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        // The endpoints are Development-only; the rest of the host still works, so a 404 here proves
        // the mapping was skipped rather than that the whole pipeline failed to start.
        using var other = await app.GetTestClient().GetAsync(new Uri("/work", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [Fact]
    public async Task MapDefaultEndpoints_DegradedCheck_FailsHealthButLeavesAliveHealthy()
    {
        // An untagged failing check is what distinguishes the two endpoints: /health runs every
        // check, /alive only the "live"-tagged ones, so a broken dependency must not kill liveness.
        await using var app = await StartAsync(
            Environments.Development,
            services => services.AddHealthChecks().AddCheck("db-down", () => HealthCheckResult.Unhealthy("db is down")));

        using var health = await app.GetTestClient().GetAsync(new Uri("/health", UriKind.Relative), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, health.StatusCode);
        Assert.Equal("text/plain", health.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Unhealthy", (await health.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Trim());

        await AssertHealthyAsync(app, "/alive");
    }

    private static async Task<WebApplication> StartAsync(
        string environmentName,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environmentName });
        builder.WebHost.UseTestServer();
        builder.AddServiceDefaults();
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.MapDefaultEndpoints();
        app.MapGet("/work", () => "worked");

        await app.StartAsync(TestContext.Current.CancellationToken);
        return app;
    }

    private static async Task AssertHealthyAsync(WebApplication app, string path)
    {
        using var response = await app.GetTestClient().GetAsync(new Uri(path, UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Healthy", (await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Trim());
    }
}