using System.Net;
using System.Net.Http.Headers;
using GridPulse.GridOperationsGateway.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GridPulse.GridOperationsGateway.Tests;

/// <summary>
/// GET /api/work-orders/{id:guid} - the one gateway endpoint that composes two
/// upstream calls (Program.cs:72-78): the work order, then, only when that order
/// carries an OutageId, the outage behind it, wrapped as
/// WorkOrderDetailDto(WorkOrder, Outage).
///
/// The wrapper is a record with two properties, so the JSON is nested
/// ({ "workOrder": { ... }, "outage": { ... } }) rather than a flat work order
/// with an outage bolted on. And "no outage" is the outage property holding null,
/// not a property that went missing - the shape tests pin both.
///
/// Three behaviors only the composition can show:
///   - an order with no OutageId never reaches /outages at all,
///   - an order whose outage went missing upstream still returns 200 with a null
///     outage, because GetOutageAsync funnels the 404 through GetOrNullAsync, and
///   - an unknown order id never triggers an outage lookup.
/// </summary>
public sealed class WorkOrderDetailTests : IClassFixture<TestWebApplicationFactory>
{
    private static readonly Guid OrderWithOutage = Guid.Parse("6f1a3c58-1c1c-4f2a-9a2c-8b3d5e6f7a11");
    private static readonly Guid OrderWithMissingOutage = Guid.Parse("7c2e4f6a-8b0d-4c1e-9f3a-5b6c7d8e9f00");
    private static readonly Guid OrderWithoutOutage = Guid.Parse("2b7d9e41-5a06-4c8f-b3d4-9e0f1a2b3c44");
    private static readonly Guid UnknownOrder = Guid.Parse("00000000-0000-4000-8000-000000000000");
    private static readonly Guid ExistingOutage = Guid.Parse("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d");
    private static readonly Guid MissingOutage = Guid.Parse("b2c3d4e5-f6a7-4b8c-9d0e-1f2a3b4c5d6e");

    private static WorkOrderDto WorkOrder(Guid id, Guid? outageId, string hazardType, string streetName, int streetNumber, string status) => new()
    {
        Id = id,
        HazardType = hazardType,
        MeterId = "METER-001",
        AccountId = "ACC-001",
        StreetName = streetName,
        StreetNumber = streetNumber,
        Description = "Tree on primary conductor",
        AssignedCrew = "Crew 3",
        Status = status,
        OutageId = outageId,
        CreatedAt = new DateTimeOffset(2026, 3, 14, 8, 30, 0, TimeSpan.Zero),
        UpdatedAt = new DateTimeOffset(2026, 3, 14, 8, 30, 0, TimeSpan.Zero)
    };

    private static readonly OutageDto StubOutage = new()
    {
        Id = ExistingOutage,
        StreetName = "Michigan Ave",
        StreetNumberRangeStart = 100,
        StreetNumberRangeEnd = 260,
        DetectedAt = new DateTimeOffset(2026, 3, 14, 8, 28, 0, TimeSpan.Zero),
        Status = "Open"
    };

    // Every upstream request the composition made, in order. The tests assert on
    // this as much as on the response body: "it never made the second call" is
    // only visible here.
    private readonly List<string> _upstreamPaths = [];

    private readonly WebApplicationFactory<Program> _factory;

    public WorkOrderDetailTests(TestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                // Registered under its own name: Program.cs already added a
                // handler called "Bearer", and AuthenticationOptions.AddScheme
                // rejects a duplicate. RequireRole("dispatcher") then has this
                // handler's identity to check.
                services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });

                services.AddHttpClient("grid-operations")
                    .ConfigurePrimaryHttpMessageHandler(() => new FakeHttpMessageHandler((req, ct) =>
                    {
                        // Path-keyed so the tests can tell which upstream call the
                        // composition made, not just what came back.
                        var path = req.RequestUri!.AbsolutePath;
                        _upstreamPaths.Add(path);

                        if (path == $"/work-orders/{OrderWithOutage}")
                        {
                            return JsonResponse(HttpStatusCode.OK, WorkOrder(OrderWithOutage, ExistingOutage, "DownedLine", "Michigan Ave", 100, "Open"));
                        }

                        if (path == $"/work-orders/{OrderWithMissingOutage}")
                        {
                            return JsonResponse(HttpStatusCode.OK, WorkOrder(OrderWithMissingOutage, MissingOutage, "SubstationFault", "Livernois Ave", 400, "Open"));
                        }

                        if (path == $"/work-orders/{OrderWithoutOutage}")
                        {
                            return JsonResponse(HttpStatusCode.OK, WorkOrder(OrderWithoutOutage, null, "TransformerSmoke", "Grand River Ave", 1200, "Reported"));
                        }

                        if (path == $"/outages/{ExistingOutage}")
                        {
                            return JsonResponse(HttpStatusCode.OK, StubOutage);
                        }

                        // Unknown order ids, and /outages/{MissingOutage}: an
                        // outage that no longer exists upstream.
                        return NotFoundAsync();
                    }));
            });
        });
    }

    private static Task<HttpResponseMessage> JsonResponse<T>(HttpStatusCode status, T body) =>
        Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        });

    private static Task<HttpResponseMessage> NotFoundAsync() =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

    private HttpClient ClientWithRole(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", role);
        return client;
    }

    private static async Task<JsonDocument> BodyOfAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsOk_WithNestedWorkOrderAndOutage()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithOutage}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await BodyOfAsync(response);

        // WorkOrderDetailDto(WorkOrder, Outage) nests both halves, so the work
        // order's own id sits under "workOrder" rather than at the root.
        Assert.False(body.RootElement.TryGetProperty("id", out _));
        var workOrder = body.RootElement.GetProperty("workOrder");
        Assert.Equal(OrderWithOutage, workOrder.GetProperty("id").GetGuid());
        Assert.Equal("DownedLine", workOrder.GetProperty("hazardType").GetString());
        Assert.Equal(ExistingOutage, workOrder.GetProperty("outageId").GetGuid());

        var outage = body.RootElement.GetProperty("outage");
        Assert.Equal(ExistingOutage, outage.GetProperty("id").GetGuid());
        Assert.Equal("Michigan Ave", outage.GetProperty("streetName").GetString());
        Assert.Equal(100, outage.GetProperty("streetNumberRangeStart").GetInt32());
        Assert.Equal(260, outage.GetProperty("streetNumberRangeEnd").GetInt32());
        Assert.Equal("Open", outage.GetProperty("status").GetString());
    }

    [Fact]
    public async Task GetWorkOrderDetail_DeserializesIntoTheDetailRecord()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithOutage}", TestContext.Current.CancellationToken);
        var detail = await response.Content.ReadFromJsonAsync<WorkOrderDetailDto>(TestContext.Current.CancellationToken);

        Assert.NotNull(detail);
        Assert.Equal(OrderWithOutage, detail.WorkOrder.Id);
        Assert.NotNull(detail.Outage);
        Assert.Equal(ExistingOutage, detail.Outage.Id);
    }

    [Fact]
    public async Task GetWorkOrderDetail_CallsOutagesAfterTheWorkOrderCall()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithOutage}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [$"/work-orders/{OrderWithOutage}", $"/outages/{ExistingOutage}"],
            _upstreamPaths);
    }

    [Fact]
    public async Task GetWorkOrderDetail_SkipsTheOutageCall_WhenOrderHasNoOutageId()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithoutOutage}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Program.cs:75 - wo.OutageId is { } outageId ? GetOutageAsync(...) : null.
        // The null branch is not "ask and get nothing back", it is "never ask".
        Assert.Equal([$"/work-orders/{OrderWithoutOutage}"], _upstreamPaths);
    }

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsOutageAsJsonNull_WhenOrderHasNoOutageId()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithoutOutage}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await BodyOfAsync(response);
        // The record always carries the property, so "no outage" is a null value
        // rather than a key a client has to probe for.
        Assert.True(body.RootElement.TryGetProperty("outage", out var outage));
        Assert.Equal(JsonValueKind.Null, outage.ValueKind);
    }

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsOkWithNullOutage_WhenUpstreamOutageWasDeleted()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithMissingOutage}", TestContext.Current.CancellationToken);

        // The order still exists, so the endpoint stays 200: GetOrNullAsync turns
        // the outage's 404 into null and WorkOrderDetailDto carries that null
        // through. Forwarding it as a 404 would hide a work order the dispatcher
        // still has to work.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = await BodyOfAsync(response);
        Assert.Equal(OrderWithMissingOutage, body.RootElement.GetProperty("workOrder").GetProperty("id").GetGuid());
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("outage").ValueKind);
        Assert.Equal([$"/work-orders/{OrderWithMissingOutage}", $"/outages/{MissingOutage}"], _upstreamPaths);
    }

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsNotFound_WhenUpstreamOrderIsUnknown()
    {
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync($"/api/work-orders/{UnknownOrder}", TestContext.Current.CancellationToken);

        // The upstream 404 becomes null through GetOrNullAsync, Program.cs:74 turns
        // that null into this endpoint's own 404 - and the outage is never looked up.
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal([$"/work-orders/{UnknownOrder}"], _upstreamPaths);
    }

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsForbidden_ForNonDispatcherRole()
    {
        // The group policy is RequireRole("dispatcher") (Program.cs:70). An
        // authenticated identity that is not a dispatcher is refused before the
        // composition runs, so the upstream sees nothing.
        var client = ClientWithRole("viewer");

        var response = await client.GetAsync($"/api/work-orders/{OrderWithOutage}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_upstreamPaths);
    }

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsUnauthorized_WithoutBearerToken()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync($"/api/work-orders/{OrderWithOutage}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_upstreamPaths);
    }

    [Fact]
    public async Task GetWorkOrderDetail_ReturnsNotFound_ForNonGuidRouteValue()
    {
        // The route constraint is /{id:guid}. A bare integer never reaches the
        // handler at all, so this is a routing 404 with no upstream call - the
        // number is not "an order that does not exist", it is a URL that matches
        // no endpoint.
        var client = ClientWithRole("dispatcher");

        var response = await client.GetAsync("/api/work-orders/42", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(_upstreamPaths);
    }
}
