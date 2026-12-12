using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using GridPulse.GridOperationsGateway;
using GridPulse.GridOperationsGateway.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GridPulse.GridOperationsGateway.Tests;

/// <summary>
/// Supplies the configuration the Aspire AppHost normally injects, so
/// WebApplicationFactory&lt;Program&gt; can build the real gateway pipeline.
///
/// These have to arrive as environment variables, not through
/// ConfigureAppConfiguration: Program.cs reads config eagerly, on the builder,
/// before Build() - AddGatewayAuthentication (line 22), the schema-registry
/// client (line 34) and the CORS origins (line 18) all look keys up at that
/// point, and a ConfigureAppConfiguration callback on the test host builder is
/// only applied when the host is built. Environment variables are the one
/// source WebApplication.CreateBuilder has already loaded by then.
/// </summary>
public sealed class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    // AppHost.cs injects the same keys (WithReference(identity) /
    // WithReference(schemaRegistry) -> services:<name>:http:0, and
    // GridOperationsGateway__City/__ZipCode at lines 89-90).
    private static readonly (string Key, string Value)[] AspireSuppliedSettings =
    [
        ("services__identity__http__0", "http://localhost:5000"),
        ("services__identity__https__0", "https://localhost:5001"),
        ("services__schema-registry__http__0", "http://localhost:8081"),
        ("ConnectionStrings__kafka", "localhost:9092"),
        ("GridOperationsGateway__City", "Detroit"),
        ("GridOperationsGateway__ZipCode", "48201"),
        ("GridOperationsGateway__AllowedCorsOrigins__0", "http://localhost:5173"),
        ("ASPNET" + "CORE_ENVIRONMENT", "Testing")
    ];

    static TestWebApplicationFactory()
    {
        foreach (var (key, value) in AspireSuppliedSettings)
        {
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            // The relay hosted service would open a real Kafka consumer against
            // a broker that does not exist here. These tests exercise the HTTP
            // surface; AnomalyRelayConsumerTests cover the consumer itself.
            var relay = services.FirstOrDefault(d => d.ImplementationType == typeof(AnomalyRelayConsumer));
            if (relay is not null)
            {
                services.Remove(relay);
            }
        });
    }
}

/// <summary>
/// The gateway as Program.cs wires it, JwtBearer included, so an anonymous
/// request gets the answer the whole point of RequireAuthorization() is to give:
/// 401, before any upstream call is made.
/// </summary>
public sealed class UnauthenticatedRequestTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public UnauthenticatedRequestTests(TestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task GetWorkOrders_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/work-orders", TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task GetOutages_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/outages", TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Geocode_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/geocode?streetName=Main&streetNumber=123", TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Me_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/me", TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PostWorkOrder_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/api/work-orders", new { hazardType = "DownedLine" }, TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task PatchWorkOrderStatus_ReturnsUnauthorized_WhenNotAuthenticated()
    {
        var client = _factory.CreateClient();
        var id = Guid.NewGuid();
        var response = await client.PatchAsJsonAsync($"/api/work-orders/{id}/status", new { status = "In Progress" }, TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden);
    }
}

/// <summary>
/// The same gateway, with TestAuthHandler standing in for JwtBearer so a request
/// can carry a dispatcher identity without a real Identity server, and with the
/// "grid-operations" named client pointed at a stub upstream instead of the
/// http://grid-operations authority no test host resolves.
///
/// Two things this fixture deliberately does not do: cast WithWebHostBuilder's
/// result back to TestWebApplicationFactory (it returns its own
/// DelegatedWebApplicationFactory type), and add the replacement handler under
/// the "Bearer" name Program.cs already registered - that throws
/// "Scheme already exists: Bearer" when AuthenticationOptions are built.
/// </summary>
public sealed class DispatcherCanAccessWorkOrders : IClassFixture<TestWebApplicationFactory>
{
    private static readonly WorkOrderDto[] StubWorkOrders =
    [
        new()
        {
            Id = Guid.Parse("6f1a3c58-1c1c-4f2a-9a2c-8b3d5e6f7a11"),
            HazardType = "DownedLine",
            MeterId = "METER-001",
            AccountId = "ACC-001",
            StreetName = "Michigan Ave",
            StreetNumber = 100,
            Description = "Tree on primary conductor",
            AssignedCrew = "Crew 3",
            Status = "Open",
            CreatedAt = new DateTimeOffset(2026, 3, 14, 8, 30, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 3, 14, 8, 30, 0, TimeSpan.Zero)
        }
    ];

    private readonly WebApplicationFactory<Program> _factory;

    public DispatcherCanAccessWorkOrders(TestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                // Registered under its own name: Program.cs already added a
                // handler called "Bearer", and AuthenticationOptions.AddScheme
                // rejects a duplicate. The default/challenge schemes then point
                // at the test handler instead.
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                services.AddHttpClient("grid-operations")
                    .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpMessageHandler((req, ct) =>
                        req.Method == HttpMethod.Get
                            ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                            {
                                Content = new StringContent(JsonSerializer.Serialize(StubWorkOrders), Encoding.UTF8, "application/json")
                            })
                            : Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created))));
            });
        });
    }

    [Fact]
    public async Task GetWorkOrders_ReturnsUpstreamWorkOrders_ForDispatcherRole()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dispatcher");

        var response = await client.GetAsync("/api/work-orders", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var workOrders = await response.Content.ReadFromJsonAsync<List<WorkOrderDto>>(TestContext.Current.CancellationToken);
        Assert.NotNull(workOrders);
        Assert.Single(workOrders);
        Assert.Equal("DownedLine", workOrders[0].HazardType);
        Assert.Equal("Open", workOrders[0].Status);
    }

    [Fact]
    public async Task GetWorkOrders_ReturnsForbidden_ForNonDispatcherRole()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "customer");

        var response = await client.GetAsync("/api/work-orders", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetWorkOrders_ReturnsUnauthorized_WithoutBearerToken()
    {
        var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/work-orders", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task PostWorkOrder_ReturnsCreated_ForDispatcherRole()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dispatcher");

        var response = await client.PostAsJsonAsync("/api/work-orders", new CreateWorkOrderRequest(
            HazardType: "DownedLine",
            MeterId: "METER-001",
            AccountId: "ACC-001",
            StreetName: "Michigan Ave",
            StreetNumber: 100,
            Description: "Tree on primary conductor",
            AssignedCrew: "Crew 3"), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Me_ReturnsCallerIdentity_ForDispatcherRole()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "dispatcher");

        var response = await client.GetAsync("/api/me", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Test dispatcher", body.RootElement.GetProperty("name").GetString());
    }
}

/// <summary>
/// Builds the test host on top of the shared fixture: TestAuthHandler standing in for JwtBearer so a request
/// can carry any role without a real Identity server, plus primary handlers on the named clients that point
/// at the stubs a test supplies instead of at the http://grid-operations and census authorities.
///
/// WithWebHostBuilder returns a DelegatedWebApplicationFactory, which is still a
/// WebApplicationFactory&lt;Program&gt; - TestWebApplicationFactory's ConfigureWebHost (the relay removal) runs
/// first, then this builder's delegates - so no host built here can talk to a Kafka broker that does not
/// exist. A duplicate "Bearer" scheme is the one thing it must not add, so the test handler is registered
/// under its own name and the defaults point at it.
/// </summary>
internal sealed class GatewayHostBuilder
{
    private readonly WebApplicationFactory<Program> _factory;

    private GatewayHostBuilder(WebApplicationFactory<Program> factory)
    {
        _factory = factory;
    }

    public static GatewayHostBuilder Create(
        WebApplicationFactory<Program> shared,
        Func<HttpRequestMessage, HttpResponseMessage>? upstream = null,
        Func<HttpRequestMessage, HttpResponseMessage>? census = null)
    {
        var factory = shared.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                if (upstream is not null)
                {
                    services.AddHttpClient("grid-operations")
                        .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpMessageHandler((req, ct) =>
                            Task.FromResult(upstream(req))));
                }

                if (census is not null)
                {
                    services.AddHttpClient("census-geocoder")
                        .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpMessageHandler((req, ct) =>
                            Task.FromResult(census(req))));
                }
            });
        });

        return new GatewayHostBuilder(factory);
    }

    public HttpClient CreateClient(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", role);
        return client;
    }
}

/// <summary>
/// The /api/outages surface, gated by RequireRole("dispatcher", "admin") on the outage group. The gateway
/// turns the upstream answer into its own: the collection, a single id that resolves, and the 404 for one
/// that does not. A role outside dispatcher/admin (viewer) is now 403, and the last test pins that.
/// </summary>
public sealed class OutageEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _shared;

    public OutageEndpointsTests(TestWebApplicationFactory factory)
    {
        _shared = factory;
    }

    private static OutageDto StubOutage(Guid id, string streetName) => new()
    {
        Id = id,
        StreetName = streetName,
        StreetNumberRangeStart = 100,
        StreetNumberRangeEnd = 260,
        DetectedAt = new DateTimeOffset(2026, 3, 14, 8, 28, 0, TimeSpan.Zero),
        Status = "Open"
    };

    [Fact]
    public async Task GetOutages_ReturnsUpstreamOutages_ForDispatcherRole()
    {
        var main = StubOutage(Guid.NewGuid(), "Main St");
        var oak = StubOutage(Guid.NewGuid(), "Oak Ave");
        var host = GatewayHostBuilder.Create(_shared, upstream: req =>
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new List<OutageDto> { main, oak }),
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var client = host.CreateClient("dispatcher");
        var response = await client.GetAsync("/api/outages", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var outages = await response.Content.ReadFromJsonAsync<List<OutageDto>>(TestContext.Current.CancellationToken);
        Assert.NotNull(outages);
        Assert.Equal(2, outages!.Count);
        Assert.Equal(main.Id, outages[0].Id);
        Assert.Equal("Main St", outages[0].StreetName);
        Assert.Equal("Oak Ave", outages[1].StreetName);
    }

    [Fact]
    public async Task GetOutageById_ReturnsTheOutage_WhenUpstreamHasIt()
    {
        var outage = StubOutage(Guid.NewGuid(), "Main St");
        var host = GatewayHostBuilder.Create(_shared, upstream: req =>
        {
            // The route is /outages/{id}, so the id the gateway hands up is the one in the path.
            Assert.EndsWith($"/outages/{outage.Id}", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(outage), Encoding.UTF8, "application/json")
            };
        });

        var client = host.CreateClient("dispatcher");
        var response = await client.GetAsync($"/api/outages/{outage.Id}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<OutageDto>(TestContext.Current.CancellationToken);
        Assert.Equal(outage.Id, body!.Id);
        Assert.Equal("Main St", body.StreetName);
    }

    [Fact]
    public async Task GetOutageById_ReturnsNotFound_WhenUpstreamDoesNotHaveIt()
    {
        // Upstream 404 -> GridOperationsClient.GetOutageAsync returns null -> the route's
        // "o is { } ... : Results.NotFound()" branch (Program.cs:97).
        var host = GatewayHostBuilder.Create(_shared, upstream: _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var client = host.CreateClient("dispatcher");
        var response = await client.GetAsync($"/api/outages/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetOutages_ReturnsForbidden_ForARoleThatIsNotDispatcherOrAdmin()
    {
        // The outage group now RequireRole("dispatcher", "admin")s; a viewer is authenticated
        // but lacks the role, so the gateway answers 403 without ever reaching upstream.
        var host = GatewayHostBuilder.Create(_shared, upstream: _ => throw new InvalidOperationException(
            "The outage endpoint must not reach upstream for a role that lacks dispatcher/admin."));

        var client = host.CreateClient("viewer");
        var response = await client.GetAsync("/api/outages", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}

/// <summary>
/// The POST /api/work-orders and PATCH /api/work-orders/{id}/status routes, which Program.cs:79-92 turn into
/// a verbatim passthrough of the upstream answer: the status code, the content type, and the body are copied
/// straight across. Each row pins one status from a live backend, so a gateway that starts normalizing or
/// rewriting the answer - or dropping the body - fails here.
/// </summary>
public sealed class WorkOrderWriteEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _shared;

    public WorkOrderWriteEndpointsTests(TestWebApplicationFactory factory)
    {
        _shared = factory;
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "application/json")]
    [InlineData(HttpStatusCode.BadRequest, "application/problem+json")]
    [InlineData(HttpStatusCode.NotFound, "application/json")]
    [InlineData(HttpStatusCode.Forbidden, "application/problem+json")]
    public async Task PatchWorkOrderStatus_PasssthroughsTheUpstreamStatusCodeAndContentType(
        HttpStatusCode status,
        string contentType)
    {
        var id = Guid.NewGuid();
        var host = GatewayHostBuilder.Create(_shared, upstream: req =>
        {
            Assert.Equal(HttpMethod.Patch, req.Method);
            Assert.EndsWith($"/work-orders/{id}/status", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("{}", Encoding.UTF8, contentType)
            };
        });

        var client = host.CreateClient("dispatcher");
        var response = await client.PatchAsJsonAsync(
            $"/api/work-orders/{id}/status",
            new UpdateWorkOrderStatusRequest("In Progress"),
            TestContext.Current.CancellationToken);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task PatchWorkOrderStatus_CopiesTheUpstreamBodyVerbatim()
    {
        var id = Guid.NewGuid();
        var host = GatewayHostBuilder.Create(_shared, upstream: _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"status\":\"In Progress\"}", Encoding.UTF8, "application/json")
        });

        var client = host.CreateClient("dispatcher");
        var response = await client.PatchAsJsonAsync(
            $"/api/work-orders/{id}/status",
            new UpdateWorkOrderStatusRequest("In Progress"),
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // CopyToAsync of the raw upstream bytes, not a re-serialize: the body lands exactly as the backend sent it.
        Assert.Equal("{\"status\":\"In Progress\"}", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(HttpStatusCode.Created)]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task PostWorkOrder_PasssthroughsTheUpstreamStatusCode(HttpStatusCode status)
    {
        var host = GatewayHostBuilder.Create(_shared, upstream: req =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.EndsWith("/work-orders", req.RequestUri!.AbsolutePath);
            return new HttpResponseMessage(status)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var client = host.CreateClient("dispatcher");
        var response = await client.PostAsJsonAsync(
            "/api/work-orders",
            new CreateWorkOrderRequest(
                HazardType: "DownedLine",
                MeterId: "M-001",
                AccountId: "A-001",
                StreetName: "Main St",
                StreetNumber: 123,
                Description: "Tree on primary conductor",
                AssignedCrew: null),
            TestContext.Current.CancellationToken);

        Assert.Equal(status, response.StatusCode);
    }
}

/// <summary>
/// The /api/geocode route against a stubbed census-geocoder client: a matched address comes back as the
/// GeocodeResultDto the console renders a Street View link from, and an unmatched one as 404. The third
/// test pins the request CensusGeocoder actually sends - one-line address against the census benchmark.
/// </summary>
public sealed class GeocodeEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _shared;

    public GeocodeEndpointsTests(TestWebApplicationFactory factory)
    {
        _shared = factory;
    }

    [Fact]
    public async Task Geocode_ReturnsCoordinates_WhenCensusFindsTheAddress()
    {
        var host = GatewayHostBuilder.Create(_shared, census: _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"result\":{\"addressMatches\":[{\"coordinates\":{\"x\":-83.05,\"y\":42.33}}]}}",
                Encoding.UTF8,
                "application/json")
        });

        var client = host.CreateClient("viewer");
        var response = await client.GetAsync("/api/geocode?streetName=Main&streetNumber=123", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<GeocodeResultDto>(TestContext.Current.CancellationToken);
        Assert.Equal(42.33, body!.Latitude);
        Assert.Equal(-83.05, body.Longitude);
    }

    [Fact]
    public async Task Geocode_ReturnsNotFound_WhenCensusFindsNoMatch()
    {
        var host = GatewayHostBuilder.Create(_shared, census: _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"result\":{\"addressMatches\":[]}}",
                Encoding.UTF8,
                "application/json")
        });

        var client = host.CreateClient("viewer");
        var response = await client.GetAsync("/api/geocode?streetName=Main&streetNumber=123", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Geocode_SendsTheOneLineAddressToTheCensusEndpoint()
    {
        HttpRequestMessage? seen = null;
        // 200, not 404: CensusGeocoder.cs:16's GetFromJsonAsync runs EnsureSuccessStatusCode, so a 404 from
        // the stub throws out of the host and TestHost hands it to this test instead of a response. Empty
        // match list is the body that matters here - the endpoint maps it to its own 404, which is not
        // asserted; the assertion is on the request this stub captured.
        var host = GatewayHostBuilder.Create(_shared, census: req =>
        {
            seen = req;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"result\":{\"addressMatches\":[]}}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        var client = host.CreateClient("viewer");
        await client.GetAsync("/api/geocode?streetName=Main&streetNumber=123", TestContext.Current.CancellationToken);

        Assert.NotNull(seen);
        Assert.EndsWith("/onelineaddress", seen!.RequestUri!.AbsolutePath);
        Assert.Contains("benchmark=Public_AR_Current", seen.RequestUri.Query);
    }
}

/// <summary>
/// The /api/me route: the gateway reports who the caller is, straight from the principal TestAuthHandler
/// built - no upstream call involved. The claims array is what a console would show in a "you are" box, so
/// the role and name claims are pinned here.
/// </summary>
public sealed class MeClaimsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _shared;

    public MeClaimsTests(TestWebApplicationFactory factory)
    {
        _shared = factory;
    }

    [Fact]
    public async Task Me_ReturnsTheCallerNameAndTheRoleClaim()
    {
        var host = GatewayHostBuilder.Create(_shared);
        var client = host.CreateClient("dispatcher");

        var response = await client.GetAsync("/api/me", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var root = body.RootElement;
        Assert.Equal("Test dispatcher", root.GetProperty("name").GetString());

        var claims = root.GetProperty("claims");
        Assert.Equal(JsonValueKind.Array, claims.ValueKind);

        // No LINQ in this project's test scope; walk the (small) array by hand and record what it carries.
        var hasRoleClaim = false;
        var hasNameClaim = false;
        foreach (var claim in claims.EnumerateArray())
        {
            var type = claim.GetProperty("type").GetString();
            var value = claim.GetProperty("value").GetString();
            if (type == ClaimTypes.Role && value == "dispatcher")
            {
                hasRoleClaim = true;
            }

            if (type == ClaimTypes.Name && value == "Test dispatcher")
            {
                hasNameClaim = true;
            }
        }

        Assert.True(hasRoleClaim, $"Expected a dispatcher role claim. Claims: {claims.GetRawText()}");
        Assert.True(hasNameClaim, $"Expected the caller's name claim. Claims: {claims.GetRawText()}");
    }
}
