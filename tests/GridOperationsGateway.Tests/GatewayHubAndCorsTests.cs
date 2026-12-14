// cSpell:ignore preflight negotiate lift evil
using System.Net.Http.Headers;
using GridPulse.GridOperationsGateway;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace GridPulse.GridOperationsGateway.Tests;

/// <summary>
/// With the real JwtBearer pipeline intact, an anonymous SignalR negotiate gets
/// the 401 that [Authorize] on the hub exists to give - before the hub runs.
///
/// This SignalR build serves negotiate as POST .../negotiate (the GET
/// sub-route is not registered, and the ?negotiateVersion=3 shape needs a
/// connectionId to be handled at all).
/// </summary>
public sealed class HubNegotiateAnonTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public HubNegotiateAnonTests(TestWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task Negotiate_ReturnsUnauthorized_WhenAnonymous()
    {
        var client = _factory.CreateClient();

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/anomaly-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>
/// The same negotiate endpoint with TestAuthHandler standing in for JwtBearer:
/// the hub's [Authorize] has no role policy, so any authenticated role can
/// negotiate - contrast with the work-orders group, which is
/// RequireRole("dispatcher").
/// </summary>
public sealed class HubNegotiateRoleTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HubNegotiateRoleTests(TestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Same swap as DispatcherCanAccessWorkOrders: the test handler
                // registers under its own name, not the "Bearer" Program.cs
                // already claimed, and the default/challenge schemes point at
                // it.
                services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                        options.DefaultScheme = TestAuthHandler.SchemeName;
                        options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    })
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            }));
    }

    [Fact]
    public async Task Negotiate_ReturnsOk_ForDispatcherRole()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dispatcher");

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/anomaly-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        // The negotiate payload offers the transports a client will use to open the
        // connection - proof the hub's endpoint was reachable, not just that auth passed.
        Assert.Contains("availableTransports", body);
    }

    [Fact]
    public async Task Negotiate_ReturnsOk_ForAnyAuthenticatedRole()
    {
        // [Authorize] without RequireRole: a customer can connect to the feed
        // even though the work-orders endpoints reject that role.
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "customer");

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/anomaly-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Negotiate_ReturnsUnauthorized_WithoutBearerToken()
    {
        var client = _factory.CreateClient();

        var response = await client.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, "/hubs/anomaly-feed/negotiate"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}

/// <summary>
/// Preflights against the "GridOpsConsole" policy Program.cs builds from
/// GridOperationsGateway:AllowedCorsOrigins. The origins have to come from
/// TestWebApplicationFactory's static ctor - not from this class's - because
/// the shared test host is built by whichever class happens to call
/// CreateClient first, and Program.cs reads the config eagerly at that
/// moment; a later class's static ctor would arrive too late.
/// </summary>
public sealed class GatewayCorsPreflightTests : IClassFixture<TestWebApplicationFactory>
{
    // The single origin TestWebApplicationFactory publishes for every class
    // that uses it, mirroring Aspire's GridOperationsGateway__AllowedCorsOrigins.
    private const string AllowedOrigin = "http://localhost:5173";
    private const string UnlistedOrigin = "https://evil.example.com";

    private readonly WebApplicationFactory<Program> _factory;

    public GatewayCorsPreflightTests(TestWebApplicationFactory factory) => _factory = factory;

    private static HttpRequestMessage Preflight(string origin)
    {
        var request = new HttpRequestMessage(HttpMethod.Options, "/api/outages");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", "GET");
        return request;
    }

    [Fact]
    public async Task Preflight_AllowedOrigin_GetsCorsHeadersFromPolicy()
    {
        var client = _factory.CreateClient();

        var response = await client.SendAsync(Preflight(AllowedOrigin), TestContext.Current.CancellationToken);

        // The CORS middleware answers the preflight itself - 204, no auth, no
        // upstream. For a listed origin the policy's WithOrigins echo goes back
        // and the AllowAnyMethod setting echoes the requested method.
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(AllowedOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("GET", response.Headers.GetValues("Access-Control-Allow-Methods"));
        // The policy now includes AllowCredentials so the negotiate preflight
        // from SignalR withCredentials=true passes the browser check.
        Assert.Equal("true", response.Headers.GetValues("Access-Control-Allow-Credentials").Single());
    }

    [Fact]
    public async Task Preflight_UnlistedOrigin_GetsNoAllowOriginHeader()
    {
        var client = _factory.CreateClient();

        var response = await client.SendAsync(Preflight(UnlistedOrigin), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        // GetValues throws when the header is absent, so absence is asserted via TryGetValues.
        Assert.False(response.Headers.TryGetValues("Access-Control-Allow-Origin", out _));
    }
}

/// <summary>
/// Unit tests for the OnMessageReceived handler AddGatewayAuthentication wires
/// into JwtBearer: a browser's SignalR client cannot set Authorization on the
/// transport handshake, so the events lift ?access_token= - but only under
/// /hubs, the only place that convention exists.
///
/// The tests grab the events object the extension actually registered, not a
/// re-implementation: run AddGatewayAuthentication on an empty host and
/// resolve the resulting JwtBearerOptions by scheme.
/// </summary>
public sealed class GatewayQueryTokenLiftTests
{
    private static async Task<MessageReceivedContext> RunLift(string path, string? accessToken)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["services:identity:http:0"] = "http://localhost:5000";
        builder.Configuration["services:identity:https:0"] = "https://localhost:5001";
        builder.AddGatewayAuthentication(audience: "grid-ops-api");

        using var host = builder.Build();
        var options = host.Services.GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);
        Assert.NotNull(options.Events);

        var httpContext = new DefaultHttpContext
        {
            Request =
            {
                Path = path,
                QueryString = accessToken is null ? default : new QueryString($"?access_token={accessToken}")
            }
        };

        var context = new MessageReceivedContext(
            httpContext,
            new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler)),
            options);
        await options.Events!.OnMessageReceived(context);
        return context;
    }

    [Fact]
    public async Task HubPath_WithQueryToken_TokenIsLifted()
    {
        var context = await RunLift("/hubs/anomaly-feed", "tok-123");
        Assert.Equal("tok-123", context.Token);
    }

    [Fact]
    public async Task SubHubPath_WithQueryToken_TokenIsLifted()
    {
        // The guard is StartsWithSegments("/hubs"), so the negotiate
        // sub-route - the one a browser actually hits - is covered too.
        var context = await RunLift("/hubs/anomaly-feed/negotiate", "tok-123");
        Assert.Equal("tok-123", context.Token);
    }

    [Fact]
    public async Task NonHubPath_WithQueryToken_TokenIsNotLifted()
    {
        var context = await RunLift("/api/work-orders", "tok-123");
        Assert.Null(context.Token);
    }

    [Fact]
    public async Task HubPath_WithoutQueryToken_TokenIsNotLifted()
    {
        var context = await RunLift("/hubs/anomaly-feed", null);
        Assert.Null(context.Token);
    }

    [Fact]
    public async Task HubPath_WithEmptyQueryToken_TokenIsNotLifted()
    {
        var context = await RunLift("/hubs/anomaly-feed", "");
        Assert.Null(context.Token);
    }
}
