using System.Net;
using System.Net.Http.Headers;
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
